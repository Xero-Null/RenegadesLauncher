using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Renegades.Update;      // DownloadOutcome moved here with the shared download rules
using Xunit;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// The download half of the launcher. Every case here is a thing that happens to real players: a
    /// link that dies at 40 MB, a cache that drops the Range header, a bucket that no longer holds the
    /// bytes the manifest describes. The guarantee under test is the one the old launcher broke -
    /// CurlHelper.cpp:82 opened the destination with "wb", truncating a good file, and :88 ignored the
    /// curl return code, so a half-download became the player's file and stayed that way.
    /// </summary>
    public class BlobDownloaderTests : IDisposable
    {
        private readonly string _root = MakeTempDir();

        private static string MakeTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-dl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private static string Sha(byte[] data) => Hashing.Sha256Bytes(data);

        private static BlobDownloader Downloader(FakeTransport t, string root)
            => new BlobDownloader(t, root) { BaseBackoffMs = 1, IdleTimeoutMs = 5000 };

        private static DownloadJob Job(string path, byte[] content, string url)
            => new DownloadJob { Path = path, Url = url, Sha256 = Sha(content), Size = content.Length };

        [Fact]
        public async Task A_download_is_put_in_place_only_after_it_hashes_right()
        {
            byte[] content = Encoding.UTF8.GetBytes("a whole new tree");
            FakeTransport t = new FakeTransport();
            string url = "https://cdn/blobs/aa/x.tre";
            t.Files[url] = content;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(Job("rg_patch_0026.tre", content, url), null, CancellationToken.None);

            Assert.True(got.Ok, got.Error);
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_root, "rg_patch_0026.tre")));
            Assert.False(File.Exists(Path.Combine(_root, "rg_patch_0026.tre.part")),
                "the part file must not survive a successful commit");
        }

        [Fact]
        public async Task A_link_that_dies_halfway_resumes_from_the_bytes_already_on_disk()
        {
            byte[] content = new byte[3000];
            new Random(7).NextBytes(content);

            FakeTransport t = new FakeTransport();
            string url = "https://cdn/blobs/aa/big.tre";
            t.Files[url] = content;
            t.CutAfter[url] = 1;      // the first attempt dies at 1000 bytes
            t.CutAtBytes = 1000;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(Job("rg_patch_0026.tre", content, url), null, CancellationToken.None);

            Assert.True(got.Ok, got.Error);
            Assert.Equal(2, got.Attempts);
            Assert.True(got.Resumed);
            Assert.Contains(url + "@1000", t.Requests);            // asked for the tail, not the whole file
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_root, "rg_patch_0026.tre")));
        }

        [Fact]
        public async Task A_cache_that_ignores_Range_restarts_the_part_instead_of_splicing_a_duplicate()
        {
            byte[] content = new byte[3000];
            new Random(11).NextBytes(content);

            FakeTransport t = new FakeTransport { HonorRanges = false };
            string url = "https://cdn/blobs/aa/big.tre";
            t.Files[url] = content;
            t.CutAfter[url] = 1;
            t.CutAtBytes = 1000;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(Job("rg_patch_0026.tre", content, url), null, CancellationToken.None);

            // The downloader asked for bytes 1000 onward; the fake answers with the WHOLE file, from zero,
            // saying so. Appending that body to the 1000 bytes already on disk would produce a 4000-byte
            // file with the first 1000 bytes spliced in twice, so the part is restarted instead.
            Assert.True(got.Ok, got.Error);
            Assert.False(got.Resumed, "a 200 answer to a Range ask is not a resume");
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_root, "rg_patch_0026.tre")));
            Assert.Equal(new[] { url + "@0", url + "@1000" }, t.Requests);
        }

        [Fact]
        public async Task Bytes_that_do_not_match_the_manifest_are_never_put_in_place()
        {
            byte[] claimed = Encoding.UTF8.GetBytes("what the manifest says");
            byte[] served = Encoding.UTF8.GetBytes("what the bucket actually holds");

            FakeTransport t = new FakeTransport();
            string url = "https://cdn/blobs/aa/lie.tre";
            t.Files[url] = served;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(new DownloadJob
                {
                    Path = "rg_patch_0026.tre",
                    Url = url,
                    Sha256 = Sha(claimed),
                    Size = served.Length,
                }, null, CancellationToken.None);

            Assert.False(got.Ok);
            Assert.True(got.HashMismatch);
            Assert.Contains("do not match the manifest", got.Error);
            Assert.False(File.Exists(Path.Combine(_root, "rg_patch_0026.tre")), "a mismatched file must not appear");
            Assert.False(File.Exists(Path.Combine(_root, "rg_patch_0026.tre.part")),
                "poisoned bytes must not be kept for a resume that would mismatch again");
        }

        [Fact]
        public async Task A_hash_mismatch_is_not_retried_because_the_same_URL_would_answer_the_same_way()
        {
            FakeTransport t = new FakeTransport();
            string url = "https://cdn/blobs/aa/lie.tre";
            t.Files[url] = Encoding.UTF8.GetBytes("anything");

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(new DownloadJob { Path = "a.tre", Url = url, Sha256 = new string('0', 64), Size = 8 },
                    null, CancellationToken.None);

            Assert.False(got.Ok);
            Assert.Equal(1, got.Attempts);
            Assert.Equal(1, t.OpenCount(url));
        }

        [Fact]
        public async Task A_connection_that_refuses_is_retried_with_a_backoff()
        {
            byte[] content = Encoding.UTF8.GetBytes("eventually");
            FakeTransport t = new FakeTransport { FailFirstOpens = 2 };
            string url = "https://cdn/blobs/aa/x.tre";
            t.Files[url] = content;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(Job("a.tre", content, url), null, CancellationToken.None);

            Assert.True(got.Ok, got.Error);
            Assert.Equal(3, got.Attempts);
        }

        [Fact]
        public async Task A_manifest_path_that_escalates_out_of_the_install_is_refused_before_anything_is_fetched()
        {
            FakeTransport t = new FakeTransport();
            byte[] content = Encoding.UTF8.GetBytes("payload");
            string url = "https://cdn/blobs/aa/evil.tre";
            t.Files[url] = content;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(new DownloadJob { Path = "../../windows/evil.tre", Url = url, Sha256 = Sha(content), Size = content.Length },
                    null, CancellationToken.None);

            Assert.False(got.Ok);
            Assert.Empty(t.Requests);       // not one byte asked for
        }

        [Fact]
        public async Task Replacing_a_file_leaves_the_old_one_in_place_until_the_new_one_is_verified()
        {
            string target = Path.Combine(_root, "rg_patch_0026.tre");
            File.WriteAllBytes(target, Encoding.UTF8.GetBytes("the bytes that already worked"));

            byte[] content = Encoding.UTF8.GetBytes("brand new bytes for the same slot");
            FakeTransport t = new FakeTransport();
            string url = "https://cdn/blobs/bb/x.tre";
            t.Files[url] = content;

            DownloadOutcome got = await Downloader(t, _root).FetchAsync(Job("rg_patch_0026.tre", content, url),
                null, CancellationToken.None);

            Assert.True(got.Ok, got.Error);
            Assert.Equal(content, File.ReadAllBytes(target));

            // And the failure case: a bad payload must leave the working file exactly as it was.
            FakeTransport bad = new FakeTransport();
            string badUrl = "https://cdn/blobs/bb/lie.tre";
            bad.Files[badUrl] = Encoding.UTF8.GetBytes("corrupt");
            DownloadOutcome again = await Downloader(bad, _root).FetchAsync(
                new DownloadJob { Path = "rg_patch_0026.tre", Url = badUrl, Sha256 = new string('0', 64), Size = 8 },
                null, CancellationToken.None);

            Assert.False(again.Ok);
            Assert.Equal(content, File.ReadAllBytes(target));
        }

        [Fact]
        public async Task Nested_folders_for_loose_content_are_created_as_needed()
        {
            byte[] content = Encoding.UTF8.GetBytes("motd text");
            FakeTransport t = new FakeTransport();
            string url = "https://cdn/blobs/56/x.stf";
            t.Files[url] = content;

            DownloadOutcome got = await Downloader(t, _root)
                .FetchAsync(Job("string/en/live_motd.stf", content, url), null, CancellationToken.None);

            Assert.True(got.Ok, got.Error);
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_root, "string", "en", "live_motd.stf")));
        }
    }
}
