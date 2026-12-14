using System.Globalization;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR.ARFoundation;

/// <summary>
/// Field diagnostic for the SeaLocked view mode, which bets that ARCore's
/// ROTATION stays trustworthy in front of waves even though its position does
/// not. Once per second it compares how far ARCore's camera rotated with how far
/// the IMU's own attitude rotated, and logs a summary every
/// <see cref="ArRotationHealthCore.WindowSeconds"/> seconds:
///
/// <code>[ArRotationHealth] mode=SeaLocked seconds=10 maxMismatch=0.31deg
///   maxStillMismatch=0.08deg stillSeconds=6 notTrackingSeconds=0 frozenSeconds=0
///   state=SessionTracking reason=None</code>
///
/// plus an immediate warning (at most one per 5 s) when ARCore's rotation moved
/// more than 2° in a second where the phone barely rotated, or when the session
/// leaves SessionTracking.
///
/// How to read it: <c>maxStillMismatch</c> is the clean signal ("the phone did
/// not rotate — did ARCore's rotation move anyway?"). <c>maxMismatch</c> also
/// covers seconds of fast rotation, where ARCore's pose (stamped at the camera
/// frame) and the IMU reading are a few tens of ms apart and a degree or so of
/// disagreement is expected. A screen auto-rotation shows up as one large
/// mismatch in both.
///
/// Only rotation angles are compared — the IMU quaternion is never converted
/// into Unity camera space (see <see cref="ArRotationHealthCore"/>).
///
/// Runs in development builds, in tester builds (<see cref="DiagnosticsBuild.Enabled"/>)
/// and with <see cref="forceEnabled"/>, while an ARSession exists and is enabled. Inert without an attitude sensor, which is
/// the editor's case. Lives on <c>ARStabilization</c>; the camera comes from the
/// sibling <see cref="SpuriousMotionGate"/>.
/// </summary>
public class ArRotationHealthLog : MonoBehaviour
{
    const float SampleIntervalSeconds = 1f;
    const float WarningIntervalSeconds = 5f;

    [Tooltip("Run in plain release builds too. Development builds and diagnostics (tester) builds always run it.")]
    public bool forceEnabled = false;

    readonly ArRotationHealthCore core = new ArRotationHealthCore();

    Transform arCamera;
    ArViewModeController viewMode;
    ARSession session;
    AttitudeSensor imu;

    float sampleTimer;
    float lastWarningTime = float.NegativeInfinity;
    bool reportedSensor;
    bool reportedNoCamera;

    void Start()
    {
        var gate = GetComponent<SpuriousMotionGate>();
        arCamera = gate != null ? gate.arCamera : null;
        viewMode = GetComponent<ArViewModeController>();
    }

    // A backgrounded app resumes with a gap that is not one second of rotation.
    void OnApplicationPause(bool paused) => core.Interrupt();

    void Update()
    {
        // Tester builds are release builds: they run this through the diagnostics
        // flag, and the lines land in the recorder's log stream.
        if (!forceEnabled && !Debug.isDebugBuild && !DiagnosticsBuild.Enabled) return;

        sampleTimer += Time.unscaledDeltaTime;
        if (sampleTimer < SampleIntervalSeconds) return;
        sampleTimer = 0f;

        if (arCamera == null)
        {
            if (!reportedNoCamera)
            {
                reportedNoCamera = true;
                Debug.LogWarning("[ArRotationHealth] Inert: no sibling SpuriousMotionGate with arCamera assigned.");
            }
            return;
        }

        if (session == null) session = FindFirstObjectByType<ARSession>();
        if (session == null || !session.enabled)
        {
            core.Interrupt();
            return;
        }

        if (!TryReadImuAttitude(out Quaternion imuAttitude))
        {
            core.Interrupt();
            return;
        }

        bool tracking = ARSession.state == ARSessionState.SessionTracking;
        // localRotation = ARCore's session-space rotation, exactly as the
        // TrackedPoseDriver wrote it (the same in both view modes).
        ArRotationHealthCore.Second second = core.AddSample(arCamera.localRotation, imuAttitude, tracking);
        if (!second.valid) return;

        if ((second.stillMismatchAlarm || second.leftTracking) &&
            Time.unscaledTime - lastWarningTime >= WarningIntervalSeconds)
        {
            lastWarningTime = Time.unscaledTime;
            Debug.LogWarning(FormatWarning(second));
        }

        if (core.WindowComplete) Debug.Log(FormatWindow(core.TakeWindow()));
    }

    // ----------------------------------------------------------------- sensor

    bool TryReadImuAttitude(out Quaternion attitude)
    {
        attitude = Quaternion.identity;

        if (imu == null || !imu.added) imu = ResolveImu();
        if (imu == null) return false;

        Quaternion q = imu.attitude.ReadValue();
        // All zeros until the sensor has delivered its first sample.
        if (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w < 0.5f) return false;

        attitude = q;
        return true;
    }

    AttitudeSensor ResolveImu()
    {
        AttitudeSensor sensor = null;
#if UNITY_EDITOR || UNITY_ANDROID
        // The GAME rotation vector fuses gyro + accelerometer only. The plain
        // rotation vector also uses the magnetometer, whose corrections would
        // show up here as rotation the phone never made. The class only exists
        // in the editor and on Android (the project also builds for Windows).
        sensor = InputSystem.GetDevice<UnityEngine.InputSystem.Android.AndroidGameRotationVector>();
#endif
        if (sensor == null) sensor = AttitudeSensor.current;

        if (sensor == null)
        {
            if (!reportedSensor)
            {
                reportedSensor = true;
                Debug.Log("[ArRotationHealth] No attitude sensor — rotation health logging is idle (expected in the editor).");
            }
            return null;
        }

        // Through SensorShare, not InputSystem.EnableDevice directly: the
        // diagnostics recorder's AR sampler reads the same sensor and releases it
        // when the AR route closes. This component never releases its hold, so
        // the sensor stays on for as long as it did before.
        SensorShare.Acquire(sensor);
        Debug.Log($"[ArRotationHealth] IMU attitude source: {sensor.name} ({sensor.layout}).");
        reportedSensor = true;
        return sensor;
    }

    // ---------------------------------------------------------------- output

    string ModeLabel => viewMode != null ? viewMode.Mode.ToString() : "n/a";

    string FormatWindow(ArRotationHealthCore.Window w)
    {
        string still = w.stillSeconds > 0 ? Deg(w.maxStillMismatchDeg) : "n/a";
        return $"[ArRotationHealth] mode={ModeLabel} seconds={w.seconds} " +
               $"maxMismatch={Deg(w.maxMismatchDeg)} maxStillMismatch={still} stillSeconds={w.stillSeconds} " +
               $"notTrackingSeconds={w.notTrackingSeconds} frozenSeconds={w.frozenSeconds} " +
               $"state={ARSession.state} reason={ARSession.notTrackingReason}";
    }

    string FormatWarning(ArRotationHealthCore.Second s)
    {
        string what = s.leftTracking
            ? "session left SessionTracking"
            : "ARCore rotation moved while the phone barely rotated";
        return $"[ArRotationHealth] {what}: arDelta={Deg(s.arDeltaDeg)} imuDelta={Deg(s.imuDeltaDeg)} " +
               $"mismatch={Deg(s.mismatchDeg)} mode={ModeLabel} " +
               $"state={ARSession.state} reason={ARSession.notTrackingReason}";
    }

    static string Deg(float degrees) => degrees.ToString("F2", CultureInfo.InvariantCulture) + "deg";
}
