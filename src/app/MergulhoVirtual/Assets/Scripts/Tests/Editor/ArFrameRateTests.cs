using System.Collections.Generic;
using NUnit.Framework;

/// <summary>
/// Tests for the pure half of the "higher AR frame rate": the ladder and
/// <see cref="ArFrameRate.Resolve"/> (mode + override + display → what to run
/// at), the camera-configuration pick, the tester override parser, and
/// <see cref="ArFrameRateGovernor"/> (when to step down a rung).
///
/// EditMode, no Unity state. What is NOT covered here is everything in
/// <see cref="ScreenManager"/> that needs a running AR session — the
/// configuration reconcile, the pacing write and the override file read — for
/// the same reason <c>FramePacingTests</c> never calls <c>Apply()</c>: it writes
/// the editor's real <c>QualitySettings</c>, and there is no camera subsystem.
/// </summary>
public class ArFrameRateTests
{
    static readonly ArFrameRate.Override NoOverride = ArFrameRate.Override.None;

    static void AssertRequest(int cameraFps, int renderFps, ArFrameRate.Request request, string what)
    {
        Assert.AreEqual(cameraFps, request.CameraFps, what + ": CameraFps");
        Assert.AreEqual(renderFps, request.RenderFps, what + ": RenderFps");
        Assert.AreEqual(renderFps == 0, request.IsMatched, what + ": IsMatched");
    }

    // =====================================================================
    // Ladder
    // =====================================================================

    [Test]
    public void Ladder_IsThePeak_ThenHalfOfIt_ThenOff()
    {
        CollectionAssert.AreEqual(new[] { 120, 60, 0 }, ArFrameRate.Ladder(120));
        CollectionAssert.AreEqual(new[] { 90, 45, 0 }, ArFrameRate.Ladder(90));
        CollectionAssert.AreEqual(new[] { 144, 72, 0 }, ArFrameRate.Ladder(144));
        CollectionAssert.AreEqual(new[] { 240, 120, 0 }, ArFrameRate.Ladder(240));
    }

    [Test]
    public void Ladder_HasNoHalfRung_WhenHalfWouldBeBelow45()
    {
        CollectionAssert.AreEqual(new[] { 60, 0 }, ArFrameRate.Ladder(60), "30 unlocked buys nothing over Off");
        CollectionAssert.AreEqual(new[] { 88, 0 }, ArFrameRate.Ladder(88), "44 is under the floor");
        Assert.AreEqual(45, ArFrameRate.MinHalfRungFps);
    }

    [Test]
    public void Ladder_HasNoHalfRung_ForAnOddPeak()
    {
        CollectionAssert.AreEqual(new[] { 165, 0 }, ArFrameRate.Ladder(165), "165/2 is not a whole divisor");
        CollectionAssert.AreEqual(new[] { 75, 0 }, ArFrameRate.Ladder(75));
    }

    [Test]
    public void Ladder_BelowA60HzDisplay_IsOffAlone()
    {
        CollectionAssert.AreEqual(new[] { 0 }, ArFrameRate.Ladder(59));
        CollectionAssert.AreEqual(new[] { 0 }, ArFrameRate.Ladder(48));
        CollectionAssert.AreEqual(new[] { 0 }, ArFrameRate.Ladder(0));
        CollectionAssert.AreEqual(new[] { 0 }, ArFrameRate.Ladder(-1));
    }

    [Test]
    public void Ladder_RungCountAndRungRenderFps_AgreeWithIt_AndClampPastTheEnd()
    {
        foreach (int peak in new[] { 0, 59, 60, 75, 88, 90, 120, 144, 165, 240 })
        {
            int[] ladder = ArFrameRate.Ladder(peak);
            Assert.AreEqual(ladder.Length, ArFrameRate.RungCount(peak), "RungCount for " + peak);
            for (int i = 0; i < ladder.Length; i++)
                Assert.AreEqual(ladder[i], ArFrameRate.RungRenderFps(peak, i), "rung " + i + " of " + peak);

            Assert.AreEqual(0, ladder[ladder.Length - 1], "the last rung is always Off, for " + peak);
            Assert.AreEqual(0, ArFrameRate.RungRenderFps(peak, ladder.Length + 5), "past the end is Off, for " + peak);
            Assert.AreEqual(ladder[0], ArFrameRate.RungRenderFps(peak, -3), "a negative rung is the top, for " + peak);
        }
    }

    // =====================================================================
    // Resolve
    // =====================================================================

    [Test]
    public void Resolve_Off_IsThirtyMatched_WhateverElseIsTrue()
    {
        foreach (bool high in new[] { false, true })
        foreach (int peak in new[] { 48, 60, 90, 120 })
        foreach (int rung in new[] { 0, 1, 2 })
        {
            AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.Off, NoOverride, high, peak, rung),
                $"high={high} peak={peak} rung={rung}");
        }
    }

    [Test]
    public void Resolve_On_IsTheTopRung_UnmatchedAtTheDisplayPeak()
    {
        AssertRequest(30, 120, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, false, 120, 0), "120 Hz, no 60 fps camera");
        AssertRequest(30, 90, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, false, 90, 0), "90 Hz");
        AssertRequest(30, 60, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, false, 60, 0), "60 Hz");
        AssertRequest(30, 144, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, false, 144, 0), "144 Hz");
    }

    [Test]
    public void Resolve_On_IgnoresTheRung_ItIsAForcedSetting()
    {
        AssertRequest(60, 120, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, true, 120, 1), "rung 1");
        AssertRequest(60, 120, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, true, 120, 2), "rung 2");
        AssertRequest(30, 90, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, true, 90, 9), "rung 9");
    }

    [Test]
    public void Resolve_HighMode_OnADisplayBelow60_IsThirtyMatched()
    {
        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, true, 48, 0), "On");
        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 59, 0), "Auto");
    }

    [Test]
    public void Resolve_Auto_DoesNotNeedA60FpsCamera()
    {
        // Availability only decides the camera rate inside the high mode.
        AssertRequest(30, 120, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, false, 120, 0), "no 60 fps configuration");
        AssertRequest(60, 120, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 120, 0), "with one");
    }

    [Test]
    public void Resolve_Auto_WalksDownTheLadder_OneRungAtATime()
    {
        AssertRequest(60, 120, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 120, 0), "120: rung 0");
        AssertRequest(60, 60, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 120, 1), "120: rung 1");
        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 120, 2), "120: rung 2 = Off");
        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 120, 7), "120: past the end stays Off");

        AssertRequest(30, 90, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 90, 0), "90: rung 0");
        AssertRequest(30, 45, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 90, 1), "90: rung 1");
        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 90, 2), "90: rung 2 = Off");

        AssertRequest(60, 60, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 60, 0), "60: rung 0");
        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 60, 1), "60: rung 1 = Off");
    }

    [Test]
    public void Resolve_CameraIs60_OnlyWhenAvailable_AndTheRenderRateIsAMultipleOf60()
    {
        // 60 camera frames on a 90 or 45 or 72 cadence repeat unevenly; 30 divides them all.
        foreach (int peak in new[] { 60, 120, 240 })
        {
            Assert.AreEqual(60, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, true, peak, 0).CameraFps, "available, peak " + peak);
            Assert.AreEqual(30, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, false, peak, 0).CameraFps, "not available, peak " + peak);
        }
        foreach (int peak in new[] { 75, 90, 144, 165 })
        {
            Assert.AreEqual(30, ArFrameRate.Resolve(ArFrameRateMode.On, NoOverride, true, peak, 0).CameraFps, "peak " + peak);
        }

        AssertRequest(30, 72, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 144, 1), "144: half rung 72");
        AssertRequest(60, 120, ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, 240, 1), "240: half rung 120");
    }

    [Test]
    public void Resolve_AnUnknownSerializedMode_CountsAsAuto()
    {
        AssertRequest(60, 60, ArFrameRate.Resolve((ArFrameRateMode)7, NoOverride, true, 120, 1), "mode 7, rung 1");
    }

    [Test]
    public void Resolve_AModeOverride_ReplacesTheSerializedMode()
    {
        ArFrameRate.Override off = ArFrameRate.Override.ForMode(ArFrameRateMode.Off);
        ArFrameRate.Override on = ArFrameRate.Override.ForMode(ArFrameRateMode.On);
        ArFrameRate.Override auto = ArFrameRate.Override.ForMode(ArFrameRateMode.Auto);

        AssertRequest(30, 0, ArFrameRate.Resolve(ArFrameRateMode.On, off, true, 120, 0), "off over On");
        AssertRequest(60, 120, ArFrameRate.Resolve(ArFrameRateMode.Off, on, true, 120, 2), "on over Off, rung ignored");
        AssertRequest(60, 60, ArFrameRate.Resolve(ArFrameRateMode.Off, auto, true, 120, 1), "auto over Off: the rung applies");
    }

    [Test]
    public void Resolve_AnExplicitOverride_IsUsedAsWritten_AndNothingStepsItDown()
    {
        ArFrameRate.Override matched60 = ArFrameRate.Override.ForRequest(60, 0);
        ArFrameRate.Override unmatched = ArFrameRate.Override.ForRequest(30, 90);

        foreach (ArFrameRateMode mode in new[] { ArFrameRateMode.Auto, ArFrameRateMode.Off, ArFrameRateMode.On })
        foreach (bool high in new[] { false, true })
        foreach (int peak in new[] { 48, 60, 120 })
        foreach (int rung in new[] { 0, 1, 2 })
        {
            string what = $"mode={mode} high={high} peak={peak} rung={rung}";
            AssertRequest(60, 0, ArFrameRate.Resolve(mode, matched60, high, peak, rung), what + " cam=60");
            AssertRequest(30, 90, ArFrameRate.Resolve(mode, unmatched, high, peak, rung), what + " cam=30 render=90");
        }
    }

    [Test]
    public void EffectiveRung_IsMinusOneWithoutALadder_ZeroForOn_ClampedForAuto()
    {
        Assert.AreEqual(-1, ArFrameRate.EffectiveRung(ArFrameRateMode.Off, NoOverride, 120, 1));
        Assert.AreEqual(-1, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, ArFrameRate.Override.ForRequest(30, 60), 120, 1));
        Assert.AreEqual(0, ArFrameRate.EffectiveRung(ArFrameRateMode.On, NoOverride, 120, 2));

        Assert.AreEqual(0, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 120, 0));
        Assert.AreEqual(1, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 120, 1));
        Assert.AreEqual(2, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 120, 2));
        Assert.AreEqual(2, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 120, 9), "clamped to the Off rung");
        Assert.AreEqual(1, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 60, 9), "a shorter ladder clamps lower");
        Assert.AreEqual(0, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 48, 9), "Off alone");
        Assert.AreEqual(0, ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, 120, -4));
    }

    [Test]
    public void IsGoverned_IsAutoOnly()
    {
        Assert.IsTrue(ArFrameRate.IsGoverned(ArFrameRateMode.Auto, NoOverride));
        Assert.IsFalse(ArFrameRate.IsGoverned(ArFrameRateMode.On, NoOverride), "On is forced");
        Assert.IsFalse(ArFrameRate.IsGoverned(ArFrameRateMode.Off, NoOverride));

        Assert.IsTrue(ArFrameRate.IsGoverned(ArFrameRateMode.On, ArFrameRate.Override.ForMode(ArFrameRateMode.Auto)));
        Assert.IsFalse(ArFrameRate.IsGoverned(ArFrameRateMode.Auto, ArFrameRate.Override.ForMode(ArFrameRateMode.On)));
        Assert.IsFalse(ArFrameRate.IsGoverned(ArFrameRateMode.Auto, ArFrameRate.Override.ForRequest(60, 120)),
            "an explicit override is never stepped down");
    }

    [Test]
    public void Label_NamesTheModeInForce()
    {
        Assert.AreEqual("auto", ArFrameRate.Label(ArFrameRateMode.Auto, NoOverride));
        Assert.AreEqual("off", ArFrameRate.Label(ArFrameRateMode.Off, NoOverride));
        Assert.AreEqual("on", ArFrameRate.Label(ArFrameRateMode.On, NoOverride));
        Assert.AreEqual("on", ArFrameRate.Label(ArFrameRateMode.Off, ArFrameRate.Override.ForMode(ArFrameRateMode.On)));
        Assert.AreEqual("override", ArFrameRate.Label(ArFrameRateMode.Off, ArFrameRate.Override.ForRequest(30, 0)));
    }

    // =====================================================================
    // PickConfiguration / HasHighConfiguration / Describe
    // =====================================================================

    const int NoDepth = 1;     // (int)Supported.Unsupported
    const int Depth = 2;       // (int)Supported.Supported

    static ArFrameRate.CameraConfig Config(int width, int height, int fps, int depth = NoDepth) =>
        new ArFrameRate.CameraConfig(width, height, fps, depth);

    /// <summary>What a 60 fps-certified ARCore phone lists, roughly.</summary>
    static List<ArFrameRate.CameraConfig> CertifiedPhone() => new List<ArFrameRate.CameraConfig>
    {
        Config(640, 480, 30),      // 0
        Config(1280, 720, 30),     // 1
        Config(1920, 1080, 30),    // 2
        Config(640, 480, 60),      // 3
        Config(1280, 720, 60),     // 4
        Config(1920, 1080, 60),    // 5
    };

    [Test]
    public void Pick_Wanting60_TakesThe60AtTheSameSize_NotABiggerOne()
    {
        List<ArFrameRate.CameraConfig> configs = CertifiedPhone();
        Assert.AreEqual(3, ArFrameRate.PickConfiguration(configs, configs[0], 60), "640x480 stays 640x480");
        Assert.AreEqual(4, ArFrameRate.PickConfiguration(configs, configs[1], 60), "1280x720 stays 1280x720");
    }

    [Test]
    public void Pick_Wanting30_From60_GoesBackDown_AtTheSameSize()
    {
        List<ArFrameRate.CameraConfig> configs = CertifiedPhone();
        Assert.AreEqual(0, ArFrameRate.PickConfiguration(configs, configs[3], 30));
        Assert.AreEqual(2, ArFrameRate.PickConfiguration(configs, configs[5], 30));
    }

    [Test]
    public void Pick_AlreadyAtTheWantedRate_IsMinusOne()
    {
        List<ArFrameRate.CameraConfig> configs = CertifiedPhone();
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[0], 30));
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[3], 60));
    }

    [Test]
    public void Pick_Wanting60_WhereOnly30Exists_IsMinusOne()
    {
        var configs = new List<ArFrameRate.CameraConfig> { Config(640, 480, 30), Config(1280, 720, 30), Config(1920, 1080, 30) };
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[0], 60), "the camera simply stays at 30");

        // A 60 exists, but only at another size: not a candidate.
        configs.Add(Config(1280, 720, 60));
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[0], 60));
    }

    [Test]
    public void Pick_KeepsTheDepthFlag()
    {
        var configs = new List<ArFrameRate.CameraConfig>
        {
            Config(640, 480, 30, NoDepth),   // 0
            Config(640, 480, 60, Depth),     // 1 — same size, other depth usage
            Config(640, 480, 30, Depth),     // 2
            Config(640, 480, 60, NoDepth),   // 3
        };
        Assert.AreEqual(3, ArFrameRate.PickConfiguration(configs, configs[0], 60), "no depth stays no depth");
        Assert.AreEqual(1, ArFrameRate.PickConfiguration(configs, configs[2], 60), "depth stays depth");

        configs.RemoveAt(3);
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[0], 60),
            "the only 60 uses the depth sensor: not ours");
    }

    [Test]
    public void Pick_TakesTheHighestRateNotAboveTheWantedOne()
    {
        var configs = new List<ArFrameRate.CameraConfig>
        {
            Config(640, 480, 15),    // 0
            Config(640, 480, 30),    // 1
            Config(640, 480, 60),    // 2
            Config(640, 480, 120),   // 3
        };
        Assert.AreEqual(2, ArFrameRate.PickConfiguration(configs, configs[1], 60), "60, not 120");
        Assert.AreEqual(1, ArFrameRate.PickConfiguration(configs, configs[3], 30), "30, not 15");
        Assert.AreEqual(1, ArFrameRate.PickConfiguration(configs, configs[2], 45), "nothing at 45: the next one down");
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[0], 10), "nothing at or under 10");
    }

    [Test]
    public void Pick_AmongLookAlikes_TakesTheFirstInListOrder()
    {
        // ARCore configurations also differ in GPU texture size, which is not visible here.
        var configs = new List<ArFrameRate.CameraConfig>
        {
            Config(640, 480, 30), Config(640, 480, 30), Config(640, 480, 60), Config(640, 480, 60),
        };
        Assert.AreEqual(2, ArFrameRate.PickConfiguration(configs, configs[1], 60));
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[1], 30), "a look-alike of the current one is no reason to switch");
    }

    [Test]
    public void Pick_EmptyOrMissingList_OrACurrentConfigurationWithoutARate_IsMinusOne()
    {
        ArFrameRate.CameraConfig current = Config(640, 480, 30);
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(new List<ArFrameRate.CameraConfig>(), current, 60));
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(null, current, 60));

        List<ArFrameRate.CameraConfig> configs = CertifiedPhone();
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, Config(640, 480, 0), 60),
            "a platform that names no rate is left alone");
    }

    [Test]
    public void Pick_IgnoresConfigurationsThatNameNoRate()
    {
        var configs = new List<ArFrameRate.CameraConfig> { Config(640, 480, 0), Config(640, 480, 30) };
        Assert.AreEqual(-1, ArFrameRate.PickConfiguration(configs, configs[1], 60));
    }

    [Test]
    public void HasHighConfiguration_NeedsA60AtTheCurrentSizeAndDepthFlag()
    {
        List<ArFrameRate.CameraConfig> configs = CertifiedPhone();
        Assert.IsTrue(ArFrameRate.HasHighConfiguration(configs, configs[0]));
        Assert.IsTrue(ArFrameRate.HasHighConfiguration(configs, configs[3]), "being on it counts");
        Assert.IsFalse(ArFrameRate.HasHighConfiguration(configs, Config(640, 480, 30, Depth)), "other depth usage");
        Assert.IsFalse(ArFrameRate.HasHighConfiguration(configs, Config(320, 240, 30)), "other size");

        var only30 = new List<ArFrameRate.CameraConfig> { Config(640, 480, 30), Config(1280, 720, 30) };
        Assert.IsFalse(ArFrameRate.HasHighConfiguration(only30, only30[0]));
        Assert.IsFalse(ArFrameRate.HasHighConfiguration(new List<ArFrameRate.CameraConfig>(), only30[0]));
        Assert.IsFalse(ArFrameRate.HasHighConfiguration(null, only30[0]));
    }

    [Test]
    public void Describe_IsTheCompactListOfTheDiagnosticsEvent()
    {
        var configs = new List<ArFrameRate.CameraConfig>
        {
            Config(640, 480, 30), Config(640, 480, 60), Config(1280, 720, 30, Depth),
        };
        Assert.AreEqual("640x480@30,640x480@60,1280x720@30+d", ArFrameRate.Describe(configs));
        Assert.AreEqual("640x480@60", ArFrameRate.Describe(configs[1]));
        Assert.AreEqual("", ArFrameRate.Describe(new List<ArFrameRate.CameraConfig>()));
        Assert.AreEqual("", ArFrameRate.Describe((IReadOnlyList<ArFrameRate.CameraConfig>)null));
    }

    // =====================================================================
    // ParseOverride
    // =====================================================================

    static void AssertMode(ArFrameRateMode expected, string text)
    {
        ArFrameRate.Override parsed = ArFrameRate.ParseOverride(text);
        Assert.AreEqual(ArFrameRate.OverrideKind.Mode, parsed.Kind, "kind for '" + text + "'");
        Assert.AreEqual(expected, parsed.Mode, "mode for '" + text + "'");
    }

    static void AssertExplicit(int cameraFps, int renderFps, string text)
    {
        ArFrameRate.Override parsed = ArFrameRate.ParseOverride(text);
        Assert.AreEqual(ArFrameRate.OverrideKind.Explicit, parsed.Kind, "kind for '" + text + "'");
        AssertRequest(cameraFps, renderFps, parsed.Explicit, "'" + text + "'");
    }

    static void AssertNoOverride(string text)
    {
        Assert.AreEqual(ArFrameRate.OverrideKind.None, ArFrameRate.ParseOverride(text).Kind,
            "'" + (text ?? "<null>") + "' must be no override");
    }

    [Test]
    public void Parse_TheThreeModes_CaseInsensitive_WhitespaceTolerant()
    {
        AssertMode(ArFrameRateMode.Auto, "auto");
        AssertMode(ArFrameRateMode.Off, "off");
        AssertMode(ArFrameRateMode.On, "on");

        AssertMode(ArFrameRateMode.On, "ON");
        AssertMode(ArFrameRateMode.Off, "Off");
        AssertMode(ArFrameRateMode.Auto, "  auto \t");
        AssertMode(ArFrameRateMode.On, "on\n");          // what `adb shell echo on > file` writes
        AssertMode(ArFrameRateMode.On, "\r\n on \r\n");
        AssertMode(ArFrameRateMode.Off, "﻿off");    // a BOM from a desktop editor
    }

    [Test]
    public void Parse_TheExplicitForm()
    {
        AssertExplicit(60, 0, "cam=60 render=0");
        AssertExplicit(30, 60, "cam=30 render=60");
        AssertExplicit(60, 120, "cam=60 render=120");
        AssertExplicit(30, 90, "cam=30 render=90\n");
        AssertExplicit(60, 240, "cam=60 render=240");
    }

    [Test]
    public void Parse_ExplicitWithoutRender_IsMatched()
    {
        AssertExplicit(60, 0, "cam=60");
        AssertExplicit(30, 0, "cam=30\n");
    }

    [Test]
    public void Parse_Explicit_AnyOrder_AnyCase_AnySeparator()
    {
        AssertExplicit(30, 120, "render=120 cam=30");
        AssertExplicit(60, 120, "CAM=60 Render=120");
        AssertExplicit(60, 120, "cam=60\nrender=120\n");
        AssertExplicit(60, 120, "cam=60,render=120");
        AssertExplicit(60, 120, "cam=60; render=120");
        AssertExplicit(60, 120, "   cam=60 \t  render=120  \r\n");
    }

    [Test]
    public void Parse_Garbage_IsNoOverride()
    {
        AssertNoOverride(null);
        AssertNoOverride("");
        AssertNoOverride("   \n\t ");
        AssertNoOverride("yes");
        AssertNoOverride("60");
        AssertNoOverride("on off");
        AssertNoOverride("on cam=60");
        AssertNoOverride("auto\nextra");

        AssertNoOverride("render=60");               // cam is required
        AssertNoOverride("cam=45");                  // not a camera rate ARCore has
        AssertNoOverride("cam=0");
        AssertNoOverride("cam=60 render=241");       // above the cap
        AssertNoOverride("cam=60 render=-1");
        AssertNoOverride("cam=60 render=sixty");
        AssertNoOverride("cam=60 render=60.0");
        AssertNoOverride("cam=60 render=");
        AssertNoOverride("cam= render=60");
        AssertNoOverride("=60");
        AssertNoOverride("cam=60 cam=30");           // repeated key
        AssertNoOverride("cam=60 render=60 render=120");
        AssertNoOverride("cam=60 fps=120");          // unknown key
        AssertNoOverride("cam = 60");                // spaces around '='
        AssertNoOverride("cam=60 render=120 on");
        AssertNoOverride("cam=99999999999999999999");
    }

    [Test]
    public void Override_Equality_IsByContent()
    {
        Assert.AreEqual(ArFrameRate.ParseOverride("on"), ArFrameRate.ParseOverride(" ON\n"));
        Assert.AreEqual(ArFrameRate.ParseOverride("cam=60 render=120"), ArFrameRate.ParseOverride("render=120 cam=60"));
        Assert.AreEqual(ArFrameRate.Override.None, ArFrameRate.ParseOverride("nonsense"));

        Assert.AreNotEqual(ArFrameRate.ParseOverride("on"), ArFrameRate.ParseOverride("off"));
        Assert.AreNotEqual(ArFrameRate.ParseOverride("cam=60"), ArFrameRate.ParseOverride("cam=60 render=60"));
        Assert.AreNotEqual(ArFrameRate.ParseOverride("auto"), ArFrameRate.Override.None, "auto is an override, not the absence of one");
    }

    // =====================================================================
    // ArFrameRateGovernor
    // =====================================================================

    /// <summary>
    /// Drives a governor with evenly spaced frames. Times are computed from a
    /// frame index, never accumulated, so nothing drifts.
    /// </summary>
    sealed class Clock
    {
        readonly ArFrameRateGovernor governor;
        readonly int target;
        double now;

        public int StepDowns { get; private set; }

        public Clock(ArFrameRateGovernor governor, int target, double start = 100.0)
        {
            this.governor = governor;
            this.target = target;
            now = start;
            Tick();   // the frame that starts it
        }

        void Tick()
        {
            if (governor.Tick(now, target)) StepDowns++;
        }

        /// <summary>Renders at <paramref name="fps"/> for <paramref name="seconds"/>.</summary>
        public Clock Run(double seconds, double fps)
        {
            double from = now;
            int frames = (int)System.Math.Round(seconds * fps);
            for (int i = 1; i <= frames; i++)
            {
                now = from + i / fps;
                Tick();
            }
            return this;
        }

        /// <summary>Nothing rendered for <paramref name="seconds"/>, then one frame.</summary>
        public Clock Gap(double seconds)
        {
            now += seconds;
            Tick();
            return this;
        }
    }

    // A little over a window, so the frame that closes it is certainly inside the run.
    const double Window = ArFrameRateGovernor.WindowSeconds + 0.25;
    const double WarmUp = ArFrameRateGovernor.WarmUpSeconds + 0.25;

    [Test]
    public void Governor_Constants_AreTheDocumentedOnes()
    {
        Assert.AreEqual(3.0, ArFrameRateGovernor.WarmUpSeconds);
        Assert.AreEqual(5.0, ArFrameRateGovernor.WindowSeconds);
        Assert.AreEqual(0.8, ArFrameRateGovernor.MinRateFraction);
        Assert.AreEqual(2, ArFrameRateGovernor.SlowWindowsToStepDown);
        Assert.AreEqual(1.0, ArFrameRateGovernor.MaxFrameGapSeconds);
    }

    [Test]
    public void Governor_AtTheTargetRate_NeverStepsDown()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(60, 60);

        Assert.AreEqual(0, clock.StepDowns);
        Assert.AreEqual(60.0, governor.LastWindowFps, 0.5, "frames counted over realtime");
        Assert.AreEqual(0, governor.SlowWindows);
    }

    [Test]
    public void Governor_JustAbove80Percent_IsNotSlow_JustBelowIs()
    {
        var fast = new ArFrameRateGovernor();
        Assert.AreEqual(0, new Clock(fast, 60).Run(WarmUp, 60).Run(30, 50).StepDowns, "50 of 60");

        var slow = new ArFrameRateGovernor();
        Assert.AreEqual(1, new Clock(slow, 60).Run(WarmUp, 60).Run(30, 46).StepDowns, "46 of 60");

        var slow120 = new ArFrameRateGovernor();
        Assert.AreEqual(1, new Clock(slow120, 120).Run(WarmUp, 120).Run(30, 90).StepDowns, "90 of 120");
    }

    [Test]
    public void Governor_TheWarmUpIsIgnored_HoweverSlow()
    {
        var governor = new ArFrameRateGovernor();
        // 2.9 s at 5 fps, then healthy.
        var clock = new Clock(governor, 60).Run(2.9, 5).Run(30, 60);

        Assert.AreEqual(0, clock.StepDowns);
        Assert.AreEqual(0, governor.SlowWindows);
    }

    [Test]
    public void Governor_NoWindowClosesDuringTheWarmUp()
    {
        var governor = new ArFrameRateGovernor();
        new Clock(governor, 60).Run(ArFrameRateGovernor.WarmUpSeconds - 0.1, 20);
        Assert.AreEqual(0.0, governor.LastWindowFps, "nothing measured yet");
    }

    [Test]
    public void Governor_OneSlowWindow_DoesNotStepDown()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(Window, 30);

        Assert.AreEqual(0, clock.StepDowns);
        Assert.AreEqual(1, governor.SlowWindows);
        // Not exactly 30: the window opened a quarter of a second before the slow stretch.
        Assert.AreEqual(30.0, governor.LastWindowFps, 2.5);
    }

    [Test]
    public void Governor_TwoSlowWindowsInARow_StepDown()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(Window, 30);
        Assert.AreEqual(0, clock.StepDowns, "after the first");

        clock.Run(Window, 30);
        Assert.AreEqual(1, clock.StepDowns, "after the second");
        Assert.AreEqual(30.0, governor.LastWindowFps, 1.0, "the rate reported with the step-down");
    }

    [Test]
    public void Governor_AFastWindowInBetween_ResetsTheStreak()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60);

        // slow, fast, slow, fast… for two minutes: never two in a row.
        for (int i = 0; i < 12; i++)
        {
            clock.Run(ArFrameRateGovernor.WindowSeconds, 30);
            clock.Run(ArFrameRateGovernor.WindowSeconds, 60);
        }
        Assert.AreEqual(0, clock.StepDowns);
    }

    [Test]
    public void Governor_AFastWindow_ClearsTheSlowCount()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(Window, 30);
        Assert.AreEqual(1, governor.SlowWindows);

        clock.Run(2 * Window, 60);
        Assert.AreEqual(0, governor.SlowWindows);
        Assert.AreEqual(0, clock.StepDowns);
    }

    [Test]
    public void Governor_AGapLongerThanASecond_DiscardsTheWindow_InsteadOfCountingItSlow()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60);

        // Healthy rendering with a 4 s hole (the app in the background) in every
        // window: counted naively each of these windows averages well under 48.
        for (int i = 0; i < 6; i++)
        {
            clock.Run(2.0, 60).Gap(4.0);
        }

        Assert.AreEqual(0, clock.StepDowns);
        Assert.AreEqual(0, governor.SlowWindows);
    }

    [Test]
    public void Governor_AGapUnderASecond_IsJustASlowFrame_AndCounts()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60);

        // 0.9 s stalls back to back: about 1 fps, and no gap long enough to excuse it.
        for (int i = 0; i < 14; i++) clock.Gap(0.9);

        Assert.AreEqual(1, clock.StepDowns);
    }

    [Test]
    public void Governor_AGap_DoesNotForgiveTheSlowWindowBeforeIt()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(Window, 30);
        Assert.AreEqual(1, governor.SlowWindows);

        clock.Gap(10.0);
        Assert.AreEqual(1, governor.SlowWindows, "a discarded window is neither slow nor fast");

        clock.Run(Window, 30);
        Assert.AreEqual(1, clock.StepDowns);
    }

    [Test]
    public void Governor_AClockThatJumpsBack_DiscardsTheWindow()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(2.0, 60);

        Assert.DoesNotThrow(() => clock.Gap(-1.0));
        clock.Run(30, 60);
        Assert.AreEqual(0, clock.StepDowns);
    }

    [Test]
    public void Governor_ReportsTheStepDownOnce_UntilReset()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(2 * Window, 30);
        Assert.AreEqual(1, clock.StepDowns);

        clock.Run(60, 30);
        Assert.AreEqual(1, clock.StepDowns, "still slow, still one report");
    }

    [Test]
    public void Governor_Reset_StartsOver_WithANewWarmUp()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60).Run(Window, 30);
        Assert.AreEqual(1, governor.SlowWindows);

        governor.Reset();
        Assert.AreEqual(0, governor.SlowWindows);
        Assert.AreEqual(0.0, governor.LastWindowFps);

        // One slow window after the reset is one, not the second of two…
        clock.Run(WarmUp, 60).Run(Window, 30);
        Assert.AreEqual(0, clock.StepDowns);
        Assert.AreEqual(1, governor.SlowWindows);

        // …and after a step-down, a reset arms it again (the next rung down).
        clock.Run(Window, 30);
        Assert.AreEqual(1, clock.StepDowns);
        governor.Reset();
        clock.Run(WarmUp, 30).Run(2 * Window, 30);
        Assert.AreEqual(2, clock.StepDowns);
    }

    [Test]
    public void Governor_Reset_MakesTheNextFramesAWarmUpAgain()
    {
        var governor = new ArFrameRateGovernor();
        var clock = new Clock(governor, 60).Run(WarmUp, 60);

        governor.Reset();
        clock.Run(ArFrameRateGovernor.WarmUpSeconds - 0.5, 5);   // would be slow, if it counted
        clock.Run(30, 60);
        Assert.AreEqual(0, clock.StepDowns);
        Assert.AreEqual(0, governor.SlowWindows);
    }

    [Test]
    public void Governor_ANewTarget_RestartsItByItself()
    {
        var governor = new ArFrameRateGovernor();
        double now = 10.0;
        governor.Tick(now, 120);

        // One slow window against 120…
        for (int i = 1; i <= (int)((WarmUp + Window) * 60); i++) governor.Tick(now + i / 60.0, 120);
        now += WarmUp + Window;
        Assert.AreEqual(1, governor.SlowWindows, "60 of 120 is slow");

        // …then the rung changes to 60: 60 fps is now exactly right, and the old streak is gone.
        bool steppedDown = false;
        for (int i = 1; i <= 40 * 60; i++) steppedDown |= governor.Tick(now + i / 60.0, 60);
        Assert.IsFalse(steppedDown);
        Assert.AreEqual(0, governor.SlowWindows);
        Assert.AreEqual(60.0, governor.LastWindowFps, 0.5);
    }

    [Test]
    public void Governor_ANonPositiveTarget_DoesNothing()
    {
        var governor = new ArFrameRateGovernor();
        for (int i = 0; i < 2000; i++) Assert.IsFalse(governor.Tick(i * 0.5, 0));
        Assert.AreEqual(0, governor.SlowWindows);
    }

    /// <summary>
    /// The governor and the ladder together, the way ScreenManager uses them:
    /// a phone that can only do 40 fps walks 120 → 60 → Off and stops there.
    /// </summary>
    [Test]
    public void Governor_WithTheLadder_WalksDownToOff_OneRungPerReport()
    {
        const int peak = 120;
        var governor = new ArFrameRateGovernor();
        var visited = new List<int>();
        int rung = 0;
        double now = 0.0;

        for (int frame = 0; frame < 40 * 120; frame++)   // two minutes at 40 fps
        {
            ArFrameRate.Request request = ArFrameRate.Resolve(ArFrameRateMode.Auto, NoOverride, true, peak, rung);
            if (visited.Count == 0 || visited[visited.Count - 1] != request.RenderFps) visited.Add(request.RenderFps);

            now = frame / 40.0;
            if (request.IsMatched)
            {
                governor.Reset();   // the Off rung: nothing left to watch
                continue;
            }
            if (governor.Tick(now, request.RenderFps))
            {
                rung = ArFrameRate.EffectiveRung(ArFrameRateMode.Auto, NoOverride, peak, rung) + 1;
                governor.Reset();
            }
        }

        CollectionAssert.AreEqual(new[] { 120, 60, 0 }, visited);
        Assert.AreEqual(2, rung);
    }
}
