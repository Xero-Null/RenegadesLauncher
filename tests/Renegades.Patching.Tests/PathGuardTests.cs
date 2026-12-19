using System;
using Xunit;
using Renegades.Patching;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// The old launcher trusted a &lt;Directory&gt; string straight out of the website XML and hand-built
    /// paths from it (LauncherWindow.h:1082 even created "/string" at the drive root because the
    /// configured path began with '/'). A manifest now arrives over a CDN, so path refusal is the
    /// only thing between a compromised host and arbitrary file write.
    /// </summary>
    public class PathGuardTests
    {
        [Theory]
        [InlineData("SWGEmu.exe", "SWGEmu.exe")]
        [InlineData("string/en/live_motd.stf", "string/en/live_motd.stf")]
        [InlineData(@"renegades\renegades.tre", "renegades/renegades.tre")]
        [InlineData("a//b/c", "a/b/c")]
        // Surrounding whitespace on the whole path is trimmed, because hand-edited manifest content
        // picks it up accidentally and the trimmed name is unambiguous.
        [InlineData("  bottom.tre  ", "bottom.tre")]
        public void Accepts_normal_install_paths(string raw, string expected)
        {
            string? got = PathGuard.Normalize(raw, out string? err);
            Assert.Null(err);
            Assert.Equal(expected, got);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        [InlineData("../SWGEmu.exe")]
        [InlineData("string/../../escape.stf")]
        [InlineData("..")]
        [InlineData("/string/en/absolute.stf")]
        [InlineData(@"\\server\share\tre.tre")]
        [InlineData("C:/Windows/system32/evil.dll")]
        [InlineData("SWGEmu.exe:alternatestream")]
        [InlineData("con.tre")]
        [InlineData("dir/nul")]
        [InlineData("bad*name.tre")]
        [InlineData("bad|name.tre")]
        [InlineData("trailing.")]          // Windows strips it, so "game." aliases "game"
        [InlineData("bottom.tre/.")]       // "." is refused rather than silently dropped
        [InlineData("./bottom.tre")]       // our scanner never emits it; anything that does is suspect
        [InlineData("a/./b")]
        public void Refuses_paths_that_could_escape_or_confuse(string? raw)
        {
            string? got = PathGuard.Normalize(raw, out string? err);
            Assert.Null(got);
            Assert.False(string.IsNullOrEmpty(err), "a refusal must always explain itself");
        }

        [Fact]
        public void Rooted_resolution_cannot_leave_the_game_root()
        {
            string root = Environment.CurrentDirectory;
            Assert.True(PathGuard.TryRootedPath(root, "string/en/x.stf", out string full, out string? err));
            Assert.StartsWith(root, full, StringComparison.OrdinalIgnoreCase);

            // Even if Normalize() were bypassed, containment is re-checked on the resolved path.
            Assert.False(PathGuard.TryRootedPath(root, "..\\..\\escape.dll", out _, out err));
            Assert.Contains("escapes", err!);
        }
    }
}
