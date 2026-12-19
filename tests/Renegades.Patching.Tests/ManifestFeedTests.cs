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
    /// The trust boundary of the whole launcher: one HTTP GET decides what a player's install becomes.
    /// These tests pin the order the answer is believed in - bytes, then signature, then parse - and
    /// that a refusal leaves nothing behind. The launcher it replaces downloaded an unsigned .exe over
    /// plain HTTP and ran it as Administrator (LauncherWindow.h:433-441); nothing here may regress to
    /// "we fetched it, so we act on it".
    /// </summary>
    public sealed class ManifestFeedTests : IDisposable
    {
        private const string BaseUrl = "https://patch.renegades.example";
        private const string ManifestUrl = BaseUrl + "/manifest.json";

        private readonly RSA _privateKey;
        private readonly RSA _publicKey;

        public ManifestFeedTests()
        {
            // 2048 here, not the production 3072: this class builds a pair per test, and the key length
            // is not what is under test - the ORDER of verification is.
            _privateKey = RSA.Create(2048);
            RSAParameters pub = _privateKey.ExportParameters(false);
            _publicKey = RSA.Create();
            _publicKey.ImportParameters(pub);
        }

        public void Dispose()
        {
            _privateKey.Dispose();
            _publicKey.Dispose();
        }

        private static string BlobUrl(byte[] data, string ext)
        {
            string sha = Hashing.Sha256Bytes(data);
            return "https://patch.renegades.example/blobs/" + sha.Substring(0, 2) + "/" + sha + ext;
        }

        private static GameManifest MakeManifest()
        {
            byte[] tree = Encoding.UTF8.GetBytes("a custom tree");
            byte[] template = Encoding.UTF8.GetBytes(
                "[SharedFile]\r\n\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\r\n\t{{SEARCH_TREE_LINES}}\r\n"
                + "\tsearchTree_00_25=default_patch.tre\r\n");

            var m = new GameManifest
            {
                Build = 7,
                Generated = "2026-12-18T12:00:00Z",
                RequiredClientVersion = "20050408-18:00",
                Login = new LoginEndpoint { Host = "203.0.113.9", Port = 44453 },
                CfgTemplate = new BlobRef { Url = BlobUrl(template, ".txt"), Sha256 = Hashing.Sha256Bytes(template) },
            };
            m.Files.Add(new ManifestFile
            {
                Path = "rg_patch_0026.tre",
                Sha256 = Hashing.Sha256Bytes(tree),
                Size = tree.Length,
                Url = BlobUrl(tree, ".tre"),
                TreePriority = 26,
                TreeFlags = "00",
            });
            return m;
        }

        /// <summary>What a correctly published feed looks like: manifest.json and manifest.sig beside it.</summary>
        private FakeTransport PublishedFeed(GameManifest m, out byte[] manifestBytes)
        {
            manifestBytes = Encoding.UTF8.GetBytes(ManifestIo.Serialize(m));
            string sig = ManifestSigner.SignBytes(manifestBytes, _privateKey);

            FakeTransport t = new FakeTransport();
            t.Files[ManifestUrl] = manifestBytes;
            t.Files[ManifestFeed.SignatureUrlFor(ManifestUrl)] = Encoding.UTF8.GetBytes(sig);
            return t;
        }

        private Task<FeedResult> Fetch(ITransport t)
            => ManifestFeed.FetchAsync(t, ManifestUrl, _publicKey, ContentFilter.CreateDefault(), CancellationToken.None);

        [Fact]
        public void The_feed_URL_is_the_bucket_root_plus_one_file()
        {
            Assert.Equal("https://cdn.example/manifest.json", ManifestFeed.ManifestUrlFor("https://cdn.example"));
            Assert.Equal("https://cdn.example/manifest.json", ManifestFeed.ManifestUrlFor("https://cdn.example/"));
        }

        [Fact]
        public void The_signature_is_asked_for_by_the_name_the_bucket_holds_it_under()
        {
            // stage/publish write manifest.sig next to manifest.json. Asking for manifest.json.sig is a
            // 404, and the refusal a player would see reads like the maintainer forgot to sign - while
            // everything on the server side is correct. This is the pair, stated once, and tested.
            Assert.Equal("https://cdn.example/manifest.json", ManifestFeed.ManifestUrlFor("https://cdn.example/"));
            Assert.Equal("https://cdn.example/manifest.sig", ManifestFeed.SignatureUrlFor("https://cdn.example/manifest.json"));
        }

        [Fact]
        public async Task A_signed_manifest_from_the_feed_is_accepted()
        {
            FakeTransport t = PublishedFeed(MakeManifest(), out _);

            FeedResult r = await Fetch(t);

            Assert.True(r.SignatureValid);
            Assert.True(r.IsUsable, string.Join(" | ", r.Errors));
            Assert.NotNull(r.Manifest);
            Assert.Equal(7, r.Manifest!.Build);
            Assert.Equal("203.0.113.9", r.Manifest.Login!.Host);
        }

        [Fact]
        public async Task A_manifest_changed_after_it_was_signed_is_refused()
        {
            GameManifest m = MakeManifest();
            FakeTransport t = PublishedFeed(m, out byte[] bytes);

            // One byte. "build": 7 -> 8, which is all a player needs to be told to install nothing, or to
            // be pointed at a blob list the signature never covered.
            string tampered = Encoding.UTF8.GetString(bytes).Replace("\"build\": 7", "\"build\": 8");
            Assert.NotEqual(tampered, Encoding.UTF8.GetString(bytes));
            t.Files[ManifestUrl] = Encoding.UTF8.GetBytes(tampered);

            FeedResult r = await Fetch(t);

            Assert.False(r.SignatureValid);
            Assert.Null(r.Manifest);
            Assert.False(r.IsUsable);
            Assert.Contains(r.Errors, e => e.Contains("signature does not verify"));
            Assert.Contains(r.Errors, e => e.Contains("Nothing was changed on this install"));
        }

        [Fact]
        public async Task A_manifest_signed_with_some_other_key_is_refused()
        {
            using RSA other = RSA.Create(2048);
            byte[] bytes = Encoding.UTF8.GetBytes(ManifestIo.Serialize(MakeManifest()));

            FakeTransport t = new FakeTransport();
            t.Files[ManifestUrl] = bytes;
            t.Files[ManifestFeed.SignatureUrlFor(ManifestUrl)] = Encoding.UTF8.GetBytes(ManifestSigner.SignBytes(bytes, other));

            FeedResult r = await Fetch(t);

            Assert.False(r.SignatureValid);
            Assert.Contains(r.Errors, e => e.Contains("different key than the one built into this launcher"));
        }

        [Fact]
        public async Task A_manifest_with_no_signature_is_refused_not_warned_about()
        {
            byte[] bytes = Encoding.UTF8.GetBytes(ManifestIo.Serialize(MakeManifest()));

            FakeTransport t = new FakeTransport();
            t.Files[ManifestUrl] = bytes;         // and no .sig: the 404 the fake throws for a missing URL

            FeedResult r = await Fetch(t);

            Assert.False(r.IsUsable);
            Assert.False(r.SignatureValid);
            Assert.Contains(r.Errors, e => e.Contains("did not provide a signature"));

            // The manifest came back and only its signature did not, so this is NOT the launcher's
            // "patching service is down, you can play anyway" case: a missing signature is also what an
            // altered bucket looks like, and wording that as a transient outage teaches players to
            // shrug off a tamper signal. The window has to show the real reason.
            Assert.False(r.ServiceUnavailable, "a present manifest with no signature is a refusal, not an outage");
        }

        [Fact]
        public async Task A_valid_signature_over_something_that_is_not_a_manifest_is_still_refused()
        {
            // Signed, so the signature check is not the thing catching it. This is the second gate: the
            // bytes are ours, but they are not a manifest.
            byte[] bytes = Encoding.UTF8.GetBytes("<html><body>502 Bad Gateway</body></html>");

            FakeTransport t = new FakeTransport();
            t.Files[ManifestUrl] = bytes;
            t.Files[ManifestFeed.SignatureUrlFor(ManifestUrl)] = Encoding.UTF8.GetBytes(ManifestSigner.SignBytes(bytes, _privateKey));

            FeedResult r = await Fetch(t);

            Assert.True(r.SignatureValid);
            Assert.False(r.IsUsable);
            Assert.Null(r.Manifest);
            Assert.Contains(r.Errors, e => e.Contains("not readable JSON") || e.Contains("could not be parsed"));
        }

        [Fact]
        public async Task A_manifest_for_a_newer_schema_tells_the_player_to_update_the_launcher_first()
        {
            GameManifest m = MakeManifest();
            m.SchemaVersion = 2;

            FakeTransport t = PublishedFeed(m, out _);
            FeedResult r = await Fetch(t);

            Assert.False(r.IsUsable);
            Assert.Contains(r.Errors, e => e.Contains("Update the launcher before patching"));
        }

        [Fact]
        public async Task A_manifest_that_names_the_players_own_file_is_refused_even_though_it_is_signed()
        {
            GameManifest m = MakeManifest();
            byte[] bytes = Encoding.UTF8.GetBytes("a player's own settings file");
            m.Files.Add(new ManifestFile
            {
                Path = "user.cfg",
                Sha256 = Hashing.Sha256Bytes(bytes),
                Size = bytes.Length,
                Url = BlobUrl(bytes, ".cfg"),
            });

            FakeTransport t = PublishedFeed(m, out _);
            FeedResult r = await Fetch(t);

            Assert.True(r.SignatureValid, "the signature is fine; the manifest is still not one we act on");
            Assert.False(r.IsUsable);
            Assert.Contains(r.Errors, e => e.Contains("user.cfg") && e.Contains("must not be published"));
        }

        [Fact]
        public async Task A_response_too_big_to_be_a_manifest_is_refused_before_it_is_read()
        {
            FakeTransport t = new FakeTransport();
            byte[] huge = new byte[ManifestFeed.MaxManifestBytes + 1024];     // zeros: 4 MB of NUL is not JSON either
            t.Files[ManifestUrl] = huge;
            t.Files[ManifestFeed.SignatureUrlFor(ManifestUrl)] = Encoding.UTF8.GetBytes(ManifestSigner.SignBytes(huge, _privateKey));

            FeedResult r = await Fetch(t);

            Assert.False(r.IsUsable);
            Assert.Contains(r.Errors, e => e.Contains("larger than") && e.Contains("refusing to read it"));
        }

        [Fact]
        public async Task A_bucket_answering_with_404_becomes_one_plain_message()
        {
            FeedResult r = await Fetch(new FakeTransport());

            Assert.False(r.IsUsable);
            Assert.Single(r.Errors);
            Assert.Contains("could not reach the patch server", r.Errors[0]);

            // The bucket itself gave no manifest: nothing was published, or the host is dead. That is the
            // case the window words as one plain red sentence while still offering Play, rather than
            // quoting "answered 404 Not Found" at a player who may already be current.
            Assert.True(r.ServiceUnavailable, "no manifest at all is an outage, not a refusal");
        }

        [Fact]
        public async Task The_cfg_template_is_refused_when_the_bucket_holds_different_bytes()
        {
            byte[] template = Encoding.UTF8.GetBytes("[SharedFile]\r\n");
            string url = BlobUrl(template, ".txt");

            FakeTransport t = new FakeTransport();
            t.Files[url] = Encoding.UTF8.GetBytes("[SharedFile]\r\n\tnetworkBypass=true\r\n");

            await Assert.ThrowsAsync<InvalidDataException>(
                () => ManifestFeed.FetchVerifiedTextAsync(t, url, Hashing.Sha256Bytes(template), 64 * 1024, CancellationToken.None));
        }

        [Fact]
        public async Task The_cfg_template_that_hashes_right_is_handed_over_as_text()
        {
            byte[] template = Encoding.UTF8.GetBytes("[SharedFile]\r\n\tmaxSearchPriority={{MAX_SEARCH_PRIORITY}}\r\n");
            string url = BlobUrl(template, ".txt");

            FakeTransport t = new FakeTransport();
            t.Files[url] = template;

            string? text = await ManifestFeed.FetchVerifiedTextAsync(
                t, url, Hashing.Sha256Bytes(template), 64 * 1024, CancellationToken.None);

            Assert.NotNull(text);
            Assert.Contains("maxSearchPriority", text!);
        }

        [Fact]
        public void The_key_built_into_the_launcher_has_to_be_a_public_key()
        {
            // The launcher embeds this JSON rather than reading a file from the game folder, where it
            // could be swapped next to a forged manifest. Two things worth pinning: it accepts the real
            // shape, and it refuses a private key handed to it as if it were public.
            RSAParameters p = _privateKey.ExportParameters(false);
            string json = "{\"kind\":\"public\",\"n\":\"" + Convert.ToBase64String(p.Modulus!)
                          + "\",\"e\":\"" + Convert.ToBase64String(p.Exponent!) + "\"}";

            using (RSA loaded = ManifestSigner.LoadPublicKeyJson(json))
            {
                byte[] data = Encoding.UTF8.GetBytes("anything");
                Assert.True(ManifestSigner.VerifyBytes(data, ManifestSigner.SignBytes(data, _privateKey), loaded));
            }

            Assert.Throws<InvalidDataException>(() => ManifestSigner.LoadPublicKeyJson("{\"kind\":\"private\",\"n\":\"AQAB\",\"e\":\"AQAB\"}"));
            Assert.Throws<InvalidDataException>(() => ManifestSigner.LoadPublicKeyJson("{\"kind\":\"public\",\"n\":\"\",\"e\":\"\"}"));
        }
    }
}
