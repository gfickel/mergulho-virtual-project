using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The frame-pacing decisions <see cref="ScreenManager"/> applies, kept apart
/// from it as pure functions so EditMode tests can drive them: nothing in
/// <see cref="PeakRefreshRate"/>, <see cref="PlanFor"/> or
/// <see cref="IsDesktopPlayer"/> reads <c>Screen</c>, <c>Application</c> or
/// <c>QualitySettings</c>. The one function that does read Unity state is
/// <see cref="ReadDisplay"/>, a thin wrapper at the bottom.
///
/// <para><b>Why a "peak" rate at all.</b> <c>Screen.currentResolution</c> is the
/// display mode active at the instant it is read. An adaptive-refresh phone
/// idles at 60 Hz and only switches to 90/120 when an app asks for it, so
/// reading the current mode and targeting that asks for 60 on a 120 Hz panel —
/// and the phone never has a reason to leave 60. The list of supported modes
/// says what the panel can do; the highest one at the current pixel size is
/// what the UI routes ask for.</para>
/// </summary>
public static class FramePacing
{
    /// <summary>The render rate while the AR session runs locked to the camera
    /// at its base rate — the only AR rate before <see cref="ArFrameRate"/>, and
    /// still what its Off mode and last rung mean.</summary>
    public const int ArTargetFrameRate = 30;

    /// <summary>Used when the display reports nothing usable (a rate of 0 or 1
    /// is what a headless or virtual display answers).</summary>
    public const int FallbackRefreshRate = 60;

    /// <summary>One supported display mode: pixel size and refresh rate (Hz,
    /// possibly fractional — 59.94, 119.88).</summary>
    public readonly struct DisplayMode
    {
        public readonly int Width;
        public readonly int Height;
        public readonly double RefreshRate;

        public DisplayMode(int width, int height, double refreshRate)
        {
            Width = width;
            Height = height;
            RefreshRate = refreshRate;
        }
    }

    /// <summary>What <see cref="ScreenManager"/> writes to
    /// <c>QualitySettings.vSyncCount</c> and <c>Application.targetFrameRate</c>.</summary>
    public readonly struct Plan
    {
        public readonly int VSyncCount;

        /// <summary>-1 = no limiter (the platform default), which is what a
        /// vsynced desktop player wants.</summary>
        public readonly int TargetFrameRate;

        public Plan(int vSyncCount, int targetFrameRate)
        {
            VSyncCount = vSyncCount;
            TargetFrameRate = targetFrameRate;
        }
    }

    /// <summary>What <see cref="ReadDisplay"/> saw: the three numbers of the
    /// <c>display</c> diagnostics event.</summary>
    public readonly struct DisplayReading
    {
        /// <summary>Refresh rate of the mode active right now, as reported (not rounded).</summary>
        public readonly double CurrentRate;

        /// <summary><see cref="PeakRefreshRate"/> of this display.</summary>
        public readonly int PeakRate;

        /// <summary>How many modes the platform listed. 0 means it listed none
        /// and <see cref="PeakRate"/> is just the current rate.</summary>
        public readonly int ModeCount;

        public DisplayReading(double currentRate, int peakRate, int modeCount)
        {
            CurrentRate = currentRate;
            PeakRate = peakRate;
            ModeCount = modeCount;
        }
    }

    /// <summary>
    /// The highest refresh rate the display offers at its current pixel size,
    /// rounded to whole Hz and never lower than the rate it is running at now.
    ///
    /// <para>Only modes whose size equals the current one count — with width
    /// and height swapped too, because some platforms list modes in the panel's
    /// natural orientation while the current resolution follows the app's.
    /// <b>A higher rate at a different size is ignored on purpose</b>: some
    /// phones only offer 120 Hz at a reduced resolution, and asking for that
    /// rate at the current one achieves nothing but a limiter the display
    /// cannot honour.</para>
    ///
    /// <para>Falls back to <see cref="FallbackRefreshRate"/> when nothing usable
    /// is known (every candidate ≤ 1, NaN or infinite).</para>
    /// </summary>
    /// <param name="width">Current resolution, pixels.</param>
    /// <param name="height">Current resolution, pixels.</param>
    /// <param name="currentRate">Refresh rate of the current mode, Hz.</param>
    /// <param name="modes">Every mode the display supports; null or empty is fine.</param>
    public static int PeakRefreshRate(int width, int height, double currentRate, IReadOnlyList<DisplayMode> modes)
    {
        double best = IsUsableRate(currentRate) ? currentRate : 0.0;

        if (modes != null)
        {
            for (int i = 0; i < modes.Count; i++)
            {
                DisplayMode mode = modes[i];
                bool sameSize = (mode.Width == width && mode.Height == height) ||
                                (mode.Width == height && mode.Height == width);
                if (!sameSize) continue;
                if (IsUsableRate(mode.RefreshRate) && mode.RefreshRate > best) best = mode.RefreshRate;
            }
        }

        return best > 1.0 ? (int)System.Math.Round(best) : FallbackRefreshRate;
    }

    static bool IsUsableRate(double rate) => rate > 1.0 && !double.IsInfinity(rate);   // NaN fails "> 1"

    /// <summary>
    /// The pacing for the current state of the gate.
    ///
    /// <list type="bullet">
    /// <item><b>AR running</b> (any platform): vSync off and the limiter at
    /// <paramref name="arTargetFrameRate"/> — the camera's own rate when the
    /// session is matched to it, or the higher render rate
    /// <see cref="ArFrameRate"/> resolved. Neither UI override nor the desktop
    /// rule applies: the AR route's rate is <see cref="ArFrameRate"/>'s call.</item>
    /// <item><b>UI route on a phone or in the editor</b>: vSync off (on some
    /// Android targets <c>Application.targetFrameRate</c> is silently ignored
    /// while it is on) and the limiter at <paramref name="uiTargetOverride"/>
    /// when that is &gt; 0, else at <paramref name="displayRefreshRate"/>.</item>
    /// <item><b>UI route in a desktop player</b>: vSync ON and no limiter. A
    /// standalone player has no Swappy to schedule presents, so vSync off there
    /// means tearing and uneven pacing; with vSync on the display paces the
    /// frames and a limiter on top could only fight it. An explicit override
    /// still wins (vSync off + that rate), so a reviewer can pin a rate.</item>
    /// </list>
    /// </summary>
    /// <param name="isDesktopPlayer">A Windows/Linux/macOS PLAYER — see
    /// <see cref="IsDesktopPlayer"/>. The editor is not one.</param>
    /// <param name="arShouldRun">The AR session is (or is about to be) running.</param>
    /// <param name="displayRefreshRate">From <see cref="PeakRefreshRate"/>.</param>
    /// <param name="uiTargetOverride">ScreenManager's <c>uiTargetFrameRate</c>; 0 = none.</param>
    /// <param name="arTargetFrameRate">The limiter while AR runs; anything
    /// &lt;= 0 means <see cref="ArTargetFrameRate"/>.</param>
    public static Plan PlanFor(bool isDesktopPlayer, bool arShouldRun, int displayRefreshRate, int uiTargetOverride,
        int arTargetFrameRate)
    {
        if (arShouldRun) return new Plan(0, arTargetFrameRate > 0 ? arTargetFrameRate : ArTargetFrameRate);
        if (uiTargetOverride > 0) return new Plan(0, uiTargetOverride);
        if (isDesktopPlayer) return new Plan(1, -1);
        return new Plan(0, displayRefreshRate);
    }

    /// <summary><see cref="PlanFor(bool, bool, int, int, int)"/> with AR at its
    /// base rate, <see cref="ArTargetFrameRate"/>.</summary>
    public static Plan PlanFor(bool isDesktopPlayer, bool arShouldRun, int displayRefreshRate, int uiTargetOverride)
    {
        return PlanFor(isDesktopPlayer, arShouldRun, displayRefreshRate, uiTargetOverride, ArTargetFrameRate);
    }

    /// <summary>True for the standalone desktop players. The editor is
    /// deliberately not one: it has its own Game-view vsync toggle, and the
    /// phone behaviour is what one wants to see there.</summary>
    public static bool IsDesktopPlayer(RuntimePlatform platform)
    {
        return platform == RuntimePlatform.WindowsPlayer ||
               platform == RuntimePlatform.LinuxPlayer ||
               platform == RuntimePlatform.OSXPlayer;
    }

    // ---- The one impure piece ------------------------------------------------

    /// <summary>
    /// Reads the display as it is right now and resolves its peak rate.
    /// <c>Screen.resolutions</c> allocates an array per call, so this is for
    /// start-up and focus changes, never per frame.
    /// </summary>
    public static DisplayReading ReadDisplay()
    {
        Resolution current = Screen.currentResolution;
        double currentRate = current.refreshRateRatio.value;

        Resolution[] supported = Screen.resolutions;
        int count = supported != null ? supported.Length : 0;
        var modes = new DisplayMode[count];
        for (int i = 0; i < count; i++)
        {
            modes[i] = new DisplayMode(supported[i].width, supported[i].height,
                supported[i].refreshRateRatio.value);
        }

        int peak = PeakRefreshRate(current.width, current.height, currentRate, modes);
        return new DisplayReading(currentRate, peak, count);
    }
}
