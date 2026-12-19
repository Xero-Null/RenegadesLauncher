using System;
using System.Collections.Generic;

namespace Renegades.Update
{
    /// <summary>What a package check decided, in words a log or a dialog can use.</summary>
    public sealed class PackageReport
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();

        public bool IsValid => Errors.Count == 0;

        public override string ToString()
            => IsValid ? "package ok" : string.Join("; ", Errors);
    }

    /// <summary>
    /// Decides whether a set of package entries may be extracted over an install AT ALL, before a
    /// single byte is written.
    ///
    /// The ordering is the safety property. Extraction is where a bad package does damage; a plan
    /// rejected here leaves the install exactly as it was. The swap code never gets to discover on
    /// its own that the zip wrapped everything in a "publish\" folder - by then the damage would be a
    /// game folder with RenegadesLauncher.exe missing from the root and a stray subfolder nobody
    /// understands.
    ///
    /// It takes entry NAMES only, not bytes, so it runs in a test with no zip and no filesystem, and
    /// so a huge or malformed archive is refused before anything is decompressed.
    /// </summary>
    public static class PackageValidator
    {
        /// <param name="entryNames">Names exactly as the archive stores them - raw, not normalized.</param>
        /// <param name="requireUpdater">
        /// True when the package is expected to carry the updater as well as the launcher. The updater
        /// passes true for a full package; a launcher-only package sets false, because retiring the
        /// updater on the strength of a package that never meant to ship one is how an install ends up
        /// unable to update itself ever again.
        /// </param>
        public static PackageReport Validate(IEnumerable<string> entryNames, bool requireUpdater)
        {
            var r = new PackageReport();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var safe = new List<string>();          // normalized, path-safe, not yet judged for ownership

            foreach (string? raw in entryNames)
            {
                if (raw == null) continue;

                string entry = raw.Replace('/', '\\').Trim();
                if (entry.Length == 0) continue;
                if (entry.EndsWith("\\", StringComparison.Ordinal)) continue;   // a directory entry

                if (!PackageLayout.IsSafeRelativePath(raw, out string unsafeReason))
                {
                    r.Errors.Add("refusing a package entry because " + unsafeReason);
                    continue;
                }

                string norm = PackageLayout.Normalize(raw);

                if (!seen.Add(norm))
                {
                    // Two entries differing only by case ("RGDLLS\Foo.dll" and "RGDLLS\foo.dll")
                    // resolve to one file on Windows, so which one wins depends on archive order.
                    // That is a corrupted-looking install with no corrupted-looking download.
                    r.Errors.Add("the package names the same file twice: " + norm);
                    continue;
                }

                safe.Add(norm);
            }

            // A wrapper folder is the single most likely way a hand-built zip is wrong, and it fails
            // silently: the extract "succeeds" and the launcher simply is not there afterwards.
            //
            // The statistics are taken over EVERY safe entry, deliberately, not over the launcher-owned
            // ones. Measuring only the accepted entries made this check unreachable - a package wrapped in
            // "publish\" has no launcher-owned entries at all, so it never had a top folder to report, and
            // the one sentence that names the builder's actual mistake was drowned in a list of refusals
            // that each said "not a launcher-owned path".
            bool anyAtRoot = false;
            string? commonTop = null;
            bool mixedTop = false;

            foreach (string norm in safe)
            {
                int slash = norm.IndexOf('\\');
                if (slash < 0)
                {
                    anyAtRoot = true;
                    commonTop = null;
                    mixedTop = true;
                }
                else
                {
                    string top = norm.Substring(0, slash);
                    if (commonTop == null) commonTop = top;
                    else if (!string.Equals(commonTop, top, StringComparison.OrdinalIgnoreCase)) mixedTop = true;
                }
            }

            if (!anyAtRoot && commonTop != null && !mixedTop
                && !string.Equals(commonTop, PackageLayout.DependencyFolder, StringComparison.OrdinalIgnoreCase))
            {
                r.Errors.Add("the package nests every file under \"" + commonTop + "\\\". The updater extracts onto "
                             + "the install folder, so the launcher and its .config must sit at the root of the archive.");

                // Return rather than also listing every entry as unowned. Both are true, and the wrapper
                // sentence is the one a person who built the zip can act on.
                return r;
            }

            var normalized = new List<string>();
            foreach (string norm in safe)
            {
                if (!PackageLayout.IsLauncherOwnedPath(norm))
                {
                    r.Errors.Add("refusing to install " + norm + ": " + PackageLayout.NotOwnedReason(norm)
                                 + ". A launcher package carries only the launcher.");
                    continue;
                }

                normalized.Add(norm);
            }

            if (normalized.Count == 0)
            {
                r.Errors.Add("the package contains no launcher files at all");
                return r;
            }

            if (!ContainsExact(normalized, PackageLayout.LauncherExe))
                r.Errors.Add("the package does not contain " + PackageLayout.LauncherExe + " at its root");

            if (!ContainsExact(normalized, PackageLayout.LauncherConfig))
                r.Errors.Add("the package does not contain " + PackageLayout.LauncherConfig
                             + ". It holds the binding redirects, and the .NET Framework configuration loader only "
                             + "looks beside the exe, so an exe without it fails on startup.");

            if (requireUpdater && !ContainsExact(normalized, PackageLayout.UpdaterExe))
                r.Errors.Add("the package does not contain " + PackageLayout.UpdaterExe + " at its root");

            if (ContainsExact(normalized, PackageLayout.UpdaterExe) && !requireUpdater)
                r.Warnings.Add("the package carries " + PackageLayout.UpdaterExe + " but the updater was not required");

            return r;
        }

        private static bool ContainsExact(List<string> entries, string name)
        {
            foreach (string e in entries)
                if (string.Equals(e, name, StringComparison.OrdinalIgnoreCase) && e.IndexOf('\\') < 0) return true;
            return false;
        }
    }
}
