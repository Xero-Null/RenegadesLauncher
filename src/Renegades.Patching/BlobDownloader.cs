using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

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

    public sealed class DownloadOutcome
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public int Attempts { get; set; }
        public bool Resumed { get; set; }
        public long BytesTransferred { get; set; }

        /// <summary>True when the bytes arrived and hashed WRONG - a different failure from a dropped link.</summary>
        public bool HashMismatch { get; set; }
    }

    /// <summary>
    /// Downloads one blob into the install.
    ///
    /// The rules, and why each one is there:
    ///
    /// * Bytes land in &lt;path&gt;.part and only move into place after they hash right. The old launcher
    ///   opened the destination with "wb" (CurlHelper.cpp:82) and ignored curl_easy_perform's return
    ///   code (:88), so a dead connection left a truncated file where a good one had been, forever.
    /// * A dropped link is retried, and the next attempt asks for the bytes it is missing with a Range
    ///   request. The .part survives the run: a player who loses their connection at 150 MB of a
    ///   163 MB tree does not start that download over.
    /// * A 200 answer to a Range request means the server or a cache ignored the Range. Appending that
    ///   body would splice a second copy of the first N bytes into the middle of the file, so the part
    ///   is restarted from zero instead.
    /// * A hash mismatch is NOT retried. The same URL serves the same bytes; hammering it four times
    ///   just delays the real message, which is that the bucket or the manifest is lying.
    /// * The commit is File.Replace, not copy-then-delete: the working file is never absent, so a
    ///   crash mid-apply cannot leave an install with a hole in it.
    /// </summary>
    public sealed class BlobDownloader
    {
        private readonly ITransport _transport;
        private readonly string _gameRoot;

        /// <summary>1 try + 3 retries, per the plan.</summary>
        public int MaxAttempts { get; set; } = 4;
        public int BaseBackoffMs { get; set; } = 500;

        /// <summary>A connection that sends nothing for this long is dead, even if it never closed.</summary>
        public int IdleTimeoutMs { get; set; } = 60_000;

        public BlobDownloader(ITransport transport, string gameRoot)
        {
            _transport = transport;
            _gameRoot = Path.GetFullPath(gameRoot);
        }

        /// <summary>
        /// Fetch one blob. `progress` is fired per chunk (at most every ~64 KB, so a UI cannot be
        /// flooded) and belongs to THIS call - it is not a property, because two downloads run at once
        /// and a shared one would report file A's bytes against file B.
        /// </summary>
        public async Task<DownloadOutcome> FetchAsync(DownloadJob job, IProgress<long>? progress, CancellationToken ct)
        {
            DownloadOutcome outcome = new DownloadOutcome();

            // The manifest already went through PathGuard in ManifestIo.Validate. Checked again here
            // because this is the call that opens a file handle, and the thing that decides whether a
            // path is safe should sit next to the thing that writes it.
            if (!PathGuard.TryRootedPath(_gameRoot, job.Path, out string fullPath, out string? pathError))
            {
                outcome.Error = pathError ?? ("refusing to write outside the game folder: " + job.Path);
                return outcome;
            }

            if (!Hashing.IsSha256Hex(job.Sha256))
            {
                outcome.Error = "no usable sha256 for " + job.Path;
                return outcome;
            }

            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent!);

            string part = fullPath + ".part";
            string? lastError = null;

            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                outcome.Attempts = attempt;

                long have = PartLength(part);

                bool restartedFromZero = false;
                try
                {
                    using (TransportResponse resp = await _transport.OpenAsync(job.Url, have, ct).ConfigureAwait(false))
                    {
                        if (have > 0 && !resp.Partial)
                        {
                            have = 0;
                            restartedFromZero = true;
                        }

                        if (have > 0 && !restartedFromZero) outcome.Resumed = true;

                        using (FileStream fs = new FileStream(part,
                                   have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[81_920];
                            long reported = 0;

                            while (true)
                            {
                                int n = await ReadWithIdleTimeout(resp.Body, buffer, IdleTimeoutMs, ct).ConfigureAwait(false);
                                if (n <= 0) break;
                                fs.Write(buffer, 0, n);
                                outcome.BytesTransferred += n;

                                reported += n;
                                if (reported >= 65_536)
                                {
                                    progress?.Report(reported);
                                    reported = 0;
                                }
                            }

                            if (reported > 0) progress?.Report(reported);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt < MaxAttempts) await SleepBackoff(attempt, ct).ConfigureAwait(false);
                    continue;
                }

                long size = PartLength(part);

                // A short or empty body is an incomplete download, not a corrupt one: the server closed
                // the stream early (a CDN that gives up, a proxy, a laptop that slept). Keep the part and
                // resume, which is the whole point of the .part file.
                if (job.Size > 0 && size != job.Size)
                {
                    lastError = job.Path + ": got " + size + " of " + job.Size + " bytes";
                    if (attempt < MaxAttempts) await SleepBackoff(attempt, ct).ConfigureAwait(false);
                    continue;
                }

                string actual;
                try { actual = Hashing.Sha256File(part); }
                catch (Exception ex) { lastError = job.Path + ": could not hash the download (" + ex.Message + ")"; continue; }

                if (!string.Equals(actual, job.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.HashMismatch = true;
                    outcome.Error = job.Path + ": the bytes at the CDN do not match the manifest"
                                    + " (expected " + job.Sha256 + ", got " + actual + ")";
                    TryDelete(part);      // poisoned; resuming it would mismatch forever
                    return outcome;
                }

                try
                {
                    Commit(part, fullPath);
                }
                catch (Exception ex)
                {
                    outcome.Error = job.Path + ": downloaded and verified, but could not be put in place (" + ex.Message + ")";
                    return outcome;
                }

                outcome.Ok = true;
                return outcome;
            }

            outcome.Error = lastError ?? (job.Path + ": download failed");
            return outcome;
        }

        /// <summary>
        /// Swaps the verified part into place. A file that does not exist yet is moved; a file that does
        /// is REPLACED, which is atomic on NTFS - there is no moment where the install has neither the
        /// old file nor the new one.
        /// </summary>
        public static void Commit(string partPath, string fullPath)
        {
            if (File.Exists(fullPath)) File.Replace(partPath, fullPath, null);
            else File.Move(partPath, fullPath);
        }

        private static async Task<int> ReadWithIdleTimeout(Stream body, byte[] buffer, int idleTimeoutMs, CancellationToken ct)
        {
            Task<int> read = body.ReadAsync(buffer, 0, buffer.Length, ct);
            Task timer = Task.Delay(idleTimeoutMs, ct);
            Task done = await Task.WhenAny(read, timer).ConfigureAwait(false);

            if (done != read)
            {
                // Nobody is waiting on `read` any more. Observe any fault it grows so an unobserved
                // task exception cannot surface somewhere unrelated.
                _ = read.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw new TransportException("the connection went quiet for a minute and was given up on");
            }

            return await read.ConfigureAwait(false);
        }

        private async Task SleepBackoff(int attempt, CancellationToken ct)
        {
            int ms = BaseBackoffMs * (1 << (attempt - 1));   // 500, 1000, 2000
            await Task.Delay(ms, ct).ConfigureAwait(false);
        }

        /// <summary>Size of the part file, or 0 if it is missing or unreadable. Never throws.</summary>
        private static long PartLength(string path)
        {
            try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
