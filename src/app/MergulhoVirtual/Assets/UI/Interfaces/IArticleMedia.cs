using System;
using UnityEngine;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// Where the article library's downloadable photos and videos stand, as ONE
    /// answer for the whole library — there is one download action, so there is
    /// one state.
    /// </summary>
    public enum ArticleMediaState
    {
        /// <summary>The library references no downloadable file. The download
        /// surface is not drawn at all.</summary>
        NothingToDownload = 0,

        /// <summary>Files are missing and nothing is queued to fetch them: a fresh
        /// install, or an update that added media. Nothing is ever fetched until the
        /// user asks.</summary>
        NotStarted,

        /// <summary>Queued and able to run.</summary>
        Downloading,

        /// <summary>Queued, and every job is held back by the connection — the
        /// device is offline, or each one is parked after a network failure. It
        /// resumes by itself; there is nothing for the user to press.</summary>
        WaitingForNetwork,

        /// <summary>Files are missing, nothing is queued, and at least one download
        /// was given up on (a 404, a file that does not match its hash). The user
        /// can ask again.</summary>
        Incomplete,

        /// <summary>Every file is on the phone and verified.</summary>
        Complete,
    }

    /// <summary>
    /// A snapshot of the download: the state plus the numbers a progress line
    /// needs. Immutable; a new one is produced whenever something moved.
    /// </summary>
    public readonly struct ArticleMediaStatus : IEquatable<ArticleMediaStatus>
    {
        public readonly ArticleMediaState State;

        /// <summary>Files the library references.</summary>
        public readonly int TotalCount;

        /// <summary>Files not on the phone yet.</summary>
        public readonly int RemainingCount;

        /// <summary>Size of every referenced file, in bytes.</summary>
        public readonly long TotalBytes;

        /// <summary>
        /// Bytes already on the phone: the finished files, <b>plus what has arrived
        /// of the unfinished ones</b> — so the figure moves while a 100 MB video is
        /// in flight instead of jumping when it lands. Never more than
        /// <see cref="TotalBytes"/>.
        /// </summary>
        public readonly long DownloadedBytes;

        public ArticleMediaStatus(
            ArticleMediaState state, int totalCount, int remainingCount,
            long totalBytes, long downloadedBytes)
        {
            State = state;
            TotalCount = Math.Max(0, totalCount);
            RemainingCount = Math.Max(0, Math.Min(remainingCount, TotalCount));
            TotalBytes = Math.Max(0L, totalBytes);
            DownloadedBytes = Math.Max(0L, Math.Min(downloadedBytes, TotalBytes));
        }

        /// <summary>What is still to come, in bytes.</summary>
        public long RemainingBytes => TotalBytes - DownloadedBytes;

        /// <summary>0–1, for a determinate bar. 0 when there is nothing to divide by.</summary>
        public float Fraction => TotalBytes > 0 ? (float)((double)DownloadedBytes / TotalBytes) : 0f;

        /// <summary>
        /// Jobs are queued, so the numbers can change with no event to say so — the
        /// queue raises nothing for a retry or for bytes arriving. <b>A view that is
        /// on screen while this is true has to poll</b> <see cref="IArticleMedia.Refresh"/>.
        /// </summary>
        public bool IsActive =>
            State == ArticleMediaState.Downloading || State == ArticleMediaState.WaitingForNetwork;

        /// <summary>There is something the download surface should say.</summary>
        public bool HasMedia => State != ArticleMediaState.NothingToDownload;

        public bool Equals(ArticleMediaStatus other) =>
            State == other.State && TotalCount == other.TotalCount &&
            RemainingCount == other.RemainingCount && TotalBytes == other.TotalBytes &&
            DownloadedBytes == other.DownloadedBytes;

        public override bool Equals(object obj) => obj is ArticleMediaStatus other && Equals(other);

        public override int GetHashCode() =>
            ((int)State * 397) ^ TotalCount ^ (RemainingCount << 8) ^ TotalBytes.GetHashCode() ^
            (DownloadedBytes.GetHashCode() * 31);
    }

    /// <summary>
    /// The article library's downloadable photos and videos: whether each is on the
    /// phone, the one action that fetches them all, and the decoded photos.
    /// Implemented by <c>UiServiceAdapters.ArticleMediaAdapter</c> over the job
    /// queue; ids are <see cref="ArticleMediaEntry.Id"/>, i.e. what
    /// <see cref="ArticleBlock.Media"/> and <see cref="ArticleSummary.HeroMedia"/>
    /// carry.
    ///
    /// <para><b>Nothing is fetched until the user asks</b>, and then everything is:
    /// <see cref="DownloadAll"/> is the only way a byte moves, and it is the same
    /// call whether it came from the index's download card or from a tap on a
    /// placeholder.</para>
    ///
    /// <para><b>"Available" means whole and verified.</b> A file only appears under
    /// its final name after its size and SHA-256 were checked, so there is no
    /// half-downloaded photo to guard against at the call site.</para>
    ///
    /// <para><b><see cref="Changed"/> does not fire for progress.</b> It fires when
    /// a file lands, when a download is given up on, when <see cref="DownloadAll"/>
    /// queues work, when a photo finishes decoding and when the photos are released
    /// — and whenever <see cref="Refresh"/> finds the snapshot differs. Retries,
    /// backoff and bytes arriving raise nothing by themselves (the job queue has no
    /// such event), which is why <see cref="ArticleMediaStatus.IsActive"/> comes with
    /// a duty to poll.</para>
    ///
    /// <para>Like <see cref="IVideoPlayback"/>, this is the one kind of interface
    /// here that hands a screen a <see cref="UnityEngine.Texture2D"/>: a decoded
    /// photo cannot pass through a ViewModel that has to stay engine-free.</para>
    /// </summary>
    public interface IArticleMedia
    {
        /// <summary>The current snapshot. Cheap — it is cached, and recomputed only
        /// by the events listed on the interface and by <see cref="Refresh"/>.</summary>
        ArticleMediaStatus Status { get; }

        /// <summary>Raised when <see cref="Status"/>, any file's availability or any
        /// photo's decoded texture changed. See the interface remarks for what does
        /// NOT raise it.</summary>
        event Action Changed;

        /// <summary>The file is on the phone, whole and verified. False for an
        /// unknown or blank id.</summary>
        bool IsAvailable(string mediaId);

        /// <summary>
        /// Absolute path of the local file, or <b>null when it is not on the phone</b>
        /// (or the id is unknown) — the caller's cue to fall back, e.g. a video card
        /// to its streaming URL.
        /// </summary>
        string LocalPath(string mediaId);

        /// <summary>
        /// The decoded photo for an image entry, or <b>null while it is not ready</b>
        /// — not downloaded, still decoding, undecodable, or not an image.
        ///
        /// <para><b>Asking is what starts the decode.</b> It runs off the main thread
        /// and <see cref="Changed"/> fires when the texture is in, so a caller draws
        /// its stand-in now and asks again then. Do not call this for a photo that is
        /// not about to be shown: every texture it produces is held until
        /// <see cref="ReleaseImages"/>.</para>
        ///
        /// <para><b>The texture is the service's, not the caller's</b>: never destroy
        /// it, and do not hold it across <see cref="ReleaseImages"/> — it is gone
        /// after that, so re-ask on <see cref="Changed"/> rather than caching.</para>
        /// </summary>
        Texture2D Image(string mediaId);

        /// <summary>
        /// Queues a download for every file that is missing and not already queued,
        /// photos before videos and small before large. <b>Fire-and-forget</b>: it
        /// returns at once whatever the network or the queue is doing, the jobs are
        /// durable (an app kill resumes them at the next launch, from the byte they
        /// reached), and calling it again while they run changes nothing. After a
        /// download was given up on, calling it is the retry.
        /// </summary>
        void DownloadAll();

        /// <summary>
        /// Re-reads the queue and the files and raises <see cref="Changed"/> if the
        /// snapshot differs. The poll a visible view runs about once a second while
        /// <see cref="ArticleMediaStatus.IsActive"/> — and only then.
        /// </summary>
        void Refresh();

        /// <summary>
        /// Destroys every decoded photo and forgets any decode in flight. A screen
        /// calls it on the way out: the router keeps screens alive, so textures
        /// nobody releases stay allocated for the rest of the session — and a decoded
        /// photo is uncompressed, several megabytes each. Raises
        /// <see cref="Changed"/> when it released anything.
        /// </summary>
        void ReleaseImages();
    }
}
