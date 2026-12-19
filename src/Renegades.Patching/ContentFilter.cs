using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Renegades.Update;

namespace Renegades.Patching
{
    /// <summary>
    /// Two jobs, one list format:
    ///   1. Which files in the publish source are part of the patch (patchtool scan).
    ///   2. Which paths the launcher must refuse to write or delete no matter what a manifest says
    ///      (player settings, profiles, logs, launcher state).
    /// Patterns are gitignore-flavoured: '*' within a segment, '**' across segments, '!' to un-ignore.
    /// </summary>
    public sealed class ContentFilter
    {
        private readonly List<Rule> _rules = new List<Rule>();

        private sealed class Rule
        {
            public bool Negated;
            public string Pattern = "";
            public System.Text.RegularExpressions.Regex Regex = null!;
        }

        /// <summary>
        /// Never publish these, and never touch them on a client. The old launcher wrote
        /// user.cfg-adjacent files and rewrote swgemu_live.cfg wholesale, which is how player
        /// settings and hand-installed trees kept disappearing.
        ///
        /// The list ends with the launcher's own files (<see cref="LauncherOwnedPatterns"/>): the game
        /// feed and the launcher release are not two ways to deliver the same file.
        /// </summary>
        public static string[] DefaultProtectedPatterns = ComposeDefaultPatterns();

        /// <summary>
        /// The launcher's own files, named from the layout in Renegades.Update rather than written out a
        /// second time here, so that "what a release ships" and "what the patch feed must never ship"
        /// cannot drift apart.
        ///
        /// They belong on this list for two reasons, and both fail quietly:
        ///
        ///   - A feed that carries <c>RenegadesLauncher.exe</c> can undo an update. The updater installs the
        ///     newer launcher, the next patch puts the older one back, and the player is offered the same
        ///     launcher update on every start, with no error reported anywhere.
        ///   - A feed that once carried <c>RenegadesSelfUpdater.exe</c> and later stopped naming it would
        ///     delete the updater from every install, because that is how withdrawn content is taken back
        ///     out. A folder with no updater cannot update itself, and has no way to say it lost one.
        ///
        /// The update side already has the mirror-image rule: <see cref="PackageLayout"/> is an allow list,
        /// so a package that names a game file is refused. This is the half that stops the game feed
        /// reaching the other way. Note that nothing in the updater consults this list - it swaps files
        /// using the allow list, so protecting launcher files here cannot interfere with an update.
        /// </summary>
        public static string[] LauncherOwnedPatterns()
        {
            var patterns = new List<string>
            {
                PackageLayout.LauncherExe,
                PackageLayout.LauncherConfig,
                PackageLayout.UpdaterExe,
                PackageLayout.UpdaterConfig,
                PackageLayout.DependencyFolder + "/**",
            };
            foreach (string rootDll in PackageLayout.UpdaterRootDlls) patterns.Add(rootDll);
            return patterns.ToArray();
        }

        private static string[] ComposeDefaultPatterns()
        {
            var patterns = new List<string>
            {
                "user.cfg",
                "options.cfg",
                "swgemu.cfg",
                "SWGEmuLauncher.cfg",
                "launcher-state.json",
                "profiles/**",
                "characterlist_*.txt",
                "**/*.log",
                "update/**",
                "keys/**",
                ".patchignore",
            };
            patterns.AddRange(LauncherOwnedPatterns());
            return patterns.ToArray();
        }

        public static ContentFilter CreateDefault()
        {
            var f = new ContentFilter();
            foreach (string p in DefaultProtectedPatterns) f.Add(p);
            return f;
        }

        public static ContentFilter Load(string? ignoreFilePath, IEnumerable<string>? extraPatterns = null)
        {
            var f = new ContentFilter();
            foreach (string p in DefaultProtectedPatterns) f.Add(p);

            if (!string.IsNullOrEmpty(ignoreFilePath) && File.Exists(ignoreFilePath))
            {
                foreach (string line in File.ReadAllLines(ignoreFilePath, Encoding.UTF8))
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t.StartsWith("#")) continue;
                    f.Add(t);
                }
            }

            if (extraPatterns != null)
                foreach (string p in extraPatterns) f.Add(p);

            return f;
        }

        public void Add(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return;
            string p = pattern.Trim();
            bool negated = false;
            if (p.StartsWith("!")) { negated = true; p = p.Substring(1).Trim(); }
            p = p.Replace('\\', '/').TrimStart('/');
            if (p.Length == 0) return;

            _rules.Add(new Rule
            {
                Negated = negated,
                Pattern = p,
                Regex = BuildRegex(p)
            });
        }

        /// <summary>True when the path is player/user data that must never be written or deleted.</summary>
        public bool IsProtected(string normalizedPath) => MatchesAny(normalizedPath);

        /// <summary>True when the path should be skipped while scanning a publish source tree.</summary>
        public bool IsIgnored(string normalizedPath) => MatchesAny(normalizedPath);

        private bool MatchesAny(string normalizedPath)
        {
            string path = normalizedPath.Replace('\\', '/');
            bool matched = false;
            // Last matching rule wins, so later rules can carve exceptions out of earlier ones.
            foreach (Rule r in _rules)
                if (r.Regex.IsMatch(path)) matched = !r.Negated;
            return matched;
        }

        private static System.Text.RegularExpressions.Regex BuildRegex(string pattern)
        {
            var sb = new StringBuilder("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '*')
                {
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        // "**/" matches zero or more segments; bare "**" matches anything.
                        if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                        {
                            sb.Append("(?:.*/)?");
                            i += 2;
                        }
                        else
                        {
                            sb.Append(".*");
                            i++;
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");
                    }
                }
                else if (c == '?')
                {
                    sb.Append("[^/]");
                }
                else
                {
                    sb.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
                }
            }

            // A rule without a trailing separator matches the item and everything beneath it.
            sb.Append("(?:/.*)?$");
            return new System.Text.RegularExpressions.Regex(sb.ToString(),
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }
    }
}
