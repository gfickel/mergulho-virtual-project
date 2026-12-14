using Unity.XR.CoreUtils;            // XROrigin
using UnityEngine;
using UnityEngine.InputSystem.XR;    // TrackedPoseDriver

/// <summary>How the AR camera follows the phone. The int values are persisted
/// in PlayerPrefs — never renumber them.</summary>
public enum ArViewMode
{
    /// <summary>Rotation-only camera: its position never moves, so the phantom
    /// translation ocean waves induce in ARCore cannot move the content. Cost:
    /// no parallax when the user walks.</summary>
    SeaLocked = 0,

    /// <summary>Full position + rotation tracking, with the IMU stillness gate
    /// (<see cref="SpuriousMotionGate"/>) cancelling translation while the phone
    /// is quiet.</summary>
    FreeWalk = 1,
}

/// <summary>
/// Switches the AR camera between <see cref="ArViewMode.SeaLocked"/> and
/// <see cref="ArViewMode.FreeWalk"/>, and remembers the choice.
///
/// Lives on the <c>ARStabilization</c> GameObject next to
/// <see cref="SpuriousMotionGate"/> and needs no wiring of its own: the XR Origin
/// and the AR camera are taken from the gate's fields, the TrackedPoseDriver from
/// the camera. If any of them is missing it logs one warning and leaves the rig
/// alone (the mode is still stored and reported, so a UI toggle keeps working).
///
/// <b>A runtime switch never moves the view.</b> The camera's WORLD position is
/// the same before and after, paid for by shifting the XR Origin — the lever the
/// gate already uses, because the camera's own transform belongs to the
/// TrackedPoseDriver:
/// <list type="bullet">
/// <item>To SeaLocked the camera's local position drops to zero at once, so the
/// origin is shifted in the same call.</item>
/// <item>To FreeWalk the driver only writes the session position on its next
/// update. The pre-switch world position is remembered and the origin is
/// re-aligned in the first LateUpdate of a later frame; only then is the gate
/// switched back on, so its OnEnable re-seeds on the settled position. Where the
/// driver's position action can be read, the camera is also moved to the session
/// position inside <see cref="SetMode"/>, so not even the switch frame shows a
/// jump.</item>
/// </list>
///
/// Runs at order 50, before the gate (100).
/// </summary>
[DefaultExecutionOrder(50)]
public class ArViewModeController : MonoBehaviour
{
    /// <summary>PlayerPrefs key (int) holding the chosen <see cref="ArViewMode"/>.</summary>
    public const string PrefsKey = "ar_view_mode";

    [Tooltip("Mode used when the user has never chosen one (nothing saved in PlayerPrefs).")]
    public ArViewMode defaultMode = ArViewMode.SeaLocked;

    /// <summary>The mode in effect.</summary>
    public ArViewMode Mode
    {
        get
        {
            EnsureInitialized();
            return mode;
        }
    }

    /// <summary>Raised after <see cref="SetMode"/> changed <see cref="Mode"/>.
    /// Not raised for the mode loaded at startup, nor when the mode is set to
    /// the value it already has.</summary>
    public event System.Action ModeChanged;

    SpuriousMotionGate gate;
    XROrigin xrOrigin;
    Transform arCamera;
    TrackedPoseDriver poseDriver;

    bool initialized;
    bool wired;
    ArViewMode mode;

    // A switch to FreeWalk that still has to be settled in LateUpdate.
    bool freeWalkPending;
    Vector3 pendingCameraWorld;
    int pendingSinceFrame;

    void Awake() => EnsureInitialized();

    void LateUpdate() => Step(Time.frameCount);

    /// <summary>
    /// Resolves the rig, loads the saved mode and applies it. Idempotent. Awake
    /// calls it; it is also reached lazily through <see cref="Mode"/> and
    /// <see cref="SetMode"/>, so a caller whose OnEnable runs before this
    /// component's Awake still gets the right answer. EditMode tests call it
    /// directly, because Awake does not run there.
    /// </summary>
    internal void EnsureInitialized()
    {
        if (initialized) return;
        initialized = true;

        gate = GetComponent<SpuriousMotionGate>();
        if (gate != null)
        {
            xrOrigin = gate.xrOrigin;
            arCamera = gate.arCamera;
        }
        if (arCamera != null) poseDriver = arCamera.GetComponent<TrackedPoseDriver>();

        wired = gate != null && xrOrigin != null && arCamera != null && poseDriver != null;
        if (!wired)
        {
            Debug.LogWarning("[ArViewModeController] Inert: needs a sibling SpuriousMotionGate with " +
                             "xrOrigin and arCamera assigned, and a TrackedPoseDriver on the AR camera. " +
                             "The mode is still stored, but the rig is left alone.");
        }

        mode = LoadSavedMode(defaultMode);
        Diag.Event("view_mode", "mode", ModeName(mode), "vm", (int)mode, "initial", true);

        // Startup: nothing is on screen yet, so there is no view to keep continuous.
        if (wired) ApplyTracking(mode);
    }

    /// <summary>Changes the mode, saves the choice and applies it without moving the view.</summary>
    public void SetMode(ArViewMode newMode)
    {
        EnsureInitialized();
        if (newMode == mode) return;

        mode = newMode;
        PlayerPrefs.SetInt(PrefsKey, (int)newMode);
        PlayerPrefs.Save();

        if (wired) SwitchKeepingView(newMode);

        Diag.Event("view_mode", "mode", ModeName(newMode), "vm", (int)newMode, "initial", false);
        ModeChanged?.Invoke();
    }

    // Constants, not Enum.ToString(): no allocation, and the diagnostics schema
    // does not change if somebody renames an enum member.
    static string ModeName(ArViewMode m) => m == ArViewMode.FreeWalk ? "FreeWalk" : "SeaLocked";

    /// <summary>
    /// The per-frame step (LateUpdate): settles a pending switch to FreeWalk.
    /// <paramref name="frame"/> is <c>Time.frameCount</c>; it is a parameter so
    /// EditMode tests, where no frames tick, can drive it.
    /// </summary>
    internal void Step(int frame)
    {
        if (!freeWalkPending) return;

        // SetMode is normally called from a UI callback during Update, i.e. AFTER
        // this frame's pose-driver update. The LateUpdate of that same frame would
        // read a camera the driver has not moved yet, so wait for a later frame.
        if (frame <= pendingSinceFrame) return;

        freeWalkPending = false;
        xrOrigin.transform.position += pendingCameraWorld - arCamera.position;

        // Only now: the gate's OnEnable re-seeds its reference, and its LateUpdate
        // (order 100) runs after this one, on the settled position.
        gate.enabled = true;
    }

    // ------------------------------------------------------------- internals

    void SwitchKeepingView(ArViewMode newMode)
    {
        if (newMode == ArViewMode.SeaLocked)
        {
            // If a switch to FreeWalk is still unsettled, the view to preserve is
            // the one remembered for it, not wherever the driver put the camera
            // in the meantime.
            Vector3 before = freeWalkPending ? pendingCameraWorld : arCamera.position;
            freeWalkPending = false;

            ApplyTracking(ArViewMode.SeaLocked);
            xrOrigin.transform.position += before - arCamera.position;
            return;
        }

        // FreeWalk. The gate stays off until Step() has re-aligned the origin.
        pendingCameraWorld = arCamera.position;
        poseDriver.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;

        // Put the camera where the driver is about to put it and compensate right
        // away, so the frame rendered before Step() runs does not show the jump.
        // Step() still re-aligns afterwards, which also covers the case where the
        // position cannot be read here.
        if (TryReadSessionPosition(out Vector3 sessionPosition))
        {
            arCamera.localPosition = sessionPosition;
            xrOrigin.transform.position += pendingCameraWorld - arCamera.position;
        }

        freeWalkPending = true;
        pendingSinceFrame = Time.frameCount;
    }

    void ApplyTracking(ArViewMode target)
    {
        if (target == ArViewMode.SeaLocked)
        {
            poseDriver.trackingType = TrackedPoseDriver.TrackingType.RotationOnly;
            arCamera.localPosition = Vector3.zero;
            gate.enabled = false;
        }
        else
        {
            poseDriver.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;
            gate.enabled = true;
        }
    }

    /// <summary>The session-space position the pose driver's position action
    /// currently reports. False when the action is not live (the editor, EditMode
    /// tests, no AR device).</summary>
    bool TryReadSessionPosition(out Vector3 position)
    {
        position = default;
        var action = poseDriver.positionInput.action;
        if (action == null || !action.enabled || action.controls.Count == 0) return false;
        position = action.ReadValue<Vector3>();
        return true;
    }

    static ArViewMode LoadSavedMode(ArViewMode fallback)
    {
        if (!PlayerPrefs.HasKey(PrefsKey)) return fallback;
        switch (PlayerPrefs.GetInt(PrefsKey, (int)fallback))
        {
            case (int)ArViewMode.SeaLocked: return ArViewMode.SeaLocked;
            case (int)ArViewMode.FreeWalk: return ArViewMode.FreeWalk;
            default: return fallback;   // a value from some other build
        }
    }
}
