using System;
using System.Collections.Generic;

namespace Renegades.Update
{
    public enum SwapMode
    {
        /// <summary>No file there now; a plain copy in.</summary>
        CopyNew,

        /// <summary>File is there and not locked; File.Replace, so the working file is never absent.</summary>
        ReplaceInPlace,

        /// <summary>
        /// File is there and LOCKED by a running process. Windows will not overwrite or delete it but
        /// will rename it, so: rename the old to X.old, copy the new X into place, and let a later run
        /// delete the .old. This is the only way to update a program that is running.
        /// </summary>
        RenameThenCopy,

        /// <summary>
        /// Present in the install, absent from the new package: no longer shipped. Renamed to X.old,
        /// never deleted outright, so an interrupted cleanup is recoverable.
        /// </summary>
        RetireOld,
    }

    public sealed class SwapEntry
    {
        public SwapMode Mode { get; set; }

        /// <summary>Install-relative, normalized, backslashes.</summary>
        public string RelativePath { get; set; } = string.Empty;

        /// <summary>Where the previous file goes, when the mode involves keeping it out of the way.</summary>
        public string? BackupRelativePath { get; set; }

        public override string ToString() => Mode + " " + RelativePath;
    }

    public sealed class SwapPlan
    {
        public List<SwapEntry> Entries { get; } = new List<SwapEntry>();
        public List<string> Errors { get; } = new List<string>();

        public bool IsValid => Errors.Count == 0;
        public override string ToString() => IsValid ? Entries.Count + " file operations" : string.Join("; ", Errors);
    }

    /// <summary>
    /// What the install folder looks like RIGHT NOW. The planner asks, the caller answers from the
    /// real filesystem.
    ///
    /// This indirection is what makes the swap testable: whether a file is locked by a running process
    /// is not a fact a unit test can arrange against the real OS, and the difference between
    /// ReplaceInPlace and RenameThenCopy is the difference between an update that works and one that
    /// fails on the one file that matters. So the lock question is an input, and a test can say "the
    /// exe is locked" and check that the plan responds by renaming.
    /// </summary>
    public interface IInstallProbe
    {
        bool FileExists(string relativePath);
        bool IsDirectory(string relativePath);

        /// <summary>True when some running process has this file open in a way that blocks writing.</summary>
        bool IsLocked(string relativePath);

        /// <summary>
        /// Files currently in the install inside the RETIRE_SCOPE (see SwapPlanner), install-relative.
        /// Deliberately narrow: the install is a game folder holding a 163 MB .tre and who-knows-what
        /// else, and an updater that walks it is slow, and an updater that walks it and compares against
        /// the package is one bad directory listing away from deleting player content.
        /// </summary>
        IEnumerable<string> OwnedFiles();
    }

    /// <summary>
    /// Maps a validated package onto an install folder: which files get copied, which need the
    /// rename dance, which stop being shipped.
    ///
    /// The plan is DATA, not side effects. Producing it cannot damage anything, so it can be logged in
    /// full, shown in a test, and reviewed by a player's support thread. The executor's job is to do
    /// exactly this list and nothing else.
    /// </summary>
    public static class SwapPlanner
    {
        /// <summary>The only area from which files are ever retired automatically. See IInstallProbe.OwnedFiles.</summary>
        public const string RetireScope = PackageLayout.DependencyFolder;

        public static SwapPlan Plan(IEnumerable<string> packageEntriesNormalized, IInstallProbe probe)
        {
            var plan = new SwapPlan();
            var inPackage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in packageEntriesNormalized)
            {
                string rel = PackageLayout.Normalize(raw);
                if (rel.Length == 0) continue;

                if (!PackageLayout.IsLauncherOwnedPath(rel))
                {
                    plan.Errors.Add("refusing to write " + rel + ": " + PackageLayout.NotOwnedReason(rel));
                    continue;
                }
                if (!inPackage.Add(rel)) continue;

                if (probe.IsDirectory(rel))
                {
                    // A directory in the way of a file is not a lock problem: replacing it means
                    // recursing into something the launcher does not own. Stop and say so.
                    plan.Errors.Add(rel + " exists as a folder, not a file; refusing to replace a folder with a file");
                    continue;
                }

                if (!probe.FileExists(rel))
                {
                    plan.Entries.Add(new SwapEntry { Mode = SwapMode.CopyNew, RelativePath = rel });
                }
                else if (probe.IsLocked(rel))
                {
                    plan.Entries.Add(new SwapEntry
                    {
                        Mode = SwapMode.RenameThenCopy,
                        RelativePath = rel,
                        BackupRelativePath = rel + ".old",
                    });
                }
                else
                {
                    plan.Entries.Add(new SwapEntry { Mode = SwapMode.ReplaceInPlace, RelativePath = rel });
                }
            }

            if (!inPackage.Contains(PackageLayout.LauncherExe))
                plan.Errors.Add("the plan writes no " + PackageLayout.LauncherExe + "; refusing to run it");

            RetireStaleDependencies(plan, probe, inPackage);

            return plan;
        }

        /// <summary>
        /// Dependency dlls that shipped in the old version and not in the new one are retired, or the
        /// install keeps accumulating dlls nothing loads - and an orphaned old dll in RGDLLS can be
        /// picked up by the assembly resolver and turn into a bug nobody can explain.
        ///
        /// Retirement is confined to RGDLLS, and the launcher exe, its .config and the updater exe are
        /// never retired here no matter what the package omits. Losing an exe because a package was
        /// built with one file missing is the exact bricked-install this whole design exists to avoid.
        /// </summary>
        private static void RetireStaleDependencies(SwapPlan plan, IInstallProbe probe, HashSet<string> inPackage)
        {
            IEnumerable<string> owned;
            try { owned = probe.OwnedFiles(); }
            catch (Exception ex)
            {
                // A folder we cannot list is not a licence to delete nothing OR everything. Leave the
                // install alone and report it: the update still applies, the stale dll is cosmetic.
                plan.Errors.Add("could not list " + RetireScope + " to retire stale dependencies: " + ex.Message);
                return;
            }

            foreach (string raw in owned)
            {
                string rel = PackageLayout.Normalize(raw);
                if (rel.Length == 0) continue;

                if (!rel.StartsWith(RetireScope + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                if (!PackageLayout.IsLauncherOwnedPath(rel)) continue;
                if (inPackage.Contains(rel)) continue;

                plan.Entries.Add(new SwapEntry
                {
                    Mode = SwapMode.RetireOld,
                    RelativePath = rel,
                    BackupRelativePath = rel + ".old",
                });
            }
        }
    }
}
