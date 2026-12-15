using System;
using System.Collections.Generic;
using System.Linq;
using MergulhoVirtual.DesignSystem;
using MergulhoVirtual.UI;
using NUnit.Framework;

/// <summary>
/// The pure half of the startup warm-up (<see cref="UiWarmup"/>): WHAT gets
/// pre-rasterised and pre-loaded behind the splash. The engine half — the tree
/// walk, <c>TryAddCharacters</c>, <c>Resources.LoadAsync</c> and the frame budget —
/// is a coroutine on <c>AppUiHost</c> and is exercised on device (its two
/// <c>glyph_warmup</c> / <c>photo_warmup</c> diagnostics events are the evidence).
///
/// <para>Expected characters are written here as code points, not as literals, on
/// purpose: a literal would be decoded by the same compiler from the same kind of
/// file as the constant under test, so a source file saved in the wrong encoding
/// would corrupt both sides identically and the test would still pass.</para>
/// </summary>
public class UiWarmupTests
{
    // ---- The text character set ---------------------------------------------

    /// <summary>Á À Â Ã É Ê Í Ó Ô Õ Ú Ü Ç — the capitals.</summary>
    static readonly uint[] AccentedCapitals =
    {
        0x00C1, 0x00C0, 0x00C2, 0x00C3, 0x00C9, 0x00CA, 0x00CD,
        0x00D3, 0x00D4, 0x00D5, 0x00DA, 0x00DC, 0x00C7,
    };

    [Test]
    public void TextCharset_HasEveryAccentedLetterOfBrazilianPortuguese_InBothCases()
    {
        var set = new HashSet<uint>(UiWarmup.TextCodePoints);
        foreach (uint upper in AccentedCapitals)
        {
            // In Latin-1 the lowercase letter is the capital + 0x20, which is the
            // relation the block was laid out on; asserted rather than assumed.
            uint lower = upper + 0x20;
            Assert.That(char.ToLowerInvariant((char)upper), Is.EqualTo((char)lower));

            Assert.That(set.Contains(upper), Is.True, $"missing U+{upper:X4} ({(char)upper})");
            Assert.That(set.Contains(lower), Is.True, $"missing U+{lower:X4} ({(char)lower})");
        }
    }

    [Test]
    public void TextCharset_HasAllPrintableAscii_AndNoControlCharacters()
    {
        var set = new HashSet<uint>(UiWarmup.TextCodePoints);
        for (uint c = 0x20; c <= 0x7E; c++)
            Assert.That(set.Contains(c), Is.True, $"missing ASCII U+{c:X4}");

        foreach (uint c in UiWarmup.TextCodePoints)
        {
            Assert.That(c, Is.GreaterThanOrEqualTo(0x20u), $"control character U+{c:X4}");
            Assert.That(c >= 0x7F && c < 0xA0, Is.False, $"control character U+{c:X4}");
        }
    }

    /// <summary>
    /// The non-ASCII marks the formatters and content actually emit. Each is here
    /// because a specific string draws it; if one is dropped from the set, its
    /// first appearance on screen goes back to rasterising on the tap.
    /// </summary>
    [TestCase(0x00A0u, TestName = "TextCharset_Has_NoBreakSpace_TheTideStrings")]
    [TestCase(0x00B0u, TestName = "TextCharset_Has_DegreeSign_SeaTemperature")]
    [TestCase(0x00B7u, TestName = "TextCharset_Has_MiddleDot_TheSeparator")]
    [TestCase(0x2022u, TestName = "TextCharset_Has_Bullet_ArticleLists")]
    [TestCase(0x2014u, TestName = "TextCharset_Has_EmDash")]
    [TestCase(0x2026u, TestName = "TextCharset_Has_Ellipsis")]
    [TestCase(0x25B2u, TestName = "TextCharset_Has_HighTideMarker")]
    [TestCase(0x25BCu, TestName = "TextCharset_Has_LowTideMarker")]
    public void TextCharset_HasTheSymbolsTheAppDraws(uint codePoint)
    {
        Assert.That(new HashSet<uint>(UiWarmup.TextCodePoints).Contains(codePoint), Is.True,
            $"missing U+{codePoint:X4}");
    }

    /// <summary>
    /// The same check against the formatter constants themselves, so a marker that
    /// is CHANGED (not just one that is removed from the set) is caught too.
    /// </summary>
    [Test]
    public void TextCharset_CoversTheFormatterMarkers()
    {
        var set = new HashSet<uint>(UiWarmup.TextCodePoints);
        foreach (string marker in new[]
                 {
                     ConditionsFormatter.HighTideMarker,
                     ConditionsFormatter.LowTideMarker,
                     ArticleFormatter.BulletMarker,
                 })
        {
            var ordered = new List<uint>();
            UiWarmup.AppendCodePoints(marker, ordered, new HashSet<uint>());
            Assert.That(ordered, Is.Not.Empty, "a marker with no drawable character");
            foreach (uint codePoint in ordered)
                Assert.That(set.Contains(codePoint), Is.True, $"marker U+{codePoint:X4} is not pre-added");
        }
    }

    [Test]
    public void TextCharset_HasNoDuplicates()
    {
        Assert.That(UiWarmup.TextCodePoints, Is.Unique);
        Assert.That(UiWarmup.TextCodePoints.Count, Is.GreaterThan(95 + 26),
            "printable ASCII plus the 26 accented letters is the floor");
    }

    // ---- The icon set -------------------------------------------------------

    [Test]
    public void IconSet_IsExactlyTheGlyphTablesValues_Deduplicated()
    {
        var expected = new HashSet<uint>();
        foreach (var entry in MdIconGlyphs.Map)
        {
            string glyph = entry.Value;
            Assert.That(string.IsNullOrEmpty(glyph), Is.False, $"icon '{entry.Key}' has no glyph");
            int codePoint = char.ConvertToUtf32(glyph, 0);
            Assert.That(glyph.Length, Is.EqualTo(char.ConvertFromUtf32(codePoint).Length),
                $"icon '{entry.Key}' maps to more than one code point");
            expected.Add((uint)codePoint);
        }

        Assert.That(UiWarmup.IconCodePoints, Is.Unique);
        Assert.That(new HashSet<uint>(UiWarmup.IconCodePoints).SetEquals(expected), Is.True,
            "the icon warm-up set drifted from MdIconGlyphs.Map");
        // Two names may share a glyph, so the set can be SHORTER than the table —
        // never longer.
        Assert.That(UiWarmup.IconCodePoints.Count, Is.LessThanOrEqualTo(MdIconGlyphs.Map.Count));
        Assert.That(UiWarmup.IconCodePoints, Is.Not.Empty);
    }

    // ---- AppendCodePoints ---------------------------------------------------

    [Test]
    public void AppendCodePoints_KeepsFirstAppearanceOrder_AndDedupesAcrossCalls()
    {
        var ordered = new List<uint>();
        var seen = new HashSet<uint>();

        UiWarmup.AppendCodePoints("Baia", ordered, seen);
        UiWarmup.AppendCodePoints("aBc", ordered, seen);

        Assert.That(ordered, Is.EqualTo(new uint[] { 'B', 'a', 'i', 'c' }));
    }

    [Test]
    public void AppendCodePoints_JoinsASurrogatePairIntoOneCodePoint()
    {
        // U+1F988 — outside the BMP, so two chars in a C# string. Passed on as two
        // "characters" it would be two glyphs no font has.
        string shark = char.ConvertFromUtf32(0x1F988);
        Assert.That(shark.Length, Is.EqualTo(2), "precondition: a surrogate pair");

        var ordered = new List<uint>();
        UiWarmup.AppendCodePoints("a" + shark + "b", ordered, new HashSet<uint>());

        Assert.That(ordered, Is.EqualTo(new uint[] { 'a', 0x1F988, 'b' }));
    }

    [Test]
    public void AppendCodePoints_DropsControlCharactersAndLoneSurrogates()
    {
        string lone = new string(new[] { 'x', (char)0xD83E, 'y', (char)0xDD88, 'z' });
        var ordered = new List<uint>();

        UiWarmup.AppendCodePoints("a\n\tb\r" + (char)0x7F + (char)0x85 + lone, ordered, new HashSet<uint>());

        Assert.That(ordered, Is.EqualTo(new uint[] { 'a', 'b', 'x', 'y', 'z' }));
    }

    [Test]
    public void AppendCodePoints_KeepsTheNoBreakSpace()
    {
        // The first code point after the C1 block, and one the tide strings use.
        var ordered = new List<uint>();
        UiWarmup.AppendCodePoints(((char)0x00A0).ToString(), ordered, new HashSet<uint>());
        Assert.That(ordered, Is.EqualTo(new uint[] { 0x00A0 }));
    }

    [Test]
    public void AppendCodePoints_IgnoresNullAndEmptyInput()
    {
        var ordered = new List<uint>();
        var seen = new HashSet<uint>();

        UiWarmup.AppendCodePoints((string)null, ordered, seen);
        UiWarmup.AppendCodePoints("", ordered, seen);
        UiWarmup.AppendCodePoints((IReadOnlyList<uint>)null, ordered, seen);
        Assert.DoesNotThrow(() => UiWarmup.AppendCodePoints("abc", null, seen));
        Assert.DoesNotThrow(() => UiWarmup.AppendCodePoints("abc", ordered, null));

        Assert.That(ordered, Is.Empty);
    }

    [Test]
    public void AppendCodePoints_FromASet_AddsOnlyWhatIsNew()
    {
        var ordered = new List<uint>();
        var seen = new HashSet<uint>();
        UiWarmup.AppendCodePoints("ab", ordered, seen);

        UiWarmup.AppendCodePoints(new uint[] { 'b', 'c', 'a', 'd', 'c' }, ordered, seen);

        Assert.That(ordered, Is.EqualTo(new uint[] { 'a', 'b', 'c', 'd' }));
    }

    // ---- Chunking -----------------------------------------------------------

    [TestCase(1)]
    [TestCase(3)]
    [TestCase(UiWarmup.GlyphChunkSize)]
    [TestCase(1000)]
    public void Chunk_CoversEveryCodePointExactlyOnce_InOrder(int chunkSize)
    {
        IReadOnlyList<uint> source = UiWarmup.TextCodePoints;

        List<uint[]> chunks = UiWarmup.Chunk(source, chunkSize);

        Assert.That(chunks.SelectMany(c => c).ToArray(), Is.EqualTo(source.ToArray()),
            "flattened, the chunks are the input: nothing dropped, repeated or reordered");
        foreach (uint[] chunk in chunks)
        {
            Assert.That(chunk.Length, Is.GreaterThan(0), "no empty chunk — it would be a wasted call");
            Assert.That(chunk.Length, Is.LessThanOrEqualTo(chunkSize));
        }
        // Only the last chunk may be short.
        for (int i = 0; i < chunks.Count - 1; i++)
            Assert.That(chunks[i].Length, Is.EqualTo(chunkSize));
    }

    [Test]
    public void Chunk_OfNothing_IsNoChunks()
    {
        Assert.That(UiWarmup.Chunk(null, 8), Is.Empty);
        Assert.That(UiWarmup.Chunk(new uint[0], 8), Is.Empty);
    }

    [Test]
    public void Chunk_WithANonsenseSize_StillCoversEverything()
    {
        var source = new uint[] { 1, 2, 3 };

        Assert.That(UiWarmup.Chunk(source, 0).SelectMany(c => c).ToArray(), Is.EqualTo(source));
        Assert.That(UiWarmup.Chunk(source, -5).SelectMany(c => c).ToArray(), Is.EqualTo(source));
    }

    [Test]
    public void GlyphChunkSize_IsSmallEnoughToBeABudgetGranule()
    {
        // The frame budget is only checked between chunks, so the chunk IS the
        // overshoot. This is a tripwire for someone "optimising" it to 64.
        Assert.That(UiWarmup.GlyphChunkSize, Is.InRange(1, 16));
    }

    // ---- Photo paths --------------------------------------------------------

    sealed class FakeBeaches : IBeachCatalog
    {
        public List<BeachInfo> List = new List<BeachInfo>();
        public IReadOnlyList<BeachInfo> Beaches => List;
    }

    sealed class FakeSpecies : ISpeciesCatalog
    {
        public List<SpeciesInfo> List = new List<SpeciesInfo>();
        public IReadOnlyList<SpeciesInfo> Species => List;
        public SpeciesInfo Find(string key) => List.FirstOrDefault(s => s != null && s.Key == key);
    }

    sealed class FakeArticles : IArticleCatalog
    {
        public List<ArticleSummary> List = new List<ArticleSummary>();
        public IReadOnlyList<ArticleSummary> All() => List;
        public Article Find(string id) => null;
        public bool IsAvailable => true;
        public IReadOnlyList<ArticleMediaEntry> Media => Array.Empty<ArticleMediaEntry>();
    }

    /// <summary>A catalog whose list is null — what a failed load could hand back.</summary>
    sealed class NullListBeaches : IBeachCatalog
    {
        public IReadOnlyList<BeachInfo> Beaches => null;
    }

    [Test]
    public void PhotoPaths_PrefixBeachesAndSpecies_AndLeaveArticleCoversAsAuthored()
    {
        var beaches = new FakeBeaches();
        beaches.List.Add(new BeachInfo { Name = "Praia do Sancho", ImageName = "praia_do_sancho" });
        var species = new FakeSpecies();
        species.List.Add(new SpeciesInfo { Key = "lemon_shark", ImageName = "lemon_shark" });
        var articles = new FakeArticles();
        articles.List.Add(new ArticleSummary { Id = "a", HeroImage = "Articles/cover" });

        var paths = UiWarmup.CollectPhotoPaths(beaches, species, articles);

        // The exact strings AppUiHost.LoadBeachSprite / LoadSpeciesSprite /
        // LoadArticleSprite hand to Resources.Load — the warm-up only helps if it
        // loads the very same path.
        Assert.That(paths, Is.EqualTo(new[]
        {
            "Beaches/praia_do_sancho",
            "Animals/lemon_shark",
            "Articles/cover",
        }));
    }

    [Test]
    public void PhotoPaths_AreDeduplicated_AcrossAndWithinTheCatalogs()
    {
        var beaches = new FakeBeaches();
        beaches.List.Add(new BeachInfo { Name = "A", ImageName = "praia_do_sancho" });
        beaches.List.Add(new BeachInfo { Name = "B", ImageName = "praia_do_sancho" }); // two beaches, one photo
        beaches.List.Add(new BeachInfo { Name = "C", ImageName = "baia_dos_porcos" });
        var species = new FakeSpecies();
        species.List.Add(new SpeciesInfo { Key = "tiger_shark", ImageName = "tiger_shark" });
        var articles = new FakeArticles();
        // Every shipped cover is one of these: a photo the first two groups list.
        articles.List.Add(new ArticleSummary { Id = "a", HeroImage = "Beaches/praia_do_sancho" });
        articles.List.Add(new ArticleSummary { Id = "b", HeroImage = "Animals/tiger_shark" });
        articles.List.Add(new ArticleSummary { Id = "c", HeroImage = "Articles/own_cover" });

        var paths = UiWarmup.CollectPhotoPaths(beaches, species, articles);

        Assert.That(paths, Is.Unique);
        Assert.That(paths, Is.EqualTo(new[]
        {
            "Beaches/praia_do_sancho",
            "Beaches/baia_dos_porcos",
            "Animals/tiger_shark",
            "Articles/own_cover",
        }));
    }

    [Test]
    public void PhotoPaths_SkipNullEntriesAndBlankNames()
    {
        var beaches = new FakeBeaches();
        beaches.List.Add(null);
        beaches.List.Add(new BeachInfo { Name = "No photo" });
        beaches.List.Add(new BeachInfo { Name = "Empty", ImageName = "" });
        beaches.List.Add(new BeachInfo { Name = "Blank", ImageName = "   " });
        beaches.List.Add(new BeachInfo { Name = "Real", ImageName = "sueste_beach" });
        var species = new FakeSpecies();
        species.List.Add(null);
        species.List.Add(new SpeciesInfo { Key = "no_photo" });
        var articles = new FakeArticles();
        articles.List.Add(null);
        articles.List.Add(new ArticleSummary { Id = "no-hero" }); // one shipped article has none

        var paths = UiWarmup.CollectPhotoPaths(beaches, species, articles);

        Assert.That(paths, Is.EqualTo(new[] { "Beaches/sueste_beach" }));
    }

    [Test]
    public void PhotoPaths_TolerateMissingCatalogs()
    {
        Assert.That(UiWarmup.CollectPhotoPaths(null, null, null), Is.Empty);
        Assert.That(UiWarmup.CollectPhotoPaths(new NullListBeaches(), new FakeSpecies(), null), Is.Empty);

        var species = new FakeSpecies();
        species.List.Add(new SpeciesInfo { Key = "hammerhead", ImageName = "hammerhead" });
        Assert.That(UiWarmup.CollectPhotoPaths(null, species, null), Is.EqualTo(new[] { "Animals/hammerhead" }));
    }

    /// <summary>
    /// The real catalogs, end to end: every path the warm-up would request loads
    /// as a Sprite. A path that does not is not an error at runtime (it is skipped
    /// silently) — which is exactly why it needs a test: a typo'd cover would
    /// otherwise just quietly stop being pre-loaded.
    /// </summary>
    [Test]
    public void PhotoPaths_FromTheShippedCatalogs_AllLoadAsSprites()
    {
        var paths = UiWarmup.CollectPhotoPaths(
            new UiServiceAdapters.BeachCatalogAdapter(),
            new UiServiceAdapters.SpeciesCatalogAdapter(),
            new UiServiceAdapters.ArticleCatalogAdapter());

        Assert.That(paths, Is.Not.Empty);
        Assert.That(paths, Is.Unique);
        foreach (string path in paths)
        {
            Assert.That(UnityEngine.Resources.Load<UnityEngine.Sprite>(path), Is.Not.Null,
                $"Resources/{path} is missing or is not imported as a Sprite");
        }
    }
}
