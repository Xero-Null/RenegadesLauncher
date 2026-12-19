using System;
using System.IO;
using Xunit;
using Renegades.Patching;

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
        public void Player_and_launcher_files_are_protected(string path, bool protectedExpected)
        {
            Assert.Equal(protectedExpected, ContentFilter.CreateDefault().IsProtected(path));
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
