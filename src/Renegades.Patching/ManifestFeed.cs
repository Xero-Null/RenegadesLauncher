using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Renegades.Update;

namespace Renegades.Patching
{
    public sealed class FeedResult
    {
        public GameManifest? Manifest { get; set; }
        public bool SignatureValid { get; set; }

        /// <summary>
        /// True when the failure was that the bucket could not be read at all - the host did not answer,
        /// or answered 404 for the manifest or its signature. The launcher needs this distinction: a
        /// service that is down is the player's "you may play anyway" case, while a manifest that came
        /// back and was refused (bad signature, unreadable, a path that is not ours) is a stop. Only the
        /// error LISTS can carry that difference to a window, and quoting a 404 at a player helps nobody.
        /// </summary>
        public bool ServiceUnavailable { get; set; }

        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();

        public bool IsUsable => Manifest != null && Errors.Count == 0;
    }

    /// <summary>
    /// Turns the one mutable object on the CDN into a manifest this program is willing to act on.
    ///
    /// The order is the security model, so it is written down: fetch bytes, verify the detached
    /// signature against the key embedded in the launcher, and only then parse and validate. The
    /// signature is checked over the exact bytes received - never over a re-serialized copy, because
    /// re-writing JSON changes the bytes it covers. A manifest that fails verification is never
    /// written to disk: the alternative is a failed patch leaving a forged file in the game folder
    /// for the next run, or a player, to read.
    ///
    /// Nothing here trusts the content: Validate re-checks every path (PathGuard), every blob URL
    /// against its own hash, duplicate paths, and that no entry names a file the install owns.
    /// </summary>
    public static class ManifestFeed
    {
        /// <summary>How the bucket is laid out: manifest.json and manifest.sig at the root, blobs under blobs/.</summary>
        public static string ManifestUrlFor(string baseUrl)
            => baseUrl.TrimEnd('/') + "/manifest.json";

        /// <summary>
        /// The signature sits BESIDE the manifest as manifest.sig - which is the name `patchtool stage`
        /// writes and `publish` uploads, and the name the bucket actually has. Tacking ".sig" onto the
        /// manifest URL asks for manifest.json.sig, gets a 404, and every player on a correctly published
        /// feed is told "the patch server did not provide a signature". Found by serving a real bucket over
        /// HTTP; a fake transport that keys on whatever URL the code asked for could never have seen it.
        /// </summary>
        public static string SignatureUrlFor(string manifestUrl)
            => manifestUrl.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? manifestUrl.Substring(0, manifestUrl.Length - ".json".Length) + ".sig"
                : manifestUrl + ".sig";

        /// <summary>A manifest is a few KB. Past this the response is not a manifest.</summary>
        public const int MaxManifestBytes = 4 * 1024 * 1024;

        public static async Task<FeedResult> FetchAsync(
            ITransport transport, string manifestUrl, RSA publicKey, ContentFilter? protection, CancellationToken ct)
        {
            FeedResult r = new FeedResult();

            byte[] manifestBytes;
            string signatureText;

            try
            {
                manifestBytes = await ReadAllAsync(transport, manifestUrl, MaxManifestBytes, ct).ConfigureAwait(false);

                string signatureUrl = SignatureUrlFor(manifestUrl);
                try
                {
                    signatureText = Encoding.UTF8.GetString(
                        await ReadAllAsync(transport, signatureUrl, 64 * 1024, ct).ConfigureAwait(false));
                }
                catch (TransportException ex)
                {
                    // A missing signature is a refusal, not a soft warning. An unsigned manifest is
                    // exactly what a CDN that has been written to, or a man in the middle, produces.
                    // Deliberately NOT flagged as ServiceUnavailable: the manifest came back, only its
                    // signature did not, which is not a plain outage and must not be shown to the player
                    // as "patching service down, you can play anyway". It is reported by its real reason.
                    r.Errors.Add("the patch server did not provide a signature (" + signatureUrl + "): " + ex.Message);
                    return r;
                }
            }
            catch (TransportException ex)
            {
                // The manifest itself could not be fetched: dead host, connection refused, or a 404
                // because nothing has been published yet. This is the "server is down or has no data"
                // case, and it is the player's "you may play anyway" case, not a security refusal.
                r.ServiceUnavailable = true;
                r.Errors.Add("could not reach the patch server: " + ex.Message);
                return r;
            }
            catch (Exception ex)
            {
                r.Errors.Add("could not read the patch manifest: " + ex.Message);
                return r;
            }

            if (!ManifestSigner.VerifyBytes(manifestBytes, signatureText, publicKey))
            {
                r.Errors.Add("the manifest signature does not verify. Nothing was changed on this install.");
                r.Errors.Add("  Either the manifest was altered after it was signed, or it was signed with a");
                r.Errors.Add("  different key than the one built into this launcher.");
                return r;
            }

            r.SignatureValid = true;

            GameManifest m;
            try
            {
                m = ManifestIo.Parse(Encoding.UTF8.GetString(manifestBytes));
            }
            catch (JsonException ex)
            {
                r.Errors.Add("the signed manifest is not readable JSON: " + ex.Message);
                return r;
            }
            catch (Exception ex)
            {
                r.Errors.Add("the signed manifest could not be parsed: " + ex.Message);
                return r;
            }

            r.Manifest = m;

            ManifestValidationResult v = ManifestIo.Validate(m, protection);
            foreach (string e in v.Errors) r.Errors.Add(e);
            foreach (string w in v.Warnings) r.Warnings.Add(w);

            if (m.SchemaVersion > ManifestConstants.SchemaVersion)
            {
                r.Errors.Add("the patch feed is schema version " + m.SchemaVersion
                             + " and this launcher understands version " + ManifestConstants.SchemaVersion
                             + ". Update the launcher before patching.");
            }

            return r;
        }

        /// <summary>
        /// Fetches a small signed-by-hash text object (today: the cfg template) and refuses it unless it
        /// hashes to what the manifest claims. The blob URL already contains that hash, so a mismatch
        /// means the bucket and the manifest disagree.
        /// </summary>
        public static async Task<string?> FetchVerifiedTextAsync(
            ITransport transport, string url, string sha256, int maxBytes, CancellationToken ct)
        {
            byte[] data = await ReadAllAsync(transport, url, maxBytes, ct).ConfigureAwait(false);

            string actual = Hashing.Sha256Bytes(data);
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(url + " hashed to " + actual + ", not the " + sha256 + " the manifest states");

            return Encoding.UTF8.GetString(data);
        }

        private static async Task<byte[]> ReadAllAsync(ITransport transport, string url, int maxBytes, CancellationToken ct)
        {
            using (TransportResponse resp = await transport.OpenAsync(url, 0, ct).ConfigureAwait(false))
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buffer = new byte[16 * 1024];
                int total = 0, n;
                while ((n = await resp.Body.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > maxBytes)
                        throw new InvalidDataException(url + " is larger than " + maxBytes + " bytes; refusing to read it");
                    ms.Write(buffer, 0, n);
                }
                return ms.ToArray();
            }
        }
    }
}
