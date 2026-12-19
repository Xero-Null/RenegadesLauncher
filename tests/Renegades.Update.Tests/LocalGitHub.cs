using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// A release feed on a loopback port, answering the way GitHub does.
    ///
    /// The shapes that matter, and that a fake object would be tempted to get wrong:
    ///
    /// * <c>…/releases/latest</c> is answered with a 302 whose Location names the tag. The version number
    ///   arrives as a redirect, not as JSON, and the probe has to see it without following it.
    /// * A repository with no published release answers the same request with a 302 to the release LIST
    ///   page. "Nothing published yet" is a normal state and must not look like an error.
    /// * A release asset is answered with a 302 to a different path (in reality a signed URL on another
    ///   host), and the bytes behind it honour Range.
    ///
    /// Everything is on one loopback host so the request is plain http. That is allowed for a test server
    /// and nothing else - see <see cref="ReleaseFeed"/>'s host policy.
    /// </summary>
    internal sealed class LocalGitHub : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly Task _loop;
        private readonly Dictionary<string, int> _hits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public string BaseUrl { get; }
        public string RepoUrl => BaseUrl + "/Xero-Null/RenegadesLauncher";

        /// <summary>Where /releases/latest points. Null answers with the release-list page instead.</summary>
        public string? TagLocation { get; set; }

        /// <summary>Status for the latest-release request. 302 normally; 200 arranges a captive portal.</summary>
        public int LatestStatus { get; set; } = 302;

        /// <summary>When set, the Location leaves this server entirely (a proxy talking over us).</summary>
        public string? OffSiteLocation { get; set; }

        /// <summary>asset name -> bytes, under /releases/download/&lt;tag&gt;/.</summary>
        public Dictionary<string, byte[]> Assets { get; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Answer every asset request with the whole body, ignoring Range, like a cache that drops it.</summary>
        public bool IgnoreRanges { get; set; }

        /// <summary>path -> which request for it gets its body cut short.</summary>
        public Dictionary<string, int> CutOnRequest { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public int CutAfterBytes { get; set; }

        public List<string> RangeRequests { get; } = new List<string>();
        public int LatestRequests { get; private set; }

        public static LocalGitHub Start()
        {
            int port;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new LocalGitHub(port);
        }

        private LocalGitHub(int port)
        {
            BaseUrl = "http://127.0.0.1:" + port;
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(Serve);
        }

        private void Serve()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch (Exception) { return; }

                try { Handle(ctx); }
                catch (Exception) { try { ctx.Response.Abort(); } catch (Exception) { } }
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            string path = ctx.Request.Url!.AbsolutePath;

            if (path == "/Xero-Null/RenegadesLauncher/releases/latest")
            {
                LatestRequests++;
                ctx.Response.StatusCode = LatestStatus;
                if (LatestStatus >= 300 && LatestStatus < 400)
                {
                    string location = OffSiteLocation
                        ?? TagLocation
                        ?? RepoUrl + "/releases";
                    ctx.Response.RedirectLocation = location;
                }
                ctx.Response.Close();
                return;
            }

            const string downloadPrefix = "/Xero-Null/RenegadesLauncher/releases/download/";
            if (path.StartsWith(downloadPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // The real thing sends this to a signed URL on another host. Here it stays on this one so
                // the test server can keep serving bytes, but the updater still has to follow a redirect
                // before it gets any data.
                string asset = path.Substring(downloadPrefix.Length);
                if (!Assets.TryGetValue(asset, out byte[]? bytes))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }
                ctx.Response.StatusCode = 302;
                ctx.Response.RedirectLocation = BaseUrl + "/asset-store/" + asset;
                ctx.Response.Close();
                return;
            }

            const string storePrefix = "/asset-store/";
            if (path.StartsWith(storePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string asset = path.Substring(storePrefix.Length);
                if (!Assets.TryGetValue(asset, out byte[]? all))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                int hit;
                long start = 0;
                long length = all.Length;
                bool cut;

                lock (_hits)
                {
                    _hits.TryGetValue(path, out hit);
                    _hits[path] = hit + 1;

                    string? range = ctx.Request.Headers["Range"];
                    if (range != null)
                    {
                        RangeRequests.Add(asset + "@" + ParseRangeStart(range));
                        if (!IgnoreRanges)
                        {
                            start = ParseRangeStart(range);
                            if (start >= all.Length)
                            {
                                ctx.Response.StatusCode = 416;
                                ctx.Response.Close();
                                return;
                            }
                            length = all.Length - start;
                            ctx.Response.StatusCode = 206;
                            ctx.Response.AppendHeader("Content-Range",
                                "bytes " + start + "-" + (all.Length - 1) + "/" + all.Length);
                        }
                    }

                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.ContentLength64 = length;
                    cut = CutOnRequest.TryGetValue(path, out int cutOn) && hit + 1 == cutOn && CutAfterBytes < length;
                }

                Stream outp = ctx.Response.OutputStream;
                outp.Write(all, (int)start, (int)(cut ? CutAfterBytes : length));
                outp.Flush();

                if (cut) ctx.Response.Abort();
                else ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }

        private static long ParseRangeStart(string range)
        {
            string spec = range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)
                ? range.Substring("bytes=".Length) : range;
            int dash = spec.IndexOf('-');
            string head = dash >= 0 ? spec.Substring(0, dash) : spec;
            return long.TryParse(head.Trim(), out long v) ? v : 0;
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (Exception) { }
            try { _listener.Close(); } catch (Exception) { }
            try { _loop.Wait(2000); } catch (Exception) { }
        }
    }
}
