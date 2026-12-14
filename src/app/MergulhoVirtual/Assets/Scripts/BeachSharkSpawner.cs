using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Spawns the current beach's animals and places them close to the user, toward
/// the sea.
///
/// The animals are children of the "stage" (<see cref="spawnRoot"/>, or this
/// transform when that slot is empty). Every time the Mergulho (AR) route becomes
/// active the stage is re-placed: moved to the AR camera and yawed toward where
/// the camera looks, with the animals laid out on an ARC around it — all within
/// <see cref="maxDistanceM"/> of the phone. The prefabs' own authored local
/// POSITION is ignored (all five carry the same one). Their authored local
/// rotation is kept and yawed by the slot's bearing, so a model authored
/// broadside stays broadside to the user wherever on the arc it sits.
///
/// When to place: as soon as <see cref="SeaDetector"/> reports the sea on a
/// classification that landed after the route became active (the user is
/// pointing at the sea, so the animals appear there), or after
/// <see cref="seaWaitSeconds"/> regardless, so content always appears. Until
/// then the instances are hidden — and they are hidden again when the route is
/// left, so no Animator runs under the UI.
///
/// <see cref="CallAnimals()"/> (the HUD's "call" button) brings the animals to
/// the user: the stage is re-placed at the camera's pose of that moment and the
/// animals move to the closer <see cref="callRangeM"/> arc in front of it,
/// gliding there over <see cref="callGlideSeconds"/> when they were already
/// showing. The closer arc stays in effect until the route is re-entered.
///
/// The arithmetic is in <see cref="SeaStagePlacement"/>.
/// </summary>
public class BeachSharkSpawner : MonoBehaviour
{
    [System.Serializable]
    public class BeachSharks
    {
        public string beachName;
        public GameObject[] sharkPrefabs;
    }

    [SerializeField] private GPSHandler gpsHandler;
    [SerializeField] private Transform spawnRoot;
    [SerializeField] private List<BeachSharks> beaches = new List<BeachSharks>();

    [Header("Sea-relative placement")]
    [Tooltip("Horizontal distance from the user to the animals (meters).")]
    [SerializeField] private float rangeM = 2.8f;

    [Tooltip("How far below the phone the animals sit (meters).")]
    [SerializeField] private float depthBelowCameraM = 0.5f;

    [Tooltip("Bearing between neighbouring animals (degrees). The arc is centred on where the user faces. Life-size 2.5-4 m sharks shown broadside need about 70 degrees not to overlap.")]
    [SerializeField] private float arcSpacingDeg = 70f;

    [Tooltip("Hard cap on the distance from the phone to any animal (meters, in 3D). Range and depth are clamped to it.")]
    [SerializeField] private float maxDistanceM = 3f;

    [Tooltip("Seconds to wait for the sea detector after the AR screen opens. After that the animals are placed in front of the camera anyway.")]
    [SerializeField] private float seaWaitSeconds = 6f;

    [Header("Calling the animals (the HUD button)")]
    [Tooltip("Horizontal distance from the user to the animals after a call (meters). Stays in effect until the AR screen is opened again.")]
    [SerializeField] private float callRangeM = 2f;

    [Tooltip("Seconds the animals take to swim to the user after a call. 0 = they jump there.")]
    [SerializeField] private float callGlideSeconds = 1.5f;

    [Header("Optional references (found in the scene when empty)")]
    [Tooltip("Tells the spawner the user is pointing at the sea. Empty = found in the scene; none = always the timed fallback.")]
    [SerializeField] private SeaDetector seaDetector;

    [Tooltip("Tells the spawner when the AR route becomes active. Empty = found in the scene; none = the route counts as active while this component is enabled.")]
    [SerializeField] private ScreenManager screenManager;

    private readonly List<GameObject> spawned = new List<GameObject>();

    // Parallel to `spawned`: each instance's local rotation as its prefab authored
    // it. The layout applies the slot's bearing ON TOP of this every time, so
    // laying out twice never accumulates a yaw.
    private readonly List<Quaternion> authoredRotations = new List<Quaternion>();

    // Placement state. "Placed" = the stage has been posed for the current visit
    // to the AR route and the instances are showing.
    private bool routeActive;
    private bool placed;
    private float secondsSinceActivation;
    private int classificationCountAtActivation;
    private ScreenManager subscribedScreenManager;

    // Call state. "Called" = the user called the animals during this visit, so
    // the layout uses callRangeM. The glide lists are parallel to `spawned` and
    // hold the world pose each instance had when the call was made.
    private bool called;
    private bool gliding;
    private float glideElapsed;
    private Vector3 glideCentre;
    private readonly List<Vector3> glideStartPositions = new List<Vector3>();
    private readonly List<Quaternion> glideStartRotations = new List<Quaternion>();

    /// <summary>The parent of the spawned animals — the transform that is posed.</summary>
    private Transform Stage => spawnRoot != null ? spawnRoot : transform;

    /// <summary>The horizontal range the layout uses right now.</summary>
    private float CurrentRangeM => called ? callRangeM : rangeM;

    /// <summary>True once the stage has been placed for the current visit to the AR route.</summary>
    internal bool IsPlaced => placed;

    /// <summary>True while the animals are swimming to the user after a call.</summary>
    internal bool IsGliding => gliding;

    void OnEnable()
    {
        if (screenManager == null) screenManager = FindFirstObjectByType<ScreenManager>();
        if (screenManager != null)
        {
            subscribedScreenManager = screenManager;
            subscribedScreenManager.ArRouteActiveChanged += HandleArRouteActiveChanged;
            routeActive = false;
            placed = false;
            if (screenManager.IsArRouteActive) BeginPlacement();
        }
        else
        {
            // No ScreenManager (a test scene): the AR route is simply "on".
            BeginPlacement();
        }

        if (gpsHandler == null)
        {
            Debug.LogWarning("[BeachSharkSpawner] GPSHandler reference is not assigned.");
            return;
        }

        gpsHandler.PlaceChanged += HandlePlaceChanged;
        HandlePlaceChanged(gpsHandler.CurrentPlaceName);
    }

    void OnDisable()
    {
        if (subscribedScreenManager != null)
        {
            subscribedScreenManager.ArRouteActiveChanged -= HandleArRouteActiveChanged;
            subscribedScreenManager = null;
        }
        routeActive = false;

        if (gpsHandler != null)
        {
            gpsHandler.PlaceChanged -= HandlePlaceChanged;
        }
        DespawnAll();
    }

    void Update()
    {
        if (routeActive && !placed) Tick(Time.deltaTime, null);
        if (gliding) TickGlide(Time.deltaTime);
    }

    void HandleArRouteActiveChanged(bool active)
    {
        if (active)
        {
            BeginPlacement();
            return;
        }

        // Leaving the AR route. The stage stays where it is, but the animals are
        // hidden: left active they kept their Animators (and skinned meshes)
        // running under an opaque UI for as long as the user stayed away.
        // BeginPlacement hides them on the way back in anyway, so nothing is
        // lost — the next visit re-places them from scratch.
        routeActive = false;   // stops the wait
        FinishGlide();         // nothing is left halfway through a glide
        // "Placed" means posed for the CURRENT visit and showing; that visit is
        // over. Without this a beach change made on another screen would spawn
        // the new animals visible (LayOutInstances shows them when placed).
        placed = false;
        SetInstancesVisible(false);
    }

    /// <summary>
    /// The AR route just became active: hide the animals and start waiting for
    /// the sea. The INSTANCES are hidden, never this GameObject — it also hosts
    /// <see cref="ObjectInteraction"/>. An earlier call is forgotten: the next
    /// placement is back at <see cref="rangeM"/>.
    /// </summary>
    internal void BeginPlacement()
    {
        routeActive = true;
        placed = false;
        called = false;
        gliding = false;
        secondsSinceActivation = 0f;

        if (seaDetector == null) seaDetector = FindFirstObjectByType<SeaDetector>();
        classificationCountAtActivation = seaDetector != null ? seaDetector.ClassificationCount : 0;

        SetInstancesVisible(false);
    }

    /// <summary>
    /// One frame of the wait: places the stage once the sea is seen on a fresh
    /// classification, or once <see cref="seaWaitSeconds"/> have passed.
    /// <paramref name="cameraOverride"/> is for EditMode tests; null means
    /// <c>Camera.main</c>, the AR camera.
    /// </summary>
    internal void Tick(float deltaTime, Transform cameraOverride)
    {
        if (!routeActive || placed) return;
        secondsSinceActivation += deltaTime;

        bool fresh = seaDetector != null && seaDetector.ClassificationCount != classificationCountAtActivation;
        // IsSeaVisible is smoothed and has hysteresis, so it can stay true for a
        // classification or two after the camera has turned away — in particular
        // across a visit to another screen. The latest RAW score has to agree,
        // or a sighting from the previous visit would aim the animals inland.
        bool seaVisible = seaDetector != null && seaDetector.IsSeaVisible
                          && seaDetector.RawScore >= seaDetector.onThreshold;
        if (!SeaStagePlacement.ShouldPlaceNow(secondsSinceActivation, fresh, seaVisible, seaWaitSeconds)) return;

        Transform cameraTransform = ResolveCamera(cameraOverride);
        if (cameraTransform == null) return;   // no AR camera yet — keep waiting

        PoseStageAt(cameraTransform);

        placed = true;
        LayOutInstances();   // also shows them

        Debug.Log($"[BeachSharkSpawner] Stage placed after {secondsSinceActivation:F1} s " +
                  $"({(fresh && seaVisible ? "sea in view" : "timed fallback")}), {spawned.Count} animal(s).");
        Diag.Event("shark_placed",
            "reason", fresh && seaVisible ? "sea_seen" : "fallback_timeout",
            "sea", seaDetector != null ? seaDetector.RawScore : -1f,
            "waited_s", secondsSinceActivation,
            "beach", gpsHandler != null ? gpsHandler.CurrentPlaceName ?? "" : "",
            "count", spawned.Count);
    }

    /// <summary>
    /// Brings the animals to the user (the Mergulho HUD's "call" button): the
    /// stage is re-placed at the AR camera's CURRENT position and heading, and the
    /// animals take the <see cref="callRangeM"/> arc in front of it.
    /// </summary>
    /// <returns>
    /// False, with nothing changed, when there is nothing to call: the AR route is
    /// not active, the current beach has no animals (or no beach is resolved), or
    /// there is no AR camera.
    /// </returns>
    /// <remarks>
    /// Animals that were already showing GLIDE to their new slots over
    /// <see cref="callGlideSeconds"/> (see <see cref="TickGlide"/>). A call made
    /// while the spawner is still waiting for the sea ends the wait — the user
    /// asked for the animals explicitly — and they simply appear in place.
    /// </remarks>
    public bool CallAnimals() => CallAnimals(null);

    /// <summary><see cref="CallAnimals()"/> with the camera supplied — the
    /// EditMode test seam, like <see cref="Tick"/>'s. Null means
    /// <c>Camera.main</c>.</summary>
    internal bool CallAnimals(Transform cameraOverride)
    {
        if (!routeActive || spawned.Count == 0) return false;

        Transform cameraTransform = ResolveCamera(cameraOverride);
        if (cameraTransform == null) return false;

        bool wasPlaced = placed;
        bool glide = wasPlaced && callGlideSeconds > 0f;

        // Where the animals are NOW, in world space, before the stage moves under
        // them. A call made mid-glide starts from the mid-glide poses.
        glideStartPositions.Clear();
        glideStartRotations.Clear();
        if (glide)
        {
            foreach (GameObject instance in spawned)
            {
                bool alive = instance != null;
                glideStartPositions.Add(alive ? instance.transform.position : Vector3.zero);
                glideStartRotations.Add(alive ? instance.transform.rotation : Quaternion.identity);
            }
        }

        PoseStageAt(cameraTransform);

        placed = true;
        called = true;
        gliding = false;
        LayOutInstances();   // the target slots; also shows the instances

        if (glide)
        {
            glideCentre = Stage.position;
            glideElapsed = 0f;
            gliding = true;
            ApplyGlide(0f);   // back to where they were; TickGlide takes them over
        }

        Debug.Log($"[BeachSharkSpawner] Animals called: {spawned.Count} animal(s) to {callRangeM:F1} m " +
                  $"({(glide ? "gliding" : wasPlaced ? "moved at once" : "placed at once, ending the sea wait")}).");
        Diag.Event("shark_called",
            "beach", gpsHandler != null ? gpsHandler.CurrentPlaceName ?? "" : "",
            "count", spawned.Count,
            "preempted_wait", !wasPlaced);

        return true;
    }

    /// <summary>
    /// One frame of a call glide: moves every animal along
    /// <see cref="SeaStagePlacement.GlidePosition"/> toward its slot, and snaps
    /// them exactly onto the slots when the time is up. Does nothing when no
    /// glide is running.
    /// </summary>
    internal void TickGlide(float deltaTime)
    {
        if (!gliding) return;
        glideElapsed += deltaTime;

        if (callGlideSeconds <= 0f || glideElapsed >= callGlideSeconds)
        {
            FinishGlide();
            return;
        }
        ApplyGlide(glideElapsed / callGlideSeconds);
    }

    /// <summary>Ends a running glide with the animals exactly on their slots.</summary>
    void FinishGlide()
    {
        if (!gliding) return;
        gliding = false;
        LayOutInstances();
    }

    /// <summary>Poses every instance <paramref name="t"/> (0..1) of the way from
    /// its pose at the call to its slot.</summary>
    void ApplyGlide(float t)
    {
        Transform stage = Stage;
        float eased = SeaStagePlacement.GlideEase(t);
        int count = spawned.Count;
        for (int i = 0; i < count && i < glideStartPositions.Count; i++)
        {
            GameObject instance = spawned[i];
            if (instance == null) continue;   // destroyed mid-glide

            SeaStagePlacement.AnimalSlot(i, count, CurrentRangeM, depthBelowCameraM, arcSpacingDeg, maxDistanceM,
                out Vector3 slotPosition, out float bearingDeg);
            Vector3 targetPosition = stage.TransformPoint(slotPosition);
            Quaternion targetRotation = stage.rotation * SlotRotation(i, bearingDeg);

            instance.transform.SetPositionAndRotation(
                SeaStagePlacement.GlidePosition(glideStartPositions[i], targetPosition, glideCentre, t),
                Quaternion.Slerp(glideStartRotations[i], targetRotation, eased));
        }
    }

    internal void HandlePlaceChanged(string placeName)
    {
        DespawnAll();
        if (string.IsNullOrEmpty(placeName)) return;

        BeachSharks match = beaches.Find(b => b.beachName == placeName);
        if (match == null || match.sharkPrefabs == null) return;

        Transform parent = Stage;
        foreach (GameObject prefab in match.sharkPrefabs)
        {
            if (prefab == null) continue;
            GameObject instance = Instantiate(prefab, parent);
            instance.name = prefab.name;
            // Makes the instance tappable and tells ObjectInteraction which
            // species it is. The prefab NAME is the key: the five shark prefabs
            // and the five AnimalDef assets under Resources/Animals share their
            // file names ("tiger_shark"), which is the same key
            // beaches_content.json and ISpeciesCatalog use. Attach also fits a
            // collider, because the Prefab Variants of the Sketchfab FBXs have
            // none — see ArSpeciesTarget. It runs BEFORE the instance is moved or
            // hidden: the collider is fitted from the renderers' current bounds.
            ArSpeciesTarget.Attach(instance, prefab.name);
            spawned.Add(instance);
            authoredRotations.Add(prefab.transform.localRotation);
        }

        // A beach change mid-visit keeps the stage where it is: the new animals
        // take the same slots (at the range in effect, so a call is not undone),
        // and show only if the stage is already placed.
        LayOutInstances();
    }

    /// <summary>Moves the stage to the camera and yaws it toward the camera's heading.</summary>
    void PoseStageAt(Transform cameraTransform)
    {
        SeaStagePlacement.StagePose(cameraTransform.position, cameraTransform.forward, cameraTransform.up,
            out Vector3 stagePosition, out Quaternion stageRotation);
        Stage.SetPositionAndRotation(stagePosition, stageRotation);
    }

    static Transform ResolveCamera(Transform cameraOverride)
    {
        if (cameraOverride != null) return cameraOverride;
        Camera main = Camera.main;
        return main != null ? main.transform : null;
    }

    /// <summary>The local rotation of instance <paramref name="index"/> in a slot
    /// at <paramref name="bearingDeg"/>: the prefab's authored rotation, yawed by
    /// the bearing.</summary>
    Quaternion SlotRotation(int index, float bearingDeg)
    {
        Quaternion authored = index < authoredRotations.Count ? authoredRotations[index] : Quaternion.identity;
        return Quaternion.Euler(0f, bearingDeg, 0f) * authored;
    }

    /// <summary>
    /// Puts every instance in its slot on the stage, overriding the prefab's
    /// authored local position and yawing its authored local rotation by the
    /// slot's bearing, and shows the instances only if the stage is placed.
    /// </summary>
    void LayOutInstances()
    {
        int count = spawned.Count;
        for (int i = 0; i < count; i++)
        {
            GameObject instance = spawned[i];
            if (instance == null) continue;
            SeaStagePlacement.AnimalSlot(i, count, CurrentRangeM, depthBelowCameraM, arcSpacingDeg, maxDistanceM,
                out Vector3 slotPosition, out float bearingDeg);
            instance.transform.localPosition = slotPosition;
            instance.transform.localRotation = SlotRotation(i, bearingDeg);
            instance.SetActive(placed);
        }
    }

    void SetInstancesVisible(bool visible)
    {
        foreach (GameObject obj in spawned)
        {
            if (obj != null) obj.SetActive(visible);
        }
    }

    void DespawnAll()
    {
        gliding = false;
        foreach (GameObject obj in spawned)
        {
            if (obj == null) continue;
            // Destroy is play-mode only; EditMode tests need the immediate form.
            if (Application.isPlaying) Destroy(obj);
            else DestroyImmediate(obj);
        }
        spawned.Clear();
        authoredRotations.Clear();
        glideStartPositions.Clear();
        glideStartRotations.Clear();
    }
}
