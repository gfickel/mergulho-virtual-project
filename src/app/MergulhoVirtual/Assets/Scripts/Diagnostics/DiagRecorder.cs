using System;
using System.Collections;
using System.Globalization;
using System.IO;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

/// <summary>
/// The field "flight recorder" — the MonoBehaviour half. Spawned by
/// <see cref="Bootstrap"/> before the first scene loads when
/// <see cref="DiagnosticsBuild.Enabled"/>, on a <c>DontDestroyOnLoad</c>
/// GameObject of its own: <b>zero scene wiring</b>, the same idea as
/// <c>JobQueue.GetOrCreate()</c>. In a build without diagnostics it is never
/// created. See CLAUDE.md, "Field diagnostics (tester builds)".
///
/// <para>It owns no logic worth testing: it feeds Unity's world to a
/// <see cref="DiagController"/> — the log stream, pause/focus/low-memory,
/// ARSession state — and samples two things on a timer:</para>
/// <list type="bullet">
/// <item><c>ar</c>, 10 Hz, only while the Mergulho (AR) route is on screen: the
/// camera pose as ARCore tracks it, the XR Origin (the stabilisation gate and
/// the view-mode switch both move it), the IMU, and in SeaLocked mode ARCore's
/// RAW position — the wave-induced phantom translation the mode exists to hide,
/// which docs/ar-wave-drift-research.md modelled but nobody ever measured.</item>
/// <item><c>stat</c>, every 5 s: frame rate, worst frame, memory, battery,
/// network, GPS fix, beach, sea score.</item>
/// </list>
///
/// <para>Plus one event it derives per frame: <c>nav</c>, the three frame times
/// that follow a route change (<see cref="DiagNavHitch"/>) — the hitch a
/// navigation costs, which <c>stat</c>'s 5-second worst frame cannot attribute.</para>
///
/// <para><b>It must be invisible at 30 fps.</b> Recording a line is string
/// appends under a lock; every file write happens on the session's writer
/// thread. The samplers read Unity state into locals first and allocate
/// nothing. Scene objects are looked up lazily and re-looked-up if destroyed,
/// never per frame.</para>
///
/// <para>It never starts a location service, requests a permission or enables
/// the camera: it only reads what the app already has.</para>
/// </summary>
[DefaultExecutionOrder(9000)]
public sealed class DiagRecorder : MonoBehaviour, IDiagScreenCapturer
{
    const double ArSampleInterval = 0.1;
    const double StatInterval = 5.0;
    const double ResolveInterval = 2.0;
    const int MaxSamplerFailures = 3;
    const int ScreenshotLongSide = 1280;
    const int ScreenshotJpegQuality = 75;

    static DiagRecorder instance;

    DiagController controller;
    DiagSession session;

    // Scene objects, resolved lazily.
    ScreenManager screenManager;
    ArViewModeController viewModeController;
    GPSHandler gpsHandler;
    SeaDetector seaDetector;
    Transform arCamera;
    Transform xrOrigin;
    TrackedPoseDriver poseDriver;
    double nextResolveAt;

    // Sensors held while the AR route is active.
    bool arActive;
    AttitudeSensor attitude;
    UnityEngine.InputSystem.Accelerometer accelerometer;

    double nextArSampleAt;
    int lastArState = int.MinValue;
    int lastNotTrackingReason = int.MinValue;

    // stat window
    double statWindowStart;
    int statFrames;
    float statWorstDelta;
    bool statWindowDue;
    bool skipNextFrameStat;

    // Per-navigation hitch: its own state, fed the same delta as the stat window
    // but never writing to it.
    readonly DiagNavHitch navHitch = new DiagNavHitch();

    bool paused;
    int samplerFailures;

    // ------------------------------------------------------------ bootstrap

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Bootstrap()
    {
        if (!DiagnosticsBuild.Enabled) return;
        // Batchmode is the headless tooling (tests, screenshots, builds): it has
        // nothing worth recording and must not write into the developer's
        // persistentDataPath or queue uploads.
        if (Application.isBatchMode) return;
        if (instance != null) return;

        var go = new GameObject("DiagnosticsRecorder");
        DontDestroyOnLoad(go);
        go.AddComponent<DiagRecorder>();
    }

    void Awake()
    {
        if (instance != null && instance != this)
        {
            Destroy(gameObject);
            return;
        }
        instance = this;

        try
        {
            StartRecording();
        }
        catch (Exception e)
        {
            // Diagnostics must never be the reason the app does not start.
            Debug.LogWarning("[Diag] recorder failed to start: " + e.GetType().Name + ": " + e.Message);
            controller = null;
            session = null;
            enabled = false;
        }
    }

    void StartRecording()
    {
        string root = Path.Combine(Application.persistentDataPath, "diagnostics");
        BuildInfo build = BuildInfo.Load();

        var header = new DiagHeader
        {
            AppVersion = Application.version ?? "",
            Git = build.Git,
            BuiltUtc = build.BuiltUtc,
            Device = SystemInfo.deviceModel ?? "",
            Os = SystemInfo.operatingSystem ?? "",
            Build = Debug.isDebugBuild ? "dev" : "release",
            Unity = Application.unityVersion ?? "",
            Gpu = SystemInfo.graphicsDeviceName ?? "",
            RamMb = SystemInfo.systemMemorySize,
            Screen = Screen.width.ToString(CultureInfo.InvariantCulture) + "x" +
                     Screen.height.ToString(CultureInfo.InvariantCulture) + "@" +
                     Mathf.RoundToInt(Screen.dpi).ToString(CultureInfo.InvariantCulture),
            Locale = CultureInfo.CurrentCulture.Name + "/" + Application.systemLanguage,
            Platform = Application.platform.ToString(),
        };
#if UNITY_ANDROID && !UNITY_EDITOR
        header.ArCore = DiagAndroid.ArCoreVersion();
#endif

        var options = new DiagController.Options
        {
            Root = root,
            ShareDirectory = Path.Combine(Application.persistentDataPath, "diagnostics-share"),
            UseWorker = true,
            Prefs = new PlayerPrefsDiagPrefs(),
            Header = header,
            Queue = JobQueue.GetOrCreate,
            // One place names the backend host: the sighting upload URL.
            UploadUrl = DiagnosticsUploadJob.UrlFromBackendUrl(UiServiceAdapters.SightingReportsAdapter.DefaultUploadUrl),
            Capturer = this,
            PlatformShare = PlatformShare,
            // Phones only. In the editor and in the Windows review build nothing is
            // uploaded unless someone calls Diag.SendNow() (or files a report).
            AutoUpload = Application.isMobilePlatform,
        };

        controller = new DiagController(options);
        controller.Start();
        session = controller.Session;
        Diag.Controller = controller;

        // Threaded: logs from worker threads arrive too, and the handler touches
        // no Unity API — it only appends to the session's buffer.
        Application.logMessageReceivedThreaded += OnLog;
        Application.lowMemory += OnLowMemory;
        ARSession.stateChanged += OnArSessionStateChanged;

#if UNITY_ANDROID && !UNITY_EDITOR
        DiagAndroid.RecordExitInfo(controller);
#endif

        statWindowStart = Time.realtimeSinceStartupAsDouble;
        Debug.Log("[Diag] recording session " + controller.SessionId + " (install " + controller.InstallId + ")");
    }

    void OnDestroy()
    {
        if (instance == this) instance = null;
        if (controller == null) return;

        Application.logMessageReceivedThreaded -= OnLog;
        Application.lowMemory -= OnLowMemory;
        ARSession.stateChanged -= OnArSessionStateChanged;
        ReleaseSensors();

        if (Diag.Controller == controller) Diag.Controller = null;
        controller.Dispose();
        controller = null;
        session = null;
    }

    // ------------------------------------------------------- Unity's events

    void OnLog(string condition, string stackTrace, LogType type)
    {
        DiagSession s = session;
        if (s == null) return;

        char level;
        switch (type)
        {
            case LogType.Warning: level = 'W'; break;
            case LogType.Error:
            case LogType.Assert: level = 'E'; break;
            case LogType.Exception: level = 'X'; break;
            default: level = 'I'; break;
        }
        // A stack trace on an info line is noise at ten times the size.
        s.Log(level, condition, level == 'I' ? null : stackTrace);
    }

    void OnLowMemory()
    {
        if (controller == null) return;
        controller.Event("low_memory",
            "mem_mb", Profiler.GetTotalAllocatedMemoryLong() / 1048576.0,
            "gc_mb", Profiler.GetMonoUsedSizeLong() / 1048576.0);
        session.RequestFlush();
    }

    void OnApplicationPause(bool nowPaused)
    {
        if (controller == null) return;
        if (nowPaused == paused) return;
        paused = nowPaused;

        if (nowPaused)
        {
            controller.OnPause();
        }
        else
        {
            controller.OnResume();
            // The first frame back carries the whole time spent in the background
            // as its delta; it is not a slow frame.
            skipNextFrameStat = true;
            statWindowStart = Time.realtimeSinceStartupAsDouble;
            statFrames = 0;
            statWorstDelta = 0f;
            nextArSampleAt = 0;
            // Same reason: a navigation being measured when the app was paused
            // would report the time spent in the background as its hitch.
            navHitch.Cancel();
        }
    }

    void OnApplicationFocus(bool focused)
    {
        if (controller == null) return;
        controller.Event("focus", "on", focused);
    }

    void OnArSessionStateChanged(ARSessionStateChangedEventArgs args)
    {
        if (controller == null) return;
        NoteArState((int)args.state, (int)ARSession.notTrackingReason);
    }

    /// <summary>Writes an <c>ar_state</c> event when the session state or the
    /// not-tracking reason differs from the last one written.</summary>
    void NoteArState(int state, int reason)
    {
        if (state == lastArState && reason == lastNotTrackingReason) return;
        lastArState = state;
        lastNotTrackingReason = reason;
        controller.ArState = state;
        // Enum names allocate; this runs on a change, not per frame.
        controller.Event("ar_state",
            "state", ((ARSessionState)state).ToString(),
            "reason", ((NotTrackingReason)reason).ToString(),
            "code", state);
    }

    // --------------------------------------------------------------- update

    // LateUpdate at the very end of the script order: by now the pose driver has
    // written this frame's camera pose and both stabilisation components (orders
    // 50 and 100) have moved the XR Origin, so one `ar` sample is one consistent
    // frame.
    void LateUpdate()
    {
        if (controller == null) return;

        // A recorder that throws every frame would be worse than no recorder.
        // Three strikes and the samplers stop; the log stream, the events and the
        // uploads do not depend on this method's samplers and carry on (the pump
        // below is given one last chance each frame through TickOnly).
        if (samplerFailures >= MaxSamplerFailures)
        {
            TickOnly();
            return;
        }

        try
        {
            Step();
        }
        catch (Exception e)
        {
            samplerFailures++;
            Debug.LogWarning("[Diag] sampler failed (" + samplerFailures + "/" + MaxSamplerFailures + "): " +
                             e.GetType().Name + ": " + e.Message);
        }
    }

    void TickOnly()
    {
        try { controller.Tick(); }
        catch (Exception) { }
    }

    void Step()
    {
        double now = Time.realtimeSinceStartupAsDouble;

        if (skipNextFrameStat)
        {
            skipNextFrameStat = false;
        }
        else
        {
            statFrames++;
            float delta = Time.unscaledDeltaTime;
            if (delta > statWorstDelta) statWorstDelta = delta;
        }

        controller.Tick();

        // Read on its own rather than reusing `delta` above: the stat window
        // skips the first frame after a resume, and the nav window is cancelled
        // there instead (OnApplicationPause), so the two never share a decision.
        if (navHitch.Step(controller.Route, Time.unscaledDeltaTime, out DiagNavHitch.Sample nav))
        {
            controller.NoteNavHitch(nav);
        }

        if (now >= nextResolveAt)
        {
            nextResolveAt = now + ResolveInterval;
            ResolveSceneObjects();
        }

        bool ar = screenManager != null && screenManager.IsArRouteActive;
        if (ar != arActive)
        {
            arActive = ar;
            if (ar)
            {
                AcquireSensors();
                nextArSampleAt = now;
            }
            else
            {
                ReleaseSensors();
            }
        }

        if (ar && now >= nextArSampleAt)
        {
            nextArSampleAt += ArSampleInterval;
            if (nextArSampleAt < now) nextArSampleAt = now + ArSampleInterval;   // fell behind: do not burst
            SampleAr();
        }

        // The window is closed one frame AFTER it ran out. A frame's duration is
        // only known on the next frame (unscaledDeltaTime), so writing the stat
        // in the frame that crossed the boundary filed a stall in that frame
        // under the NEXT window: `worst_ms` of 3.4 s in a window whose `fps`
        // showed nothing, next to a window with the fps dip and no long frame.
        // That misled a device investigation on 2026-12-14. Closing here, after
        // this frame's delta has been counted above, keeps the two together.
        if (statWindowDue)
        {
            statWindowDue = false;
            WriteStat(now);
            statWindowStart = now;
            statFrames = 0;
            statWorstDelta = 0f;
        }
        else if (now - statWindowStart >= StatInterval)
        {
            statWindowDue = true;
        }
    }

    /// <summary>
    /// Finds the scene objects the samplers read. Runs every couple of seconds,
    /// and each lookup only while its reference is missing — so in the app's one
    /// scene it costs a handful of null checks after the first pass.
    /// </summary>
    void ResolveSceneObjects()
    {
        if (screenManager == null) screenManager = FindFirstObjectByType<ScreenManager>();
        if (gpsHandler == null) gpsHandler = FindFirstObjectByType<GPSHandler>();
        if (seaDetector == null) seaDetector = FindFirstObjectByType<SeaDetector>();

        if (viewModeController == null)
        {
            viewModeController = FindFirstObjectByType<ArViewModeController>();
            if (viewModeController != null) controller.ViewMode = (int)viewModeController.Mode;
        }

        if (arCamera == null || xrOrigin == null)
        {
            // The rig the stabilisation components already point at, when there is one.
            SpuriousMotionGate gate = viewModeController != null
                ? viewModeController.GetComponent<SpuriousMotionGate>()
                : FindFirstObjectByType<SpuriousMotionGate>();
            if (gate != null)
            {
                if (arCamera == null) arCamera = gate.arCamera;
                if (xrOrigin == null && gate.xrOrigin != null) xrOrigin = gate.xrOrigin.transform;
            }
            if (xrOrigin == null)
            {
                XROrigin origin = FindFirstObjectByType<XROrigin>();
                if (origin != null) xrOrigin = origin.transform;
            }
            if (arCamera == null && Camera.main != null) arCamera = Camera.main.transform;
            poseDriver = arCamera != null ? arCamera.GetComponent<TrackedPoseDriver>() : null;
        }
    }

    // -------------------------------------------------------------- sensors

    void AcquireSensors()
    {
        attitude = null;
#if UNITY_EDITOR || UNITY_ANDROID
        // Same source ArRotationHealthLog reads: gyro + accelerometer fusion with
        // no magnetometer. SensorShare keeps the two of us from switching it off
        // under each other.
        attitude = InputSystem.GetDevice<UnityEngine.InputSystem.Android.AndroidGameRotationVector>();
#endif
        if (attitude == null) attitude = AttitudeSensor.current;
        SensorShare.Acquire(attitude);

        accelerometer = UnityEngine.InputSystem.Accelerometer.current;
        SensorShare.Acquire(accelerometer);
    }

    void ReleaseSensors()
    {
        SensorShare.Release(attitude);
        SensorShare.Release(accelerometer);
        attitude = null;
        accelerometer = null;
    }

    // ------------------------------------------------------------- samplers

    void SampleAr()
    {
        if (arCamera == null) return;

        // Everything is read first, so the session's lock is held only for the
        // appends.
        Vector3 p = arCamera.localPosition;
        Quaternion q = arCamera.localRotation;

        bool hasOrigin = xrOrigin != null;
        Vector3 op = hasOrigin ? xrOrigin.position : default;

        bool hasAttitude = false;
        Quaternion g = default;
        if (attitude != null && attitude.added)
        {
            g = attitude.attitude.ReadValue();
            // All zeros until the sensor has delivered its first sample.
            hasAttitude = g.x * g.x + g.y * g.y + g.z * g.z + g.w * g.w > 0.5f;
        }

        bool hasAccel = false;
        Vector3 a = default;
        if (accelerometer != null && accelerometer.added)
        {
            a = accelerometer.acceleration.ReadValue();
            hasAccel = true;
        }

        int trackingState = (int)ARSession.state;
        int viewMode = viewModeController != null ? (int)viewModeController.Mode : -1;
        controller.ViewMode = viewMode;
        NoteArState(trackingState, (int)ARSession.notTrackingReason);

        // SeaLocked pins the camera's local position to zero (the pose driver is
        // RotationOnly there), so `p` says nothing. ARCore keeps estimating a
        // position regardless; read it straight off the driver's input action.
        bool hasRaw = false;
        Vector3 rp = default;
        if (viewMode == (int)ArViewMode.SeaLocked)
        {
            InputAction action = poseDriver != null ? poseDriver.positionInput.action : null;
            if (action != null && action.enabled && action.controls.Count > 0)
            {
                rp = action.ReadValue<Vector3>();
                hasRaw = true;
            }
            else
            {
                // Second source, in case the driver's position action is not live
                // while it is RotationOnly (unverified on a device): the ARCore
                // input device itself. This is the measurement the whole trace
                // exists for, so it gets a fallback.
                HandheldARInputDevice device = InputSystem.GetDevice<HandheldARInputDevice>();
                if (device != null && device.added)
                {
                    rp = device.devicePosition.ReadValue();
                    hasRaw = true;
                }
            }
        }

        using (DiagSession.LineScope line = session.Line("ar"))
        {
            DiagJsonWriter w = line.W;
            w.Vec3("p", p.x, p.y, p.z, 4);
            w.Quat("q", q.x, q.y, q.z, q.w, 5);
            if (hasOrigin) w.Vec3("op", op.x, op.y, op.z, 4);
            if (hasAttitude) w.Quat("g", g.x, g.y, g.z, g.w, 5);
            if (hasAccel) w.Vec3("a", a.x, a.y, a.z, 4);
            w.Int("ts", trackingState);
            w.Int("vm", viewMode);
            if (hasRaw) w.Vec3("rp", rp.x, rp.y, rp.z, 4);
        }
    }

    void WriteStat(double now)
    {
        double elapsed = now - statWindowStart;
        double fps = elapsed > 0 ? statFrames / elapsed : 0;
        double worstMs = statWorstDelta * 1000.0;
        double memMb = (Profiler.GetTotalAllocatedMemoryLong() + Profiler.GetMonoUsedSizeLong()) / 1048576.0;
        double gcMb = Profiler.GetMonoUsedSizeLong() / 1048576.0;
        float battery = SystemInfo.batteryLevel;

        string net;
        switch (Application.internetReachability)
        {
            case NetworkReachability.ReachableViaCarrierDataNetwork: net = "cell"; break;
            case NetworkReachability.ReachableViaLocalAreaNetwork: net = "wifi"; break;
            default: net = "none"; break;
        }

        bool hasFix = false;
        double lat = 0, lon = 0;
        float accuracy = 0;
        string beach = null;
        if (gpsHandler != null)
        {
            hasFix = gpsHandler.TryGetLastFix(out lat, out lon, out accuracy);
            beach = gpsHandler.CurrentPlaceName;
        }

        bool hasSea = seaDetector != null && seaDetector.ClassificationCount > 0;
        float sea = hasSea ? seaDetector.RawScore : 0f;

        using (DiagSession.LineScope line = session.Line("stat"))
        {
            DiagJsonWriter w = line.W;
            w.Num("fps", fps, 1);
            w.Num("worst_ms", worstMs, 1);
            w.Num("mem_mb", memMb, 1);
            w.Num("gc_mb", gcMb, 1);
            w.Num("batt", battery, 2);
            w.Str("net", net);
            if (hasFix)
            {
                w.Num("lat", lat, 6);
                w.Num("lon", lon, 6);
                w.Num("acc", accuracy, 1);
            }
            if (!string.IsNullOrEmpty(beach)) w.Str("beach", beach);
            if (hasSea) w.Num("sea", sea, 3);
        }
    }

    // ----------------------------------------------------------- screenshot

    void IDiagScreenCapturer.Capture(string destPath, Action<bool> done)
    {
        if (!isActiveAndEnabled || Application.isBatchMode ||
            SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
        {
            done(false);
            return;
        }
        StartCoroutine(CaptureRoutine(destPath, done));
    }

    /// <summary>
    /// End of frame → the back buffer as a texture (so the AR camera image and
    /// the UI are both in it) → GPU downscale → JPEG → file. One frame, no
    /// dialog in the picture: the caller opens its dialog from <paramref name="done"/>.
    /// </summary>
    IEnumerator CaptureRoutine(string destPath, Action<bool> done)
    {
        yield return new WaitForEndOfFrame();

        bool ok = false;
        Texture2D full = null;
        Texture2D small = null;
        RenderTexture target = null;
        RenderTexture previous = RenderTexture.active;
        try
        {
            full = ScreenCapture.CaptureScreenshotAsTexture();
            if (full != null && full.width > 0 && full.height > 0)
            {
                int longSide = Mathf.Max(full.width, full.height);
                Texture2D encode = full;
                if (longSide > ScreenshotLongSide)
                {
                    float scale = ScreenshotLongSide / (float)longSide;
                    int width = Mathf.Max(1, Mathf.RoundToInt(full.width * scale));
                    int height = Mathf.Max(1, Mathf.RoundToInt(full.height * scale));

                    target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(full, target);
                    RenderTexture.active = target;
                    small = new Texture2D(width, height, TextureFormat.RGB24, false);
                    small.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    small.Apply(false);
                    encode = small;
                }

                byte[] jpg = encode.EncodeToJPG(ScreenshotJpegQuality);
                if (jpg != null && jpg.Length > 0)
                {
                    File.WriteAllBytes(destPath, jpg);
                    ok = true;
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[Diag] screenshot failed: " + e.GetType().Name + ": " + e.Message);
            ok = false;
        }
        finally
        {
            RenderTexture.active = previous;
            if (target != null) RenderTexture.ReleaseTemporary(target);
            if (full != null) Destroy(full);
            if (small != null) Destroy(small);
        }

        done(ok);
    }

    // ---------------------------------------------------------------- share

    static DiagShareResult PlatformShare(string zipPath)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        return DiagAndroid.ShareZip(zipPath);
#elif UNITY_IOS && !UNITY_EDITOR
        // Not implemented: there is no share-sheet bridge for iOS in this project.
        return new DiagShareResult(false, "sharing is not implemented on iOS; the archive is at " + zipPath);
#elif UNITY_STANDALONE && !UNITY_EDITOR
        // No share sheet on desktop: open the folder the zip is in.
        try { Application.OpenURL("file://" + Path.GetDirectoryName(zipPath)); }
        catch (Exception) { }
        return new DiagShareResult(true, zipPath);
#else
        Debug.Log("[Diag] archive written to " + zipPath);
        return new DiagShareResult(true, zipPath);
#endif
    }
}

/// <summary><see cref="IDiagPrefs"/> over PlayerPrefs.</summary>
internal sealed class PlayerPrefsDiagPrefs : IDiagPrefs
{
    public string GetString(string key, string fallback) => PlayerPrefs.GetString(key, fallback);

    public void SetString(string key, string value)
    {
        PlayerPrefs.SetString(key, value);
        PlayerPrefs.Save();
    }
}

/// <summary>
/// The commit the build was made from. The headless builders write
/// <c>Assets/Resources/build_info.txt</c> just before building and remove it
/// right after (<c>BuildInfoStamp</c> in Assets/Editor), so the file exists only
/// inside a build; in the editor everything reads "unknown".
/// </summary>
internal struct BuildInfo
{
    public string Git;
    public string BuiltUtc;

    public const string ResourceName = "build_info";

    public static BuildInfo Load()
    {
        var info = new BuildInfo { Git = "unknown", BuiltUtc = "" };
        try
        {
            var asset = Resources.Load<TextAsset>(ResourceName);
            if (asset != null) info = Parse(asset.text);
        }
        catch (Exception)
        {
        }
        return info;
    }

    /// <summary>Parses <c>git=&lt;sha&gt;[-dirty]</c> / <c>built_utc=&lt;iso&gt;</c> lines.</summary>
    internal static BuildInfo Parse(string text)
    {
        var info = new BuildInfo { Git = "unknown", BuiltUtc = "" };
        if (string.IsNullOrEmpty(text)) return info;

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line.Substring(0, eq);
            string value = line.Substring(eq + 1).Trim();
            if (value.Length == 0) continue;
            if (key == "git") info.Git = value;
            else if (key == "built_utc") info.BuiltUtc = value;
        }
        return info;
    }
}
