using UnityEngine;
using Unity.XR.CoreUtils; // XROrigin (com.unity.xr.core-utils, pulled in by AR Foundation)

/// <summary>
/// Blocks wave-induced phantom translation.
///
/// Every frame it measures how far the AR camera translated. While the
/// <see cref="StillnessDetector"/> says the phone is physically still, that
/// translation cannot be real, so the XR Origin is counter-shifted by the same
/// amount and the camera's world position holds.
///
/// While the IMU reports motion the gate is fully transparent, so it does nothing
/// while the user pans or walks. Rotation is never touched.
///
/// The AR camera's own transform is owned by the TrackedPoseDriver, which is why
/// the rig is moved instead. Runs in LateUpdate at +100, after regular scripts.
/// The arithmetic lives in <see cref="MotionGateCore"/> (Assets/Scripts/AR/Core)
/// so it can be unit-tested without a device.
/// </summary>
[DefaultExecutionOrder(100)]
public class SpuriousMotionGate : MonoBehaviour
{
    [Header("References")]
    public StillnessDetector stillness;
    public XROrigin xrOrigin;      // the rig we counter-shift
    public Transform arCamera;     // XR Origin > Camera Offset > Main Camera

    [Header("Tuning")]
    [Tooltip("Per-frame translation below this is ignored (meters). Filters float noise.")]
    public float minDelta = 0.0005f;

    /// <summary>Total spurious translation cancelled this session (for debug readouts).</summary>
    public Vector3 TotalSuppressed => core.TotalSuppressed;

    readonly MotionGateCore core = new MotionGateCore();

    void OnEnable() => core.ResetTracking();

    public void ResetSuppressed() => core.ResetSuppressed();

    void LateUpdate()
    {
        if (arCamera == null || xrOrigin == null) return;

        // Copied every frame, not once, so an Inspector edit made while the app
        // is running takes effect on the very next frame.
        core.MinDelta = minDelta;

        Vector3 shift = core.Step(arCamera.position, stillness != null && stillness.IsStill);
        if (core.SuppressedLastStep)
            xrOrigin.transform.position += shift;
    }
}
