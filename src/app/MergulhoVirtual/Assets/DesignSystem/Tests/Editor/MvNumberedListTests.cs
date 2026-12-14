using System.Linq;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace MergulhoVirtual.DesignSystem.Tests
{
    public class MvNumberedListTests
    {
        static string[] Numbers(MvNumberedList list) =>
            list.Query<Label>(className: MvNumberedList.NumberClassName).ToList()
                .Select(l => l.text).ToArray();

        static string[] Texts(MvNumberedList list) =>
            list.Query<Label>(className: MvNumberedList.TextClassName).ToList()
                .Select(l => l.text).ToArray();

        [Test]
        public void SetItems_BuildsOneNumberedRowPerItem()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "Mantenha distância.", "Evite movimentos bruscos.", "Respeite a sinalização." });

            Assert.That(list.ItemCount, Is.EqualTo(3));
            Assert.That(list.childCount, Is.EqualTo(3));
            Assert.That(Numbers(list), Is.EqualTo(new[] { "1", "2", "3" }));
            Assert.That(Texts(list), Is.EqualTo(new[]
                { "Mantenha distância.", "Evite movimentos bruscos.", "Respeite a sinalização." }));
        }

        [Test]
        public void FirstRow_IsTheOnlyOneMarkedFirst()
        {
            // USS has no structural pseudo-classes, so the row gap is a margin on
            // every row plus a modifier that zeroes it on row 0.
            var list = new MvNumberedList();
            list.SetItems(new[] { "a", "b", "c" });

            var items = list.Query<VisualElement>(className: MvNumberedList.ItemClassName).ToList();
            Assert.That(items.Count, Is.EqualTo(3));
            Assert.That(items[0].ClassListContains(MvNumberedList.FirstItemClassName));
            Assert.That(items[1].ClassListContains(MvNumberedList.FirstItemClassName), Is.False);
            Assert.That(items[2].ClassListContains(MvNumberedList.FirstItemClassName), Is.False);
        }

        [Test]
        public void StartNumber_RenumbersExistingRows()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "a", "b" });
            list.StartNumber = 8;

            Assert.That(list.StartNumber, Is.EqualTo(8));
            Assert.That(Numbers(list), Is.EqualTo(new[] { "8", "9" }));
            Assert.That(Texts(list), Is.EqualTo(new[] { "a", "b" }), "renumbering must not lose the text");
        }

        /// <summary>
        /// UI Toolkit opens an <c>&lt;a href&gt;</c> from a pointer-up callback on the
        /// label, which only runs when the label can be the pointer target — so an
        /// item whose text carries a link is pickable, and one that does not stays
        /// <see cref="PickingMode.Ignore"/> like every other part of the row.
        /// </summary>
        [Test]
        public void ItemText_IsPickableOnlyWhenItCarriesALink()
        {
            var list = new MvNumberedList();
            list.SetItems(new[]
            {
                "Leia em <a href=\"https://mergulhovirtual.dev\"><u>mergulhovirtual.dev</u></a>.",
                "Mantenha <b>distância</b>.",
            });

            var texts = list.Query<Label>(className: MvNumberedList.TextClassName).ToList();
            Assert.That(texts[0].pickingMode, Is.EqualTo(PickingMode.Position), "the linked item");
            Assert.That(texts[1].pickingMode, Is.EqualTo(PickingMode.Ignore), "the plain item");

            // Nothing else in the row became a target: the tap that misses the label
            // must still fall through to whatever the list sits on.
            Assert.That(list.pickingMode, Is.EqualTo(PickingMode.Ignore));
            foreach (var item in list.Query<VisualElement>(className: MvNumberedList.ItemClassName).ToList())
                Assert.That(item.pickingMode, Is.EqualTo(PickingMode.Ignore));
            foreach (var number in list.Query<Label>(className: MvNumberedList.NumberClassName).ToList())
                Assert.That(number.pickingMode, Is.EqualTo(PickingMode.Ignore));
        }

        [Test]
        public void MdRichText_HasLink_MatchesOnlyTheLinkTag()
        {
            Assert.That(MdRichText.HasLink("a <a href=\"https://x.dev\"><u>x</u></a> b"), Is.True);
            Assert.That(MdRichText.HasLink("<b>forte</b> e <u>sublinhado</u>"), Is.False);
            Assert.That(MdRichText.HasLink("<noparse><</noparse>a href=\"https://x.dev\">"), Is.False,
                "an author-typed tag arrives with its `<` neutralised and is literal text");
            Assert.That(MdRichText.HasLink(""), Is.False);
            Assert.That(MdRichText.HasLink(null), Is.False);
            Assert.That(MdRichText.PickingModeFor(null), Is.EqualTo(PickingMode.Ignore));
        }

        [Test]
        public void SetItems_ReplacesRatherThanAppends()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "a", "b", "c" });
            list.SetItems(new[] { "x" });

            Assert.That(list.ItemCount, Is.EqualTo(1));
            Assert.That(Texts(list), Is.EqualTo(new[] { "x" }));
        }

        [Test]
        public void SetItems_NullOrEmpty_ClearsEveryRow()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "a", "b" });

            list.SetItems(null);
            Assert.That(list.ItemCount, Is.Zero);
            Assert.That(list.childCount, Is.Zero, "an empty list must contribute no height");

            list.SetItems(new string[0]);
            Assert.That(list.childCount, Is.Zero);
        }

        [Test]
        public void MarkerHoldsTheNumber_AndTextIsItsSibling()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "uma dica" });

            var item = list[0];
            Assert.That(item.childCount, Is.EqualTo(2));
            var marker = item[0];
            Assert.That(marker.ClassListContains(MvNumberedList.MarkerClassName));
            Assert.That(marker.childCount, Is.EqualTo(1));
            Assert.That(marker[0].ClassListContains(MvNumberedList.NumberClassName));
            Assert.That(item[1].ClassListContains(MvNumberedList.TextClassName));
        }

        [Test]
        public void IsNotInteractive()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "a" });
            Assert.That(list.pickingMode, Is.EqualTo(PickingMode.Ignore));
            Assert.That(list.Q(className: "md-state-layer"), Is.Null);
        }

        [Test]
        public void ItemTextAt_ReadsBackWhatWasSet()
        {
            var list = new MvNumberedList();
            list.SetItems(new[] { "primeira", null, "terceira" });
            Assert.That(list.ItemTextAt(0), Is.EqualTo("primeira"));
            Assert.That(list.ItemTextAt(1), Is.EqualTo(""), "null items become empty strings");
            Assert.That(list.ItemTextAt(2), Is.EqualTo("terceira"));
        }
    }
}
