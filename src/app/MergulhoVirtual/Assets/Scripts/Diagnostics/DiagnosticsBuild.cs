/// <summary>
/// The one switch for the field "flight recorder" (see CLAUDE.md, "Field
/// diagnostics (tester builds)").
///
/// On when the build carries <c>MV_DIAGNOSTICS</c> (added per build by
/// <c>make apk-sideload</c> through <c>extraScriptingDefines</c>, never written
/// to ProjectSettings), in any development build, and in the editor. Off in a
/// plain release build — the Play Store build — where nothing is spawned, no
/// file is written and every <see cref="Diag"/> entry point returns at once.
///
/// All diagnostics code compiles on every platform regardless; this only gates
/// what runs.
/// </summary>
public static class DiagnosticsBuild
{
#if MV_DIAGNOSTICS || DEVELOPMENT_BUILD || UNITY_EDITOR
    const bool CompiledIn = true;
#else
    const bool CompiledIn = false;
#endif

    /// <summary>EditMode tests flip this to exercise the disabled paths; nothing
    /// in the app writes it.</summary>
    internal static bool? OverrideForTests;

    public static bool Enabled => OverrideForTests ?? CompiledIn;
}
