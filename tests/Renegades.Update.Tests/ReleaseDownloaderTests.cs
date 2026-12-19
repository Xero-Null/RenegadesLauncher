using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// Fetching a release package over real sockets.
    ///
    /// A hand-written fake transport cannot prove the parts that actually break for players here: GitHub
    /// answering a download with a redirect to a signed URL, a CDN that ignores a Range request, a link
    /// that dies with the body half-written. So these run against a loopback server that answers the way
    /// GitHub does, through the same HttpTransport that ships.
    /// </summary>
    public class ReleaseDownloaderTests : IDisposable
    {
        private readonly string _root = MakeTempDir();

        private static string MakeTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-fetch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private const string Tag = "v1.4.0";

        private static byte[] ZipBytes()
        {
            // The bytes of the package are not what this class is testing - only that whatever arrives is
            // checked before it is trusted. A short body keeps the resume cases quick.
            var body = new byte[40_000];
            for (int i = 0; i < body.Length; i++) body[i] = (byte)(i % 251);
            return body;
        }

        private static string ChecksumOf(byte[] bytes) => Hashing.Sha256Bytes(bytes);

        private LocalGitHub ServeRelease(out byte[] zip)
        {
            var gh = LocalGitHub.Start();
            gh.TagLocation = gh.RepoUrl + "/releases/tag/" + Tag;
            zip = ZipBytes();
            gh.Assets[Tag + "/" + ReleaseFeed.ZipAssetName(Tag)] = zip;
            gh.Assets[Tag + "/" + ReleaseFeed.Sha256AssetName(Tag)] =
                Encoding.UTF8.GetBytes(ChecksumOf(zip) + "  " + ReleaseFeed.ZipAssetName(Tag) + "\n");
            return gh;
        }

        private string DownloadFolder() => Path.Combine(_root, "download");

        // Not static: each test owns its own throwaway download folder, so the helper has to reach the
        // instance field that names it.
        private async Task<FetchBundle> Fetch(LocalGitHub gh, ReleaseDownloader? d = null)
        {
            using (var probe = new HttpRedirectProbe())
            {
                var feed = new ReleaseFeed(probe, gh.RepoUrl);
                return await (d ?? new ReleaseDownloader(new HttpTransport())
                    { MaxAttempts = 4, BaseBackoffMs = 1, IdleTimeoutMs = 5000 }).FetchAsync(
                        feed, Tag, ReleaseFeed.ZipAssetName(Tag), ReleaseFeed.Sha256AssetName(Tag),
                        DownloadFolder(), null, CancellationToken.None);
            }
        }

        // ---------------------------------------------------------------------------------------- the happy path

        [Fact]
        public async Task A_release_is_fetched_and_verified_against_its_own_checksum()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] zip))
            {
                FetchBundle b = await Fetch(gh);

                Assert.True(b.Ok, b.Error);
                Assert.NotNull(b.ZipPath);
                Assert.True(File.Exists(b.ZipPath!));
                Assert.Equal(zip, File.ReadAllBytes(b.ZipPath!));
                Assert.Equal(ChecksumOf(zip), b.Sha256);
                Assert.False(b.Resumed);
                Assert.False(File.Exists(b.ZipPath! + ".part"), "a committed download leaves no part file");
            }
        }

        [Fact]
        public async Task The_checksum_is_fetched_before_the_large_file_is_started()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] _))
            {
                // Delete the checksum asset only. If the order were reversed, this test would download a
                // package and then have nothing to check it with.
                gh.Assets.Remove(Tag + "/" + ReleaseFeed.Sha256AssetName(Tag));

                FetchBundle b = await Fetch(gh);

                Assert.False(b.Ok);
                Assert.Contains("no readable checksum", b.Error);
                Assert.False(File.Exists(Path.Combine(DownloadFolder(), ReleaseFeed.ZipAssetName(Tag))),
                    "a package nobody can verify must not be sitting in the download folder");
            }
        }

        // ------------------------------------------------------------------------------------- the unhappy links

        [Fact]
        public async Task A_download_cut_midway_resumes_where_it_stopped()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] zip))
            {
                string storePath = "/asset-store/" + Tag + "/" + ReleaseFeed.ZipAssetName(Tag);
                gh.CutOnRequest[storePath] = 1;
                gh.CutAfterBytes = zip.Length / 2;

                FetchBundle b = await Fetch(gh);

                Assert.True(b.Ok, b.Error);
                Assert.Equal(zip, File.ReadAllBytes(b.ZipPath!));
                Assert.True(b.Resumed, "the second attempt should have asked for the tail");
                Assert.NotEmpty(gh.RangeRequests);

                // Not "it asked for the halfway mark". Killing the response mid-body loses whatever was still
                // in the socket buffers, so the part on disk stopped at 3946 bytes rather than the 20000 the
                // fake server tried to send - and asking for exactly what was there is the whole point.
                // The claim is that the second request named a tail: a nonzero offset strictly inside the file.
                Assert.All(gh.RangeRequests, r =>
                {
                    long from = long.Parse(r.Substring(r.IndexOf('@') + 1));
                    Assert.True(from > 0 && from < zip.Length, r + " is not a tail of a " + zip.Length + "-byte file");
                });
                Assert.True(b.Attempts >= 2);
            }
        }

        [Fact]
        public async Task A_cache_that_ignores_Range_restarts_from_zero_instead_of_splicing_the_file()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] zip))
            {
                string storePath = "/asset-store/" + Tag + "/" + ReleaseFeed.ZipAssetName(Tag);
                gh.CutOnRequest[storePath] = 1;
                gh.CutAfterBytes = zip.Length / 2;
                gh.IgnoreRanges = true;         // every later answer is the whole file from byte 0

                FetchBundle b = await Fetch(gh);

                Assert.True(b.Ok, b.Error);
                Assert.Equal(zip, File.ReadAllBytes(b.ZipPath!));

                // The tail was still asked for - that is what a resume looks like on the wire - but the answer
                // was the whole file from byte zero, so appending it would have spliced a duplicate of the first
                // few kilobytes into the middle. "Not resumed" is the assertion that the part was started again
                // rather than continued; the byte-for-byte match above is the proof that was done correctly.
                Assert.NotEmpty(gh.RangeRequests);
                Assert.False(b.Resumed);
            }
        }

        [Fact]
        public async Task A_package_that_does_not_match_its_checksum_is_refused_and_the_partial_poisoned()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] _))
            {
                byte[] tampered = ZipBytes();
                tampered[7] ^= 0xFF;
                gh.Assets[Tag + "/" + ReleaseFeed.ZipAssetName(Tag)] = tampered;

                FetchBundle b = await Fetch(gh);

                Assert.False(b.Ok);
                Assert.Contains("do not match", b.Error);
                Assert.Equal(1, b.Attempts);      // the same URL serves the same bytes; hammering it helps nobody

                string zipPath = Path.Combine(DownloadFolder(), ReleaseFeed.ZipAssetName(Tag));
                Assert.False(File.Exists(zipPath));
                Assert.False(File.Exists(zipPath + ".part"), "a poisoned download must not be kept for resuming");
            }
        }

        [Fact]
        public async Task A_checksum_that_names_the_wrong_file_is_still_compared_to_the_bytes()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] zip))
            {
                byte[] other = Encoding.UTF8.GetBytes("some other build");
                gh.Assets[Tag + "/" + ReleaseFeed.Sha256AssetName(Tag)] =
                    Encoding.UTF8.GetBytes(ChecksumOf(other) + "  RenegadesLauncher-v9.9.9.zip\n");

                FetchBundle b = await Fetch(gh);

                Assert.False(b.Ok);
                Assert.Contains("do not match", b.Error);
                Assert.Contains(b.Notes, n => n.Contains("v9.9.9"));
                Assert.False(File.Exists(Path.Combine(DownloadFolder(), ReleaseFeed.ZipAssetName(Tag))));
                Assert.Equal(1, b.Attempts);
                // Retrying cannot help: the digest came from the release's own checksum file, so the same bytes
                // would come back every time. A mismatch that is already explained must fail once and say so.
            }
        }

        [Fact]
        public async Task A_leftover_download_is_reverified_rather_than_believed()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] zip))
            {
                FetchBundle first = await Fetch(gh);
                Assert.True(first.Ok, first.Error);

                // Same server, same run folder: the second pass should notice the zip is already correct and
                // not transfer it again, which is what makes a retried --fetch cheap.
                FetchBundle second = await Fetch(gh);
                Assert.True(second.Ok, second.Error);
                Assert.True(second.AlreadyDownloaded);
                Assert.Equal(0, second.Attempts);
                Assert.Equal(zip, File.ReadAllBytes(second.ZipPath!));
            }
        }

        [Fact]
        public async Task A_leftover_download_that_no_longer_hashes_right_is_fetched_again()
        {
            using (LocalGitHub gh = ServeRelease(out byte[] zip))
            {
                string zipPath = Path.Combine(DownloadFolder(), ReleaseFeed.ZipAssetName(Tag));
                Directory.CreateDirectory(DownloadFolder());
                File.WriteAllBytes(zipPath, new byte[] { 1, 2, 3 });     // a truncated survivor of a crash

                FetchBundle b = await Fetch(gh);

                Assert.False(b.AlreadyDownloaded);
                Assert.True(b.Ok, b.Error);
                Assert.Equal(zip, File.ReadAllBytes(zipPath));
            }
        }

        // --------------------------------------------------------------------------------- checksum spellings

        [Theory]
        [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
        [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
        [InlineData("  0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef RenegadesLauncher-v1.4.0.zip\r\n")]
        [InlineData("﻿\n0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  RenegadesLauncher-v1.4.0.zip\n")]
        public void A_digest_is_found_whatever_way_it_was_written(string text)
        {
            string? hex = ReleaseDownloader.ParseChecksum(text, out _);
            Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", hex);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   \n")]
        [InlineData("<html><body>Rate limit exceeded</body></html>")]
        [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
        [InlineData("z123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
        public void A_file_with_no_digest_in_it_is_not_a_checksum(string text)
        {
            Assert.Null(ReleaseDownloader.ParseChecksum(text, out _));
        }

        [Fact]
        public void The_digest_found_by_a_checksum_file_names_the_file_beside_it()
        {
            string? hex = ReleaseDownloader.ParseChecksum(
                "deadbeef0123456789abcdef0123456789abcdef0123456789abcdef01234567  RenegadesLauncher-v1.4.0.zip\n",
                out string named);
            Assert.NotNull(hex);
            Assert.Equal("RenegadesLauncher-v1.4.0.zip", named);
        }
    }
}
