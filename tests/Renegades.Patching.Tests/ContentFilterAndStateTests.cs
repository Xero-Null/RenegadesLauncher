using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using Renegades.Patching;
using Renegades.Update;

namespace Renegades.Patching.Tests
{
    public class ContentFilterTests
    {
        [Theory]
        [InlineData("user.cfg", true)]
        [InlineData("options.cfg", true)]
        [InlineData("swgemu.cfg", true)]
        [InlineData("profiles/xero/Renegades/favorites.txt", true)]
        [InlineData("characterlist_xero.txt", true)]
        [InlineData("logs/output.log", true)]
        [InlineData("update/newlauncher.exe", true)]
        [InlineData("keys/manifest.private.json", true)]
        [InlineData("launcher-state.json", true)]
        [InlineData("renegades.tre", false)]
        [InlineData("string/en/live_motd.stf", false)]
        [InlineData("SWGEmu.exe", false)]
        // The launcher's own files. A patch that names any of these is refused outright, which is the
        // point: the release feed and the content feed must not both own the same file.
        [InlineData("RenegadesLauncher.exe", true)]
        [InlineData("RenegadesLauncher.exe.config", true)]
        [InlineData("RenegadesSelfUpdater.exe", true)]
        [InlineData("RenegadesSelfUpdater.exe.config", true)]
        [InlineData("Renegades.Update.dll", true)]
        [InlineData("RGDLLS/Renegades.Patching.dll", true)]
        [InlineData("RGDLLS/System.Text.Json.dll", true)]
        public void Player_and_launcher_files_are_protected(string path, bool protectedExpected)
        {
            Assert.Equal(protectedExpected, ContentFilter.CreateDefault().IsProtected(path));
        }

        /// <summary>
        /// The protection is written in terms of the release layout rather than as a second list of file
        /// names, so this test is what keeps the two from drifting: change what a release ships and this
        /// says so, instead of a launcher file quietly becoming publishable content again.
        /// </summary>
        [Fact]
        public void Every_file_a_release_ships_is_protected_from_the_content_feed()
        {
            ContentFilter f = ContentFilter.CreateDefault();
            Assert.True(f.IsProtected(PackageLayout.LauncherExe));
            Assert.True(f.IsProtected(PackageLayout.LauncherConfig));
            Assert.True(f.IsProtected(PackageLayout.UpdaterExe));
            Assert.True(f.IsProtected(PackageLayout.UpdaterConfig));
            Assert.True(f.IsProtected(PackageLayout.DependencyFolder + "/anything.dll"));

            Assert.NotEmpty(PackageLayout.UpdaterRootDlls);
            foreach (string rootDll in PackageLayout.UpdaterRootDlls)
                Assert.True(f.IsProtected(rootDll), rootDll + " ships at the root, so the feed must not own it");

            // Game content stays patchable. Without this, the rule above could be satisfied by a list
            // that protects everything, which would stop the patch feed working at all.
            Assert.False(f.IsProtected("renegades.tre"));
            Assert.False(f.IsProtected("SWGEmu.exe"));
        }

        /// <summary>
        /// What the protection is FOR. A manifest naming one of our own executables is not skipped on the
        /// way past - it is refused, so the bad feed never reaches a player's machine at all. The plan
        /// layer keeps its own net (see Blocked), but the door is here.
        /// </summary>
        [Fact]
        public void A_manifest_naming_a_launcher_file_is_refused_not_skipped()
        {
            var m = new GameManifest
            {
                Build = 1,
                RequiredClientVersion = "20050408-18:00",
                Login = new LoginEndpoint { Host = "play.renegades.example", Port = 44453 },
                Files = new List<ManifestFile>
                {
                    new ManifestFile
                    {
                        Path = PackageLayout.LauncherExe,
                        Sha256 = new string('a', 64),
                        Size = 243_200,
                        Url = "https://cdn.example/blobs/aa/" + new string('a', 64) + ".exe",
                    },
                },
            };

            ManifestValidationResult v = ManifestIo.Validate(m, ContentFilter.CreateDefault());
            Assert.False(v.IsValid);
            Assert.Contains(v.Errors, e => e.Contains("must not be published at all"));
        }

        /// <summary>
        /// The scan side of the same rule: a publish source tree that happens to contain the launcher (it
        /// sits in the same folder during development) is not offered up as content. IsIgnored and
        /// IsProtected consult one list, which is what keeps "we don't publish it" and "we don't touch it"
        /// from drifting apart.
        /// </summary>
        [Fact]
        public void The_launcher_files_are_skipped_when_scanning_a_publish_source()
        {
            ContentFilter f = ContentFilter.CreateDefault();
            Assert.True(f.IsIgnored(PackageLayout.LauncherExe));
            Assert.True(f.IsIgnored(PackageLayout.UpdaterExe));
            Assert.True(f.IsIgnored(PackageLayout.DependencyFolder + "/Renegades.Update.dll"));
            Assert.False(f.IsIgnored("renegades.tre"));
        }

        [Fact]
        public void Negation_carves_an_exception_out_of_an_earlier_rule()
        {
            ContentFilter f = ContentFilter.Load(null, new[] { "clientdata/**", "!clientdata/keep.tre" });
            Assert.True(f.IsIgnored("clientdata/scratch.tmp"));
            Assert.False(f.IsIgnored("clientdata/keep.tre"));
        }

        [Fact]
        public void A_directory_rule_covers_everything_under_it()
        {
            ContentFilter f = ContentFilter.Load(null, new[] { "snapshot" });
            Assert.True(f.IsIgnored("snapshot/whatever.bin"));
            Assert.True(f.IsIgnored("snapshot"));
        }

        [Fact]
        public void An_ignore_file_in_the_content_tree_is_honoured()
        {
            string dir = Path.Combine(Path.GetTempPath(), "renegades-ignore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, ".patchignore"), "# comment\n\nswgemu_live.cfg\nswgemu_login.cfg\n");
                ContentFilter f = ContentFilter.Load(Path.Combine(dir, ".patchignore"));
                Assert.True(f.IsIgnored("swgemu_live.cfg"));
                Assert.True(f.IsIgnored("swgemu_login.cfg"));
                Assert.False(f.IsIgnored("renegades.tre"));
                // Generated files are excluded from publish, but they are still not protected from the
                // launcher itself - it owns them.
                Assert.False(f.IsProtected("renegades.tre"));
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    public class LocalStateTests
    {
        [Fact]
        public void Corrupt_state_degrades_to_rehashing_everything_never_to_assuming_current()
        {
            string dir = Path.Combine(Path.GetTempPath(), "renegades-state-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "launcher-state.json");

                File.WriteAllText(path, "{ this is not json");
                LocalState afterGarbage = LocalState.Load(path);
                Assert.Equal(-1, afterGarbage.AppliedBuild);
                Assert.Empty(afterGarbage.Files);

                File.Delete(path);
                LocalState missing = LocalState.Load(path);
                Assert.Equal(-1, missing.AppliedBuild);

                missing.Put("renegades.tre", new string('a', 64), 100, 7);
                missing.AppliedBuild = 12;
                missing.Save(path);

                LocalState reloaded = LocalState.Load(path);
                Assert.Equal(12, reloaded.AppliedBuild);
                Assert.True(reloaded.TryGet("RENEGADES.TRE", out LocalEntry e));   // paths are case-insensitive
                Assert.Equal(100, e.Size);
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    public class HashingTests
    {
        [Fact]
        public void Hashes_are_lowercase_hex_and_stable_regardless_of_buffering()
        {
            // Known vector for the empty input, so the hex helper itself is pinned.
            Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Hashing.Sha256Bytes(new byte[0]));
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Hashing.Sha256Bytes(System.Text.Encoding.UTF8.GetBytes("abc")));

            string dir = Path.Combine(Path.GetTempPath(), "renegades-hash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                // Larger than the 128 KB read buffer, to prove streaming is not accidentally truncating.
                string path = Path.Combine(dir, "big.tre");
                byte[] payload = new byte[200_000];
                new Random(1234).NextBytes(payload);
                File.WriteAllBytes(path, payload);

                string fromFile = Hashing.Sha256File(path);
                Assert.Equal(Hashing.Sha256Bytes(payload), fromFile);
                Assert.True(Hashing.IsSha256Hex(fromFile));
                Assert.False(Hashing.IsSha256Hex(fromFile.ToUpperInvariant()));
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
