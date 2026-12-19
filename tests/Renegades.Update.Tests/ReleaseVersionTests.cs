using System;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// Version comparison is the first decision self-update makes, and the failure mode is silent:
    /// a wrong answer here is a player who is told they are up to date forever, or an install that
    /// updates itself in a loop. So the tests are mostly about the two spellings that fool a string
    /// compare, and about the input the launcher actually gets from disk and from a git tag.
    /// </summary>
    public class ReleaseVersionTests
    {
        [Fact]
        public void A_tenth_minor_release_is_newer_than_a_ninth_one_which_string_compare_gets_wrong()
        {
            ReleaseVersion ten = ReleaseVersion.Parse("1.10.0");
            ReleaseVersion nine = ReleaseVersion.Parse("1.9.0");

            Assert.True(ten > nine);
            Assert.True(nine < ten);

            // The bug this exists to prevent, spelled out so nobody "simplifies" this back to a
            // string comparison: "1.10.0".CompareTo("1.9.0") is negative, because '1' < '9'.
            Assert.True(string.CompareOrdinal("1.10.0", "1.9.0") < 0);
        }

        [Theory]
        [InlineData("v1.4.0", "1.4.0")]            // a release tag
        [InlineData("V1.4.0", "1.4.0")]
        [InlineData("1.4.0.0", "1.4.0")]           // a file version read off disk
        [InlineData("1.4.0+abc123", "1.4.0")]      // InformationalVersion with source revision
        [InlineData("  v1.4.0  ", "1.4.0")]
        public void Every_spelling_of_the_same_version_is_the_same_version(string text, string canonical)
        {
            ReleaseVersion v = ReleaseVersion.Parse(text);
            Assert.Equal(canonical, v.ToString());
            Assert.Equal(ReleaseVersion.Parse(canonical), v);
        }

        [Fact]
        public void A_fourth_part_only_matters_when_it_is_not_zero()
        {
            // Tag 1.4.0 and file version 1.4.0.0 are the same release; treating the trailing .0 as a
            // different version would make the launcher think it is outdated and re-download itself.
            Assert.Equal(ReleaseVersion.Parse("1.4.0"), ReleaseVersion.Parse("1.4.0.0"));
            Assert.True(ReleaseVersion.Parse("1.4.0.1") > ReleaseVersion.Parse("1.4.0"));
        }

        [Theory]
        [InlineData("1.5.0", "1.4.9", true)]
        [InlineData("1.4.0", "1.4.0", false)]
        [InlineData("1.4.0", "1.5.0", false)]        // never "update" backwards
        [InlineData("1.5.0-rc.1", "1.5.0", false)]   // an rc is not newer than the final it leads to
        [InlineData("1.5.0", "1.5.0-rc.1", true)]    // and the final does reach someone on the rc
        public void An_update_is_offered_only_for_a_strictly_newer_candidate(string candidate, string installed, bool expected)
            => Assert.Equal(expected, ReleaseVersion.IsNewerThan(ReleaseVersion.Parse(candidate), ReleaseVersion.Parse(installed)));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("latest")]
        [InlineData("v")]
        [InlineData("1.4.x")]
        [InlineData("1.4.0-beta!")]
        [InlineData("1.4.0.0.0")]            // more parts than the scheme carries
        [InlineData("99999999999999.0.0")]   // must not wrap silently into something small
        public void Garbage_is_refused_rather_than_read_as_zero(string? text)
        {
            Assert.False(ReleaseVersion.TryParse(text, out ReleaseVersion? v));
            Assert.Null(v);
        }

        [Fact]
        public void A_version_that_does_not_parse_is_a_refusal_not_a_zero()
            => Assert.Throws<FormatException>(() => ReleaseVersion.Parse("latest"));

        [Fact]
        public void Leading_v_and_revision_metadata_are_decoration_not_identity()
            => Assert.Equal(ReleaseVersion.Parse("1.4.0+aaaa"), ReleaseVersion.Parse("v1.4.0+bbbb"));

        [Fact]
        public void No_candidate_is_never_an_update_and_no_installed_version_always_is()
        {
            // The second half matters: an install whose version cannot be read must not be told it is
            // current, because that strands a broken install with no route back.
            Assert.False(ReleaseVersion.IsNewerThan(null, ReleaseVersion.Parse("1.0.0")));
            Assert.True(ReleaseVersion.IsNewerThan(ReleaseVersion.Parse("1.0.0"), null));
        }
    }
}
