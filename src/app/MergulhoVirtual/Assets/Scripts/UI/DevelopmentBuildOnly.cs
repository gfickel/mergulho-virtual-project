using UnityEngine;

/// <summary>
/// Deactivates its GameObject in non-development player builds, so debug UI
/// (the ScreenUI/Panel overlay: GPS lat/lon, FPS readout, sea-detector score)
/// shows in the Editor and in development APKs but never in a release build.
/// The objects that write to those labels keep their references — setting
/// TMP text on an inactive object is harmless.
/// </summary>
public class DevelopmentBuildOnly : MonoBehaviour
{
    void Awake()
    {
        if (!Debug.isDebugBuild)
            gameObject.SetActive(false);
    }
}
