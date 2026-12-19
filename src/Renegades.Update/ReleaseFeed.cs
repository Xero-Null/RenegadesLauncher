using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Renegades.Update
{
    /// <summary>
    /// What asking "what is the newest release?" produced.
    ///
    /// Three answers, and they must not be collapsed into two:
    ///
    /// * There is a release, and here is its version.
    /// * There is no published release. This is the state of a repository before its first one, and it is
    ///   not an error - a launcher that treats it as one would nag the player every time they start the
    ///   game, and a launcher that treats it as "up to date" would say so in a way that sounds like a fact
    ///   about the server rather than about the project.
    /// * The question could not be answered - no network, a captive portal, a repository that went private.
    ///   Silence is right here; an update prompt built on a guess is not.
    /// </summary>
    public sealed class ReleaseCheck
    {
        /// <summary>The tag as GitHub names it, e.g. "v1.4.0". Null when there is no release.</summary>
        public string? Tag { get; internal set; }

        public ReleaseVersion? Version { get; internal set; }

        /// <summary>Why there is no release, when that is the answer. Null otherwise.</summary>
        public string? NoReleaseReason { get; internal set; }

        /// <summary>Why the question could not be answered. Null when it could.</summary>
        public string? Error { get; internal set; }

        public bool HasRelease => Version != null;
        public bool IsKnown => Error == null;

        public string Describe()
        {
            if (Error != null) return "unknown (" + Error + ")";
            if (Version != null) return Version + " (tag " + Tag + ")";
            return "no release (" + (NoReleaseReason ?? "the repository publishes none yet") + ")";
        }

        public override string ToString() => Describe();
    }

    /// <summary>What a server answered to a GET, when the interesting part is where it pointed.</summary>
    public sealed class RedirectAnswer
    {
        public int StatusCode { get; }
        public string? Location { get; }

        public bool IsRedirect => StatusCode >= 300 && StatusCode < 400;

        public RedirectAnswer(int statusCode, string? location)
        {
            StatusCode = statusCode;
            Location = location;
        }
    }

    /// <summary>
    /// Asks a server for a URL and reports where it says to go, WITHOUT following the redirect.
    ///
    /// The redirect is the version number: GitHub answers
    /// <c>…/releases/latest</c> with a 302 to <c>…/releases/tag/v1.4.0</c>. Reading the tag out of that
    /// Location header means this project's updater needs no JSON parser and no extra packages, and it
    /// never touches the GitHub REST API, so the API's 60 requests per hour per address never applies to
    /// players checking for an update.
    /// </summary>
    public interface IRedirectProbe
    {
        Task<RedirectAnswer> ProbeAsync(string url, CancellationToken ct);
    }

    public sealed class HttpRedirectProbe : IRedirectProbe, IDisposable
    {
        private readonly HttpClient _http;

        public HttpRedirectProbe()
        {
            TransportSecurity.Ensure();

            _http = new HttpClient(new HttpClientHandler
            {
                // The redirect IS the answer. Following it would throw the version away.
                AllowAutoRedirect = false,
                UseCookies = false,
            });
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("renegades-launcher/1.0");

            // A timeout here, unlike HttpTransport's streaming download: this is a header exchange, and
            // a check that hangs is a launcher that never shows its main window. 30 s is generous for a
            // redirect and short enough that a dead network is a decision, not a freeze.
            _http.Timeout = TimeSpan.FromSeconds(30);
        }

        public async Task<RedirectAnswer> ProbeAsync(string url, CancellationToken ct)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new TransportException(url + ": " + Deepest(ex), ex);
                }
                catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new TransportException(url + " did not answer: " + Deepest(ex), ex);
                }

                using (response)
                {
                    string? location = response.Headers.Location != null ? response.Headers.Location.ToString() : null;
                    return new RedirectAnswer((int)response.StatusCode, location);
                }
            }
        }

        public void Dispose() => _http.Dispose();

        private static string Deepest(Exception ex)
        {
            Exception deepest = ex;
            while (deepest.InnerException != null) deepest = deepest.InnerException;
            string m = deepest.Message;
            return string.IsNullOrWhiteSpace(m) ? ex.GetType().Name : m;
        }
    }

    /// <summary>
    /// "Which release is the newest, and where do I get its files."
    ///
    /// The repository is a constant, and that is a security property rather than a convenience. An update
    /// package is validated by an ALLOW list of file NAMES: it constrains what a package may overwrite,
    /// not what bytes are inside those files. The only thing between "some GitHub repository" and "this
    /// program replaces the launcher executable" is that the owner and repository name were chosen here,
    /// in code, by the person who maintains the launcher. So there is deliberately no switch that points
    /// the updater at a different project, and the base URL is only ever overridable to a loopback address
    /// so the real thing can be tested end to end.
    /// </summary>
    public sealed class ReleaseFeed
    {
        public const string Owner = "Xero-Null";
        public const string Repo = "RenegadesLauncher";

        /// <summary>The host a shipping check may talk to. Anything else is refused before a request.</summary>
        public const string GitHubHost = "github.com";

        private readonly IRedirectProbe _probe;
        private readonly Uri _base;

        /// <summary>
        /// The base with a trailing slash, for resolving a relative Location. Resolving "releases/tag/v1.4.0"
        /// against a base whose path has no trailing slash replaces the last segment instead of joining onto
        /// it, which turns a working check into a 404 on a proxy that answers with a relative URL.
        /// </summary>
        private readonly Uri _resolveBase;

        public string OwnerName { get; }
        public string RepoName { get; }

        /// <summary>The project this build of the updater is an updater FOR.</summary>
        public static ReleaseFeed ForCurrentProject(IRedirectProbe probe)
            => new ReleaseFeed(probe, "https://github.com/" + Owner + "/" + Repo);

        public ReleaseFeed(IRedirectProbe probe, string baseUrl)
        {
            if (probe == null) throw new ArgumentNullException(nameof(probe));

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || uri == null)
                throw new ArgumentException("not an absolute repository URL: " + baseUrl, nameof(baseUrl));

            if (!IsAllowedHost(uri))
                throw new ArgumentException(
                    "refusing a release feed at " + uri.Host + ". The launcher updates from its own repository "
                    + "over https; only a loopback test server is allowed any other way.", nameof(baseUrl));

            _probe = probe;
            _base = NormalizeBase(uri);
            string absolute = _base.AbsoluteUri;
            _resolveBase = new Uri(absolute.EndsWith("/", StringComparison.Ordinal) ? absolute : absolute + "/");
            OwnerName = SegmentOf(_base, 0);
            RepoName = SegmentOf(_base, 1);
        }

        /// <summary><c>…/releases/latest</c> - the URL whose redirect carries the newest final release.</summary>
        public string LatestUrl => _base.AbsoluteUri + "/releases/latest";

        public string AssetUrl(string tag, string assetName)
        {
            if (!IsSafeTag(tag, out string whyNot))
                throw new ArgumentException("refusing to build a download URL for tag \"" + tag + "\": " + whyNot, nameof(tag));
            if (!IsSafeAssetName(assetName))
                throw new ArgumentException("refusing to download an asset named \"" + assetName + "\"", nameof(assetName));
            return _base.AbsoluteUri + "/releases/download/" + tag + "/" + assetName;
        }

        /// <summary>The whole check: ask, read the redirect, validate the tag, report.</summary>
        public async Task<ReleaseCheck> CheckLatestAsync(CancellationToken ct)
        {
            var check = new ReleaseCheck();

            RedirectAnswer answer;
            try
            {
                answer = await _probe.ProbeAsync(LatestUrl, ct).ConfigureAwait(false);
            }
            catch (TransportException ex)
            {
                check.Error = "could not reach github: " + ex.Message;
                return check;
            }
            catch (Exception ex)
            {
                check.Error = "the question about releases failed: " + ex.Message;
                return check;
            }

            if (answer.IsRedirect)
            {
                if (string.IsNullOrEmpty(answer.Location))
                {
                    check.Error = "github answered " + answer.StatusCode + " without saying where to go";
                    return check;
                }

                // Resolved against the base WITH a trailing slash: an absolute Location is unaffected, and a
                // relative one ("releases/tag/v1.4.0") then joins onto the repository path instead of
                // replacing its last segment.
                Uri target;
                try { target = new Uri(_resolveBase, answer.Location!); }
                catch (UriFormatException)
                {
                    check.Error = "github pointed at something that is not a URL";
                    return check;
                }

                if (!string.Equals(target.Host, _base.Host, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(target.Scheme, _base.Scheme, StringComparison.OrdinalIgnoreCase))
                {
                    // The answer left the server we asked. A proxy or a hijacked DNS is talking to us, and
                    // following it would mean downloading an update from a machine nobody chose.
                    check.Error = "the answer redirected to " + target.Host + ", which is not " + _base.Host
                                  + ". Nothing was downloaded.";
                    return check;
                }

                string path = target.AbsolutePath.TrimEnd('/');
                string prefix = _base.AbsolutePath.TrimEnd('/') + "/releases/tag/";

                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    // …/releases/latest with no release to point at lands on the releases LIST page. That is
                    // the "not published yet" shape, and it is a normal state for a young project.
                    check.NoReleaseReason = path.EndsWith("/releases", StringComparison.OrdinalIgnoreCase)
                        ? "the repository has no published release yet"
                        : "github answered with a page that is not a release: " + path;
                    return check;
                }

                string tag = path.Substring(prefix.Length);

                if (!IsSafeTag(tag, out string whyNot))
                {
                    check.Error = "the newest release is tagged \"" + tag + "\", which " + whyNot
                                  + ". Nothing was downloaded.";
                    return check;
                }

                if (!ReleaseVersion.TryParse(tag, out ReleaseVersion? version) || version == null)
                {
                    check.Error = "the newest release is tagged \"" + tag + "\", which is not a version this "
                                  + "launcher can compare. Nothing was downloaded.";
                    return check;
                }

                check.Tag = tag;
                check.Version = version;
                return check;
            }

            // Not a redirect. Each of these says something different to a person trying to update.
            if (answer.StatusCode == 200)
            {
                check.Error = "github answered the release check with a web page instead of a redirect. "
                              + "Something between this machine and github.com is rewriting the answer "
                              + "(a hotel, a captive portal, a filter).";
                return check;
            }
            if (answer.StatusCode == 404)
            {
                check.Error = "there is no release page for " + OwnerName + "/" + RepoName
                              + ". The repository may have been renamed, or made private.";
                return check;
            }

            check.Error = "github answered " + answer.StatusCode.ToString(CultureInfo.InvariantCulture)
                          + " to the release check";
            return check;
        }

        // ------------------------------------------------------------------------------------ naming

        /// <summary>
        /// The zip a release of this project ships, named in ONE place so the build that produces it and
        /// the updater that fetches it cannot drift apart. tools/Renegades.ReleaseTool names the files with
        /// <see cref="ZipAssetName"/> and <see cref="Sha256AssetName"/>, and prints those paths rather than
        /// letting the publishing instructions spell the names again; a release missing either one is a
        /// release this updater cannot use.
        /// </summary>
        public static string ZipAssetName(string tag) => "RenegadesLauncher-" + tag + ".zip";

        public static string Sha256AssetName(string tag) => ZipAssetName(tag) + ".sha256";

        /// <summary>
        /// Can this tag be used - in a URL, and in a filename we will create?
        ///
        /// It arrives from the network. Before it becomes part of a download URL and part of a path on
        /// disk, it has to be known to be boring. A tag is the one piece of text from GitHub this code
        /// puts into a request it makes and a file it writes, so the character set is spelled out
        /// explicitly rather than "whatever the server said": no separators, no colon (which is a drive on
        /// Windows and a scheme in a URL), no query or fragment punctuation, no whitespace or control
        /// characters, no ".." (which is a step out of any folder it is joined to), and nothing that a
        /// Windows filename would quietly trim away from the end.
        ///
        /// Being able to parse as a version is necessary but not sufficient on its own: ReleaseVersion
        /// accepts "1.4.0+abc123", and a '+' in a path segment means something else again.
        /// </summary>
        public static bool IsSafeTag(string? tag, out string reason)
        {
            reason = string.Empty;
            if (tag == null || tag.Length == 0) { reason = "it is empty"; return false; }
            if (tag.Length > 64) { reason = "it is too long to be a tag"; return false; }

            char first = tag[0];
            if (first != 'v' && first != 'V') { reason = "it does not start with the 'v' this project tags with"; return false; }
            if (tag.Length < 2) { reason = "it has no version after the 'v'"; return false; }

            char last = tag[tag.Length - 1];
            if (last == '.' || last == '-' || last == ' ')
            { reason = "it ends in a character Windows filenames trim away"; return false; }

            for (int i = 0; i < tag.Length; i++)
            {
                char c = tag[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || c == '.' || c == '-';
                if (!ok)
                {
                    reason = "it contains '" + c + "', which cannot appear in a tag this updater will fetch";
                    return false;
                }
            }

            if (tag.IndexOf("..", StringComparison.Ordinal) >= 0) { reason = "it contains '..'"; return false; }
            if (tag.IndexOf("+", StringComparison.Ordinal) >= 0) { reason = "it contains build metadata"; return false; }

            return true;
        }

        /// <summary>Asset names are built from a validated tag, so this is a re-check, not a policy.</summary>
        public static bool IsSafeAssetName(string? name)
        {
            if (name == null || name.Length == 0 || name.Length > 200) return false;
            if (!PackageLayout.IsSafeRelativePath(name, out string _)) return false;
            for (int i = 0; i < name!.Length; i++)
            {
                char c = name[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || c == '.' || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------------------------ policy

        private static bool IsAllowedHost(Uri uri)
        {
            if (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase);

            // http only for a test server on this machine, and only because the end-to-end path - real
            // sockets, real redirects, a real zip - cannot be exercised any other way. A non-loopback
            // http URL is refused: plain HTTP on some other address is exactly the redirect-and-swap
            // attack this class exists to avoid.
            if (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                return IsLoopback(uri.Host);

            return false;
        }

        private static bool IsLoopback(string host)
        {
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (!IPAddress.TryParse(host, out IPAddress? ip) || ip == null) return false;

            // Covers 127.0.0.0/8 and ::1. IPAddress.TryParse rejects anything that is not a literal
            // address, so a hostname that happens to resolve locally still fails this test - which is the
            // right answer: the test server binds a loopback address, and that is how it is addressed.
            return IPAddress.IsLoopback(ip);
        }

        /// <summary>Drops a trailing slash so the joined paths never grow a double separator.</summary>
        private static Uri NormalizeBase(Uri uri)
        {
            string path = uri.AbsolutePath.TrimEnd('/');
            var builder = new UriBuilder(uri) { Path = path.Length == 0 ? "/" : path };
            return builder.Uri;
        }

        private static string SegmentOf(Uri uri, int index)
        {
            string[] parts = uri.AbsolutePath.Trim('/').Split('/');
            return index < parts.Length ? parts[index] : string.Empty;
        }
    }
}
