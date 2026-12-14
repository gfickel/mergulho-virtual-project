using System;
using System.Threading.Tasks;
using UnityEngine;

#if FIREBASE_APPCHECK_ENABLED
using Firebase;
using Firebase.AppCheck;
#endif

/// <summary>
/// Fetches Firebase App Check tokens that authenticate the Unity client to the
/// FastAPI backend at /api/v1/*. Tokens prove the request came from a real
/// install of the signed APK on a non-tampered device — App Check is the
/// canonical defense for unauthenticated public mobile apps, where any static
/// API key baked into the APK gets extracted within minutes.
///
/// Until the Firebase Unity SDK is installed AND the FIREBASE_APPCHECK_ENABLED
/// scripting define is added (Project Settings → Player → Other Settings →
/// Scripting Define Symbols), GetTokenAsync() returns null and callers send no
/// header. The backend ignores the header in BACKEND_DEBUG=1 mode, so local LAN
/// development keeps working with no Firebase project.
///
/// Tests can bypass Firebase entirely by setting <see cref="TokenOverride"/> —
/// matches the JobQueue.IsOnlineOverride pattern, exposed to
/// Assembly-CSharp-Editor via InternalsVisibleTo.
/// </summary>
public static class AppCheckTokenProvider
{
    internal static Func<bool, Task<string>> TokenOverride;

    /// <summary>
    /// Whether a queued job whose token fetch FAILED (the task faulted or was
    /// cancelled) sends its request anyway, with no App Check header. Read through
    /// <c>Job.TokenUnavailableReason</c>.
    ///
    /// <para>False in a player: prod answers a header-less request with 401, which
    /// the job cannot tell from a token that was rejected, and two of those file a
    /// sighting as permanently failed — over nothing worse than the app having
    /// been opened with no signal. The job reports a connectivity failure instead
    /// and retries when a token can be had.</para>
    ///
    /// <para>True in the editor, because there a faulted fetch has a routine and
    /// harmless cause: Firebase compiled in but no debug token configured. That
    /// setup only works against a LAN BACKEND_DEBUG backend BECAUSE the
    /// header-less request still goes out.</para>
    ///
    /// <para>Mutable so a test can exercise the player behaviour from the editor;
    /// a test that writes it must restore it. Nothing in the app writes it.</para>
    /// </summary>
    internal static bool SendWithoutTokenOnFault =
#if UNITY_EDITOR
        true;
#else
        false;
#endif

    private static readonly object _initLock = new object();
    private static Task _initTask;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void BootstrapOnLoad()
    {
        // Kick init off in the background so the first GetTokenAsync caller
        // doesn't pay the full latency. A failure here is not sticky: the next
        // caller finds the faulted task, discards it and runs init again — see
        // EnsureInitialized.
        _ = EnsureInitialized();
    }

    private static Task EnsureInitialized()
    {
        Task cached = _initTask;
        if (IsReusable(cached)) return cached;
        lock (_initLock)
        {
            // An init that faulted or was cancelled is thrown away and run again,
            // not handed back: caching the failure made one bad moment at launch
            // (no signal, routinely) cost every token request for the life of the
            // process. A task still in flight IS kept, so concurrent callers share
            // one run — which also means an init that hangs is never replaced.
            //
            // Running InitializeAsync a second time is safe only because a faulted
            // run is one that never installed the provider factory. In practice a
            // fault comes from the dependency check (a throw, or a status other
            // than Available), which is before the factory is set; at the very
            // latest it is the factory call itself failing. Nothing after a
            // successful factory call can fault the task, now that the warm-up
            // fetch which used to follow it runs outside it. So a re-run repeats
            // only the dependency check and the steps leading up to the factory,
            // all safe to repeat. Keep it that way: anything added AFTER the
            // factory is set must not be able to fault this task, or a retry
            // would install the factory a second time.
            if (!IsReusable(_initTask))
            {
                // Read so the discarded failure counts as observed; nobody may
                // ever have awaited it (the bootstrap call above does not).
                _ = _initTask?.Exception;
                _initTask = InitializeAsync();
            }
            return _initTask;
        }
    }

    private static bool IsReusable(Task initTask)
    {
        return initTask != null && !initTask.IsFaulted && !initTask.IsCanceled;
    }

    private static async Task InitializeAsync()
    {
#if FIREBASE_APPCHECK_ENABLED
        var status = await FirebaseApp.CheckAndFixDependenciesAsync();
        if (status != DependencyStatus.Available)
            throw new InvalidOperationException(
                $"Firebase dependencies unavailable: {status}. App Check tokens will fail.");

        // Editor/desktop uses the debug provider, but UNLIKE Android it does NOT
        // auto-generate and print a token — you must CREATE a debug token in
        // Firebase Console → App Check → (your app) → Manage debug tokens, then
        // feed it to the SDK via SetDebugToken() *before* setting the factory.
        // We read it from the FIREBASE_APPCHECK_DEBUG_TOKEN env var or a
        // gitignored <projectRoot>/firebase-appcheck-debug-token.txt so the
        // secret never lands in source control or a shipped build. Without it
        // the backend rejects every editor request as 401.
        // Play Integrity (Android release) and App Attest (iOS) bind tokens to a
        // real install on a non-tampered device — no per-developer setup needed.
#if UNITY_EDITOR
        var editorDebugToken = LoadEditorDebugToken();
        if (!string.IsNullOrWhiteSpace(editorDebugToken))
            DebugAppCheckProviderFactory.Instance.SetDebugToken(editorDebugToken);
        else
            Debug.LogWarning(
                "[AppCheck] No editor debug token found — backend will return 401. " +
                "Create one in Firebase Console → App Check → Manage debug tokens, then set " +
                "env var FIREBASE_APPCHECK_DEBUG_TOKEN or write it to " +
                "<projectRoot>/firebase-appcheck-debug-token.txt and restart the editor.");
        FirebaseAppCheck.SetAppCheckProviderFactory(DebugAppCheckProviderFactory.Instance);
#elif UNITY_ANDROID
        // Development builds (sideloaded debug APKs) aren't PLAY_RECOGNIZED, so
        // real Play Integrity attestation would fail App Check. Use the debug
        // provider instead — the device prints a debug token to logcat on first
        // run; register it in Firebase Console → App Check → Manage debug tokens.
        // Release builds (installed from Play) use real Play Integrity.
        // MV_APPCHECK_DEBUG_PROVIDER is a sideloaded RELEASE build (`make
        // apk-sideload`): no development watermark or debug overlay, but it is
        // still not PLAY_RECOGNIZED, so it keeps the debug provider too. The
        // define is passed per build via extraScriptingDefines, never persisted
        // in ProjectSettings, so a plain `make apk DEV=0` stays Play Integrity.
#if MV_APPCHECK_DEBUG_PROVIDER
        const bool useDebugProvider = true;
#else
        var useDebugProvider = Debug.isDebugBuild;
#endif
        if (useDebugProvider)
            FirebaseAppCheck.SetAppCheckProviderFactory(DebugAppCheckProviderFactory.Instance);
        else
            FirebaseAppCheck.SetAppCheckProviderFactory(PlayIntegrityProviderFactory.Instance);
#elif UNITY_IOS
        FirebaseAppCheck.SetAppCheckProviderFactory(AppAttestProviderFactory.Instance);
#else
        FirebaseAppCheck.SetAppCheckProviderFactory(DebugAppCheckProviderFactory.Instance);
#endif

        // Fetch a token up-front to warm the SDK cache and surface provider
        // failures while we still have logs in front of us rather than mid-upload
        // from a queued ReportSightingJob. Deliberately NOT awaited: this fetch
        // needs the network, and as part of the cached init task it turned
        // "launched offline" into an init that stayed faulted for the whole
        // process. It also keeps the factory call above the last thing that can
        // fault this task, which is what makes re-running init safe — see
        // EnsureInitialized.
        _ = WarmUpAsync();
#else
        // Firebase not installed yet. Init is a no-op and GetTokenAsync
        // returns null so the rest of the app keeps compiling and running
        // against a BACKEND_DEBUG=1 backend.
        await Task.CompletedTask;
#endif
    }

#if FIREBASE_APPCHECK_ENABLED
    /// <summary>
    /// The fire-and-forget warm-up fetch started at the end of init. It catches
    /// everything, so the discarded task can never fault — nothing reaches the
    /// unobserved-task handler and nothing reaches the init task. As everywhere
    /// in this file, only the exception's class is recorded.
    /// </summary>
    private static async Task WarmUpAsync()
    {
        try
        {
            await FirebaseAppCheck.DefaultInstance.GetAppCheckTokenAsync(false);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[AppCheck] warm-up token fetch failed: " + e.GetType().Name);
            Diag.Event("appcheck_fail", "stage", "warmup", "class", e.GetType().Name);
        }
    }
#endif

#if FIREBASE_APPCHECK_ENABLED && UNITY_EDITOR
    /// <summary>
    /// Loads the App Check debug token for editor/desktop runs. The editor's
    /// debug provider can't self-generate one (that's an on-device-only feature),
    /// so the token has to be created manually in the Firebase Console and
    /// supplied here. Resolution order: FIREBASE_APPCHECK_DEBUG_TOKEN env var
    /// first (works for terminal/CI launches), then a gitignored file at the
    /// project root (works for Unity Hub GUI launches that don't inherit a shell
    /// environment). Kept out of source control either way. Returns null if
    /// neither is present.
    /// </summary>
    private static string LoadEditorDebugToken()
    {
        var fromEnv = Environment.GetEnvironmentVariable("FIREBASE_APPCHECK_DEBUG_TOKEN");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();

        // Application.dataPath is <projectRoot>/Assets; go one up so the file
        // lives at the project root, outside Assets — never bundled into a build.
        var path = System.IO.Path.Combine(Application.dataPath, "..", "firebase-appcheck-debug-token.txt");
        if (System.IO.File.Exists(path))
        {
            var fromFile = System.IO.File.ReadAllText(path).Trim();
            if (!string.IsNullOrWhiteSpace(fromFile)) return fromFile;
        }
        return null;
    }
#endif

    /// <summary>
    /// Returns a valid App Check token, or null if Firebase isn't installed.
    /// On a 401 retry, pass <paramref name="forceRefresh"/>=true to bypass the
    /// SDK token cache — the cached token is what the backend just rejected.
    /// </summary>
    public static async Task<string> GetTokenAsync(bool forceRefresh = false)
    {
        if (TokenOverride != null) return await TokenOverride(forceRefresh);

#if FIREBASE_APPCHECK_ENABLED
        // Field diagnostics records THAT a token could not be obtained and the
        // class of the failure — never the exception message (it can quote a
        // server response) and never, under any circumstances, a token.
        try
        {
            await EnsureInitialized();
        }
        catch (Exception e)
        {
            Diag.Event("appcheck_fail", "stage", "init", "class", e.GetType().Name);
            throw;
        }

        try
        {
            var result = await FirebaseAppCheck.DefaultInstance.GetAppCheckTokenAsync(forceRefresh);
            return result.Token;
        }
        catch (Exception e)
        {
            Diag.Event("appcheck_fail", "stage", "token", "class", e.GetType().Name, "refresh", forceRefresh);
            throw;
        }
#else
        await EnsureInitialized();
        return null;
#endif
    }
}
