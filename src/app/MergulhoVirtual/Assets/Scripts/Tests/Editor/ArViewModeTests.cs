using System.Collections.Generic;
using System.Reflection;
using MergulhoVirtual.UI.Navigation;
using NUnit.Framework;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem.XR;
using UnityEngine.TestTools;

/// <summary>
/// Tests for the AR view modes and the sea-relative placement:
/// <see cref="SeaStagePlacement"/> (stage pose, the arc layout within 3 m, the
/// call glide, place-now decision), <see cref="BeachSharkSpawner"/>'s placement
/// state machine and its "call the animals" action,
/// <see cref="ArViewModeController"/> (mode switch, view continuity,
/// persistence), <see cref="ArRotationHealthCore"/>, and the two small hooks on
/// <see cref="ScreenManager"/> and <see cref="SeaDetector"/>.
///
/// EditMode: no MonoBehaviour message runs by itself and the TrackedPoseDriver
/// never updates, so the tests play the driver by writing the camera's local
/// position and drive the per-frame steps through the components' internal
/// methods.
/// </summary>
public class ArViewModeTests
{
    const float Eps = 1e-4f;

    // =====================================================================
    // Fixture: a real XR Origin > Camera Offset > Main Camera rig, and an
    // ARStabilization-like host carrying the gate.
    // =====================================================================

    readonly List<GameObject> created = new List<GameObject>();
    GameObject originGo, hostGo;
    XROrigin xrOrigin;
    Transform cam;
    TrackedPoseDriver driver;
    SpuriousMotionGate gate;

    bool hadSavedMode;
    int savedMode;

    [SetUp]
    public void SetUp()
    {
        // XROrigin logs about the rig it cannot find in an EditMode scene; none of
        // it matters here (only transforms are read).
        LogAssert.ignoreFailingMessages = true;

        // The controller persists through PlayerPrefs, which in the editor is the
        // developer's real store: remember whatever is there and put it back.
        hadSavedMode = PlayerPrefs.HasKey(ArViewModeController.PrefsKey);
        savedMode = PlayerPrefs.GetInt(ArViewModeController.PrefsKey, 0);
        PlayerPrefs.DeleteKey(ArViewModeController.PrefsKey);

        originGo = Track(new GameObject("XR Origin (test)"));
        xrOrigin = originGo.AddComponent<XROrigin>();

        var offsetGo = new GameObject("Camera Offset (test)");
        offsetGo.transform.SetParent(originGo.transform, false);
        offsetGo.transform.localPosition = new Vector3(0f, 1.1176f, 0f);   // the scene's camera Y offset

        var camGo = new GameObject("Main Camera (test)");
        camGo.transform.SetParent(offsetGo.transform, false);
        cam = camGo.transform;
        driver = camGo.AddComponent<TrackedPoseDriver>();

        hostGo = Track(new GameObject("ARStabilization (test)"));
        gate = hostGo.AddComponent<SpuriousMotionGate>();
        gate.xrOrigin = xrOrigin;
        gate.arCamera = cam;
    }

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject go in created)
            if (go != null) Object.DestroyImmediate(go);
        created.Clear();

        if (hadSavedMode) PlayerPrefs.SetInt(ArViewModeController.PrefsKey, savedMode);
        else PlayerPrefs.DeleteKey(ArViewModeController.PrefsKey);
        PlayerPrefs.Save();

        LogAssert.ignoreFailingMessages = false;
    }

    GameObject Track(GameObject go)
    {
        created.Add(go);
        return go;
    }

    static void Poke(object target, string name, object value)
    {
        var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(f, Is.Not.Null, $"no field '{name}' on {target.GetType().Name}");
        f.SetValue(target, value);
    }

    static object Call(object target, string name, params object[] args)
    {
        var m = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(m, Is.Not.Null, $"no method '{name}' on {target.GetType().Name}");
        return m.Invoke(target, args);
    }

    static void AssertNear(Vector3 expected, Vector3 actual, string what, float eps = Eps)
    {
        Assert.AreEqual(expected.x, actual.x, eps, what + ".x");
        Assert.AreEqual(expected.y, actual.y, eps, what + ".y");
        Assert.AreEqual(expected.z, actual.z, eps, what + ".z");
    }

    /// <summary>Awake does not run in EditMode, so the controller is initialised by hand.</summary>
    ArViewModeController MakeController(ArViewMode defaultMode = ArViewMode.SeaLocked)
    {
        var controller = hostGo.AddComponent<ArViewModeController>();
        controller.defaultMode = defaultMode;
        controller.EnsureInitialized();
        return controller;
    }

    /// <summary>What the real TrackedPoseDriver does with a session position on
    /// its update: writes it in RotationAndPosition, ignores it in RotationOnly.</summary>
    void DriverUpdate(Vector3 sessionPosition)
    {
        if (driver.trackingType == TrackedPoseDriver.TrackingType.RotationAndPosition)
            cam.localPosition = sessionPosition;
    }

    // =====================================================================
    // SeaStagePlacement — stage pose
    // =====================================================================

    [Test]
    public void StagePose_SitsAtTheCamera_AndIsYawOnly()
    {
        var camPos = new Vector3(2f, 1.4f, -3f);
        // Pitched down 30°, yawed 40°, rolled 10°.
        Quaternion camRot = Quaternion.Euler(30f, 40f, 10f);

        SeaStagePlacement.StagePose(camPos, camRot * Vector3.forward, camRot * Vector3.up,
            out Vector3 pos, out Quaternion rot);

        AssertNear(camPos, pos, "stage position");
        AssertNear(Vector3.up, rot * Vector3.up, "stage stays level");
        AssertNear(Quaternion.Euler(0f, 40f, 0f) * Vector3.forward, rot * Vector3.forward, "stage heading");
    }

    [Test]
    public void StagePose_LookingStraightDown_TakesTheHeadingFromCameraUp()
    {
        // Phone held flat, screen up, top edge pointing at yaw 70°.
        Quaternion camRot = Quaternion.Euler(90f, 70f, 0f);
        Vector3 forward = camRot * Vector3.forward;
        Assert.That(new Vector2(forward.x, forward.z).magnitude, Is.LessThan(1e-3f), "precondition: forward is vertical");

        SeaStagePlacement.StagePose(Vector3.zero, forward, camRot * Vector3.up, out _, out Quaternion rot);

        AssertNear(Vector3.up, rot * Vector3.up, "stage stays level");
        AssertNear(Quaternion.Euler(0f, 70f, 0f) * Vector3.forward, rot * Vector3.forward, "heading from camera.up");
    }

    [Test]
    public void StagePose_LookingStraightUp_FlipsCameraUp()
    {
        // Phone overhead, facing yaw 70°: its top edge now points BEHIND the user.
        Quaternion camRot = Quaternion.Euler(-90f, 70f, 0f);

        SeaStagePlacement.StagePose(Vector3.zero, camRot * Vector3.forward, camRot * Vector3.up, out _, out Quaternion rot);

        AssertNear(Vector3.up, rot * Vector3.up, "stage stays level");
        AssertNear(Quaternion.Euler(0f, 70f, 0f) * Vector3.forward, rot * Vector3.forward, "heading is minus camera.up");
    }

    [Test]
    public void StagePose_SteepButNotDegenerate_StillUsesForward()
    {
        // 70° down leaves a horizontal forward of cos(70°) ≈ 0.34 — above the
        // degenerate limit. Rolled 90°, so camera.up would give a wrong heading.
        Quaternion camRot = Quaternion.Euler(70f, 200f, 90f);

        SeaStagePlacement.StagePose(Vector3.zero, camRot * Vector3.forward, camRot * Vector3.up, out _, out Quaternion rot);

        AssertNear(Quaternion.Euler(0f, 200f, 0f) * Vector3.forward, rot * Vector3.forward, "heading from forward");
    }

    [Test]
    public void StagePose_ZeroVectors_FallBackToWorldForward()
    {
        SeaStagePlacement.StagePose(Vector3.one, Vector3.zero, Vector3.zero, out Vector3 pos, out Quaternion rot);
        AssertNear(Vector3.one, pos, "stage position");
        AssertNear(Vector3.forward, rot * Vector3.forward, "heading");
    }

    // =====================================================================
    // SeaStagePlacement — animal layout (an arc around the user, within 3 m)
    // =====================================================================

    // BeachSharkSpawner's shipped defaults. The spawner tests below compare the
    // instances with these slots, so a changed default shows up here.
    const float Range = 2.8f;
    const float Depth = 0.5f;
    const float ArcSpacing = 70f;
    const float MaxDistance = 3f;
    const float CallRange = 2f;
    const float CallGlideSeconds = 1.5f;

    static Vector3 Slot(int i, int n, float range = Range)
    {
        SeaStagePlacement.AnimalSlot(i, n, range, Depth, ArcSpacing, MaxDistance, out Vector3 position, out _);
        return position;
    }

    static float Bearing(int i, int n)
    {
        SeaStagePlacement.AnimalSlot(i, n, Range, Depth, ArcSpacing, MaxDistance, out _, out float bearing);
        return bearing;
    }

    static float HorizontalDistance(Vector3 a, Vector3 b) =>
        new Vector2(a.x - b.x, a.z - b.z).magnitude;

    [Test]
    public void Layout_OneAnimal_IsDeadAhead()
    {
        AssertNear(new Vector3(0f, -Depth, Range), Slot(0, 1), "single animal");
        Assert.AreEqual(0f, Bearing(0, 1), Eps, "bearing");
    }

    [Test]
    public void Layout_TwoAnimals_StraddleTheHeading()
    {
        Vector3 a = Slot(0, 2), b = Slot(1, 2);

        Assert.AreEqual(-35f, Bearing(0, 2), Eps, "animal 0 bearing");
        Assert.AreEqual(35f, Bearing(1, 2), Eps, "animal 1 bearing");

        Assert.That(a.x, Is.LessThan(0f), "animal 0 is to the left");
        Assert.AreEqual(-a.x, b.x, Eps, "mirror images across the heading");
        Assert.AreEqual(a.z, b.z, Eps, "same distance ahead");
        Assert.AreEqual(-Depth, a.y, Eps);
        Assert.AreEqual(-Depth, b.y, Eps);
        Assert.AreEqual(Range, HorizontalDistance(a, Vector3.zero), Eps, "animal 0 on the arc");
        Assert.AreEqual(Range, HorizontalDistance(b, Vector3.zero), Eps, "animal 1 on the arc");
    }

    [Test]
    public void Layout_ThreeAnimals_AreCentred_AndDistinct()
    {
        Vector3 a = Slot(0, 3), b = Slot(1, 3), c = Slot(2, 3);

        Assert.AreEqual(-70f, Bearing(0, 3), Eps);
        Assert.AreEqual(0f, Bearing(1, 3), Eps);
        Assert.AreEqual(70f, Bearing(2, 3), Eps);

        AssertNear(new Vector3(0f, -Depth, Range), b, "the middle animal is dead ahead");
        Assert.AreEqual(0f, a.x + b.x + c.x, Eps, "the arc is centred on the heading");
        Assert.That(Vector3.Distance(a, b), Is.GreaterThan(1f));
        Assert.That(Vector3.Distance(b, c), Is.GreaterThan(1f));
        Assert.That(Vector3.Distance(a, c), Is.GreaterThan(1f));
    }

    [Test]
    public void Layout_EverySlot_WithTheDefaults_IsWithinThreeMetresOfThePhone()
    {
        for (int n = 1; n <= 6; n++)
        {
            for (int i = 0; i < n; i++)
            {
                // The stage origin IS the phone, so the slot's length is the 3D distance.
                Assert.That(Slot(i, n).magnitude, Is.LessThanOrEqualTo(3f + Eps), $"animal {i} of {n} at spawn range");
                Assert.That(Slot(i, n, CallRange).magnitude, Is.LessThanOrEqualTo(3f + Eps), $"animal {i} of {n} at call range");
            }
        }
    }

    [Test]
    public void Layout_TheCap_HoldsWhateverTheRange_AndKeepsTheBearing()
    {
        for (int i = 0; i < 3; i++)
        {
            SeaStagePlacement.AnimalSlot(i, 3, rangeM: 50f, depthBelowCameraM: 4f, arcSpacingDeg: ArcSpacing,
                maxDistanceM: MaxDistance, out Vector3 p, out float bearing);

            Assert.AreEqual(MaxDistance, p.magnitude, 1e-3f, $"animal {i} clamped onto the cap");
            Assert.AreEqual(bearing, Mathf.Atan2(p.x, p.z) * Mathf.Rad2Deg, 1e-2f, $"animal {i} still on its bearing");
            Assert.That(p.y, Is.LessThan(0f), $"animal {i} still below the phone");
        }
    }

    [Test]
    public void Layout_ManyAnimals_TheSpacingShrinks_SoTheArcNeverWraps()
    {
        // 8 animals at 70° would span 490°. The spacing drops to 360/8 = 45°.
        const int n = 8;
        Assert.AreEqual(45f, Bearing(1, n) - Bearing(0, n), Eps, "spacing");
        Assert.That(Bearing(n - 1, n) - Bearing(0, n), Is.LessThan(360f), "the arc does not close on itself");

        for (int i = 0; i < n; i++)
            for (int k = i + 1; k < n; k++)
                Assert.That(Vector3.Distance(Slot(i, n), Slot(k, n)), Is.GreaterThan(1f), $"animals {i} and {k} are apart");

        // Few animals keep the requested spacing.
        Assert.AreEqual(ArcSpacing, Bearing(1, 3) - Bearing(0, 3), Eps);
    }

    [Test]
    public void Layout_TheBearing_MatchesThePosition()
    {
        for (int n = 1; n <= 4; n++)
        {
            for (int i = 0; i < n; i++)
            {
                Vector3 p = Slot(i, n);
                Assert.AreEqual(Bearing(i, n), Mathf.Atan2(p.x, p.z) * Mathf.Rad2Deg, 1e-2f, $"animal {i} of {n}");
            }
        }
    }

    // =====================================================================
    // SeaStagePlacement — the call glide
    // =====================================================================

    [Test]
    public void Glide_StartsAtTheStart_AndEndsAtTheTarget()
    {
        var centre = new Vector3(1f, 1.5f, -2f);
        var start = centre + new Vector3(-2.5f, -0.5f, 1f);
        var target = centre + new Vector3(0.7f, -0.2f, 1.9f);

        AssertNear(start, SeaStagePlacement.GlidePosition(start, target, centre, 0f), "t = 0");
        AssertNear(target, SeaStagePlacement.GlidePosition(start, target, centre, 1f), "t = 1");
        // Out-of-range times clamp.
        AssertNear(start, SeaStagePlacement.GlidePosition(start, target, centre, -3f), "t < 0");
        AssertNear(target, SeaStagePlacement.GlidePosition(start, target, centre, 7f), "t > 1");
    }

    [Test]
    public void Glide_Ease_IsSmoothstep()
    {
        Assert.AreEqual(0f, SeaStagePlacement.GlideEase(0f), Eps);
        Assert.AreEqual(0.5f, SeaStagePlacement.GlideEase(0.5f), Eps);
        Assert.AreEqual(1f, SeaStagePlacement.GlideEase(1f), Eps);
        Assert.That(SeaStagePlacement.GlideEase(0.1f), Is.LessThan(0.1f), "slow start");
        Assert.That(SeaStagePlacement.GlideEase(0.9f), Is.GreaterThan(0.9f), "slow arrival");
    }

    [Test]
    public void Glide_TurnsAlongTheShortestArc()
    {
        // From bearing 170° to bearing -170°: 20° through the back, not 340°
        // through the front.
        Vector3 centre = Vector3.zero;
        Vector3 start = Quaternion.Euler(0f, 170f, 0f) * Vector3.forward * 2f;
        Vector3 target = Quaternion.Euler(0f, -170f, 0f) * Vector3.forward * 2f;

        Vector3 mid = SeaStagePlacement.GlidePosition(start, target, centre, 0.5f);

        AssertNear(new Vector3(0f, 0f, -2f), mid, "halfway is straight behind");
    }

    [Test]
    public void Glide_FromBehindTheUser_GoesAroundThem_NotThroughThem()
    {
        var centre = new Vector3(3f, 1.4f, 3f);
        Vector3 start = centre + new Vector3(0.3f, -0.5f, -2.8f);   // behind
        Vector3 target = centre + new Vector3(0f, -0.5f, 2f);       // in front, closer

        for (int step = 0; step <= 20; step++)
        {
            Vector3 p = SeaStagePlacement.GlidePosition(start, target, centre, step / 20f);
            float radius = HorizontalDistance(p, centre);
            Assert.That(radius, Is.GreaterThanOrEqualTo(2f - 1e-3f), $"step {step}: never nearer than the target radius");
            Assert.That(radius, Is.LessThanOrEqualTo(HorizontalDistance(start, centre) + 1e-3f), $"step {step}: never further than the start");
        }
    }

    [Test]
    public void Glide_InterpolatesTheHeight_AndTheRadius()
    {
        Vector3 centre = Vector3.zero;
        var start = new Vector3(0f, -1f, 4f);
        var target = new Vector3(0f, 0f, 2f);

        // Smoothstep is exactly 0.5 at the halfway time.
        AssertNear(new Vector3(0f, -0.5f, 3f), SeaStagePlacement.GlidePosition(start, target, centre, 0.5f), "halfway");
    }

    [Test]
    public void Glide_AnEndOnTheVerticalThroughTheUser_BorrowsTheOtherBearing()
    {
        Vector3 centre = Vector3.zero;
        var start = new Vector3(0f, -0.5f, 0f);                     // straight under the phone
        var target = new Vector3(2f, -0.5f, 0f);                    // bearing 90°

        AssertNear(new Vector3(1f, -0.5f, 0f), SeaStagePlacement.GlidePosition(start, target, centre, 0.5f), "a straight radial");
    }

    // =====================================================================
    // SeaStagePlacement — place-now decision
    // =====================================================================

    [Test]
    public void PlaceNow_FreshSeaSighting_PlacesImmediately()
    {
        Assert.IsTrue(SeaStagePlacement.ShouldPlaceNow(0.2f, freshClassification: true, seaVisible: true, waitLimitSeconds: 6f));
    }

    [Test]
    public void PlaceNow_StaleSeaFlag_WithoutAFreshClassification_Waits()
    {
        Assert.IsFalse(SeaStagePlacement.ShouldPlaceNow(3f, freshClassification: false, seaVisible: true, waitLimitSeconds: 6f));
    }

    [Test]
    public void PlaceNow_FreshClassification_WithoutSea_Waits()
    {
        Assert.IsFalse(SeaStagePlacement.ShouldPlaceNow(3f, freshClassification: true, seaVisible: false, waitLimitSeconds: 6f));
    }

    [Test]
    public void PlaceNow_Timeout_PlacesWhateverTheDetectorSays()
    {
        Assert.IsFalse(SeaStagePlacement.ShouldPlaceNow(5.99f, false, false, 6f));
        Assert.IsTrue(SeaStagePlacement.ShouldPlaceNow(6f, false, false, 6f));
        Assert.IsTrue(SeaStagePlacement.ShouldPlaceNow(60f, true, false, 6f));
    }

    // =====================================================================
    // BeachSharkSpawner — the placement state machine around that math
    // =====================================================================

    const string TestBeach = "Test Beach";

    /// <summary>A spawner with three stand-in "prefabs" that carry the real
    /// prefabs' quirk: the same authored local position, and one with a yaw.</summary>
    BeachSharkSpawner MakeSpawner(out SeaDetector detector)
    {
        var prefabs = new GameObject[3];
        for (int i = 0; i < prefabs.Length; i++)
        {
            prefabs[i] = Track(new GameObject($"animal_{i}"));
            prefabs[i].transform.localPosition = new Vector3(-4f, 0f, 4f);
        }
        prefabs[1].transform.localRotation = Quaternion.Euler(0f, 180f, 0f);

        detector = Track(new GameObject("sea detector (test)")).AddComponent<SeaDetector>();

        var spawner = Track(new GameObject("Beach Shark Spawner (test)")).AddComponent<BeachSharkSpawner>();
        Poke(spawner, "seaDetector", detector);
        Poke(spawner, "beaches", new List<BeachSharkSpawner.BeachSharks>
        {
            new BeachSharkSpawner.BeachSharks { beachName = TestBeach, sharkPrefabs = prefabs },
        });
        return spawner;
    }

    /// <summary>One classification result landing, as SeaDetector.Update would deliver it.</summary>
    static void Classified(SeaDetector detector, float rawScore) => Call(detector, "UpdateScore", rawScore);

    Transform MakeCamera(Vector3 position, Quaternion rotation)
    {
        Transform t = Track(new GameObject("AR camera (test)")).transform;
        t.SetPositionAndRotation(position, rotation);
        return t;
    }

    [Test]
    public void Spawner_HidesTheAnimals_UntilTheTimeout_ThenPlacesThemInFrontOfTheCamera()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform stage = spawner.transform;
        Transform camera = MakeCamera(new Vector3(2f, 1.5f, -3f), Quaternion.Euler(20f, 90f, 0f));

        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);

        Assert.AreEqual(3, stage.childCount);
        Assert.IsTrue(spawner.gameObject.activeSelf, "the spawner's own GameObject (ObjectInteraction's host) is never hidden");
        for (int i = 0; i < 3; i++)
            Assert.IsFalse(stage.GetChild(i).gameObject.activeSelf, $"animal {i} hidden before placement");

        spawner.Tick(1f, camera);
        Assert.IsFalse(spawner.IsPlaced, "1 s in, the detector has said nothing: keep waiting");
        AssertNear(Vector3.zero, stage.position, "stage untouched while waiting");

        spawner.Tick(5.5f, camera);   // 6.5 s ≥ the 6 s limit
        Assert.IsTrue(spawner.IsPlaced, "timed fallback");

        AssertNear(camera.position, stage.position, "stage at the camera");
        AssertNear(Vector3.up, stage.up, "stage level despite the camera's pitch");
        AssertNear(Vector3.right, stage.forward, "stage yawed to the camera's heading (90° = +X)");

        for (int i = 0; i < 3; i++)
        {
            Transform animal = stage.GetChild(i);
            Assert.IsTrue(animal.gameObject.activeSelf, $"animal {i} shown once placed");
            AssertNear(Slot(i, 3), animal.localPosition, $"animal {i} slot (authored (-4,0,4) overridden)");
        }
        // The authored local rotation survives (animal 1 sits at bearing 0).
        AssertNear(Vector3.back, stage.GetChild(1).localRotation * Vector3.forward, "animal 1 keeps its 180° yaw");
        // And the arc really is in front of the user, below the phone, and close.
        AssertNear(new Vector3(2f + Range, 1.5f - Depth, -3f), stage.GetChild(1).position, "animal 1 world position");
        for (int i = 0; i < 3; i++)
            Assert.That(Vector3.Distance(stage.GetChild(i).position, camera.position), Is.LessThanOrEqualTo(3f + Eps),
                $"animal {i} within 3 m of the phone");
    }

    [Test]
    public void Spawner_YawsEachAnimalByItsBearing_OnTopOfTheAuthoredRotation()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform stage = spawner.transform;
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);

        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);
        spawner.Tick(6f, camera);

        // Animals 0 and 2 are authored unrotated, animal 1 with a 180° yaw.
        AssertNear(Quaternion.Euler(0f, -70f, 0f) * Vector3.forward, stage.GetChild(0).localRotation * Vector3.forward, "animal 0");
        AssertNear(Vector3.back, stage.GetChild(1).localRotation * Vector3.forward, "animal 1");
        AssertNear(Quaternion.Euler(0f, 70f, 0f) * Vector3.forward, stage.GetChild(2).localRotation * Vector3.forward, "animal 2");

        // Each animal shows the user the same side it would show dead ahead. The
        // two unrotated stand-ins face straight away from the user at bearing 0,
        // so they must face straight away from the user on their own bearings
        // too (a broadside model stays broadside by the same rule).
        for (int i = 0; i < 3; i += 2)
        {
            Transform animal = stage.GetChild(i);
            Vector3 fromUser = animal.localPosition;
            fromUser.y = 0f;
            AssertNear(fromUser.normalized, animal.localRotation * Vector3.forward,
                $"animal {i}: authored 'facing away' stays facing away from the user");
        }

        // Laying out again must not add the bearing a second time.
        spawner.BeginPlacement();
        spawner.Tick(6f, camera);
        AssertNear(Quaternion.Euler(0f, -70f, 0f) * Vector3.forward, stage.GetChild(0).localRotation * Vector3.forward, "animal 0, second layout");
        AssertNear(Quaternion.Euler(0f, 70f, 0f) * Vector3.forward, stage.GetChild(2).localRotation * Vector3.forward, "animal 2, second layout");
    }

    [Test]
    public void Spawner_StaleSeaFlag_Waits_AFreshSighting_Places()
    {
        BeachSharkSpawner spawner = MakeSpawner(out SeaDetector detector);
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);

        // The sea was in view on an earlier visit.
        Classified(detector, 0.95f);
        Classified(detector, 0.95f);
        Assert.IsTrue(detector.IsSeaVisible, "precondition");

        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);

        spawner.Tick(1f, camera);
        Assert.IsFalse(spawner.IsPlaced, "a flag left over from before the route opened must not place");

        Classified(detector, 0.95f);   // a result that landed after activation
        spawner.Tick(0.1f, camera);
        Assert.IsTrue(spawner.IsPlaced, "fresh classification + sea visible places well before the timeout");
        Assert.IsTrue(spawner.transform.GetChild(0).gameObject.activeSelf);
    }

    [Test]
    public void Spawner_SeaFlagStillLatchedFromBefore_ButTheFreshFrameIsNotSea_KeepsWaiting()
    {
        BeachSharkSpawner spawner = MakeSpawner(out SeaDetector detector);
        Transform camera = MakeCamera(Vector3.zero, Quaternion.identity);

        Classified(detector, 0.95f);
        Classified(detector, 0.95f);
        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);

        // Back on the AR screen, now pointing inland. One low score is not enough
        // to pull the smoothed value under the OFF threshold...
        Classified(detector, 0.05f);
        Assert.IsTrue(detector.IsSeaVisible, "precondition: the smoothed flag lags behind");

        spawner.Tick(1f, camera);
        Assert.IsFalse(spawner.IsPlaced, "...so the latest raw score has to agree before placing");

        spawner.Tick(5f, camera);
        Assert.IsTrue(spawner.IsPlaced, "the timeout still applies");
    }

    [Test]
    public void Spawner_FreshClassificationWithoutSea_KeepsWaiting()
    {
        BeachSharkSpawner spawner = MakeSpawner(out SeaDetector detector);
        Transform camera = MakeCamera(Vector3.zero, Quaternion.identity);

        spawner.BeginPlacement();
        Classified(detector, 0.05f);
        spawner.Tick(1f, camera);

        Assert.IsFalse(detector.IsSeaVisible, "precondition");
        Assert.IsFalse(spawner.IsPlaced);
    }

    [Test]
    public void Spawner_ReactivatingTheRoute_HidesAgain_AndRePlacesAtTheNewCameraPose()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform stage = spawner.transform;
        Transform camera = MakeCamera(new Vector3(1f, 1.5f, 1f), Quaternion.identity);

        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);
        spawner.Tick(6f, camera);
        Assert.IsTrue(spawner.IsPlaced);

        // The user leaves, turns around somewhere else, and comes back.
        camera.SetPositionAndRotation(new Vector3(-7f, 1.2f, 4f), Quaternion.Euler(0f, 180f, 0f));
        spawner.BeginPlacement();

        Assert.IsFalse(spawner.IsPlaced);
        Assert.IsFalse(stage.GetChild(0).gameObject.activeSelf, "hidden again while waiting");
        AssertNear(new Vector3(1f, 1.5f, 1f), stage.position, "the stage is left alone until it is re-placed");

        spawner.Tick(6f, camera);
        AssertNear(camera.position, stage.position, "re-placed at the new camera position");
        AssertNear(Vector3.back, stage.forward, "and toward the new heading");
        Assert.IsTrue(stage.GetChild(0).gameObject.activeSelf);
    }

    [Test]
    public void Spawner_BeachResolvedAfterPlacement_ShowsTheAnimalsStraightAway()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform stage = spawner.transform;
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);

        // No beach yet (GPS still resolving): the stage is placed with nothing on it.
        spawner.BeginPlacement();
        spawner.Tick(6f, camera);
        Assert.IsTrue(spawner.IsPlaced);
        Assert.AreEqual(0, stage.childCount);

        spawner.HandlePlaceChanged(TestBeach);

        Assert.AreEqual(3, stage.childCount);
        for (int i = 0; i < 3; i++)
        {
            Assert.IsTrue(stage.GetChild(i).gameObject.activeSelf, $"animal {i} visible: the stage is already placed");
            AssertNear(Slot(i, 3), stage.GetChild(i).localPosition, $"animal {i} slot");
        }
    }

    [Test]
    public void Spawner_WhenTheRouteIsNotActive_NeverPlaces()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform camera = MakeCamera(Vector3.one, Quaternion.identity);

        spawner.HandlePlaceChanged(TestBeach);
        spawner.Tick(60f, camera);

        Assert.IsFalse(spawner.IsPlaced);
        Assert.IsFalse(spawner.transform.GetChild(0).gameObject.activeSelf);
    }

    /// <summary>ScreenManager.ArRouteActiveChanged reaching the spawner, as its
    /// OnEnable subscription would deliver it.</summary>
    static void RouteActiveChanged(BeachSharkSpawner spawner, bool active) =>
        Call(spawner, "HandleArRouteActiveChanged", active);

    /// <summary>
    /// Off the AR route the animals sit under an opaque UI; left active, their
    /// Animators and skinned meshes kept running there for nothing.
    /// </summary>
    [Test]
    public void Spawner_LeavingTheRoute_HidesTheAnimals_AndComingBackPlacesThemAgain()
    {
        Transform camera = MakeCamera(new Vector3(1f, 1.5f, 1f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;
        AssertOnTheArc(spawner, camera, Range, "at spawn");

        RouteActiveChanged(spawner, false);

        Assert.IsTrue(spawner.gameObject.activeSelf, "the spawner's own GameObject (ObjectInteraction's host) is never hidden");
        Assert.IsFalse(spawner.IsPlaced, "the visit is over");
        AssertNear(camera.position, stage.position, "the stage is left where it was");
        for (int i = 0; i < 3; i++)
            Assert.IsFalse(stage.GetChild(i).gameObject.activeSelf, $"animal {i} hidden off the route");

        // Nothing that can happen while away brings them back.
        spawner.Tick(60f, camera);
        Assert.IsFalse(spawner.CallAnimals(camera), "no call off the route");
        spawner.TickGlide(1f);
        for (int i = 0; i < 3; i++)
            Assert.IsFalse(stage.GetChild(i).gameObject.activeSelf, $"animal {i} still hidden");

        // The user turns around somewhere else and comes back.
        camera.SetPositionAndRotation(new Vector3(-7f, 1.2f, 4f), Quaternion.Euler(0f, 180f, 0f));
        RouteActiveChanged(spawner, true);
        Assert.IsFalse(spawner.IsPlaced);
        Assert.IsFalse(stage.GetChild(0).gameObject.activeSelf, "hidden while waiting for the sea");

        spawner.Tick(6f, camera);
        AssertNear(Vector3.back, stage.forward, "re-placed toward the new heading");
        AssertOnTheArc(spawner, camera, Range, "after coming back");
    }

    [Test]
    public void Spawner_LeavingTheRoute_MidGlide_EndsTheGlide_AndHides()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;

        camera.rotation = Quaternion.Euler(0f, 90f, 0f);
        spawner.CallAnimals(camera);
        spawner.TickGlide(CallGlideSeconds * 0.3f);
        Assert.IsTrue(spawner.IsGliding, "precondition: left mid-glide");

        RouteActiveChanged(spawner, false);

        Assert.IsFalse(spawner.IsGliding);
        for (int i = 0; i < 3; i++)
        {
            Assert.IsFalse(stage.GetChild(i).gameObject.activeSelf, $"animal {i} hidden");
            AssertNear(Slot(i, 3, CallRange), stage.GetChild(i).localPosition, $"animal {i} not left halfway");
        }
    }

    /// <summary>
    /// A beach picked on another screen re-spawns the animals. They must not come
    /// up visible just because the stage had been placed on the last visit.
    /// </summary>
    [Test]
    public void Spawner_BeachChange_OffTheRoute_SpawnsTheAnimalsHidden()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;

        RouteActiveChanged(spawner, false);
        spawner.HandlePlaceChanged(TestBeach);

        Assert.AreEqual(3, stage.childCount);
        for (int i = 0; i < 3; i++)
            Assert.IsFalse(stage.GetChild(i).gameObject.activeSelf, $"animal {i} spawned hidden");

        RouteActiveChanged(spawner, true);
        spawner.Tick(6f, camera);
        AssertOnTheArc(spawner, camera, Range, "after coming back");
    }

    // =====================================================================
    // BeachSharkSpawner — calling the animals over
    // =====================================================================

    /// <summary>A spawner on the AR route, with the test beach's three animals
    /// placed by the timed fallback in front of <paramref name="camera"/>.</summary>
    BeachSharkSpawner MakePlacedSpawner(Transform camera)
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);
        spawner.Tick(6f, camera);
        Assert.IsTrue(spawner.IsPlaced, "precondition: placed");
        return spawner;
    }

    /// <summary>Asserts the three animals sit exactly on the arc of
    /// <paramref name="range"/> in front of <paramref name="camera"/>.</summary>
    void AssertOnTheArc(BeachSharkSpawner spawner, Transform camera, float range, string what)
    {
        Transform stage = spawner.transform;
        AssertNear(camera.position, stage.position, what + ": stage at the camera");
        for (int i = 0; i < 3; i++)
        {
            Transform animal = stage.GetChild(i);
            Assert.IsTrue(animal.gameObject.activeSelf, $"{what}: animal {i} showing");
            AssertNear(Slot(i, 3, range), animal.localPosition, $"{what}: animal {i} slot");
            Assert.That(Vector3.Distance(animal.position, camera.position), Is.LessThanOrEqualTo(MaxDistance + Eps),
                $"{what}: animal {i} within the cap");
        }
    }

    [Test]
    public void Spawner_Call_WithNoAnimals_OrOffTheRoute_DoesNothing()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform stage = spawner.transform;
        Transform camera = MakeCamera(new Vector3(4f, 1.5f, 4f), Quaternion.Euler(0f, 90f, 0f));

        // On the route, but no beach resolved: nothing to call.
        spawner.BeginPlacement();
        Assert.IsFalse(spawner.CallAnimals(camera), "no animals");
        Assert.IsFalse(spawner.IsPlaced, "the wait goes on");
        AssertNear(Vector3.zero, stage.position, "stage untouched");

        // Animals, but the AR route is not the one on screen.
        BeachSharkSpawner offRoute = MakeSpawner(out _);
        offRoute.HandlePlaceChanged(TestBeach);
        Assert.IsFalse(offRoute.CallAnimals(camera), "route not active");
        Assert.IsFalse(offRoute.IsPlaced);
        Assert.IsFalse(offRoute.transform.GetChild(0).gameObject.activeSelf, "still hidden");
        AssertNear(Vector3.zero, offRoute.transform.position, "stage untouched");
    }

    [Test]
    public void Spawner_Call_DuringTheSeaWait_PlacesAtOnce_AtTheCallRange()
    {
        BeachSharkSpawner spawner = MakeSpawner(out _);
        Transform camera = MakeCamera(new Vector3(2f, 1.5f, -3f), Quaternion.Euler(10f, 90f, 0f));

        spawner.BeginPlacement();
        spawner.HandlePlaceChanged(TestBeach);
        spawner.Tick(1f, camera);
        Assert.IsFalse(spawner.IsPlaced, "precondition: still waiting for the sea");

        Assert.IsTrue(spawner.CallAnimals(camera));

        Assert.IsTrue(spawner.IsPlaced, "the call ends the wait");
        Assert.IsFalse(spawner.IsGliding, "nothing was showing, so nothing glides");
        AssertNear(Vector3.right, spawner.transform.forward, "stage yawed to the camera's heading");
        AssertOnTheArc(spawner, camera, CallRange, "after the call");
        AssertNear(new Vector3(2f + CallRange, 1.5f - Depth, -3f), spawner.transform.GetChild(1).position, "animal 1 world position");

        // The wait is over for good: a later tick does not re-place at the spawn range.
        spawner.Tick(10f, camera);
        AssertOnTheArc(spawner, camera, CallRange, "after the old timeout");
    }

    [Test]
    public void Spawner_Call_AfterPlacement_GlidesTheAnimals_InFrontOfTheNewHeading()
    {
        Transform camera = MakeCamera(new Vector3(1f, 1.5f, 1f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;
        AssertOnTheArc(spawner, camera, Range, "at spawn");

        var before = new Vector3[3];
        for (int i = 0; i < 3; i++) before[i] = stage.GetChild(i).position;

        // The user turns to the right and calls.
        camera.rotation = Quaternion.Euler(0f, 90f, 0f);
        Assert.IsTrue(spawner.CallAnimals(camera));

        Assert.IsTrue(spawner.IsGliding);
        for (int i = 0; i < 3; i++)
        {
            Assert.IsTrue(stage.GetChild(i).gameObject.activeSelf, $"animal {i} stays visible");
            AssertNear(before[i], stage.GetChild(i).position, $"animal {i} has not jumped", 1e-3f);
        }

        // Part of the way there.
        spawner.TickGlide(CallGlideSeconds * 0.5f);
        Assert.IsTrue(spawner.IsGliding);
        for (int i = 0; i < 3; i++)
        {
            float radius = HorizontalDistance(stage.GetChild(i).position, camera.position);
            Assert.That(radius, Is.InRange(CallRange - 1e-3f, Range + 1e-3f), $"animal {i} mid-glide radius");
        }

        // And home.
        spawner.TickGlide(CallGlideSeconds);
        Assert.IsFalse(spawner.IsGliding);
        AssertNear(Vector3.right, stage.forward, "stage yawed to the new heading");
        AssertOnTheArc(spawner, camera, CallRange, "after the glide");
        AssertNear(new Vector3(1f + CallRange, 1.5f - Depth, 1f), stage.GetChild(1).position, "animal 1 dead ahead of the new heading");
        AssertNear(Quaternion.Euler(0f, -70f, 0f) * Vector3.forward, stage.GetChild(0).localRotation * Vector3.forward, "animal 0 rotation snapped to its slot");

        // A tick with no glide running changes nothing.
        spawner.TickGlide(1f);
        AssertOnTheArc(spawner, camera, CallRange, "after an idle tick");
    }

    [Test]
    public void Spawner_Call_WithTheAnimalsBehindTheUser_NeverBringsThemThroughThePhone()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;

        // The user turns right round: every animal is now behind them.
        camera.rotation = Quaternion.Euler(0f, 180f, 0f);
        Assert.IsTrue(spawner.CallAnimals(camera));

        const int steps = 30;
        for (int step = 0; step < steps + 2; step++)
        {
            for (int i = 0; i < 3; i++)
            {
                Vector3 p = stage.GetChild(i).position;
                Assert.That(HorizontalDistance(p, camera.position), Is.GreaterThan(0.5f), $"step {step}: animal {i} keeps clear of the phone");
                Assert.That(Vector3.Distance(p, camera.position), Is.LessThanOrEqualTo(MaxDistance + 1e-3f), $"step {step}: animal {i} within the cap");
            }
            spawner.TickGlide(CallGlideSeconds / steps);
        }

        Assert.IsFalse(spawner.IsGliding);
        AssertNear(Vector3.back, stage.forward, "stage faces the new heading");
        AssertOnTheArc(spawner, camera, CallRange, "after the glide");
    }

    [Test]
    public void Spawner_Call_WithNoGlideTime_MovesTheAnimalsAtOnce()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Poke(spawner, "callGlideSeconds", 0f);

        camera.SetPositionAndRotation(new Vector3(5f, 1.5f, 0f), Quaternion.Euler(0f, -90f, 0f));
        Assert.IsTrue(spawner.CallAnimals(camera));

        Assert.IsFalse(spawner.IsGliding);
        AssertOnTheArc(spawner, camera, CallRange, "after the call");
    }

    [Test]
    public void Spawner_ASecondCall_MidGlide_StartsFromWhereTheAnimalsAre()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;

        camera.rotation = Quaternion.Euler(0f, 120f, 0f);
        spawner.CallAnimals(camera);
        spawner.TickGlide(CallGlideSeconds * 0.5f);

        var midway = new Vector3[3];
        for (int i = 0; i < 3; i++) midway[i] = stage.GetChild(i).position;

        camera.rotation = Quaternion.Euler(0f, -60f, 0f);
        Assert.IsTrue(spawner.CallAnimals(camera));

        Assert.IsTrue(spawner.IsGliding);
        for (int i = 0; i < 3; i++)
            AssertNear(midway[i], stage.GetChild(i).position, $"animal {i} carries on from its mid-glide position", 1e-3f);

        spawner.TickGlide(CallGlideSeconds);
        AssertOnTheArc(spawner, camera, CallRange, "after the second glide");
    }

    [Test]
    public void Spawner_ReenteringTheRoute_ForgetsTheCall_AndRestoresTheSpawnRange()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);

        spawner.CallAnimals(camera);
        spawner.TickGlide(CallGlideSeconds * 0.3f);
        Assert.IsTrue(spawner.IsGliding, "precondition: left mid-glide");

        // Away and back.
        spawner.BeginPlacement();
        Assert.IsFalse(spawner.IsGliding, "re-entering cancels the glide");
        Assert.IsFalse(spawner.transform.GetChild(0).gameObject.activeSelf, "hidden while waiting again");
        spawner.TickGlide(1f);   // a stray tick must not move or show anything
        Assert.IsFalse(spawner.transform.GetChild(0).gameObject.activeSelf);

        spawner.Tick(6f, camera);
        AssertOnTheArc(spawner, camera, Range, "after re-entering");
    }

    [Test]
    public void Spawner_BeachChange_MidGlide_DoesNotThrow_AndKeepsTheCallRange()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;

        camera.rotation = Quaternion.Euler(0f, 90f, 0f);
        spawner.CallAnimals(camera);
        spawner.TickGlide(CallGlideSeconds * 0.4f);

        Assert.DoesNotThrow(() => spawner.HandlePlaceChanged(TestBeach), "re-spawn mid-glide");
        Assert.IsFalse(spawner.IsGliding, "the glide ended with the animals it was moving");
        Assert.DoesNotThrow(() => spawner.TickGlide(0.1f));

        Assert.AreEqual(3, stage.childCount, "the old animals are gone");
        AssertOnTheArc(spawner, camera, CallRange, "the new animals take the called slots");

        // A beach with no animals, then a call: nothing to call, nothing thrown.
        Assert.DoesNotThrow(() => spawner.HandlePlaceChanged("Nowhere"));
        Assert.AreEqual(0, stage.childCount);
        Assert.IsFalse(spawner.CallAnimals(camera));
    }

    [Test]
    public void Spawner_AnAnimalDestroyedMidGlide_DoesNotThrow()
    {
        Transform camera = MakeCamera(new Vector3(0f, 1.5f, 0f), Quaternion.identity);
        BeachSharkSpawner spawner = MakePlacedSpawner(camera);
        Transform stage = spawner.transform;

        camera.rotation = Quaternion.Euler(0f, 90f, 0f);
        spawner.CallAnimals(camera);
        spawner.TickGlide(CallGlideSeconds * 0.4f);

        Object.DestroyImmediate(stage.GetChild(1).gameObject);

        Assert.DoesNotThrow(() => spawner.TickGlide(CallGlideSeconds * 0.2f), "mid-glide tick");
        Assert.DoesNotThrow(() => spawner.TickGlide(CallGlideSeconds), "final snap");
        Assert.IsFalse(spawner.IsGliding);
        Assert.DoesNotThrow(() => spawner.CallAnimals(camera), "calling again with a dead instance in the list");

        // The survivors keep the slots of a row of three.
        spawner.TickGlide(CallGlideSeconds);
        AssertNear(Slot(0, 3, CallRange), stage.GetChild(0).localPosition, "animal 0 slot");
        AssertNear(Slot(2, 3, CallRange), stage.GetChild(1).localPosition, "animal 2 slot");
    }

    // =====================================================================
    // The two hooks the spawner listens to
    // =====================================================================

    [Test]
    public void SeaDetector_ClassificationCount_GoesUpOncePerResult()
    {
        var detector = Track(new GameObject("sea detector (test)")).AddComponent<SeaDetector>();
        Assert.AreEqual(0, detector.ClassificationCount);

        Classified(detector, 0.1f);
        Assert.AreEqual(1, detector.ClassificationCount);
        Classified(detector, 0.9f);
        Assert.AreEqual(2, detector.ClassificationCount);
    }

    [Test]
    public void ScreenManager_ArRouteActive_FollowsTheRoute_AndFiresOnlyOnChange()
    {
        var manager = Track(new GameObject("ScreenManager (test)")).AddComponent<ScreenManager>();
        // Keeps Apply() away from Application.targetFrameRate / QualitySettings.
        Poke(manager, "useOptimizedPerformance", false);

        var events = new List<bool>();
        manager.ArRouteActiveChanged += events.Add;

        Call(manager, "Start");   // no splash panel assigned => not in splash
        Assert.IsFalse(manager.IsArRouteActive);
        Assert.AreEqual(0, events.Count, "no event while nothing changed");

        manager.SetRoute(AppRoutes.Mergulho);
        Assert.IsTrue(manager.IsArRouteActive);
        manager.SetRoute(AppRoutes.Mergulho);
        manager.SetRoute(AppRoutes.Praias);
        Assert.IsFalse(manager.IsArRouteActive);
        manager.SetRoute(AppRoutes.Home);

        CollectionAssert.AreEqual(new[] { true, false }, events);
    }

    // =====================================================================
    // ArViewModeController
    // =====================================================================

    [Test]
    public void Controller_NothingSaved_DefaultsToSeaLocked_PinsTheCamera_AndDisablesTheGate()
    {
        cam.localPosition = new Vector3(0.7f, 0.2f, -1.3f);   // whatever the driver had written
        Assert.IsTrue(gate.enabled, "precondition");

        ArViewModeController controller = MakeController();

        Assert.AreEqual(ArViewMode.SeaLocked, controller.defaultMode, "the authored default");
        Assert.AreEqual(ArViewMode.SeaLocked, controller.Mode);
        Assert.AreEqual(TrackedPoseDriver.TrackingType.RotationOnly, driver.trackingType);
        Assert.AreEqual(Vector3.zero, cam.localPosition);
        Assert.IsFalse(gate.enabled);
        Assert.IsFalse(PlayerPrefs.HasKey(ArViewModeController.PrefsKey), "loading a default saves nothing");
    }

    [Test]
    public void Controller_DefaultModeFreeWalk_IsTodaysBehaviour()
    {
        cam.localPosition = new Vector3(0.7f, 0.2f, -1.3f);

        ArViewModeController controller = MakeController(ArViewMode.FreeWalk);

        Assert.AreEqual(ArViewMode.FreeWalk, controller.Mode);
        Assert.AreEqual(TrackedPoseDriver.TrackingType.RotationAndPosition, driver.trackingType);
        Assert.IsTrue(gate.enabled);
        AssertNear(new Vector3(0.7f, 0.2f, -1.3f), cam.localPosition, "camera position left to the driver");
    }

    [Test]
    public void Controller_SetMode_SwitchesTracking_AndTheGateFollows()
    {
        ArViewModeController controller = MakeController();
        int frame = Time.frameCount;

        controller.SetMode(ArViewMode.FreeWalk);
        Assert.AreEqual(ArViewMode.FreeWalk, controller.Mode);
        Assert.AreEqual(TrackedPoseDriver.TrackingType.RotationAndPosition, driver.trackingType);
        Assert.IsFalse(gate.enabled, "the gate waits until the origin has been re-aligned");

        controller.Step(frame);
        Assert.IsFalse(gate.enabled, "not in the frame of the switch: the driver has not written yet");
        controller.Step(frame + 1);
        Assert.IsTrue(gate.enabled, "FreeWalk re-enables the gate");

        controller.SetMode(ArViewMode.SeaLocked);
        Assert.AreEqual(TrackedPoseDriver.TrackingType.RotationOnly, driver.trackingType);
        Assert.AreEqual(Vector3.zero, cam.localPosition);
        Assert.IsFalse(gate.enabled, "SeaLocked disables it again");
    }

    [Test]
    public void Controller_FreeWalkToSeaLocked_KeepsTheCameraWorldPosition()
    {
        originGo.transform.position = new Vector3(0.5f, 0f, 0.25f);
        ArViewModeController controller = MakeController(ArViewMode.FreeWalk);
        DriverUpdate(new Vector3(1.2f, 0.1f, -3f));
        Vector3 before = cam.position;

        controller.SetMode(ArViewMode.SeaLocked);

        Assert.AreEqual(Vector3.zero, cam.localPosition, "pinned");
        AssertNear(before, cam.position, "camera world position across the switch");
        Assert.AreEqual(Quaternion.identity, originGo.transform.rotation, "paid for by translation only");

        // ARCore keeps hallucinating translation; the driver ignores it now.
        DriverUpdate(new Vector3(4f, 0.5f, -9f));
        controller.Step(Time.frameCount + 1);
        AssertNear(before, cam.position, "and it stays there");
    }

    [Test]
    public void Controller_SeaLockedToFreeWalk_KeepsTheCameraWorldPosition()
    {
        originGo.transform.position = new Vector3(-2f, 0f, 1f);
        ArViewModeController controller = MakeController();
        Vector3 before = cam.position;
        int frame = Time.frameCount;

        controller.SetMode(ArViewMode.FreeWalk);
        // The driver's next update drops the session position onto the camera.
        var session = new Vector3(2f, 0.3f, -1.5f);
        DriverUpdate(session);
        Assert.That(Vector3.Distance(before, cam.position), Is.GreaterThan(1f), "precondition: the raw write does jump");

        controller.Step(frame + 1);

        AssertNear(before, cam.position, "camera world position across the switch");
        AssertNear(session, cam.localPosition, "the camera transform itself still belongs to the driver");
        Assert.IsTrue(gate.enabled);

        // Settled: later steps must not keep dragging the origin.
        Vector3 originAfter = originGo.transform.position;
        DriverUpdate(session + new Vector3(0.4f, 0f, 0f));   // the user really walks
        controller.Step(frame + 2);
        AssertNear(originAfter, originGo.transform.position, "origin untouched after settling");
        AssertNear(before + new Vector3(0.4f, 0f, 0f), cam.position, "real motion passes in FreeWalk");
    }

    [Test]
    public void Controller_RepeatedToggling_NeverMovesTheView()
    {
        ArViewModeController controller = MakeController();
        var session = new Vector3(0.4f, 0.1f, 1.2f);
        Vector3 expected = cam.position;
        int frame = Time.frameCount;

        for (int i = 0; i < 4; i++)
        {
            controller.SetMode(ArViewMode.FreeWalk);
            DriverUpdate(session);
            controller.Step(++frame);
            AssertNear(expected, cam.position, $"round {i}: to FreeWalk");

            // Walk a little while free: that motion is real and is kept.
            var stride = new Vector3(0.3f, 0f, -0.2f);
            session += stride;
            expected += stride;
            DriverUpdate(session);
            controller.Step(++frame);
            AssertNear(expected, cam.position, $"round {i}: walking");

            controller.SetMode(ArViewMode.SeaLocked);
            AssertNear(expected, cam.position, $"round {i}: to SeaLocked");

            // Session drift while locked is invisible.
            session += new Vector3(-1f, 0.2f, 0.7f);
            DriverUpdate(session);
            controller.Step(++frame);
            AssertNear(expected, cam.position, $"round {i}: locked");
        }
    }

    [Test]
    public void Controller_TogglingBackBeforeTheSwitchSettled_StillKeepsTheView()
    {
        ArViewModeController controller = MakeController();
        Vector3 before = cam.position;
        int frame = Time.frameCount;

        controller.SetMode(ArViewMode.FreeWalk);
        DriverUpdate(new Vector3(3f, 0f, 3f));     // driver wrote, Step has not run yet
        controller.SetMode(ArViewMode.SeaLocked);

        AssertNear(before, cam.position, "back where the view was before both switches");
        Assert.IsFalse(gate.enabled);

        controller.Step(frame + 1);
        AssertNear(before, cam.position, "the cancelled switch must not settle later");
        Assert.IsFalse(gate.enabled, "nor re-enable the gate in SeaLocked");
    }

    [Test]
    public void Controller_Choice_PersistsViaPlayerPrefs()
    {
        ArViewModeController first = MakeController();
        first.SetMode(ArViewMode.FreeWalk);
        Assert.AreEqual((int)ArViewMode.FreeWalk, PlayerPrefs.GetInt(ArViewModeController.PrefsKey, -1));

        // "Next launch": a fresh controller whose default says otherwise.
        Object.DestroyImmediate(first);
        ArViewModeController second = MakeController(ArViewMode.SeaLocked);
        Assert.AreEqual(ArViewMode.FreeWalk, second.Mode, "the saved choice wins over defaultMode");
        Assert.AreEqual(TrackedPoseDriver.TrackingType.RotationAndPosition, driver.trackingType);
        Assert.IsTrue(gate.enabled);

        second.SetMode(ArViewMode.SeaLocked);
        Assert.AreEqual((int)ArViewMode.SeaLocked, PlayerPrefs.GetInt(ArViewModeController.PrefsKey, -1));
    }

    [Test]
    public void Controller_UnknownSavedValue_FallsBackToDefaultMode()
    {
        PlayerPrefs.SetInt(ArViewModeController.PrefsKey, 42);
        Assert.AreEqual(ArViewMode.SeaLocked, MakeController(ArViewMode.SeaLocked).Mode);
    }

    [Test]
    public void Controller_ModeChanged_FiresOncePerActualChange()
    {
        ArViewModeController controller = MakeController();
        int fired = 0;
        controller.ModeChanged += () => fired++;

        controller.SetMode(ArViewMode.SeaLocked);   // already there
        Assert.AreEqual(0, fired);
        controller.SetMode(ArViewMode.FreeWalk);
        controller.SetMode(ArViewMode.FreeWalk);
        Assert.AreEqual(1, fired);
        controller.SetMode(ArViewMode.SeaLocked);
        Assert.AreEqual(2, fired);
    }

    [Test]
    public void Controller_ModeIsReadable_BeforeAwakeHasRun()
    {
        // A UI built in OnEnable may ask before this component's Awake.
        var controller = hostGo.AddComponent<ArViewModeController>();
        Assert.AreEqual(ArViewMode.SeaLocked, controller.Mode);
        Assert.IsFalse(gate.enabled, "the lazy initialisation applied the mode too");
    }

    [Test]
    public void Controller_WithoutARig_IsInert_ButStillRemembersTheChoice()
    {
        var lonely = Track(new GameObject("no gate here")).AddComponent<ArViewModeController>();
        int fired = 0;
        lonely.ModeChanged += () => fired++;

        lonely.EnsureInitialized();
        Assert.AreEqual(ArViewMode.SeaLocked, lonely.Mode);

        Assert.DoesNotThrow(() => lonely.SetMode(ArViewMode.FreeWalk));
        Assert.DoesNotThrow(() => lonely.Step(Time.frameCount + 1));
        Assert.AreEqual(ArViewMode.FreeWalk, lonely.Mode);
        Assert.AreEqual(1, fired);
        Assert.AreEqual((int)ArViewMode.FreeWalk, PlayerPrefs.GetInt(ArViewModeController.PrefsKey, -1));

        // The untouched rig in this fixture proves nothing was reached by accident.
        Assert.AreEqual(TrackedPoseDriver.TrackingType.RotationAndPosition, driver.trackingType);
        Assert.IsTrue(gate.enabled);
    }

    // =====================================================================
    // ArRotationHealthCore
    // =====================================================================

    /// <summary>A phone orientation that wanders by a few degrees per second.</summary>
    static Quaternion[] WanderingOrientations(int count)
    {
        var result = new Quaternion[count];
        Quaternion q = Quaternion.Euler(12f, -40f, 5f);
        for (int i = 0; i < count; i++)
        {
            result[i] = q;
            var axis = new Vector3(Mathf.Sin(i * 1.3f), Mathf.Cos(i * 0.7f), Mathf.Sin(i * 2.1f + 1f)).normalized;
            q *= Quaternion.AngleAxis(0.5f + 7.5f * Mathf.Abs(Mathf.Sin(i * 0.9f)), axis);
        }
        return result;
    }

    [Test]
    public void RotationHealth_AngleDeg_ResolvesAnglesQuaternionAngleRoundsToZero()
    {
        Quaternion tiny = Quaternion.AngleAxis(0.03f, Vector3.up);
        Assert.AreEqual(0.03f, ArRotationHealthCore.AngleDeg(Quaternion.identity, tiny), 0.002f);
        Assert.AreEqual(0f, ArRotationHealthCore.AngleDeg(tiny, tiny), 1e-4f);
        Assert.AreEqual(90f, ArRotationHealthCore.AngleDeg(Quaternion.identity, Quaternion.AngleAxis(90f, Vector3.right)), 1e-3f);
        // q and -q are the same rotation.
        var negated = new Quaternion(-tiny.x, -tiny.y, -tiny.z, -tiny.w);
        Assert.AreEqual(0f, ArRotationHealthCore.AngleDeg(tiny, negated), 1e-4f);
    }

    [Test]
    public void RotationHealth_SameMotion_InDifferentAxisConventions_ShowsNoMismatch()
    {
        // The two streams describe ONE physical motion, but through unrelated
        // frames on both sides — as ARCore's camera rotation and the Android game
        // rotation vector do. Nothing converts between them.
        Quaternion arWorld = Quaternion.Euler(0f, 123f, 0f);
        Quaternion imuWorld = Quaternion.Euler(-90f, 31f, 0f);
        Quaternion imuBody = Quaternion.Euler(0f, 0f, 90f);

        var core = new ArRotationHealthCore();
        Quaternion[] motion = WanderingOrientations(ArRotationHealthCore.WindowSeconds + 1);
        float largestDelta = 0f;
        for (int i = 0; i < motion.Length; i++)
        {
            var second = core.AddSample(arWorld * motion[i], imuWorld * motion[i] * imuBody, sessionTracking: true);
            Assert.AreEqual(i > 0, second.valid, "the first sample only seeds the reference");
            if (!second.valid) continue;
            largestDelta = Mathf.Max(largestDelta, second.imuDeltaDeg);
            Assert.That(second.mismatchDeg, Is.LessThan(0.01f), $"second {i}");
            Assert.IsFalse(second.arFrozen);
            Assert.IsFalse(second.stillMismatchAlarm);
            Assert.IsFalse(second.leftTracking);
        }
        Assert.That(largestDelta, Is.GreaterThan(5f), "the motion must actually rotate, or the test proves nothing");

        Assert.IsTrue(core.WindowComplete);
        ArRotationHealthCore.Window window = core.TakeWindow();
        Assert.AreEqual(ArRotationHealthCore.WindowSeconds, window.seconds);
        Assert.That(window.maxMismatchDeg, Is.LessThan(0.01f));
        Assert.That(window.maxStillMismatchDeg, Is.LessThan(0.01f));
        Assert.AreEqual(0, window.frozenSeconds);
        Assert.AreEqual(0, window.notTrackingSeconds);

        Assert.IsFalse(core.WindowComplete, "taking the window starts a new one");
        Assert.AreEqual(0, core.Current.seconds);
    }

    [Test]
    public void RotationHealth_ArFrozen_WhileTheImuRotates_IsCountedAsFrozen()
    {
        var core = new ArRotationHealthCore();
        Quaternion ar = Quaternion.Euler(10f, 20f, 30f);
        for (int i = 0; i <= 6; i++)
        {
            var second = core.AddSample(ar, Quaternion.AngleAxis(5f * i, Vector3.up), sessionTracking: true);
            if (i == 0) continue;
            Assert.IsTrue(second.arFrozen, $"second {i}");
            Assert.IsFalse(second.imuStill);
            Assert.IsFalse(second.stillMismatchAlarm, "frozen is its own signal, not a still-second mismatch");
            Assert.AreEqual(5f, second.mismatchDeg, 0.01f);
        }

        ArRotationHealthCore.Window window = core.Current;
        Assert.AreEqual(6, window.frozenSeconds);
        Assert.AreEqual(0, window.stillSeconds);
        Assert.AreEqual(5f, window.maxMismatchDeg, 0.01f);
        Assert.AreEqual(0f, window.maxStillMismatchDeg, "no still seconds, so no still mismatch");
    }

    [Test]
    public void RotationHealth_ArJumps_WhileTheImuIsStill_IsReportedAsStillMismatch()
    {
        var core = new ArRotationHealthCore();
        Quaternion ar = Quaternion.identity;
        // Hand tremor: a few tenths of a degree back and forth.
        Quaternion Imu(int i) => Quaternion.AngleAxis(i % 2 == 0 ? 0f : 0.3f, Vector3.right);

        core.AddSample(ar, Imu(0), true);
        var calm = core.AddSample(ar, Imu(1), true);
        Assert.IsTrue(calm.imuStill);
        Assert.IsFalse(calm.stillMismatchAlarm, "0.3° of tremor against a steady ARCore is fine");

        ar *= Quaternion.AngleAxis(4f, Vector3.up);   // ARCore's rotation lurches
        var jump = core.AddSample(ar, Imu(2), true);
        Assert.IsTrue(jump.imuStill);
        Assert.AreEqual(4f, jump.arDeltaDeg, 0.01f);
        Assert.AreEqual(3.7f, jump.mismatchDeg, 0.01f);
        Assert.IsTrue(jump.stillMismatchAlarm);
        Assert.IsFalse(jump.arFrozen);

        var after = core.AddSample(ar, Imu(3), true);
        Assert.IsFalse(after.stillMismatchAlarm, "one lurch, one alarm");

        ArRotationHealthCore.Window window = core.Current;
        Assert.AreEqual(3, window.seconds);
        Assert.AreEqual(3, window.stillSeconds);
        Assert.AreEqual(3.7f, window.maxStillMismatchDeg, 0.01f);
        Assert.AreEqual(3.7f, window.maxMismatchDeg, 0.01f);
        Assert.AreEqual(0, window.frozenSeconds);
    }

    [Test]
    public void RotationHealth_TrackingLoss_IsCounted_AndFlaggedOnTheEdgeOnly()
    {
        var core = new ArRotationHealthCore();
        Quaternion q = Quaternion.identity;

        Assert.IsFalse(core.AddSample(q, q, false).leftTracking, "initialising at start-up is not 'leaving'");
        Assert.IsFalse(core.AddSample(q, q, true).leftTracking);
        Assert.IsTrue(core.AddSample(q, q, false).leftTracking, "tracking -> not tracking");
        Assert.IsFalse(core.AddSample(q, q, false).leftTracking, "still lost: no second edge");
        Assert.IsFalse(core.AddSample(q, q, true).leftTracking);

        Assert.AreEqual(4, core.Current.seconds);
        Assert.AreEqual(2, core.Current.notTrackingSeconds);
    }

    [Test]
    public void RotationHealth_Interrupt_ReseedsTheReference_ButKeepsTheWindow()
    {
        var core = new ArRotationHealthCore();
        Quaternion q = Quaternion.identity;
        core.AddSample(q, q, true);
        core.AddSample(q, q, true);
        Assert.AreEqual(1, core.Current.seconds);

        // The AR session was paused for a while; both streams moved on unrelatedly.
        core.Interrupt();
        var reseed = core.AddSample(Quaternion.AngleAxis(80f, Vector3.up), q, false);
        Assert.IsFalse(reseed.valid, "the gap is not one second of rotation");
        Assert.IsFalse(reseed.leftTracking);
        Assert.AreEqual(1, core.Current.seconds, "window kept");
        Assert.AreEqual(0f, core.Current.maxMismatchDeg, 1e-4f);

        core.Reset();
        Assert.AreEqual(0, core.Current.seconds);
    }
}
