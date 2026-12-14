using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

/// <summary>
/// Tests for what <see cref="ScreenManager"/> does on a UI route besides pausing
/// AR: the pure pacing decisions in <see cref="FramePacing"/> (which refresh
/// rate to ask for, vSync or a limiter) and the camera gate (the AR cameras stop
/// rendering under the opaque shell and one trivial backdrop camera takes over).
///
/// EditMode. The camera gate is driven through its own private method, never
/// through <c>Apply()</c>: Apply writes <c>QualitySettings.vSyncCount</c> and
/// <c>Application.targetFrameRate</c>, and in the editor those are the
/// developer's real project settings (the same reason
/// <c>ArViewModeTests.ScreenManager_ArRouteActive…</c> runs with the optimized
/// path switched off). What is therefore NOT covered here is the order inside
/// Apply — cameras back before <c>ArRouteActiveChanged</c>, pacing written after
/// the session toggle. The decisions behind the AR route's own rate are in
/// <c>ArFrameRateTests</c>.
/// </summary>
public class FramePacingTests
{
    // =====================================================================
    // FramePacing.PeakRefreshRate
    // =====================================================================

    static FramePacing.DisplayMode Mode(int width, int height, double rate) =>
        new FramePacing.DisplayMode(width, height, rate);

    [Test]
    public void Peak_A60HzDisplayThatAlsoOffers120AtTheSameSize_Is120()
    {
        var modes = new[] { Mode(1080, 2400, 60), Mode(1080, 2400, 90), Mode(1080, 2400, 120) };
        Assert.AreEqual(120, FramePacing.PeakRefreshRate(1080, 2400, 60, modes));
    }

    [Test]
    public void Peak_AHigherRateOnlyAtADifferentSize_IsIgnored()
    {
        // The phone that offers 120 Hz at FHD+ only, while running QHD+ at 60.
        var modes = new[] { Mode(1440, 3200, 60), Mode(1080, 2400, 60), Mode(1080, 2400, 120) };
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1440, 3200, 60, modes));
    }

    [Test]
    public void Peak_NoModeList_IsTheCurrentRate()
    {
        Assert.AreEqual(90, FramePacing.PeakRefreshRate(1080, 2400, 90, new FramePacing.DisplayMode[0]));
        Assert.AreEqual(90, FramePacing.PeakRefreshRate(1080, 2400, 90, null));
        Assert.AreEqual(90, FramePacing.PeakRefreshRate(1080, 2400, 90, new List<FramePacing.DisplayMode>()));
    }

    [Test]
    public void Peak_ModesListedInTheOtherOrientation_StillCount()
    {
        // Current resolution follows the app (portrait); the mode list is the
        // panel's natural orientation on some platforms.
        var modes = new[] { Mode(2400, 1080, 60), Mode(2400, 1080, 120) };
        Assert.AreEqual(120, FramePacing.PeakRefreshRate(1080, 2400, 60, modes));
    }

    [Test]
    public void Peak_FractionalRates_RoundToWholeHz()
    {
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1920, 1080, 59.94, null));
        Assert.AreEqual(120, FramePacing.PeakRefreshRate(1920, 1080, 119.88, null));

        var modes = new[] { Mode(1920, 1080, 59.94), Mode(1920, 1080, 119.88) };
        Assert.AreEqual(120, FramePacing.PeakRefreshRate(1920, 1080, 59.94, modes));
        // 59.94 listed next to a current 60: the higher of the two, not the last one read.
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1920, 1080, 60, new[] { Mode(1920, 1080, 59.94) }));
    }

    [Test]
    public void Peak_IsNeverLowerThanTheCurrentRate()
    {
        // Already at 120; the list (incomplete, or filtered by a battery saver) only names 60.
        var modes = new[] { Mode(1080, 2400, 60) };
        Assert.AreEqual(120, FramePacing.PeakRefreshRate(1080, 2400, 120, modes));
    }

    [Test]
    public void Peak_NothingUsable_FallsBackTo60()
    {
        Assert.AreEqual(60, FramePacing.FallbackRefreshRate);
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1080, 2400, 0, null), "a display that reports 0");
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1080, 2400, 1, null), "…or 1");
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1080, 2400, -30, null));
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1080, 2400, double.NaN, null), "0/0 refresh ratio");
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1080, 2400, double.PositiveInfinity, null), "n/0 refresh ratio");

        var junk = new[] { Mode(1080, 2400, 0), Mode(1080, 2400, double.NaN), Mode(1080, 2400, double.PositiveInfinity) };
        Assert.AreEqual(60, FramePacing.PeakRefreshRate(1080, 2400, 0, junk), "unusable modes do not help");
        Assert.AreEqual(75, FramePacing.PeakRefreshRate(1080, 2400, 75, junk), "…and do not hurt a usable current rate");
    }

    [Test]
    public void Peak_UnknownCurrentRate_ButAUsableModeAtThisSize_UsesTheMode()
    {
        var modes = new[] { Mode(1080, 2400, 90), Mode(720, 1600, 144) };
        Assert.AreEqual(90, FramePacing.PeakRefreshRate(1080, 2400, 0, modes));
    }

    // =====================================================================
    // FramePacing.PlanFor / IsDesktopPlayer
    // =====================================================================

    static void AssertPlan(int vSync, int target, FramePacing.Plan plan, string what)
    {
        Assert.AreEqual(vSync, plan.VSyncCount, what + ": vSyncCount");
        Assert.AreEqual(target, plan.TargetFrameRate, what + ": targetFrameRate");
    }

    [Test]
    public void Plan_WithArRunning_Is30WithoutVSync_OnEveryPlatform()
    {
        // The four-argument form: AR at its base rate, locked to the camera.
        Assert.AreEqual(30, FramePacing.ArTargetFrameRate);
        AssertPlan(0, 30, FramePacing.PlanFor(false, true, 120, 0), "phone");
        AssertPlan(0, 30, FramePacing.PlanFor(true, true, 144, 0), "desktop player");
        AssertPlan(0, 30, FramePacing.PlanFor(false, true, 120, 90), "phone, override set");
        AssertPlan(0, 30, FramePacing.PlanFor(true, true, 144, 90), "desktop player, override set");
    }

    [Test]
    public void Plan_WithArRunning_UsesTheArTargetItIsGiven_WithoutVSync_OnEveryPlatform()
    {
        // The AR route's rate is ArFrameRate's decision: the camera's 60, or a
        // render rate above the camera's with matching off.
        AssertPlan(0, 60, FramePacing.PlanFor(false, true, 120, 0, 60), "phone, 60");
        AssertPlan(0, 120, FramePacing.PlanFor(false, true, 120, 0, 120), "phone, the display peak");
        AssertPlan(0, 45, FramePacing.PlanFor(false, true, 90, 0, 45), "phone, a half rung");
        AssertPlan(0, 120, FramePacing.PlanFor(true, true, 144, 0, 120), "desktop player: no vSync rule on the AR route");
        AssertPlan(0, 120, FramePacing.PlanFor(false, true, 120, 90, 120), "the UI override is not an AR override");
        AssertPlan(0, 30, FramePacing.PlanFor(false, true, 120, 0, 30), "30 is 30");
    }

    [Test]
    public void Plan_WithArRunning_ANonPositiveArTarget_FallsBackTo30()
    {
        AssertPlan(0, 30, FramePacing.PlanFor(false, true, 120, 0, 0), "0");
        AssertPlan(0, 30, FramePacing.PlanFor(false, true, 120, 0, -1), "-1 must never reach targetFrameRate as 'no limiter'");
    }

    [Test]
    public void Plan_TheArTarget_ChangesNothingOnAUiRoute()
    {
        foreach (int arTarget in new[] { 0, 30, 60, 120 })
        {
            AssertPlan(0, 120, FramePacing.PlanFor(false, false, 120, 0, arTarget), "phone, arTarget " + arTarget);
            AssertPlan(1, -1, FramePacing.PlanFor(true, false, 144, 0, arTarget), "desktop player, arTarget " + arTarget);
            AssertPlan(0, 90, FramePacing.PlanFor(false, false, 120, 90, arTarget), "override, arTarget " + arTarget);
        }
    }

    [Test]
    public void Plan_UiRouteOnAPhoneOrInTheEditor_TargetsTheDisplayRateWithoutVSync()
    {
        AssertPlan(0, 120, FramePacing.PlanFor(false, false, 120, 0), "120 Hz panel");
        AssertPlan(0, 60, FramePacing.PlanFor(false, false, 60, 0), "60 Hz panel");
        AssertPlan(0, 120, FramePacing.PlanFor(false, false, 120, -5), "a negative override is no override");
    }

    [Test]
    public void Plan_UiRouteInADesktopPlayer_IsVSyncWithNoLimiter()
    {
        AssertPlan(1, -1, FramePacing.PlanFor(true, false, 144, 0), "desktop player");
        AssertPlan(1, -1, FramePacing.PlanFor(true, false, 60, -1), "a negative override is no override");
    }

    [Test]
    public void Plan_AnOverride_WinsOnAUiRoute_OnBothKindsOfPlatform()
    {
        AssertPlan(0, 90, FramePacing.PlanFor(false, false, 120, 90), "phone");
        AssertPlan(0, 90, FramePacing.PlanFor(true, false, 144, 90), "desktop player: limiter instead of vSync");
    }

    [Test]
    public void IsDesktopPlayer_IsThePlayersOnly_NotTheEditor_NotPhones()
    {
        Assert.IsTrue(FramePacing.IsDesktopPlayer(RuntimePlatform.WindowsPlayer));
        Assert.IsTrue(FramePacing.IsDesktopPlayer(RuntimePlatform.LinuxPlayer));
        Assert.IsTrue(FramePacing.IsDesktopPlayer(RuntimePlatform.OSXPlayer));

        Assert.IsFalse(FramePacing.IsDesktopPlayer(RuntimePlatform.WindowsEditor));
        Assert.IsFalse(FramePacing.IsDesktopPlayer(RuntimePlatform.LinuxEditor));
        Assert.IsFalse(FramePacing.IsDesktopPlayer(RuntimePlatform.OSXEditor));
        Assert.IsFalse(FramePacing.IsDesktopPlayer(RuntimePlatform.Android));
        Assert.IsFalse(FramePacing.IsDesktopPlayer(RuntimePlatform.IPhonePlayer));
    }

    // =====================================================================
    // ScreenManager — the camera gate
    // =====================================================================

    readonly List<Object> created = new List<Object>();
    ScreenManager manager;

    [SetUp]
    public void SetUp()
    {
        // URP's camera data logs about cameras it cannot render in an EditMode
        // scene; none of it matters here (only component state is read).
        LogAssert.ignoreFailingMessages = true;
        manager = Track(new GameObject("ScreenManager (test)")).AddComponent<ScreenManager>();
    }

    [TearDown]
    public void TearDown()
    {
        // The gate also switched off whatever screen cameras the scene open in
        // the editor has. Open it again before the manager goes away, or they
        // would stay disabled for the tests that follow.
        if (manager != null) SetGated(false);

        foreach (Object o in created)
            if (o != null) Object.DestroyImmediate(o);
        created.Clear();

        LogAssert.ignoreFailingMessages = false;
    }

    T Track<T>(T o) where T : Object
    {
        created.Add(o);
        return o;
    }

    void SetGated(bool gated)
    {
        MethodInfo m = typeof(ScreenManager).GetMethod("SetScreenCamerasGated",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(m, Is.Not.Null, "no method 'SetScreenCamerasGated' on ScreenManager");
        m.Invoke(manager, new object[] { gated });
    }

    Camera MakeCamera(string name, bool enabled = true)
    {
        Camera c = Track(new GameObject(name)).AddComponent<Camera>();
        c.enabled = enabled;
        return c;
    }

    [Test]
    public void Gate_Closed_DisablesTheScreenCameras_AndEnablesTheBackdrop()
    {
        Camera arCamera = MakeCamera("Main Camera (test)");
        Camera orphan = MakeCamera("XR Origin camera (test)");
        // TryGetComponent, not GetComponent: in the editor a missing component comes
        // back as a placeholder that only Unity's == treats as null.
        Assert.IsFalse(manager.TryGetComponent(out Camera _), "precondition: the backdrop is created lazily");

        SetGated(true);

        Assert.IsFalse(arCamera.enabled, "the AR camera stops rendering under the UI");
        Assert.IsFalse(orphan.enabled, "…and so does any other camera that draws to the screen");

        Camera backdrop = manager.GetComponent<Camera>();
        Assert.IsNotNull(backdrop, "the backdrop lives on the ScreenManager's own GameObject");
        Assert.IsTrue(backdrop.enabled, "one camera keeps rendering, so URP still draws the overlay UI");
    }

    [Test]
    public void Gate_Backdrop_IsAsCheapAsACameraGets()
    {
        SetGated(true);
        Camera backdrop = manager.GetComponent<Camera>();
        Assert.IsNotNull(backdrop);

        Assert.AreEqual(CameraClearFlags.SolidColor, backdrop.clearFlags);
        Assert.AreEqual(Color.black, backdrop.backgroundColor, "opaque black");
        Assert.AreEqual(0, backdrop.cullingMask, "nothing to cull or draw");
        Assert.IsFalse(backdrop.allowHDR);
        Assert.IsFalse(backdrop.allowMSAA);
        Assert.IsFalse(backdrop.useOcclusionCulling);
        Assert.IsTrue(backdrop.targetTexture == null, "it renders to the screen");

        Assert.IsTrue(backdrop.TryGetComponent(out UniversalAdditionalCameraData urp), "URP data configured");
        Assert.AreEqual(CameraRenderType.Base, urp.renderType);
        Assert.IsFalse(urp.renderPostProcessing);
        Assert.AreEqual(AntialiasingMode.None, urp.antialiasing);
        Assert.IsFalse(urp.renderShadows);
        Assert.AreEqual(CameraOverrideOption.Off, urp.requiresDepthOption);
        Assert.AreEqual(CameraOverrideOption.Off, urp.requiresColorOption);
    }

    /// <summary>
    /// URP draws the overlay UI from the last base camera in depth order, and
    /// only when that camera targets the screen. If the species viewer's
    /// RenderTexture camera sorted after the backdrop, the whole shell would
    /// vanish while the 3D viewer is open.
    /// </summary>
    [Test]
    public void Gate_Backdrop_SortsAfterAnOffScreenCamera()
    {
        var target = Track(new RenderTexture(16, 16, 0));
        Camera viewer = MakeCamera("ViewerCamera (test)");
        viewer.depth = 0f;   // what the scene's ViewerCamera has
        viewer.targetTexture = target;

        try
        {
            SetGated(true);
            Camera backdrop = manager.GetComponent<Camera>();

            Assert.IsTrue(viewer.enabled, "a camera that renders into a RenderTexture is left alone");
            Assert.That((int)backdrop.depth, Is.GreaterThan((int)viewer.depth),
                "URP sorts on the depth cast to int; the backdrop has to come strictly last");

            SetGated(false);
            Assert.IsTrue(viewer.enabled);
        }
        finally
        {
            viewer.targetTexture = null;   // before the texture is destroyed
        }
    }

    [Test]
    public void Gate_Opened_RestoresExactlyTheCamerasItDisabled()
    {
        Camera arCamera = MakeCamera("Main Camera (test)");
        Camera alreadyOff = MakeCamera("switched off by someone else (test)", enabled: false);
        Camera doomed = MakeCamera("destroyed while away (test)");

        SetGated(true);
        SetGated(true);   // a second route change on the UI side: nothing to do, nothing forgotten
        Assert.IsFalse(arCamera.enabled);

        Object.DestroyImmediate(doomed.gameObject);

        Assert.DoesNotThrow(() => SetGated(false), "a camera destroyed meanwhile is skipped");

        Assert.IsTrue(arCamera.enabled, "back on for the AR route");
        Assert.IsFalse(alreadyOff.enabled, "a camera the gate did not disable is not its to enable");
        Assert.IsFalse(manager.GetComponent<Camera>().enabled, "the backdrop steps aside");
    }

    [Test]
    public void Gate_ClosedAgain_ReusesTheBackdrop()
    {
        Camera arCamera = MakeCamera("Main Camera (test)");

        SetGated(true);
        Camera first = manager.GetComponent<Camera>();
        SetGated(false);
        SetGated(true);

        Assert.AreEqual(1, manager.GetComponents<Camera>().Length, "one backdrop, however many visits");
        Assert.AreEqual(first, manager.GetComponent<Camera>());
        Assert.IsTrue(first.enabled);
        Assert.IsFalse(arCamera.enabled);
    }
}
