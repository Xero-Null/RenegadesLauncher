using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Renegades.Update
{
    /// <summary>
    /// One file to fetch, and where its expected hash came from.
    ///
    /// <see cref="ExpectedFrom"> exists so the mismatch message can name its authority. A player reading
    /// "the bytes at the CDN do not match the manifest" knows to wait for the patch server to be fixed; a
    /// player reading "the bytes at GitHub do not match the release's own checksum" knows the release
    /// itself is broken. Same failure, different thing to be angry at, and neither sentence belongs in
    /// shared code as a literal.
    /// </summary>
    public sealed class FetchTarget
    {
        public string Url { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;

        /// <summary>What a log calls this file, used in every message about it.</summary>
        public string Label { get; set; } = string.Empty;

        /// <summary>Expected byte count, or 0 when nobody declared one.</summary>
        public long DeclaredSize { get; set; }

        /// <summary>The noun the expected hash came from, for the mismatch message.</summary>
        public string ExpectedFrom { get; set; } = "what was expected";
    }

    /// <summary>What one fetch attempt sequence ended up doing.</summary>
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
    /// Fetch one URL into one file, and only put it in place once it hashes right.
    ///
    /// This used to live inside the patch engine's blob downloader. It moved here because self-update has
    /// to fetch a release package over the same unreliable links, and the updater cannot reference the
    /// patch engine (any dll the updater loads is a dll it then has to fight to replace - see
    /// <see cref="PackageLayout.UpdaterRootDlls"/>). A second copy of these rules is exactly the kind of
    /// drift that hurts a player: the patch feed would resume a cut download at 150 MB while the release
    /// download started over, and the person affected would have no way to know the two are supposed to
    /// behave the same.
    ///
    /// The rules, and why each one is there:
    ///
    /// * Bytes land in &lt;destination&gt;.part and only move into place after they hash right. The old
    ///   launcher opened the destination with "wb" (CurlHelper.cpp:82) and ignored curl_easy_perform's
    ///   return code (:88), so a dead connection left a truncated file where a good one had been, forever.
    /// * A dropped link is retried, and the next attempt asks for the bytes it is missing with a Range
    ///   request. The .part survives the run: a player who loses their connection at 150 MB of a 163 MB
    ///   tree does not start that download over.
    /// * A 200 answer to a Range request means the server or a cache ignored the Range. Appending that
    ///   body would splice a second copy of the first N bytes into the middle of the file, so the part is
    ///   restarted from zero instead.
    /// * A hash mismatch is NOT retried. The same URL serves the same bytes; hammering it four times just
    ///   delays the real message, which is that the bucket or the manifest is lying.
    /// * The commit is File.Replace, not copy-then-delete: the working file is never absent, so a crash
    ///   mid-apply cannot leave an install with a hole in it.
    /// </summary>
    public sealed class PartDownloader
    {
        private readonly ITransport _transport;

        /// <summary>1 try + 3 retries, per the plan.</summary>
        public int MaxAttempts { get; set; } = 4;
        public int BaseBackoffMs { get; set; } = 500;

        /// <summary>A connection that sends nothing for this long is dead, even if it never closed.</summary>
        public int IdleTimeoutMs { get; set; } = 60_000;

        public PartDownloader(ITransport transport)
        {
            _transport = transport;
        }

        /// <summary>
        /// Fetch the target's URL until the bytes at its destination match its expected hash.
        ///
        /// The destination path is taken as already-decided: this class does not second-guess whether it
        /// is safe to write there, which is why the patch engine wraps the call in a path guard and the
        /// release downloader puts it inside its own staging folder.
        /// </summary>
        /// <param name="progress">
        /// Fired per chunk (at most every ~64 KB, so a UI cannot be flooded) and belongs to THIS call -
        /// it is not a property, because two downloads can run at once and a shared one would report file
        /// A's bytes against file B.
        /// </param>
        public async Task<DownloadOutcome> RunAsync(FetchTarget target, IProgress<long>? progress, CancellationToken ct)
        {
            var outcome = new DownloadOutcome();
            string url = target.Url;
            string label = string.IsNullOrEmpty(target.Label) ? target.Destination : target.Label;
            string expectedSha256 = target.Sha256;
            long declaredSize = target.DeclaredSize;
            string destination = target.Destination;

            if (!Hashing.IsSha256Hex(expectedSha256))
            {
                outcome.Error = "no usable sha256 for " + label;
                return outcome;
            }

            string? parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent!);

            string part = destination + ".part";
            string? lastError = null;

            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                outcome.Attempts = attempt;

                long have = PartLength(part);

                bool restartedFromZero = false;
                try
                {
                    using (TransportResponse resp = await _transport.OpenAsync(url, have, ct).ConfigureAwait(false))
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
                if (declaredSize > 0 && size != declaredSize)
                {
                    lastError = label + ": got " + size + " of " + declaredSize + " bytes";
                    if (attempt < MaxAttempts) await SleepBackoff(attempt, ct).ConfigureAwait(false);
                    continue;
                }

                string? actual;
                try { actual = Hashing.Sha256File(part); }
                catch (Exception ex) { lastError = label + ": could not hash the download (" + ex.Message + ")"; continue; }

                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.HashMismatch = true;
                    outcome.Error = label + ": the bytes at the server do not match " + target.ExpectedFrom
                                    + " (expected " + expectedSha256 + ", got " + actual + ")";
                    TryDelete(part);      // poisoned; resuming it would mismatch forever
                    return outcome;
                }

                try
                {
                    Commit(part, destination);
                }
                catch (Exception ex)
                {
                    outcome.Error = label + ": downloaded and verified, but could not be put in place (" + ex.Message + ")";
                    return outcome;
                }

                outcome.Ok = true;
                return outcome;
            }

            outcome.Error = lastError ?? (label + ": download failed");
            return outcome;
        }

        /// <summary>
        /// Swaps the verified part into place. A file that does not exist yet is moved; a file that does
        /// is REPLACED, which is atomic on NTFS - there is no moment where the install has neither the
        /// old file nor the new one.
        /// </summary>
        public static void Commit(string partPath, string destination)
        {
            if (File.Exists(destination)) File.Replace(partPath, destination, null);
            else File.Move(partPath, destination);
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
