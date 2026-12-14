using System.Collections.Generic;
using System.IO;
using MergulhoVirtual.UI.Navigation;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

/// <summary>
/// The AR performance gate — and, since Slice 1, nothing else.
/// Navigation moved to <see cref="MdRouter"/> (owned by <see cref="AppUiHost"/>);
/// this component only answers "should the AR session be running right now?"
/// and sets everything that follows from the answer: the frame pacing and which
/// cameras render.
///
/// <para>The gate itself is unchanged from the uGUI era: AR runs on the Mergulho
/// route and during the splash (so camera/tracker init hides behind the splash
/// image — the same rationale that drives the single-scene architecture), and is
/// paused everywhere else.</para>
///
/// <para><b>Frame pacing</b> is decided by <see cref="FramePacing"/> and written
/// on every <see cref="Apply"/>, <c>QualitySettings.vSyncCount</c> and
/// <c>Application.targetFrameRate</c> together: with AR whatever
/// <see cref="ArFrameRate"/> resolved (next paragraph); on a UI route the
/// display's PEAK refresh rate on phones (so UI scrolls at 90/120 Hz instead of
/// the camera's 30), and plain vSync in a desktop player. They are written
/// AFTER the session toggle because <c>ARSession.OnDisable</c> restores both to
/// whatever they were at its <c>OnEnable</c>. The peak rate is resolved in Start
/// and again whenever the app regains focus — an adaptive-refresh phone can
/// change its mode list or its current mode behind the app's back (battery
/// saver, a settings change, an external display).</para>
///
/// <para><b>Higher AR frame rate</b> (<see cref="arFrameRate"/>). The AR route
/// used to be locked to the camera's 30 fps, HUD included, because AR
/// Foundation's match-frame-rate makes every frame wait for a camera frame. In
/// the high mode matching is switched OFF and the route renders at a rung of a
/// ladder derived from the display's peak rate, showing the last camera image
/// and pose again between camera frames; where ARCore offers a 60 fps camera
/// configuration and the render rate is a multiple of 60, the camera is moved
/// to it too. Off is the old behaviour; Auto steps down a rung when
/// <see cref="ArFrameRateGovernor"/> sees the phone not keeping up, for the
/// rest of the app session. All of the deciding is in <see cref="ArFrameRate"/>;
/// what lives here is the part that touches AR Foundation: the pacing write,
/// the camera-configuration reconcile and the tester override file.</para>
///
/// <para><b>Camera gate.</b> A UI route is a fully opaque UI Toolkit panel, yet
/// the scene's screen cameras (today only the AR <c>Main Camera</c>, HDR +
/// 4x MSAA + post-processing; until 2026-12-14 also an orphan Camera on
/// <c>XR Origin</c>, now disabled in the scene) kept rendering underneath it. Off the AR route they are disabled and a trivial "backdrop"
/// camera — solid black, cull nothing, no HDR/MSAA/post — renders instead.
/// One camera is kept on purpose: with ZERO cameras URP hands the overlay UI
/// back to the engine and the panel would have to clear the screen itself, a
/// path nobody has verified on a device. Cameras that render into a
/// RenderTexture (the species viewer's) are never touched.</para>
///
/// <para>What it no longer owns: the per-screen GameObject fields, the Show*()
/// methods, the BottomNav toggle and the <c>useUiToolkitBeaches</c> strangler
/// switch. Legacy uGUI screens are activated by <see cref="LegacyUguiScreen"/>
/// through the router instead.</para>
/// </summary>
public class ScreenManager : MonoBehaviour
{
    [Tooltip("Legacy uGUI splash panel (ScreenUI/SplashScreen). AR deliberately stays alive while it is up.")]
    [SerializeField] private GameObject splashScreen;

    [Tooltip("The UI Toolkit shell. Hidden while the splash is up, then handed control.")]
    [SerializeField] private AppUiHost appUi;

    [SerializeField] private CameraFeedToInference cameraInference;
    [SerializeField] private ARSession arSession;

    [Header("Performance")]
    [Tooltip("Off = legacy behavior: AR Session and matchFrameRate stay on for the whole app, render is locked to ~30 fps everywhere, every camera keeps rendering. On = AR pauses on non-AR routes, the UI render rate is unlocked to the display's peak refresh rate (vSync in a desktop player), and the AR cameras stop rendering under the UI.")]
    [SerializeField] private bool useOptimizedPerformance = true;

    [Tooltip("UI frame rate target on non-AR routes. 0 = use the display's peak refresh rate (vSync in a desktop player).")]
    [SerializeField] private int uiTargetFrameRate = 0;

    [Tooltip("Frame rate of the AR (Mergulho) route. Off = 30 fps locked to the camera, the original behavior. On = render at the display's peak refresh rate with the camera unlocked (the HUD and the animals move smoothly; the camera image repeats between camera frames), using ARCore's 60 fps camera where the device has one and the display rate is a multiple of 60. Auto = On, but steps down (peak, half of it, then Off) for the rest of the app session whenever the phone cannot hold the rate. Needs Use Optimized Performance.")]
    [SerializeField] private ArFrameRateMode arFrameRate = ArFrameRateMode.Auto;

    /// <summary>
    /// The backdrop camera's depth: it has to sort AFTER every other enabled
    /// camera, off-screen ones included. URP draws the screen-space overlay UI
    /// (the whole UI Toolkit shell) from the LAST base camera in depth order, and
    /// only if that camera resolves to the screen
    /// (<c>UniversalRenderPipeline.GetLastBaseCameraIndex</c> +
    /// <c>UniversalCameraData.rendersOverlayUI</c>). With a low depth here the
    /// species viewer's RenderTexture camera (depth 0) would sort last while it
    /// is showing, and nobody would draw the UI. Rendering last costs nothing
    /// visually: the gate has switched every other screen camera off, and the
    /// panel on top is opaque.
    /// </summary>
    private const float BackdropDepth = 100f;

    private int displayRefreshRate = FramePacing.FallbackRefreshRate;

    private bool started;
    private bool splashActive;
    private string route;

    // Camera gate. `gatedCameras` is exactly the set this component disabled
    // when the gate last closed — never "every camera in the scene" — so a
    // camera someone else had switched off stays off when AR comes back.
    private readonly List<Camera> gatedCameras = new List<Camera>();
    private bool screenCamerasGated;
    private Camera backdropCamera;

    // ---- Higher AR frame rate: state ------------------------------------------

    /// <summary>
    /// How many frames one reconcile keeps trying while the camera cannot answer
    /// yet (no configuration list, the setter refusing because a CPU image is
    /// still out). About two seconds at 60; after that it gives up until the
    /// next trigger rather than poll forever.
    /// </summary>
    private const int MaxReconcileFrames = 120;

    /// <summary>
    /// Most configuration changes attempted between two points where the count
    /// is cleared (the session going down, the wanted camera rate changing, the
    /// app regaining focus). One is the normal case. The cap exists because a
    /// change can itself make the session report a new state, which triggers
    /// another reconcile: on a phone where the change did not stick, that would
    /// otherwise reconfigure the camera in a loop for every user, Auto being the
    /// default.
    /// </summary>
    private const int MaxConfigurationSets = 3;

    private const string SetLimitProblem = "set_limit";
    private const string UnconfirmedProblem = "unconfirmed";

    private ArFrameRate.Override testerOverride;
    private ArFrameRate.Request arRequest = ArFrameRate.Request.Base;

    /// <summary>Rungs Auto has stepped down. App-session state on purpose (no
    /// PlayerPrefs): a phone that was hot once should get its rate back on the
    /// next launch.</summary>
    private int arRung;

    /// <summary>The camera rate known to be in effect: 30 until a configuration
    /// has been read back from the running session, and 30 again whenever the
    /// session goes down — nothing here assumes a configuration survives
    /// <c>arSession.enabled</c> off/on.</summary>
    private int confirmedCameraFps = ArFrameRate.BaseCameraFps;

    private bool highCameraAvailable;
    private bool cameraConfigsReported;

    /// <summary>The AR session should be running — <c>arShouldRun</c> of the last <see cref="Apply"/>.</summary>
    private bool arRunning;

    private int reconcileFramesLeft;
    private string reconcileReason;
    private bool reconcileFailureReported;

    /// <summary>The camera has been dealt with since the session last came up
    /// (settled, or given up on for good), so a mere session-state change — and
    /// tracking in front of surf flips between Initializing and Tracking a lot —
    /// need not look at it again. The explicit triggers ignore this.</summary>
    private bool cameraReconcileDone;

    /// <summary>A configuration change went through without an error but has not
    /// been read back yet. While set, the reconcile only reads — it never issues
    /// a second change for the same wanted rate.</summary>
    private bool configurationSetIssued;
    private int configurationSets;
    private double pendingSetMs = -1.0;

    private ARCameraManager cameraManager;

    // Feed watchdog — see TickFeedWatchdog. `feedManager` is the ARCameraManager
    // next to the ARCameraBackground, i.e. the one whose frames reach the screen.
    private ARCameraManager feedManager;
    private double lastFeedFrameAt = -1.0;
    private int feedFrames;               // camera frames since unmatched rendering took effect
    private bool feedReported;
    private bool unmatchedFeedBroken;

    // Unmatched rendering is entered late — see UnmatchedWanted. `sessionFeedFrames`
    // counts the camera frames drawn since the AR session last came up.
    private int sessionFeedFrames;
    private double sessionUpAt = -1.0;
    private bool unmatchedInEffect;       // what WritePacing last wrote
    private double unmatchedSince = -1.0;

    private readonly List<ArFrameRate.CameraConfig> cameraConfigs = new List<ArFrameRate.CameraConfig>();
    private readonly ArFrameRateGovernor governor = new ArFrameRateGovernor();

    // The last ar_fps event written, so the next one is only written on a change.
    private bool arFpsReported;
    private string reportedMode;
    private string reportedError;
    private int reportedCameraWanted;
    private int reportedCameraFps;
    private int reportedRenderFps;
    private int reportedRung;
    private int reportedPeak;
    private bool reportedHighAvailable;

    /// <summary>True while the Mergulho (AR) route is the one on screen — the
    /// splash does not count, even though AR runs behind it.</summary>
    public bool IsArRouteActive { get; private set; }

    /// <summary>Raised when <see cref="IsArRouteActive"/> changes, with the new value.</summary>
    public event System.Action<bool> ArRouteActiveChanged;

    /// <summary>
    /// The AR route's frame-rate mode. Setting it takes effect at once — the
    /// pacing is rewritten on the spot and the camera configuration follows on
    /// the next frame — and is not persisted: the scene's serialized value is
    /// back on the next launch. A tester override file, when present, still wins
    /// (see <see cref="ReadTesterOverride"/>). Does nothing visible while
    /// <c>useOptimizedPerformance</c> is off.
    /// </summary>
    public ArFrameRateMode ArFrameRateMode
    {
        get => arFrameRate;
        set
        {
            if (arFrameRate == value) return;
            arFrameRate = value;
            if (!started || !useOptimizedPerformance) return;

            if (ResolveArRequest("mode")) WritePacing();
            RequestCameraReconcile("mode");
        }
    }

    void OnEnable()
    {
        ARSession.stateChanged -= OnArSessionStateChanged;
        ARSession.stateChanged += OnArSessionStateChanged;
    }

    void OnDisable()
    {
        ARSession.stateChanged -= OnArSessionStateChanged;
        StopFeedWatch();
    }

    void OnDestroy()
    {
        ARSession.stateChanged -= OnArSessionStateChanged;
        StopFeedWatch();
    }

    void Start()
    {
        if (useOptimizedPerformance)
        {
            FramePacing.DisplayReading display = FramePacing.ReadDisplay();
            displayRefreshRate = display.PeakRate;
            NoteDisplay(display);

            ReadTesterOverride(announce: true);
            ResolveArRequest("start");
            StartFeedWatch();
        }

        started = true;

        if (splashScreen != null)
        {
            splashActive = true;
            splashScreen.SetActive(true);
            if (appUi != null) appUi.SetShellVisible(false);
        }

        Apply();

        // The session is enabled in the scene, so Apply had nothing to toggle
        // and nothing asked for a reconcile yet.
        RequestCameraReconcile("start");
    }

    /// <summary>
    /// The display is re-read when the app comes back to the foreground: Start
    /// only saw the mode active at that instant, and the mode (or the list of
    /// modes) can change while the app is away. Nothing is written unless the
    /// peak actually changed.
    ///
    /// <para>For the AR frame rate: losing focus restarts the governor (the
    /// frames around a pause say nothing about the sustained rate), and coming
    /// back has the camera configuration checked again, in case the platform
    /// did not keep it across the pause.</para>
    /// </summary>
    void OnApplicationFocus(bool hasFocus)
    {
        if (!started || !useOptimizedPerformance) return;

        if (!hasFocus)
        {
            governor.Reset();
            return;
        }

        configurationSets = 0;
        RequestCameraReconcile("focus");

        FramePacing.DisplayReading display = FramePacing.ReadDisplay();
        if (display.PeakRate == displayRefreshRate) return;

        displayRefreshRate = display.PeakRate;
        NoteDisplay(display);
        ResolveArRequest("display");   // the ladder hangs off the peak
        Apply();
    }

    /// <summary>
    /// Per frame, and nearly always early-outs: a camera reconcile that is
    /// still pending, the switch into or out of unmatched rendering
    /// (<see cref="UnmatchedWanted"/>), the feed watchdog and the governor —
    /// the last two only while unmatched rendering is in effect.
    /// </summary>
    void Update()
    {
        if (!started || !useOptimizedPerformance) return;

        if (reconcileFramesLeft > 0) StepCameraReconcile();

        // The camera feed starting to flow (or the route being left) changes
        // whether unmatched rendering applies; nothing else writes pacing then.
        if (UnmatchedWanted != unmatchedInEffect) WritePacing();

        TickFeedWatchdog();
        TickGovernor();
    }

    static void NoteDisplay(FramePacing.DisplayReading display)
    {
        Diag.Event("display",
            "hz", display.CurrentRate,
            "peak", display.PeakRate,
            "modes", display.ModeCount);
    }

    /// <summary>
    /// Called by <see cref="AppUiHost"/> whenever the router's active route
    /// changes. May fire before Start (the shell builds its tree in OnEnable);
    /// the route is remembered and applied once Start has read the display rate.
    /// </summary>
    public void SetRoute(string routeKey)
    {
        route = routeKey;
        if (started) Apply();
    }

    /// <summary>
    /// Called by <see cref="SplashScreen"/> when its timer elapses: hides the
    /// splash and hands the screen to the UI Toolkit shell, which is already
    /// sitting on its initial route.
    /// </summary>
    public void OnSplashFinished()
    {
        if (!splashActive) return;
        splashActive = false;
        if (splashScreen != null) splashScreen.SetActive(false);
        if (appUi != null) appUi.SetShellVisible(true);
        Apply();
    }

    void Apply()
    {
        bool isArRoute = !splashActive && route == AppRoutes.Mergulho;

        // Keep AR alive during Splash so camera/tracker init hides behind it;
        // pause it on every non-AR route to free GPU + camera for the UI.
        bool arShouldRun = isArRoute || splashActive;

        if (cameraInference != null)
        {
            cameraInference.inferenceEnabled = isArRoute;
        }

        // The AR cameras come back BEFORE the event: its listeners (the shark
        // spawner today) and everything that runs on the AR route after it
        // resolve Camera.main, which only ever finds an ENABLED camera. Going the
        // other way they are switched off after it, so a listener sees the AR
        // cameras enabled in both directions.
        if (useOptimizedPerformance && arShouldRun) SetScreenCamerasGated(false);

        bool enteredArRoute = false;
        if (isArRoute != IsArRouteActive)
        {
            IsArRouteActive = isArRoute;
            enteredArRoute = isArRoute;
            Diag.Event("ar_route", "active", isArRoute);
            ArRouteActiveChanged?.Invoke(isArRoute);
        }

        if (!useOptimizedPerformance) return;

        arRunning = arShouldRun;

        // The tester override is re-read on the way INTO the AR route, so a
        // sweep over adb is: write the file, leave Mergulho, come back.
        if (enteredArRoute && ReadTesterOverride(announce: false))
        {
            ResolveArRequest("override");
            RequestCameraReconcile("override");
        }

        if (!arShouldRun) SetScreenCamerasGated(true);

        if (arSession != null && arSession.enabled != arShouldRun)
        {
            // Timed because this one assignment is the whole cost of pausing or
            // resuming AR on the main thread (subsystem stop/start happens inside
            // it), and whether it is worth moving off the navigation frame is a
            // decision that needs the number from real phones.
            var toggle = System.Diagnostics.Stopwatch.StartNew();
            arSession.enabled = arShouldRun;
            toggle.Stop();
            Diag.Event("ar_session", "on", arShouldRun, "ms", toggle.Elapsed.TotalMilliseconds);

            if (arShouldRun) RequestCameraReconcile("session_on");
            else ForgetCameraState();

            sessionFeedFrames = 0;
            sessionUpAt = arShouldRun ? Time.realtimeSinceStartupAsDouble : -1.0;
            if (arShouldRun) StartFeedWatch();
        }

        // After the toggle, always: ARSession.OnDisable puts vSyncCount and
        // targetFrameRate back to what they were at its OnEnable.
        WritePacing();
    }

    /// <summary>
    /// Writes match-frame-rate, <c>QualitySettings.vSyncCount</c> and
    /// <c>Application.targetFrameRate</c> for the current state. Called at the
    /// end of every <see cref="Apply"/> (after the session toggle — see there)
    /// and again whenever the AR request or the confirmed camera rate changes.
    ///
    /// <para>With AR running and a matched request, matching is ON and the
    /// target is the camera rate known to be in effect; <c>ARSession.Update</c>
    /// then rewrites the target from the camera configuration every frame
    /// anyway. With an unmatched request (<c>RenderFps &gt; 0</c>) matching is
    /// OFF, so nothing but this method writes the target. Off the AR route
    /// matching is off and the UI pacing applies, exactly as before.</para>
    /// </summary>
    void WritePacing()
    {
        bool unmatched = UnmatchedWanted;
        if (unmatched != unmatchedInEffect)
        {
            unmatchedInEffect = unmatched;
            unmatchedSince = unmatched ? Time.realtimeSinceStartupAsDouble : -1.0;
            feedFrames = 0;
            feedReported = false;
            governor.Reset();   // its warm-up starts when the high rate actually does

            if (unmatched)
            {
                Diag.Event("ar_unmatched",
                    "render", arRequest.RenderFps,
                    "after_s", sessionUpAt >= 0.0 ? unmatchedSince - sessionUpAt : -1.0,
                    "frames", sessionFeedFrames);
            }
        }

        if (arSession != null)
        {
            arSession.matchFrameRateRequested = arRunning && !unmatched;
        }

        int arTarget = unmatched ? arRequest.RenderFps : confirmedCameraFps;
        FramePacing.Plan pacing = FramePacing.PlanFor(
            FramePacing.IsDesktopPlayer(Application.platform), arRunning, displayRefreshRate, uiTargetFrameRate, arTarget);
        QualitySettings.vSyncCount = pacing.VSyncCount;
        Application.targetFrameRate = pacing.TargetFrameRate;
    }

    // ---- Higher AR frame rate ---------------------------------------------------

    /// <summary>
    /// Re-resolves <see cref="arRequest"/> from the mode, the override, what is
    /// known about the camera, the display peak and the rung, and writes an
    /// <c>ar_fps</c> event if anything it reports changed. Returns true when the
    /// request itself changed — the caller then owes a <see cref="WritePacing"/>
    /// (unless it is inside <see cref="Apply"/>, which ends with one).
    ///
    /// <para>In a desktop player the mode counts as Off: there is no AR camera
    /// there, and an unlocked rate with vSync off is exactly the tearing
    /// <see cref="FramePacing.PlanFor(bool, bool, int, int, int)"/> avoids on
    /// its UI routes. The AR route keeps the 30 it always had.</para>
    /// </summary>
    bool ResolveArRequest(string reason)
    {
        ArFrameRate.Request next = ArFrameRate.Resolve(
            ModeForThisPlatform(), testerOverride, highCameraAvailable, displayRefreshRate, arRung);

        // The feed watchdog found that unmatched rendering shows no camera image
        // on this device: nothing but an explicit tester request may use it again
        // in this app session.
        if (unmatchedFeedBroken && !next.IsMatched &&
            testerOverride.Kind != ArFrameRate.OverrideKind.Explicit)
        {
            next = ArFrameRate.Request.Base;
        }

        bool changed = !next.Equals(arRequest);
        if (changed)
        {
            if (next.CameraFps != arRequest.CameraFps)
            {
                // A different camera rate is a new job for the reconcile.
                cameraReconcileDone = false;
                configurationSetIssued = false;
                configurationSets = 0;
            }
            arRequest = next;
            governor.Reset();
        }

        ReportArFps(reason, null);
        return changed;
    }

    ArFrameRateMode ModeForThisPlatform() =>
        FramePacing.IsDesktopPlayer(Application.platform) ? ArFrameRateMode.Off : arFrameRate;

    /// <summary>
    /// Reads the tester override, <c>ar_frame_rate.txt</c> in
    /// <c>Application.persistentDataPath</c> (see
    /// <see cref="ArFrameRate.ParseOverride"/> for what it may contain), and
    /// returns true when it differs from the one in force. Honoured in tester
    /// and development builds only; a missing, unreadable or unparseable file
    /// is "no override". Called from Start and on entering the AR route — never
    /// per frame.
    /// </summary>
    /// <param name="announce">Log the file's full path once (Start does): the
    /// person about to write it over adb needs to know where it goes on this
    /// phone, and the line lands in the diagnostics log too.</param>
    bool ReadTesterOverride(bool announce)
    {
        ArFrameRate.Override next = ArFrameRate.Override.None;

        if (DiagnosticsBuild.Enabled || Debug.isDebugBuild)
        {
            try
            {
                string path = Path.Combine(Application.persistentDataPath, ArFrameRate.OverrideFileName);
                bool exists = File.Exists(path);
                if (exists) next = ArFrameRate.ParseOverride(File.ReadAllText(path));
                if (announce)
                {
                    Debug.Log("[ScreenManager] AR frame-rate override file: " + path +
                              (exists ? (next.Kind == ArFrameRate.OverrideKind.None ? " (present, not understood)" : " (present)") : " (absent)"));
                }
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[ScreenManager] " + ArFrameRate.OverrideFileName + " could not be read: " + e.Message);
            }
        }

        if (next.Equals(testerOverride)) return false;
        testerOverride = next;
        return true;
    }

    void OnArSessionStateChanged(ARSessionStateChangedEventArgs args)
    {
        // Raised from inside ARSession.Update; the work is left to our own Update.
        if (args.state >= ARSessionState.SessionInitializing && !cameraReconcileDone) RequestCameraReconcile("session");
    }

    /// <summary>
    /// Asks for the camera configuration to be brought in line with
    /// <see cref="arRequest"/>. The work happens in <see cref="Update"/>, on
    /// this frame or the following ones; asking again while one is pending only
    /// refills its frame budget.
    /// </summary>
    void RequestCameraReconcile(string reason)
    {
        if (!started || !useOptimizedPerformance || !arRunning) return;

        if (reconcileFramesLeft <= 0)
        {
            reconcileReason = reason;
            reconcileFailureReported = false;
        }
        reconcileFramesLeft = MaxReconcileFrames;
    }

    /// <summary>The session is going down: whatever was known about the camera
    /// has to be learnt again when it comes back.</summary>
    void ForgetCameraState()
    {
        confirmedCameraFps = ArFrameRate.BaseCameraFps;
        reconcileFramesLeft = 0;
        cameraReconcileDone = false;
        configurationSetIssued = false;
        configurationSets = 0;
        pendingSetMs = -1.0;
    }

    /// <summary>
    /// One step of a pending reconcile. Three outcomes: settled (the camera is
    /// at the wanted rate, or as close as this device gets), not yet (retry on
    /// the next frame, up to <see cref="MaxReconcileFrames"/>), or given up
    /// until the next trigger. Every outcome that changes what <c>ar_fps</c>
    /// reports writes that event.
    /// </summary>
    void StepCameraReconcile()
    {
        if (!arRunning || arSession == null || !arSession.enabled)
        {
            reconcileFramesLeft = 0;
            return;
        }

        // Availability check, install, the first session update: the camera
        // cannot answer before those. Wait without spending the frame budget —
        // if AR turns out to be unsupported the session disables itself and the
        // check above ends this.
        if (ARSession.state < ARSessionState.SessionInitializing) return;

        ArFrameRate.Request requestBefore = arRequest;
        int cameraFpsBefore = confirmedCameraFps;

        string problem;
        bool threw = false;
        try
        {
            problem = TryReconcileCamera();
        }
        catch (System.Exception e)
        {
            // The configuration setter throws InvalidOperationException while a
            // CPU image is still out or the session is not valid, and
            // ArgumentException for a configuration it does not know.
            problem = e.GetType().Name;
            threw = true;
        }

        if (!arRequest.Equals(requestBefore) || confirmedCameraFps != cameraFpsBefore) WritePacing();

        // A camera reconfiguration stalls a few frames; that is not the phone being slow.
        if (pendingSetMs >= 0.0) governor.Reset();

        if (problem == null)
        {
            reconcileFramesLeft = 0;
            cameraReconcileDone = true;
            configurationSetIssued = false;
            ReportArFps(reconcileReason, null);
            return;
        }

        reconcileFramesLeft--;
        if (reconcileFramesLeft <= 0 || problem == SetLimitProblem)
        {
            reconcileFramesLeft = 0;
            if (threw) configurationSets++;   // a whole run of refusals counts as one attempt

            // A change that never showed up, or the cap: nothing a later state
            // change could improve. An empty list or a refusal may just have
            // been too early, so those are tried again when the state moves.
            cameraReconcileDone = problem == SetLimitProblem || problem == UnconfirmedProblem;
            ReportArFps(reconcileReason, problem == SetLimitProblem ? problem : "gave_up:" + problem);
        }
        else if (threw && !reconcileFailureReported)
        {
            // The first refusal of a run is worth a line; the next 119 are not.
            reconcileFailureReported = true;
            ReportArFps(reconcileReason, problem);
        }
    }

    /// <summary>
    /// Reads the configuration list and the current configuration and, when a
    /// better one for the wanted camera rate exists, switches to it. Returns
    /// null when the camera is settled, else a short word for what is in the
    /// way. Throws whatever the configuration setter throws.
    /// </summary>
    string TryReconcileCamera()
    {
        ARCameraManager manager = FindCameraManager();
        if (manager == null) return "no_camera";

        NativeArray<XRCameraConfiguration> configurations = manager.GetConfigurations(Allocator.Temp);
        try
        {
            XRCameraConfiguration? current = manager.currentConfiguration;
            if (configurations.Length == 0 || !current.HasValue) return "no_configs";   // empty until the session is up

            cameraConfigs.Clear();
            for (int i = 0; i < configurations.Length; i++) cameraConfigs.Add(ToPlain(configurations[i]));
            ArFrameRate.CameraConfig active = ToPlain(current.Value);

            NoteCameraConfigurations(active);   // may re-resolve arRequest

            int pick = ArFrameRate.PickConfiguration(cameraConfigs, active, arRequest.CameraFps);
            if (pick < 0)
            {
                // Already there — or there is no such configuration, and this is as far as it goes.
                confirmedCameraFps = active.Fps > 0 ? active.Fps : ArFrameRate.BaseCameraFps;
                return null;
            }

            if (configurationSetIssued) return UnconfirmedProblem;
            if (configurationSets >= MaxConfigurationSets) return SetLimitProblem;

            // Timed for the same reason the session toggle is: this is main-thread
            // time on a frame the user may be looking at.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                manager.currentConfiguration = configurations[pick];
            }
            finally
            {
                watch.Stop();
                pendingSetMs = watch.Elapsed.TotalMilliseconds;
            }

            configurationSetIssued = true;
            configurationSets++;

            // Read it back rather than trust the call: "confirmed" means the
            // session says so.
            XRCameraConfiguration? after = manager.currentConfiguration;
            if (!after.HasValue) return UnconfirmedProblem;

            ArFrameRate.CameraConfig result = ToPlain(after.Value);
            if (ArFrameRate.PickConfiguration(cameraConfigs, result, arRequest.CameraFps) >= 0) return UnconfirmedProblem;

            confirmedCameraFps = result.Fps > 0 ? result.Fps : ArFrameRate.BaseCameraFps;
            return null;
        }
        finally
        {
            configurations.Dispose();
        }
    }

    /// <summary>
    /// The list has been read: remember whether a 60 fps configuration of the
    /// current image size exists (that list IS the device detection — ARCore
    /// only offers one on phones Google certified for it), and write the
    /// <c>ar_camera_configs</c> event the first time.
    /// </summary>
    void NoteCameraConfigurations(ArFrameRate.CameraConfig active)
    {
        if (!cameraConfigsReported && Diag.IsRecording)
        {
            cameraConfigsReported = true;
            Diag.Event("ar_camera_configs",
                "count", cameraConfigs.Count,
                "list", ArFrameRate.Describe(cameraConfigs),
                "current", ArFrameRate.Describe(active));
        }

        bool high = ArFrameRate.HasHighConfiguration(cameraConfigs, active);
        if (high == highCameraAvailable) return;

        highCameraAvailable = high;
        ResolveArRequest(reconcileReason);
    }

    static ArFrameRate.CameraConfig ToPlain(XRCameraConfiguration configuration)
    {
        return new ArFrameRate.CameraConfig(
            configuration.width, configuration.height,
            configuration.framerate ?? 0, (int)configuration.depthSensorSupported);
    }

    /// <summary>
    /// A camera manager to talk to the camera subsystem through. Looked up at
    /// runtime instead of serialized. The scene still holds two
    /// <c>ARCameraManager</c> components (the real one on <c>Main Camera</c>
    /// and an orphan on <c>XR Origin</c>, DISABLED since 2026-12-14); they share
    /// the one subsystem, so any with a subsystem does, an enabled one
    /// preferred. Null in the editor without an XR loader.
    /// </summary>
    ARCameraManager FindCameraManager()
    {
        if (cameraManager != null && cameraManager.subsystem != null) return cameraManager;

        cameraManager = null;
        ARCameraManager[] managers = FindObjectsByType<ARCameraManager>(FindObjectsSortMode.None);
        foreach (ARCameraManager candidate in managers)
        {
            if (candidate.subsystem == null) continue;
            if (candidate.isActiveAndEnabled)
            {
                cameraManager = candidate;
                break;
            }
            if (cameraManager == null) cameraManager = candidate;
        }
        return cameraManager;
    }

    /// <summary>Seconds after unmatched rendering takes effect before the feed
    /// watchdog judges.</summary>
    private const double FeedWatchGraceSeconds = 2.0;

    /// <summary>Camera frames that must have been drawn since the AR session
    /// came up before rendering goes unmatched: half a second of a flowing
    /// 30 fps feed.</summary>
    private const int FeedFramesBeforeUnmatched = 15;

    /// <summary>
    /// True when an unmatched request (<c>RenderFps &gt; 0</c>) should be in
    /// effect RIGHT NOW: on the AR route, with the session running, and only
    /// once the camera feed is flowing.
    ///
    /// <para><b>Why not from the first frame — a precaution, NOT a measured
    /// need.</b> This rule was added on 2026-12-14 to explain a 2.5-3.6 s freeze
    /// on entering the AR route, which the same day turned out to be the sea
    /// detector's first classification of the app session (see
    /// <c>SeaDetector.warmUpOnStart</c>) — it happened on the first visit only,
    /// and the comparison that blamed unmatched rendering had put the unmatched
    /// run first. Whether resuming the session with match-frame-rate already
    /// off costs anything has therefore never been measured in isolation. The
    /// rule is kept because it is cheap (a visit runs matched for 0.9-1.0 s on
    /// a Galaxy S25) and because it makes the feed watchdog meaningful: the
    /// camera image has been seen flowing before the switch. Behind the splash
    /// AR stays matched: nothing on screen moves there.</para>
    /// </summary>
    bool UnmatchedWanted =>
        IsArRouteActive && arRunning && !arRequest.IsMatched &&
        sessionFeedFrames >= FeedFramesBeforeUnmatched;

    /// <summary>Seconds without a camera frame, after the grace, that count as
    /// "the camera image is not reaching the screen". The camera delivers 30 a
    /// second; this is 60 missed in a row.</summary>
    private const double FeedSilenceSeconds = 2.0;

    /// <summary>
    /// Safety net for unmatched rendering (<c>RenderFps &gt; 0</c>): makes sure
    /// the camera image still reaches the screen, and drops back to the matched
    /// 30 for the rest of the app session if it does not.
    ///
    /// <para><b>Why it exists.</b> <c>ARCameraBackground</c> draws the camera
    /// image only after ITS <c>ARCameraManager</c> has raised
    /// <c>frameReceived</c>, and with match-frame-rate off the native plugin
    /// appears to serve only ONE manager per frame (inferred from behaviour; the
    /// native side is closed). Seen on device 2026-12-14 (Galaxy S25): with a
    /// second ARCameraManager in the scene the AR view stayed a flat grey while
    /// tracking, the CPU image and the sea detector — all wired to the OTHER
    /// manager — carried on, and nothing in the logs said so. With the
    /// duplicate switched off the image came back, and the remaining manager
    /// gets the event on every RENDERED frame (117 in 2 s at 57 fps), not once
    /// per camera frame. That
    /// scene bug is fixed, but "Auto" ships to every phone and a blank camera is
    /// the one failure this feature must never leave on screen, whatever its
    /// cause on some other device.</para>
    ///
    /// <para>It watches the manager that sits next to the ARCameraBackground,
    /// and only while unmatched rendering is actually in effect (which is only
    /// ever after the feed was seen flowing — see <see cref="UnmatchedWanted"/>),
    /// so silence here means the switch itself stopped the image. An explicit
    /// tester request
    /// (<c>cam=… render=…</c>) is watched and reported too, but never
    /// overridden.</para>
    /// </summary>
    void TickFeedWatchdog()
    {
        if (!unmatchedInEffect || unmatchedFeedBroken || feedManager == null) return;

        double now = Time.realtimeSinceStartupAsDouble;
        if (now - unmatchedSince < FeedWatchGraceSeconds) return;

        if (!feedReported)
        {
            // Once per unmatched spell: how many frameReceived events the background's
            // manager got during the grace. Healthy = about the RENDER rate (the
            // event fires per rendered frame when unmatched, measured); near
            // zero = the image is not being drawn.
            feedReported = true;
            Diag.Event("ar_feed",
                "frames", feedFrames,
                "seconds", now - unmatchedSince,
                "render", arRequest.RenderFps);
        }

        double silence = now - System.Math.Max(lastFeedFrameAt, unmatchedSince);
        if (silence < FeedSilenceSeconds) return;

        unmatchedFeedBroken = true;
        Diag.Event("ar_fps_fallback",
            "reason", "no_camera_frames",
            "render", arRequest.RenderFps,
            "frames", feedFrames,
            "silence_s", silence);
        Debug.LogWarning("[ScreenManager] No camera frame reached the AR background for " +
                         silence.ToString("0.0") + " s while rendering unmatched at " + arRequest.RenderFps +
                         " fps. Falling back to the camera-matched 30 fps for this app session.");

        if (ResolveArRequest("fallback")) WritePacing();
        RequestCameraReconcile("fallback");
    }

    void StartFeedWatch()
    {
        if (feedManager != null) return;

        // The manager whose frames are drawn is the one beside the
        // ARCameraBackground. Looked up at runtime so nothing needs wiring.
        ARCameraBackground background = FindFirstObjectByType<ARCameraBackground>();
        if (background == null) return;

        feedManager = background.GetComponent<ARCameraManager>();
        if (feedManager != null) feedManager.frameReceived += OnFeedFrame;
    }

    void StopFeedWatch()
    {
        if (feedManager != null) feedManager.frameReceived -= OnFeedFrame;
        feedManager = null;
    }

    void OnFeedFrame(ARCameraFrameEventArgs args)
    {
        // Raised from inside ARCameraManager.Update; only counted here — our own
        // Update acts on it.
        lastFeedFrameAt = Time.realtimeSinceStartupAsDouble;
        feedFrames++;
        sessionFeedFrames++;
    }

    /// <summary>
    /// Feeds the governor while it has something to judge: unmatched rendering
    /// actually in effect (so the AR route on screen with the feed flowing,
    /// never the splash) and Auto in force. When it reports two slow windows in
    /// a row the rung goes down by one; the request change restarts the
    /// governor, so the next rung gets its own warm-up. On the last rung (Off)
    /// there is nothing left to watch.
    /// </summary>
    void TickGovernor()
    {
        bool watching = unmatchedInEffect &&
                        ArFrameRate.IsGoverned(ModeForThisPlatform(), testerOverride);
        if (!watching)
        {
            governor.Reset();
            return;
        }

        int target = arRequest.RenderFps;
        if (!governor.Tick(Time.realtimeSinceStartupAsDouble, target)) return;

        double measured = governor.LastWindowFps;
        arRung = ArFrameRate.EffectiveRung(ModeForThisPlatform(), testerOverride, displayRefreshRate, arRung) + 1;

        Diag.Event("ar_fps_demoted",
            "fps", measured,
            "target", target,
            "from", target,
            "to", ArFrameRate.RungRenderFps(displayRefreshRate, arRung));   // 0 = the Off rung, 30 matched

        ResolveArRequest("demoted");
        WritePacing();
        RequestCameraReconcile("demoted");   // the camera rate may differ on the new rung
    }

    /// <summary>
    /// Writes the <c>ar_fps</c> event — when something it reports differs from
    /// the last one written, or a configuration change was just made (its
    /// <c>ms</c> is then included). <paramref name="error"/> is the reconcile's
    /// problem, if any.
    /// </summary>
    void ReportArFps(string reason, string error)
    {
        double setMs = pendingSetMs;
        pendingSetMs = -1.0;

        string mode = ArFrameRate.Label(ModeForThisPlatform(), testerOverride);
        int rung = ArFrameRate.EffectiveRung(ModeForThisPlatform(), testerOverride, displayRefreshRate, arRung);

        bool changed = !arFpsReported ||
                       mode != reportedMode ||
                       error != reportedError ||
                       arRequest.CameraFps != reportedCameraWanted ||
                       confirmedCameraFps != reportedCameraFps ||
                       arRequest.RenderFps != reportedRenderFps ||
                       rung != reportedRung ||
                       displayRefreshRate != reportedPeak ||
                       highCameraAvailable != reportedHighAvailable;
        if (!changed && setMs < 0.0) return;

        arFpsReported = true;
        reportedMode = mode;
        reportedError = error;
        reportedCameraWanted = arRequest.CameraFps;
        reportedCameraFps = confirmedCameraFps;
        reportedRenderFps = arRequest.RenderFps;
        reportedRung = rung;
        reportedPeak = displayRefreshRate;
        reportedHighAvailable = highCameraAvailable;

        Diag.Event("ar_fps",
            "mode", mode,
            "cam_want", arRequest.CameraFps,
            "cam_got", confirmedCameraFps,
            "render", arRequest.RenderFps,
            "rung", rung,
            "peak", displayRefreshRate,
            "high_avail", highCameraAvailable,
            "reason", reason ?? "",
            setMs >= 0.0 ? "ms" : null, setMs,
            error != null ? "err" : null, error);
    }

    // ---- Camera gate ----------------------------------------------------------

    /// <summary>
    /// Closes (<paramref name="gated"/> true) or opens the camera gate. Does
    /// nothing when it is already in that state, so the scene is searched once
    /// per visit to the UI, not on every route change.
    ///
    /// <para>Closing: every enabled Camera that renders to the screen
    /// (<c>targetTexture == null</c>) is disabled and remembered, and the
    /// backdrop takes over. The search runs at that moment rather than being
    /// cached, so it sees the scene as it is — including any camera no
    /// serialized field points at (a model that imports its own, the orphan on
    /// <c>XR Origin</c> should someone re-enable it). Opening: the
    /// backdrop goes off and exactly the remembered cameras come back.</para>
    /// </summary>
    void SetScreenCamerasGated(bool gated)
    {
        if (gated == screenCamerasGated) return;
        screenCamerasGated = gated;

        if (gated)
        {
            Camera backdrop = EnsureBackdropCamera();

            gatedCameras.Clear();
            Camera[] cameras = FindObjectsByType<Camera>(FindObjectsSortMode.None);
            foreach (Camera sceneCamera in cameras)
            {
                if (sceneCamera == backdrop) continue;
                if (!sceneCamera.enabled) continue;
                if (sceneCamera.targetTexture != null) continue;   // off-screen (the species viewer): not ours
                sceneCamera.enabled = false;
                gatedCameras.Add(sceneCamera);
            }

            backdrop.enabled = true;
        }
        else
        {
            if (backdropCamera != null) backdropCamera.enabled = false;

            foreach (Camera sceneCamera in gatedCameras)
            {
                if (sceneCamera != null) sceneCamera.enabled = true;   // null = destroyed meanwhile
            }
            gatedCameras.Clear();
        }
    }

    /// <summary>
    /// The camera that renders on UI routes: a clear to opaque black and nothing
    /// else. Created on first use, on this GameObject (no scene edit, no wrapper
    /// object), and left disabled until the gate closes.
    ///
    /// <para>Everything expensive is switched off explicitly rather than left to
    /// the pipeline asset's defaults, which are tuned for the AR camera: no HDR
    /// (it forces an intermediate render target) and no MSAA, no post-processing
    /// or anti-aliasing pass, no shadow pass, no depth or opaque texture copy. A culling mask of 0 means there is nothing to cull, draw or
    /// batch.</para>
    /// </summary>
    Camera EnsureBackdropCamera()
    {
        if (backdropCamera != null) return backdropCamera;

        Camera backdrop = gameObject.AddComponent<Camera>();
        backdrop.enabled = false;
        backdrop.clearFlags = CameraClearFlags.SolidColor;
        backdrop.backgroundColor = Color.black;   // alpha 1
        backdrop.cullingMask = 0;
        backdrop.allowHDR = false;
        backdrop.allowMSAA = false;
        backdrop.useOcclusionCulling = false;
        backdrop.depth = BackdropDepth;

        UniversalAdditionalCameraData urp = backdrop.GetUniversalAdditionalCameraData();
        urp.renderPostProcessing = false;
        urp.antialiasing = AntialiasingMode.None;
        urp.renderShadows = false;
        urp.requiresDepthOption = CameraOverrideOption.Off;
        urp.requiresColorOption = CameraOverrideOption.Off;
        urp.stopNaN = false;
        urp.dithering = false;

        backdropCamera = backdrop;
        return backdrop;
    }
}
