using System;
using System.IO;

using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

using Renegades.Update;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// The engine against a real web server, over real sockets.
    ///
    /// The FakeTransport tests say the engine reacts correctly to a described failure. These say the
    /// description matches what HTTP actually does: that a Range ask really produces a 206 the transport
    /// reports as partial, that a truncated body really surfaces as a retryable failure rather than a
    /// silently short file, and that the signing chain works on bytes that came off a wire instead of out
    /// of a dictionary. This is the plan's "integration (local static server)" row.
    /// </summary>
    public sealed class HttpTransportTests : IDisposable
    {
        private readonly string _bucket = MakeTempDir();
        private readonly string _install = MakeTempDir();
        private readonly RSA _privateKey;
        private readonly RSA _publicKey;

        public HttpTransportTests()
        {
            _privateKey = RSA.Create(2048);
            _publicKey = RSA.Create();
            _publicKey.ImportParameters(_privateKey.ExportParameters(false));
        }

        private static string MakeTempDir()
        {
            string p = Path.Combine(Path.GetTempPath(), "rg-http-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(p);
            return p;
        }

        public void Dispose()
        {
            _privateKey.Dispose();
            _publicKey.Dispose();
            TryDelete(_bucket);
            TryDelete(_install);
        }

        private static void TryDelete(string dir)
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        /// <summary>Writes one blob into the bucket the way stage does it, and returns its web path.</summary>
        private string PutBlob(byte[] data, string ext, out string sha)
        {
            sha = Hashing.Sha256Bytes(data);
            string rel = "blobs/" + sha.Substring(0, 2) + "/" + sha + ext;
            string full = Path.Combine(_bucket, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, data);
            return rel;
        }

        private string PublishManifest(GameManifest m)
        {
            string json = ManifestIo.Serialize(m);
            File.WriteAllText(Path.Combine(_bucket, "manifest.json"), json, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_bucket, "manifest.sig"),
                              ManifestSigner.SignBytes(Encoding.UTF8.GetBytes(json), _privateKey),
                              new UTF8Encoding(false));
            return "manifest.json";
        }

        private static GameManifest MakeManifest(string baseUrl, byte[] tree, string treeRel, byte[] template, string templateRel)
        {
            var m = new GameManifest
            {
                Build = 5,
                Generated = "2026-12-18T12:00:00Z",
                RequiredClientVersion = "20050408-18:00",
                Login = new LoginEndpoint { Host = "203.0.113.9", Port = 44453 },
                CfgTemplate = new BlobRef { Url = baseUrl + "/" + templateRel, Sha256 = Hashing.Sha256Bytes(template) },
            };
            m.Files.Add(new ManifestFile
            {
                Path = "rg_patch_0026.tre",
                Sha256 = Hashing.Sha256Bytes(tree),
                Size = tree.Length,
                Url = baseUrl + "/" + treeRel,
                TreePriority = 26,
                TreeFlags = "00",
            });
            return m;
        }

        [Fact]
        public async Task A_signed_manifest_served_by_a_real_server_is_accepted()
        {
            byte[] tree = Encoding.UTF8.GetBytes("the bytes of a custom tree");
            byte[] template = Encoding.UTF8.GetBytes(
                "[SharedFile]\r\n\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\r\n\t{{SEARCH_TREE_LINES}}\r\n"
                + "\tsearchTree_00_25=default_patch.tre\r\n");

            using var server = LocalFeedServer.Start(_bucket);
            string treeRel = PutBlob(tree, ".tre", out _);
            string templateRel = PutBlob(template, ".txt", out _);
            PublishManifest(MakeManifest(server.BaseUrl, tree, treeRel, template, templateRel));

            using var transport = new HttpTransport();
            FeedResult r = await ManifestFeed.FetchAsync(transport, ManifestFeed.ManifestUrlFor(server.BaseUrl),
                                                         _publicKey, ContentFilter.CreateDefault(), CancellationToken.None);

            Assert.True(r.SignatureValid);
            Assert.True(r.IsUsable, string.Join(" | ", r.Errors));
            Assert.Equal(5, r.Manifest!.Build);
        }

        [Fact]
        public async Task A_manifest_without_its_signature_file_is_refused_by_the_real_server_too()
        {
            using var server = LocalFeedServer.Start(_bucket);
            File.WriteAllText(Path.Combine(_bucket, "manifest.json"), ManifestIo.Serialize(new GameManifest()), new UTF8Encoding(false));

            using var transport = new HttpTransport();
            FeedResult r = await ManifestFeed.FetchAsync(transport, ManifestFeed.ManifestUrlFor(server.BaseUrl),
                                                         _publicKey, ContentFilter.CreateDefault(), CancellationToken.None);

            Assert.False(r.IsUsable);
            Assert.Contains(r.Errors, e => e.Contains("did not provide a signature"));
        }

        [Fact]
        public async Task A_link_that_dies_mid_body_resumes_over_real_HTTP_with_a_Range_request()
        {
            byte[] content = new byte[40_000];
            new Random(3).NextBytes(content);

            using var server = LocalFeedServer.Start(_bucket);
            string rel = PutBlob(content, ".tre", out string sha);

            server.CutOnRequest[rel] = 1;        // the first attempt dies
            server.CutAfterBytes = 12_000;

            using var transport = new HttpTransport();
            var downloader = new BlobDownloader(transport, _install) { BaseBackoffMs = 10 };

            DownloadOutcome got = await downloader.FetchAsync(
                new DownloadJob { Path = "rg_patch_0026.tre", Url = server.Url(rel), Sha256 = sha, Size = content.Length },
                null, CancellationToken.None);

            Assert.True(got.Ok, got.Error);
            Assert.Equal(2, got.Attempts);
            Assert.True(got.Resumed);

            // The header the server actually saw, and the 206 the transport actually honoured: this is the
            // part of the design FakeTransport can only assert about. The exact offset is however much of
            // the aborted response the socket delivered, so what is pinned here is that it asked for a tail
            // and not for the whole file again.
            Assert.Single(server.RangeRequests);
            string ask = server.RangeRequests[0];
            Assert.StartsWith(rel + "@", ask);
            Assert.InRange(long.Parse(ask.Substring(ask.IndexOf('@') + 1)), 1L, (long)content.Length - 1);

            // Both attempts together moved exactly one copy of the file: no byte spliced in twice.
            Assert.Equal(content.Length, got.BytesTransferred);
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_install, "rg_patch_0026.tre")));
        }

        [Fact]
        public async Task A_blob_the_bucket_does_not_have_fails_with_the_servers_own_words()
        {
            using var server = LocalFeedServer.Start(_bucket);

            using var transport = new HttpTransport();
            var downloader = new BlobDownloader(transport, _install) { BaseBackoffMs = 1, MaxAttempts = 2 };

            DownloadOutcome got = await downloader.FetchAsync(
                new DownloadJob
                {
                    Path = "rg_patch_0026.tre",
                    Url = server.Url("blobs/00/0000000000000000000000000000000000000000000000000000000000000000.tre"),
                    Sha256 = new string('0', 64),
                    Size = 10,
                }, null, CancellationToken.None);

            Assert.False(got.Ok);
            Assert.Equal(2, got.Attempts);
            Assert.Contains("404", got.Error);
            Assert.False(File.Exists(Path.Combine(_install, "rg_patch_0026.tre")));
        }

        /// <summary>
        /// What a feed that is not there yet looks like to the player who clicked Update on it.
        ///
        /// Found by running the launcher window against its own placeholder URL: the log said
        /// "could not read the patch manifest: An error occurred while sending the request." No address, no
        /// reason, nothing to act on - and because HttpClient's HttpRequestException is not a
        /// TransportException, a blob download would have treated a dead link as fatal instead of retrying
        /// it. A refused port, not a made-up hostname, so the test needs no external DNS.
        /// </summary>
        [Fact]
        public async Task A_connection_that_never_became_a_response_names_the_address_that_failed()
        {
            int port;
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start();
                port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }
            string url = "http://127.0.0.1:" + port + "/manifest.json";

            using var transport = new HttpTransport();
            TransportException ex = await Assert.ThrowsAsync<TransportException>(
                () => transport.OpenAsync(url, 0, CancellationToken.None));

            Assert.Contains(url, ex.Message);
            Assert.DoesNotContain("An error occurred while sending the request", ex.Message);

            FeedResult feed = await ManifestFeed.FetchAsync(
                transport, url, _publicKey, ContentFilter.CreateDefault(), CancellationToken.None);
            Assert.Single(feed.Errors);
            Assert.Contains("could not reach the patch server", feed.Errors[0]);
            Assert.Contains(url, feed.Errors[0]);
        }

        /// <summary>
        /// A Cancel press is not a dead link. The transport must keep handing the caller a cancellation,
        /// or a winding-down launcher would retry a download the player already stopped.
        /// </summary>
        [Fact]
        public async Task A_cancellation_stays_a_cancellation()
        {
            using var server = LocalFeedServer.Start(_bucket);
            using var transport = new HttpTransport();

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                transport.OpenAsync(server.Url("manifest.json"), 0, cts.Token));
        }
    }
}
