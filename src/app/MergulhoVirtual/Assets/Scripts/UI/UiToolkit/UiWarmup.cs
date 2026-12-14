using System;
using System.Collections.Generic;
using MergulhoVirtual.DesignSystem;
using MergulhoVirtual.UI;

/// <summary>
/// The pure half of the startup warm-up <see cref="AppUiHost"/> runs behind the
/// splash: WHAT to pre-load. No UnityEngine type appears here, so every decision
/// in this file is pinned by an EditMode test; the engine-bound half (walking the
/// panel, <c>FontAsset.TryAddCharacters</c>, <c>Resources.LoadAsync</c>, the
/// per-frame time budget) is the coroutine in <c>AppUiHost</c>.
///
/// <para><b>Why there is anything to warm.</b> Every font asset in
/// <c>Assets/DesignSystem/Fonts</c> is a dynamic SDF asset with
/// <c>m_ClearDynamicDataOnBuild: 1</c>, so on device each atlas starts EMPTY and a
/// glyph is rasterised on the main thread the first time it is drawn. Screens are
/// built at startup but stay <c>display: none</c> until visited, so that cost used
/// to land on the first tap into each screen — one hitch per screen, each paid at
/// exactly the moment the user is waiting for a response. Hero photos had the same
/// shape: a synchronous <c>Resources.Load&lt;Sprite&gt;</c> inside the screen's
/// render, on the tap.</para>
/// </summary>
public static class UiWarmup
{
    /// <summary>
    /// Code points handed to one <c>TryAddCharacters</c> call. Small on purpose:
    /// the call is synchronous (FreeType render + SDF + atlas upload), the frame
    /// budget is only checked BETWEEN calls, and a chunk therefore overshoots the
    /// budget by its own cost. Eight glyphs at the assets' 90pt sampling size is
    /// the largest chunk expected to stay inside a few milliseconds on a mid-range
    /// phone; a fast device simply runs several chunks per frame.
    /// </summary>
    public const int GlyphChunkSize = 8;

    /// <summary>
    /// Every accented letter Brazilian Portuguese writes, both cases. <c>ü</c> has
    /// been out of the orthography since the 1990 agreement but survives in proper
    /// and foreign names, which is exactly what beach and species copy is made of.
    /// </summary>
    public const string AccentedLetters = "ÁÀÂÃÉÊÍÓÔÕÚÜÇáàâãéêíóôõúüç";

    /// <summary>
    /// The non-ASCII punctuation and symbols the app draws, found by scanning the
    /// formatters, the screens and the three content files (places.json,
    /// beaches_content.json, articles.json):
    /// <list type="bullet">
    /// <item>no-break space — the tide strings (<c>ConditionsFormatter.Tide</c>,
    /// <c>BeachContentFormatter</c>); TextCore maps it to the space glyph, and
    /// pre-adding it is what puts that mapping in the lookup table;</item>
    /// <item><c>°</c> (sea temperature), <c>·</c> (every "a · b" separator),
    /// <c>•</c> (<c>ArticleFormatter.BulletMarker</c>), <c>—</c> and <c>…</c>
    /// (copy, "Enviando…"), <c>×</c> (the review build's device labels);</item>
    /// <item><c>▲</c> <c>▼</c> — <c>ConditionsFormatter.HighTideMarker</c> /
    /// <c>LowTideMarker</c>.</item>
    /// </list>
    /// <c>– º ª “ ” ‘ ’</c> are NOT in any shipped string today. They are here
    /// because they are the first things pt-BR prose gains when an author pastes
    /// from a word processor (a "10–12 h" range, "1º", curly quotes),
    /// articles.json is content that changes without a code change, and seven
    /// glyphs per weight is cheaper than the hitch. <c>ø</c> (one photo credit)
    /// and the arrows the legacy uGUI pill uses are deliberately left out: the
    /// first is a one-off the renderer adds on demand, the second is not UI
    /// Toolkit text at all.
    /// </summary>
    public const string Symbols = "\u00A0°ºª·•–—…“”‘’×\u25B2\u25BC";

    /// <summary>
    /// Folder prefixes of the two name-keyed photo sets. They MUST stay equal to
    /// what <c>AppUiHost.LoadBeachSprite</c> / <c>LoadSpeciesSprite</c> prepend:
    /// the warm-up only helps if it loads the very path the screen asks for later.
    /// (Article covers carry their own folder — see
    /// <c>AppUiHost.LoadArticleSprite</c> — so they get no prefix.)
    /// </summary>
    public const string BeachPhotoFolder = "Beaches/";
    public const string SpeciesPhotoFolder = "Animals/";

    /// <summary>
    /// What is pre-added to every TEXT font: printable ASCII (which is all the
    /// digits, units and Latin binomials), then <see cref="AccentedLetters"/>,
    /// then <see cref="Symbols"/>. Distinct, in that order. About 135 glyphs —
    /// measured against the four Inter TTFs that is ~65 % of one 1024² atlas page
    /// at the assets' 90pt / padding 9, so the warm-up does not push any weight
    /// onto a second page.
    /// </summary>
    public static readonly IReadOnlyList<uint> TextCodePoints = BuildTextCodePoints();

    /// <summary>
    /// What is pre-added to the ICON font: every glyph in
    /// <see cref="MdIconGlyphs.Map"/>, distinct. Read from the generated table
    /// rather than listed, so <c>make ds-icons</c> is the only step a new icon
    /// needs. (Two icon names can share a glyph, so this can be shorter than the
    /// table.)
    /// </summary>
    public static readonly IReadOnlyList<uint> IconCodePoints = BuildIconCodePoints();

    static IReadOnlyList<uint> BuildTextCodePoints()
    {
        var ordered = new List<uint>(160);
        var seen = new HashSet<uint>();
        for (uint c = 0x20; c <= 0x7E; c++)
        {
            if (seen.Add(c)) ordered.Add(c);
        }
        AppendCodePoints(AccentedLetters, ordered, seen);
        AppendCodePoints(Symbols, ordered, seen);
        return ordered;
    }

    static IReadOnlyList<uint> BuildIconCodePoints()
    {
        var ordered = new List<uint>(128);
        var seen = new HashSet<uint>();
        foreach (var entry in MdIconGlyphs.Map)
            AppendCodePoints(entry.Value, ordered, seen);
        return ordered;
    }

    /// <summary>
    /// Appends the code points of <paramref name="text"/> that
    /// <paramref name="seen"/> does not have yet, in order of first appearance.
    ///
    /// <para>Code points, not chars: the result feeds the <c>uint[]</c> overload of
    /// <c>TryAddCharacters</c>, and a surrogate pair passed as two chars would be
    /// two missing glyphs instead of one real one. Control characters (a label's
    /// <c>\n</c>, a tab) and unpaired surrogates are dropped — neither has a glyph,
    /// and asking for one only inflates the "missing" count the diagnostics
    /// report.</para>
    /// </summary>
    public static void AppendCodePoints(string text, List<uint> ordered, HashSet<uint> seen)
    {
        if (string.IsNullOrEmpty(text) || ordered == null || seen == null) return;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            uint codePoint;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) continue;
                codePoint = (uint)char.ConvertToUtf32(c, text[i + 1]);
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                continue;
            }
            else
            {
                codePoint = c;
            }

            // C0 controls, DEL and the C1 block. U+00A0 is the first one kept.
            if (codePoint < 0x20 || (codePoint >= 0x7F && codePoint < 0xA0)) continue;
            if (seen.Add(codePoint)) ordered.Add(codePoint);
        }
    }

    /// <summary>The same, for an already-decoded set (the two static sets above).</summary>
    public static void AppendCodePoints(IReadOnlyList<uint> codePoints, List<uint> ordered, HashSet<uint> seen)
    {
        if (codePoints == null || ordered == null || seen == null) return;
        for (int i = 0; i < codePoints.Count; i++)
        {
            if (seen.Add(codePoints[i])) ordered.Add(codePoints[i]);
        }
    }

    /// <summary>
    /// Splits <paramref name="codePoints"/> into consecutive arrays of at most
    /// <paramref name="chunkSize"/>, preserving order: every input element lands in
    /// exactly one chunk and no chunk is empty. A size below 1 is treated as 1
    /// rather than thrown on — this runs at startup inside a path that must never
    /// take the shell down.
    /// </summary>
    public static List<uint[]> Chunk(IReadOnlyList<uint> codePoints, int chunkSize)
    {
        var chunks = new List<uint[]>();
        if (codePoints == null || codePoints.Count == 0) return chunks;
        if (chunkSize < 1) chunkSize = 1;

        for (int start = 0; start < codePoints.Count; start += chunkSize)
        {
            int length = Math.Min(chunkSize, codePoints.Count - start);
            var chunk = new uint[length];
            for (int i = 0; i < length; i++) chunk[i] = codePoints[start + i];
            chunks.Add(chunk);
        }
        return chunks;
    }

    /// <summary>
    /// Every Resources path a screen can ask a hero photo from, deduplicated
    /// (ordinal) and in a stable order: beaches, then species, then article covers.
    ///
    /// <para>The dedupe is not a nicety. An article's cover is authored as a full
    /// path into the SAME two folders ("Beaches/praia_do_sancho",
    /// "Animals/tiger_shark"), so all three shipped covers are photos the first two
    /// groups already list — without it they would be loaded, and counted, twice.</para>
    ///
    /// <para>Null catalogs, null entries and blank names are skipped silently: a
    /// beach with no photo is a legitimate state everywhere else in the app, and
    /// this list is an optimisation, not a contract. Only article COVERS are
    /// listed, not the <c>image</c> blocks inside a body — those are read per
    /// article through <c>Find</c>, and warming them would make the retained set
    /// grow with every figure an author adds.</para>
    /// </summary>
    public static List<string> CollectPhotoPaths(
        IBeachCatalog beaches, ISpeciesCatalog species, IArticleCatalog articles)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var beachList = beaches?.Beaches;
        if (beachList != null)
        {
            for (int i = 0; i < beachList.Count; i++)
                AddPhotoPath(BeachPhotoFolder, beachList[i]?.ImageName, paths, seen);
        }

        var speciesList = species?.Species;
        if (speciesList != null)
        {
            for (int i = 0; i < speciesList.Count; i++)
                AddPhotoPath(SpeciesPhotoFolder, speciesList[i]?.ImageName, paths, seen);
        }

        var articleList = articles?.All();
        if (articleList != null)
        {
            for (int i = 0; i < articleList.Count; i++)
                AddPhotoPath("", articleList[i]?.HeroImage, paths, seen);
        }

        return paths;
    }

    static void AddPhotoPath(string folder, string name, List<string> paths, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        string path = folder + name;
        if (seen.Add(path)) paths.Add(path);
    }
}
