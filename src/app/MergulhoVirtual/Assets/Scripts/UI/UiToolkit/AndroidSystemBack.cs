using System;
using UnityEngine;

/// <summary>
/// The two Android-only halves of the system Back button that are not
/// navigation: making sure the very first press is seen at all, and leaving the
/// app when there is nothing left to go back to. What a press *does* lives in
/// <see cref="AppUiHost"/> (<c>PollBackButton</c>) and <c>MdRouter.HandleSystemBack</c>.
/// Everything here compiles to nothing off an Android player.
/// </summary>
public static class AndroidSystemBack
{
#if UNITY_ANDROID && !UNITY_EDITOR
    // android.view.KeyEvent / InputDevice / KeyCharacterMap constants.
    const int ActionDown = 0;
    const int ActionUp = 1;
    const int KeycodeScrollLock = 116;
    const int VirtualKeyboardDeviceId = -1;
    const int SourceKeyboard = 0x101;
#endif

    /// <summary>
    /// Makes the first Back press of a session work.
    ///
    /// <para><b>The problem, measured on device (Galaxy S25, Android 17, Unity
    /// 6000.3.14f1, Input System 1.19, 2026-12-14):</b> Back reaches the Input
    /// System as the Escape key of Android's <i>virtual keyboard</i> (device id
    /// -1) — both when Unity synthesises it from its <c>OnBackInvokedCallback</c>
    /// and when the key is injected directly. That keyboard is not among the
    /// devices Unity enumerates at startup: it only comes into existence when its
    /// first key event arrives, and <b>that event is spent creating it</b>. So
    /// after every cold start the first Back press did nothing and the second one
    /// worked — 5 cold starts out of 5, with a short press, a long press and a tap
    /// on the real navigation-bar button alike. Any earlier key from the same
    /// device cures it (2 of 2 with a Shift injected over adb first).</para>
    ///
    /// <para><b>The fix</b> is that earlier key: one Scroll Lock down/up, built
    /// exactly like the ones Back produces (virtual keyboard, keyboard source)
    /// and handed to the Activity once at startup. Scroll Lock because nothing —
    /// in this app, in Unity or in Android — gives it a meaning, and both halves
    /// are sent so no key is left held. The Input System then already has its
    /// keyboard by the time a finger can reach the Back button.</para>
    ///
    /// <para>Runs once per process, after the first scene has loaded (the native
    /// input layer and the Activity both exist by then). A failure is logged and
    /// otherwise harmless: the app is exactly where it was before this existed,
    /// one swallowed Back press per cold start.</para>
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void PrimeKeyboardDevice()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            {
                // Not `using`: the runnable below outlives this method and needs it.
                var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                if (activity == null) return;
                // Key dispatch belongs to the Android UI thread; Unity's main
                // thread is a different one.
                activity.Call("runOnUiThread", new AndroidJavaRunnable(() => DispatchPrimingKey(activity)));
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[AndroidSystemBack] Could not prime the keyboard device — the first Back press of " +
                             "this session may be ignored: " + e.Message);
        }
#endif
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    static void DispatchPrimingKey(AndroidJavaObject activity)
    {
        try
        {
            long now;
            using (var clock = new AndroidJavaClass("android.os.SystemClock"))
                now = clock.CallStatic<long>("uptimeMillis");

            DispatchKey(activity, now, ActionDown);
            DispatchKey(activity, now, ActionUp);
            Debug.Log("[AndroidSystemBack] Keyboard device primed.");
        }
        catch (Exception e)
        {
            Debug.LogWarning("[AndroidSystemBack] Could not prime the keyboard device — the first Back press of " +
                             "this session may be ignored: " + e.Message);
        }
        finally
        {
            activity.Dispose();
        }
    }

    static void DispatchKey(AndroidJavaObject activity, long time, int action)
    {
        // KeyEvent(downTime, eventTime, action, code, repeat, metaState,
        //          deviceId, scancode, flags, source)
        using (var keyEvent = new AndroidJavaObject("android.view.KeyEvent",
                   time, time, action, KeycodeScrollLock, 0, 0,
                   VirtualKeyboardDeviceId, 0, 0, SourceKeyboard))
        {
            activity.Call<bool>("dispatchKeyEvent", keyEvent);
        }
    }
#endif

    /// <summary>
    /// What Back does with nothing left to go back to: the task goes to the
    /// background and the user lands on the launcher, as on any Android app's
    /// root screen. <b>Not <c>Application.Quit</c></b> — the process stays, so
    /// coming back is a resume rather than a cold start through the splash, and
    /// a sighting upload still in the queue is not killed mid-flight. A no-op in
    /// the editor and on desktop.
    /// </summary>
    public static void LeaveApp()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
            {
                activity.Call<bool>("moveTaskToBack", true);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[AndroidSystemBack] Could not leave the app on Back: " + e.Message);
        }
#endif
    }
}
