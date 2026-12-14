namespace MergulhoVirtual.UI
{
    /// <summary>
    /// pt-BR copy for the Mergulho HUD's view-mode toggle (<see cref="IArViewMode"/>).
    ///
    /// <para>Same contract as <see cref="SpeciesCardFormatter"/>: plain static C#,
    /// no UnityEngine, no state, and the screen never builds a user-visible
    /// string itself.</para>
    ///
    /// <para><b>None of these strings come from the V2 Figma.</b> The toggle is an
    /// engineering addition with no frame behind it, so the wording is ours and
    /// is open to the designer's edit along with the control.</para>
    /// </summary>
    public static class ArViewModeFormatter
    {
        /// <summary>The chip's label. The chip is selected while free walk is on.</summary>
        public const string ToggleLabel = "Andar livre";

        /// <summary>Shown right after the user turns free walk ON.</summary>
        public const string FreeWalkOnMessage =
            "Modo livre: ande ao redor dos animais. A cena pode tremer perto das ondas.";

        /// <summary>Shown right after the user turns free walk OFF.</summary>
        public const string FreeWalkOffMessage =
            "Modo estável: os animais ficam firmes e acompanham você.";

        /// <summary>The one-line explanation of the mode now in effect.</summary>
        public static string ModeMessage(bool freeWalk) =>
            freeWalk ? FreeWalkOnMessage : FreeWalkOffMessage;
    }
}
