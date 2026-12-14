/// <summary>
/// The per-navigation hitch metric: how long the frames right after a route
/// change took. Fed one call per frame by <see cref="DiagRecorder"/>; pure (no
/// Unity, no clock), so EditMode tests can play frames into it.
///
/// <para><b>Why it exists next to <c>stat</c>.</b> <c>stat</c> reports the worst
/// frame of a 5-second window, which says a hitch happened but not what caused
/// it. A navigation is the one moment the app builds a screen, lays it out and
/// uploads its textures in a single frame, so the frames that follow a route
/// change are measured on their own and tagged with the destination.</para>
///
/// <para><b>Which frames.</b> The route changes during frame N (a tap handled
/// in the update loop) and the recorder notices in that frame's LateUpdate. The
/// work of frame N shows up as the delta time of frame N+1, so the window is
/// the deltas of frames N+1, N+2 and N+3: the frame the screen was built in,
/// then the two after it (first layout/paint of late content, texture
/// uploads).</para>
///
/// <para>The first route seen after start-up is not a navigation and opens no
/// window. A second navigation while a window is still open restarts it for the
/// new destination; the unfinished one is dropped rather than reported with
/// frames that belong to both.</para>
/// </summary>
internal sealed class DiagNavHitch
{
    /// <summary>Frames measured after a route change.</summary>
    public const int FrameCount = 3;

    /// <summary>The event's name — read by tools/diag/summarize.py. Written by
    /// <see cref="DiagController.NoteNavHitch"/>.</summary>
    public const string EventName = "nav";

    /// <summary>One finished window.</summary>
    public readonly struct Sample
    {
        /// <summary>The destination route.</summary>
        public readonly string To;

        /// <summary>Duration of the three frames after the change, milliseconds.</summary>
        public readonly double Frame1Ms, Frame2Ms, Frame3Ms;

        /// <summary>The longest of the three.</summary>
        public readonly double MaxMs;

        public Sample(string to, double frame1Ms, double frame2Ms, double frame3Ms)
        {
            To = to;
            Frame1Ms = frame1Ms;
            Frame2Ms = frame2Ms;
            Frame3Ms = frame3Ms;
            MaxMs = System.Math.Max(frame1Ms, System.Math.Max(frame2Ms, frame3Ms));
        }
    }

    string lastRoute = "";
    string destination;
    int captured = -1;   // -1 = no window open; otherwise frames captured so far
    readonly double[] frameMs = new double[FrameCount];

    /// <summary>True while a window is open (a route change is being measured).</summary>
    public bool IsCapturing => captured >= 0;

    /// <summary>
    /// One frame. <paramref name="route"/> is the route on screen now (null or
    /// empty = none known yet, ignored); <paramref name="unscaledDeltaSeconds"/>
    /// is this frame's <c>Time.unscaledDeltaTime</c>, i.e. how long the PREVIOUS
    /// frame took. Returns true — with <paramref name="sample"/> filled — on the
    /// frame that completes a window.
    /// </summary>
    public bool Step(string route, float unscaledDeltaSeconds, out Sample sample)
    {
        sample = default;
        bool completed = false;

        // An open window takes this frame's delta first: on the frame a second
        // navigation is noticed, the delta still belongs to the earlier one.
        if (captured >= 0)
        {
            frameMs[captured] = unscaledDeltaSeconds > 0f ? unscaledDeltaSeconds * 1000.0 : 0.0;
            captured++;
            if (captured == FrameCount)
            {
                sample = new Sample(destination, frameMs[0], frameMs[1], frameMs[2]);
                completed = true;
                captured = -1;
                destination = null;
            }
        }

        if (!string.IsNullOrEmpty(route) && route != lastRoute)
        {
            bool isNavigation = lastRoute.Length > 0;   // the first route seen is where the app started
            lastRoute = route;
            if (isNavigation)
            {
                destination = route;
                captured = 0;
            }
        }

        return completed;
    }

    /// <summary>
    /// Drops an open window. Called when the app comes back from the background:
    /// the first frame then carries the whole time away as its delta, and that
    /// is not a hitch.
    /// </summary>
    public void Cancel()
    {
        captured = -1;
        destination = null;
    }
}
