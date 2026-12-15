using System;
using System.Collections.Generic;
using System.IO;
using MergulhoVirtual.UI;
using UnityEngine;

namespace MergulhoVirtual.UiShots
{
    /// <summary>Which state of the tester-build problem reporter a shot subject
    /// wants; see <see cref="UiShotFixtures.Diagnostics"/>.</summary>
    public enum DiagnosticsShot
    {
        /// <summary>No recorder — a Play Store build. Nothing is added to the tree.</summary>
        Off,
        /// <summary>The floating button alone.</summary>
        Button,
        /// <summary>The open sheet for a tester whose name is saved: screenshot
        /// taken, a note typed, files waiting.</summary>
        SheetReturning,
        /// <summary>The open sheet on a first run: no saved name (so the field),
        /// no screenshot, uploads suspended.</summary>
        SheetFirstRun,
        /// <summary>Just after "Enviar": the sheet is gone and the confirmation
        /// snackbar is up, raised clear of the navigation bar.</summary>
        Submitted,
    }

    /// <summary>Which state of the articles' downloadable photos and videos a
    /// shot subject wants; see <see cref="UiShotFixtures.ArticleMedia"/>.</summary>
    public enum ArticleMediaShot
    {
        /// <summary>The REAL articles.json on a fresh install: whatever media it
        /// lists, none of it downloaded. What every subject that does not ask for a
        /// state renders — so with a library that lists no media, nothing is drawn.</summary>
        Real,
        /// <summary>The sample library, nothing downloaded, nothing queued.</summary>
        NotStarted,
        /// <summary>The sample library mid-download: one photo has landed, the
        /// rest are still placeholders.</summary>
        Downloading,
        /// <summary>The same point, with the queue held by the connection.</summary>
        WaitingForNetwork,
        /// <summary>Every photo is in; the video was given up on.</summary>
        Incomplete,
        /// <summary>Everything is on the phone.</summary>
        Complete,
    }

    /// <summary>
    /// Deterministic stand-ins for every service the UI layer consumes, so a
    /// screenshot only changes when the UI changes. Nothing here touches GPS,
    /// the network, the backend or <see cref="DateTime.Now"/>.
    ///
    /// <para><b>Why these are mirrored rather than shared with the EditMode tests.</b>
    /// The fakes in <c>Assets/UI/Tests/Editor/BeachesViewModelTests.cs</c> are
    /// private nested classes in <c>MergulhoVirtual.UI.Tests.Editor</c>, an
    /// assembly that is <c>autoReferenced: false</c> and gated on the
    /// <c>UNITY_INCLUDE_TESTS</c> define constraint — so Assembly-CSharp-Editor
    /// cannot reference it, and making it referenceable would mean un-isolating
    /// the test assembly. The shapes are ~40 lines of trivial property bags, and
    /// the two have different jobs: the tests want <i>empty</i> data to assert the
    /// "—" fallbacks, the harness wants <i>plausible</i> data that exercises every
    /// row. Mirroring keeps each free to serve its own purpose.</para>
    ///
    /// <para><b>Adding a service.</b> When a screen's ViewModel starts taking a new
    /// <c>MergulhoVirtual.UI</c> interface, add a fake here and register it in
    /// <see cref="Services"/>; the harness resolves constructor parameters from
    /// that dictionary and skips (with a log line naming the parameter) otherwise.</para>
    /// </summary>
    public static class UiShotFixtures
    {
        /// <summary>
        /// Frozen clock. Picked so every time-relative string has something to say:
        /// conditions fetched 8 min ago, tide rising toward a high later today.
        /// </summary>
        public static readonly DateTime FixedNowUtc =
            new DateTime(2026, 9, 15, 17, 30, 0, DateTimeKind.Utc);

        /// <summary>
        /// Fernando de Noronha is UTC−2 year-round. Applied as a fixed offset (not
        /// <see cref="DateTime.ToLocalTime"/>) so the PNGs are identical on any
        /// machine's timezone.
        /// </summary>
        public static DateTime ToNoronhaLocal(DateTime utc) => utc.AddHours(-2);

        /// <summary>Beach whose detail screen the "…-detail" subjects open.</summary>
        public const string DetailBeachName = "Praia do Sancho";

        /// <summary>
        /// Switches the conditions fixture to "nothing loaded and the fetch failed"
        /// for the duration of one subject, so the error/offline states of §8.7 can
        /// be shot. Set and cleared by the harness around a single capture; the
        /// registry holds one instance per interface, so a per-subject flag is the
        /// cheapest honest way to get two states out of one fake.
        /// </summary>
        public static bool ConditionsUnavailable;

        /// <summary>Makes <see cref="IConnectivity"/> report no link, which is what
        /// picks the offline variant over the generic error.</summary>
        public static bool Offline;

        /// <summary>What <see cref="IArViewMode"/> reports, so the Mergulho HUD's
        /// "Andar livre" chip can be shot in both states. Per-subject, like the
        /// two flags above.</summary>
        public static bool FreeWalk;

        /// <summary>
        /// The tester-build "Reportar problema" layer, per subject. <b>Off for
        /// every subject that does not ask for it</b>, which is what keeps the
        /// rest of <c>.shots/</c> identical to a Play Store build: with
        /// <see cref="DiagnosticsShot.Off"/> the fake reports itself unavailable
        /// and the harness adds nothing to the tree, exactly as AppUiHost does.
        /// </summary>
        public static DiagnosticsShot Diagnostics;

        /// <summary>
        /// The articles' downloadable media, per subject. <see cref="ArticleMediaShot.Real"/>
        /// (the default) is the shipped library as a fresh install sees it; every
        /// other value swaps BOTH the catalog and the media service for the sample
        /// library below, in that state — the shipped corpus has no downloadable
        /// cover or inline photo to draw a placeholder for, and a download in
        /// progress cannot be posed on real files.
        /// </summary>
        public static ArticleMediaShot ArticleMedia;

        /// <summary>The sample article the "conteudo-midia*" subjects open.</summary>
        public const string MediaSampleArticleId = "exemplo-fotos-e-videos";

        /// <summary>What the sample report in the open-sheet shot says. Fixture
        /// only — two lines long so the multi-line field has something to wrap.</summary>
        public const string DiagnosticsSampleNote =
            "O tubarão apareceu em cima da areia e ficou tremendo quando a onda chegou perto.";

        /// <summary>Every fake, keyed by the interface a constructor may ask for.</summary>
        public static readonly IReadOnlyDictionary<Type, object> Services =
            new Dictionary<Type, object>
            {
                [typeof(IBeachCatalog)] = new FixedBeachCatalog(),
                [typeof(IConditionsService)] = new FixedConditions(),
            [typeof(IConnectivity)] = new FixedConnectivity(),
                [typeof(ITideService)] = new FixedTides(),
                [typeof(IBeachOverride)] = new NoopBeachOverride(),
                [typeof(IOnboardingState)] = new FirstRunOnboarding(),
                [typeof(IBeachContent)] = new FileBeachContent(),
                [typeof(ISpeciesCatalog)] = new ResourcesSpeciesCatalog(),
                [typeof(IActiveBeach)] = new FixedActiveBeach(),
                [typeof(ISightingReports)] = new FixedSightingReports(),
                [typeof(IPhotoPicker)] = new FixedPhotoPicker(),
                [typeof(IArSelection)] = new SilentArSelection(),
                [typeof(IArViewMode)] = new FlaggedArViewMode(),
                [typeof(IArAnimalCall)] = new InertArAnimalCall(),
                [typeof(IDiagnostics)] = new FlaggedDiagnostics(),
                [typeof(ISpeciesModelViewer)] = new StandInModelViewer(),
                [typeof(IVideoPlayback)] = new StandInVideoPlayback(),
                [typeof(IArticleCatalog)] = new FileArticleCatalog(),
                [typeof(IArticleMedia)] = new FlaggedArticleMedia(),
            };

        /// <summary>Beach photos really do come from Resources — they are committed assets, so still deterministic.</summary>
        public static Sprite LoadBeachSprite(string imageName) =>
            string.IsNullOrEmpty(imageName) ? null : Resources.Load<Sprite>("Beaches/" + imageName);

        /// <summary>Species photos, same deal — Resources/Animals is committed.</summary>
        public static Sprite LoadSpeciesSprite(string imageName) =>
            string.IsNullOrEmpty(imageName) ? null : Resources.Load<Sprite>("Animals/" + imageName);

        /// <summary>
        /// Article covers and inline figures. <b>No folder prefix</b>, unlike the two
        /// above: an article authors a complete Resources path
        /// ("Beaches/praia_do_sancho", "Animals/tiger_shark"), which is what lets one
        /// article illustrate itself from several folders. Mirrors
        /// <c>AppUiHost.LoadArticleSprite</c> — prefixing would make every figure in
        /// every shot resolve to null and vanish with no warning.
        /// </summary>
        public static Sprite LoadArticleSprite(string resourcePath) =>
            string.IsNullOrEmpty(resourcePath) ? null : Resources.Load<Sprite>(resourcePath);

        // ------------------------------------------------------------------
        // Catalog — the real places.json, read through the production adapter so
        // the cards show real names, teasers and photos. It is a committed file,
        // so this stays deterministic; the hardcoded list is only a fallback for
        // when the adapter or Resources load fails (e.g. mid-refactor).
        // ------------------------------------------------------------------
        sealed class FixedBeachCatalog : IBeachCatalog
        {
            List<BeachInfo> cached;

            public IReadOnlyList<BeachInfo> Beaches
            {
                get
                {
                    if (cached != null) return cached;
                    cached = new List<BeachInfo>();
                    try
                    {
                        foreach (var beach in new global::UiServiceAdapters.BeachCatalogAdapter().Beaches)
                            cached.Add(beach);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[ui-shots] places.json catalog unavailable ({e.Message}); using the fallback list.");
                    }
                    if (cached.Count == 0) cached.AddRange(Fallback);
                    return cached;
                }
            }

            static readonly BeachInfo[] Fallback =
            {
                new BeachInfo { Name = DetailBeachName, ImageName = "praia_do_sancho", Description = "Considerada uma das praias mais bonitas do mundo." },
                new BeachInfo { Name = "Baía dos Porcos", ImageName = "baia_dos_porcos", Description = "Pequena enseada cercada por falésias e recifes." },
                new BeachInfo { Name = "Praia da Cacimba do Padre", ImageName = "praia_da_cacimba_do_padre", Description = "Praia de 700 metros emoldurada pelos Morros Dois Irmãos." },
                new BeachInfo { Name = "Praia do Leão", ImageName = "praia_do_leao", Description = "Principal área de desova de tartarugas da ilha." },
            };
        }

        // ------------------------------------------------------------------
        // Conditions — one plausible snapshot, every field populated so no row
        // renders the "—" fallback.
        // ------------------------------------------------------------------
        sealed class FixedConditions : IConditionsService
        {
            static readonly ConditionsData Snapshot = new ConditionsData
            {
                BeachName = DetailBeachName,
                FetchedAtUtc = FixedNowUtc.AddMinutes(-8),
                WaveHeightM = 1.4f,
                WavePeriodS = 8.6f,
                WaveDirectionDeg = 130f,
                SeaTempC = 27.4f,
                WindSpeedKmh = 22.6f,
                WindDirectionDeg = 105f,
            };

            // Computed, not an initialiser, so the failure subjects can flip the
            // whole registry's answer for the duration of one shot.
            public ConditionsData Current => ConditionsUnavailable ? null : Snapshot;
            public bool LastFetchFailed => ConditionsUnavailable;
            public bool IsFetching => false;
            public void Refresh() { }

#pragma warning disable 67 // Never raised: the fixture is frozen by design.
            public event Action<ConditionsData> Changed;
#pragma warning restore 67
        }

        /// <summary>Connectivity, switched by <see cref="Offline"/>.</summary>
        sealed class FixedConnectivity : IConnectivity
        {
            public bool IsOnline => !Offline;
        }

        // ------------------------------------------------------------------
        // Tides — a synthetic but realistic semidiurnal curve around the DHN
        // "Nível Médio" (LAT datum) so MdSparkline has a real shape to draw.
        // ------------------------------------------------------------------
        sealed class FixedTides : ITideService
        {
            public TideData Current { get; } = BuildTide();

#pragma warning disable 67
            public event Action<TideData> Changed;
#pragma warning restore 67

            static TideData BuildTide()
            {
                // Window starts on the hour containing "now".
                var windowStart = new DateTime(
                    FixedNowUtc.Year, FixedNowUtc.Month, FixedNowUtc.Day, FixedNowUtc.Hour, 0, 0, DateTimeKind.Utc);

                const float mean = 1.28f;      // Nível Médio (the sparkline baseline)
                const float amplitude = 0.92f;
                const double periodH = 12.42;  // M2 semidiurnal
                const double phaseH = 3.2;     // hours from windowStart to the first high

                var heights = new float[24];
                for (int h = 0; h < 24; h++)
                    heights[h] = mean + amplitude * (float)Math.Cos(2.0 * Math.PI * (h - phaseH) / periodH);

                return new TideData
                {
                    Valid = true,
                    CurrentHeightM = heights[0],
                    Rising = true,
                    NextHighAtUtc = windowStart.AddHours(phaseH),          // 20:42Z → 18:42 local
                    NextHighM = mean + amplitude,
                    NextLowAtUtc = windowStart.AddHours(phaseH + periodH / 2),
                    NextLowM = mean - amplitude,
                    Next24hHeights = heights,
                    WindowStartUtc = windowStart,
                };
            }
        }

        sealed class NoopBeachOverride : IBeachOverride
        {
            public void SetOverride(string beachName) { }
            public void ClearOverride() { }
        }

        // ------------------------------------------------------------------
        // Beach editorial content + species catalog — read through the
        // production adapters, i.e. the REAL beaches_content.json and the real
        // AnimalDef assets. Both are committed, so the shots stay deterministic,
        // and — more to the point — they show what the Praias screens actually
        // render today: mostly empty. A fixture full of invented risk levels and
        // tips would make the one thing worth looking at invisible.
        // ------------------------------------------------------------------
        sealed class FileBeachContent : IBeachContent
        {
            readonly global::UiServiceAdapters.BeachContentAdapter inner =
                new global::UiServiceAdapters.BeachContentAdapter();

            public BeachContent ForBeach(string beachName)
            {
                try { return inner.ForBeach(beachName); }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ui-shots] beaches_content.json unavailable ({e.Message}); rendering an empty beach.");
                    return BeachContent.EmptyFor(beachName);
                }
            }

            public bool TryGetContent(string beachName, out BeachContent content)
            {
                content = ForBeach(beachName);
                return !content.IsEmpty;
            }
        }

        /// <summary>
        /// The real AnimalDef assets, with one deliberate exception.
        ///
        /// <para><b>The AR species card's three spec rows are blank on every
        /// shipped asset</b> (Decision D8 — a blank beats an invented fact), so
        /// with the raw catalog the <c>mergulho-card</c> shot would show a card
        /// with a name and nothing else, and the frame it exists to be compared
        /// against would be unreviewable. <see cref="SpecFixtures"/> fills those
        /// three fields for the ONE species Tela 8 itself draws, with the exact
        /// strings the designer put in the frame — sample content from the design,
        /// not marine biology invented here, and it never leaves this file.</para>
        ///
        /// <para>It fills blanks only, so the moment somebody authors the real
        /// values on tiger_shark.asset the shot switches to them; and it names one
        /// species only, so <c>mergulho</c> and every other screen still render the
        /// honest, empty state. The same rule the beach-content fixture follows:
        /// the harness must not hide what the app actually shows today.</para>
        /// </summary>
        sealed class ResourcesSpeciesCatalog : ISpeciesCatalog
        {
            /// <summary>key → (approximate size, diet, behaviour), verbatim from Tela 8 (31:3979).</summary>
            static readonly Dictionary<string, (string Size, string Diet, string Behaviour)> SpecFixtures =
                new Dictionary<string, (string, string, string)>(StringComparer.Ordinal)
                {
                    ["tiger_shark"] = ("3 a 4 metros", "Peixes, tartarugas e moluscos", "Solitário e noturno"),
                };

            readonly global::UiServiceAdapters.SpeciesCatalogAdapter inner =
                new global::UiServiceAdapters.SpeciesCatalogAdapter();

            List<SpeciesInfo> cached;
            Dictionary<string, SpeciesInfo> byKey;

            public IReadOnlyList<SpeciesInfo> Species
            {
                get
                {
                    EnsureLoaded();
                    return cached;
                }
            }

            public SpeciesInfo Find(string key)
            {
                if (string.IsNullOrEmpty(key)) return null;
                EnsureLoaded();
                return byKey.TryGetValue(key, out var info) ? info : null;
            }

            void EnsureLoaded()
            {
                if (cached != null) return;
                cached = new List<SpeciesInfo>();
                byKey = new Dictionary<string, SpeciesInfo>(StringComparer.Ordinal);

                IReadOnlyList<SpeciesInfo> source;
                try { source = inner.Species; }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ui-shots] Resources/Animals unavailable ({e.Message}).");
                    return;
                }

                foreach (var real in source)
                {
                    if (real == null || string.IsNullOrEmpty(real.Key)) continue;
                    // Copied rather than mutated: the adapter's instances are its
                    // own cache, and a shot must not edit them.
                    var info = new SpeciesInfo
                    {
                        Key = real.Key,
                        DisplayName = real.DisplayName,
                        Binomial = real.Binomial,
                        ImageName = real.ImageName,
                        Description = real.Description,
                        ApproximateSize = real.ApproximateSize,
                        Diet = real.Diet,
                        Behaviour = real.Behaviour,
                        // Espécie screen. Copying these is what makes the shot show the
                        // real credits, the real clip list and the real "this species
                        // has a model" flag — i.e. lemon_shark as the only one with a
                        // video section. A field forgotten here silently deletes a
                        // whole block from the PNG with no warning anywhere.
                        PhotoCredit = real.PhotoCredit,
                        ModelCredit = real.ModelCredit,
                        HasModel = real.HasModel,
                        Videos = real.Videos,
                    };
                    if (SpecFixtures.TryGetValue(info.Key, out var sample))
                    {
                        if (!info.HasApproximateSize) info.ApproximateSize = sample.Size;
                        if (!info.HasDiet) info.Diet = sample.Diet;
                        if (!info.HasBehaviour) info.Behaviour = sample.Behaviour;
                    }
                    cached.Add(info);
                    byKey[info.Key] = info;
                }
            }
        }

        /// <summary>
        /// No AR in batchmode: nothing raycasts, so nothing is ever selected. The
        /// <c>mergulho-card</c> subject opens its card by calling
        /// <c>MergulhoViewModel.ShowSpecies</c> directly, which is the same method
        /// a real tap ends up in.
        /// </summary>
        sealed class SilentArSelection : IArSelection
        {
#pragma warning disable 67 // Never raised: there is no AR scene in a screenshot.
            public event Action<string> SpeciesSelected;
#pragma warning restore 67

            public void SetListening(bool listening) { }
        }

        /// <summary>
        /// The AR view mode, switched by <see cref="FreeWalk"/>. There is no AR
        /// camera in batchmode, so this only has to hold the bool the chip paints.
        /// </summary>
        sealed class FlaggedArViewMode : IArViewMode
        {
            public bool FreeWalk => UiShotFixtures.FreeWalk;

            public event Action Changed;

            public void SetFreeWalk(bool value)
            {
                if (UiShotFixtures.FreeWalk == value) return;
                UiShotFixtures.FreeWalk = value;
                Changed?.Invoke();
            }
        }

        /// <summary>
        /// The Mergulho HUD's "Chamar tubarões" chip. Registered so the chip is
        /// DRAWN in every <c>mergulho*</c> shot (a ViewModel given no
        /// <see cref="IArAnimalCall"/> hides it); nothing taps it in a capture
        /// and there are no animals in batchmode, so it has nothing to bring.
        /// </summary>
        sealed class InertArAnimalCall : IArAnimalCall
        {
            public bool CallAnimals() => false;
        }

        // ------------------------------------------------------------------
        // Field diagnostics (tester builds). There is no recorder in batchmode —
        // DiagRecorder refuses to start there — so the tester layer is driven by
        // this stand-in, switched per subject by Diagnostics. It answers
        // BeginReport from inside the call (the real one answers a frame later),
        // which is what lets a single capture pass render the open sheet.
        // ------------------------------------------------------------------
        sealed class FlaggedDiagnostics : IDiagnostics
        {
            static DiagnosticsShot Shot => UiShotFixtures.Diagnostics;

            public bool IsAvailable => Shot != DiagnosticsShot.Off;

            /// <summary>A returning tester has a saved name (the one-line summary);
            /// a first run has none (the field).</summary>
            public string TesterName
            {
                get => Shot == DiagnosticsShot.SheetFirstRun ? "" : "Ana Souza";
                set { }
            }

#pragma warning disable 67 // nothing changes mid-shot
            public event Action Changed;
#pragma warning restore 67

            public bool BeginReport(Action<string> onReady)
            {
                if (!IsAvailable) return false;
                // First run doubles as the "no screenshot" variant.
                onReady(Shot == DiagnosticsShot.SheetFirstRun ? null : "shot-153000-1.jpg.pending");
                return true;
            }

            public void SubmitReport(string note) { }

            public void CancelReport() { }

            /// <summary>Returning: a backlog and a recent good upload — the
            /// longest status line there is, so it is the wrap test. First run:
            /// uploads suspended, the line that points at the share button.</summary>
            public DiagnosticsStatus GetStatus() => Shot == DiagnosticsShot.SheetFirstRun
                ? new DiagnosticsStatus { FilesWaiting = 2, UploadsSuspended = true }
                : new DiagnosticsStatus
                {
                    FilesWaiting = 3,
                    FilesSent = 12,
                    LastUploadOk = true,
                    LastUploadUtc = FixedNowUtc.AddMinutes(-58),
                };

            public void SendNow() { }

            public void ShareArchive(Action<bool, string> done) => done?.Invoke(false, "no recorder in batchmode");
        }

        /// <summary>
        /// "You are here" without a GPS: the Praias landing opens on
        /// <see cref="DetailBeachName"/>. Never raises — the fixture is frozen.
        /// </summary>
        sealed class FixedActiveBeach : IActiveBeach
        {
            public string ActiveBeachKey => DetailBeachName;

#pragma warning disable 67
            public event Action<string> ActiveBeachChanged;
#pragma warning restore 67
        }

        // ------------------------------------------------------------------
        // Sighting reports (Reportar) — a frozen feed, not a queue. Two rows so
        // the shot shows BOTH pill treatments: one report still waiting (the grey
        // "Pendente" of Tela 11/12) and one the backend rejected, which must not
        // look like the first. Submit is never called from a shot — the subjects
        // only fill the form — so it just says yes.
        // ------------------------------------------------------------------
        sealed class FixedSightingReports : ISightingReports
        {
            // 11:32Z = 9:32 local, i.e. Figma's "Hoje, 9:32 · Baía do Sueste"
            // against the frozen clock.
            readonly List<SightingRecord> pending = new List<SightingRecord>
            {
                new SightingRecord
                {
                    Id = "shot-pending-1",
                    SpeciesKey = "lemon_shark",
                    SpeciesLabel = "Tubarão-limão",
                    BeachKey = "Sueste Beach",
                    WhenUtc = FixedNowUtc.AddHours(-5).AddMinutes(-58),
                    State = SightingState.Queued,
                },
            };

            readonly List<SightingRecord> failed = new List<SightingRecord>
            {
                new SightingRecord
                {
                    Id = "shot-failed-1",
                    // No species: the row falls back to ReportFormatter's
                    // "Avistamento", which is a real submission, not a gap.
                    BeachKey = "Praia do Sancho",
                    WhenUtc = FixedNowUtc.AddDays(-1),
                    State = SightingState.Failed,
                    AttemptCount = 3,
                },
            };

            public bool Submit(SightingDraft draft) => true;
            public IReadOnlyList<SightingRecord> ListPending() => pending;
            public IReadOnlyList<SightingRecord> ListFailed() => failed;

            /// <summary>The shots never tap it; a frozen feed has nothing to move.</summary>
            public bool Retry(string id) => false;

#pragma warning disable 67 // Never raised: the fixture is frozen by design.
            public event Action Changed;
#pragma warning restore 67
        }

        /// <summary>
        /// Hands back a committed photo synchronously, so a subject that calls
        /// <c>PickPhoto</c> gets a real thumbnail in the same frame. The file is
        /// Resources/Animals/lemon_shark.jpg — a shark, in the repo, so the shot
        /// stays deterministic and nothing reaches the OS gallery.
        /// </summary>
        sealed class FixedPhotoPicker : IPhotoPicker
        {
            public void PickPhoto(Action<PhotoPickResult> onResult)
            {
                if (onResult == null) return;
                string path = Path.Combine(Application.dataPath, "Resources/Animals/lemon_shark.jpg");
                if (!File.Exists(path))
                {
                    Debug.LogWarning($"[ui-shots] no sample photo at {path}; the picker stays empty.");
                    onResult(PhotoPickResult.Cancelled());
                    return;
                }
                onResult(PhotoPickResult.Picked(path, new FileInfo(path).Length));
            }
        }

        // ------------------------------------------------------------------
        // Educational content — the REAL articles.json, read through the production
        // adapter, for the same reason the beach-content fixture reads the real file:
        // it is a committed generated artefact (so the shots stay deterministic) and
        // it is what the screens actually render today. A fixture full of invented
        // articles would hide both the block types nobody has authored yet and the
        // ones that are there.
        // ------------------------------------------------------------------
        sealed class FileArticleCatalog : IArticleCatalog
        {
            readonly global::UiServiceAdapters.ArticleCatalogAdapter inner =
                new global::UiServiceAdapters.ArticleCatalogAdapter();

            static bool Sample => ArticleMedia != ArticleMediaShot.Real;

            public IReadOnlyList<ArticleMediaEntry> Media
            {
                get
                {
                    if (Sample) return MediaSample.Entries;
                    try { return inner.Media; }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[ui-shots] articles.json unavailable ({e.Message}); no downloadable media.");
                        return Array.Empty<ArticleMediaEntry>();
                    }
                }
            }

            public IReadOnlyList<ArticleSummary> All()
            {
                if (Sample) return MediaSample.Summaries;
                try { return inner.All(); }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ui-shots] articles.json unavailable ({e.Message}); rendering an empty index.");
                    return Array.Empty<ArticleSummary>();
                }
            }

            public Article Find(string id)
            {
                if (Sample) return MediaSample.Find(id);
                try { return inner.Find(id); }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ui-shots] articles.json unavailable ({e.Message}).");
                    return null;
                }
            }

            public bool IsAvailable
            {
                get
                {
                    if (Sample) return true;
                    try { return inner.IsAvailable; }
                    catch { return false; }
                }
            }
        }

        // ------------------------------------------------------------------
        // Downloadable article media — the one place the article shots do NOT
        // render the real file, and only for the subjects that ask.
        //
        // The shipped corpus has (at the time of writing) one downloadable video
        // and no downloadable cover or inline photo, so none of the placeholder
        // states the screens draw exists in it; and "a download is half-way" is not
        // something a committed file can be posed into. So the media subjects swap
        // in a three-article sample library whose text says what it is — it
        // describes the shot, it does not pretend to be about the sea — and a
        // media service frozen in the requested state.
        //
        // Every OTHER subject keeps the real file and a fresh-install service
        // (ArticleMediaShot.Real): nothing downloaded, so the index shows the real
        // "Baixar (…)" card for whatever the real library lists.
        // ------------------------------------------------------------------
        static class MediaSample
        {
            public const string Cover = "capa-exemplo.jpg";
            public const string FigureA = "foto-exemplo-a.jpg";
            public const string FigureB = "foto-exemplo-b.jpg";
            public const string Clip = "video-exemplo.mp4";

            const long Megabyte = 1024L * 1024L;

            public static readonly IReadOnlyList<ArticleMediaEntry> Entries = new[]
            {
                Entry(Cover, ArticleMediaKind.Image, 1900L * 1024L),
                Entry(FigureA, ArticleMediaKind.Image, 2400L * 1024L),
                Entry(FigureB, ArticleMediaKind.Image, 1100L * 1024L),
                Entry(Clip, ArticleMediaKind.Video, 118L * Megabyte),
            };

            /// <summary>The committed photo each sample image "decodes" to. Beach
            /// photos, because they are in the repo and landscape.</summary>
            public static readonly IReadOnlyDictionary<string, string> Photos =
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [Cover] = "Beaches/praia_do_leao",
                    [FigureA] = "Beaches/praia_do_sancho",
                    [FigureB] = "Beaches/baia_dos_porcos",
                };

            static readonly Article[] Articles = Build();

            public static readonly IReadOnlyList<ArticleSummary> Summaries = Summarise();

            public static Article Find(string id)
            {
                foreach (var article in Articles)
                    if (article.Id == id) return article;
                return null;
            }

            static ArticleMediaEntry Entry(string id, ArticleMediaKind kind, long bytes) =>
                new ArticleMediaEntry
                {
                    Id = id,
                    Kind = kind,
                    Url = "https://storage.googleapis.com/conteudos-educacionais/exemplo/" + id,
                    Sha256 = new string('0', 64),
                    Bytes = bytes,
                    Extension = Path.GetExtension(id),
                };

            static ArticleSummary[] Summarise()
            {
                var rows = new ArticleSummary[Articles.Length];
                for (int i = 0; i < Articles.Length; i++) rows[i] = Articles[i].ToSummary();
                return rows;
            }

            static Article[] Build()
            {
                var downloadable = Article.With(
                    new ArticleSummary
                    {
                        Id = MediaSampleArticleId,
                        Title = "Fotos e vídeos baixados depois",
                        Summary = "Artigo de exemplo das capturas: a capa, duas fotos e um vídeo que não vêm no aplicativo.",
                        Category = "Exemplo",
                        HeroMedia = Cover,
                        HeroCredit = "Foto: Autor de exemplo / CC BY-SA 4.0 (acervo de exemplo)",
                        Order = 1,
                        WordCount = 420,
                    },
                    new[]
                    {
                        Paragraph("Este artigo existe apenas nas capturas de tela. O texto vem junto com o " +
                                  "aplicativo; a capa, as fotos e o vídeo abaixo são baixados depois, quando " +
                                  "a pessoa pede."),
                        new ArticleBlock
                        {
                            Kind = ArticleBlockKind.Image,
                            Media = FigureA,
                            Caption = "Legenda de exemplo, que só aparece junto com a foto.",
                            Credit = "Foto: Autor de exemplo / CC BY 4.0 (acervo de exemplo)",
                        },
                        Paragraph("Enquanto a foto não está no telefone, o lugar dela é ocupado por um " +
                                  "marcador que explica o que o toque faz e quanto será baixado."),
                        // No caption and no credit: the placeholder and the photo
                        // must look right with nothing under them, too.
                        new ArticleBlock { Kind = ArticleBlockKind.Image, Media = FigureB },
                        new ArticleBlock { Kind = ArticleBlockKind.Heading, Level = 2, Text = "Vídeo" },
                        Paragraph("O vídeo toca pela internet enquanto não foi baixado, e do arquivo " +
                                  "local depois."),
                        new ArticleBlock
                        {
                            Kind = ArticleBlockKind.Video,
                            Url = "https://storage.googleapis.com/conteudos-educacionais/exemplo/" + Clip,
                            Title = "Vídeo de exemplo",
                            Media = Clip,
                        },
                    });

                var bundled = Article.With(
                    new ArticleSummary
                    {
                        Id = "exemplo-capa-embutida",
                        Title = "Capa que vem no aplicativo",
                        Summary = "Para comparar: esta capa é um arquivo do aplicativo e aparece sempre.",
                        Category = "Exemplo",
                        HeroImage = "Beaches/praia_do_sancho",
                        Order = 2,
                        WordCount = 180,
                    },
                    new[] { Paragraph("Texto de exemplo.") });

                var plain = Article.With(
                    new ArticleSummary
                    {
                        Id = "exemplo-sem-capa",
                        Title = "Artigo sem capa",
                        Summary = "Para comparar: um cartão só de texto.",
                        Category = "Exemplo",
                        Order = 3,
                        WordCount = 90,
                    },
                    new[] { Paragraph("Texto de exemplo.") });

                return new[] { downloadable, bundled, plain };
            }

            static ArticleBlock Paragraph(string text) =>
                new ArticleBlock { Kind = ArticleBlockKind.Paragraph, Text = text };
        }

        /// <summary>
        /// <see cref="IArticleMedia"/> frozen in the state <see cref="ArticleMedia"/>
        /// names. Nothing downloads, nothing is ever raised, and a "decoded" photo is
        /// a committed beach picture — the point is the layout around it.
        /// </summary>
        sealed class FlaggedArticleMedia : IArticleMedia
        {
            const long Megabyte = 1024L * 1024L;

            static ArticleMediaShot Shot => ArticleMedia;

            static IReadOnlyList<ArticleMediaEntry> Entries =>
                ((IArticleCatalog)Services[typeof(IArticleCatalog)]).Media;

#pragma warning disable 67 // Never raised: the fixture is frozen by design.
            public event Action Changed;
#pragma warning restore 67

            public ArticleMediaStatus Status
            {
                get
                {
                    var entries = Entries;
                    if (entries.Count == 0)
                        return new ArticleMediaStatus(ArticleMediaState.NothingToDownload, 0, 0, 0, 0);

                    long total = 0;
                    long done = 0;
                    int remaining = 0;
                    foreach (var entry in entries)
                    {
                        total += entry.Bytes;
                        if (IsAvailable(entry.Id)) done += entry.Bytes;
                        else remaining++;
                    }

                    switch (Shot)
                    {
                        case ArticleMediaShot.Downloading:
                        case ArticleMediaShot.WaitingForNetwork:
                            // Part of the video is in: the figure a progress line
                            // actually shows is not a sum of whole files.
                            done += 32L * Megabyte;
                            return new ArticleMediaStatus(
                                Shot == ArticleMediaShot.Downloading
                                    ? ArticleMediaState.Downloading
                                    : ArticleMediaState.WaitingForNetwork,
                                entries.Count, remaining, total, done);
                        case ArticleMediaShot.Incomplete:
                            return new ArticleMediaStatus(
                                ArticleMediaState.Incomplete, entries.Count, remaining, total, done);
                        case ArticleMediaShot.Complete:
                            return new ArticleMediaStatus(
                                ArticleMediaState.Complete, entries.Count, 0, total, total);
                        default:
                            return new ArticleMediaStatus(
                                ArticleMediaState.NotStarted, entries.Count, remaining, total, done);
                    }
                }
            }

            public bool IsAvailable(string mediaId)
            {
                switch (Shot)
                {
                    case ArticleMediaShot.Complete:
                        return true;
                    case ArticleMediaShot.Incomplete:
                        return mediaId != MediaSample.Clip;
                    case ArticleMediaShot.Downloading:
                    case ArticleMediaShot.WaitingForNetwork:
                        return mediaId == MediaSample.FigureA;
                    default:
                        return false;
                }
            }

            /// <summary>Always the stream: there is no file, and the video stand-in
            /// does not care which URL it is handed.</summary>
            public string LocalPath(string mediaId) => null;

            public Texture2D Image(string mediaId)
            {
                if (string.IsNullOrEmpty(mediaId) || !IsAvailable(mediaId)) return null;
                if (!MediaSample.Photos.TryGetValue(mediaId, out var resource)) return null;
                var sprite = Resources.Load<Sprite>(resource);
                return sprite != null ? sprite.texture : null;
            }

            public void DownloadAll() { }
            public void Refresh() { }

            /// <summary>The "decoded" photos are project assets — nothing to destroy.</summary>
            public void ReleaseImages() { }
        }

        /// <summary>First run: the Início welcome card is showing (Tela 6).</summary>
        sealed class FirstRunOnboarding : IOnboardingState
        {
            public bool WelcomeDismissed => false;
            public void DismissWelcome() { }
        }

        // ------------------------------------------------------------------
        // Espécie (Decision D1) — the 3D turntable and the video player.
        //
        // NEITHER CAN BE REAL HERE, and the shots have to say so honestly. The
        // turntable is a scene-root rig in MainScene with its own camera and lights;
        // the harness builds a throwaway panel in an empty edit-mode context, so there
        // is no rig to render and nothing would make one appear short of loading the
        // scene. The video player needs a decoder, and on a Linux editor Unity cannot
        // decode H.264 at all (CLAUDE.md says so twice), so even with a player there
        // would be no frame.
        //
        // Both fakes therefore report AVAILABLE and hand back a flat stand-in texture.
        // That is deliberately more than "return null": it is what proves the two
        // Image elements actually fill their boxes — absolute inset, StretchToFill on
        // one and ScaleToFit on the other — which a null texture would leave
        // unverified behind a placeholder. What the shots cannot show is whether a
        // SHARK frames well in that box; that needs Play mode or a device, and it is
        // called out in the handover.
        // ------------------------------------------------------------------

        /// <summary>
        /// Stands in for the scene's <c>AnimalViewerRig</c>. Gestures are accepted and
        /// dropped — there is nothing to rotate — and the "render target" is a fixed
        /// vertical gradient in the rig's own deep-navy range, so the viewport reads as
        /// a rendered surface rather than as a broken image.
        /// </summary>
        sealed class StandInModelViewer : ISpeciesModelViewer
        {
            Texture2D texture;

            public bool IsAvailable => true;

            public Texture Texture => texture ?? (texture = MakeGradient(
                new Color(0.043f, 0.082f, 0.137f), new Color(0.094f, 0.161f, 0.239f)));

#pragma warning disable 67 // Never raised: the stand-in texture never changes.
            public event Action TextureChanged;
#pragma warning restore 67

            public bool Show(string speciesKey) => !string.IsNullOrEmpty(speciesKey);
            public void Hide() { }
            public void SetViewportSize(int widthPx, int heightPx) { }
            public void Rotate(float pixelsX) { }
            public void Zoom(float metres) { }
        }

        /// <summary>
        /// Stands in for the <c>VideoPlayer</c>. It skips <see cref="VideoPlaybackState.Loading"/>
        /// and goes straight to Playing with a fixed length, so a subject that calls
        /// <c>ToggleVideo</c> renders the state that has the most in it to review — the
        /// frame, the seek track at a real position and the clock — without a decoder
        /// and without a clock that would make the PNG change every run.
        /// </summary>
        sealed class StandInVideoPlayback : IVideoPlayback
        {
            const double FixedDuration = 42d;

            /// <summary>A third of the way in: far enough along that the filled part of
            /// the track is unmistakably a fill and not a rounding artifact.</summary>
            const double FixedPosition = 14d;

            Texture2D texture;

            public bool IsAvailable => true;
            public string Url { get; private set; }
            public VideoPlaybackState State { get; private set; } = VideoPlaybackState.Idle;

            public Texture Texture => State == VideoPlaybackState.Idle
                ? null
                : texture ?? (texture = MakeGradient(
                    new Color(0.055f, 0.145f, 0.184f), new Color(0.129f, 0.278f, 0.325f)));

            public double PositionSeconds => State == VideoPlaybackState.Idle ? 0d : FixedPosition;
            public double DurationSeconds => State == VideoPlaybackState.Idle ? 0d : FixedDuration;

            public event Action Changed;

            public void Play(string url)
            {
                if (string.IsNullOrWhiteSpace(url)) return;
                Url = url;
                State = VideoPlaybackState.Playing;
                Changed?.Invoke();
            }

            public void Pause()
            {
                if (State != VideoPlaybackState.Playing) return;
                State = VideoPlaybackState.Paused;
                Changed?.Invoke();
            }

            public void Stop()
            {
                if (State == VideoPlaybackState.Idle && Url == null) return;
                Url = null;
                State = VideoPlaybackState.Idle;
                Changed?.Invoke();
            }

            /// <summary>Frozen: the playhead must not move, or the PNG changes per run.</summary>
            public void Seek(double seconds) { }
        }

        /// <summary>A 4x64 top-to-bottom gradient — stretched over a viewport, bilinear
        /// filtering makes it a smooth one. Cheap, deterministic, and obviously not a
        /// photograph.</summary>
        static Texture2D MakeGradient(Color top, Color bottom)
        {
            const int width = 4;
            const int height = 64;
            var t = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                name = "ui-shots stand-in",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var pixels = new Color[width * height];
            for (int y = 0; y < height; y++)
            {
                // Row 0 is the BOTTOM of a Texture2D.
                var color = Color.Lerp(bottom, top, y / (float)(height - 1));
                for (int x = 0; x < width; x++) pixels[y * width + x] = color;
            }
            t.SetPixels(pixels);
            t.Apply(false);
            return t;
        }
    }
}
