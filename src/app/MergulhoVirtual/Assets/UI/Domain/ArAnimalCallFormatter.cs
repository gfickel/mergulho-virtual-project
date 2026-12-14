namespace MergulhoVirtual.UI
{
    /// <summary>
    /// pt-BR copy for the Mergulho HUD's "call the animals" chip
    /// (<see cref="IArAnimalCall"/>).
    ///
    /// <para>Same contract as <see cref="ArViewModeFormatter"/>: plain static C#,
    /// no UnityEngine, no state, and the screen never builds a user-visible
    /// string itself.</para>
    ///
    /// <para><b>None of these strings come from the V2 Figma.</b> The chip is an
    /// engineering addition with no frame behind it, so the wording is ours and
    /// is open to the designer's edit along with the control. It says
    /// "tubarões" rather than "animais" because sharks are the only animals the
    /// app places today.</para>
    /// </summary>
    public static class ArAnimalCallFormatter
    {
        /// <summary>The chip's label.</summary>
        public const string CallLabel = "Chamar tubarões";

        /// <summary>Shown right after a call that found animals to bring.</summary>
        public const string CalledMessage = "Os tubarões estão vindo até você.";

        /// <summary>
        /// Shown right after a call that found nothing to bring — in practice no
        /// beach is resolved, and the beach pill above the chip is the way out.
        /// </summary>
        public const string NothingToCallMessage =
            "Nenhum tubarão por aqui. Escolha uma praia no seletor acima.";

        /// <summary>The one-line answer to a tap on the chip.</summary>
        public static string CallMessage(bool called) =>
            called ? CalledMessage : NothingToCallMessage;
    }
}
