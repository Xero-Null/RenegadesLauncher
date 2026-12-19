using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Renegades.Update
{
    /// <summary>What fetching a release package produced.</summary>
    public sealed class FetchBundle
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }

        /// <summary>The verified zip, ready to hand to <see cref="PackageArchive"/>.</summary>
        public string? ZipPath { get; set; }

        public string? Sha256 { get; set; }
        public string? Tag { get; set; }
        public int Attempts { get; set; }
        public bool Resumed { get; set; }

        /// <summary>True when the zip was already on disk from an earlier run and simply re-verified.</summary>
        public bool AlreadyDownloaded { get; set; }

        public long BytesTransferred { get; set; }

        /// <summary>
        /// Oddities worth telling a person about that are not failures - a checksum file naming a different
        /// file, a checksum that had to be fetched twice. The updater prints these; the library does not, so
        /// the launcher can put them in its own log window instead of on a console nobody is watching.
        /// </summary>
        public System.Collections.Generic.List<string> Notes { get; } = new System.Collections.Generic.List<string>();
    }

    /// <summary>
    /// Fetches a release's zip and its checksum into the updater's download folder.
    ///
    /// The order is deliberate: the checksum is fetched first, on its own, because the zip is the large
    /// one and there is no point starting a download whose bytes cannot be checked when they arrive.
    ///
    /// What the checksum proves, and what it does not. It proves the zip is complete and identical to the
    /// file that was published - a truncated download, a proxy that substituted an error page, a partial
    /// resume, all of them fail here instead of becoming a broken install. It does NOT prove who published
    /// the file: the checksum came from the same release as the zip, so someone who could replace the zip
    /// could replace the checksum beside it. What stands between a player and a hostile package is that the
    /// repository name is a constant in <see cref="ReleaseFeed"/>, plus the TLS certificate github.com
    /// presents. A signature over the manifest would add the publisher's identity, and that is a known
    /// next step, not something this pretends to have.
    /// </summary>
    public sealed class ReleaseDownloader
    {
        private readonly PartDownloader _parts;
        private readonly ITransport _transport;

        public int ChecksumMaxAttempts { get; set; } = 3;
        public int BaseBackoffMs { get; set; } = 500;

        /// <summary>A checksum file is about 100 bytes. Anything much bigger is not one.</summary>
        public const int MaxChecksumBytes = 4096;

        public ReleaseDownloader(ITransport transport)
        {
            _transport = transport;
            _parts = new PartDownloader(transport);
        }

        public int MaxAttempts { get => _parts.MaxAttempts; set => _parts.MaxAttempts = value; }
        public int IdleTimeoutMs { get => _parts.IdleTimeoutMs; set => _parts.IdleTimeoutMs = value; }

        /// <summary>
        /// Download <c>RenegadesLauncher-&lt;tag&gt;.zip</c> (or an override asset) and verify it against
        /// the checksum asset beside it.
        /// </summary>
        public async Task<FetchBundle> FetchAsync(
            ReleaseFeed feed, string tag, string assetName, string shaAssetName, string downloadFolder,
            IProgress<long>? progress, CancellationToken ct)
        {
            var bundle = new FetchBundle { Tag = tag };

            string zipUrl = feed.AssetUrl(tag, assetName);
            string shaUrl = feed.AssetUrl(tag, shaAssetName);
            string zipPath = Path.Combine(downloadFolder, assetName);

            string? expected = await FetchChecksumAsync(shaUrl, assetName, bundle.Notes, ct).ConfigureAwait(false);
            if (expected == null)
            {
                bundle.Error = "the release at " + zipUrl + " has no readable checksum beside it. Nothing was installed.";
                return bundle;
            }
            bundle.Sha256 = expected;

            // A zip left over from an earlier run is only worth keeping if it still hashes right. Trusting
            // "the file is there" is how a half-written download from a crash becomes a permanent fixture
            // that fails every later attempt the same way.
            if (File.Exists(zipPath) && Matches(zipPath, expected))
            {
                bundle.Ok = true;
                bundle.ZipPath = zipPath;
                bundle.AlreadyDownloaded = true;
                bundle.Attempts = 0;
                return bundle;
            }

            DownloadOutcome got = await _parts.RunAsync(new FetchTarget
            {
                Url = zipUrl,
                Sha256 = expected,
                Destination = zipPath,
                Label = assetName,
                DeclaredSize = 0,      // GitHub does not declare a length we would trust; the hash is the check
                ExpectedFrom = "the release's own checksum file",
            }, progress, ct).ConfigureAwait(false);

            bundle.Attempts = got.Attempts;
            bundle.Resumed = got.Resumed;
            bundle.BytesTransferred = got.BytesTransferred;

            if (!got.Ok)
            {
                bundle.Error = got.Error;
                return bundle;
            }

            bundle.Ok = true;
            bundle.ZipPath = zipPath;
            return bundle;
        }

        /// <summary>
        /// Fetch and parse the checksum asset.
        ///
        /// Lenient about spelling, strict about content: <c>sha256sum</c> writes "hash␣␣filename", PowerShell
        /// writes an upper-case hash, and a hand-made file may have a byte-order mark or CRLF. What is never
        /// accepted is anything where a 64-character digest cannot be found, because "could not read the
        /// checksum" has to be a refusal rather than a download that gets checked against nothing.
        /// </summary>
        private async Task<string?> FetchChecksumAsync(string url, string assetName, System.Collections.Generic.List<string> notes, CancellationToken ct)
        {
            string? lastError = null;

            for (int attempt = 1; attempt <= ChecksumMaxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                string text;
                try
                {
                    using (TransportResponse resp = await _transport.OpenAsync(url, 0, ct).ConfigureAwait(false))
                    using (var reader = new StreamReader(resp.Body, Encoding.UTF8))
                    {
                        char[] buffer = new char[MaxChecksumBytes + 1];
                        int n = reader.ReadBlock(buffer, 0, buffer.Length);
                        if (n > MaxChecksumBytes) { lastError = "the checksum file is far larger than a checksum"; continue; }
                        text = new string(buffer, 0, n);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt < ChecksumMaxAttempts) await Task.Delay(BaseBackoffMs * attempt, ct).ConfigureAwait(false);
                    continue;
                }

                string? hex = ParseChecksum(text, out string namedFile);
                if (hex != null)
                {
                    if (namedFile.Length > 0 && !string.Equals(namedFile, assetName, StringComparison.OrdinalIgnoreCase))
                    {
                        // The digest beside a release normally names that release's zip. When it names something
                        // else - another build, another extension, a typo from the publishing step - the digest
                        // is still compared against the bytes that arrive, so nothing unsafe can slip through.
                        // What would be lost in silence is the reason: a release that fails to install because
                        // its own checksum file points at a different file is a publishing mistake, and the one
                        // line that says so is the difference between fixing it and reinstalling forever.
                        notes.Add("the checksum file names \"" + namedFile + "\" rather than " + assetName
                                  + "; its digest was still compared against the bytes that arrived");
                    }
                    if (attempt > 1) notes.Add("the checksum needed " + attempt + " tries to arrive");
                    return hex;
                }

                lastError = "no sha256 digest could be read from it";
            }

            if (lastError != null) notes.Add("the checksum could not be read: " + lastError);
            return null;
        }

        /// <summary>
        /// Pull the 64-hex-character digest out of a checksum file, and the name beside it if there is one.
        ///
        /// The digest is found by shape rather than by position, so a leading blank line, a byte-order mark
        /// or an explanatory header does not hide it. What is refused is a file with no digest in it at all.
        /// </summary>
        public static string? ParseChecksum(string? text, out string namedFile)
        {
            namedFile = string.Empty;
            if (string.IsNullOrEmpty(text)) return null;

            // A byte-order mark as an escape, not as a literal character in this file: a BOM is invisible in
            // an editor and survives a re-encode in whatever shape the encoder felt like.
            string s = text!.Replace('\uFEFF', ' ').Trim();
            string[] tokens = s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < tokens.Length; i++)
            {
                if (!Hashing.IsSha256Hex(tokens[i])) continue;

                // sha256sum writes "hash␣␣filename", so the token after the digest is the file it claims to
                // describe. It is only ever logged; the comparison is always hash-to-bytes.
                if (i + 1 < tokens.Length) namedFile = tokens[i + 1];
                return tokens[i].ToLowerInvariant();
            }
            return null;
        }

        private static bool Matches(string path, string expectedHex)
        {
            string? actual = Hashing.TrySha256File(path);
            return actual != null && string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>For logs: the size of a fetched package, in the words a player would use.</summary>
        public static string HumanBytes(long bytes)
        {
            if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
            double mb = bytes / (1024.0 * 1024.0);
            return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }
    }
}
