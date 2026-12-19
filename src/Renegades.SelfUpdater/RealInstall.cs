using System;
using System.Collections.Generic;
using System.IO;
using Renegades.Update;

namespace Renegades.SelfUpdater
{
    /// <summary>
    /// The updater's view of a real install folder: what is there, and what a running program has
    /// its hands on.
    ///
    /// The lock test is the interesting one, and it is deliberately not a guess from a process list.
    /// Asking "is RenegadesLauncher.exe running?" would be wrong in both directions - a player can
    /// have the launcher open in a folder that is not this one, and antivirus or a crashed process can
    /// hold a file open with no launcher anywhere. So the question is asked to the filesystem instead:
    /// try to open the file for writing, and see whether the OS says no. A memory-mapped image is
    /// opened by Windows with share-read and share-delete but NOT share-write, which is exactly why the
    /// rename works and the overwrite does not.
    /// </summary>
    internal sealed class RealInstall : IInstallProbe
    {
        private readonly string _root;

        public RealInstall(string installRoot)
        {
            _root = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar);
        }

        public string Root => _root;

        public string Absolute(string relativePath) => Path.Combine(_root, PackageLayout.Normalize(relativePath));

        public bool FileExists(string relativePath)
        {
            try { return File.Exists(Absolute(relativePath)); }
            catch (Exception) { return false; }
        }

        public bool IsDirectory(string relativePath)
        {
            try { return Directory.Exists(Absolute(relativePath)); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// True when some process is holding this file open in a way that blocks writing it.
        ///
        /// Conservative on purpose: "I could not check" answers as locked, because the locked path
        /// (rename, then copy) always works, while the unlocked path (overwrite in place) throws a
        /// sharing violation halfway through. Getting this wrong in the cautious direction costs a
        /// stray .old file; getting it wrong the other way costs a half-installed launcher.
        /// </summary>
        public bool IsLocked(string relativePath)
        {
            string path = Absolute(relativePath);
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                    return false;
            }
            catch (FileNotFoundException) { return false; }          // nothing to lock, nothing to fail on
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException) { return true; }                      // sharing violation, or the file went away
            catch (UnauthorizedAccessException) { return true; }      // cannot tell - treat as locked
        }

        /// <summary>
        /// Only ever lists the retire scope. The install is a game folder: 2.8 GB of .tre files,
        /// crash dumps, character lists and somebody's Basilisk folder. An updater that walks the whole
        /// tree is slow, and an updater that walks the whole tree and compares it against the package is
        /// one bad directory listing away from retiring content it never installed.
        /// </summary>
        public IEnumerable<string> OwnedFiles()
        {
            string dir = Path.Combine(_root, PackageLayout.DependencyFolder);
            if (!Directory.Exists(dir)) yield break;

            foreach (string f in Directory.GetFiles(dir, "*.dll"))
            {
                string name = Path.GetFileName(f);
                if (name.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".new", StringComparison.OrdinalIgnoreCase)) continue;
                yield return PackageLayout.DependencyFolder + "\\" + name;
            }
        }
    }
}
