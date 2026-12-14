#if UNITY_ANDROID
using System;
using System.Globalization;
using System.IO;
using UnityEngine;

/// <summary>
/// The Android-only corners of the recorder, all through
/// <see cref="AndroidJavaObject"/> — no native plugin, no manifest entry, no
/// FileProvider.
///
/// <para>Compiled whenever the build target is Android — which includes the
/// editor, on purpose: that is the only way <c>make ds-compile</c> can catch a
/// compile error in here before a 20-minute device build does. It is only ever
/// CALLED from a real Android player (the call sites in
/// <see cref="DiagRecorder"/> are under <c>UNITY_ANDROID &amp;&amp; !UNITY_EDITOR</c>).</para>
///
/// <para><b>Nothing here has run on a device yet</b> (see CLAUDE.md, "Field
/// diagnostics", "Not yet verified on a device"). Every entry point is wrapped
/// so that a wrong guess about a JNI signature costs one warning line, never
/// the app's startup.</para>
///
/// <para>Main thread only: the JNI environment these calls use belongs to it.</para>
/// </summary>
internal static class DiagAndroid
{
    const long MaxTraceBytes = 2L * 1024 * 1024;

    static AndroidJavaObject CurrentActivity()
    {
        using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            return unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
    }

    /// <summary>versionName of the installed "Google Play Services for AR", or "".</summary>
    public static string ArCoreVersion()
    {
        try
        {
            using (AndroidJavaObject activity = CurrentActivity())
            using (AndroidJavaObject packageManager = activity.Call<AndroidJavaObject>("getPackageManager"))
            using (AndroidJavaObject info = packageManager.Call<AndroidJavaObject>("getPackageInfo", "com.google.ar.core", 0))
            {
                return info.Get<string>("versionName") ?? "";
            }
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// Asks ActivityManager how this app's earlier processes died
    /// (<c>getHistoricalProcessExitReasons</c>, API 30 — the project's minSdk) and
    /// writes one <c>exit_info</c> event for each record newer than the last one
    /// already reported. For a native crash or an ANR the system's trace is saved
    /// raw next to the log as <c>exit-&lt;ts&gt;.bin</c>.
    /// </summary>
    public static void RecordExitInfo(DiagController controller)
    {
        try
        {
            long lastSeen = 0;
            long.TryParse(controller.Prefs.GetString(DiagController.PrefExitTimestamp, "0"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out lastSeen);
            long newest = lastSeen;

            using (AndroidJavaObject activity = CurrentActivity())
            using (AndroidJavaObject activityManager = activity.Call<AndroidJavaObject>("getSystemService", "activity"))
            {
                // The package name rather than null: AndroidJavaObject derives the
                // JNI signature from the argument values and cannot type a null.
                string package = activity.Call<string>("getPackageName");
                using (AndroidJavaObject list = activityManager.Call<AndroidJavaObject>(
                           "getHistoricalProcessExitReasons", package, 0, 5))
                {
                    int count = list.Call<int>("size");
                    // The list is newest first; report oldest first.
                    for (int i = count - 1; i >= 0; i--)
                    {
                        try
                        {
                            using (AndroidJavaObject info = list.Call<AndroidJavaObject>("get", i))
                            {
                                long timestamp = info.Call<long>("getTimestamp");
                                if (timestamp <= lastSeen) continue;
                                if (timestamp > newest) newest = timestamp;

                                int reason = info.Call<int>("getReason");
                                string trace = "";
                                if (reason == DiagNames.ExitReasonCrashNative || reason == DiagNames.ExitReasonAnr)
                                    trace = SaveTrace(info, controller.Session.SessionDirectory, timestamp);

                                controller.WriteExitInfo(
                                    DiagNames.ExitReasonName(reason),
                                    info.Call<string>("getDescription"),
                                    timestamp,
                                    info.Call<int>("getImportance"),
                                    info.Call<long>("getPss"),
                                    info.Call<long>("getRss"),
                                    info.Call<int>("getStatus"),
                                    trace);
                            }
                        }
                        catch (Exception e)
                        {
                            controller.Event("exit_info_error", "class", e.GetType().Name);
                        }
                    }
                }
            }

            if (newest > lastSeen)
                controller.Prefs.SetString(DiagController.PrefExitTimestamp, newest.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception e)
        {
            controller.Event("exit_info_error", "class", e.GetType().Name);
        }
    }

    /// <summary>
    /// Copies <c>ApplicationExitInfo.getTraceInputStream()</c> to a file, entirely
    /// on the Java side (<c>android.os.FileUtils.copy</c>): reading a Java stream
    /// into a C# byte[] through AndroidJavaObject does not copy the data back.
    /// Returns the file name, or "" when there is no trace.
    /// </summary>
    static string SaveTrace(AndroidJavaObject exitInfo, string sessionDir, long timestamp)
    {
        try
        {
            using (AndroidJavaObject input = exitInfo.Call<AndroidJavaObject>("getTraceInputStream"))
            {
                if (input == null) return "";

                string name = DiagNames.ExitTraceName(timestamp);
                string path = Path.Combine(sessionDir, name);
                using (var output = new AndroidJavaObject("java.io.FileOutputStream", path))
                using (var fileUtils = new AndroidJavaClass("android.os.FileUtils"))
                {
                    try { fileUtils.CallStatic<long>("copy", input, output); }
                    finally
                    {
                        try { output.Call("close"); } catch (Exception) { }
                        try { input.Call("close"); } catch (Exception) { }
                    }
                }

                var file = new FileInfo(path);
                if (!file.Exists || file.Length == 0)
                {
                    if (file.Exists) file.Delete();
                    return "";
                }
                if (file.Length > MaxTraceBytes)
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
                        stream.SetLength(MaxTraceBytes);
                }
                return name;
            }
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// Publishes <paramref name="zipPath"/> to the phone's
    /// <c>Download/MergulhoVirtual</c> folder through MediaStore (API 29+, needs no
    /// permission for the app's own files) and opens the system share sheet on
    /// the resulting <c>content://</c> URI. The copy in Downloads is itself a
    /// fallback: a tester can attach it from any file manager.
    /// </summary>
    public static DiagShareResult ShareZip(string zipPath)
    {
        AndroidJavaObject uri = null;
        try
        {
            using (AndroidJavaObject activity = CurrentActivity())
            using (AndroidJavaObject resolver = activity.Call<AndroidJavaObject>("getContentResolver"))
            {
                string displayName = Path.GetFileName(zipPath);

                // No IS_PENDING dance on purpose: clearing it needs
                // ContentResolver.update(uri, values, null, null), and null arguments
                // are exactly where AndroidJavaObject's signature guessing is weakest.
                // The only cost is that another app could see the zip for the moment
                // it is being written, which does not matter here.
                using (var values = new AndroidJavaObject("android.content.ContentValues"))
                using (var downloads = new AndroidJavaClass("android.provider.MediaStore$Downloads"))
                {
                    values.Call("put", "_display_name", displayName);
                    values.Call("put", "mime_type", "application/zip");
                    values.Call("put", "relative_path", "Download/MergulhoVirtual");

                    using (AndroidJavaObject collection = downloads.CallStatic<AndroidJavaObject>("getContentUri", "external_primary"))
                    {
                        uri = resolver.Call<AndroidJavaObject>("insert", collection, values);
                    }
                }
                if (uri == null) return new DiagShareResult(false, "MediaStore refused the file");

                using (AndroidJavaObject output = resolver.Call<AndroidJavaObject>("openOutputStream", uri))
                using (var input = new AndroidJavaObject("java.io.FileInputStream", zipPath))
                using (var fileUtils = new AndroidJavaClass("android.os.FileUtils"))
                {
                    try { fileUtils.CallStatic<long>("copy", input, output); }
                    finally
                    {
                        try { output.Call("close"); } catch (Exception) { }
                        try { input.Call("close"); } catch (Exception) { }
                    }
                }

                using (var send = new AndroidJavaObject("android.content.Intent", "android.intent.action.SEND"))
                using (var intentClass = new AndroidJavaClass("android.content.Intent"))
                {
                    send.Call<AndroidJavaObject>("setType", "application/zip").Dispose();
                    send.Call<AndroidJavaObject>("putExtra", "android.intent.extra.STREAM", uri).Dispose();
                    send.Call<AndroidJavaObject>("putExtra", "android.intent.extra.SUBJECT", "Mergulho Virtual — diagnóstico").Dispose();
                    send.Call<AndroidJavaObject>("addFlags", 1).Dispose();   // FLAG_GRANT_READ_URI_PERMISSION

                    using (AndroidJavaObject chooser = intentClass.CallStatic<AndroidJavaObject>(
                               "createChooser", send, "Enviar diagnóstico"))
                    {
                        activity.Call("startActivity", chooser);
                    }
                }

                return new DiagShareResult(true, uri.Call<string>("toString"));
            }
        }
        catch (Exception e)
        {
            // If the file made it into Downloads the tester can still send it by hand.
            return new DiagShareResult(false, e.GetType().Name + ": " + e.Message);
        }
        finally
        {
            uri?.Dispose();
        }
    }
}
#endif
