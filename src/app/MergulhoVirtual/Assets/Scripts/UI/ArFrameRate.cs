using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>
/// How fast the AR route ("Mergulho") renders. Serialized on
/// <see cref="ScreenManager"/>; the decisions are in <see cref="ArFrameRate"/>.
/// </summary>
public enum ArFrameRateMode
{
    /// <summary>The high rate, stepping down a rung (see
    /// <see cref="ArFrameRate.Ladder"/>) whenever the phone does not keep up.</summary>
    Auto = 0,

    /// <summary>30 fps, locked to the camera — what the app always did.</summary>
    Off = 1,

    /// <summary>The high rate at the top rung, never stepped down.</summary>
    On = 2,
}

/// <summary>
/// The "higher AR frame rate" decisions <see cref="ScreenManager"/> applies,
/// kept apart from it as pure functions (the same arrangement as
/// <see cref="FramePacing"/>) so EditMode tests can drive them: nothing in this
/// file reads Unity state or touches an AR type.
///
/// <para><b>Why the high mode renders at the DISPLAY rate.</b> Unity has no
/// separate refresh rate for UI: the UI Toolkit HUD over the AR view is drawn in
/// the same frame as the scene, so a route locked to the camera's 30 fps draws
/// its HUD at 30 on a 120 Hz panel, and that reads as jank. The only way to a
/// smooth HUD is to render the whole frame faster with AR Foundation's
/// match-frame-rate OFF — the session update then does not wait for a camera
/// frame, and the last camera image and pose are shown again in between.</para>
///
/// <para><b>Camera rate inside the high mode.</b> ARCore offers 60 fps camera
/// configurations on the devices Google certified for them. One is used only
/// when the render rate is a whole multiple of 60: 60 camera frames on a 90 Hz
/// or 45 fps cadence repeat unevenly (1-2-1-2), while 30 divides 45, 60, 90 and
/// 120 alike.</para>
/// </summary>
public static class ArFrameRate
{
    /// <summary>The camera rate every ARCore device has, and the app's only one
    /// before this feature.</summary>
    public const int BaseCameraFps = 30;

    /// <summary>The camera rate of ARCore's optional high configurations.</summary>
    public const int HighCameraFps = 60;

    /// <summary>A display that peaks below this gets no high mode at all: there
    /// is nothing above the camera's 30 worth unlocking.</summary>
    public const int MinDisplayPeakForHigh = 60;

    /// <summary>The half-rate rung only exists when it is at least this — below
    /// it (30 on a 60 Hz panel) it would be the Off rung with the camera
    /// unlocked, which buys nothing.</summary>
    public const int MinHalfRungFps = 45;

    /// <summary>Largest <c>render=</c> an override may ask for.</summary>
    public const int MaxOverrideRenderFps = 240;

    /// <summary>The tester override file, in <c>Application.persistentDataPath</c>.</summary>
    public const string OverrideFileName = "ar_frame_rate.txt";

    // ---- The resolved request -------------------------------------------------

    /// <summary>What the AR route should run at.</summary>
    public readonly struct Request : IEquatable<Request>
    {
        /// <summary>The camera configuration rate to ask for (30 or 60). The
        /// camera stays at 30 when no 60 fps configuration exists.</summary>
        public readonly int CameraFps;

        /// <summary>0 = matched to the camera: match-frame-rate ON and the
        /// target is the camera's actual rate. &gt; 0 = match-frame-rate OFF,
        /// vSync 0 and this <c>Application.targetFrameRate</c>.</summary>
        public readonly int RenderFps;

        public Request(int cameraFps, int renderFps)
        {
            CameraFps = cameraFps;
            RenderFps = renderFps > 0 ? renderFps : 0;
        }

        public bool IsMatched => RenderFps <= 0;

        /// <summary>30 fps locked to the camera: the Off mode, and the last rung
        /// of every ladder.</summary>
        public static Request Base => new Request(BaseCameraFps, 0);

        public bool Equals(Request other) => CameraFps == other.CameraFps && RenderFps == other.RenderFps;
        public override bool Equals(object obj) => obj is Request other && Equals(other);
        public override int GetHashCode() => CameraFps * 397 ^ RenderFps;
        public override string ToString() => "cam=" + CameraFps + " render=" + RenderFps;
    }

    // ---- The ladder -----------------------------------------------------------

    /// <summary>
    /// The render rates the high mode steps through on a display that peaks at
    /// <paramref name="displayPeakRate"/>, top first; 0 is the Off rung (30,
    /// matched) and always the last one.
    ///
    /// <para><c>[P, P/2, Off]</c>, the half rung only when P is even and P/2 is
    /// at least <see cref="MinHalfRungFps"/>: 120 → 120, 60, Off; 90 → 90, 45,
    /// Off; 144 → 144, 72, Off; 60 → 60, Off. Below
    /// <see cref="MinDisplayPeakForHigh"/> the ladder is the Off rung alone.
    /// A half rate is used rather than some rate in between because only a whole
    /// divisor of the refresh rate presents evenly.</para>
    /// </summary>
    public static int[] Ladder(int displayPeakRate)
    {
        int count = RungCount(displayPeakRate);
        var rungs = new int[count];
        for (int i = 0; i < count; i++) rungs[i] = RungRenderFps(displayPeakRate, i);
        return rungs;
    }

    /// <summary>Length of <see cref="Ladder"/>, without allocating it.</summary>
    public static int RungCount(int displayPeakRate)
    {
        if (displayPeakRate < MinDisplayPeakForHigh) return 1;
        return HasHalfRung(displayPeakRate) ? 3 : 2;
    }

    /// <summary>One entry of <see cref="Ladder"/>; <paramref name="rung"/> is
    /// clamped to the ladder, so anything past the end is the Off rung (0).</summary>
    public static int RungRenderFps(int displayPeakRate, int rung)
    {
        int count = RungCount(displayPeakRate);
        if (rung < 0) rung = 0;
        if (rung >= count - 1) return 0;
        return rung == 0 ? displayPeakRate : displayPeakRate / 2;
    }

    static bool HasHalfRung(int displayPeakRate) =>
        displayPeakRate % 2 == 0 && displayPeakRate / 2 >= MinHalfRungFps;

    // ---- Mode + override -> request ---------------------------------------------

    /// <summary>
    /// What to run at.
    ///
    /// <list type="bullet">
    /// <item>An explicit tester override (<c>cam=… render=…</c>) is returned as
    /// written — it wins over everything and nothing ever steps it down.</item>
    /// <item><b>Off</b>: camera 30, matched.</item>
    /// <item><b>On</b>: the top rung of the ladder, always.</item>
    /// <item><b>Auto</b>: rung <paramref name="rung"/> of the ladder (0 at app
    /// start; the governor raises it).</item>
    /// </list>
    /// On a high rung the camera is asked for 60 only when
    /// <paramref name="highCameraAvailable"/> and the render rate is a multiple
    /// of 60 (see the class comment); on the Off rung it is 30, matched.
    /// </summary>
    /// <param name="mode">The serialized mode.</param>
    /// <param name="tester">From <see cref="ParseOverride"/>; <c>default</c> = none.
    /// A mode override simply replaces <paramref name="mode"/>.</param>
    /// <param name="highCameraAvailable">A 60 fps camera configuration with the
    /// current image size exists (false until the list has been seen).</param>
    /// <param name="displayPeakRate">From <see cref="FramePacing.PeakRefreshRate"/>.</param>
    /// <param name="rung">How many rungs Auto has stepped down this app session.</param>
    public static Request Resolve(ArFrameRateMode mode, Override tester, bool highCameraAvailable,
        int displayPeakRate, int rung)
    {
        if (tester.Kind == OverrideKind.Explicit) return tester.Explicit;

        int effectiveRung = EffectiveRung(mode, tester, displayPeakRate, rung);
        if (effectiveRung < 0) return Request.Base;

        int renderFps = RungRenderFps(displayPeakRate, effectiveRung);
        if (renderFps <= 0) return Request.Base;

        bool cameraHigh = highCameraAvailable && renderFps % HighCameraFps == 0;
        return new Request(cameraHigh ? HighCameraFps : BaseCameraFps, renderFps);
    }

    /// <summary>The mode in force: the override's when it names one, else the
    /// serialized one. An unknown value counts as Auto.</summary>
    public static ArFrameRateMode EffectiveMode(ArFrameRateMode mode, Override tester)
    {
        ArFrameRateMode effective = tester.Kind == OverrideKind.Mode ? tester.Mode : mode;
        return effective == ArFrameRateMode.Off || effective == ArFrameRateMode.On
            ? effective
            : ArFrameRateMode.Auto;
    }

    /// <summary>
    /// The ladder index in use: 0 for On, <paramref name="rung"/> clamped to the
    /// ladder for Auto, and -1 when no ladder is involved (Off, or an explicit
    /// override). This is the <c>rung</c> field of the <c>ar_fps</c> event.
    /// </summary>
    public static int EffectiveRung(ArFrameRateMode mode, Override tester, int displayPeakRate, int rung)
    {
        if (tester.Kind == OverrideKind.Explicit) return -1;
        switch (EffectiveMode(mode, tester))
        {
            case ArFrameRateMode.Off: return -1;
            case ArFrameRateMode.On: return 0;
            default:
                int last = RungCount(displayPeakRate) - 1;
                return rung < 0 ? 0 : (rung > last ? last : rung);
        }
    }

    /// <summary>True when the governor may step this down: Auto only. On and an
    /// explicit override are forced settings; Off has nowhere to go.</summary>
    public static bool IsGoverned(ArFrameRateMode mode, Override tester) =>
        tester.Kind != OverrideKind.Explicit && EffectiveMode(mode, tester) == ArFrameRateMode.Auto;

    /// <summary>The <c>mode</c> field of the <c>ar_fps</c> event:
    /// <c>auto</c>/<c>off</c>/<c>on</c>, or <c>override</c> for the explicit form.</summary>
    public static string Label(ArFrameRateMode mode, Override tester)
    {
        if (tester.Kind == OverrideKind.Explicit) return "override";
        switch (EffectiveMode(mode, tester))
        {
            case ArFrameRateMode.Off: return "off";
            case ArFrameRateMode.On: return "on";
            default: return "auto";
        }
    }

    // ---- Camera configurations --------------------------------------------------

    /// <summary>
    /// The part of an <c>XRCameraConfiguration</c> the choice depends on, as
    /// plain numbers so tests need no native type.
    /// </summary>
    public readonly struct CameraConfig
    {
        /// <summary>CPU image size, pixels.</summary>
        public readonly int Width;
        public readonly int Height;

        /// <summary>0 = the configuration names no rate.</summary>
        public readonly int Fps;

        /// <summary><c>(int)XRCameraConfiguration.depthSensorSupported</c>:
        /// 0 unknown, 1 unsupported, 2 supported. Only ever compared for
        /// equality, except by <see cref="Describe(CameraConfig)"/>.</summary>
        public readonly int DepthFlag;

        public CameraConfig(int width, int height, int fps, int depthFlag)
        {
            Width = width;
            Height = height;
            Fps = fps > 0 ? fps : 0;
            DepthFlag = depthFlag;
        }

        /// <summary>Same image size and same depth-sensor usage — everything but the rate.</summary>
        public bool SameShapeAs(CameraConfig other) =>
            Width == other.Width && Height == other.Height && DepthFlag == other.DepthFlag;
    }

    /// <summary>
    /// The configuration to switch to so the camera runs at
    /// <paramref name="wantedFps"/>, as an index into <paramref name="configs"/>;
    /// -1 when there is nothing to do.
    ///
    /// <para>Only configurations with <b>the same width, height and depth flag
    /// as <paramref name="current"/></b> are candidates: the sea detector is fed
    /// the CPU image and expects the size it gets today, so the rate is the one
    /// thing allowed to change. Among them the highest rate that does not
    /// exceed the wanted one wins (asking for 60 where only 30 exists leaves 30;
    /// asking for 30 from 60 goes back down). -1 when that rate is the current
    /// one already, when nothing fits, or when the current configuration names
    /// no rate (a platform this was not written for: leave it alone).</para>
    ///
    /// <para>Several entries can look identical here — ARCore configurations
    /// also differ in GPU texture size, which <c>XRCameraConfiguration</c> does
    /// not expose. The first one in list order is taken.</para>
    /// </summary>
    public static int PickConfiguration(IReadOnlyList<CameraConfig> configs, CameraConfig current, int wantedFps)
    {
        if (configs == null || current.Fps <= 0) return -1;

        int best = -1;
        int bestFps = 0;
        for (int i = 0; i < configs.Count; i++)
        {
            CameraConfig candidate = configs[i];
            if (candidate.Fps <= 0 || candidate.Fps > wantedFps) continue;
            if (!candidate.SameShapeAs(current)) continue;
            if (candidate.Fps > bestFps)
            {
                best = i;
                bestFps = candidate.Fps;
            }
        }

        return bestFps == current.Fps ? -1 : best;
    }

    /// <summary>True when a configuration of <see cref="HighCameraFps"/> or more
    /// exists with <paramref name="current"/>'s size and depth flag.</summary>
    public static bool HasHighConfiguration(IReadOnlyList<CameraConfig> configs, CameraConfig current)
    {
        if (configs == null) return false;
        for (int i = 0; i < configs.Count; i++)
        {
            if (configs[i].Fps >= HighCameraFps && configs[i].SameShapeAs(current)) return true;
        }
        return false;
    }

    /// <summary><c>640x480@30</c>, with <c>+d</c> when the configuration uses a depth sensor.</summary>
    public static string Describe(CameraConfig config)
    {
        var text = new StringBuilder(16);
        AppendConfig(text, config);
        return text.ToString();
    }

    /// <summary>The <c>list</c> field of the <c>ar_camera_configs</c> event:
    /// <c>640x480@30,640x480@60,1280x720@30</c>, in list order.</summary>
    public static string Describe(IReadOnlyList<CameraConfig> configs)
    {
        if (configs == null || configs.Count == 0) return "";
        var text = new StringBuilder(configs.Count * 14);
        for (int i = 0; i < configs.Count; i++)
        {
            if (i > 0) text.Append(',');
            AppendConfig(text, configs[i]);
        }
        return text.ToString();
    }

    static void AppendConfig(StringBuilder text, CameraConfig config)
    {
        // Invariant on purpose: the testers' phones are pt-BR and this ends up in a log.
        text.Append(config.Width.ToString(CultureInfo.InvariantCulture))
            .Append('x')
            .Append(config.Height.ToString(CultureInfo.InvariantCulture))
            .Append('@')
            .Append(config.Fps.ToString(CultureInfo.InvariantCulture));
        if (config.DepthFlag == 2) text.Append("+d");
    }

    // ---- Tester override ----------------------------------------------------------

    public enum OverrideKind
    {
        None = 0,

        /// <summary><c>auto</c>, <c>off</c> or <c>on</c>: replaces the serialized mode.</summary>
        Mode = 1,

        /// <summary><c>cam=… render=…</c>: a request used exactly as written.</summary>
        Explicit = 2,
    }

    /// <summary>What <see cref="OverrideFileName"/> said. <c>default</c> = no override.</summary>
    public readonly struct Override : IEquatable<Override>
    {
        public readonly OverrideKind Kind;

        /// <summary>Meaningful when <see cref="Kind"/> is <see cref="OverrideKind.Mode"/>.</summary>
        public readonly ArFrameRateMode Mode;

        /// <summary>Meaningful when <see cref="Kind"/> is <see cref="OverrideKind.Explicit"/>.</summary>
        public readonly Request Explicit;

        Override(OverrideKind kind, ArFrameRateMode mode, Request request)
        {
            Kind = kind;
            Mode = mode;
            Explicit = request;
        }

        public static Override None => default;
        public static Override ForMode(ArFrameRateMode mode) => new Override(OverrideKind.Mode, mode, default);
        public static Override ForRequest(int cameraFps, int renderFps) =>
            new Override(OverrideKind.Explicit, default, new Request(cameraFps, renderFps));

        public bool Equals(Override other) =>
            Kind == other.Kind && Mode == other.Mode && Explicit.Equals(other.Explicit);
        public override bool Equals(object obj) => obj is Override other && Equals(other);
        public override int GetHashCode() => ((int)Kind * 31 + (int)Mode) * 31 + Explicit.GetHashCode();
    }

    static readonly char[] OverrideSeparators = { ' ', '\t', '\r', '\n', ',', ';', '﻿' };

    /// <summary>
    /// Parses the override file. Accepted, case-insensitively and with any
    /// amount of surrounding whitespace or newlines (<c>adb shell echo</c> adds
    /// one):
    ///
    /// <list type="bullet">
    /// <item><c>auto</c> / <c>off</c> / <c>on</c> — a mode.</item>
    /// <item><c>cam=30</c> or <c>cam=60</c>, optionally with <c>render=N</c>
    /// (0 to <see cref="MaxOverrideRenderFps"/>), in either order, separated by
    /// whitespace, a comma or a semicolon. <c>render=0</c> or no <c>render</c>
    /// means matched to the camera.</item>
    /// </list>
    ///
    /// Anything else — an unknown word or key, a missing <c>cam</c>, a repeated
    /// key, a value out of range, spaces around the <c>=</c> — is no override at
    /// all, never a half-applied one: a typo must not silently test something
    /// else.
    /// </summary>
    public static Override ParseOverride(string text)
    {
        if (string.IsNullOrEmpty(text)) return Override.None;

        string[] tokens = text.Split(OverrideSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return Override.None;

        if (tokens.Length == 1 && tokens[0].IndexOf('=') < 0)
        {
            switch (tokens[0].ToLowerInvariant())
            {
                case "auto": return Override.ForMode(ArFrameRateMode.Auto);
                case "off": return Override.ForMode(ArFrameRateMode.Off);
                case "on": return Override.ForMode(ArFrameRateMode.On);
                default: return Override.None;
            }
        }

        int cameraFps = -1;
        int renderFps = -1;
        foreach (string token in tokens)
        {
            int equals = token.IndexOf('=');
            if (equals <= 0 || equals == token.Length - 1) return Override.None;

            // NumberStyles.None: digits only — no sign, no separators, no culture.
            if (!int.TryParse(token.Substring(equals + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                return Override.None;

            switch (token.Substring(0, equals).ToLowerInvariant())
            {
                case "cam":
                    if (cameraFps >= 0) return Override.None;
                    if (value != BaseCameraFps && value != HighCameraFps) return Override.None;
                    cameraFps = value;
                    break;
                case "render":
                    if (renderFps >= 0) return Override.None;
                    if (value > MaxOverrideRenderFps) return Override.None;
                    renderFps = value;
                    break;
                default:
                    return Override.None;
            }
        }

        if (cameraFps < 0) return Override.None;
        return Override.ForRequest(cameraFps, renderFps < 0 ? 0 : renderFps);
    }
}

/// <summary>
/// Watches whether the phone actually delivers the rate Auto asked for, and says
/// when to step down a rung. Fed once per frame with the realtime clock while a
/// high Auto rung is in force on the AR route; knows nothing about Unity.
///
/// <para><b>Rates are frames counted over a stretch of realtime, never a single
/// delta.</b> One multi-second frame (a real stall — the sea detector's first
/// classification took 2.6-3.6 s on a device — or a pause) says nothing about
/// the rate the phone can sustain; a window average absorbs one bad sample,
/// and a gap that long between two frames is treated as "the app was not
/// running" (below).</para>
///
/// <para>After <see cref="WarmUpSeconds"/> it measures consecutive windows of
/// <see cref="WindowSeconds"/>. A window below
/// <see cref="MinRateFraction"/> of the target is slow;
/// <see cref="SlowWindowsToStepDown"/> slow windows in a row make
/// <see cref="Tick"/> return true — once, until <see cref="Reset"/>.</para>
/// </summary>
public sealed class ArFrameRateGovernor
{
    /// <summary>Ignored after every (re)start: entering the route, a camera
    /// reconfiguration and shader warm-up all hitch, and none of that says
    /// anything about the sustained rate.</summary>
    public const double WarmUpSeconds = 3.0;

    /// <summary>Length of one measurement. Long enough to average out a single
    /// hitch (a GC, an inference), short enough that two of them react to a
    /// phone that is throttling within a quarter of a minute.</summary>
    public const double WindowSeconds = 5.0;

    /// <summary>A window is slow below this fraction of the target (48 of 60,
    /// 96 of 120). Not higher: a limiter that sleeps rather than vsyncs
    /// undershoots its target by a few percent on a healthy phone.</summary>
    public const double MinRateFraction = 0.8;

    /// <summary>Consecutive slow windows before stepping down. One is not
    /// enough — a single bad window is an event, two in a row is a trend.</summary>
    public const int SlowWindowsToStepDown = 2;

    /// <summary>Two frames further apart than this were separated by a pause
    /// (the app in the background, a system dialog), not by slow rendering; the
    /// window they fall in is thrown away rather than counted as slow.</summary>
    public const double MaxFrameGapSeconds = 1.0;

    private bool running;
    private bool stepDownReported;
    private bool windowOpen;
    private int targetFps;
    private double startedAt;
    private double lastFrameAt;
    private double windowStartedAt;
    private int windowFrames;
    private int slowWindows;

    /// <summary>Rate of the last complete window, frames per second; 0 before the first.</summary>
    public double LastWindowFps { get; private set; }

    /// <summary>Slow windows in a row so far.</summary>
    public int SlowWindows => slowWindows;

    /// <summary>
    /// Forgets everything; the next <see cref="Tick"/> starts a new warm-up.
    /// Call it when the route is left, the request changes, a camera
    /// configuration was just set, or the app loses focus.
    /// </summary>
    public void Reset()
    {
        running = false;
        stepDownReported = false;
        windowOpen = false;
        windowFrames = 0;
        slowWindows = 0;
        LastWindowFps = 0.0;
    }

    /// <summary>
    /// One rendered frame at realtime <paramref name="now"/> (seconds, any
    /// origin). Returns true exactly once, on the frame that closes the second
    /// consecutive slow window; after that it returns false until
    /// <see cref="Reset"/>. A different <paramref name="targetFps"/> than the
    /// previous call's restarts it by itself.
    /// </summary>
    public bool Tick(double now, int targetFps)
    {
        if (targetFps <= 0)
        {
            Reset();
            return false;
        }

        if (!running || targetFps != this.targetFps)
        {
            Reset();
            running = true;
            this.targetFps = targetFps;
            startedAt = now;
            lastFrameAt = now;
            return false;
        }

        if (stepDownReported) return false;

        double gap = now - lastFrameAt;
        lastFrameAt = now;

        if (now - startedAt < WarmUpSeconds) return false;

        if (!windowOpen || gap > MaxFrameGapSeconds || gap < 0.0)
        {
            // The first frame after the warm-up, or the first after a pause:
            // a window starts here and this frame is its zero. The slow streak
            // is kept across a discarded window — it was neither slow nor fast.
            windowOpen = true;
            windowStartedAt = now;
            windowFrames = 0;
            return false;
        }

        windowFrames++;
        double elapsed = now - windowStartedAt;
        if (elapsed < WindowSeconds) return false;

        LastWindowFps = windowFrames / elapsed;
        windowStartedAt = now;
        windowFrames = 0;

        if (LastWindowFps >= MinRateFraction * targetFps)
        {
            slowWindows = 0;
            return false;
        }

        slowWindows++;
        if (slowWindows < SlowWindowsToStepDown) return false;

        stepDownReported = true;
        return true;
    }
}
