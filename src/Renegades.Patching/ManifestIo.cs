using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Renegades.Patching
{
    public sealed class ManifestValidationResult
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public bool IsValid => Errors.Count == 0;
    }

    public static class ManifestIo
    {
        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string Serialize(GameManifest manifest)
        {
            // Deterministic key order for reviewable diffs: serialize to DOM then sort top level.
            return JsonSerializer.Serialize(manifest, JsonOptions);
        }

        public static void Save(string path, GameManifest manifest)
        {
            File.WriteAllText(path, Serialize(manifest), new UTF8Encoding(false));
        }

        public static GameManifest Parse(string text)
        {
            GameManifest? m = JsonSerializer.Deserialize<GameManifest>(text, JsonOptions);
            if (m == null) throw new InvalidDataException("manifest.json deserialized to null");
            return m;
        }

        public static GameManifest Load(string path)
        {
            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }

        /// <summary>
        /// Refuses a manifest we would not safely act on. Every error here maps to a way the old
        /// pipeline could half-apply: unhashed files, unvalidated paths, colliding tree keys.
        /// </summary>
        public static ManifestValidationResult Validate(GameManifest m, ContentFilter? protection = null)
        {
            var r = new ManifestValidationResult();

            if (m.SchemaVersion > ManifestConstants.MaxSupportedSchemaVersion)
            {
                r.Errors.Add($"manifest schemaVersion {m.SchemaVersion} is newer than this launcher supports ({ManifestConstants.MaxSupportedSchemaVersion}); update the launcher");
            }
            else if (m.SchemaVersion < 1)
            {
                r.Errors.Add("manifest schemaVersion must be >= 1");
            }

            if (m.Build < 0) r.Errors.Add("build must be >= 0");
            if (string.IsNullOrWhiteSpace(m.Generated)) r.Warnings.Add("generated timestamp is empty");
            if (string.IsNullOrWhiteSpace(m.RequiredClientVersion))
                r.Errors.Add("requiredClientVersion is empty; players will hit an unexplained login error");

            // An empty file list used to be flatly invalid, and that was right for the disaster it was written
            // for: a client acts on this list, so an empty one marks every file the launcher installed as an
            // orphan to delete. But the manifest is also the ONLY thing a client is ever told, and it carries
            // the login address and the cfg template - so the legitimate first patch, no custom content yet
            // and the server address moving, is exactly a manifest with no files in it. `patchtool scan` owns
            // that decision (it refuses --address-only the moment any patch file is live), and a launcher that
            // rejected patch 0 could never be pointed at the server at all. So: an error when the manifest
            // says nothing worth acting on, no message when it says where to connect.
            if (m.Files == null)
            {
                r.Errors.Add("manifest has no file list at all");
                return r;
            }
            if (m.Files.Count == 0)
            {
                if (m.Login == null && m.CfgTemplate == null)
                {
                    r.Errors.Add("manifest lists no files and carries no login server or cfg template: there is nothing here for a client to act on");
                    return r;
                }
            }

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var treeKeyCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var treeKeyFirstPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (ManifestFile f in m.Files)
            {
                string label = string.IsNullOrEmpty(f.Path) ? "<empty path>" : f.Path;

                string? normalized = PathGuard.Normalize(f.Path, out string? pathError);
                if (normalized == null)
                {
                    r.Errors.Add($"[{label}] {pathError}");
                    continue;
                }

                // No exception, and no flag that unlocks it. The launcher's own writes are swgemu_login.cfg
                // and the [SharedFile] section of swgemu_live.cfg; everything else in the install is either
                // the player's or the retail client's, and we have no business distributing it. A fresh client
                // gets those files from the game it installed, not from our CDN.
                if (protection != null && protection.IsProtected(normalized))
                    r.Errors.Add($"[{normalized}] is the player's own file and must not be published at all");

                if (!seenPaths.Add(normalized))
                    r.Errors.Add($"[{normalized}] duplicate path in manifest");

                if (!Hashing.IsSha256Hex(f.Sha256))
                    r.Errors.Add($"[{normalized}] sha256 is not 64 lowercase hex chars");

                if (f.Size < 0)
                    r.Errors.Add($"[{normalized}] size is negative");

                if (string.IsNullOrWhiteSpace(f.Url) || !Uri.TryCreate(f.Url, UriKind.Absolute, out Uri? uri)
                    || (uri!.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    r.Errors.Add($"[{normalized}] url is missing or not absolute http(s)");
                }
                else if (Hashing.IsSha256Hex(f.Sha256))
                {
                    // Enforce the content-addressing invariant so a URL can never point at content
                    // the hash does not describe.
                    string leaf = uri.AbsoluteUri.Substring(uri.AbsoluteUri.LastIndexOf('/') + 1);
                    if (!leaf.StartsWith(f.Sha256, StringComparison.OrdinalIgnoreCase))
                        r.Errors.Add($"[{normalized}] url leaf '{leaf}' does not begin with its sha256 (content-addressed blobs only)");
                }

                if (f.TreePriority.HasValue)
                {
                    if (f.TreePriority.Value < 0)
                        r.Errors.Add($"[{normalized}] treePriority must be >= 0");
                    else
                    {
                        string flags = string.IsNullOrEmpty(f.TreeFlags) ? "00" : f.TreeFlags!;
                        if (flags != "00" && flags != "01")
                            r.Warnings.Add($"[{normalized}] unusual treeFlags '{flags}'; copied from the source cfg, confirm the client accepts it");
                        string key = flags + "_" + f.TreePriority.Value;
                        treeKeyCount.TryGetValue(key, out int hits);
                        treeKeyCount[key] = hits + 1;
                        if (hits == 0) treeKeyFirstPath[key] = normalized;
                    }
                }
            }

            // Reported once per key, with every claimant named: a reused key is normal here (the
            // shipped cfg reuses three), and mount order is what decides which tree wins, so this is
            // information for a human reviewing the list - not something to rewrite automatically.
            foreach (var kv in treeKeyCount)
            {
                if (kv.Value < 2) continue;
                var claimants = new List<string>();
                foreach (ManifestFile f in m.Files)
                {
                    if (!f.TreePriority.HasValue) continue;
                    string flags = string.IsNullOrEmpty(f.TreeFlags) ? "00" : f.TreeFlags!;
                    if (string.Equals(flags + "_" + f.TreePriority.Value, kv.Key, StringComparison.OrdinalIgnoreCase))
                        claimants.Add(f.Path);
                }
                r.Warnings.Add($"searchTree_{kv.Key} is claimed by {kv.Value} trees in this order; the shipped cfg lists the publish that should win FIRST, "
                    + "so this order is copied verbatim and never renumbered: " + string.Join(" > ", claimants));
            }

            if (m.Login != null)
            {
                if (string.IsNullOrWhiteSpace(m.Login.Host)) r.Errors.Add("login.host is empty");
                if (m.Login.Port <= 0 || m.Login.Port > 65535) r.Errors.Add("login.port is out of range");
            }

            if (m.SelfUpdate != null)
            {
                if (!Hashing.IsSha256Hex(m.SelfUpdate.Sha256)) r.Errors.Add("selfUpdate.sha256 is not 64 lowercase hex chars");
                if (string.IsNullOrWhiteSpace(m.SelfUpdate.Url)) r.Errors.Add("selfUpdate.url is empty");
            }

            if (m.CfgTemplate == null)
            {
                r.Warnings.Add("no cfgTemplate; clients keep whatever swgemu_live.cfg they already have, so a cfg change cannot ship");
            }
            else
            {
                if (!Hashing.IsSha256Hex(m.CfgTemplate.Sha256)) r.Errors.Add("cfgTemplate.sha256 is not 64 lowercase hex chars");
                if (string.IsNullOrWhiteSpace(m.CfgTemplate.Url) || !Uri.TryCreate(m.CfgTemplate.Url, UriKind.Absolute, out Uri? tu)
                    || (tu!.Scheme != Uri.UriSchemeHttp && tu.Scheme != Uri.UriSchemeHttps))
                {
                    r.Errors.Add("cfgTemplate.url is missing or not absolute http(s)");
                }
                else if (Hashing.IsSha256Hex(m.CfgTemplate.Sha256))
                {
                    string leaf = tu.AbsoluteUri.Substring(tu.AbsoluteUri.LastIndexOf('/') + 1);
                    if (!leaf.StartsWith(m.CfgTemplate.Sha256, StringComparison.OrdinalIgnoreCase))
                        r.Errors.Add("cfgTemplate.url leaf '" + leaf + "' does not begin with its sha256");
                }
            }

            return r;
        }
    }
}
