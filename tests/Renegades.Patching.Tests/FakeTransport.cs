using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Renegades.Update;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// A stand-in for the CDN. Every failure a player actually hits is one this has to be able to
    /// arrange - a link that dies halfway, a proxy that ignores Range, a bucket holding the wrong
    /// bytes behind a right-looking URL - and none of them can be arranged reliably against a real
    /// web server. So the transport is an interface, and this is the test implementation of it.
    /// </summary>
    internal sealed class FakeTransport : ITransport
    {
        /// <summary>url -> the bytes that URL serves.</summary>
        public Dictionary<string, byte[]> Files { get; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Every request, in order: "<url>@<offset>". Lets a test assert the resume actually asked for the tail.</summary>
        public List<string> Requests { get; } = new List<string>();

        /// <summary>Set false to make the fake answer every request with the whole file from zero, like a cache that drops Range.</summary>
        public bool HonorRanges { get; set; } = true;

        /// <summary>Number of opens (per URL, across the whole test) at which the connection "dies" partway.</summary>
        public Dictionary<string, int> CutAfter { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Bytes to hand over before a cut. 0 means "hand over nothing, then throw".</summary>
        public long CutAtBytes { get; set; } = long.MaxValue;

        /// <summary>Opens that fail outright before the first byte (throw TransportException).</summary>
        public int FailFirstOpens { get; set; }

        private readonly Dictionary<string, int> _opens = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public int OpenCount(string url) => _opens.TryGetValue(url, out int n) ? n : 0;

        public Task<TransportResponse> OpenAsync(string url, long fromOffset, CancellationToken ct)
        {
            lock (_opens)
            {
                Requests.Add(url + "@" + fromOffset);
                _opens.TryGetValue(url, out int seen);
                _opens[url] = seen + 1;

                if (FailFirstOpens > 0)
                {
                    FailFirstOpens--;
                    throw new TransportException(url + ": connection refused");
                }

                if (!Files.TryGetValue(url, out byte[]? all))
                    throw new TransportException(url + ": 404 not found");

                long from = HonorRanges ? fromOffset : 0;
                if (from > all.Length) from = all.Length;

                int take = (int)(all.Length - from);

                // The cut is counted in opens, so attempt 2 of the same URL can behave differently:
                // attempt 1 dies at 40 MB, attempt 2 finishes. That is the resume path.
                int nth = _opens[url];
                if (CutAfter.TryGetValue(url, out int cutOnOpen) && nth == cutOnOpen && take > CutAtBytes)
                    take = (int)Math.Max(0, CutAtBytes);

                return Task.FromResult(new TransportResponse(
                    new MemoryStream(all, (int)from, take),
                    take,
                    HonorRanges && fromOffset > 0));
            }
        }
    }
}
