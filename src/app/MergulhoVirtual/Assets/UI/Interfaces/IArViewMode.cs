using System;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// "Can the user walk around the animals, or are they held steady?" — the one
    /// AR setting the Mergulho HUD lets the user change, reduced to a single bool
    /// so that no AR type crosses the assembly boundary.
    ///
    /// <para>The two modes, as the user experiences them:</para>
    /// <list type="bullet">
    /// <item><b>Off (the default).</b> The animals stay rock-steady even with
    /// waves close by, and keep their place relative to the user — walking does
    /// not bring them closer or let the user go around them.</item>
    /// <item><b>On ("free walk").</b> The user can walk around the animals, but
    /// the scene can shake or drift when waves pass close to the phone.</item>
    /// </list>
    ///
    /// <para>What each mode does to the camera, how the choice is persisted and
    /// how the switch avoids a visible jump all stay in Assembly-CSharp
    /// (<c>ArViewModeController</c>). The UI layer only reads the flag, asks for
    /// a change and repaints when told the flag moved.</para>
    ///
    /// <para><b>Optional.</b> A ViewModel given no implementation offers no
    /// toggle at all, rather than a control that does nothing.</para>
    /// </summary>
    public interface IArViewMode
    {
        /// <summary>True while free walk is on.</summary>
        bool FreeWalk { get; }

        /// <summary>
        /// Turns free walk on or off. The implementation applies and remembers
        /// the choice itself. Setting the value it already has does nothing and
        /// raises nothing.
        /// </summary>
        void SetFreeWalk(bool value);

        /// <summary>
        /// <see cref="FreeWalk"/> changed. Raised only for a real change, whoever
        /// asked for it — consumers repaint from <see cref="FreeWalk"/> rather
        /// than assume their own request was honoured.
        /// </summary>
        event Action Changed;
    }
}
