using System;
using System.Collections.Generic;
using System.IO;
using MergulhoVirtual.UI;
using UnityEngine;
using UnityEngine.Networking;

public static partial class UiServiceAdapters
{
    /// <summary>
    /// Turns an image file on disk into a texture, some time later. The seam
    /// between <see cref="ArticleMediaAdapter"/> and the engine's decoder, so the
    /// adapter's caching, ownership and release rules can be tested in EditMode
    /// with a fake — a real decode needs a player loop to complete.
    /// </summary>
    public interface IArticleImageDecoder
    {
        /// <summary>
        /// Decodes <paramref name="path"/> and calls <paramref name="done"/> exactly
        /// once, on the main thread, with the texture or with null when the file
        /// could not be decoded. May call it before returning. The receiver owns the
        /// texture and must destroy it.
        /// </summary>
        void Decode(string path, Action<Texture2D> done);
    }

    /// <summary>
    /// The production decoder: <c>UnityWebRequestTexture</c> over a <c>file://</c>
    /// URI.
    ///
    /// <para><b>Why this and not <c>Texture2D.LoadImage</c>.</b> LoadImage decodes
    /// on the calling thread — a 2048 px JPEG is tens of milliseconds on a phone,
    /// and an article opens with several — so a page with four photos would hitch
    /// for a quarter of a second as it appeared. The request's texture handler
    /// decodes on a worker thread and only the upload touches the main one.</para>
    ///
    /// <para><b>Non-readable, no mip chain.</b> Readable keeps a second copy of the
    /// pixels in managed memory for nothing (nobody reads them back). The photos
    /// are at most 2048 px on the long edge and are drawn at roughly half that, so
    /// a mip chain would add a third to each texture's memory to improve a
    /// reduction bilinear filtering already handles.</para>
    /// </summary>
    public sealed class FileImageDecoder : IArticleImageDecoder
    {
        public void Decode(string path, Action<Texture2D> done)
        {
            if (done == null) return;
            UnityWebRequest request = null;
            try
            {
                var parameters = DownloadedTextureParams.Default;
                parameters.readable = false;
                parameters.mipmapChain = false;
                // The files are sRGB photographs; the project renders in linear.
                parameters.linearColorSpace = false;

                // AbsoluteUri, not "file://" + path: it escapes what a path may
                // legally contain and a URI may not (a space, a '#').
                request = UnityWebRequestTexture.GetTexture(new Uri(path).AbsoluteUri, parameters);
                var pending = request;
                var started = System.Diagnostics.Stopwatch.StartNew();
                request.SendWebRequest().completed += _ =>
                {
                    Texture2D texture = null;
                    try
                    {
                        if (pending.result == UnityWebRequest.Result.Success)
                        {
                            long readyMs = started.ElapsedMilliseconds;
                            texture = DownloadHandlerTexture.GetContent(pending);
                            // One line per photo — the only record of decode cost on
                            // a phone. "main" is GetContent alone, the part that runs
                            // on the main thread after the worker-side decode.
                            if (texture != null)
                                Debug.Log($"[ArticleMedia] Decoded {Path.GetFileName(path)}: " +
                                          $"{texture.width}x{texture.height} {texture.format}, " +
                                          $"{readyMs} ms to ready, {started.ElapsedMilliseconds - readyMs} ms main");
                        }
                        else
                            Debug.LogWarning($"[ArticleMedia] Could not decode {path}: {pending.error}");
                        if (texture != null) texture.wrapMode = TextureWrapMode.Clamp;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[ArticleMedia] Could not decode {path}: {e.Message}");
                        texture = null;
                    }
                    finally
                    {
                        pending.Dispose();
                    }
                    done(texture);
                };
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArticleMedia] Could not start decoding {path}: {e.Message}");
                request?.Dispose();
                done(null);
            }
        }
    }

    /// <summary>
    /// The article library's downloadable photos and videos, over the
    /// Assembly-CSharp <see cref="JobQueue"/> — <see cref="IArticleMedia"/> for the
    /// two article screens.
    ///
    /// <para><b>Storage is the state.</b> A file lives at
    /// <c>persistentDataPath/article_media/&lt;sha256&gt;&lt;ext&gt;</c> and its
    /// existence means it is whole and verified, because
    /// <see cref="FileDownloadJob"/> only renames the <c>.partial</c> onto that name
    /// after the size and hash checks. There is no index file and no PlayerPrefs
    /// flag to drift out of step with the disk — "is it downloaded?" is
    /// <c>File.Exists</c>, and naming the file by its hash means a photo that
    /// changed in an app update is simply a different file (the old one is swept
    /// at the next launch, see <see cref="PruneStorage"/>).</para>
    ///
    /// <para><b>Constructing this is what resumes an interrupted download.</b> It
    /// spins up the queue and loads what is on disk, exactly as
    /// <see cref="SightingReportsAdapter"/> does and for the same reason — a queue
    /// nobody constructs is a queue that never retries — so it must be built at app
    /// start (<c>AppUiHost.Awake</c>), not on the first visit to the screen.</para>
    ///
    /// <para><b>The jobs sit BELOW everything a user is waiting on.</b> The queue
    /// runs one job at a time, so a 100 MB video at the default priority would hold
    /// a sighting upload behind it for as long as it took. <see cref="JobPriority"/>
    /// is under the user jobs' 0 and over diagnostics' −10. It only decides which
    /// job STARTS next — a video already in flight is not interrupted — which is the
    /// other reason photos are queued before videos and small before large: the
    /// queue comes up for air often.</para>
    /// </summary>
    public sealed class ArticleMediaAdapter : IArticleMedia, IDisposable
    {
        /// <summary><see cref="FileDownloadJob.Owner"/> of every job this adapter
        /// enqueues — how it tells its downloads from any other feature's.</summary>
        public const string OwnerTag = "article-media";

        /// <summary>Folder under <c>Application.persistentDataPath</c>.</summary>
        public const string FolderName = "article_media";

        /// <summary>Below the user-facing jobs (0), above diagnostics (−10).</summary>
        public const int JobPriority = -5;

        const string PartialSuffix = ".partial";

        readonly List<ArticleMediaEntry> entries = new List<ArticleMediaEntry>();
        readonly Dictionary<string, ArticleMediaEntry> byId =
            new Dictionary<string, ArticleMediaEntry>(StringComparer.Ordinal);
        readonly string root;
        readonly JobQueue queue;
        readonly IArticleImageDecoder decoder;

        readonly HashSet<string> available = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, Texture2D> textures =
            new Dictionary<string, Texture2D>(StringComparer.Ordinal);
        readonly HashSet<string> decoding = new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> undecodable = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Bumped by <see cref="ReleaseImages"/>, so a decode that was in
        /// flight when the photos were released destroys its texture on arrival
        /// instead of caching one nobody is going to release.</summary>
        int imageGeneration;

        bool disposed;

        public ArticleMediaStatus Status { get; private set; }

        public event Action Changed;

        /// <param name="media">The library's media table —
        /// <c>ArticleCatalogAdapter.Media</c> in the app.</param>
        /// <param name="rootOverride">Storage folder; tests point it at a temp
        /// directory. Null means the real one.</param>
        /// <param name="jobQueue">Null means <see cref="JobQueue.GetOrCreate"/>.</param>
        /// <param name="imageDecoder">Null means <see cref="FileImageDecoder"/>.</param>
        public ArticleMediaAdapter(
            IReadOnlyList<ArticleMediaEntry> media,
            string rootOverride = null,
            JobQueue jobQueue = null,
            IArticleImageDecoder imageDecoder = null)
        {
            root = string.IsNullOrEmpty(rootOverride)
                ? Path.Combine(Application.persistentDataPath, FolderName)
                : rootOverride;
            decoder = imageDecoder ?? new FileImageDecoder();

            if (media != null)
            {
                foreach (var entry in media)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.Id) || string.IsNullOrEmpty(entry.Sha256))
                        continue;
                    if (byId.ContainsKey(entry.Id)) continue;
                    byId[entry.Id] = entry;
                    entries.Add(entry);
                }
            }

            queue = jobQueue != null ? jobQueue : JobQueue.GetOrCreate();
            // GetOrCreate's Start() loads from disk a frame later; do it now, so the
            // first snapshot already sees a download a previous run left queued.
            queue.LoadPendingFromDisk();
            queue.JobCompleted += OnJobCompleted;

            PruneStorage();
            Status = Compute();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (queue != null) queue.JobCompleted -= OnJobCompleted;
            DestroyTextures();
            Changed = null;
        }

        // ---- Paths ----------------------------------------------------------

        string PathFor(ArticleMediaEntry entry) =>
            Path.Combine(root, entry.Sha256 + (entry.Extension ?? ""));

        // ---- Availability ---------------------------------------------------

        public bool IsAvailable(string mediaId) =>
            !string.IsNullOrEmpty(mediaId) && available.Contains(mediaId);

        public string LocalPath(string mediaId)
        {
            if (!IsAvailable(mediaId)) return null;
            return byId.TryGetValue(mediaId, out var entry) ? PathFor(entry) : null;
        }

        // ---- Download -------------------------------------------------------

        public void DownloadAll()
        {
            if (disposed || entries.Count == 0) return;

            // Nothing below may throw into a tap handler, and nothing below waits:
            // a full queue, a disk that will not take the job file and a phone with
            // no signal all end the same way — the call returns and the state says
            // what happened.
            try
            {
                var queued = new HashSet<string>(StringComparer.Ordinal);
                foreach (var job in PendingJobs()) queued.Add(job.DestPath);

                // A given-up download is retried by asking again, so its envelope
                // has done its job. Only OURS: FileDownloadJob is a general tool and
                // another feature's failures are not this one's to delete.
                queue.PurgeFailed<FileDownloadJob>(job => job.Owner == OwnerTag);

                var missing = new List<ArticleMediaEntry>();
                foreach (var entry in entries)
                {
                    string path = PathFor(entry);
                    // Two ids naming the same bytes are one file and one job.
                    if (File.Exists(path) || !queued.Add(path)) continue;
                    missing.Add(entry);
                }

                // Photos first (they are what the placeholders are waiting for, and
                // they are small), then videos, each smallest first; the id makes
                // the order total.
                missing.Sort((a, b) =>
                {
                    int byKind = ((int)a.Kind).CompareTo((int)b.Kind);
                    if (byKind != 0) return byKind;
                    int bySize = a.Bytes.CompareTo(b.Bytes);
                    return bySize != 0 ? bySize : string.CompareOrdinal(a.Id, b.Id);
                });

                foreach (var entry in missing)
                {
                    var job = new FileDownloadJob
                    {
                        Url = entry.Url,
                        DestPath = PathFor(entry),
                        ExpectedSha256 = entry.Sha256,
                        Resumable = true,
                        ExpectedBytes = entry.Bytes,
                        QueuePriority = JobPriority,
                        Owner = OwnerTag,
                    };
                    if (!queue.Enqueue(job))
                    {
                        // The queue said why. Whatever did get queued still runs;
                        // the rest stays missing and the user can ask again.
                        Debug.LogWarning("[ArticleMedia] The job queue did not take every download.");
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArticleMedia] Could not queue the downloads: {e.Message}");
            }

            Refresh();
        }

        public void Refresh()
        {
            if (disposed) return;
            var next = Compute();
            if (next.Equals(Status)) return;
            Status = next;
            Changed?.Invoke();
        }

        /// <summary>
        /// Any job finishing, ours or not — the queue has one event for all of them
        /// and a snapshot is cheap. This is what swaps a placeholder for its photo
        /// the moment the file lands.
        /// </summary>
        void OnJobCompleted(string jobId, JobResult result)
        {
            if (entries.Count == 0) return;
            Refresh();
        }

        /// <summary>Detached copies of this adapter's queued downloads.</summary>
        List<FileDownloadJob> PendingJobs(List<JobRecord> records = null)
        {
            var jobs = new List<FileDownloadJob>();
            var pending = queue.ListPending(FileDownloadJob.JobType);
            if (pending == null) return jobs;
            foreach (var record in pending)
            {
                var job = record.Snapshot<FileDownloadJob>();
                if (job == null || job.Owner != OwnerTag) continue;
                jobs.Add(job);
                records?.Add(record);
            }
            return jobs;
        }

        /// <summary>
        /// The snapshot, from the disk and the queue. Also refreshes the per-id
        /// availability set, which is the only other thing a caller can ask about.
        /// </summary>
        ArticleMediaStatus Compute()
        {
            available.Clear();
            if (entries.Count == 0)
                return new ArticleMediaStatus(ArticleMediaState.NothingToDownload, 0, 0, 0, 0);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            int total = 0;
            long totalBytes = 0;
            long doneBytes = 0;

            foreach (var entry in entries)
            {
                string path = PathFor(entry);
                bool exists = FileExists(path);
                if (exists) available.Add(entry.Id);
                // Two ids naming the same bytes count once.
                if (!seen.Add(path)) continue;

                total++;
                totalBytes += entry.Bytes;
                if (exists)
                {
                    doneBytes += entry.Bytes;
                }
                else
                {
                    missing.Add(path);
                    // What has arrived of a file still in flight. Clamped: a
                    // .partial that is complete but not yet verified is not MORE
                    // than the file.
                    doneBytes += Math.Min(FileLength(path + PartialSuffix), entry.Bytes);
                }
            }

            var state = missing.Count == 0 ? ArticleMediaState.Complete : StateOfQueue(missing);
            return new ArticleMediaStatus(state, total, missing.Count, totalBytes, doneBytes);
        }

        /// <summary>
        /// Files are missing: is anything going to fetch them?
        ///
        /// <para><b>"Waiting for network" is "every queued job is held by the
        /// connection"</b> — the device is offline (the queue's own
        /// <see cref="JobRecordState.WaitingForNetwork"/>), or each job is parked on
        /// a network-failure backoff. One job that is due is enough to call it
        /// downloading: with a single execution slot, that job is either running or
        /// about to. A job parked on a SERVER failure also counts as downloading —
        /// it will run again without the user doing anything, and telling them to
        /// check their connection would be wrong.</para>
        ///
        /// <para>The failed list is only read when nothing is queued: it re-reads a
        /// directory on every call, and this runs once a second while a download is
        /// on screen.</para>
        /// </summary>
        ArticleMediaState StateOfQueue(HashSet<string> missing)
        {
            try
            {
                var records = new List<JobRecord>();
                var jobs = PendingJobs(records);
                DateTime now = DateTime.UtcNow;
                bool anyQueued = false;
                bool allHeld = true;
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (!missing.Contains(jobs[i].DestPath)) continue;
                    anyQueued = true;
                    var record = records[i];
                    bool held = record.State == JobRecordState.WaitingForNetwork
                                || (record.LastFailureWasNetwork && record.NextAttemptAtUtc > now);
                    if (!held) allHeld = false;
                }
                if (anyQueued)
                    return allHeld ? ArticleMediaState.WaitingForNetwork : ArticleMediaState.Downloading;

                var failed = queue.ListFailed(FileDownloadJob.JobType);
                if (failed != null)
                {
                    foreach (var record in failed)
                    {
                        var job = record.Snapshot<FileDownloadJob>();
                        if (job != null && job.Owner == OwnerTag && missing.Contains(job.DestPath))
                            return ArticleMediaState.Incomplete;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArticleMedia] Could not read the job queue: {e.Message}");
            }
            return ArticleMediaState.NotStarted;
        }

        static bool FileExists(string path)
        {
            try { return File.Exists(path); }
            catch (Exception) { return false; }
        }

        static long FileLength(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? info.Length : 0L;
            }
            catch (Exception) { return 0L; }
        }

        /// <summary>
        /// Sweeps the folder at construction: anything no current entry names goes.
        ///
        /// <para>Files are named by hash, so after an app update that replaced a
        /// photo the old bytes are an orphan nothing will ever read — and a video
        /// orphan is a hundred megabytes of the user's storage. A <c>.partial</c>
        /// is kept exactly when a CURRENT entry will resume it; one left by a
        /// download of content the app no longer references goes with the rest.</para>
        ///
        /// <para>The same reasoning takes the matching jobs out of the queue: a
        /// download queued by the previous version for a file this version does not
        /// use would otherwise still run, on the user's data, into this folder.
        /// Safe here because this runs at app start, before the queue's loop has
        /// executed anything (<see cref="JobQueue.CancelPending{T}"/> refuses
        /// otherwise).</para>
        /// </summary>
        void PruneStorage()
        {
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            var wantedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                string path = PathFor(entry);
                wanted.Add(path);
                wantedNames.Add(Path.GetFileName(path));
                wantedNames.Add(Path.GetFileName(path) + PartialSuffix);
            }

            try
            {
                queue.CancelPending<FileDownloadJob>(
                    job => job.Owner == OwnerTag && !wanted.Contains(job.DestPath));
                queue.PurgeFailed<FileDownloadJob>(
                    job => job.Owner == OwnerTag && !wanted.Contains(job.DestPath));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArticleMedia] Could not withdraw stale downloads: {e.Message}");
            }

            try
            {
                if (!Directory.Exists(root)) return;
                int removed = 0;
                foreach (var file in Directory.GetFiles(root))
                {
                    if (wantedNames.Contains(Path.GetFileName(file))) continue;
                    try
                    {
                        File.Delete(file);
                        removed++;
                    }
                    catch (Exception)
                    {
                        // Locked or read-only: it costs storage, not correctness.
                    }
                }
                if (removed > 0)
                    Debug.Log($"[ArticleMedia] Removed {removed} file(s) the library no longer references.");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArticleMedia] Could not sweep {root}: {e.Message}");
            }
        }

        // ---- Photos ---------------------------------------------------------

        public Texture2D Image(string mediaId)
        {
            if (disposed || string.IsNullOrEmpty(mediaId)) return null;
            if (!byId.TryGetValue(mediaId, out var entry) || entry.Kind != ArticleMediaKind.Image) return null;

            if (textures.TryGetValue(mediaId, out var cached))
            {
                if (cached != null) return cached;
                textures.Remove(mediaId); // destroyed behind our back; decode again
            }

            if (!available.Contains(mediaId)) return null;
            if (decoding.Contains(mediaId) || undecodable.Contains(mediaId)) return null;

            decoding.Add(mediaId);
            int generation = imageGeneration;
            bool inline = true;
            Texture2D immediate = null;

            try
            {
                decoder.Decode(PathFor(entry), texture =>
                {
                    // Released (or disposed) while this was decoding: nobody is
                    // going to ask for it, and nobody would release it.
                    if (disposed || generation != imageGeneration)
                    {
                        DestroyTexture(texture);
                        return;
                    }

                    decoding.Remove(mediaId);
                    if (texture == null)
                    {
                        // Remembered so a file that will not decode is not retried
                        // on every repaint; forgotten on the next release.
                        undecodable.Add(mediaId);
                        return;
                    }

                    textures[mediaId] = texture;
                    // A decoder that answered before returning hands the texture
                    // straight back below — raising Changed from inside the
                    // caller's own request would re-enter its render.
                    if (inline) immediate = texture;
                    else Changed?.Invoke();
                });
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArticleMedia] Decoding {mediaId} threw: {e.Message}");
                decoding.Remove(mediaId);
                undecodable.Add(mediaId);
            }

            inline = false;
            return immediate;
        }

        public void ReleaseImages()
        {
            imageGeneration++;
            decoding.Clear();
            undecodable.Clear();
            if (textures.Count == 0) return;
            DestroyTextures();
            if (!disposed) Changed?.Invoke();
        }

        void DestroyTextures()
        {
            foreach (var texture in textures.Values) DestroyTexture(texture);
            textures.Clear();
        }

        static void DestroyTexture(Texture2D texture)
        {
            if (texture == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(texture);
            else UnityEngine.Object.DestroyImmediate(texture);
        }
    }
}
