using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Renegades.Update;

namespace Renegades.Patching
{
    /// <summary>Progress, in the shape a UI wants it: what is happening, and how much of it is done.</summary>
    public interface IApplySink
    {
        void Status(string message);
        void FileStarted(string path, long size);
        void Bytes(string path, long delta);
    }

    public sealed class ApplyReport
    {
        public int Build { get; set; }
        public int Downloaded { get; set; }
        public int Deleted { get; set; }
        public int UpToDate { get; set; }
        public int Failed { get; set; }
        public long Bytes { get; set; }

        /// <summary>True when this run changed the install and recorded the new patch number.</summary>
        public bool Applied { get; set; }

        public int StateBuild { get; set; } = -1;

        public List<string> Errors { get; } = new List<string>();
        public List<string> Notes { get; } = new List<string>();
        public List<string> Blocked { get; } = new List<string>();

        /// <summary>
        /// The cfg files this run actually wrote - named, because a patch that ships no files at all is
        /// nothing but these two. "0 files, 0 bytes" describing a run that put the server address on disk
        /// reads like a run that did nothing, which is how a player ends up pressing Play on an install
        /// with no swgemu_login.cfg.
        /// </summary>
        public List<string> CfgFiles { get; } = new List<string>();
    }

    /// <summary>
    /// What an install is still missing, decided without fetching anything.
    ///
    /// "Up to date" used to mean only "nothing to download and nothing to delete". That is right for a patch
    /// carrying content and exactly wrong for the one patch that carries none: the initial patch publishes
    /// the server address and the cfg template and no files, so its plan came back empty, the launcher
    /// called the install current, offered Play, and never wrote either cfg. The client it launched had no
    /// address to knock on and no mount list to read - a broken install reported as finished, with the log
    /// saying "up to date" while it said so. The cfg files and the recorded patch number are therefore part
    /// of the answer, not a detail of the download pass.
    /// </summary>
    public sealed class InstallGap
    {
        /// <summary>Bytes to fetch or files to remove: the work a player weighs before saying yes.</summary>
        public bool FetchOrRemove { get; set; }

        /// <summary>One of the two cfg files is absent, or says something other than what this manifest says.</summary>
        public bool CfgFiles { get; set; }

        /// <summary>launcher-state.json does not name this patch number.</summary>
        public bool RecordPatch { get; set; }

        public bool Nothing => !FetchOrRemove && !CfgFiles && !RecordPatch;

        /// <summary>
        /// Nothing to download and nothing to delete - only the cfg files and/or the patch number are
        /// outstanding. There is no cost here to consent to, so there is no dialog to wait for.
        /// </summary>
        public bool OnlyCfgWork => !FetchOrRemove && (CfgFiles || RecordPatch);
    }

    /// <summary>
    /// The apply pass: plan, preflight, download, commit, delete, regenerate cfgs, record state.
    ///
    /// Two calls, because the player sees the cost before paying it: Plan() has no side effects, so the
    /// UI can ask "N files, X bytes - go?" and only then call ApplyAsync with the plan it showed.
    ///
    /// The order of the endings is the safety model:
    ///   * state is recorded per file, only for a file actually committed, and only after it hashes right;
    ///   * the cfgs - which decide what the game mounts - are written only when every file arrived;
    ///   * the applied patch number is written last, only on a fully clean run.
    /// So a run that dies halfway leaves the install exactly as usable as it was, still numbered at the
    /// old patch, and the next launch re-plans and finishes. The old launcher stamped its version per
    /// file and then skipped everything after the first already-current file (LauncherWindow.h:923/939),
    /// which is how a client got permanently stuck half-patched with no way back.
    /// </summary>
    public static class PatchApplier
    {
        public const string StateFileName = "launcher-state.json";
        public const string LiveCfgName = "swgemu_live.cfg";
        public const string LoginCfgName = "swgemu_login.cfg";

        /// <summary>Two at a time: enough to fill a home connection, few enough not to thrash a spinning disk.</summary>
        public const int MaxConcurrentDownloads = 2;

        public static string StatePath(string gameRoot) => Path.Combine(gameRoot, StateFileName);

        public static PatchPlan Plan(GameManifest manifest, string gameRoot, bool verifyAll)
        {
            LocalState state = LocalState.Load(StatePath(gameRoot));
            return PatchPlanner.Create(manifest, state, new FileSystemProbe(gameRoot),
                                       ContentFilter.CreateDefault(), verifyAll);
        }

        /// <summary>
        /// Everything the launcher still owes this install, in one answer the UI can word. The plan is a
        /// file-by-file diff and says nothing about the two cfg files or about whether the patch number was
        /// ever recorded, so a caller that asks only the plan can be told "nothing to do" by an install that
        /// cannot log in.
        /// </summary>
        public static InstallGap Assess(GameManifest manifest, PatchPlan plan, LocalState state, string gameRoot)
        {
            return new InstallGap
            {
                FetchOrRemove = plan.Downloads.Count > 0 || plan.DeleteCandidates.Count > 0,
                CfgFiles = !CfgsMatchHere(manifest, gameRoot),
                RecordPatch = state.AppliedBuild != manifest.Build,
            };
        }

        /// <summary>
        /// Do the two cfg files on disk already say what this manifest says they should?
        ///
        /// Deliberately cheap and entirely local: this is asked on every launch, before anyone has agreed to
        /// fetch anything, so it does not download the cfg template.
        ///
        /// The login cfg is answered exactly - the text is rendered from the manifest and compared byte for
        /// byte, which is the same test the write applies, so "matches" means "writing it would change
        /// nothing". That is what makes an address change land: the moment the published manifest names a
        /// different server, every install's file stops matching and gets rewritten, patch number or not.
        ///
        /// The live cfg is answered conservatively, because the full answer needs the template. The file must
        /// exist, must be mergeable (exactly one [SharedFile] - the same precondition the merge refuses
        /// without), must name every tree this manifest mounts at the slot it mounts it at, and must carry a
        /// maxSearchPriority that reaches them. Anything looser lets a mount line our tree needs go missing
        /// while the launcher still says "up to date" - and a tree the cfg does not name is content the
        /// player downloaded and never loads.
        /// </summary>
        public static bool CfgsMatchHere(GameManifest manifest, string gameRoot)
            => LoginCfgMatches(manifest, gameRoot) && LiveCfgNamesOurMounts(manifest, gameRoot);

        private static bool LoginCfgMatches(GameManifest manifest, string gameRoot)
        {
            // No address published: there is no login cfg for us to write, so nothing here can be stale.
            if (manifest.Login == null) return true;

            try
            {
                string want = CfgRenderer.RenderLoginCfg(manifest.Login.Host, manifest.Login.Port);
                string path = Path.Combine(gameRoot, LoginCfgName);
                return File.Exists(path) && File.ReadAllText(path) == want;
            }
            catch (Exception)
            {
                // An address this renderer refuses (empty host, port out of range) is not "already right".
                // Say the cfg files need work and let the write path report what is wrong, once, in full.
                return false;
            }
        }

        private static bool LiveCfgNamesOurMounts(GameManifest manifest, string gameRoot)
        {
            if (manifest.CfgTemplate == null) return true;

            string path = Path.Combine(gameRoot, LiveCfgName);
            if (!File.Exists(path)) return false;

            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception) { return false; }

            if (CfgRenderer.CountSharedFileSections(text) != 1) return false;

            var mounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeEntry e in TreeTable.ParseFromCfg(text).Entries)
                mounted.Add(e.Flags + "_" + e.Priority.ToString(CultureInfo.InvariantCulture) + "=" + e.Path);

            int highest = -1;
            foreach (ManifestFile f in manifest.Files)
            {
                if (!f.TreePriority.HasValue) continue;

                int priority = f.TreePriority.Value;
                if (priority > highest) highest = priority;

                string? norm = PathGuard.Normalize(f.Path, out string? _);
                if (norm == null) continue;   // Validate() already refused this manifest
                string flags = string.IsNullOrEmpty(f.TreeFlags) ? "00" : f.TreeFlags!;
                if (!mounted.Contains(flags + "_" + priority.ToString(CultureInfo.InvariantCulture) + "=" + norm))
                    return false;
            }

            // Nothing of ours to mount - an install's own list is its own business, and this is the state a
            // first patch leaves the world in: the file just has to exist and be mergeable.
            if (highest < 0) return true;

            return CfgRenderer.TryReadMaxSearchPriority(text, out int ceiling) && ceiling > highest;
        }

        public static async Task<ApplyReport> ApplyAsync(
            GameManifest manifest, PatchPlan plan, string gameRoot, ITransport transport,
            IApplySink? sink, CancellationToken ct)
        {
            ApplyReport r = new ApplyReport { Build = manifest.Build, UpToDate = plan.UpToDateCount };

            if (plan.EmptyManifestAgainstInstalledFiles)
            {
                r.Errors.Add("the manifest names no files at all, while this install holds files the launcher put");
                r.Errors.Add("there. Acting on it would delete them. Nothing was changed - the patch feed is wrong,");
                r.Errors.Add("not this install.");
                return r;
            }

            if (plan.Blocked.Count > 0)
            {
                foreach (string p in plan.Blocked)
                {
                    r.Blocked.Add(p);
                    r.Errors.Add("the manifest names '" + p + "', a file this install owns - the game's own or the"
                                 + " player's. We do not distribute those, so this manifest is not being applied.");
                }
                r.Errors.Add("Nothing was changed.");
                return r;
            }

            if (!PreflightDiskSpace(plan, gameRoot, r)) return r;

            LocalState state = LocalState.Load(StatePath(gameRoot));
            r.StateBuild = state.AppliedBuild;

            // Two downloads at a time, both writing entries into the same state map. A Dictionary is not
            // safe for concurrent writers, and the corruption this causes is a crash or a lost entry
            // weeks later, not an error now - so every state mutation takes this lock.
            object stateLock = new object();
            SemaphoreSlim slots = new SemaphoreSlim(MaxConcurrentDownloads);
            BlobDownloader downloader = new BlobDownloader(transport, gameRoot);
            List<Task> running = new List<Task>();

            foreach (PlanItem item in plan.Downloads)
            {
                PlanItem job = item;

                running.Add(Task.Run(async () =>
                {
                    bool holdingASlot = false;
                    try
                    {
                        await slots.WaitAsync(ct).ConfigureAwait(false);
                        holdingASlot = true;

                        sink?.Status("fetching " + job.Path + " (" + SizeText(job.Size) + ")");
                        sink?.FileStarted(job.Path, job.Size);

                        DownloadOutcome got = await downloader.FetchAsync(
                            new DownloadJob { Path = job.Path, Url = job.Url, Sha256 = job.Sha256, Size = job.Size },
                            new DirectProgress(n => sink?.Bytes(job.Path, n)), ct).ConfigureAwait(false);

                        if (!got.Ok)
                        {
                            lock (r) { r.Failed++; r.Errors.Add(got.Error ?? (job.Path + ": download failed")); }
                            return;
                        }

                        lock (r) { r.Downloaded++; r.Bytes += job.Size; }

                        if (PathGuard.TryRootedPath(gameRoot, job.Path, out string full, out string? _))
                        {
                            FileInfo fi = new FileInfo(full);
                            lock (stateLock) state.Put(job.Path, job.Sha256, fi.Length, fi.LastWriteTimeUtc.Ticks);
                        }

                        if (got.Resumed) sink?.Status("resumed " + job.Path + " where the last attempt stopped");
                        if (got.Attempts > 1) sink?.Status(job.Path + " took " + got.Attempts + " attempts");
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancelled either while queueing for a slot or mid-download. Recorded like any
                        // other failure, so the files that DID arrive keep their state and the patch
                        // number stays where it was.
                        lock (r) { r.Failed++; r.Errors.Add(job.Path + ": cancelled"); }
                    }
                    finally
                    {
                        if (holdingASlot) slots.Release();
                    }
                }, CancellationToken.None));
            }

            await Task.WhenAll(running).ConfigureAwait(false);
            slots.Dispose();

            lock (stateLock)
                foreach (KeyValuePair<string, LocalEntry> kv in plan.Verified)
                    state.Files[kv.Key] = kv.Value;

            if (r.Failed > 0)
            {
                // Whatever arrived is true on disk, so its state is kept - but the patch number does not
                // move, so the next launch re-plans and the missing files are fetched again.
                SaveState(state, gameRoot, r);
                r.Errors.Add(r.Failed + " file(s) could not be fetched. This install is still on patch "
                             + state.AppliedBuild + ", and nothing was half-applied.");
                return r;
            }

            DeleteOrphans(plan, gameRoot, state, stateLock, r, sink);

            if (manifest.Login != null) WriteLoginCfg(manifest, gameRoot, r, sink);
            if (manifest.CfgTemplate != null)
                await WriteLiveCfg(manifest, gameRoot, transport, r, sink, ct).ConfigureAwait(false);

            SaveState(state, gameRoot, r);

            if (r.Errors.Count > 0) return r;

            state.AppliedBuild = manifest.Build;
            state.Channel = manifest.Channel;
            SaveState(state, gameRoot, r);

            // Writing the two cfg files IS applying a patch. The initial patch has no files in it at all, so
            // counting only bytes moved here called that install a no-op, and the number it recorded was the
            // only thing that would stop the next launch from trying again.
            r.Applied = r.Downloaded > 0 || r.Deleted > 0 || r.CfgFiles.Count > 0;
            if (!r.Applied) r.Notes.Add("already current at patch " + manifest.Build);
            return r;
        }

        /// <summary>
        /// IProgress<T> built on Progress<T> posts to the synchronization context captured at
        /// construction - inside Task.Run that is no context at all, so it would be pure overhead here.
        /// The UI's sink does its own marshalling, so this one just calls through.
        /// </summary>
        private sealed class DirectProgress : IProgress<long>
        {
            private readonly Action<long> _onBytes;
            public DirectProgress(Action<long> onBytes) { _onBytes = onBytes; }
            public void Report(long value) => _onBytes(value);
        }

        private static bool PreflightDiskSpace(PatchPlan plan, string gameRoot, ApplyReport r)
        {
            // Part files sit next to their targets, so the peak is every byte to fetch plus one more
            // copy of the largest single file (it is being replaced while its part still exists), plus
            // slack so the drive is not left at zero, which is its own kind of failure.
            long largest = 0;
            foreach (PlanItem i in plan.Downloads) if (i.Size > largest) largest = i.Size;
            long required = plan.TotalBytes + largest + (32L * 1024 * 1024);

            try
            {
                string root = Path.GetFullPath(gameRoot);
                string? rootPath = Path.GetPathRoot(root);
                DriveInfo drive = new DriveInfo(string.IsNullOrEmpty(rootPath) ? root : rootPath!);

                if (!drive.IsReady)
                {
                    r.Errors.Add("the drive holding " + root + " is not ready.");
                    return false;
                }

                long free = drive.AvailableFreeSpace;
                if (free < required)
                {
                    r.Errors.Add("not enough free space on " + (string.IsNullOrEmpty(rootPath) ? root : rootPath)
                                 + ": this patch needs about " + SizeText(required) + " and the drive has "
                                 + SizeText(free) + ".");
                    r.Errors.Add("Nothing was downloaded.");
                    return false;
                }
            }
            catch (Exception ex)
            {
                // Not fatal. A failed QUERY is not the same as a full drive; the downloads themselves
                // will report a real disk-full error if the space is genuinely not there. Refusing to
                // start here would strand a player on a network share or an unusual drive.
                r.Notes.Add("could not check free disk space (" + ex.Message + "); continuing");
            }

            return true;
        }

        private static void DeleteOrphans(PatchPlan plan, string gameRoot, LocalState state, object stateLock,
                                          ApplyReport r, IApplySink? sink)
        {
            ContentFilter protection = ContentFilter.CreateDefault();

            foreach (string path in plan.DeleteCandidates)
            {
                if (!PathGuard.TryRootedPath(gameRoot, path, out string full, out string? err))
                {
                    r.Errors.Add("refusing to delete '" + path + "': " + (err ?? "outside the game folder"));
                    continue;
                }

                // The planner already keeps protected paths out of DeleteCandidates. Checked again here,
                // at the one call that removes a file from someone's machine.
                if (protection.IsProtected(path))
                {
                    r.Notes.Add("kept '" + path + "': it is the player's own file and was never ours to delete");
                    continue;
                }

                try
                {
                    if (File.Exists(full))
                    {
                        File.Delete(full);
                        sink?.Status("removed " + path);
                    }
                    lock (stateLock) state.Remove(path);
                    r.Deleted++;
                }
                catch (Exception ex)
                {
                    r.Errors.Add("could not remove '" + path + "': " + ex.Message);
                }
            }
        }

        private static void WriteLoginCfg(GameManifest manifest, string gameRoot, ApplyReport r, IApplySink? sink)
        {
            try
            {
                string path = Path.Combine(gameRoot, LoginCfgName);
                string text = CfgRenderer.RenderLoginCfg(manifest.Login!.Host, manifest.Login!.Port);

                if (File.Exists(path) && File.ReadAllText(path) == text)
                {
                    r.Notes.Add(LoginCfgName + " already points at " + manifest.Login.Host + ":" + manifest.Login.Port);
                    return;
                }

                File.WriteAllText(path, text, new UTF8Encoding(false));
                r.CfgFiles.Add(LoginCfgName);
                sink?.Status("wrote " + LoginCfgName + " -> " + manifest.Login.Host + ":" + manifest.Login.Port);
            }
            catch (Exception ex)
            {
                r.Errors.Add("could not write " + LoginCfgName + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Regenerates the mount block. An install that already has a swgemu_live.cfg is MERGED, never
        /// replaced: only [SharedFile] is ours, and every other section - including anything the player
        /// or a staff tool added by hand - is copied through byte for byte, with that file's own line
        /// endings. A merge this program cannot explain (no [SharedFile] header, or two of them) leaves
        /// the file exactly as it was rather than guessing.
        /// </summary>
        private static async Task WriteLiveCfg(GameManifest manifest, string gameRoot, ITransport transport,
                                               ApplyReport r, IApplySink? sink, CancellationToken ct)
        {
            string path = Path.Combine(gameRoot, LiveCfgName);

            string template;
            try
            {
                string? text = await ManifestFeed.FetchVerifiedTextAsync(
                    transport, manifest.CfgTemplate!.Url, manifest.CfgTemplate.Sha256, 4 * 1024 * 1024, ct)
                    .ConfigureAwait(false);

                template = text ?? throw new InvalidDataException("the cfg template came back empty");
            }
            catch (Exception ex)
            {
                r.Errors.Add("could not fetch the cfg template: " + ex.Message);
                return;
            }

            string rendered;
            try { rendered = CfgRenderer.RenderLiveCfg(template, manifest.Files); }
            catch (CfgRenderException ex)
            {
                r.Errors.Add("the cfg template and the file list disagree: " + ex.Message);
                return;
            }

            try
            {
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, rendered, new UTF8Encoding(false));
                    r.CfgFiles.Add(LiveCfgName);
                    sink?.Status("wrote " + LiveCfgName + " for a new install");
                    r.Notes.Add(LiveCfgName + " did not exist, so it was written from the patch template");
                    return;
                }

                CfgMergeResult merge = CfgRenderer.MergeSharedFileSection(File.ReadAllText(path), rendered);

                if (merge.Problem != null)
                {
                    r.Errors.Add(LiveCfgName + " was left exactly as it is: " + merge.Problem);
                    return;
                }

                if (!merge.Changed)
                {
                    r.Notes.Add(LiveCfgName + " already lists exactly these " + merge.MountLinesWritten
                                + " mounts; left alone");
                    return;
                }

                string backup = path + ".before-patch";
                File.Copy(path, backup, true);
                File.WriteAllText(path, merge.Text, new UTF8Encoding(false));
                r.CfgFiles.Add(LiveCfgName);

                sink?.Status("updated " + LiveCfgName + ": " + merge.MountLinesWritten + " mount line(s) written in"
                             + " place of " + merge.MountLinesReplaced);
                r.Notes.Add(merge.SectionsPreserved + " other section(s) of " + LiveCfgName
                            + " copied through untouched; the previous file is kept as " + Path.GetFileName(backup));
            }
            catch (Exception ex)
            {
                r.Errors.Add("could not write " + LiveCfgName + ": " + ex.Message);
            }
        }

        private static void SaveState(LocalState state, string gameRoot, ApplyReport r)
        {
            try { state.Save(StatePath(gameRoot)); }
            catch (Exception ex) { r.Errors.Add("could not write " + StateFileName + ": " + ex.Message); }
        }

        public static string SizeText(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.0") + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0.0") + " MB";
            if (bytes >= 1L << 10) return (bytes / (double)(1L << 10)).ToString("0.0") + " KB";
            return bytes + " B";
        }
    }
}
