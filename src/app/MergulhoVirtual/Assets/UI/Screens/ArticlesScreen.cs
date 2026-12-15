using System;
using System.Collections.Generic;
using MergulhoVirtual.DesignSystem;
using MergulhoVirtual.UI.Navigation;
using UnityEngine;
using UnityEngine.UIElements;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// Conteúdo educativo — the index of educational articles, grouped by category.
    /// Pushed as <see cref="AppRoutes.Conteudos"/> from the Início "Conteúdo
    /// educativo" card and dismissed with the header's back button.
    ///
    /// <para><b>⚠ THERE IS NO FIGMA FRAME FOR THIS SCREEN.</b> V2's frame inventory
    /// has no educational-content surface at all — the feature postdates the
    /// prototype — so every number and every ordering decision below is
    /// <b>designed, not transcribed</b>, and wants a designer's review. It was
    /// designed under the same rules <see cref="EspecieScreen"/> was: reuse the
    /// idioms Início and Praia detalhe already established (16dp side gutters, white
    /// outlined cards on the off-white page, <c>title-medium</c> section headings,
    /// muted <c>label-small</c> credits), invent no new visual pattern, and invent no
    /// copy — every string comes from <see cref="ArticlesViewModel"/>.</para>
    ///
    /// <para><b>The back button is an <see cref="MdIconButton"/>, not a hero.</b>
    /// <see cref="PraiaDetalheScreen"/> and <see cref="EspecieScreen"/> get theirs
    /// from <see cref="MvHeroHeader"/>, which is right for a page that opens on a
    /// photo; an index has no cover image, and a hero with no image is a 240–340dp
    /// empty box. So this reuses the same control and the same glyph constant
    /// (<see cref="MvHeroHeader.DefaultBackIconName"/>) in an ordinary header row —
    /// the affordance is identical, the 240dp of empty photo is not.</para>
    ///
    /// <para><b>Category order is the ViewModel's, not this screen's.</b>
    /// <see cref="ArticlesViewModel.Groups"/> arrives in first-appearance order over
    /// the author's <c>order</c> field, so the screen walks it and never sorts:
    /// sorting here would take the author's one ordering lever away and hand it to
    /// the Portuguese alphabet.</para>
    ///
    /// <para><b>The state view draws no button, deliberately.</b>
    /// <c>articles.json</c> ships inside the APK, so neither "nothing authored yet"
    /// nor "the file is missing" is retryable and
    /// <see cref="ArticlesViewModel.StateActionLabel"/> is always null. The screen
    /// binds it anyway rather than hard-coding the absence, so the day a retry
    /// becomes real it appears without a change here.</para>
    ///
    /// <para><b>The download card is this screen's one live surface.</b> The article
    /// text ships in the build but its photos and videos are fetched after install,
    /// and only when the user asks; the card above the list is where they ask, and
    /// where the download reports on itself (<see cref="IArticleMedia"/>). It is
    /// updated <b>in place</b> — the card, and each downloadable cover, are repainted
    /// from <see cref="IArticleMedia.Changed"/> without touching the article list —
    /// and it is the reason this screen has a timer at all: the job queue raises no
    /// event for bytes arriving or for a retry, so while a download is queued AND this
    /// screen is the one showing, it polls about once a second
    /// (<see cref="MediaPollMs"/>). Not otherwise, and never after
    /// <see cref="OnExit"/>, which also hands the decoded covers back
    /// (<see cref="IArticleMedia.ReleaseImages"/>): the router keeps this screen
    /// alive, so textures it did not release would stay allocated behind every other
    /// screen for the rest of the session.</para>
    /// </summary>
    public sealed class ArticlesScreen : VisualElement, IAppScreen
    {
        /// <summary>
        /// The index's own leading glyph, shared with the Início entry card
        /// (<c>HomeViewModel.LearnFeature</c>) so the tile the user taps and the page
        /// it opens carry the same mark.
        /// </summary>
        public const string HeaderIconName = "menu_book";

        /// <summary>Material Symbols name on the reading-time meta row.</summary>
        public const string ReadingTimeIconName = "schedule";

        /// <summary>
        /// How often the download is re-read while it is queued and this screen is
        /// showing, ms. Once a second: the progress line is whole megabytes, so
        /// anything faster repaints the same string, and anything much slower makes a
        /// working download look stalled.
        /// </summary>
        internal const long MediaPollMs = 1000;

        /// <summary>Set on the download card while the queue is held by the
        /// connection, so USS can mute the glyph. The value lives in the sheet.</summary>
        internal const string DownloadWaitingClass = "mv-conteudos__download--waiting";

        /// <summary>Set on the download card after a download was given up on.</summary>
        internal const string DownloadFailedClass = "mv-conteudos__download--failed";

        readonly ArticlesViewModel vm;
        readonly Func<string, Sprite> loadArticleSprite;
        readonly IArticleMedia media;

        readonly VisualElement content;
        readonly ScrollView scroll;
        readonly VisualElement body;
        readonly Label titleLabel;
        readonly Label subtitleLabel;
        readonly Label countLabel;
        readonly VisualElement groups;
        readonly MvStateView state;

        readonly VisualElement downloadCard;
        readonly MdIcon downloadIcon;
        readonly Label downloadTitle;
        readonly Label downloadBody;
        readonly VisualElement downloadProgress;
        readonly MdLinearProgress downloadBar;
        readonly Label downloadProgressLabel;
        readonly MdButton downloadButton;
        readonly VisualElement downloadDone;
        readonly MdIcon downloadDoneIcon;
        readonly Label downloadDoneLabel;

        /// <summary>
        /// One downloadable cover currently in the tree. Kept so a cover can go from
        /// placeholder to photo when its file lands WITHOUT rebuilding the cards —
        /// rebuilt with them, on every <see cref="RenderGroups"/>.
        /// </summary>
        sealed class CoverSlot
        {
            public string MediaId;
            public Image Image;
            public VisualElement Placeholder;
            public MdIcon PlaceholderIcon;
            /// <summary>Null when the cover needs no credit.</summary>
            public Label Credit;
        }

        readonly List<CoverSlot> covers = new List<CoverSlot>();

        IVisualElementScheduledItem mediaTick;
        bool pollingMedia;
        bool subscribed;

        /// <summary>
        /// A card was tapped, with the tapped article's <b>id</b> (the stable
        /// kebab-case front-matter key — a key, never a label).
        ///
        /// <para>A payload event rather than a bare <see cref="AppRoutes.Conteudo"/>
        /// key, for exactly the reason <see cref="PraiaDetalheScreen.SpeciesRequested"/>
        /// is one: a route alone cannot say <i>which</i> article to open. The screen
        /// still knows nothing about navigation — it raises the key and the host sets
        /// the reader's ViewModel before pushing.</para>
        /// </summary>
        public event Action<string> ArticleRequested;

        /// <summary>The header's back button was tapped — pop the back stack.</summary>
        public event Action BackRequested;

        /// <param name="articleMedia">The downloadable photos and videos. Optional:
        /// with none wired there is no download card, and an article whose cover is a
        /// downloadable photo draws a text-only card.</param>
        public ArticlesScreen(
            ArticlesViewModel viewModel,
            Func<string, Sprite> articleSpriteLoader = null,
            IArticleMedia articleMedia = null)
        {
            vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            loadArticleSprite = articleSpriteLoader;
            media = articleMedia;

            AddToClassList("mv-conteudos");
            pickingMode = PickingMode.Ignore;

            content = new VisualElement();
            content.AddToClassList("mv-conteudos__content");
            Add(content);

            scroll = new AppScrollView();
            scroll.AddToClassList("mv-conteudos__scroll");
            content.Add(scroll);

            body = new VisualElement();
            body.AddToClassList("mv-conteudos__body");
            scroll.Add(body);

            body.Add(BuildHeader(out titleLabel, out subtitleLabel, out countLabel));

            downloadCard = BuildDownloadCard(
                out downloadIcon, out downloadTitle, out downloadBody, out downloadProgress,
                out downloadBar, out downloadProgressLabel, out downloadButton);
            body.Add(downloadCard);
            downloadDone = BuildDownloadDone(out downloadDoneIcon, out downloadDoneLabel);
            body.Add(downloadDone);

            groups = new VisualElement { pickingMode = PickingMode.Ignore };
            groups.AddToClassList("mv-conteudos__groups");
            body.Add(groups);

            state = new MvStateView();
            state.AddToClassList("mv-conteudos__state");
            state.style.display = DisplayStyle.None;
            body.Add(state);

            RegisterCallback<DetachFromPanelEvent>(_ => Unsubscribe());

            // First paint without subscribing: OnEnter owns the subscription, but the
            // screen must never render an empty page if it is shown before its first
            // OnEnter. Same contract as HomeScreen.
            Render();
        }

        // ---- IAppScreen -----------------------------------------------------

        public string Key => AppRoutes.Conteudos;

        public VisualElement Root => this;

        public void OnEnter()
        {
            // Before subscribing: the bytes may have moved while this screen was
            // hidden, and the Render() below paints whatever this finds.
            media?.Refresh();
            if (!subscribed)
            {
                vm.Changed += Render;
                if (media != null) media.Changed += OnMediaChanged;
                subscribed = true;
            }
            Render();
            scroll.scrollOffset = Vector2.zero;
        }

        public void OnExit() => Unsubscribe();

        /// <summary>
        /// Safe-area insets in panel units. There is no full-bleed hero here, so the
        /// TOP inset is padding on the opaque content container — the page surface
        /// still paints under the status bar while the header clears it. Bottom goes
        /// on the transparent root, which is the navigation bar's reservation.
        /// </summary>
        public void SetEdgeInsets(float top, float left, float right, float bottom)
        {
            content.style.paddingTop = top;
            content.style.paddingLeft = left;
            content.style.paddingRight = right;
            style.paddingBottom = bottom;
        }

        /// <summary>
        /// Leaving. Order matters in the media half: the covers let go of their
        /// textures and the subscription is dropped BEFORE the textures are
        /// destroyed, so nothing is left pointing at a destroyed texture and the
        /// release's own <see cref="IArticleMedia.Changed"/> cannot make this screen
        /// ask for them all over again.
        /// </summary>
        void Unsubscribe()
        {
            StopMediaTick();
            if (!subscribed) return;
            vm.Changed -= Render;
            subscribed = false;
            if (media == null) return;
            media.Changed -= OnMediaChanged;
            foreach (var cover in covers) cover.Image.image = null;
            media.ReleaseImages();
        }

        // ---- Downloadable media ---------------------------------------------

        /// <summary>
        /// A file landed, a photo finished decoding, or the poll found the numbers
        /// moved. Repaints the card and the covers where they stand — never the
        /// list.
        /// </summary>
        void OnMediaChanged()
        {
            RenderDownload();
            RenderCovers();
        }

        /// <summary>The card's button, and the EditMode suite's way in (a
        /// <c>Clickable</c> needs a panel). Fire-and-forget: see
        /// <see cref="IArticleMedia.DownloadAll"/>.</summary>
        internal void RequestDownload() => media?.DownloadAll();

        /// <summary>One poll. The schedule calls it; a test calls it directly,
        /// because a scheduled item only runs on a panel.</summary>
        internal void PollMedia() => media?.Refresh();

        /// <summary>Whether the once-a-second poll is running — true only while this
        /// screen is entered and a download is queued.</summary>
        internal bool IsPollingMedia => pollingMedia;

        void UpdateMediaTick()
        {
            bool wanted = subscribed && media != null && media.Status.IsActive;
            if (!wanted)
            {
                StopMediaTick();
                return;
            }
            if (pollingMedia) return;
            pollingMedia = true;
            if (mediaTick == null) mediaTick = schedule.Execute(PollMedia).Every(MediaPollMs);
            else mediaTick.Resume();
        }

        void StopMediaTick()
        {
            pollingMedia = false;
            mediaTick?.Pause();
        }

        /// <summary>
        /// The card: glyph + headline + supporting line + the button when there is
        /// something a tap can do, then — only while a download is queued — the bar
        /// and its "x de y" across the card's full width. Built once; <see cref="RenderDownload"/> fills it.
        /// </summary>
        VisualElement BuildDownloadCard(
            out MdIcon icon, out Label title, out Label bodyText, out VisualElement progress,
            out MdLinearProgress bar, out Label progressLabel, out MdButton button)
        {
            var card = new VisualElement { pickingMode = PickingMode.Ignore };
            card.AddToClassList("mv-conteudos__download");
            card.style.display = DisplayStyle.None;

            var head = new VisualElement { pickingMode = PickingMode.Ignore };
            head.AddToClassList("mv-conteudos__download-head");

            icon = new MdIcon();
            icon.AddToClassList("mv-conteudos__download-icon");
            head.Add(icon);

            var text = new VisualElement { pickingMode = PickingMode.Ignore };
            text.AddToClassList("mv-conteudos__download-text");

            title = new Label { pickingMode = PickingMode.Ignore };
            title.AddToClassList("md-typescale-title-small");
            title.AddToClassList("mv-conteudos__download-title");
            text.Add(title);

            bodyText = new Label { pickingMode = PickingMode.Ignore };
            bodyText.AddToClassList("md-typescale-body-medium");
            bodyText.AddToClassList("mv-conteudos__download-body");
            text.Add(bodyText);

            // In the text column, not under the glyph: the button acts on the words
            // above it, and on their left edge it reads as part of them.
            button = new MdButton { Variant = MdButtonVariant.Filled };
            button.AddToClassList("mv-conteudos__download-action");
            button.Clicked += RequestDownload;
            text.Add(button);

            head.Add(text);
            card.Add(head);

            progress = new VisualElement { pickingMode = PickingMode.Ignore };
            progress.AddToClassList("mv-conteudos__download-progress");
            bar = new MdLinearProgress();
            progress.Add(bar);
            progressLabel = new Label { pickingMode = PickingMode.Ignore };
            progressLabel.AddToClassList("md-typescale-label-medium");
            progressLabel.AddToClassList("mv-conteudos__download-progress-label");
            progress.Add(progressLabel);
            card.Add(progress);

            return card;
        }

        /// <summary>
        /// What replaces the card once everything is on the phone: one muted line.
        /// A finished download is not news the reader needs a card for every time
        /// they open the list — but saying nothing would leave them unable to tell
        /// "downloaded" from "there was never anything to download".
        /// </summary>
        VisualElement BuildDownloadDone(out MdIcon icon, out Label label)
        {
            var row = new VisualElement { pickingMode = PickingMode.Ignore };
            row.AddToClassList("mv-conteudos__download-done");
            row.style.display = DisplayStyle.None;

            icon = new MdIcon();
            icon.AddToClassList("mv-conteudos__download-done-icon");
            row.Add(icon);

            label = new Label { pickingMode = PickingMode.Ignore };
            label.AddToClassList("md-typescale-label-medium");
            label.AddToClassList("mv-conteudos__download-done-label");
            row.Add(label);

            return row;
        }

        /// <summary>
        /// Paints the download surface from the service's snapshot. Every string is
        /// <see cref="ArticleFormatter"/>'s; every piece hides when its string is
        /// null, which is how the states differ — no button while a download is
        /// queued (there is nothing to press), no bar when none is.
        /// </summary>
        void RenderDownload()
        {
            var status = media != null ? media.Status : default;
            // Nothing to download, no service, or the list itself is a state view
            // (an unreadable catalog has no media to speak of): draw nothing.
            bool show = media != null && status.HasMedia && !vm.ShowStateView;
            bool complete = status.State == ArticleMediaState.Complete;

            downloadCard.style.display = show && !complete ? DisplayStyle.Flex : DisplayStyle.None;
            downloadDone.style.display = show && complete ? DisplayStyle.Flex : DisplayStyle.None;
            UpdateMediaTick();
            if (!show) return;

            string icon = ArticleFormatter.DownloadIcon(status.State);
            string title = ArticleFormatter.DownloadTitle(status.State) ?? "";

            if (complete)
            {
                downloadDoneIcon.Icon = icon;
                downloadDoneLabel.text = title;
                return;
            }

            downloadIcon.Icon = icon;
            downloadTitle.text = title;
            downloadCard.EnableInClassList(
                DownloadWaitingClass, status.State == ArticleMediaState.WaitingForNetwork);
            downloadCard.EnableInClassList(
                DownloadFailedClass, status.State == ArticleMediaState.Incomplete);

            string bodyText = ArticleFormatter.DownloadBody(status);
            downloadBody.text = bodyText ?? "";
            downloadBody.style.display = bodyText != null ? DisplayStyle.Flex : DisplayStyle.None;

            string progressText = ArticleFormatter.DownloadProgressText(status);
            downloadProgress.style.display = progressText != null ? DisplayStyle.Flex : DisplayStyle.None;
            downloadProgressLabel.text = progressText ?? "";
            downloadBar.Value = status.Fraction;

            string action = ArticleFormatter.DownloadActionLabel(status);
            downloadButton.Text = action ?? "";
            downloadButton.style.display = action != null ? DisplayStyle.Flex : DisplayStyle.None;
        }

        /// <summary>
        /// Each downloadable cover: the photo when it is decoded, the icon
        /// placeholder when the file is not on the phone, and the bare media well in
        /// the beat between a file landing and its decode finishing. The credit
        /// follows the PHOTO — it belongs to an image the reader can see.
        ///
        /// <para>Textures are only asked for while the screen is entered: asking is
        /// what starts a decode, and the constructor's first paint runs at app start
        /// for a screen the user may never open.</para>
        /// </summary>
        void RenderCovers()
        {
            if (media == null || covers.Count == 0) return;
            string icon = ArticleFormatter.MediaPlaceholderIcon(media.Status.State);
            foreach (var cover in covers)
            {
                Texture2D texture = subscribed ? media.Image(cover.MediaId) : null;
                bool photo = texture != null;
                cover.Image.image = texture;
                cover.Image.style.display = photo ? DisplayStyle.Flex : DisplayStyle.None;

                bool missing = !photo && !media.IsAvailable(cover.MediaId);
                cover.Placeholder.style.display = missing ? DisplayStyle.Flex : DisplayStyle.None;
                cover.PlaceholderIcon.Icon = icon;

                if (cover.Credit != null)
                    cover.Credit.style.display = photo ? DisplayStyle.Flex : DisplayStyle.None;
            }
        }

        // ---- Header ---------------------------------------------------------

        /// <summary>
        /// Back button on its own row, then the glyph + headline, the subtitle and the
        /// count. The back button gets a row of its own rather than sharing one with
        /// the title: at 360dp a 48dp control plus a 24px headline leaves the headline
        /// under 260dp, which wraps "Conteúdo educativo" beside the arrow and reads as
        /// a cramped app bar rather than a page opening.
        /// </summary>
        VisualElement BuildHeader(out Label title, out Label subtitle, out Label count)
        {
            var header = new VisualElement { pickingMode = PickingMode.Ignore };
            header.AddToClassList("mv-conteudos__header");

            var navRow = new VisualElement { pickingMode = PickingMode.Ignore };
            navRow.AddToClassList("mv-conteudos__nav-row");
            // Same control and same glyph constant MvHeroHeader uses for its floating
            // back button, so the two cannot drift into two different arrows.
            var back = new MdIconButton { Icon = MvHeroHeader.DefaultBackIconName };
            back.AddToClassList("mv-conteudos__back");
            back.Clicked += () => BackRequested?.Invoke();
            navRow.Add(back);
            header.Add(navRow);

            var titleRow = new VisualElement { pickingMode = PickingMode.Ignore };
            titleRow.AddToClassList("mv-conteudos__title-row");

            var icon = new MdIcon { Icon = HeaderIconName };
            icon.AddToClassList("mv-conteudos__title-icon");
            titleRow.Add(icon);

            title = new Label(vm.TitleText) { pickingMode = PickingMode.Ignore };
            title.AddToClassList("md-typescale-title-large-increased");
            title.AddToClassList("mv-conteudos__title");
            titleRow.Add(title);
            header.Add(titleRow);

            subtitle = new Label(vm.SubtitleText) { pickingMode = PickingMode.Ignore };
            subtitle.AddToClassList("md-typescale-body-large");
            subtitle.AddToClassList("mv-conteudos__subtitle");
            header.Add(subtitle);

            count = new Label { pickingMode = PickingMode.Ignore };
            count.AddToClassList("md-typescale-label-medium");
            count.AddToClassList("mv-conteudos__count");
            header.Add(count);

            return header;
        }

        // ---- Cards ----------------------------------------------------------

        /// <summary>
        /// One index row: a 16:9 cover, the headline, the teaser, the reading estimate
        /// and — wherever the cover is shown — its credit. <b>The whole card is the tap
        /// target</b>, which is both the biggest possible one and what a list of
        /// articles behaves like everywhere else; there is no separate "ler" button to
        /// aim at.
        ///
        /// <para>Every block below the cover is gated on the card's own <c>Has*</c>
        /// flag, the same discipline Praia detalhe uses: a teaser-less or estimate-less
        /// article simply has fewer lines, never an empty one.</para>
        /// </summary>
        VisualElement BuildCard(ArticleCardView card)
        {
            var root = new MdCard { Variant = MdCardVariant.Outlined, focusable = true };
            root.AddToClassList("mv-conteudos__card");

            // A DOWNLOADABLE cover always gets its 16:9 box: the photo when it is on
            // the phone, an icon placeholder when it is not. That is the one deliberate
            // exception to the "no sprite, no box" rule just below — an absent download
            // is a state the reader can change, not a missing asset, and a card that
            // grew a photo the moment the download finished would reflow the whole
            // list under them. The placeholder is NOT its own tap target: the whole
            // card opens the article, and the download has its card at the top of this
            // very screen.
            CoverSlot slot = null;
            if (card.HasHeroMedia && media != null)
            {
                slot = BuildMediaCover(card.HeroMedia);
                root.Add(slot.Image.parent);
            }

            // A BUNDLED cover is only built when there is a sprite to put in it. A path
            // that does not resolve (a hero the build script named but never installed)
            // is therefore a TEXT-ONLY card, not an empty grey 16:9 box — and one of the
            // four shipped articles has no hero at all, so text-only is a normal row
            // rather than a degraded one.
            var sprite = slot == null && card.HasHeroImage ? loadArticleSprite?.Invoke(card.HeroImage) : null;
            if (sprite != null)
            {
                var media = new VisualElement { pickingMode = PickingMode.Ignore };
                media.AddToClassList("mv-conteudos__card-media");
                var image = new Image
                {
                    pickingMode = PickingMode.Ignore,
                    scaleMode = ScaleMode.ScaleAndCrop,
                    sprite = sprite,
                };
                image.AddToClassList("mv-conteudos__card-image");
                media.Add(image);
                root.Add(media);
            }

            var text = new VisualElement { pickingMode = PickingMode.Ignore };
            text.AddToClassList("mv-conteudos__card-body");

            var title = new Label(card.TitleText ?? "") { pickingMode = PickingMode.Ignore };
            title.AddToClassList("md-typescale-title-small-increased");
            title.AddToClassList("mv-conteudos__card-title");
            text.Add(title);

            if (card.HasSummary)
            {
                var summary = new Label(card.SummaryText) { pickingMode = PickingMode.Ignore };
                summary.AddToClassList("md-typescale-body-medium");
                summary.AddToClassList("mv-conteudos__card-summary");
                text.Add(summary);
            }

            if (card.HasReadingTime)
            {
                var meta = new VisualElement { pickingMode = PickingMode.Ignore };
                meta.AddToClassList("mv-conteudos__card-meta");

                var clock = new MdIcon { Icon = ReadingTimeIconName };
                clock.AddToClassList("mv-conteudos__card-meta-icon");
                meta.Add(clock);

                // ReadingTimeText, not MetaText: the category is already the heading
                // directly above this card, so MetaText would print it twice.
                var metaLabel = new Label(card.ReadingTimeText) { pickingMode = PickingMode.Ignore };
                metaLabel.AddToClassList("md-typescale-label-small");
                metaLabel.AddToClassList("mv-conteudos__card-meta-label");
                meta.Add(metaLabel);

                text.Add(meta);
            }

            // A credit is a LICENCE CONDITION wherever the photo it belongs to is
            // shown, so it rides with the cover and is dropped with it — and it is
            // never dimmed with opacity (see the USS).
            if ((sprite != null || slot != null) && card.HasHeroCredit)
            {
                var credit = new Label(card.HeroCreditText) { pickingMode = PickingMode.Ignore };
                credit.AddToClassList("md-typescale-label-small");
                credit.AddToClassList("mv-conteudos__card-credit");
                text.Add(credit);
                // A downloadable cover's credit shows only while its PHOTO does —
                // RenderCovers toggles it; hidden until then.
                if (slot != null)
                {
                    slot.Credit = credit;
                    credit.style.display = DisplayStyle.None;
                }
            }

            root.Add(text);

            // Last child so the press tint covers the whole card; MdCard already
            // carries `overflow: hidden`, so it follows the rounded corners.
            var stateLayer = new VisualElement { pickingMode = PickingMode.Ignore };
            stateLayer.AddToClassList("md-state-layer");
            root.Add(stateLayer);

            string id = card.Id;
            root.AddManipulator(new Clickable(() => RaiseArticleRequested(id)));
            return root;
        }

        /// <summary>
        /// The 16:9 well of a downloadable cover, holding both of its faces — the
        /// photo and the icon placeholder — so <see cref="RenderCovers"/> only ever
        /// flips which one shows.
        /// </summary>
        CoverSlot BuildMediaCover(string mediaId)
        {
            var well = new VisualElement { pickingMode = PickingMode.Ignore };
            well.AddToClassList("mv-conteudos__card-media");

            var image = new Image { pickingMode = PickingMode.Ignore, scaleMode = ScaleMode.ScaleAndCrop };
            image.AddToClassList("mv-conteudos__card-image");
            image.style.display = DisplayStyle.None;
            well.Add(image);

            var placeholder = new VisualElement { pickingMode = PickingMode.Ignore };
            placeholder.AddToClassList("mv-conteudos__card-placeholder");
            placeholder.style.display = DisplayStyle.None;
            var icon = new MdIcon();
            icon.AddToClassList("mv-conteudos__card-placeholder-icon");
            placeholder.Add(icon);
            well.Add(placeholder);

            var slot = new CoverSlot
            {
                MediaId = mediaId,
                Image = image,
                Placeholder = placeholder,
                PlaceholderIcon = icon,
            };
            covers.Add(slot);
            return slot;
        }

        /// <summary>
        /// A card with no id could only come from a catalog entry the loader should
        /// have skipped; raising nothing is then correct, and the host would have
        /// refused to navigate anyway.
        ///
        /// <para>Internal rather than private so the EditMode suite can pin the entry
        /// point: a <c>Clickable</c> needs a panel and a synthetic pointer event, which
        /// EditMode has neither of — the same convention every other screen suite here
        /// follows.</para>
        /// </summary>
        internal void RaiseArticleRequested(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            ArticleRequested?.Invoke(id);
        }

        // ---- Rendering ------------------------------------------------------

        void Render()
        {
            countLabel.text = vm.HasCountText ? vm.CountText : "";
            countLabel.style.display = vm.HasCountText ? DisplayStyle.Flex : DisplayStyle.None;

            bool showState = vm.ShowStateView;
            groups.style.display = showState ? DisplayStyle.None : DisplayStyle.Flex;
            state.style.display = showState ? DisplayStyle.Flex : DisplayStyle.None;

            RenderDownload();

            if (showState)
            {
                groups.Clear();
                covers.Clear();
                // Empty is not a failure — it is content work nobody has done yet — and
                // the two must not read the same. `menu_book` replaces MvStateView's
                // neutral `list` default for the empty case so the page still names what
                // is missing.
                //
                // The glyph is set EXPLICITLY in both branches, not left to the variant:
                // MvStateView.Icon latches `_iconOverridden`, so setting it once would
                // pin `menu_book` over a later Error variant's own glyph. Writing both
                // sides means the two states cannot get stuck wearing each other's mark.
                state.Variant = vm.IsUnavailable ? MvStateViewVariant.Error : MvStateViewVariant.Empty;
                state.Icon = vm.IsUnavailable
                    ? MvStateView.DefaultIconNames[(int)MvStateViewVariant.Error]
                    : HeaderIconName;
                state.Title = vm.StateTitleText;
                state.Body = vm.StateBodyText;
                // Always null today, and binding it rather than assuming so is what
                // makes a future retry appear with no change here.
                state.ActionText = vm.HasStateAction ? vm.StateActionLabel : "";
                return;
            }

            RenderGroups();
        }

        /// <summary>
        /// Groups and cards are rebuilt rather than re-bound: the list changes only
        /// when the catalog is reloaded (an editor-only event), and rebuilding keeps
        /// the per-card click closures and their ids in one place — the same call
        /// <see cref="PraiaDetalheScreen"/> makes about its species chips.
        /// </summary>
        void RenderGroups()
        {
            groups.Clear();
            covers.Clear();
            var sections = vm.Groups;
            for (int i = 0; i < sections.Count; i++)
            {
                var section = sections[i];
                if (section == null) continue;

                var group = new VisualElement { pickingMode = PickingMode.Ignore };
                group.AddToClassList("mv-conteudos__group");
                if (i > 0) group.AddToClassList("mv-conteudos__group--gutter"); // USS has no `gap`.

                // A blank category is a content bug, and the cards still render under
                // no heading rather than disappearing — see ArticleFormatter.CategoryHeading.
                if (section.HasHeading)
                {
                    var heading = new Label(section.HeadingText) { pickingMode = PickingMode.Ignore };
                    heading.AddToClassList("md-typescale-title-medium");
                    heading.AddToClassList("mv-conteudos__group-heading");
                    group.Add(heading);
                }

                var rows = section.Articles;
                for (int j = 0; j < rows.Count; j++)
                {
                    if (rows[j] == null) continue;
                    var card = BuildCard(rows[j]);
                    if (j > 0) card.AddToClassList("mv-conteudos__card--gutter"); // USS has no `gap`.
                    group.Add(card);
                }

                groups.Add(group);
            }

            RenderCovers();
        }
    }
}
