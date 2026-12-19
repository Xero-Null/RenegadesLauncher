using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// A real HTTP server on a loopback port, serving a folder the way a blob bucket behind a CDN does:
    /// blobs under blobs/&lt;xx&gt;/&lt;sha&gt;&lt;ext&gt;, manifest.json and manifest.sig at the root, Range
    /// answered with 206, missing objects answered 404.
    ///
    /// This exists so HttpTransport - the transport that actually ships, and the one a hand-written fake
    /// cannot represent - is exercised over real sockets. Range headers, 206 versus 200, Content-Length,
    /// and a connection that dies with bytes still promised are all things a fake can get wrong in a way
    /// that only shows up on a player's machine.
    /// </summary>
    internal sealed class LocalFeedServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly string _root;
        private readonly Task _loop;

        /// <summary>path -> the request number for it whose body gets cut. See CutAfterBytes.</summary>
        public Dictionary<string, int> CutOnRequest { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Bytes written before a cut. The response then dies with Content-Length promising more.</summary>
        public int CutAfterBytes { get; set; }

        /// <summary>Every request that carried a Range header, as "path@start".</summary>
        public List<string> RangeRequests { get; } = new List<string>();

        public string BaseUrl { get; }

        private readonly Dictionary<string, int> _hits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static LocalFeedServer Start(string root)
        {
            int port;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            return new LocalFeedServer(root, port);
        }

        private LocalFeedServer(string root, int port)
        {
            _root = Path.GetFullPath(root);
            BaseUrl = "http://127.0.0.1:" + port;
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(Serve);
        }

        public string Url(string relativePath) => BaseUrl + "/" + relativePath;

        private void Serve()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch (Exception) { return; }        // Stop()/Close() ends the loop this way

                try { Handle(ctx); }
                catch (Exception) { try { ctx.Response.Abort(); } catch (Exception) { } }
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            string relative = ctx.Request.Url!.AbsolutePath.TrimStart('/');
            string file = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

            byte[] all;
            long start = 0, length;
            bool cut;
            int hit;

            lock (_hits)
            {
                _hits.TryGetValue(relative, out hit);
                _hits[relative] = hit + 1;

                string? range = ctx.Request.Headers["Range"];
                if (range != null)
                {
                    long asked = ParseRangeStart(range);
                    RangeRequests.Add(relative + "@" + asked);
                }

                if (!File.Exists(file))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                all = File.ReadAllBytes(file);
                length = all.Length;

                if (range != null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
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

                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength64 = length;

                cut = CutOnRequest.TryGetValue(relative, out int cutOn) && hit + 1 == cutOn && CutAfterBytes < length;
            }

            long send = cut ? CutAfterBytes : length;

            // Writing fewer bytes than Content-Length promised and then aborting is exactly what a link that
            // dies mid-transfer looks like on the wire, which is the case the .part file exists for.
            Stream outp = ctx.Response.OutputStream;
            outp.Write(all, (int)start, (int)send);
            outp.Flush();

            if (cut) ctx.Response.Abort();
            else ctx.Response.Close();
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
