namespace MergulhoVirtual.UI
{
    /// <summary>
    /// "Bring the animals over to me" — the one AR action the Mergulho HUD lets
    /// the user trigger, reduced to a single call so that no AR type crosses the
    /// assembly boundary.
    ///
    /// <para>What the user experiences: the animals of the current beach leave
    /// wherever they are (behind the user, off to one side, left behind after a
    /// walk) and come to rest close by, in front of where the phone is pointing.
    /// Asking again simply brings them in front of the user again.</para>
    ///
    /// <para>Where exactly they end up, how they travel there and what "close"
    /// means all stay in Assembly-CSharp (<c>BeachSharkSpawner</c>). The UI layer
    /// only asks, and is told whether there was anything to bring.</para>
    ///
    /// <para><b>Optional.</b> Like <see cref="IArViewMode"/>: a ViewModel given no
    /// implementation offers no control at all, rather than one that does
    /// nothing.</para>
    /// </summary>
    public interface IArAnimalCall
    {
        /// <summary>
        /// Calls the animals over. Returns true when at least one animal is on
        /// its way; false when there was nothing to call (no beach resolved, no
        /// animals for it, or the AR view is not running), in which case nothing
        /// happened and the caller should say so rather than promise an arrival.
        /// </summary>
        bool CallAnimals();
    }
}
