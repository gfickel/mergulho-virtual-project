using System;
using UnityEngine.UIElements;

namespace MergulhoVirtual.DesignSystem
{
    /// <summary>
    /// The one rich-text fact a label's <i>owner</i> has to act on: whether its
    /// text carries a link UI Toolkit will open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this exists.</b> UI Toolkit's text element handles
    /// <c>&lt;a href="…"&gt;</c> by itself: once the text is generated it
    /// registers a pointer-up callback on the label that hit-tests the link
    /// spans and calls <c>Application.OpenURL</c> (<c>TextEventHandler.ATagOnPointerUp</c>).
    /// But a callback on the label only runs when the label is on the event's
    /// propagation path, i.e. when it is the pointer <i>target</i> — and every
    /// decorative label in this app is <see cref="PickingMode.Ignore"/> so taps
    /// fall through to the surface underneath. An ignored label is never a
    /// target, so its link drew underlined and did nothing.
    /// </para>
    /// <para>
    /// <b>Pickable when, and only when, there is a link.</b> A link-free label
    /// stays <see cref="PickingMode.Ignore"/> exactly as before: making every
    /// body label a pointer target would change what a tap on plain prose hits
    /// for no benefit. Scrolling is unaffected either way — <c>ScrollView</c>
    /// starts a drag from callbacks on its own content container
    /// (pointer-down trickling down, pointer-move bubbling up), which run for
    /// any descendant target, and once the drag passes its threshold the scroll
    /// view captures the pointer, so the release goes to the scroll view and
    /// never reaches the label: a drag that starts on a link scrolls, and does
    /// not open it.
    /// </para>
    /// <para>
    /// <b>This does not vet the URL.</b> UI Toolkit opens any well-formed
    /// absolute URI, whatever its scheme. The gate is upstream, where the text
    /// is produced: <c>tools/build_articles.py</c> only ever emits
    /// <c>&lt;a href="https://…"&gt;</c> and escapes every author <c>&lt;</c>,
    /// so author text cannot spell this prefix. A new source of rich text that
    /// is not gated the same way must not be handed to a label this helper
    /// makes pickable.
    /// </para>
    /// </remarks>
    public static class MdRichText
    {
        /// <summary>How a link opens in rich text — matched as an exact,
        /// case-sensitive prefix, which is the only spelling the article build
        /// emits.</summary>
        public const string LinkTagPrefix = "<a href";

        /// <summary>True when <paramref name="text"/> contains a link tag.</summary>
        public static bool HasLink(string text) =>
            !string.IsNullOrEmpty(text) && text.IndexOf(LinkTagPrefix, StringComparison.Ordinal) >= 0;

        /// <summary>
        /// The picking mode for a label showing <paramref name="text"/>:
        /// <see cref="PickingMode.Position"/> if it carries a link (so the tap
        /// can reach UI Toolkit's own link handler), otherwise
        /// <see cref="PickingMode.Ignore"/>.
        /// </summary>
        public static PickingMode PickingModeFor(string text) =>
            HasLink(text) ? PickingMode.Position : PickingMode.Ignore;
    }
}
