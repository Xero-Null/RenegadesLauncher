using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Renegades.Update;

namespace Renegades.Patching
{
    /// <summary>One file to fetch. Straight off a PlanItem.</summary>
    public sealed class DownloadJob
    {
        public string Path { get; set; } = string.Empty;      // install-relative, already normalized
        public string Url { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
    }

    /// <summary>
    /// Downloads one blob into the install.
    ///
    /// The fetching rules - .part file, Range resume, restart-on-a-200-answer, no retry after a hash
    /// mismatch, atomic commit - are <see cref="PartDownloader"/>'s, and it lives in
    /// <c>Renegades.Update</c> so the self-updater can fetch a release package with the same behaviour
    /// instead of a near-copy of it. What stays here is the patch engine's own concern: deciding which
    /// path a manifest may name. That is <see cref="PathGuard"/>, and it is checked here rather than only
    /// in ManifestIo.Validate because this is the call that opens a file handle, and the thing that
    /// decides whether a path is safe should sit next to the thing that writes it.
    /// </summary>
    public sealed class BlobDownloader
    {
        private readonly PartDownloader _parts;
        private readonly string _gameRoot;

        /// <summary>1 try + 3 retries, per the plan.</summary>
        public int MaxAttempts { get => _parts.MaxAttempts; set => _parts.MaxAttempts = value; }
        public int BaseBackoffMs { get => _parts.BaseBackoffMs; set => _parts.BaseBackoffMs = value; }

        /// <summary>A connection that sends nothing for this long is dead, even if it never closed.</summary>
        public int IdleTimeoutMs { get => _parts.IdleTimeoutMs; set => _parts.IdleTimeoutMs = value; }

        public BlobDownloader(ITransport transport, string gameRoot)
        {
            _parts = new PartDownloader(transport);
            _gameRoot = Path.GetFullPath(gameRoot);
        }

        /// <summary>
        /// Fetch one blob into the game folder. <paramref name="progress"> belongs to this call only; see
        /// <see cref="PartDownloader.RunAsync"/>.
        /// </summary>
        public async Task<DownloadOutcome> FetchAsync(DownloadJob job, IProgress<long>? progress, CancellationToken ct)
        {
            if (!PathGuard.TryRootedPath(_gameRoot, job.Path, out string fullPath, out string? pathError))
            {
                return new DownloadOutcome
                {
                    Error = pathError ?? ("refusing to write outside the game folder: " + job.Path),
                };
            }

            return await _parts.RunAsync(new FetchTarget
            {
                Url = job.Url,
                Sha256 = job.Sha256,
                Destination = fullPath,
                Label = job.Path,
                DeclaredSize = job.Size,
                ExpectedFrom = "the manifest",
            }, progress, ct).ConfigureAwait(false);
        }

        /// <summary>Swaps a verified part into place. See <see cref="PartDownloader.Commit"/>.</summary>
        public static void Commit(string partPath, string fullPath) => PartDownloader.Commit(partPath, fullPath);
    }
}
