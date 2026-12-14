using NUnit.Framework;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// The copy of the Mergulho HUD's "call the animals" chip. Like the view-mode
    /// toggle beside it, the control is not in the V2 Figma, so these strings are
    /// the only spec there is — pinned here so a rewording is a deliberate edit
    /// in one place.
    /// </summary>
    public class ArAnimalCallFormatterTests
    {
        [Test]
        public void TheChipLabel_IsChamarTubaroes()
        {
            Assert.That(ArAnimalCallFormatter.CallLabel, Is.EqualTo("Chamar tubarões"));
        }

        [Test]
        public void ACallThatFoundAnimals_SaysTheyAreComing()
        {
            Assert.That(ArAnimalCallFormatter.CallMessage(called: true), Is.EqualTo(
                "Os tubarões estão vindo até você."));
        }

        [Test]
        public void ACallThatFoundNothing_SaysSo_AndPointsAtTheBeachSelector()
        {
            Assert.That(ArAnimalCallFormatter.CallMessage(called: false), Is.EqualTo(
                "Nenhum tubarão por aqui. Escolha uma praia no seletor acima."));
        }
    }
}
