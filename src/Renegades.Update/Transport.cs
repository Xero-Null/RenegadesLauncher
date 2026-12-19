using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Renegades.Update
{
    /// <summary>
    /// The HTTP layer for everything this solution fetches - the patch manifest and its blobs, and the
    /// self-update package.
    ///
    /// It lives in <c>Renegades.Update</c> rather than <c>Renegades.Patching</c> because the updater
    /// needs it too, and the updater cannot reference the patch engine (any dll the updater loads is a
    /// dll it then has to fight to replace - see <see cref="PackageLayout.UpdaterRootDlls"/>). The two
    /// programs must not end up with two copies of the rules that live in here, and the one that makes
    /// the copy tempting is boring and fatal: the TLS 1.2 line in the static constructor below. A second
    /// transport that forgot it would work on Windows 10 and fail only on the Windows 7 SP1 floor this
    /// project targets, which is the single worst possible way for the two downloaders to differ - the
    /// patch feed keeps working while self-update quietly never does.
    /// </summary>

    /// <summary>
    /// The TLS floor every HTTP client in this solution must start from.
    ///
    /// This is a method called by each client's constructor rather than a static constructor on
    /// <see cref="HttpTransport"/>, because a static constructor only runs when that one type is touched.
    /// The updater's release check uses a redirect-following client of its own; if the fix lived only in
    /// HttpTransport's static ctor, the updater would never run it and would fail its handshake on the
    /// Windows 7 SP1 floor this project targets - while the patch feed, which does use HttpTransport, kept
    /// working perfectly. That is the specific way two copies of this logic hurt someone.
    /// </summary>
    public static class TransportSecurity
    {
        private static int _applied;

        public static void Ensure()
        {
            if (Interlocked.Exchange(ref _applied, 1) != 0) return;

            // Win7 SP1's Schannel defaults to TLS 1.0, which every current CDN rejects. .NET Framework
            // reads ServicePointManager.SecurityProtocol statically, so setting it once here covers every
            // request either program makes. Tls13 is not attempted because the enum value does not exist
            // on .NET Framework 4.8 at all.
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11;
            }
            catch (NotSupportedException)
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)2048;   // Tls12 on older enums
            }
        }
    }

    /// <summary>
    /// One opened HTTP response. The body is a live stream: the caller reads (and hashes) it, and
    /// disposes it. Nothing here buffers a 163 MB tree.
    /// </summary>
    public sealed class TransportResponse : IDisposable
    {
        public Stream Body { get; } = Stream.Null;

        /// <summary>Length of THIS response body, from Content-Length. Null if the server streamed without one.</summary>
        public long? TotalLength { get; }

        /// <summary>
        /// True only when the server answered 206, i.e. it honoured the byte offset we asked for.
        /// A server (or a cache in front of it) that answers 200 to a Range request is handing us the
        /// whole file from zero, and appending that to a resumed .part would splice a duplicate of the
        /// first N bytes into the middle of the file - a hash mismatch we would then retry forever.
        /// </summary>
        public bool Partial { get; }

        public TransportResponse(Stream body, long? totalLength, bool partial)
        {
            Body = body;
            TotalLength = totalLength;
            Partial = partial;
        }

        public void Dispose() => Body.Dispose();
    }

    /// <summary>
    /// The only thing in the engine that touches the network. An interface so the download, resume and
    /// hash-before-commit behaviour can be tested without a web server - and so a test can arrange the
    /// exact failures players hit: a connection that dies at 40 MB, a proxy that ignores Range, a CDN
    /// that answers 200 with an error page.
    /// </summary>
    public interface ITransport
    {
        /// <param name="fromOffset">0 for the whole file; N to ask for bytes N onward.</param>
        Task<TransportResponse> OpenAsync(string url, long fromOffset, CancellationToken ct);
    }

    /// <summary>
    /// The shipping transport: HttpClient over HTTPS, streaming, with the Win7 SP1 handshake fix.
    /// </summary>
    public sealed class HttpTransport : ITransport, IDisposable
    {
        private readonly HttpClient _http;

        /// <summary>Read timeout for one chunk, not for the whole file - a 163 MB tree is allowed to take minutes.</summary>
        public static readonly TimeSpan ChunkTimeout = TimeSpan.FromSeconds(60);

        public HttpTransport()
        {
            TransportSecurity.Ensure();

            // No overall Timeout on purpose: HttpClient's Timeout covers the whole response INCLUDING
            // the body stream, so a default 100 s timeout kills a large download mid-transfer and looks
            // like a corrupt server. The per-chunk wait is enforced by the caller's CancellationToken.
            _http = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = true,
                UseCookies = false,
            });
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("renegades-launcher/1.0");
            _http.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");   // never let a proxy re-encode a blob
        }

        public async Task<TransportResponse> OpenAsync(string url, long fromOffset, CancellationToken ct)
        {
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("refusing a non-HTTP manifest/blob URL: " + url);

            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (fromOffset > 0)
                    request.Headers.Range = new RangeHeaderValue(fromOffset, null);

                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    // No response at all: the name did not resolve, the connection was refused, TLS did
                    // not agree. HttpClient's own words are "An error occurred while sending the request",
                    // which tells a player neither which address failed nor why, and it is NOT a
                    // TransportException, so the downloader would treat a dead link as a fatal error
                    // instead of retrying it. The URL is what makes the line useful; the innermost message
                    // ("The remote name could not be resolved: 'cdn.example'") is what makes it fixable.
                    throw new TransportException(url + ": " + Reason(ex), ex);
                }
                catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    // HttpClient reports a stuck connection as a cancellation. A real Cancel press must
                    // stay a cancellation - the caller is winding down and expects no retry.
                    throw new TransportException(url + " did not answer: " + Reason(ex), ex);
                }

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // The part we have is longer than the file. Not an error to retry: the caller
                    // discards the part and starts over, which is what a changed blob means anyway.
                    response.Dispose();
                    return new TransportResponse(Stream.Null, 0L, false);
                }

                if (!response.IsSuccessStatusCode)
                {
                    string detail = response.ReasonPhrase ?? response.StatusCode.ToString();
                    response.Dispose();
                    throw new TransportException(url + " answered " + (int)response.StatusCode + " " + detail);
                }

                Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                long? length = response.Content.Headers.ContentLength;
                bool partial = response.StatusCode == HttpStatusCode.PartialContent;
                return new TransportResponse(body, length, partial);
            }
        }

        public void Dispose() => _http.Dispose();

        /// <summary>
        /// HttpClient wraps the failure that matters two or three levels down. The outer exception's
        /// Message is boilerplate; the deepest one is the sentence a human can act on.
        /// </summary>
        private static string Reason(Exception ex)
        {
            Exception deepest = ex;
            while (deepest.InnerException != null) deepest = deepest.InnerException;
            string m = deepest.Message;
            return string.IsNullOrWhiteSpace(m) ? ex.GetType().Name : m;
        }
    }

    /// <summary>A transport-level failure worth retrying: no response, or a non-success status.</summary>
    public sealed class TransportException : Exception
    {
        public TransportException(string message) : base(message) { }
        public TransportException(string message, Exception inner) : base(message, inner) { }
    }
}
