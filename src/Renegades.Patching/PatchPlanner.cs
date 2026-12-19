using System;
using System.Collections.Generic;
using System.IO;

namespace Renegades.Patching
{
    public struct FileStamp
    {
        public long Size;
        public long MtimeUtcTicks;
    }

    /// <summary>Filesystem access, abstracted so the planner can be tested without a real install.</summary>
    public interface IInstallProbe
    {
        FileStamp? Stamp(string normalizedPath);
        string? Hash(string normalizedPath);
    }

    public enum DownloadReason
    {
        NotInstalled,
        SizeChanged,
        TimestampChanged,
        HashMismatch,
        VerificationRequested
    }

    public sealed class PlanItem
    {
        public string Path { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public DownloadReason Reason { get; set; }
    }

    public sealed class PatchPlan
    {
        public int Build { get; set; }
        public List<PlanItem> Downloads { get; } = new List<PlanItem>();
        public List<string> DeleteCandidates { get; } = new List<string>();

        /// <summary>
        /// Paths the manifest named that we never touch: the base client's copyrighted game files, and the
        /// player's own files (user.cfg, options.cfg, swgemu.cfg, profiles/). Neither fetched nor deleted,
        /// always reported. Reaching this list means the manifest, the content dir, or the CDN is lying -
        /// the patcher refuses to publish either kind, and Validate refuses to accept one, so this is the
        /// last net under a manifest that got past both.
        /// </summary>
        public List<string> Blocked { get; } = new List<string>();

        public int UpToDateCount { get; set; }

        /// <summary>
        /// Set when the manifest names no files at all while this install holds files the launcher put
        /// there. Read that as STOP: the orphan pass below would mark every one of them for deletion, which
        /// is the one shape of patch that empties an install instead of updating it. `patchtool scan`
        /// refuses to publish such a manifest once any content of ours is live, so getting here means the
        /// manifest was hand-edited or came from somewhere else. The fix is a real manifest, never a delete.
        /// </summary>
        public bool EmptyManifestAgainstInstalledFiles { get; set; }

        /// <summary>State entries confirmed good during planning; merged into launcher-state.json after apply.</summary>
        public Dictionary<string, LocalEntry> Verified { get; } = new Dictionary<string, LocalEntry>(StringComparer.OrdinalIgnoreCase);

        public long TotalBytes
        {
            get
            {
                long total = 0;
                foreach (PlanItem i in Downloads) total += i.Size;
                return total;
            }
        }

        public bool IsCurrent => Downloads.Count == 0 && DeleteCandidates.Count == 0;
    }

    public static class PatchPlanner
    {
        /// <summary>
        /// Decides what to fetch by evaluating EVERY file independently.
        ///
        /// The old launcher kept a single `needFile` flag outside its loop and only ever set it to
        /// false (LauncherWindow.h:923/939), so the first already-current file suppressed every
        /// later file - including brand new ones. PatchPlans here are the regression test for that.
        /// </summary>
        public static PatchPlan Create(GameManifest manifest, LocalState state, IInstallProbe probe,
                                       ContentFilter protection, bool forceHash, ISet<string>? baseClientFiles = null)
        {
            var plan = new PatchPlan { Build = manifest.Build };
            var manifestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ManifestFile f in manifest.Files)
            {
                string? normalized = PathGuard.Normalize(f.Path, out string? _);
                if (normalized == null) continue;      // Validate() already refused this manifest
                manifestPaths.Add(normalized);

                // The base client is the player's own game: copyrighted, already installed, and not
                // obtainable from us. A manifest that names one is wrong or hostile, and downloading it
                // would replace a file the player legitimately owns with whatever the CDN served.
                if (baseClientFiles != null && baseClientFiles.Contains(normalized))
                {
                    plan.Blocked.Add(normalized);
                    continue;
                }

                // The same reasoning covers the player's own files. There is no create-only exception any more
                // because there is nothing to make an exception FOR: the only file it existed for was our copy of
                // swgemu.cfg, and that is a retail client file. A fresh install gets it from the game, so a
                // manifest naming a player-owned path is simply wrong, and "install it when absent" would be us
                // deciding that a stranger's file belongs to us to place.
                if (protection != null && protection.IsProtected(normalized))
                {
                    plan.Blocked.Add(normalized);
                    continue;
                }

                FileStamp? stamp = probe.Stamp(normalized);

                if (stamp == null)
                {
                    plan.Downloads.Add(NewItem(f, DownloadReason.NotInstalled));
                    continue;
                }

                bool current = IsCurrent(f, stamp.Value, normalized, state, probe, forceHash);

                if (current)
                {
                    plan.UpToDateCount++;
                    plan.Verified[normalized] = new LocalEntry
                    {
                        Sha256 = f.Sha256,
                        Size = f.Size,
                        MtimeUtcTicks = stamp.Value.MtimeUtcTicks
                    };
                    continue;
                }

                // Everything reaching here is a file WE published, so a difference is either our new bytes or a
                // corrupted copy, and re-fetching is the answer either way. (A file the player owns never gets
                // this far: the manifest may not name one, and the two guards above stop it if one does.)
                DownloadReason reason = stamp.Value.Size != f.Size
                    ? DownloadReason.SizeChanged
                    : (forceHash ? DownloadReason.VerificationRequested : DownloadReason.HashMismatch);
                plan.Downloads.Add(NewItem(f, reason));
            }

            // Only paths the launcher itself installed are ever considered for removal, and only
            // outside the protected set. Player content is never deleted - and neither is a base-client
            // file, even if an earlier bad manifest recorded one as ours: deleting it would take away a
            // game file the player owns and cannot re-download from us.
            foreach (string tracked in state.Files.Keys)
            {
                if (manifestPaths.Contains(tracked)) continue;
                string? normalized = PathGuard.Normalize(tracked, out string? _);
                if (normalized == null) continue;
                if (protection != null && protection.IsProtected(normalized)) continue;
                if (baseClientFiles != null && baseClientFiles.Contains(normalized)) continue;
                plan.DeleteCandidates.Add(normalized);
            }

            // The case that deletes an install rather than updating it: a manifest that names nothing,
            // diffed against an install that has our content on it. Every tracked file lands in
            // DeleteCandidates above, and the plan would look like a legitimate cleanup.
            if (manifest.Files.Count == 0 && state.Files.Count > 0)
                plan.EmptyManifestAgainstInstalledFiles = true;

            return plan;
        }

        /// <summary>
        /// Size is a cheap filter, the cached hash+mtime is the fast path, and a real hash is the
        /// answer. A size match alone never counts as current - that is all the old launcher checked,
        /// which is how a truncated download sat on disk forever (CurlHelper.cpp:82 truncated the
        /// working file and :88 ignored curl's return code).
        /// </summary>
        private static bool IsCurrent(ManifestFile f, FileStamp stamp, string normalized,
                                      LocalState state, IInstallProbe probe, bool forceHash)
        {
            if (stamp.Size != f.Size) return false;

            if (!forceHash && state.TryGet(normalized, out LocalEntry cached)
                && cached.Size == f.Size
                && cached.MtimeUtcTicks == stamp.MtimeUtcTicks
                && string.Equals(cached.Sha256, f.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string? actual = probe.Hash(normalized);
            return actual != null && string.Equals(actual, f.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        private static PlanItem NewItem(ManifestFile f, DownloadReason reason)
        {
            return new PlanItem
            {
                Path = f.Path,
                Url = f.Url,
                Sha256 = f.Sha256,
                Size = f.Size,
                Reason = reason
            };
        }
    }

    /// <summary>Real filesystem probe, rooted at a game install directory.</summary>
    public sealed class FileSystemProbe : IInstallProbe
    {
        private readonly string _root;

        public FileSystemProbe(string gameRoot) { _root = Path.GetFullPath(gameRoot); }

        public FileStamp? Stamp(string normalizedPath)
        {
            if (!PathGuard.TryRootedPath(_root, normalizedPath, out string full, out string? _)) return null;
            if (!File.Exists(full)) return null;

            FileInfo fi = new FileInfo(full);
            return new FileStamp { Size = fi.Length, MtimeUtcTicks = fi.LastWriteTimeUtc.Ticks };
        }

        public string? Hash(string normalizedPath)
        {
            if (!PathGuard.TryRootedPath(_root, normalizedPath, out string full, out string? _)) return null;
            if (!File.Exists(full)) return null;
            try { return Hashing.Sha256File(full); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
}
