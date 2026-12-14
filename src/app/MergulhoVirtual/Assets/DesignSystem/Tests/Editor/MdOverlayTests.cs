using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace MergulhoVirtual.DesignSystem.Tests
{
    /// <summary>
    /// The back-dismissal stack behind <see cref="MdOverlay.DismissTopmost"/> —
    /// what Android's Back button closes before it navigates. Pure bookkeeping, so
    /// it is pinned here without a panel; that the real menu / dialog / sheet
    /// register themselves and come off the screen is a PlayMode matter
    /// (<c>PointerInteractionTests</c>).
    /// </summary>
    public class MdOverlayTests
    {
        List<string> log;

        [SetUp]
        public void SetUp()
        {
            log = new List<string>();
            // The stack is static. Drain whatever an earlier fixture left behind so
            // every test starts from "nothing is open".
            while (MdOverlay.DismissTopmost()) { }
        }

        [TearDown]
        public void TearDown()
        {
            while (MdOverlay.DismissTopmost()) { }
        }

        /// <summary>A modal as the components register one: its Close unregisters
        /// itself, like MdDialog.Close does.</summary>
        Action Open(string name, Func<bool> isLive = null)
        {
            Action close = null;
            close = () =>
            {
                MdOverlay.UnregisterModal(close);
                log.Add("close:" + name);
            };
            MdOverlay.RegisterModal(isLive ?? (() => true), close);
            return close;
        }

        [Test]
        public void DismissTopmost_WithNothingOpen_ReturnsFalse()
        {
            Assert.That(MdOverlay.DismissTopmost(), Is.False);
            Assert.That(MdOverlay.ModalCount, Is.Zero);
        }

        [Test]
        public void DismissTopmost_ClosesTheMostRecentModal_OnePerCall()
        {
            Open("sheet");
            Open("menu");

            Assert.That(MdOverlay.DismissTopmost(), Is.True);
            CollectionAssert.AreEqual(new[] { "close:menu" }, log);
            Assert.That(MdOverlay.ModalCount, Is.EqualTo(1), "the sheet under it stays open");

            Assert.That(MdOverlay.DismissTopmost(), Is.True);
            CollectionAssert.AreEqual(new[] { "close:menu", "close:sheet" }, log);

            Assert.That(MdOverlay.DismissTopmost(), Is.False, "nothing left: the press goes on to the router");
        }

        [Test]
        public void AModalThatClosedItself_IsNoLongerDismissed()
        {
            Open("sheet");
            var closeMenu = Open("menu");

            closeMenu();   // a scrim tap, or a selection
            log.Clear();

            Assert.That(MdOverlay.DismissTopmost(), Is.True);
            CollectionAssert.AreEqual(new[] { "close:sheet" }, log);
        }

        [Test]
        public void UnregisterModal_RemovesOnlyThatModal()
        {
            var closeSheet = Open("sheet");
            Open("menu");

            MdOverlay.UnregisterModal(closeSheet);

            Assert.That(MdOverlay.ModalCount, Is.EqualTo(1));
            Assert.That(MdOverlay.DismissTopmost(), Is.True);
            CollectionAssert.AreEqual(new[] { "close:menu" }, log);
        }

        /// <summary>
        /// The shell rebuilds its visual tree without closing what was on the
        /// overlay layer. An entry like that must not eat a Back press: it is
        /// skipped, dropped, and the press reaches the next live modal — or, with
        /// none, falls through to navigation.
        /// </summary>
        [Test]
        public void ModalsNoLongerOnAPanel_AreSkippedAndDropped()
        {
            Open("live");
            Open("torn-down", () => false);
            Open("also-torn-down", () => false);

            Assert.That(MdOverlay.DismissTopmost(), Is.True);
            CollectionAssert.AreEqual(new[] { "close:live" }, log, "dead entries are never closed");
            Assert.That(MdOverlay.ModalCount, Is.Zero, "and they do not linger");
        }

        [Test]
        public void OnlyDeadModals_ReportsNothingToDismiss()
        {
            Open("torn-down", () => false);

            Assert.That(MdOverlay.DismissTopmost(), Is.False);
            CollectionAssert.IsEmpty(log);
            Assert.That(MdOverlay.ModalCount, Is.Zero);
        }

        [Test]
        public void ACloseThatThrows_DoesNotLeaveItsEntryBehind()
        {
            MdOverlay.RegisterModal(() => true, () => throw new InvalidOperationException("boom"));

            Assert.Throws<InvalidOperationException>(() => MdOverlay.DismissTopmost());
            Assert.That(MdOverlay.ModalCount, Is.Zero, "a broken modal must not swallow every later press");
        }
    }
}
