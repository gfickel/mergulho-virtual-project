using NUnit.Framework;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// The copy of the Mergulho HUD's view-mode toggle. The control is not in the
    /// V2 Figma, so these strings are the only spec there is — pinned here so a
    /// rewording is a deliberate edit in one place, the same as every other
    /// formatter in the UI layer.
    /// </summary>
    public class ArViewModeFormatterTests
    {
        [Test]
        public void TheToggleLabel_IsAndarLivre()
        {
            Assert.That(ArViewModeFormatter.ToggleLabel, Is.EqualTo("Andar livre"));
        }

        [Test]
        public void TurningFreeWalkOn_SaysWhatItAllows_AndWhatItCosts()
        {
            Assert.That(ArViewModeFormatter.ModeMessage(freeWalk: true), Is.EqualTo(
                "Modo livre: ande ao redor dos animais. A cena pode tremer perto das ondas."));
        }

        [Test]
        public void TurningFreeWalkOff_SaysTheAnimalsHoldSteady()
        {
            Assert.That(ArViewModeFormatter.ModeMessage(freeWalk: false), Is.EqualTo(
                "Modo estável: os animais ficam firmes e acompanham você."));
        }
    }
}
