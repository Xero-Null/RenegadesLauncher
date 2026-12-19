using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renegades.Update;

namespace Renegades.SelfUpdater
{
    /// <summary>
    /// The updater. It takes a folder of already-downloaded, already-extracted release files and puts
    /// them onto a running install - including, when the package says so, the files this very program is
    /// running from.
    ///
    /// It has no network code at all, on purpose. Fetching is a separable problem with its own failure
    /// modes (a cut download, a proxy, a rate limit); swapping is the dangerous one, and it is the part
    /// that has to be right. Keeping them apart means the dangerous half can be run by hand against a
    /// real game folder and read in a log, with nothing else in the room to go wrong. Step 4 bolts the
    /// download onto the front of it.
    ///
    /// It is a console program rather than a window for the same reason: a player who is told an update
    /// failed can paste what it printed.
    /// </summary>
    internal static class Program
    {
        // Named here as they are used throughout this file, defined in UpdaterExit so the launcher reads the
        // same contract rather than a copy of it.
        private const int ExitOk = UpdaterExit.Ok;
        private const int ExitFailed = UpdaterExit.Failed;
        private const int ExitUsage = UpdaterExit.Usage;
        private const int ExitUpdateAvailable = UpdaterExit.UpdateAvailable;

        // A check and a download need no lock, and must not take one. The launcher holds this install's
        // lock for as long as it is open, and in the handoff design the launcher starts the updater to
        // ASK whether there is an update - an updater that refused the question because the launcher was
        // running would be a self-update that can never start. Only the swap needs the folder to itself,
        // and only the swap takes the lock. Downloads go into update\download and extraction into
        // update\staged.incoming, neither of which the patch engine or a running launcher ever reads.

        private static int Main(string[] args)
        {
            Options? opt = Options.Parse(args, out string? usageError);
            if (opt == null)
            {
                Console.Error.WriteLine(usageError);
                PrintUsage();
                return ExitUsage;
            }

            string? selfPath = InstalledVersion.OwnExecutablePath();
            string install;
            try
            {
                install = Path.GetFullPath(
                    !string.IsNullOrWhiteSpace(opt.Install)
                        ? opt.Install!
                        : (selfPath != null ? Path.GetDirectoryName(selfPath)! : Directory.GetCurrentDirectory()));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("the install folder could not be worked out: " + ex.Message);
                return ExitUsage;
            }

            Console.WriteLine("Renegades updater " + InstalledVersion.ReadSelf().Describe()
                              + "   install: " + install);

            if (!Directory.Exists(install))
            {
                Console.Error.WriteLine("there is no such folder: " + install);
                return ExitUsage;
            }

            string staged = Path.GetFullPath(
                !string.IsNullOrWhiteSpace(opt.Staged)
                    ? opt.Staged!
                    : PackageLayout.ScaffoldPath(install, PackageLayout.StagedSubfolder));

            // ------------------------------------------------------------------------------------ no lock
            if (opt.CheckRemote)
                return RunLockedFree(() => CheckRemoteAsync(install, opt));

            // A double-click arrives with no arguments at all, and there it means the full update:
            // check, download, install, relaunch - the same thing --update asks for, which stays
            // accepted. Any argument at all means the run is being steered by hand, and every
            // switch keeps the meaning it has always had.
            bool playerDefault = args.Length == 0;
            bool updateMode = opt.Update || playerDefault;

            if (opt.Fetch || updateMode)
            {
                int fetched = RunLockedFree(() => FetchAndStageAsync(install, opt));
                if (fetched != ExitOk) return fetched;
                if (!updateMode) return ExitOk;    // --fetch on its own: staged, done

                // The double-clicked updater on an install that is already current, with nothing
                // staged from an earlier attempt, has nothing to install. Say so and end cleanly
                // instead of letting the install phase call it an error. An explicit --update
                // keeps its old behaviour here.
                if (playerDefault && !Directory.Exists(staged))
                {
                    Console.WriteLine("nothing to do - nothing was changed.");
                    return ExitOk;
                }
            }

            // -------------------------------------------------------------------------------------- locked
            // The lock is the same one the launcher holds, so a swap cannot happen underneath a patch
            // apply. A short wait rather than an instant refusal: when this updater was started by
            // another copy of itself, the one that spawned it is on its way out at this exact moment.
            int waitMs = opt.Finish ? 8000 : 3000;
            InstallLockHandle? lockHandle = AcquireLock(install, waitMs);
            if (lockHandle == null)
            {
                Console.Error.WriteLine("the launcher (or another updater) is using this folder. "
                                        + "Close it and try again - it will not patch and update at the same time.");
                return ExitFailed;
            }

            try
            {
                if (opt.Finish)
                    return Finish(install, staged, opt);

                return Install(install, staged, opt, ref lockHandle);
            }
            catch (Exception ex)
            {
                // Reaching here means something failed that this program has no specific answer for. The
                // install may be partway through a plan; say so, and say plainly that the plan it printed
                // above is the list of what it was doing.
                Console.Error.WriteLine("stopped unexpectedly: " + ex.Message);
                Console.Error.WriteLine("The install may be partway through the plan printed above. Running this "
                                        + "program again picks up where it stopped.");
                return ExitFailed;
            }
            finally
            {
                lockHandle?.Dispose();
            }
        }

        /// <summary>
        /// Runs a network phase from a synchronous Main. The wait is deliberate: this process has nothing
        /// else to do while the download is going, and an async Main would drag the whole file into Task
        /// plumbing for no benefit a console updater needs.
        /// </summary>
        private static int RunLockedFree(Func<Task<int>> work)
        {
            try
            {
                return work().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("stopped.");
                return ExitFailed;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("stopped: " + ex.Message);
                Console.Error.WriteLine("Nothing of the install was changed. A download that fails leaves the "
                                        + "game folder exactly as it was.");
                return ExitFailed;
            }
        }

        // -------------------------------------------------------------------------------------- check remote

        /// <summary>
        /// Ask GitHub what the newest release is, and say whether it beats what is installed here.
        /// </summary>
        private static async Task<int> CheckRemoteAsync(string install, Options opt)
        {
            ReleaseCheck check = await Feed(opt).CheckLatestAsync(CancellationToken.None).ConfigureAwait(false);

            VersionRead installed = InstalledVersion.Read(Path.Combine(install, PackageLayout.LauncherExe));
            Console.WriteLine("installed: " + installed.Describe());
            Console.WriteLine("newest release: " + check.Describe());

            if (!check.IsKnown)
            {
                Console.Error.WriteLine("could not tell whether an update exists: " + check.Error);
                Console.Error.WriteLine("Nothing was changed. The launcher starts normally after this.");
                return ExitFailed;
            }

            if (!check.HasRelease)
            {
                Console.WriteLine("check: nothing to do. " + (check.NoReleaseReason ?? string.Empty));
                return ExitOk;
            }

            if (!ReleaseVersion.IsNewerThan(check.Version, installed.Version))
            {
                Console.WriteLine("check: up to date - this install is " + installed.Version
                                  + " and the newest release is " + check.Version + ".");
                return ExitOk;
            }

            Console.WriteLine("check: an update is available, " + installed.Version + " -> " + check.Version
                              + " (release " + check.Tag + ").");
            return ExitUpdateAvailable;
        }

        private static ReleaseFeed Feed(Options opt)
        {
            var probe = new HttpRedirectProbe();
            if (string.IsNullOrWhiteSpace(opt.BaseUrl)) return ReleaseFeed.ForCurrentProject(probe);

            // Only a loopback address is accepted, and ReleaseFeed's constructor is what enforces it. The
            // switch exists so the whole path - real sockets, a real redirect, a real zip - can be pointed
            // at a test server. It is not a way to update from somebody else's repository, and an updater
            // that would take that is an updater that can be told to install anything.
            return new ReleaseFeed(probe, opt.BaseUrl!);
        }

        // ------------------------------------------------------------------------------------- fetch

        /// <summary>
        /// Download the newest release and put it in the staging folder, ready for the install phase.
        /// </summary>
        private static async Task<int> FetchAndStageAsync(string install, Options opt)
        {
            if (!InstallAccess.IsWritable(install, out string? whyNot))
            {
                Console.Error.WriteLine(whyNot);
                return ExitFailed;
            }

            ReleaseFeed feed = Feed(opt);
            ReleaseCheck check = await feed.CheckLatestAsync(CancellationToken.None).ConfigureAwait(false);

            VersionRead installed = InstalledVersion.Read(Path.Combine(install, PackageLayout.LauncherExe));
            Console.WriteLine("installed: " + installed.Describe());
            Console.WriteLine("newest release: " + check.Describe());

            if (!check.IsKnown) { Console.Error.WriteLine("could not check for a release: " + check.Error); return ExitFailed; }
            if (!check.HasRelease) { Console.WriteLine("nothing to fetch: " + check.NoReleaseReason); return ExitOk; }

            if (!ReleaseVersion.IsNewerThan(check.Version, installed.Version) && !opt.Force)
            {
                Console.WriteLine("nothing to fetch: this install is " + installed.Version
                                  + " and the newest release is " + check.Version + ".");
                return ExitOk;
            }

            string asset = string.IsNullOrWhiteSpace(opt.Asset)
                ? ReleaseFeed.ZipAssetName(check.Tag!)
                : opt.Asset!;
            string shaAsset = asset + ".sha256";

            if (!ReleaseFeed.IsSafeAssetName(asset))
            {
                Console.Error.WriteLine("\"" + asset + "\" is not a name this updater will download.");
                return ExitUsage;
            }

            Console.WriteLine("fetching " + asset + " from " + feed.OwnerName + "/" + feed.RepoName + " (" + check.Tag + ")");

            string download = PackageLayout.ScaffoldPath(install, PackageLayout.DownloadSubfolder);
            var progress = new Progress<long>(done => Console.WriteLine("   ... " + ReleaseDownloader.HumanBytes(done)));

            var downloader = new ReleaseDownloader(new HttpTransport());
            FetchBundle bundle = await downloader.FetchAsync(feed, check.Tag!, asset, shaAsset, download, progress,
                                                             CancellationToken.None).ConfigureAwait(false);
            foreach (string note in bundle.Notes) Console.WriteLine("  note    " + note);

            if (!bundle.Ok)
            {
                Console.Error.WriteLine("the download failed: " + bundle.Error);
                // Whether a part file is sitting in the download folder changes what happens next, so this says
                // which of the two it found instead of assuming. A dropped link leaves a resume point; a bad
                // checksum deliberately destroys one, and telling the player it is there sends them hunting for
                // a download that was thrown away on purpose.
                Console.Error.WriteLine(File.Exists(Path.Combine(download, asset) + ".part")
                    ? "Nothing was installed. A partial download is kept and resumed on the next attempt."
                    : "Nothing was installed, and no partial download was kept.");
                return ExitFailed;
            }

            if (bundle.AlreadyDownloaded)
                Console.WriteLine("already downloaded and verified: " + asset);
            else
                Console.WriteLine("downloaded and verified: " + asset + ", " + ReleaseDownloader.HumanBytes(bundle.BytesTransferred)
                                  + (bundle.Attempts > 1 ? " in " + bundle.Attempts + " attempts" : string.Empty)
                                  + (bundle.Resumed ? " (resumed)" : string.Empty));

            // Extract aside, then rename into place. Whatever happens to this process, the folder the
            // installer reads is either a whole package or the package that was there before.
            string incoming = PackageLayout.ScaffoldPath(install, PackageLayout.StagedIncomingSubfolder);
            PackageArchive.ClearScaffold(install, PackageLayout.StagedIncomingSubfolder);

            ExtractReport extracted = PackageArchive.Extract(bundle.ZipPath!, incoming);
            foreach (string w in extracted.Warnings) Console.WriteLine("  note    " + w);
            if (!extracted.IsValid)
            {
                Console.Error.WriteLine("the downloaded package was rejected; nothing was staged:");
                foreach (string e in extracted.Errors) Console.Error.WriteLine("  - " + e);
                PackageArchive.ClearScaffold(install, PackageLayout.StagedIncomingSubfolder);
                return ExitFailed;
            }

            PackageArchive.PromoteIncoming(install);
            PackageArchive.WriteStagingMarker(install, check.Tag);

            Console.WriteLine("staged: " + extracted.FilesWritten + " files, "
                              + ReleaseDownloader.HumanBytes(extracted.TotalBytes) + " in "
                              + PackageLayout.ScaffoldPath(install, PackageLayout.StagedSubfolder));
            return ExitOk;
        }

        // ---------------------------------------------------------------------------------------- finish

        /// <summary>
        /// Tidy up after a swap that had to replace this program while it was running, and restart the
        /// launcher. Started as a fresh process by the one that did the swapping, so the files it is
        /// deleting are ones some other process used to have open and no longer does.
        /// </summary>
        private static int Finish(string install, string staged, Options opt)
        {
            var runner = new SwapRunner(install, staged, Console.Out);
            runner.RecoverInterruptedSwap();
            runner.CleanBackups();

            if (opt.Relaunch) RelaunchLauncher(install);
            else Console.WriteLine("  note    the launcher was not restarted, as requested.");

            VersionRead now = InstalledVersion.Read(Path.Combine(install, PackageLayout.LauncherExe));
            Console.WriteLine("this install is now launcher " + now.Describe()
                              + "   updater " + InstalledVersion.Read(Path.Combine(install, PackageLayout.UpdaterExe)).Describe());
            return ExitOk;
        }

        // -------------------------------------------------------------------------------------- install

        private static int Install(string install, string staged, Options opt, ref InstallLockHandle? lockHandle)
        {
            if (!InstallAccess.IsWritable(install, out string? whyNot))
            {
                Console.Error.WriteLine(whyNot);
                return ExitFailed;
            }

            if (!Directory.Exists(staged))
            {
                Console.Error.WriteLine("nothing is staged in " + staged + ". Extract the release files there first, "
                                        + "or point me at the folder with --staged.");
                return ExitFailed;
            }

            // Names relative to the staging folder, exactly as the archive stored them, because the
            // validator's checks (a wrapper folder, an absolute path, a '..') are about the archive.
            var entries = new List<string>();
            foreach (string f in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
            {
                string rel = f.Length > staged.Length + 1 ? f.Substring(staged.Length + 1) : Path.GetFileName(f);
                entries.Add(rel.Replace('/', '\\'));
            }

            bool carriesUpdater = entries.Exists(e => string.Equals(PackageLayout.Normalize(e),
                PackageLayout.UpdaterExe, StringComparison.OrdinalIgnoreCase));

            Console.WriteLine("staged in " + staged + ": " + entries.Count + " files"
                              + (carriesUpdater ? ", updater included" : ", no updater in this package"));
            if (!carriesUpdater)
                Console.WriteLine("  note    the updater in this folder will be left exactly as it is.");

            PackageReport report = PackageValidator.Validate(entries, requireUpdater: carriesUpdater);
            foreach (string w in report.Warnings) Console.WriteLine("  note    " + w);
            if (!report.IsValid)
            {
                Console.Error.WriteLine("the staged files are not a launcher package; nothing was changed:");
                foreach (string e in report.Errors) Console.Error.WriteLine("  - " + e);
                return ExitFailed;
            }

            var probe = new RealInstall(install);
            SwapPlan plan = SwapPlanner.Plan(entries, probe);
            if (!plan.IsValid)
            {
                Console.Error.WriteLine("the update could not be planned; nothing was changed:");
                foreach (string e in plan.Errors) Console.Error.WriteLine("  - " + e);
                return ExitFailed;
            }

            // The version gate. A package that is not newer than what is installed is refused by default,
            // because getting one is the surest way for an update to undo itself: the launcher offers the
            // same release forever, and the player watches an updater run every time they start the game.
            // --force is the escape hatch for a reinstall, which is a real thing to want.
            VersionRead stagedVersion = InstalledVersion.Read(Path.Combine(staged, PackageLayout.LauncherExe));
            VersionRead installedVersion = InstalledVersion.Read(Path.Combine(install, PackageLayout.LauncherExe));
            Console.WriteLine("installed: " + installedVersion.Describe() + "    staged: " + stagedVersion.Describe());

            if (stagedVersion.IsKnown && installedVersion.IsKnown)
            {
                if (stagedVersion.Version == installedVersion.Version && !opt.Force)
                {
                    Console.WriteLine("already this version - nothing to do.");
                    var tidy = new SwapRunner(install, staged, Console.Out);
                    tidy.RecoverInterruptedSwap();
                    tidy.CleanBackups();
                    return ExitOk;
                }
                if (stagedVersion.Version < installedVersion.Version && !opt.Force)
                {
                    Console.Error.WriteLine("the staged package is " + stagedVersion.Version + " and this install is "
                                            + installedVersion.Version + ". An older package over a newer install is "
                                            + "refused. Pass --force if you mean to put this version back on purpose.");
                    return ExitFailed;
                }
            }

            Console.WriteLine("plan (" + plan.Entries.Count + " operations):");
            foreach (SwapEntry e in plan.Entries)
            {
                string note = e.Mode == SwapMode.RenameThenCopy ? "   (in use: will be renamed aside)"
                            : e.Mode == SwapMode.RetireOld ? "   (no longer shipped)"
                            : e.Mode == SwapMode.CopyNew ? "   (new)"
                            : string.Empty;
                Console.WriteLine("  " + e.Mode.ToString().PadRight(15) + e.RelativePath + note);
            }

            if (opt.CheckOnly)
            {
                Console.WriteLine("--check-only: the plan was printed and nothing was written.");
                return ExitOk;
            }

            var runner = new SwapRunner(install, staged, Console.Out);
            runner.RecoverInterruptedSwap();
            runner.Run(plan);

            // Verification, and it deliberately does NOT read the version back.
            //
            // The first run of this test caught that: the updater renamed its own exe aside, moved the new
            // 1.0.2 copy into place, and then reported "RenegadesSelfUpdater.exe says 1.0.1, the package
            // was 1.0.2 - the swap did not finish". The swap HAD finished; FileVersionInfo was serving this
            // process the answer it had cached for that path before the swap. A check that can contradict
            // the disk is worse than no check, because it gets ignored eventually.
            //
            // So what is proven is that every file the plan wrote is now byte-identical to the file staged
            // for it. That is both immune to the cache and a stronger claim than a matching version stamp.
            bool failed = runner.Failures.Count > 0;
            int expected = 0, matched = 0;
            foreach (SwapEntry e in plan.Entries)
            {
                if (e.Mode == SwapMode.RetireOld) continue;
                expected++;

                if (Hashing.FilesMatch(runner.StagedFile(e.RelativePath), runner.Absolute(e.RelativePath)))
                    matched++;
                else
                {
                    Console.Error.WriteLine("  MISMATCH " + e.RelativePath + " on disk is not the file that was staged.");
                    failed = true;
                }
            }
            Console.WriteLine("verified: " + matched + " of " + expected
                              + " installed files are byte-identical to the staged package");
            if (stagedVersion.IsKnown)
                Console.WriteLine("   this install is now " + stagedVersion.Version
                                  + ". The launcher prints its own version on its 'this install:' line when it starts.");

            Console.WriteLine("done: " + runner.Applied + " written, " + runner.RenamedAside + " renamed aside, "
                              + runner.Retired + " retired, " + runner.Recovered + " recovered"
                              + (runner.Failures.Count > 0 ? ", " + runner.Failures.Count + " failed" : ""));
            foreach (string f in runner.Failures) Console.Error.WriteLine("  - " + f);

            // A staged package that outlives its own install is a trap. The next run of this program with no
            // arguments reads update\staged again, and a package that is now the SAME version reports
            // "nothing to do" or, after a later manual install, "this is older - refused". Both are confusing,
            // and neither is what the player meant. Only cleared on a clean apply, and only when the staged
            // folder is the one this program created: a folder a person pointed at with --staged is theirs.
            bool stagedIsOurs = string.Equals(staged,
                PackageLayout.ScaffoldPath(install, PackageLayout.StagedSubfolder), StringComparison.OrdinalIgnoreCase);
            if (!failed && stagedIsOurs)
            {
                PackageArchive.ClearScaffold(install, PackageLayout.StagedSubfolder);
                PackageArchive.ClearScaffold(install, PackageLayout.DownloadSubfolder);
                Console.WriteLine("   clean   the staged package and the downloaded archive were removed.");
            }

            // If this program replaced its own exe, or the dll it is running from, it cannot finish the
            // job: the files it wants to delete are the ones it has loaded, and the cleanup and the
            // relaunch have to happen in the NEW process. Hand off, and exit immediately.
            if (SelfWasSwapped(plan))
            {
                string newUpdater = Path.Combine(install, PackageLayout.UpdaterExe);
                if (!File.Exists(newUpdater))
                {
                    Console.Error.WriteLine("the updater was replaced but " + newUpdater + " is not there. "
                                            + "Start it by hand to finish the cleanup.");
                    return ExitFailed;
                }

                Console.WriteLine("the updater replaced itself; the new copy will finish the cleanup.");

                // Released before the new process starts, not merely on exit: the child asks for the same
                // mutex, and a lock still held by a live parent is a refusal it would report as an error.
                lockHandle?.Dispose();
                lockHandle = null;

                if (!SpawnFinish(newUpdater, install, opt.Relaunch)) return ExitFailed;
                return failed ? ExitFailed : ExitOk;
            }

            runner.CleanBackups();
            if (opt.Relaunch) RelaunchLauncher(install);
            else Console.WriteLine("  note    the launcher was not restarted, as requested.");

            return failed ? ExitFailed : ExitOk;
        }

        /// <summary>
        /// True when the plan renamed out of the way a file this process is running from - its own exe, or
        /// the dll it got its swap logic out of. Only that case needs a second process: everything else this
        /// program can finish itself.
        /// </summary>
        private static bool SelfWasSwapped(SwapPlan plan)
        {
            foreach (SwapEntry e in plan.Entries)
            {
                if (e.Mode != SwapMode.RenameThenCopy) continue;

                string p = e.RelativePath.ToLowerInvariant();
                if (p == PackageLayout.UpdaterExe.ToLowerInvariant()) return true;
                foreach (string rootDll in PackageLayout.UpdaterRootDlls)
                    if (p == rootDll.ToLowerInvariant()) return true;
            }
            return false;
        }

        private static bool SpawnFinish(string updaterPath, string install, bool relaunch)
        {
            try
            {
                var si = new ProcessStartInfo
                {
                    FileName = updaterPath,
                    Arguments = "--install \"" + install + "\" --finish" + (relaunch ? string.Empty : " --no-relaunch"),
                    WorkingDirectory = install,
                    UseShellExecute = false,
                };
                Process.Start(si);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("could not start the new updater to finish the job: " + ex.Message);
                Console.Error.WriteLine("Run " + PackageLayout.UpdaterExe + " once more to clean up, then start the launcher.");
                return false;
            }
        }

        private static void RelaunchLauncher(string install)
        {
            string? playing = GameProcess.Running();
            if (playing != null)
            {
                Console.WriteLine("  note    " + playing + " is running, so the launcher was not restarted. "
                                  + "Start it when you have finished playing.");
                return;
            }

            string exe = Path.Combine(install, PackageLayout.LauncherExe);
            if (!File.Exists(exe))
            {
                Console.WriteLine("  note    no " + PackageLayout.LauncherExe + " here, so there is nothing to restart.");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = install, UseShellExecute = true });
                Console.WriteLine("   start   " + PackageLayout.LauncherExe);
            }
            catch (Exception ex)
            {
                Console.WriteLine("  note    it could not restart the launcher (" + ex.Message + "). Start it yourself.");
            }
        }

        private static InstallLockHandle? AcquireLock(string install, int waitMs)
        {
            int spent = 0;
            while (true)
            {
                InstallLockHandle? h = InstallLockHandle.TryAcquire(install, out string? error);
                if (h != null)
                {
                    if (error != null) Console.WriteLine("  note    " + error);
                    return h;
                }
                if (spent >= waitMs) return null;
                Thread.Sleep(250);
                spent += 250;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine();
            Console.WriteLine("usage: " + PackageLayout.UpdaterExe + "   no arguments at all: the full update,");
            Console.WriteLine("       the same as --update. This is what a double-click runs.");
            Console.WriteLine("       " + PackageLayout.UpdaterExe + " [--install <folder>] [--staged <folder>] [--check-only] [--force] [--no-relaunch] [--finish]");
            Console.WriteLine("       " + PackageLayout.UpdaterExe + " --check-remote | --fetch | --update [--asset <name>] [--base-url <loopback url>]");
            Console.WriteLine();
            Console.WriteLine("  --install      the game folder to update. Default: the folder this program is in.");
            Console.WriteLine("  --staged       the folder holding the extracted release files. Default: <install>\\update\\staged");
            Console.WriteLine("  --check-only   print what would be done, write nothing.");
            Console.WriteLine("  --force        apply a package even if it is the same version or older.");
            Console.WriteLine("  --no-relaunch  do not start the launcher afterwards.");
            Console.WriteLine("  --finish       cleanup and relaunch only, after an update that replaced this program.");
            Console.WriteLine();
            Console.WriteLine("  --check-remote ask GitHub for the newest release and say whether it is newer.");
            Console.WriteLine("                 exit 0 up to date, 3 an update is available, 1 could not tell.");
            Console.WriteLine("  --fetch        download the newest release and stage it, without installing.");
            Console.WriteLine("  --update       fetch, then install. The same as running with no arguments.");
            Console.WriteLine("  --asset        fetch an asset name other than the release's own zip.");
            Console.WriteLine("  --base-url     point the release check at a test server. Loopback only.");
        }
    }

    /// <summary>Command line, parsed once, with unknown switches refused rather than ignored.</summary>
    internal sealed class Options
    {
        public string? Install { get; private set; }
        public string? Staged { get; private set; }
        public bool CheckOnly { get; private set; }
        public bool Finish { get; private set; }
        public bool Force { get; private set; }
        public bool Relaunch { get; private set; } = true;

        public bool CheckRemote { get; private set; }
        public bool Fetch { get; private set; }
        public bool Update { get; private set; }
        public string? Asset { get; private set; }
        public string? BaseUrl { get; private set; }

        public static Options? Parse(string[] args, out string? error)
        {
            error = null;
            var o = new Options();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                switch (a)
                {
                    case "--install":
                    case "--staged":
                    case "--asset":
                    case "--base-url":
                        if (i + 1 >= args.Length) { error = a + " needs a value after it"; return null; }
                        string value = args[++i];
                        if (string.IsNullOrWhiteSpace(value)) { error = a + " needs a value after it"; return null; }
                        if (a == "--install") o.Install = value;
                        else if (a == "--staged") o.Staged = value;
                        else if (a == "--asset") o.Asset = value;
                        else o.BaseUrl = value;
                        break;

                    case "--check-remote": o.CheckRemote = true; break;
                    case "--fetch": o.Fetch = true; break;
                    case "--update": o.Update = true; break;

                    case "--check-only": o.CheckOnly = true; break;
                    case "--finish": o.Finish = true; break;
                    case "--force": o.Force = true; break;
                    case "--no-relaunch": o.Relaunch = false; break;
                    case "--help":
                    case "-h": error = string.Empty; return null;

                    default:
                        error = "I don't understand the argument " + args[i];
                        return null;
                }
            }
            return o;
        }
    }
}
