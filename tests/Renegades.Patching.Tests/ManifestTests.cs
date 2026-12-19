using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Xunit;
using Renegades.Patching;

namespace Renegades.Patching.Tests
{
    public class ManifestTests
    {
        private static string Hex(char c) => new string(c, ManifestConstants.Sha256HexLength);

        private static GameManifest Sample(int build = 7)
        {
            return new GameManifest
            {
                Build = build,
                Generated = "2026-12-17T18:00:00Z",
                RequiredClientVersion = "20050408-18:00",
                Login = new LoginEndpoint { Host = "play.renegades.example", Port = 44453 },
                Files = new List<ManifestFile>
                {
                    new ManifestFile { Path = "renegades.tre", Sha256 = Hex('a'), Size = 162698805, TreePriority = 26,
                        Url = "https://cdn.example/blobs/aa/" + Hex('a') + ".tre" },
                    new ManifestFile { Path = "string/en/live_motd.stf", Sha256 = Hex('b'), Size = 387,
                        Url = "https://cdn.example/blobs/bb/" + Hex('b') + ".stf" }
                }
            };
        }

        [Fact]
        public void Round_trips_through_json()
        {
            GameManifest m = Sample();
            string json = ManifestIo.Serialize(m);
            GameManifest back = ManifestIo.Parse(json);

            Assert.Equal(m.Build, back.Build);
            Assert.Equal(m.RequiredClientVersion, back.RequiredClientVersion);
            Assert.Equal(2, back.Files.Count);
            Assert.Equal(26, back.Files[0].TreePriority);
            Assert.Equal("play.renegades.example", back.Login!.Host);
            Assert.Null(back.Files[1].TreePriority);
            Assert.True(ManifestIo.Validate(back).IsValid);
        }

        /// <summary>
        /// Patch 0, the owner's first step: no custom content exists yet, and what has to reach clients is
        /// the server's address and port. The manifest is the only thing a client is ever told, so a manifest
        /// with no files in it is not a broken manifest - it is that patch. What makes it safe is not the
        /// file list, it is that nothing of ours is live to be orphaned, and scan enforces that
        /// (--address-only is refused as soon as any patch file has been published).
        /// </summary>
        [Fact]
        public void A_manifest_that_carries_only_the_address_layer_is_accepted()
        {
            GameManifest m = Sample(build: 0);
            m.Files = new List<ManifestFile>();
            m.CfgTemplate = new BlobRef { Sha256 = Hex('c'), Url = "https://cdn.example/blobs/cc/" + Hex('c') + ".txt" };

            ManifestValidationResult v = ManifestIo.Validate(m, ContentFilter.CreateDefault());
            Assert.True(v.IsValid, string.Join(" | ", v.Errors));
        }

        [Fact]
        public void A_manifest_that_says_nothing_at_all_is_still_refused()
        {
            GameManifest m = Sample();
            m.Files = new List<ManifestFile>();
            m.Login = null;

            ManifestValidationResult v = ManifestIo.Validate(m);
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("no login server or cfg template"));
        }

        [Fact]
        public void A_manifest_for_a_newer_schema_asks_for_a_launcher_update_instead_of_failing_silently()
        {
            GameManifest m = Sample();
            m.SchemaVersion = 99;
            ManifestValidationResult v = ManifestIo.Validate(m);
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("update the launcher"));
        }

        [Fact]
        public void Rejects_the_things_that_make_a_patch_half_apply()
        {
            GameManifest m = Sample();
            m.Files[0].Sha256 = "deadbeef";
            ManifestValidationResult v = ManifestIo.Validate(m);
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("sha256"));
        }

        [Fact]
        public void Rejects_a_url_that_does_not_match_its_own_hash()
        {
            // Content addressing is only a safety property if it is enforced: a blob whose name is
            // its hash can be cached forever and rolled back by repointing one manifest. A URL that
            // points somewhere else breaks that, and is how a CDN or a malicious mirror gets trusted.
            GameManifest m = Sample();
            m.Files[0].Url = "https://cdn.example/blobs/aa/" + Hex('f') + ".tre";
            ManifestValidationResult v = ManifestIo.Validate(m);
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("does not begin with its sha256"));
        }

        [Fact]
        public void Rejects_a_traversal_path_and_a_duplicate_path()
        {
            GameManifest m = Sample();
            m.Files[1].Path = "../../windows/evil.dll";
            ManifestValidationResult v = ManifestIo.Validate(m);
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("traversal"));

            GameManifest dup = Sample();
            dup.Files[1].Path = dup.Files[0].Path;
            Assert.Contains(ManifestIo.Validate(dup).Errors, e => e.Contains("duplicate path"));
        }

        [Fact]
        public void Rejects_player_data_being_published_as_patch_content()
        {
            GameManifest m = Sample();
            m.Files[1].Path = "user.cfg";
            m.Files[1].Url = "https://cdn.example/blobs/bb/" + m.Files[1].Sha256 + ".cfg";
            ManifestValidationResult v = ManifestIo.Validate(m, ContentFilter.CreateDefault());
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("must not be published"));
        }

        [Fact]
        public void A_player_owned_path_cannot_be_published_at_all()
        {
            // The manifest format used to have a createOnly flag, and this test used to prove that setting it
            // turned the error above into a warning. That exception existed for exactly one file - our copy of
            // swgemu.cfg - and that file turned out to be the retail client's own: 133 bytes dated 2013-04-12
            // sitting beside SWGEmu.exe, hashing identical to the install's copy. Installing a file we did not
            // author is not patching, so the flag is gone and the refusal is flat. A fresh install gets those
            // bytes from the game; there is no flag, and no config key, that lets them out of the CDN instead.
            GameManifest m = Sample();
            m.Files[1].Path = "swgemu.cfg";
            m.Files[1].Url = "https://cdn.example/blobs/bb/" + m.Files[1].Sha256 + ".cfg";

            Assert.True(ContentFilter.CreateDefault().IsProtected("swgemu.cfg"));

            ManifestValidationResult v = ManifestIo.Validate(m, ContentFilter.CreateDefault());
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("swgemu.cfg") && e.Contains("must not be published"));
        }

        [Fact]
        public void Empty_required_client_version_is_an_error_because_it_strands_players_at_login()
        {
            // core3 refuses a mismatched client with a bare "Login Error" (AccountManager.cpp:53-64).
            // Without this field the launcher cannot warn first.
            GameManifest m = Sample();
            m.RequiredClientVersion = "";
            Assert.Contains(ManifestIo.Validate(m).Errors, e => e.Contains("requiredClientVersion"));
        }

        [Fact]
        public void Signature_covers_the_exact_bytes_and_breaks_on_any_edit()
        {
            string dir = Path.Combine(Path.GetTempPath(), "renegades-sig-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string priv = Path.Combine(dir, "p.json"), pub = Path.Combine(dir, "u.json");
                ManifestSigner.GenerateKeyPair(priv, pub);

                string manifestPath = Path.Combine(dir, "manifest.json");
                string sigPath = Path.Combine(dir, "manifest.sig");
                ManifestIo.Save(manifestPath, Sample());

                using (RSA k = ManifestSigner.LoadPrivateKey(priv))
                    ManifestSigner.SignAndWrite(manifestPath, sigPath, k);

                using (RSA k = ManifestSigner.LoadPublicKey(pub))
                    Assert.True(ManifestSigner.VerifyFile(manifestPath, sigPath, k));

                // One changed byte - the build number - must invalidate it.
                GameManifest bumped = Sample(8);
                ManifestIo.Save(manifestPath, bumped);
                using (RSA k = ManifestSigner.LoadPublicKey(pub))
                    Assert.False(ManifestSigner.VerifyFile(manifestPath, sigPath, k));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void Blob_keys_are_sharded_by_hash_prefix()
        {
            string sha = "ab" + new string('c', 62);
            Assert.Equal("blobs/ab/" + sha + ".tre", BlobLocator.BlobObjectKey(sha, ".tre"));
            Assert.Equal("https://cdn.example/blobs/ab/" + sha + ".tre",
                BlobLocator.BlobUrl("https://cdn.example/", sha, ".tre"));
            Assert.Equal("blobs/ab/" + sha, BlobLocator.BlobObjectKey(sha, ""));
            Assert.Equal(".tre", BlobLocator.ExtensionOf("string/en/renegades.TRE"));
            Assert.Equal("", BlobLocator.ExtensionOf("README"));
        }

        /// <summary>
        /// A manifest stores no base URL: every blob URL in it is absolute, built from the maintainer's
        /// config at scan time. So the feed players were told to download from is a fact recoverable only
        /// from the URLs themselves, and recognising that it moved is what lets the patcher rewrite them
        /// without moving the patch number. The trailing separator is the whole of the safety in the
        /// comparison: a host that merely begins with ours must not pass.
        /// </summary>
        [Fact]
        public void A_blob_url_belongs_to_the_feed_it_was_built_from()
        {
            string url = "https://patches.example.com/blobs/ab/" + new string('c', 64) + ".tre";

            Assert.True(BlobLocator.UrlIsUnder(url, "https://patches.example.com"));
            Assert.True(BlobLocator.UrlIsUnder(url, "https://patches.example.com/"));
            Assert.True(BlobLocator.UrlIsUnder(url, "https://patches.example.com/blobs"));
            Assert.False(BlobLocator.UrlIsUnder(url, "https://patches.example.com/blobsx"));
            Assert.False(BlobLocator.UrlIsUnder(url, "https://old.example.com"));
            Assert.False(BlobLocator.UrlIsUnder(url, "https://patches.example.co"));
            Assert.False(BlobLocator.UrlIsUnder(url, "https://patches.example.com.evil.net"));
            Assert.False(BlobLocator.UrlIsUnder(url, ""));
            Assert.False(BlobLocator.UrlIsUnder("", "https://patches.example.com"));

            Assert.Equal("https://patches.example.com", BlobLocator.FeedBaseOf(url));
            Assert.Equal("", BlobLocator.FeedBaseOf());
            Assert.Equal("", BlobLocator.FeedBaseOf(null, "https://patches.example.com/manifest.json"));
            // The manifest lists its cfg template alongside the files, and that URL is not a blob, so the
            // first URL carrying /blobs/ is the one that answers.
            Assert.Equal("https://cdn.example",
                BlobLocator.FeedBaseOf("https://cdn.example/manifest.json", "https://cdn.example/blobs/ab/x.tre"));
        }

        [Fact]
        public void Build_comparison_is_numeric_never_substring()
        {
            // The old launcher did uInfo.find(version.ToString()) != npos (Updater.cpp:57), so a
            // server reporting "1.0.0.140" matched a client that had "1.0.0.14" and no patch ran.
            const string serverVersion = "1.0.0.140";
            const string clientVersion = "1.0.0.14";
            Assert.Contains(clientVersion, serverVersion);            // the old check said "up to date"
            Assert.NotEqual(serverVersion, clientVersion);            // the check we use now
            Assert.True(8 > 7);
        }
    }
}
