using System.Reflection;
using NUnit.Framework;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>
/// Tests for the AR wave-drift mitigation: <see cref="StillnessCore"/> (IMU
/// stillness decision), <see cref="MotionGateCore"/> (counter-shift arithmetic)
/// and the two MonoBehaviour shells that wrap them.
///
/// The StillnessCore goldens are hard-coded on purpose: they pin the shipped
/// behaviour, including the per-frame EMA. If one fails, the decision changed —
/// that is a shipped-app change that needs re-tuning on a device, not a refactor.
/// </summary>
public class ArStabilizationTests
{
    const float Dt30 = 1f / 30f;

    // =====================================================================
    // Deterministic input sequences (the goldens below depend on them
    // bit-for-bit — do not edit the generators without re-capturing).
    // =====================================================================

    /// <summary>Deterministic xorshift PRNG — the same sequence on every machine and
    /// every Unity version (UnityEngine.Random is not contractually stable).</summary>
    sealed class Rng
    {
        uint s;
        public Rng(int seed) { s = seed == 0 ? 0x9E3779B9u : (uint)seed; }

        public uint NextUInt()
        {
            s ^= s << 13; s ^= s >> 17; s ^= s << 5;
            return s;
        }

        /// <summary>Uniform in [0,1).</summary>
        public float Next01() => (NextUInt() >> 8) * (1f / 16777216f);

        /// <summary>Uniform in [min,max).</summary>
        public float Range(float min, float max) => min + (max - min) * Next01();

        /// <summary>Approximately standard-normal (sum of 4 uniforms, Irwin–Hall).</summary>
        public float NextGaussian()
        {
            float sum = Next01() + Next01() + Next01() + Next01();
            return (sum - 2f) * 1.7320508f;
        }
    }

    struct ImuSample
    {
        public float dt, gyro, accel;
        public bool hasAccel;
    }

    /// <summary>
    /// 900 frames (~30 s at 30 Hz) that cross every branch of the stillness
    /// hysteresis: quiet-with-tremor, loud bursts, and the band in between.
    /// </summary>
    static ImuSample[] ImuSequence(int seed = 20260928, int frames = 900)
    {
        var rng = new Rng(seed);
        var result = new ImuSample[frames];
        for (int i = 0; i < frames; i++)
        {
            float t = i / 30f;
            // Three regimes so loud / quiet / hysteresis-band all get exercised.
            bool loudPhase = (i / 150) % 3 == 1;
            bool bandPhase = (i / 150) % 3 == 2;
            float baseGyro = loudPhase ? 0.9f : bandPhase ? 0.15f : 0.04f;
            float baseAcc = loudPhase ? 0.25f : bandPhase ? 0.035f : 0.008f;
            result[i] = new ImuSample
            {
                dt = i % 97 == 0 ? 1f / 60f : 1f / 30f,   // an occasional short frame
                gyro = Mathf.Max(0f, baseGyro + 0.03f * Mathf.Sin(t * 7.3f) + 0.02f * rng.NextGaussian()),
                accel = Mathf.Max(0f, baseAcc + 0.01f * Mathf.Sin(t * 11.1f) + 0.005f * rng.NextGaussian()),
                hasAccel = i < frames - 120,   // last 120 frames: gyro-only fallback
            };
        }
        return result;
    }

    struct GateSample
    {
        public Vector3 camDelta;   // tracker-reported camera motion this frame
        public bool isStill;
    }

    /// <summary>
    /// 600 frames crossing every gate branch: sub-minDelta noise, ordinary
    /// phantom drift, large single-frame jumps, and motion while the IMU reports
    /// movement.
    /// </summary>
    static GateSample[] GateSequence(int seed = 777, int frames = 600)
    {
        var rng = new Rng(seed);
        var result = new GateSample[frames];
        for (int i = 0; i < frames; i++)
        {
            float mag;
            if (i % 137 == 136) mag = rng.Range(0.4f, 1.2f);        // large single-frame jump
            else if (i % 53 == 0) mag = rng.Range(0f, 0.0004f);     // below minDelta
            else mag = rng.Range(0.001f, 0.02f);                    // ordinary phantom drift
            float ang = rng.Range(0f, 6.2831853f);
            result[i] = new GateSample
            {
                camDelta = new Vector3(Mathf.Cos(ang) * mag, rng.Range(-0.2f, 0.2f) * mag, Mathf.Sin(ang) * mag),
                isStill = (i / 90) % 3 != 1,   // a third of the run reports real motion
            };
        }
        return result;
    }

    // =====================================================================
    // StillnessCore
    // =====================================================================

    [Test]
    public void StillnessCore_Goldens()
    {
        var samples = ImuSequence();
        var core = new StillnessCore { Config = StillnessCore.Settings.Defaults };
        int stillFrames = 0;
        foreach (var s in samples)
            if (core.Step(s.dt, s.gyro, s.accel, s.hasAccel)) stillFrames++;

        // Captured 2026-09-28 from a verbatim transcription of the shipped
        // StillnessDetector.Update().
        Assert.AreEqual(276, stillFrames, "still-frame count over the canonical IMU sequence");
        Assert.AreEqual(0.129110381f, core.SmoothedGyro, 1e-6f);
        // SmoothedAccel keeps tracking the raw signal even over the final 120
        // gyro-only frames — hasAccelSensor gates the DECISION, not the EMA.
        Assert.AreEqual(0.0335483253f, core.SmoothedAccel, 1e-6f);
    }

    [Test]
    public void StillnessCore_FastExit_BreaksStillnessInOneFrame()
    {
        var core = new StillnessCore { Config = StillnessCore.Settings.Defaults };
        for (int i = 0; i < 40; i++) core.Step(Dt30, 0.01f, 0.002f, true);
        Assert.IsTrue(core.IsStill, "should have settled");

        // Instantaneous reading above threshold * exitMultiplier.
        core.Step(Dt30, 0.12f * 1.6f + 0.001f, 0.002f, true);
        Assert.IsFalse(core.IsStill, "fast exit must fire on a single loud frame");
    }

    [Test]
    public void StillnessCore_SlowEntry_TakesEnterStillTime()
    {
        var cfg = StillnessCore.Settings.Defaults;
        var core = new StillnessCore { Config = cfg };
        core.Step(Dt30, 5f, 1f, true);           // start loud
        Assert.IsFalse(core.IsStill);

        int frames = 0;
        while (!core.IsStill && frames < 500) { core.Step(Dt30, 0f, 0f, true); frames++; }

        // The timer only starts once the SMOOTHED values fall under threshold,
        // so it takes longer than enterStillTime alone — that lag is the
        // behaviour being pinned, not a bug.
        Assert.IsTrue(core.IsStill, "never settled");
        Assert.That(frames * Dt30, Is.GreaterThanOrEqualTo(cfg.enterStillTime));
        Assert.AreEqual(20, frames, "frames to settle from a loud start");
    }

    [Test]
    public void StillnessCore_HysteresisBand_HoldsPreviousState()
    {
        var core = new StillnessCore { Config = StillnessCore.Settings.Defaults };
        // Between gyroStillThreshold (0.12) and threshold*exitMultiplier (0.192):
        // not loud, and the smoothed value settles above the quiet threshold.
        for (int i = 0; i < 60; i++) core.Step(Dt30, 0.15f, 0.001f, true);
        Assert.IsFalse(core.IsStill, "band must not grant stillness");

        var settled = new StillnessCore { Config = StillnessCore.Settings.Defaults };
        for (int i = 0; i < 40; i++) settled.Step(Dt30, 0.0f, 0f, true);
        Assert.IsTrue(settled.IsStill);
        for (int i = 0; i < 60; i++) settled.Step(Dt30, 0.15f, 0f, true);
        Assert.IsTrue(settled.IsStill, "band must not revoke stillness either");
    }

    [Test]
    public void StillnessCore_NoAccelSensor_UsesGyroOnly()
    {
        var core = new StillnessCore { Config = StillnessCore.Settings.Defaults };
        // A huge accel reading must be ignored entirely when the sensor is absent.
        for (int i = 0; i < 40; i++) core.Step(Dt30, 0.01f, 99f, hasAccelSensor: false);
        Assert.IsTrue(core.IsStill);
    }

    // =====================================================================
    // MotionGateCore
    // =====================================================================

    [Test]
    public void MotionGateCore_FirstStep_OnlySeedsReference()
    {
        var core = new MotionGateCore();
        Assert.AreEqual(Vector3.zero, core.Step(new Vector3(5f, 0f, 5f), isStill: true));
        Assert.IsFalse(core.SuppressedLastStep);
    }

    [Test]
    public void MotionGateCore_BelowMinDelta_IsIgnored()
    {
        var core = new MotionGateCore();
        core.Step(Vector3.zero, true);
        var shift = core.Step(new Vector3(0.0004f, 0f, 0f), true);   // < 0.0005
        Assert.AreEqual(Vector3.zero, shift);
        Assert.IsFalse(core.SuppressedLastStep);
    }

    [Test]
    public void MotionGateCore_WhileStill_SuppressesEverything_HoweverLarge()
    {
        var core = new MotionGateCore();
        core.Step(Vector3.zero, true);

        var shift = core.Step(new Vector3(0.01f, 0f, 0f), true);
        Assert.AreEqual(-0.01f, shift.x, 1e-6f, "ordinary phantom drift is cancelled whole");
        Assert.IsTrue(core.SuppressedLastStep);

        // The caller applied the shift, so the camera is back at 0; now a 9 m
        // single-frame jump. There is no size above which motion is let through.
        shift = core.Step(new Vector3(9f, 0f, 0f), true);
        Assert.AreEqual(-9f, shift.x, 1e-6f, "a large single-frame jump is suppressed too");
        Assert.IsTrue(core.SuppressedLastStep);
        Assert.AreEqual(9.01f, core.TotalSuppressed.x, 1e-5f);

        core.ResetSuppressed();
        Assert.AreEqual(Vector3.zero, core.TotalSuppressed);
    }

    [Test]
    public void MotionGateCore_NotStill_IsTransparent()
    {
        var core = new MotionGateCore();
        core.Step(Vector3.zero, false);
        Assert.AreEqual(Vector3.zero, core.Step(new Vector3(0.05f, 0f, 0f), false));
        Assert.IsFalse(core.SuppressedLastStep);
        Assert.AreEqual(Vector3.zero, core.TotalSuppressed);
    }

    [Test]
    public void MotionGateCore_LastCamPos_IsThePostCorrectionPosition()
    {
        // Suppress frame 1, then the tracker reports the SAME session pose
        // again. Because lastCamPos stores where the camera effectively stayed
        // (not where the tracker claimed), frame 2 sees no delta — this is the
        // bookkeeping that keeps the gate stable instead of ratcheting.
        var core = new MotionGateCore();
        Vector3 origin = Vector3.zero;
        origin += core.Step(origin + new Vector3(0f, 0f, 0f), true);      // seed at 0
        origin += core.Step(origin + new Vector3(0f, 0f, 0.05f), true);   // suppress +0.05
        Assert.AreEqual(-0.05f, origin.z, 1e-6f);
        // Session pose holds at 0.05 => camera world = origin + 0.05 = 0.0 => no delta.
        origin += core.Step(origin + new Vector3(0f, 0f, 0.05f), true);
        Assert.AreEqual(-0.05f, origin.z, 1e-6f, "a held session pose must not ratchet");
    }

    [Test]
    public void MotionGateCore_ResetTracking_DoesNotTreatTheGapAsAJump()
    {
        var core = new MotionGateCore();
        core.Step(Vector3.zero, true);
        core.ResetTracking();
        Assert.AreEqual(Vector3.zero, core.Step(new Vector3(100f, 0f, 0f), true));
        Assert.IsFalse(core.SuppressedLastStep);
    }

    // =====================================================================
    // Components — the real MonoBehaviours inside a real XROrigin rig
    // =====================================================================

    GameObject originGo;
    XROrigin xrOrigin;
    Transform cam;

    [SetUp]
    public void SetUp()
    {
        // XROrigin logs about the rig it cannot find in an EditMode scene; none of
        // it matters here (only transform.position is read).
        LogAssert.ignoreFailingMessages = true;

        originGo = new GameObject("XR Origin (test)");
        xrOrigin = originGo.AddComponent<XROrigin>();
        var camGo = new GameObject("Main Camera (test)");
        camGo.transform.SetParent(originGo.transform, false);
        cam = camGo.transform;
    }

    [TearDown]
    public void TearDown()
    {
        if (originGo != null) Object.DestroyImmediate(originGo);
        LogAssert.ignoreFailingMessages = false;
    }

    static void Poke(object target, string name, object value)
    {
        var t = target.GetType();
        var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
             ?? t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(f, Is.Not.Null, $"no field '{name}' on {t.Name}");
        f.SetValue(target, value);
    }

    static object Call(object target, string name, params object[] args)
    {
        var m = target.GetType().GetMethod(name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(m, Is.Not.Null, $"no method '{name}' on {target.GetType().Name}");
        return m.Invoke(target, args);
    }

    (SpuriousMotionGate gate, StillnessDetector stillness) MakeGate()
    {
        var go = new GameObject("gate-host");
        go.transform.SetParent(originGo.transform, false);
        var stillness = go.AddComponent<StillnessDetector>();
        var gate = go.AddComponent<SpuriousMotionGate>();
        gate.stillness = stillness;
        gate.xrOrigin = xrOrigin;
        gate.arCamera = cam;
        Call(gate, "OnEnable");
        return (gate, stillness);
    }

    [Test]
    public void Gate_Component_MovesTheOrigin_SoTheCameraWorldPositionHolds()
    {
        var (gate, stillness) = MakeGate();
        Assert.AreEqual(0.0005f, gate.minDelta, "the authored default the sequence is built around");

        Vector3 session = Vector3.zero, expectedCamWorld = Vector3.zero;
        int suppressedFrames = 0, passedFrames = 0;
        var samples = GateSequence();
        for (int i = 0; i < samples.Length; i++)
        {
            session += samples[i].camDelta;

            // The camera is a CHILD of the origin, so the counter-shift feeds back
            // into what the gate measures next frame — the real rig, and the thing
            // MotionGateCore's lastCamPos bookkeeping only makes sense inside.
            cam.localPosition = session;
            Poke(stillness, "IsStill", samples[i].isStill);
            Call(gate, "LateUpdate");

            // What the camera's WORLD position must be: frozen on every frame the
            // IMU calls still (and the delta clears minDelta), free otherwise.
            bool suppressed = i > 0 && samples[i].isStill && samples[i].camDelta.magnitude > gate.minDelta;
            if (i == 0) expectedCamWorld = session;
            else if (!suppressed) expectedCamWorld += samples[i].camDelta;
            if (suppressed) suppressedFrames++; else passedFrames++;

            Assert.AreEqual(expectedCamWorld.x, cam.position.x, 1e-4f, $"cam.x @{i}");
            Assert.AreEqual(expectedCamWorld.y, cam.position.y, 1e-4f, $"cam.y @{i}");
            Assert.AreEqual(expectedCamWorld.z, cam.position.z, 1e-4f, $"cam.z @{i}");
        }

        // The sequence must actually exercise both paths, or the test proves nothing.
        Assert.That(suppressedFrames, Is.GreaterThan(300));
        Assert.That(passedFrames, Is.GreaterThan(150));

        // The hold is achieved by moving the ORIGIN, by exactly what was cancelled,
        // and never by rotating anything.
        Assert.That(gate.TotalSuppressed.magnitude, Is.GreaterThan(0.01f));
        Assert.AreEqual(-gate.TotalSuppressed.x, originGo.transform.position.x, 1e-4f);
        Assert.AreEqual(-gate.TotalSuppressed.y, originGo.transform.position.y, 1e-4f);
        Assert.AreEqual(-gate.TotalSuppressed.z, originGo.transform.position.z, 1e-4f);
        Assert.AreEqual(Quaternion.identity, originGo.transform.rotation);

        gate.ResetSuppressed();
        Assert.AreEqual(Vector3.zero, gate.TotalSuppressed);
    }

    [Test]
    public void Gate_LiveMinDeltaEdits_TakeEffectOnTheVeryNextFrame()
    {
        var (gate, stillness) = MakeGate();
        Poke(stillness, "IsStill", true);

        Vector3 session = Vector3.zero;
        void Frame(float dz) { session.z += dz; cam.localPosition = session; Call(gate, "LateUpdate"); }

        Frame(0f);                               // seed lastCamPos
        Frame(0.01f);                            // 1 cm: above the 0.5 mm minDelta
        float afterSuppression = originGo.transform.position.z;
        Assert.That(afterSuppression, Is.LessThan(-0.005f), "default settings must suppress 1 cm");

        gate.minDelta = 0.5f;
        Frame(0.01f);
        Assert.AreEqual(afterSuppression, originGo.transform.position.z, 1e-6f,
            "raising minDelta must stop suppression on the NEXT frame — the field is " +
            "copied into the core every frame, not once");

        gate.minDelta = 0.0005f;
        Frame(0.01f);
        Assert.That(originGo.transform.position.z, Is.LessThan(afterSuppression - 0.005f),
            "lowering minDelta again must resume suppression immediately");
    }

    [Test]
    public void Gate_MissingReferences_DoNothingAndDoNotSeedTracking()
    {
        var (gate, stillness) = MakeGate();
        Poke(stillness, "IsStill", true);
        gate.arCamera = null;

        cam.localPosition = new Vector3(0f, 0f, 5f);
        Call(gate, "LateUpdate");
        Assert.AreEqual(Vector3.zero, originGo.transform.position);

        // Re-wiring must not treat the gap as a 5 m jump.
        gate.arCamera = cam;
        Call(gate, "LateUpdate");
        Assert.AreEqual(Vector3.zero, originGo.transform.position, "first frame only seeds");
    }

    [Test]
    public void Stillness_WithoutSensors_IsInert()
    {
        // The documented editor behaviour: no IMU devices, so HasSensors stays
        // false, IsStill stays false and the gate is inert. Start() warns.
        var go = new GameObject("stillness-host");
        try
        {
            var detector = go.AddComponent<StillnessDetector>();
            Call(detector, "Start");
            Assert.IsFalse(detector.HasSensors);

            Poke(detector, "IsStill", true);   // pretend something set it
            Call(detector, "Update");
            Assert.IsFalse(detector.IsStill, "the no-sensor guard must force IsStill false");
            Assert.AreEqual(0f, detector.SmoothedGyro);
            Assert.AreEqual(0f, detector.SmoothedAccel);
        }
        finally { Object.DestroyImmediate(go); }
    }
}
