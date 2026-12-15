using System;
using System.Collections.Generic;
using System.Linq;
using MergulhoVirtual.DesignSystem;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// The downloadable half of the two article screens — the index's download card
    /// and covers, the reader's placeholders — against a fake
    /// <see cref="IArticleMedia"/>.
    ///
    /// <para>Four structural rules, none of which a screenshot can show:</para>
    /// <list type="number">
    /// <item><b>A file arriving repaints in place.</b> The placeholder becomes the
    /// photo on the SAME elements; nothing is rebuilt. On the reader that is the
    /// difference between a photo appearing and the clip the reader is watching
    /// being stopped by it.</item>
    /// <item><b>Caption and credit follow the photo</b>, not the placeholder — a
    /// credit names the author of an image the reader can see.</item>
    /// <item><b>The poll runs only while the screen is entered AND a download is
    /// queued</b>, and the photos are handed back on the way out. The router keeps
    /// both screens alive, so either mistake lasts the rest of the session.</item>
    /// <item><b>Nothing is decoded for a screen nobody opened.</b> The constructor
    /// paints once at app start; asking for a texture is what starts a decode.</item>
    /// </list>
    ///
    /// <para>Taps are direct calls to the internal entry points, the same convention
    /// as every other screen suite here: a <c>Clickable</c> needs a panel.</para>
    /// </summary>
    public class ArticleMediaScreenTests
    {
        const long Mb = 1024L * 1024L;
        const string StreamUrl = "https://storage.googleapis.com/conteudos-educacionais/videos/clipe.mp4";

        // ---- Fakes -----------------------------------------------------------

        sealed class FakeMedia : IArticleMedia
        {
            public ArticleMediaStatus Current;
            public readonly HashSet<string> OnPhone = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> Paths = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly Dictionary<string, Texture2D> Textures =
                new Dictionary<string, Texture2D>(StringComparer.Ordinal);
            public readonly List<string> ImageRequests = new List<string>();
            public int DownloadAllCalls;
            public int RefreshCalls;
            public int ReleaseCalls;

            public event Action Changed;

            public int Subscribers => Changed?.GetInvocationList().Length ?? 0;
            public void Raise() => Changed?.Invoke();

            public ArticleMediaStatus Status => Current;
            public bool IsAvailable(string id) => id != null && OnPhone.Contains(id);
            public string LocalPath(string id) =>
                IsAvailable(id) && Paths.TryGetValue(id, out var path) ? path : null;

            public Texture2D Image(string id)
            {
                ImageRequests.Add(id);
                return IsAvailable(id) && Textures.TryGetValue(id, out var texture) ? texture : null;
            }

            public void DownloadAll() => DownloadAllCalls++;
            public void Refresh() => RefreshCalls++;
            public void ReleaseImages() => ReleaseCalls++;

            public void Set(ArticleMediaState state, long doneBytes = 0, long totalBytes = 120 * Mb) =>
                Current = new ArticleMediaStatus(state, 4, state == ArticleMediaState.Complete ? 0 : 2,
                    totalBytes, doneBytes);
        }

        sealed class FakeCatalog : IArticleCatalog
        {
            public readonly List<Article> Items = new List<Article>();

            public IReadOnlyList<ArticleSummary> All() => Items.Select(a => a.ToSummary()).ToList();

            public Article Find(string id)
            {
                foreach (var item in Items) if (item.Id == id) return item;
                return null;
            }

            public bool IsAvailable => true;
            public IReadOnlyList<ArticleMediaEntry> Media => Array.Empty<ArticleMediaEntry>();
        }

        sealed class FakePlayback : IVideoPlayback
        {
            public int StopCount;
            public int PauseCount;
            public readonly List<string> Played = new List<string>();

            public bool IsAvailable => true;
            public string Url { get; private set; }
            public VideoPlaybackState State { get; private set; } = VideoPlaybackState.Idle;
            public Texture Texture => null;
            public double PositionSeconds => 0d;
            public double DurationSeconds => 0d;

            public event Action Changed;

            public void Play(string url)
            {
                if (string.IsNullOrWhiteSpace(url)) return;
                Played.Add(url);
                Url = url;
                State = VideoPlaybackState.Playing;
                Changed?.Invoke();
            }

            public void Pause()
            {
                PauseCount++;
                if (State != VideoPlaybackState.Playing) return;
                State = VideoPlaybackState.Paused;
                Changed?.Invoke();
            }

            public void Stop()
            {
                StopCount++;
                Url = null;
                State = VideoPlaybackState.Idle;
                Changed?.Invoke();
            }

            public void Seek(double seconds) { }
        }

        // ---- Harness ---------------------------------------------------------

        FakeCatalog catalog;
        FakeMedia media;
        FakePlayback playback;
        ArticlesViewModel indexVm;
        ArticleViewModel readerVm;
        readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();

        [SetUp]
        public void SetUp()
        {
            catalog = new FakeCatalog();
            media = new FakeMedia();
            media.Set(ArticleMediaState.NotStarted);
            playback = new FakePlayback();
        }

        [TearDown]
        public void TearDown()
        {
            indexVm?.Dispose();
            readerVm?.Dispose();
            indexVm = null;
            readerVm = null;
            foreach (var o in owned)
            {
                if (o != null) UnityEngine.Object.DestroyImmediate(o);
            }
            owned.Clear();
        }

        Texture2D NewTexture()
        {
            var texture = new Texture2D(1, 1);
            owned.Add(texture);
            return texture;
        }

        /// <summary>Puts a photo "on the phone", decoded.</summary>
        Texture2D Downloaded(string id)
        {
            var texture = NewTexture();
            media.OnPhone.Add(id);
            media.Textures[id] = texture;
            return texture;
        }

        static ArticleBlock Paragraph(string text) =>
            new ArticleBlock { Kind = ArticleBlockKind.Paragraph, Text = text };

        static ArticleBlock Photo(string mediaId, string caption = null, string credit = null) =>
            new ArticleBlock { Kind = ArticleBlockKind.Image, Media = mediaId, Caption = caption, Credit = credit };

        static ArticleBlock Clip(string mediaId = null) =>
            new ArticleBlock { Kind = ArticleBlockKind.Video, Url = StreamUrl, Title = "Clipe", Media = mediaId };

        Article Add(string id, string heroMedia = null, string heroImage = null, string heroCredit = null,
            params ArticleBlock[] blocks)
        {
            var article = new Article
            {
                Id = id,
                Title = "Título de " + id,
                Summary = "Um resumo.",
                Category = "Espécies",
                HeroMedia = heroMedia,
                HeroImage = heroImage,
                HeroCredit = heroCredit,
                Order = 10,
                WordCount = 400,
                Blocks = blocks,
            };
            catalog.Items.Add(article);
            return article;
        }

        ArticlesScreen NewIndex(bool withMedia = true)
        {
            indexVm = new ArticlesViewModel(catalog);
            return new ArticlesScreen(indexVm, _ => null, withMedia ? media : null);
        }

        ArticleScreen NewReader(string openId, bool withMedia = true)
        {
            readerVm = new ArticleViewModel(catalog);
            var screen = new ArticleScreen(readerVm, playback, null, null, _ => null, withMedia ? media : null);
            readerVm.Show(openId);
            return screen;
        }

        static bool Visible(VisualElement e) => e != null && e.style.display.value == DisplayStyle.Flex;

        static string TextOf(VisualElement root, string className) => root.Q<Label>(className: className)?.text;

        // =====================================================================
        // The index: the download card
        // =====================================================================

        [Test]
        public void Index_WithNoMediaServiceThereIsNoDownloadSurface()
        {
            Add("a");

            var screen = NewIndex(withMedia: false);
            screen.OnEnter();

            Assert.That(Visible(screen.Q(className: "mv-conteudos__download")), Is.False);
            Assert.That(Visible(screen.Q(className: "mv-conteudos__download-done")), Is.False);
            Assert.That(screen.IsPollingMedia, Is.False);
            Assert.DoesNotThrow(() => screen.RequestDownload());
            Assert.DoesNotThrow(() => screen.OnExit());
        }

        [Test]
        public void Index_ALibraryWithNothingToDownloadDrawsNoCard()
        {
            Add("a");
            media.Set(ArticleMediaState.NothingToDownload, 0, 0);

            var screen = NewIndex();
            screen.OnEnter();

            Assert.That(Visible(screen.Q(className: "mv-conteudos__download")), Is.False,
                "hidden entirely — not an empty card, not a zero-byte button");
            Assert.That(Visible(screen.Q(className: "mv-conteudos__download-done")), Is.False);
        }

        [Test]
        public void Index_NotDownloaded_TheCardOffersTheDownloadWithItsSize()
        {
            Add("a");
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            var card = screen.Q(className: "mv-conteudos__download");
            Assert.That(Visible(card), Is.True);
            Assert.That(TextOf(card, "mv-conteudos__download-title"), Is.EqualTo("Fotos e vídeos"));
            Assert.That(TextOf(card, "mv-conteudos__download-body"),
                Is.EqualTo("Baixe para ver as fotos e assistir aos vídeos mesmo sem internet."));
            var button = card.Q<MdButton>(className: "mv-conteudos__download-action");
            Assert.That(Visible(button), Is.True);
            Assert.That(button.Text, Is.EqualTo("Baixar (120 MB)"));
            Assert.That(card.Q<MdIcon>(className: "mv-conteudos__download-icon").Icon, Is.EqualTo("download"));
            Assert.That(Visible(card.Q(className: "mv-conteudos__download-progress")), Is.False,
                "no bar before anything was asked for");
            Assert.That(Visible(screen.Q(className: "mv-conteudos__download-done")), Is.False);
            Assert.That(screen.IsPollingMedia, Is.False, "nothing is queued, so nothing can change by itself");
        }

        [Test]
        public void Index_Downloading_TheCardShowsTheBarAndXOfY_AndNoButton()
        {
            Add("a");
            media.Set(ArticleMediaState.Downloading, 30 * Mb, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            var card = screen.Q(className: "mv-conteudos__download");
            Assert.That(TextOf(card, "mv-conteudos__download-title"), Is.EqualTo("Baixando fotos e vídeos"));
            Assert.That(Visible(card.Q(className: "mv-conteudos__download-progress")), Is.True);
            Assert.That(TextOf(card, "mv-conteudos__download-progress-label"), Is.EqualTo("30 MB de 120 MB"));
            var bar = card.Q<MdLinearProgress>();
            Assert.That(bar.Indeterminate, Is.False, "a known size is a determinate bar");
            Assert.That(bar.Value, Is.EqualTo(0.25f).Within(0.0001f));
            Assert.That(Visible(card.Q<MdButton>(className: "mv-conteudos__download-action")), Is.False,
                "there is nothing to press while it runs");
            Assert.That(Visible(card.Q(className: "mv-conteudos__download-body")), Is.False);
        }

        [Test]
        public void Index_WaitingForNetwork_TheCardSaysSoAndOffersNoButton()
        {
            Add("a");
            media.Set(ArticleMediaState.WaitingForNetwork, 30 * Mb, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            var card = screen.Q(className: "mv-conteudos__download");
            Assert.That(TextOf(card, "mv-conteudos__download-title"), Is.EqualTo("Aguardando conexão"));
            Assert.That(TextOf(card, "mv-conteudos__download-body"),
                Is.EqualTo("O download continua sozinho quando a internet voltar."));
            Assert.That(card.Q<MdIcon>(className: "mv-conteudos__download-icon").Icon, Is.EqualTo("wifi_off"));
            Assert.That(card.ClassListContains(ArticlesScreen.DownloadWaitingClass), Is.True);
            Assert.That(Visible(card.Q(className: "mv-conteudos__download-progress")), Is.True,
                "what is already here still counts");
            Assert.That(Visible(card.Q<MdButton>(className: "mv-conteudos__download-action")), Is.False,
                "it resumes by itself — a button here would do nothing");
        }

        [Test]
        public void Index_Incomplete_TheCardOffersARetry()
        {
            Add("a");
            media.Set(ArticleMediaState.Incomplete, 108 * Mb, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            var card = screen.Q(className: "mv-conteudos__download");
            Assert.That(TextOf(card, "mv-conteudos__download-title"), Is.EqualTo("Download incompleto"));
            Assert.That(TextOf(card, "mv-conteudos__download-body"),
                Is.EqualTo("Alguns arquivos não foram baixados. Faltam 12 MB."));
            var button = card.Q<MdButton>(className: "mv-conteudos__download-action");
            Assert.That(Visible(button), Is.True);
            Assert.That(button.Text, Is.EqualTo("Tentar de novo"));
            Assert.That(card.ClassListContains(ArticlesScreen.DownloadFailedClass), Is.True);
            Assert.That(card.ClassListContains(ArticlesScreen.DownloadWaitingClass), Is.False);
            Assert.That(Visible(card.Q(className: "mv-conteudos__download-progress")), Is.False);
        }

        [Test]
        public void Index_Complete_TheCardGivesWayToAQuietLine()
        {
            Add("a");
            media.Set(ArticleMediaState.Complete, 120 * Mb, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            Assert.That(Visible(screen.Q(className: "mv-conteudos__download")), Is.False,
                "a finished download is not a card every time the list opens");
            var done = screen.Q(className: "mv-conteudos__download-done");
            Assert.That(Visible(done), Is.True);
            Assert.That(TextOf(done, "mv-conteudos__download-done-label"), Is.EqualTo("Fotos e vídeos baixados"));
            Assert.That(done.Q<MdIcon>().Icon, Is.EqualTo("check_circle"));
        }

        [Test]
        public void Index_TheButtonStartsTheOneDownload()
        {
            Add("a");
            var screen = NewIndex();
            screen.OnEnter();

            screen.RequestDownload();

            Assert.That(media.DownloadAllCalls, Is.EqualTo(1));
        }

        [Test]
        public void Index_TheCardIsNotDrawnOverAnEmptyLibrary()
        {
            // No articles at all: the page is a state view.
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            Assert.That(Visible(screen.Q(className: "mv-conteudos__download")), Is.False);
        }

        /// <summary>
        /// The card changes state without the list being rebuilt: the cards are the
        /// same elements before and after.
        /// </summary>
        [Test]
        public void Index_AStateChangeRepaintsTheCardInPlace()
        {
            Add("a");
            Add("b");
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);
            var screen = NewIndex();
            screen.OnEnter();
            var cardsBefore = screen.Query<VisualElement>(className: "mv-conteudos__card").ToList();

            media.Set(ArticleMediaState.Downloading, 60 * Mb, 120 * Mb);
            media.Raise();

            Assert.That(TextOf(screen, "mv-conteudos__download-progress-label"), Is.EqualTo("60 MB de 120 MB"));
            var cardsAfter = screen.Query<VisualElement>(className: "mv-conteudos__card").ToList();
            Assert.That(cardsAfter, Is.EqualTo(cardsBefore), "the article list was not rebuilt");
        }

        // ---- The index: polling and lifetime ---------------------------------

        [Test]
        public void Index_PollsOnlyWhileEnteredAndADownloadIsQueued()
        {
            Add("a");
            media.Set(ArticleMediaState.Downloading, 30 * Mb, 120 * Mb);
            var screen = NewIndex();

            Assert.That(screen.IsPollingMedia, Is.False,
                "constructed at app start, never shown: a timer here would run for the whole session");

            screen.OnEnter();
            Assert.That(screen.IsPollingMedia, Is.True);

            media.Set(ArticleMediaState.Complete, 120 * Mb, 120 * Mb);
            media.Raise();
            Assert.That(screen.IsPollingMedia, Is.False, "nothing queued, nothing to poll");

            media.Set(ArticleMediaState.WaitingForNetwork, 30 * Mb, 120 * Mb);
            media.Raise();
            Assert.That(screen.IsPollingMedia, Is.True, "held by the connection is still queued");

            screen.OnExit();
            Assert.That(screen.IsPollingMedia, Is.False);
        }

        [Test]
        public void Index_APollAsksTheServiceToReRead()
        {
            Add("a");
            var screen = NewIndex();
            screen.OnEnter();
            int before = media.RefreshCalls;

            screen.PollMedia();

            Assert.That(media.RefreshCalls, Is.EqualTo(before + 1));
        }

        [Test]
        public void Index_EnteringRefreshesAndLeavingUnsubscribesAndReleasesThePhotos()
        {
            Add("a", heroMedia: "capa.jpg");
            var screen = NewIndex();
            Assert.That(media.Subscribers, Is.EqualTo(0), "the constructor paints once without subscribing");

            screen.OnEnter();
            Assert.That(media.RefreshCalls, Is.EqualTo(1), "the bytes may have moved while it was hidden");
            Assert.That(media.Subscribers, Is.EqualTo(1));

            screen.OnExit();
            Assert.That(media.Subscribers, Is.EqualTo(0));
            Assert.That(media.ReleaseCalls, Is.EqualTo(1),
                "the router keeps this screen alive: textures it does not hand back stay allocated");

            screen.OnExit();
            Assert.That(media.ReleaseCalls, Is.EqualTo(1), "idempotent");
        }

        // ---- The index: covers ----------------------------------------------

        [Test]
        public void Index_ADownloadableCoverThatIsNotOnThePhoneIsAnIconPlaceholder()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor / CC BY 4.0");
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            var well = screen.Q(className: "mv-conteudos__card-media");
            Assert.That(well, Is.Not.Null, "the cover keeps its box — the card does not reflow when the photo lands");
            var placeholder = well.Q(className: "mv-conteudos__card-placeholder");
            Assert.That(Visible(placeholder), Is.True);
            Assert.That(placeholder.Q<MdIcon>().Icon, Is.EqualTo("image"));
            Assert.That(Visible(well.Q<Image>(className: "mv-conteudos__card-image")), Is.False);
            Assert.That(placeholder.pickingMode, Is.EqualTo(PickingMode.Ignore),
                "not its own tap target: the whole card opens the article");
            Assert.That(Visible(screen.Q<Label>(className: "mv-conteudos__card-credit")), Is.False,
                "a credit belongs to a photo the reader can see");
        }

        [Test]
        public void Index_ADownloadedCoverIsThePhotoWithItsCredit()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor / CC BY 4.0");
            var texture = Downloaded("capa.jpg");
            media.Set(ArticleMediaState.Complete, 120 * Mb, 120 * Mb);

            var screen = NewIndex();
            screen.OnEnter();

            var image = screen.Q<Image>(className: "mv-conteudos__card-image");
            Assert.That(Visible(image), Is.True);
            Assert.That(image.image, Is.SameAs(texture));
            Assert.That(Visible(screen.Q(className: "mv-conteudos__card-placeholder")), Is.False);
            var credit = screen.Q<Label>(className: "mv-conteudos__card-credit");
            Assert.That(Visible(credit), Is.True);
            Assert.That(credit.text, Is.EqualTo("Foto: Autor / CC BY 4.0"));
        }

        [Test]
        public void Index_ACoverGoesFromPlaceholderToPhotoInPlaceWhenItsFileLands()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor / CC BY 4.0");
            media.Set(ArticleMediaState.Downloading, 0, 120 * Mb);
            var screen = NewIndex();
            screen.OnEnter();
            var card = screen.Q(className: "mv-conteudos__card");
            var image = screen.Q<Image>(className: "mv-conteudos__card-image");
            Assert.That(screen.Q(className: "mv-conteudos__card-placeholder").Q<MdIcon>().Icon,
                Is.EqualTo("download"), "busy while the download is under way");

            var texture = Downloaded("capa.jpg");
            media.Raise();

            Assert.That(screen.Q(className: "mv-conteudos__card"), Is.SameAs(card), "the card was not rebuilt");
            Assert.That(image.image, Is.SameAs(texture));
            Assert.That(Visible(image), Is.True);
            Assert.That(Visible(screen.Q(className: "mv-conteudos__card-placeholder")), Is.False);
            Assert.That(Visible(screen.Q<Label>(className: "mv-conteudos__card-credit")), Is.True);
        }

        /// <summary>The file is on the phone but its decode has not finished: neither
        /// face shows — not a "tap to download" for something already downloaded.</summary>
        [Test]
        public void Index_ACoverThatIsStillDecodingShowsTheBareWell()
        {
            Add("a", heroMedia: "capa.jpg");
            media.OnPhone.Add("capa.jpg"); // no texture yet

            var screen = NewIndex();
            screen.OnEnter();

            Assert.That(Visible(screen.Q<Image>(className: "mv-conteudos__card-image")), Is.False);
            Assert.That(Visible(screen.Q(className: "mv-conteudos__card-placeholder")), Is.False);
        }

        [Test]
        public void Index_NoTextureIsRequestedUntilTheScreenIsEntered()
        {
            Add("a", heroMedia: "capa.jpg");
            Downloaded("capa.jpg");

            var screen = NewIndex();

            Assert.That(media.ImageRequests, Is.Empty,
                "asking starts a decode, and this constructor runs at app start for a screen that may never open");

            screen.OnEnter();

            Assert.That(media.ImageRequests, Does.Contain("capa.jpg"));
        }

        [Test]
        public void Index_LeavingLetsGoOfTheTexturesBeforeTheyAreDestroyed()
        {
            Add("a", heroMedia: "capa.jpg");
            Downloaded("capa.jpg");
            var screen = NewIndex();
            screen.OnEnter();
            var image = screen.Q<Image>(className: "mv-conteudos__card-image");
            Assert.That(image.image, Is.Not.Null);

            screen.OnExit();

            Assert.That(image.image, Is.Null, "nothing in the tree is left pointing at a destroyed texture");
        }

        [Test]
        public void Index_ADownloadableCoverWithNoServiceIsATextOnlyCard()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor");

            var screen = NewIndex(withMedia: false);
            screen.OnEnter();

            Assert.That(screen.Q(className: "mv-conteudos__card"), Is.Not.Null);
            Assert.That(screen.Q(className: "mv-conteudos__card-media"), Is.Null);
            Assert.That(screen.Q<Label>(className: "mv-conteudos__card-credit"), Is.Null);
        }

        // =====================================================================
        // The reader: figures
        // =====================================================================

        static List<VisualElement> FigurePlaceholders(ArticleScreen s) =>
            s.Query<VisualElement>(className: "mv-conteudo__placeholder")
                .Where(e => !e.ClassListContains("mv-conteudo__placeholder--hero")).ToList();

        static VisualElement HeroPlaceholder(ArticleScreen s) => s.Q(className: "mv-conteudo__placeholder--hero");

        [Test]
        public void Reader_AnImageThatIsNotOnThePhoneIsAPlaceholderInTheFiguresBox()
        {
            Add("a", blocks: new[] { Photo("foto.jpg", "Uma legenda", "Foto: Autor / CC BY 4.0") });
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);

            var screen = NewReader("a");
            screen.OnEnter();

            var well = screen.Q(className: "mv-conteudo__figure-media");
            Assert.That(well, Is.Not.Null, "the figure keeps its box");
            var placeholder = FigurePlaceholders(screen).Single();
            Assert.That(placeholder.parent, Is.SameAs(well), "the tile is IN the figure's box");
            Assert.That(Visible(placeholder), Is.True);
            Assert.That(placeholder.Q<MdIcon>().Icon, Is.EqualTo("image"));
            Assert.That(TextOf(placeholder, "mv-conteudo__placeholder-label"), Is.EqualTo("Toque para baixar (120 MB)"));
            Assert.That(Visible(well.Q<Image>(className: "mv-conteudo__figure-image")), Is.False);

            Assert.That(Visible(screen.Q<Label>(className: "mv-conteudo__figure-caption")), Is.False,
                "a caption describes a photo that is not on screen");
            var figure = screen.Q(className: "mv-conteudo__figure");
            Assert.That(Visible(figure.Q<Label>(className: "mv-conteudo__credit")), Is.False,
                "and a credit names the author of one");
        }

        [Test]
        public void Reader_ADownloadedImageIsThePhotoWithItsCaptionAndCredit()
        {
            Add("a", blocks: new[] { Photo("foto.jpg", "Uma legenda", "Foto: Autor / CC BY 4.0") });
            var texture = Downloaded("foto.jpg");
            media.Set(ArticleMediaState.Complete, 120 * Mb, 120 * Mb);

            var screen = NewReader("a");
            screen.OnEnter();

            var image = screen.Q<Image>(className: "mv-conteudo__figure-image");
            Assert.That(Visible(image), Is.True);
            Assert.That(image.image, Is.SameAs(texture));
            Assert.That(Visible(FigurePlaceholders(screen).Single()), Is.False);
            var caption = screen.Q<Label>(className: "mv-conteudo__figure-caption");
            Assert.That(Visible(caption), Is.True);
            Assert.That(caption.text, Is.EqualTo("Uma legenda"));
            var credit = screen.Q(className: "mv-conteudo__figure").Q<Label>(className: "mv-conteudo__credit");
            Assert.That(Visible(credit), Is.True);
            Assert.That(credit.text, Is.EqualTo("Foto: Autor / CC BY 4.0"));
        }

        [Test]
        public void Reader_APlaceholderTapStartsTheOneDownload()
        {
            Add("a", blocks: new[] { Photo("foto.jpg") });
            var screen = NewReader("a");
            screen.OnEnter();

            screen.RequestDownload();

            Assert.That(media.DownloadAllCalls, Is.EqualTo(1));
        }

        [Test]
        public void Reader_PlaceholdersShowTheDownloadWhileItRuns()
        {
            Add("a", blocks: new[] { Photo("foto.jpg") });
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);
            var screen = NewReader("a");
            screen.OnEnter();
            var placeholder = FigurePlaceholders(screen).Single();

            media.Set(ArticleMediaState.Downloading, 30 * Mb, 120 * Mb);
            media.Raise();

            Assert.That(placeholder.Q<MdIcon>().Icon, Is.EqualTo("download"));
            Assert.That(TextOf(placeholder, "mv-conteudo__placeholder-label"), Is.EqualTo("Baixando… 30 MB de 120 MB"));

            media.Set(ArticleMediaState.WaitingForNetwork, 30 * Mb, 120 * Mb);
            media.Raise();

            Assert.That(placeholder.Q<MdIcon>().Icon, Is.EqualTo("wifi_off"));
            Assert.That(TextOf(placeholder, "mv-conteudo__placeholder-label"), Is.EqualTo("Aguardando conexão"));
        }

        /// <summary>
        /// The reason the swap is in place: a rebuild of the block list would drop the
        /// video card that owns the player, i.e. a photo finishing its download would
        /// stop the clip the reader is watching.
        /// </summary>
        [Test]
        public void Reader_APhotoArrivingSwapsInPlaceAndDoesNotStopAPlayingClip()
        {
            Add("a", blocks: new[]
            {
                Clip(),
                Paragraph("Texto."),
                Photo("foto.jpg", "Uma legenda"),
            });
            media.Set(ArticleMediaState.Downloading, 30 * Mb, 120 * Mb);
            var screen = NewReader("a");
            screen.OnEnter();
            screen.ToggleVideo(0);
            Assert.That(playback.State, Is.EqualTo(VideoPlaybackState.Playing), "precondition: the clip is running");
            int stopsBefore = playback.StopCount;
            var videoCard = screen.Q(className: "mv-conteudo__video-card");
            var blocksBefore = screen.Query<VisualElement>(className: "mv-conteudo__block").ToList();
            var image = screen.Q<Image>(className: "mv-conteudo__figure-image");

            var texture = Downloaded("foto.jpg");
            media.Raise();

            Assert.That(image.image, Is.SameAs(texture), "the SAME element now shows the photo");
            Assert.That(Visible(image), Is.True);
            Assert.That(Visible(FigurePlaceholders(screen).Single()), Is.False);
            Assert.That(Visible(screen.Q<Label>(className: "mv-conteudo__figure-caption")), Is.True,
                "the caption arrives with its photo");

            Assert.That(screen.Q(className: "mv-conteudo__video-card"), Is.SameAs(videoCard));
            Assert.That(screen.Query<VisualElement>(className: "mv-conteudo__block").ToList(), Is.EqualTo(blocksBefore),
                "the block list was not rebuilt");
            Assert.That(playback.StopCount, Is.EqualTo(stopsBefore), "and the clip was not stopped");
            Assert.That(playback.State, Is.EqualTo(VideoPlaybackState.Playing));
        }

        [Test]
        public void Reader_AnImageThatIsStillDecodingShowsTheBareWell()
        {
            Add("a", blocks: new[] { Photo("foto.jpg", "Uma legenda") });
            media.OnPhone.Add("foto.jpg"); // no texture yet

            var screen = NewReader("a");
            screen.OnEnter();

            Assert.That(Visible(screen.Q<Image>(className: "mv-conteudo__figure-image")), Is.False);
            Assert.That(Visible(FigurePlaceholders(screen).Single()), Is.False,
                "no 'tap to download' for a file that is already downloaded");
            Assert.That(Visible(screen.Q<Label>(className: "mv-conteudo__figure-caption")), Is.False);
        }

        [Test]
        public void Reader_ADownloadableImageWithNoServiceDrawsNothing()
        {
            Add("a", blocks: new[] { Paragraph("Texto."), Photo("foto.jpg", "Uma legenda") });

            var screen = NewReader("a", withMedia: false);
            screen.OnEnter();

            Assert.That(screen.Q(className: "mv-conteudo__figure"), Is.Null);
            Assert.That(screen.Query<VisualElement>(className: "mv-conteudo__block").ToList().Count, Is.EqualTo(1));
        }

        // ---- The reader: hero ------------------------------------------------

        [Test]
        public void Reader_ADownloadableHeroThatIsNotOnThePhoneIsAPlaceholderThatKeepsTheBackButton()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor / CC BY 4.0");
            media.Set(ArticleMediaState.NotStarted, 0, 120 * Mb);
            bool back = false;

            var screen = NewReader("a");
            screen.BackRequested += () => back = true;
            screen.OnEnter();

            var hero = screen.Q<MvHeroHeader>();
            Assert.That(Visible(hero), Is.True, "the hero keeps its slot");
            Assert.That(Visible(screen.Q(className: "mv-conteudo__nav-row")), Is.False,
                "so the plain back row is not drawn as well");
            var placeholder = HeroPlaceholder(screen);
            Assert.That(placeholder.parent, Is.SameAs(hero));
            Assert.That(hero.IndexOf(placeholder), Is.EqualTo(0), "behind the hero's controls");
            Assert.That(Visible(placeholder), Is.True);
            Assert.That(TextOf(placeholder, "mv-conteudo__placeholder-label"), Is.EqualTo("Toque para baixar (120 MB)"));

            var backButton = hero.Q<MdIconButton>(className: MvHeroHeader.BackClassName);
            Assert.That(Visible(backButton), Is.True, "never a dead end while the cover is missing");
            Assert.That(Visible(hero.Q<Image>(className: MvHeroHeader.ImageClassName)), Is.False);
            Assert.That(back, Is.False);

            Assert.That(Visible(screen.Q(className: "mv-conteudo__header").Q<Label>(className: "mv-conteudo__credit")),
                Is.False, "no credit for a cover nobody can see");
        }

        [Test]
        public void Reader_ADownloadedHeroIsThePhotoWithItsCredit()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor / CC BY 4.0");
            var texture = Downloaded("capa.jpg");
            media.Set(ArticleMediaState.Complete, 120 * Mb, 120 * Mb);

            var screen = NewReader("a");
            screen.OnEnter();

            var hero = screen.Q<MvHeroHeader>();
            var image = hero.Q<Image>(className: MvHeroHeader.ImageClassName);
            Assert.That(Visible(image), Is.True);
            Assert.That(image.image, Is.SameAs(texture));
            Assert.That(Visible(HeroPlaceholder(screen)), Is.False);
            var credit = screen.Q(className: "mv-conteudo__header").Q<Label>(className: "mv-conteudo__credit");
            Assert.That(Visible(credit), Is.True);
            Assert.That(credit.text, Is.EqualTo("Foto: Autor / CC BY 4.0"));
        }

        [Test]
        public void Reader_TheHeroSwapsInPlaceWhenItsFileLands()
        {
            Add("a", heroMedia: "capa.jpg", heroCredit: "Foto: Autor");
            media.Set(ArticleMediaState.Downloading, 0, 120 * Mb);
            var screen = NewReader("a");
            screen.OnEnter();
            Assert.That(Visible(HeroPlaceholder(screen)), Is.True);

            var texture = Downloaded("capa.jpg");
            media.Raise();

            var image = screen.Q<MvHeroHeader>().Q<Image>(className: MvHeroHeader.ImageClassName);
            Assert.That(image.image, Is.SameAs(texture));
            Assert.That(Visible(HeroPlaceholder(screen)), Is.False);
            Assert.That(Visible(screen.Q(className: "mv-conteudo__header").Q<Label>(className: "mv-conteudo__credit")),
                Is.True);
        }

        [Test]
        public void Reader_AnArticleWithNoCoverStillDrawsThePlainBackRowAndNoPlaceholder()
        {
            Add("a", blocks: new[] { Paragraph("Texto.") });

            var screen = NewReader("a");
            screen.OnEnter();

            Assert.That(Visible(screen.Q<MvHeroHeader>()), Is.False);
            Assert.That(Visible(screen.Q(className: "mv-conteudo__nav-row")), Is.True);
            Assert.That(Visible(HeroPlaceholder(screen)), Is.False);
            Assert.That(media.ImageRequests, Is.Empty);
        }

        // ---- The reader: video URL -------------------------------------------

        [Test]
        public void Reader_AClipNobodyDownloadedStreamsAsItAlwaysDid()
        {
            Add("a", blocks: new[] { Clip("clipe.mp4") });

            var screen = NewReader("a");
            screen.OnEnter();
            screen.ToggleVideo(0);

            Assert.That(playback.Played, Is.EqualTo(new[] { StreamUrl }));
        }

        [Test]
        public void Reader_ADownloadedClipPlaysFromTheLocalFile()
        {
            const string local = "/data/user/0/dev.mergulhovirtual/files/article_media/abc.mp4";
            Add("a", blocks: new[] { Clip("clipe.mp4") });
            media.OnPhone.Add("clipe.mp4");
            media.Paths["clipe.mp4"] = local;

            var screen = NewReader("a");
            screen.OnEnter();
            screen.ToggleVideo(0);

            Assert.That(playback.Played, Is.EqualTo(new[] { local }), "offline playback: the file, not the stream");

            // The card is matched to the player by that same string — a second tap
            // must find it and pause, not start the clip over.
            screen.ToggleVideo(0);

            Assert.That(playback.PauseCount, Is.EqualTo(1));
            Assert.That(playback.Played.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// The URL is resolved when the card is built and not again: the card is
        /// identified to the player by it, so it must not change under a clip.
        /// </summary>
        [Test]
        public void Reader_AClipThatFinishesDownloadingWhileOpenKeepsItsUrlUntilTheNextVisit()
        {
            const string local = "/data/article_media/abc.mp4";
            Add("a", blocks: new[] { Clip("clipe.mp4") });
            var screen = NewReader("a");
            screen.OnEnter();
            screen.ToggleVideo(0);

            media.OnPhone.Add("clipe.mp4");
            media.Paths["clipe.mp4"] = local;
            media.Raise();
            screen.ToggleVideo(0);

            Assert.That(playback.PauseCount, Is.EqualTo(1), "still the same card, still the same clip");
            Assert.That(playback.Played, Is.EqualTo(new[] { StreamUrl }));

            screen.OnExit();
            screen.OnEnter();
            screen.ToggleVideo(0);

            Assert.That(playback.Played.Last(), Is.EqualTo(local), "the next visit plays the file");
        }

        [Test]
        public void Reader_AClipWithNoDownloadableCopyIsUnaffected()
        {
            Add("a", blocks: new[] { Clip() });

            var screen = NewReader("a");
            screen.OnEnter();
            screen.ToggleVideo(0);

            Assert.That(playback.Played, Is.EqualTo(new[] { StreamUrl }));
        }

        // ---- The reader: polling and lifetime --------------------------------

        [Test]
        public void Reader_PollsOnlyWhileEnteredAndADownloadIsQueued()
        {
            Add("a", blocks: new[] { Photo("foto.jpg") });
            media.Set(ArticleMediaState.Downloading, 30 * Mb, 120 * Mb);
            var screen = NewReader("a");

            Assert.That(screen.IsPollingMedia, Is.False);

            screen.OnEnter();
            Assert.That(screen.IsPollingMedia, Is.True);
            int before = media.RefreshCalls;
            screen.PollMedia();
            Assert.That(media.RefreshCalls, Is.EqualTo(before + 1));

            media.Set(ArticleMediaState.Complete, 120 * Mb, 120 * Mb);
            media.Raise();
            Assert.That(screen.IsPollingMedia, Is.False);

            media.Set(ArticleMediaState.Downloading, 30 * Mb, 120 * Mb);
            media.Raise();
            Assert.That(screen.IsPollingMedia, Is.True);

            screen.OnExit();
            Assert.That(screen.IsPollingMedia, Is.False);
        }

        [Test]
        public void Reader_NoTextureIsRequestedUntilTheScreenIsEntered()
        {
            Add("a", heroMedia: "capa.jpg", blocks: new[] { Photo("foto.jpg") });
            Downloaded("capa.jpg");
            Downloaded("foto.jpg");

            var screen = NewReader("a");

            Assert.That(media.ImageRequests, Is.Empty);

            screen.OnEnter();

            Assert.That(media.ImageRequests, Does.Contain("capa.jpg"));
            Assert.That(media.ImageRequests, Does.Contain("foto.jpg"));
        }

        [Test]
        public void Reader_LeavingUnsubscribesLetsGoOfTheTexturesAndReleasesThem()
        {
            Add("a", heroMedia: "capa.jpg", blocks: new[] { Photo("foto.jpg") });
            Downloaded("capa.jpg");
            Downloaded("foto.jpg");
            var screen = NewReader("a");
            screen.OnEnter();
            var figure = screen.Q<Image>(className: "mv-conteudo__figure-image");
            var hero = screen.Q<MvHeroHeader>().Q<Image>(className: MvHeroHeader.ImageClassName);
            Assert.That(figure.image, Is.Not.Null);
            Assert.That(hero.image, Is.Not.Null);
            Assert.That(media.Subscribers, Is.EqualTo(1));

            screen.OnExit();

            Assert.That(media.Subscribers, Is.EqualTo(0));
            Assert.That(media.ReleaseCalls, Is.EqualTo(1));
            Assert.That(figure.image, Is.Null, "nothing in the tree is left pointing at a destroyed texture");
            Assert.That(hero.image, Is.Null);

            screen.OnExit();
            Assert.That(media.ReleaseCalls, Is.EqualTo(1), "idempotent");
        }

        /// <summary>An article opened from another article: the first one's photos
        /// are handed back before the second asks for its own.</summary>
        [Test]
        public void Reader_OpeningAnotherArticleReleasesThePreviousOnesPhotos()
        {
            Add("a", blocks: new[] { Photo("foto-a.jpg") });
            Add("b", blocks: new[] { Photo("foto-b.jpg") });
            Downloaded("foto-a.jpg");
            Downloaded("foto-b.jpg");
            var screen = NewReader("a");
            screen.OnEnter();
            Assert.That(media.ReleaseCalls, Is.EqualTo(0));
            media.ImageRequests.Clear();

            readerVm.Show("b");

            Assert.That(media.ReleaseCalls, Is.EqualTo(1));
            Assert.That(media.ImageRequests, Is.EqualTo(new[] { "foto-b.jpg" }),
                "and nothing re-requested the article that was just left");
        }
    }
}
