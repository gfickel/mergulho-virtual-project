using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using UnityEditor;

/// <summary>
/// Stamps a build with the commit it was made from, for the field-diagnostics
/// header (<c>"git"</c> / <c>"built_utc"</c> in every <c>hdr</c> line — see
/// CLAUDE.md, "Field diagnostics (tester builds)").
///
/// <code>using (BuildInfoStamp.Write()) report = BuildPipeline.BuildPlayer(…);</code>
///
/// writes <c>Assets/Resources/build_info.txt</c> (<c>git=&lt;short sha&gt;[-dirty]</c>,
/// <c>built_utc=&lt;ISO-8601&gt;</c>) before the build and deletes it — asset and
/// .meta — when the scope ends, so the working tree is left as it was. The file
/// is also gitignored, for the case where Unity is killed mid-build and the
/// scope never ends. At runtime <c>BuildInfo.Load()</c> reads it, and reports
/// "unknown" where it does not exist (the editor).
/// </summary>
public static class BuildInfoStamp
{
    const string AssetPath = "Assets/Resources/build_info.txt";

    public static IDisposable Write()
    {
        string git = "unknown";
        try
        {
            string sha = RunGit("rev-parse --short HEAD");
            if (!string.IsNullOrEmpty(sha))
            {
                // Tracked files only: untracked build output must not make every
                // build "dirty".
                string status = RunGit("status --porcelain --untracked-files=no");
                git = sha + (string.IsNullOrEmpty(status) ? "" : "-dirty");
            }
        }
        catch (Exception e)
        {
            UnityEngine.Debug.LogWarning("[BuildInfoStamp] git not available, stamping 'unknown': " + e.Message);
        }

        string builtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AssetPath));
            File.WriteAllText(AssetPath, "git=" + git + "\nbuilt_utc=" + builtUtc + "\n");
            AssetDatabase.ImportAsset(AssetPath, ImportAssetOptions.ForceSynchronousImport);
            UnityEngine.Debug.Log("[BuildInfoStamp] git=" + git + " built_utc=" + builtUtc);
        }
        catch (Exception e)
        {
            UnityEngine.Debug.LogWarning("[BuildInfoStamp] could not write " + AssetPath + ": " + e.Message);
        }
        return new Scope();
    }

    sealed class Scope : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (File.Exists(AssetPath)) AssetDatabase.DeleteAsset(AssetPath);
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("[BuildInfoStamp] could not remove " + AssetPath + ": " + e.Message);
            }
        }
    }

    /// <summary>Runs git in the project folder; returns trimmed stdout, or ""
    /// when git fails or takes longer than 20 s.</summary>
    static string RunGit(string arguments)
    {
        var info = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = Directory.GetCurrentDirectory(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using (Process process = Process.Start(info))
        {
            if (process == null) return "";
            // Read before waiting: a full pipe would otherwise block git for ever.
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(20000))
            {
                try { process.Kill(); } catch (Exception) { }
                return "";
            }
            return process.ExitCode == 0 ? output.Trim() : "";
        }
    }
}
