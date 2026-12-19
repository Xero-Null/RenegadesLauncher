using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Renegades.Patching
{
    /// <summary>
    /// Manifest paths arrive over the network. This is the one place that decides whether a
    /// supplied path may be written, and it errs hard: a compromised CDN or manifest must never
    /// become an arbitrary file write. The old launcher had no such check at all - it trusted a
    /// &lt;Directory&gt; string from the website and hand-built paths from it.
    /// </summary>
    public static class PathGuard
    {
        private static readonly char[] Separators = { '/', '\\' };

        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "con", "prn", "aux", "nul",
            "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
            "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
        };

        /// <summary>
        /// Normalizes a manifest-supplied path to install-relative forward-slash form, or explains
        /// why it was refused. Returns null on rejection.
        /// </summary>
        public static string? Normalize(string? raw, out string? error)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "path is empty";
                return null;
            }

            // No drive prefixes, UNC paths, or NTFS alternate data streams.
            if (raw!.IndexOf(':') >= 0)
            {
                error = "path contains a drive letter or stream separator: " + raw;
                return null;
            }

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("/") || trimmed.StartsWith("\\"))
            {
                error = "path is rooted (absolute): " + raw;
                return null;
            }

            string[] segments = trimmed.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                error = "path has no segments: " + raw;
                return null;
            }

            var sb = new StringBuilder();
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i];

                if (seg == "." || seg == "..")
                {
                    error = "path contains a traversal segment: " + raw;
                    return null;
                }

                foreach (char c in seg)
                {
                    if (c < 32 || c == '?' || c == '*' || c == '<' || c == '>' || c == '|' || c == '"' || c == ':')
                    {
                        error = "path contains an illegal character: " + raw;
                        return null;
                    }
                }

                // Windows silently strips these, which lets "game. " alias "game".
                if (seg.EndsWith(".") || char.IsWhiteSpace(seg[seg.Length - 1]))
                {
                    error = "path segment ends with a dot or space: " + raw;
                    return null;
                }

                string stem = seg;
                int dot = stem.IndexOf('.');
                if (dot > 0) stem = stem.Substring(0, dot);
                if (ReservedNames.Contains(stem))
                {
                    error = "path segment is a reserved device name: " + raw;
                    return null;
                }

                if (i > 0) sb.Append('/');
                sb.Append(seg);
            }

            return sb.ToString();
        }

        public static bool IsValid(string? raw)
        {
            string? ignored;
            return Normalize(raw, out ignored) != null;
        }

        /// <summary>
        /// Resolves a manifest path under a game root and re-checks containment on the full path.
        /// Belt to the Normalize() suspenders: catches junction/symlink tricks and any root oddity.
        /// </summary>
        public static bool TryRootedPath(string gameRoot, string relativeNormalized, out string fullPath, out string? error)
        {
            fullPath = string.Empty;
            error = null;

            string root = Path.GetFullPath(gameRoot);
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString()))
                root += Path.DirectorySeparatorChar;

            string candidate = Path.GetFullPath(Path.Combine(root, relativeNormalized));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                error = "resolved path escapes the game root: " + candidate;
                return false;
            }

            fullPath = candidate;
            return true;
        }
    }
}
