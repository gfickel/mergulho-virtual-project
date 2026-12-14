using UnityEngine;

/// <summary>
/// The arithmetic behind <see cref="SpuriousMotionGate"/>: given the AR camera's
/// WORLD position each frame and whether the IMU says the device is physically
/// still, return the counter-shift to add to the XR Origin so the camera's world
/// position holds. Rotation is never touched.
///
/// Engine-free by contract (Vector3/Mathf only): the caller reads the Transform
/// and applies the returned shift.
///
/// Feedback loop, deliberate: <see cref="lastCamPos"/> stores the POST-correction
/// position, so a suppressed frame leaves the reference where the camera
/// effectively stayed rather than where the tracker claimed it went. The caller
/// must therefore pass the camera world position read AFTER the origin moved
/// (i.e. read the Transform fresh every frame).
/// </summary>
internal sealed class MotionGateCore
{
    /// <summary>Per-frame translation at or below this is ignored (meters). Filters float noise.</summary>
    public float MinDelta = 0.0005f;

    /// <summary>Total spurious translation cancelled since the last <see cref="ResetSuppressed"/>.</summary>
    public Vector3 TotalSuppressed { get; private set; }

    /// <summary>True when the most recent <see cref="Step"/> returned a shift the
    /// caller must apply. Use this rather than comparing the shift to Vector3.zero:
    /// Vector3's == is approximate (~1e-5 m) and would drop a genuine
    /// sub-millimetre suppression.</summary>
    public bool SuppressedLastStep { get; private set; }

    Vector3 lastCamPos;
    bool hasLast;

    /// <summary>Forget the previous camera position, so the first frame after a
    /// re-enable only re-seeds the reference instead of reading the gap as motion.</summary>
    public void ResetTracking() => hasLast = false;

    public void ResetSuppressed() => TotalSuppressed = Vector3.zero;

    /// <summary>Advance one frame.</summary>
    /// <param name="camWorldPos">The AR camera's world position this frame.</param>
    /// <param name="isStill">The IMU stillness verdict.</param>
    /// <returns>The shift to ADD to the XR Origin's position, or Vector3.zero
    /// when nothing is being suppressed.</returns>
    public Vector3 Step(Vector3 camWorldPos, bool isStill)
    {
        SuppressedLastStep = false;

        Vector3 camPos = camWorldPos;
        if (!hasLast)
        {
            lastCamPos = camPos;
            hasLast = true;
            return Vector3.zero;
        }

        Vector3 delta = camPos - lastCamPos;
        float mag = delta.magnitude;

        Vector3 shift = Vector3.zero;
        if (isStill && mag > MinDelta)
        {
            // The IMU says we are not moving, so this translation is hallucinated:
            // counter-shift the whole rig so the camera's world position holds.
            shift = -delta;
            camPos -= delta;
            TotalSuppressed += delta;
            SuppressedLastStep = true;
        }

        lastCamPos = camPos;
        return shift;
    }
}
