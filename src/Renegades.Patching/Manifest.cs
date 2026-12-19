using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Renegades.Patching
{
    public static class ManifestConstants
    {
        /// <summary>The only manifest schema this launcher understands. Bump deliberately; never auto-upgrade.</summary>
        public const int SchemaVersion = 1;

        /// <summary>Anything above this means the launcher is too old and must self-update first.</summary>
        public const int MaxSupportedSchemaVersion = 1;

        public const int Sha256HexLength = 64;
    }

    /// <summary>
    /// The complete, signed statement of "what a Renegades client should contain".
    /// This is the only mutable object we host; every blob it points at is immutable.
    /// </summary>
    public sealed class GameManifest
    {
        public int SchemaVersion { get; set; } = ManifestConstants.SchemaVersion;

        /// <summary>ISO-8601 UTC, informational only. Never used for comparison.</summary>
        public string Generated { get; set; } = string.Empty;

        /// <summary>Monotonic integer. Comparison is numeric, never substring.</summary>
        public int Build { get; set; }

        public string Channel { get; set; } = "live";

        /// <summary>
        /// The exact opaque stamp core3 compares against Core3.LoginRequiredVersion.
        /// Observed in the shipped client binary as "20050408-18:00"; matched with equality,
        /// NOT parsed as a version and NOT substring-matched.
        /// </summary>
        public string RequiredClientVersion { get; set; } = string.Empty;

        public string? PatchNotesUrl { get; set; }

        public LoginEndpoint? Login { get; set; }

        /// <summary>The swgemu_live.cfg template. Data, not code.</summary>
        public BlobRef? CfgTemplate { get; set; }

        public SelfUpdateInfo? SelfUpdate { get; set; }

        public List<ManifestFile> Files { get; set; } = new List<ManifestFile>();
    }

    public sealed class ManifestFile
    {
        /// <summary>Install-relative, forward slashes, traversal-free (see PathGuard).</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>Lowercase hex. The authority on correctness; a size match proves nothing.</summary>
        public string Sha256 { get; set; } = string.Empty;

        public long Size { get; set; }

        /// <summary>Content-addressed, immutable (see BlobLocator).</summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>
        /// When set, this file is a tree mounted in swgemu_live.cfg as searchTree_{flags}_{priority}.
        /// The value is copied verbatim from the working install's cfg (see TreeTable) rather than
        /// re-derived, because the shipped cfg reuses keys and still loads every tree - so the loader
        /// walks the section instead of doing one map lookup per key. Order carries load precedence.
        /// </summary>
        public int? TreePriority { get; set; }

        /// <summary>The "%s" half of the client's searchTree key: "00" or "01" as the shipped cfg spells it.</summary>
        public string? TreeFlags { get; set; }
    }

    public sealed class BlobRef
    {
        public string Url { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
    }

    public sealed class LoginEndpoint
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
    }

    public sealed class SelfUpdateInfo
    {
        public int Build { get; set; }
        public string Url { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
    }

    /// <summary>
    /// Blob addressing scheme. A blob's name IS its content hash, which is what makes it safe to
    /// cache forever, to publish without deleting, and to roll back by repointing one manifest.
    /// </summary>
    public static class BlobLocator
    {
        public static string ExtensionOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            int dot = path.LastIndexOf('.');
            int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            if (dot < 0 || dot < slash) return string.Empty;
            return path.Substring(dot).ToLowerInvariant();
        }

        public static string BlobObjectKey(string sha256, string extension)
        {
            if (string.IsNullOrEmpty(sha256) || sha256.Length < 2)
                throw new ArgumentException("sha256 must be at least 2 hex chars", nameof(sha256));
            return "blobs/" + sha256.Substring(0, 2).ToLowerInvariant() + "/"
                 + sha256.ToLowerInvariant() + (extension ?? string.Empty);
        }

        public static string BlobUrl(string baseUrl, string sha256, string extension)
        {
            return (baseUrl ?? string.Empty).TrimEnd('/') + "/" + BlobObjectKey(sha256, extension);
        }

        /// <summary>
        /// Does this URL sit under this feed? The trailing separator is the whole check: a base of
        /// https://patches.example.com must not be satisfied by https://patches.example.com.attacker.net,
        /// and baseUrl is accepted with or without its trailing slash because both spellings build the
        /// same URLs.
        /// </summary>
        public static bool UrlIsUnder(string url, string baseUrl)
        {
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(baseUrl)) return false;
            string b = baseUrl.TrimEnd('/');
            return b.Length > 0 && url.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The feed a published manifest is pointing at, read back out of its own blob URLs. The manifest
        /// stores no base - every URL is absolute - so this is how a change of host is recognised: everything
        /// before the first /blobs/ segment. Empty when the manifest names no blob at all.
        /// </summary>
        public static string FeedBaseOf(params string?[] urls)
        {
            foreach (string? url in urls)
            {
                if (url == null || url.Length == 0) continue;
                int at = url.IndexOf("/blobs/", StringComparison.OrdinalIgnoreCase);
                if (at > 0) return url.Substring(0, at);
            }
            return string.Empty;
        }
    }
}
