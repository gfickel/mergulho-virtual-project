using UnityEngine;

/// <summary>
/// The arithmetic behind <see cref="BeachSharkSpawner"/>'s sea-relative
/// placement: where the "stage" (the parent of the spawned animals) goes, where
/// each animal sits on it (an arc around the user, capped at a maximum distance),
/// when to commit to a placement, and the path an animal swims when the user
/// calls it over.
///
/// Engine-free by contract (Vector3/Quaternion/Mathf only) so it is unit-tested
/// without a scene. World up is +Y: the XR Origin is never rotated and ARCore's
/// session space is gravity-aligned.
/// </summary>
internal static class SeaStagePlacement
{
    /// <summary>Horizontal length of the camera's forward vector below which the
    /// camera counts as looking straight up or down (≈ within 11.5° of vertical).
    /// The flattened forward is then too short to carry a heading.</summary>
    internal const float DegenerateHorizontal = 0.2f;

    /// <summary>
    /// The stage pose for a camera at <paramref name="cameraPosition"/>: the
    /// stage sits AT the camera and is yawed toward where the camera looks. Pitch
    /// and roll never reach the stage — it stays level.
    /// </summary>
    /// <remarks>
    /// When the camera looks nearly straight down, its forward has no usable
    /// horizontal part and the heading comes from <paramref name="cameraUp"/>
    /// instead (the top edge of the phone points where the user faces). Looking
    /// straight UP mirrors that: the top edge then points behind the user, so the
    /// heading is the opposite of the flattened up.
    /// </remarks>
    internal static void StagePose(Vector3 cameraPosition, Vector3 cameraForward, Vector3 cameraUp,
        out Vector3 position, out Quaternion rotation)
    {
        position = cameraPosition;
        rotation = Quaternion.LookRotation(Heading(cameraForward, cameraUp), Vector3.up);
    }

    /// <summary>The unit, horizontal direction the user is facing.</summary>
    internal static Vector3 Heading(Vector3 cameraForward, Vector3 cameraUp)
    {
        var flat = new Vector3(cameraForward.x, 0f, cameraForward.z);
        if (flat.magnitude >= DegenerateHorizontal) return flat.normalized;

        flat = new Vector3(cameraUp.x, 0f, cameraUp.z);
        if (cameraForward.y > 0f) flat = -flat;          // looking up: top edge points backwards
        if (flat.sqrMagnitude > 1e-8f) return flat.normalized;

        return Vector3.forward;                          // no heading at all (zero vectors)
    }

    /// <summary>
    /// The slot, on the stage, of animal <paramref name="index"/> of
    /// <paramref name="count"/>: an ARC around the user, centred on the heading.
    /// Every animal is at the same horizontal <paramref name="rangeM"/>;
    /// neighbours are <paramref name="arcSpacingDeg"/> of bearing apart.
    /// </summary>
    /// <remarks>
    /// <para><paramref name="bearingDeg"/> is the slot's bearing from the heading
    /// (0 = dead ahead, positive = to the user's right). The caller yaws the
    /// animal by it, so a model authored broadside to the stage stays broadside
    /// to the USER wherever on the arc it sits.</para>
    /// <para>The spacing shrinks to <c>360 / count</c> when there are too many
    /// animals for the requested one, so the row can never wrap onto itself.</para>
    /// <para><paramref name="maxDistanceM"/> is a hard cap on the 3D distance from
    /// the phone (the stage origin): the position is clamped to it whatever the
    /// range and the depth say. The clamp scales the whole offset, so it never
    /// changes the bearing.</para>
    /// </remarks>
    internal static void AnimalSlot(int index, int count,
        float rangeM, float depthBelowCameraM, float arcSpacingDeg, float maxDistanceM,
        out Vector3 localPosition, out float bearingDeg)
    {
        float spacing = count > 0 ? Mathf.Min(Mathf.Abs(arcSpacingDeg), 360f / count) : 0f;
        bearingDeg = (index - (count - 1) * 0.5f) * spacing;

        float rad = bearingDeg * Mathf.Deg2Rad;
        var offset = new Vector3(Mathf.Sin(rad) * rangeM, -depthBelowCameraM, Mathf.Cos(rad) * rangeM);
        localPosition = Vector3.ClampMagnitude(offset, Mathf.Max(0f, maxDistanceM));
    }

    /// <summary>
    /// The easing of a call glide: 0 at <paramref name="t"/> ≤ 0, 1 at
    /// <paramref name="t"/> ≥ 1, smoothstep in between (slow start, slow arrival).
    /// </summary>
    internal static float GlideEase(float t) => Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t));

    /// <summary>
    /// Where an animal is, <paramref name="t"/> (0..1) of the way through a glide
    /// from <paramref name="start"/> to <paramref name="target"/> (world space),
    /// when the user stands at <paramref name="centre"/>.
    /// </summary>
    /// <remarks>
    /// The path is POLAR around the user, not a straight line: the bearing turns
    /// along the shortest arc while the horizontal radius and the height are
    /// interpolated. An animal that starts behind the user therefore swims AROUND
    /// them to the front; a straight line would take it through the phone. The
    /// radius never leaves the interval between the start radius and the target
    /// radius. Eased by <see cref="GlideEase"/>.
    /// </remarks>
    internal static Vector3 GlidePosition(Vector3 start, Vector3 target, Vector3 centre, float t)
    {
        float s = GlideEase(t);

        float startX = start.x - centre.x, startZ = start.z - centre.z;
        float targetX = target.x - centre.x, targetZ = target.z - centre.z;
        float startRadius = Mathf.Sqrt(startX * startX + startZ * startZ);
        float targetRadius = Mathf.Sqrt(targetX * targetX + targetZ * targetZ);

        // An end that sits on the vertical through the centre has no bearing of
        // its own; it borrows the other end's, so the path is a straight radial.
        const float NoBearingRadius = 1e-4f;
        float startBearing = Mathf.Atan2(startX, startZ) * Mathf.Rad2Deg;
        float targetBearing = Mathf.Atan2(targetX, targetZ) * Mathf.Rad2Deg;
        if (startRadius < NoBearingRadius) startBearing = targetBearing;
        if (targetRadius < NoBearingRadius) targetBearing = startBearing;

        float bearing = (startBearing + Mathf.DeltaAngle(startBearing, targetBearing) * s) * Mathf.Deg2Rad;
        float radius = Mathf.Lerp(startRadius, targetRadius, s);

        return new Vector3(
            centre.x + Mathf.Sin(bearing) * radius,
            Mathf.Lerp(start.y, target.y, s),
            centre.z + Mathf.Cos(bearing) * radius);
    }

    /// <summary>
    /// Whether to place the stage on this frame. A sea sighting only counts when
    /// a classification has landed SINCE the AR route became active — the
    /// detector's <c>IsSeaVisible</c> flag survives from the previous visit and
    /// would otherwise place the animals wherever the phone happens to point on
    /// re-entry. After <paramref name="waitLimitSeconds"/> the stage is placed in
    /// front of the camera regardless, so content always appears.
    /// </summary>
    internal static bool ShouldPlaceNow(float secondsSinceActivation, bool freshClassification,
        bool seaVisible, float waitLimitSeconds)
    {
        if (freshClassification && seaVisible) return true;
        return secondsSinceActivation >= waitLimitSeconds;
    }
}
