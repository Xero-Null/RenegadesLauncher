using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// Asking GitHub which release is newest - and refusing to be clever about the answer.
    ///
    /// The version number arrives from the network, as part of a URL, and it decides which file gets
    /// downloaded and installed. Every case here is a way that could go wrong: the tag is someone else's
    /// repository, the answer came from a machine that is not GitHub, the tag contains characters that
    /// mean something in a URL or a Windows path, or the project simply has not published anything yet.
    /// </summary>
    public class ReleaseFeedTests
    {
        // ------------------------------------------------------------------ the redirect carries the version

        [Fact]
        public async Task The_newest_release_is_read_out_of_the_redirect()
        {
            using (var gh = LocalGitHub.Start())
            {
                gh.TagLocation = gh.RepoUrl + "/releases/tag/v1.4.0";

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.True(c.IsKnown, c.Error);
                Assert.True(c.HasRelease);
                Assert.Equal("v1.4.0", c.Tag);
                Assert.Equal(new ReleaseVersion(1, 4, 0, 0, ""), c.Version);
            }
        }

        [Fact]
        public async Task A_relative_Location_still_joins_onto_the_repository_path()
        {
            using (var gh = LocalGitHub.Start())
            {
                // Not what GitHub sends, but a proxy is allowed to, and resolving a relative reference
                // against a base without a trailing slash would drop "/RenegadesLauncher" from the path.
                gh.TagLocation = "releases/tag/v2.0.1";

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.True(c.HasRelease, c.Describe());
                Assert.Equal(new ReleaseVersion(2, 0, 1, 0, ""), c.Version);
            }
        }

        [Fact]
        public async Task A_repo_with_no_published_release_is_not_an_error()
        {
            using (var gh = LocalGitHub.Start())
            {
                gh.TagLocation = null;      // answers with the release LIST page

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.True(c.IsKnown, "an empty repository is a fact, not a failure: " + c.Error);
                Assert.False(c.HasRelease);
                Assert.Contains("no published release", c.NoReleaseReason);
                Assert.Contains("no release", c.Describe());
            }
        }

        [Fact]
        public async Task A_page_that_is_not_a_release_is_reported_as_one()
        {
            using (var gh = LocalGitHub.Start())
            {
                // Passes the character test (it is a plausible-looking tag) and fails the version test.
                gh.TagLocation = gh.RepoUrl + "/releases/tag/v1.4.x";

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.False(c.IsKnown);
                Assert.Contains("not a version", c.Error);
            }
        }

        // ------------------------------------------------------------------------------ what is refused

        [Fact]
        public async Task A_redirect_that_leaves_the_server_is_refused()
        {
            using (var gh = LocalGitHub.Start())
            {
                gh.OffSiteLocation = "http://somebody-elses-server.example/Xero-Null/RenegadesLauncher/releases/tag/v9.9.9";

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.False(c.IsKnown);
                Assert.Contains("is not 127.0.0.1", c.Error);
                Assert.Null(c.Version);
            }
        }

        [Fact]
        public async Task A_web_page_where_a_redirect_should_be_is_named_as_one()
        {
            using (var gh = LocalGitHub.Start())
            {
                gh.LatestStatus = 200;      // a captive portal, a hotel login, a filter

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.False(c.IsKnown);
                Assert.Contains("rewriting the answer", c.Error);
            }
        }

        [Fact]
        public async Task A_repository_that_is_gone_says_so()
        {
            using (var gh = LocalGitHub.Start())
            {
                gh.LatestStatus = 404;

                ReleaseCheck c = await Feed(gh).CheckLatestAsync(CancellationToken.None);

                Assert.False(c.IsKnown);
                Assert.Contains("renamed, or made private", c.Error);
            }
        }

        [Fact]
        public async Task A_network_failure_is_a_refusal_to_decide_not_a_verdict()
        {
            // Nothing listening on this port.
            var feed = new ReleaseFeed(new HttpRedirectProbe(), "http://127.0.0.1:1/Xero-Null/RenegadesLauncher");

            ReleaseCheck c = await feed.CheckLatestAsync(CancellationToken.None);

            Assert.False(c.IsKnown);
            Assert.Null(c.Version);
            Assert.Contains("could not reach github", c.Error);
        }

        [Theory]
        // A tag becomes part of a URL and part of a filename. These are the characters that would make
        // those mean something other than "the release this project published".
        [InlineData("v1.4.0/../evil")]
        [InlineData("v1.4.0\\evil")]
        [InlineData("v1.4.0?next=http://evil.example")]
        [InlineData("v1.4.0#frag")]
        [InlineData("v1.4.0:80")]
        [InlineData("v1.4.0 http://evil")]
        [InlineData("v\u0001.4.0")]
        [InlineData("v1.4.0+build99")]
        [InlineData("v1.4.0.")]
        [InlineData("1.4.0")]
        [InlineData("")]
        public void A_tag_that_could_not_be_a_release_tag_is_refused(string tag)
        {
            Assert.False(ReleaseFeed.IsSafeTag(tag, out string reason));
            Assert.False(string.IsNullOrEmpty(reason), "a refusal without a reason is not fixable by anyone");
        }

        [Theory]
        [InlineData("v1.4.0")]
        [InlineData("v1.4")]
        [InlineData("v1.4.0-rc.2")]
        [InlineData("V1.4.0")]
        public void A_normal_tag_is_accepted(string tag)
        {
            Assert.True(ReleaseFeed.IsSafeTag(tag, out string reason), reason);
        }

        [Fact]
        public void A_tag_that_parses_as_a_version_but_cannot_be_a_url_segment_is_still_refused()
        {
            // ReleaseVersion accepts "1.4.0+abc" because an SDK build stamps it into a file version.
            // Accepting it in a URL is a different question, and the answer is no.
            Assert.True(ReleaseVersion.TryParse("v1.4.0+abc123", out ReleaseVersion? v) && v != null);
            Assert.False(ReleaseFeed.IsSafeTag("v1.4.0+abc123", out _));
        }

        // ---------------------------------------------------------------------------------- where it may point

        [Fact]
        public void The_shipping_feed_points_at_the_pinned_repository_over_https()
        {
            using (var probe = new HttpRedirectProbe())
            {
                ReleaseFeed feed = ReleaseFeed.ForCurrentProject(probe);
                Assert.Equal("https://github.com/Xero-Null/RenegadesLauncher/releases/latest", feed.LatestUrl);
                Assert.Equal("Xero-Null", feed.OwnerName);
                Assert.Equal("RenegadesLauncher", feed.RepoName);
            }
        }

        [Theory]
        [InlineData("http://somebody-elses-server.example/Xero-Null/RenegadesLauncher")]
        [InlineData("https://gist.github.com/Xero-Null/RenegadesLauncher")]
        [InlineData("ftp://127.0.0.1/Xero-Null/RenegadesLauncher")]
        [InlineData("not a url")]
        public void Only_the_pinned_host_or_a_loopback_test_server_is_ever_asked(string baseUrl)
        {
            using (var probe = new HttpRedirectProbe())
            {
                Assert.Throws<ArgumentException>(() => new ReleaseFeed(probe, baseUrl));
            }
        }

        [Fact]
        public void A_loopback_test_server_is_allowed_so_the_real_path_can_be_exercised()
        {
            using (var probe = new HttpRedirectProbe())
            using (var gh = LocalGitHub.Start())
            {
                ReleaseFeed feed = new ReleaseFeed(probe, gh.RepoUrl);
                Assert.Equal("Xero-Null", feed.OwnerName);
                Assert.Equal("RenegadesLauncher", feed.RepoName);
            }
        }

        // ------------------------------------------------------------------------------------------- naming

        [Fact]
        public void The_asset_names_are_the_ones_a_release_must_publish()
        {
            // The release tool names the files with these and the updater asks for them. One definition, or
            // a release quietly stops being installable the day someone renames an artifact.
            Assert.Equal("RenegadesLauncher-v1.4.0.zip", ReleaseFeed.ZipAssetName("v1.4.0"));
            Assert.Equal("RenegadesLauncher-v1.4.0.zip.sha256", ReleaseFeed.Sha256AssetName("v1.4.0"));
        }

        [Fact]
        public void A_download_URL_is_only_ever_built_from_a_validated_tag()
        {
            using (var probe = new HttpRedirectProbe())
            {
                var feed = new ReleaseFeed(probe, "https://github.com/Xero-Null/RenegadesLauncher");

                Assert.Equal("https://github.com/Xero-Null/RenegadesLauncher/releases/download/v1.4.0/RenegadesLauncher-v1.4.0.zip",
                    feed.AssetUrl("v1.4.0", ReleaseFeed.ZipAssetName("v1.4.0")));

                Assert.Throws<ArgumentException>(() => feed.AssetUrl("v1.4.0/../../x", "RenegadesLauncher-v1.4.0.zip"));
                Assert.Throws<ArgumentException>(() => feed.AssetUrl("v1.4.0", "..\\..\\something.zip"));
            }
        }

        private static ReleaseFeed Feed(LocalGitHub gh) => new ReleaseFeed(new HttpRedirectProbe(), gh.RepoUrl);
    }
}
