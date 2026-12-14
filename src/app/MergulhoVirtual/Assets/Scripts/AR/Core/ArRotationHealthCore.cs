using UnityEngine;

/// <summary>
/// The arithmetic behind <see cref="ArRotationHealthLog"/>: compares how far
/// ARCore says the camera ROTATED over one second with how far the IMU says the
/// phone rotated over the same second.
///
/// Only rotation ANGLES are compared, never orientations. The angle between two
/// samples of the same stream does not depend on which axis convention that
/// stream uses (a fixed change of frame on either side cancels out), so nothing
/// here converts the IMU quaternion into Unity camera space.
///
/// Engine-free by contract (Quaternion/Mathf only): the caller reads the sensors
/// once per second and does the logging.
/// </summary>
internal sealed class ArRotationHealthCore
{
    /// <summary>Samples (seconds) per reported window.</summary>
    public const int WindowSeconds = 10;

    /// <summary>IMU rotation below this over one second = "the phone barely rotated".</summary>
    public const float StillImuDeg = 2f;

    /// <summary>ARCore rotation below this over one second = "ARCore's rotation did not move".</summary>
    public const float FrozenArDeg = 0.05f;

    /// <summary>…while the IMU rotated more than this = ARCore's rotation is frozen.</summary>
    public const float FrozenImuDeg = 3f;

    /// <summary>A mismatch above this in a still second raises an immediate warning.</summary>
    public const float StillMismatchWarnDeg = 2f;

    public struct Second
    {
        /// <summary>False for the sample that only seeds the reference (no deltas yet).</summary>
        public bool valid;
        public float arDeltaDeg, imuDeltaDeg, mismatchDeg;
        /// <summary>The IMU rotated less than <see cref="StillImuDeg"/>.</summary>
        public bool imuStill;
        /// <summary>ARCore's rotation held while the IMU rotated.</summary>
        public bool arFrozen;
        public bool tracking;
        /// <summary>The previous sample was tracking and this one is not.</summary>
        public bool leftTracking;
        /// <summary>A still second whose mismatch exceeds <see cref="StillMismatchWarnDeg"/>.</summary>
        public bool stillMismatchAlarm;
    }

    public struct Window
    {
        public int seconds, stillSeconds, notTrackingSeconds, frozenSeconds;
        public float maxMismatchDeg;
        /// <summary>Max mismatch among the still seconds; 0 when there were none.</summary>
        public float maxStillMismatchDeg;
    }

    Quaternion prevAr, prevImu;
    bool hasPrev, prevTracking;
    Window window;

    /// <summary>True once <see cref="WindowSeconds"/> valid seconds have accumulated.</summary>
    public bool WindowComplete => window.seconds >= WindowSeconds;

    /// <summary>The window as accumulated so far (not cleared).</summary>
    public Window Current => window;

    /// <summary>Forget the reference sample, so the next one only re-seeds instead
    /// of reading a gap (session paused, sensor lost, app backgrounded) as one
    /// second of rotation. The accumulated window is kept.</summary>
    public void Interrupt() => hasPrev = false;

    /// <summary>Forget everything.</summary>
    public void Reset()
    {
        hasPrev = false;
        window = default;
    }

    /// <summary>Returns the accumulated window and starts a new one.</summary>
    public Window TakeWindow()
    {
        Window w = window;
        window = default;
        return w;
    }

    /// <summary>Feed one once-per-second sample.</summary>
    /// <param name="arRotation">ARCore's camera rotation.</param>
    /// <param name="imuAttitude">The IMU's own attitude, in whatever convention it uses.</param>
    /// <param name="sessionTracking"><c>ARSession.state == SessionTracking</c>.</param>
    public Second AddSample(Quaternion arRotation, Quaternion imuAttitude, bool sessionTracking)
    {
        var s = new Second { tracking = sessionTracking };

        if (hasPrev)
        {
            s.valid = true;
            s.arDeltaDeg = AngleDeg(prevAr, arRotation);
            s.imuDeltaDeg = AngleDeg(prevImu, imuAttitude);
            s.mismatchDeg = Mathf.Abs(s.arDeltaDeg - s.imuDeltaDeg);
            s.imuStill = s.imuDeltaDeg < StillImuDeg;
            s.arFrozen = s.arDeltaDeg < FrozenArDeg && s.imuDeltaDeg > FrozenImuDeg;
            s.leftTracking = prevTracking && !sessionTracking;
            s.stillMismatchAlarm = s.imuStill && s.mismatchDeg > StillMismatchWarnDeg;

            window.seconds++;
            if (s.mismatchDeg > window.maxMismatchDeg) window.maxMismatchDeg = s.mismatchDeg;
            if (s.imuStill)
            {
                window.stillSeconds++;
                if (s.mismatchDeg > window.maxStillMismatchDeg) window.maxStillMismatchDeg = s.mismatchDeg;
            }
            if (!sessionTracking) window.notTrackingSeconds++;
            if (s.arFrozen) window.frozenSeconds++;
        }

        prevAr = arRotation;
        prevImu = imuAttitude;
        prevTracking = sessionTracking;
        hasPrev = true;
        return s;
    }

    /// <summary>
    /// Angle in degrees between two rotations. Deliberately NOT
    /// <c>Quaternion.Angle</c>: that goes through acos(dot) and snaps everything
    /// under ≈0.16° to zero, which would make the 0.05° "frozen" threshold
    /// meaningless and blur small still-second mismatches. atan2 on the relative
    /// rotation's vector part stays accurate down to ~1e-5°.
    /// </summary>
    internal static float AngleDeg(Quaternion a, Quaternion b)
    {
        Quaternion d = Quaternion.Inverse(a) * b;
        float v = Mathf.Sqrt(d.x * d.x + d.y * d.y + d.z * d.z);
        return 2f * Mathf.Atan2(v, Mathf.Abs(d.w)) * Mathf.Rad2Deg;
    }
}
