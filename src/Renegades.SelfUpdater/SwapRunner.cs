using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Renegades.Update;

namespace Renegades.SelfUpdater
{
    /// <summary>
    /// Carries out a <see cref="SwapPlan"/> against a real install folder.
    ///
    /// Everything here is built around one Windows fact: a file that a running process has loaded as an
    /// image cannot be written or deleted, but it CAN be renamed. So no file is ever overwritten in
    /// place if it might be locked, and no file is ever deleted while something might be using it. The
    /// sequence for a locked file is always the same three moves - put the new bytes down under a
    /// different name, rename the old name out of the way, rename the new name into place - and each
    /// step leaves the install in a state a later run can recognise and finish.
    ///
    /// The runner deliberately owns no policy. Which files to touch, and which of the two commit styles
    /// each one needs, was decided already by the planner; this class cannot add a file to the list, and
    /// the plan it was given is the plan it performs.
    /// </summary>
    internal sealed class SwapRunner
    {
        private readonly string _install;
        private readonly string _staged;
        private readonly TextWriter _log;

        public List<string> Failures { get; } = new List<string>();
        public int Applied { get; private set; }
        public int RenamedAside { get; private set; }
        public int Retired { get; private set; }
        public int Recovered { get; private set; }

        public SwapRunner(string install, string staged, TextWriter log)
        {
            _install = install;
            _staged = staged;
            _log = log;
        }

        public string Absolute(string relative) => Path.Combine(_install, PackageLayout.Normalize(relative));

        public string StagedFile(string relative) => Path.Combine(_staged, PackageLayout.Normalize(relative));

        // -------------------------------------------------------------------------------------------- run

        public void Run(SwapPlan plan)
        {
            // Additions and replacements first, the rename dance second, retirements last. If the process
            // dies partway, the order decides what a player is left with, and the least damaging thing to
            // be left with is new files present and old files still in place - never the reverse.
            foreach (SwapEntry e in InOrder(plan, SwapMode.CopyNew)) Apply(e);
            foreach (SwapEntry e in InOrder(plan, SwapMode.ReplaceInPlace)) Apply(e);
            foreach (SwapEntry e in InOrder(plan, SwapMode.RenameThenCopy)) Apply(e);
            foreach (SwapEntry e in InOrder(plan, SwapMode.RetireOld)) Apply(e);
        }

        private static IEnumerable<SwapEntry> InOrder(SwapPlan plan, SwapMode mode)
        {
            foreach (SwapEntry e in plan.Entries)
                if (e.Mode == mode) yield return e;
        }

        private void Apply(SwapEntry entry)
        {
            string target = Absolute(entry.RelativePath);
            string source = StagedFile(entry.RelativePath);

            if (!File.Exists(source))
            {
                // The package was validated from a file listing and the listing is what is planned. If a
                // file named in that listing is gone now, the staged folder changed underneath us - stop
                // rather than copy a partial file or skip one silently.
                Failures.Add(entry.RelativePath + ": the staged file is missing (" + source + ")");
                return;
            }

            string temp = target + ".new";
            try
            {
                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);

                TryDelete(temp);
                File.Copy(source, temp, overwrite: true);

                switch (entry.Mode)
                {
                    case SwapMode.CopyNew: CommitCopyNew(target, temp); break;
                    case SwapMode.ReplaceInPlace: CommitReplace(target, temp); break;
                    case SwapMode.RenameThenCopy: CommitRenameThenCopy(target, temp, entry); break;
                    case SwapMode.RetireOld: CommitRetire(target, entry); break;
                }
            }
            catch (Exception ex)
            {
                TryDelete(temp);
                Failures.Add(entry.RelativePath + ": " + ex.Message);
                _log.WriteLine("  FAILED  " + entry.RelativePath + " - " + ex.Message);
            }
        }

        /// <summary>Nothing was there. Move the new file in; if something appeared meanwhile, replace it.</summary>
        private void CommitCopyNew(string target, string temp)
        {
            try
            {
                File.Move(temp, target);
                Applied++;
                _log.WriteLine("   added  " + Short(target));
            }
            catch (IOException)
            {
                // The file showed up between planning and applying - another program, or an earlier
                // attempt that got further than it reported. Treat it as a replacement rather than
                // losing the copy we just staged.
                CommitReplace(target, temp);
            }
        }

        /// <summary>
        /// Not locked, so overwrite it. File.Replace is used instead of Copy because a plain copy leaves
        /// the working file truncated and half-written for as long as the copy takes, and a power cut in
        /// that window is a broken install. Replace swaps a complete file in as one operation.
        ///
        /// If Replace still throws a sharing violation, the lock test was wrong - the file was opened by
        /// something between the check and now. Fall back to the rename dance, which works on a locked
        /// file, rather than failing the whole update over a race.
        /// </summary>
        private void CommitReplace(string target, string temp)
        {
            try
            {
                File.Replace(temp, target, null);
                Applied++;
                _log.WriteLine("   wrote  " + Short(target));
            }
            catch (IOException)
            {
                _log.WriteLine("  note    " + Short(target) + " was locked after all; renaming it aside instead");
                CommitRenameThenCopy(target, temp, new SwapEntry
                {
                    Mode = SwapMode.RenameThenCopy,
                    RelativePath = RelativeOf(target),
                    BackupRelativePath = RelativeOf(target) + ".old",
                });
            }
        }

        /// <summary>
        /// The locked case, and the reason this program exists: put the new file in under a temporary
        /// name, rename the running one out of the way, move the new one up. Nothing is ever deleted, so
        /// the image Windows is still executing from keeps its mapping on the .old name until that
        /// process exits, and the install is complete the moment the last rename lands.
        /// </summary>
        private void CommitRenameThenCopy(string target, string temp, SwapEntry entry)
        {
            string backup = target + ".old";

            // A leftover .old from an attempt that did not finish cleaning up blocks the rename, because
            // File.Move will not overwrite. It is a file nothing is running any more - if something were,
            // this delete would fail, and failing here is the honest answer.
            TryDelete(backup);

            try
            {
                File.Move(target, backup);
                RenamedAside++;
            }
            catch (IOException ex)
            {
                // Even the rename was refused. That is not a normal image lock: it means the folder or
                // the file is held by something that opens with no share-delete either. Leave the old
                // file exactly where it is - an out-of-date launcher is a working launcher.
                TryDelete(temp);
                Failures.Add(entry.RelativePath + ": cannot be renamed out of the way, so it was left alone (" + ex.Message + ")");
                _log.WriteLine("  FAILED  " + Short(target) + " - still in use, left untouched");
                return;
            }

            try
            {
                File.Move(temp, target);
                Applied++;
                _log.WriteLine("   swap  " + Short(target) + "   (previous copy kept as " + Path.GetFileName(backup) + ")");
            }
            catch (Exception ex)
            {
                // The new file would not go where the old one just was. Undo, so the install is running
                // the version it was running before rather than none at all.
                try
                {
                    File.Move(backup, target);
                    _log.WriteLine("  undo    " + Short(target) + " restored to the version that was there");
                }
                catch (Exception undoEx)
                {
                    _log.WriteLine("  undo    could not put " + Short(target) + " back: " + undoEx.Message);
                }
                TryDelete(temp);
                Failures.Add(entry.RelativePath + ": " + ex.Message);
                _log.WriteLine("  FAILED  " + entry.RelativePath + " - " + ex.Message);
            }
        }

        /// <summary>
        /// No longer shipped. Renamed, not deleted: if this run is interrupted after this point, a later
        /// one can still see that a file was taken out, and a mistake here is recoverable up to a reboot
        /// instead of being permanent. Retirement only ever reaches inside RGDLLS, which the planner
        /// already confined it to.
        /// </summary>
        private void CommitRetire(string target, SwapEntry entry)
        {
            string backup = target + ".old";
            try
            {
                TryDelete(backup);
                File.Move(target, backup);
                Retired++;
                _log.WriteLine(" remove  " + Short(target) + "   (kept as " + Path.GetFileName(backup) + ")");
            }
            catch (Exception ex)
            {
                // A dll that will not move is a dll something is using. Leaving it is harmless: the
                // resolver loads by name from the package list, and a stale extra file costs disk, not
                // correctness. Say so, do not fail the update over it.
                _log.WriteLine("  note    " + Short(target) + " could not be removed (in use); left in place");
                Failures.Add(entry.RelativePath + " could not be retired: " + ex.Message);
            }
        }

        private string RelativeOf(string absolute)
            => PackageLayout.Normalize(absolute.Substring(_install.Length).TrimStart('\\'));

        private string Short(string absolute)
        {
            if (absolute.Length <= _install.Length + 1) return Path.GetFileName(absolute);
            return absolute.Substring(_install.Length + 1);
        }

        // ------------------------------------------------------------------------------------- recovery

        /// <summary>
        /// Finish a swap that stopped between staging and committing.
        ///
        /// A stray .new with no file beside it is a swap that staged the new bytes and died before the
        /// last rename: the new file is complete and the old one is already renamed away, so putting it
        /// in place is the finish, not a guess. A stray .new WITH a file beside it is the opposite case -
        /// something was staged and never committed - and the file beside it is the one that has been
        /// running since.
        ///
        /// Only launcher-owned names are touched. An update does not get to decide that some file in a
        /// game folder called foo.new was meant to be foo.
        /// </summary>
        public void RecoverInterruptedSwap()
        {
            foreach (string marker in EnumerateMarkers(".new"))
            {
                string dir = Path.GetDirectoryName(marker) ?? _install;
                string name = Path.GetFileName(marker);
                string finalName = name.Substring(0, name.Length - ".new".Length);
                string finalPath = Path.Combine(dir, finalName);
                string rel = RelativeOf(marker);

                if (!PackageLayout.IsLauncherOwnedPath(RelativeOf(finalPath)))
                {
                    _log.WriteLine("  note    left " + rel + " alone: not a launcher-owned name");
                    continue;
                }

                try
                {
                    if (!File.Exists(finalPath))
                    {
                        File.Move(marker, finalPath);
                        Recovered++;
                        _log.WriteLine(" recover   finished an interrupted swap: " + RelativeOf(finalPath));
                    }
                    else
                    {
                        File.Delete(marker);
                        Recovered++;
                        _log.WriteLine(" recover   discarded an unused copy: " + rel);
                    }
                }
                catch (Exception ex)
                {
                    _log.WriteLine("  note    " + rel + " could not be sorted out: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Remove the .old files a successful swap leaves behind.
        ///
        /// This runs in the NEW updater process, after the old one has exited, which is the whole
        /// point of handing off: a process cannot delete the image it is running from, but the next one
        /// can, because by then nothing has it loaded. Files still locked are reported and left, and
        /// the next run cleans them - they are a rename away from being deletable already.
        /// </summary>
        public void CleanBackups()
        {
            foreach (string old in EnumerateMarkers(".old"))
            {
                string rel = RelativeOf(old);
                if (!PackageLayout.IsOwnBackupPath(rel))
                {
                    // Someone else's .old. A game folder is full of files that are not ours, and an
                    // updater that deletes anything ending in .old is deleting things.
                    _log.WriteLine("  note    left " + rel + " alone: not a file this updater created");
                    continue;
                }
                try
                {
                    File.Delete(old);
                    _log.WriteLine("   clean   removed " + rel);
                }
                catch (Exception)
                {
                    // Something still has it open. In practice that is an antivirus or an indexer
                    // catching the file in the moment after a rename - a loaded game client would not,
                    // because the client does not load these files and the install lock rules out our
                    // own two programs. Not an emergency either way: a .old is dead weight, not a live
                    // file, and the install is already correct.
                    if (!ScheduleDeleteAtBoot(old))
                        _log.WriteLine("  note    " + rel + " is still in use; the next update will remove it");
                }
            }
        }

        /// <summary>
        /// .new and .old names, in the install root and in RGDLLS only. Not a walk of the game tree:
        /// the install folder holds the client's own 2.8 GB, and this is looking for our leftovers.
        /// </summary>
        private IEnumerable<string> EnumerateMarkers(string suffix)
        {
            var found = new List<string>();
            foreach (string dir in NewDirectories(_install, PackageLayout.DependencyFolder))
            {
                try
                {
                    foreach (string f in Directory.GetFiles(dir, "*" + suffix))
                        found.Add(f);
                }
                catch (Exception) { /* a folder that will not list is a folder with no leftovers in it */ }
            }
            return found;
        }

        private static IEnumerable<string> NewDirectories(params string[] paths)
        {
            foreach (string p in paths)
                if (Directory.Exists(p)) yield return p;
        }

        // ---------------------------------------------------------------------------- last-resort move

        /// <summary>
        /// Ask Windows to delete one of our own leftover .old files at the next restart.
        ///
        /// Deliberately narrow, and it is worth being clear about why. MoveFileEx with
        /// MOVEFILE_DELAY_UNTIL_REBOOT could also be used to force the SWAP itself at boot, by
        /// scheduling the running exe out of the way and the new one in. That is not used here, because
        /// the pair of renames would have to survive the next run's recovery pass (which cleans up stray
        /// .new files, and would undo half of the arrangement), and because a player whose launcher
        /// silently changes under them at some future restart they did not ask for has a program they
        /// cannot explain. The swap path already has a way that works immediately - a loaded image can
        /// always be renamed - so the only thing ever deferred to boot is a piece of trash.
        ///
        /// It needs a privilege the launcher does not run with, so on many machines it simply fails. That
        /// is fine and it is reported, never hidden: the fallback for the fallback is leaving a stray
        /// .old, which costs nothing but disk.
        /// </summary>
        private bool ScheduleDeleteAtBoot(string path)
        {
            try
            {
                if (MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT))
                {
                    _log.WriteLine("   clean   " + Short(path) + " will be removed at the next restart");
                    return true;
                }
                _log.WriteLine("  note    Windows declined to schedule " + Short(path) + " for deletion at restart ("
                               + new Win32Exception(Marshal.GetLastWin32Error()).Message + ")");
                return false;
            }
            catch (Exception ex)
            {
                _log.WriteLine("  note    could not ask Windows to finish at restart: " + ex.Message);
                return false;
            }
        }

        private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x00000004;

        // lpNewFileName is nullable on purpose: null plus MOVEFILE_DELAY_UNTIL_REBOOT means "delete this
        // file at boot", which is the only thing this program ever defers.
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, int dwFlags);

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { /* cleanup of our own temp file is always allowed to fail */ }
        }
    }
}
