using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace Renegades.Update
{
    /// <summary>What an extraction did.</summary>
    public sealed class ExtractReport
    {
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
        public int FilesWritten { get; set; }
        public long TotalBytes { get; set; }

        public bool IsValid => Errors.Count == 0;

        public override string ToString() => IsValid ? FilesWritten + " files, " + TotalBytes + " bytes" : string.Join("; ", Errors);
    }

    /// <summary>
    /// Turns a downloaded release zip into a staged folder of files the installer can use.
    ///
    /// Three things are non-negotiable here, and all three are about the fact that a zip is a list of
    /// instructions from someone else:
    ///
    /// * Every entry name is checked BEFORE anything is written, through the same
    ///   <see cref="PackageValidator"/> the installer uses. A zip may contain "..\..\windows\system32\…",
    ///   an absolute path, a drive letter, or a duplicate pair differing only by case. Catching that after
    ///   extraction is catching it after the damage.
    /// * Nothing is extracted into the live staging folder. It goes into <c>staged.incoming</c> and is
    ///   renamed into <c>staged</c> only when the whole archive is out. An interrupted extraction - a full
    ///   disk, a process killed, a player rebooting - therefore leaves the previous package exactly where
    ///   it was, and the install step can never read half a package.
    /// * Extraction is bounded. A few hundred kilobytes can declare gigabytes.
    ///
    /// Note what is NOT here: any judgement about whether the bytes are trustworthy. The zip was
    /// downloaded over TLS from the repository this build is pinned to, and its checksum came from the same
    /// release. That proves the download is complete and came from where it says it came. It does not prove
    /// that the person who published it is who the player thinks it is - that would need a signature, and
    /// this project has deliberately started without one.
    /// </summary>
    public static class PackageArchive
    {
        /// <summary>More entries than this is not a launcher package, whatever it is.</summary>
        public const int MaxEntries = 512;

        /// <summary>The shipped package is a few megabytes. This is headroom, not a target.</summary>
        public const long MaxEntryBytes = 200L * 1024 * 1024;

        public const long MaxTotalBytes = 400L * 1024 * 1024;

        private const int BufferSize = 81_920;

        /// <summary>Entry names exactly as the archive stores them, without reading their contents.</summary>
        public static List<string> EntryNames(string zipPath)
        {
            var names = new List<string>();
            using (ZipArchive zip = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry e in zip.Entries)
                    names.Add(e.FullName);
            }
            return names;
        }

        /// <summary>
        /// The name-level check, run on the archive before a byte of it is decompressed.
        /// </summary>
        public static PackageReport Validate(string zipPath, bool requireUpdater)
        {
            using (ZipArchive zip = ZipFile.OpenRead(zipPath))
            {
                var names = new List<string>(zip.Entries.Count);
                foreach (ZipArchiveEntry e in zip.Entries) names.Add(e.FullName);
                return PackageValidator.Validate(names, requireUpdater);
            }
        }

        /// <summary>
        /// The limits are parameters rather than numbers written into the middle of the loop, so a test can
        /// prove the guard fires. A test cannot wait for a 200 MB entry, and a bound nobody has seen trip is
        /// a bound that may not be wired up at all.
        /// </summary>
        public static ExtractReport Extract(
            string zipPath, string destination,
            int maxEntries = MaxEntries, long maxEntryBytes = MaxEntryBytes, long maxTotalBytes = MaxTotalBytes)
        {
            var report = new ExtractReport();

            if (!File.Exists(zipPath))
            {
                report.Errors.Add("there is no archive at " + zipPath);
                return report;
            }

            // The name check runs against the archive's own list, in full, first. Only then does anything
            // get opened for writing.
            //
            // requireUpdater is true unconditionally here, unlike the hand-fed --staged path: a published
            // release is built from one publish step, so a zip without the updater in it is a broken
            // release, not a launcher-only package. Refusing it at extraction is the earlier and clearer
            // half of that judgement.
            PackageReport names = Validate(zipPath, requireUpdater: true);
            if (!names.IsValid)
            {
                foreach (string e in names.Errors) report.Errors.Add(e);
                return report;
            }
            foreach (string w in names.Warnings) report.Warnings.Add(w);

            if (Directory.Exists(destination))
            {
                bool empty;
                try { empty = IsEmpty(destination); }
                catch (Exception ex) { report.Errors.Add("could not look at " + destination + ": " + ex.Message); return report; }

                if (!empty)
                {
                    report.Errors.Add("the extraction folder is not empty: " + destination
                                      + ". Nothing was extracted over it.");
                    return report;
                }
            }

            try { Directory.CreateDirectory(destination); }
            catch (Exception ex) { report.Errors.Add("could not create " + destination + ": " + ex.Message); return report; }

            string root = Path.GetFullPath(destination);

            using (ZipArchive zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Count > maxEntries)
                {
                    report.Errors.Add("the archive declares " + zip.Entries.Count + " entries, which is more than "
                                      + maxEntries + ". A launcher package has a few dozen.");
                    return report;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string raw = entry.FullName;

                    if (raw.EndsWith("/", StringComparison.Ordinal) || raw.EndsWith("\\", StringComparison.Ordinal))
                        continue;                                        // a directory entry; parents get created anyway

                    if (!PackageLayout.IsSafeRelativePath(raw, out string unsafeReason))
                    {
                        report.Errors.Add("refusing an entry because " + unsafeReason);
                        continue;
                    }

                    string norm = PackageLayout.Normalize(raw);

                    if (!PackageLayout.IsLauncherOwnedPath(norm))
                    {
                        report.Errors.Add("refusing to extract " + norm + ": " + PackageLayout.NotOwnedReason(norm)
                                          + ". A launcher package carries only the launcher.");
                        continue;
                    }

                    if (!seen.Add(norm))
                    {
                        report.Errors.Add("the archive names the same file twice: " + norm);
                        continue;
                    }

                    string target = Path.GetFullPath(Path.Combine(root, norm));

                    // Belt and braces after the name checks above: whatever the reasoning was, the path that
                    // is about to be opened for writing has to start with the folder it was meant to go in.
                    if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        report.Errors.Add("refusing " + norm + ": it resolves outside the extraction folder.");
                        continue;
                    }

                    if (entry.Length > maxEntryBytes)
                    {
                        report.Errors.Add("refusing " + norm + ": it claims " + entry.Length
                                          + " bytes, more than a launcher file should be.");
                        continue;
                    }

                    if (report.TotalBytes + entry.Length > maxTotalBytes)
                    {
                        report.Errors.Add("the archive claims more than " + maxTotalBytes + " bytes in total.");
                        return report;
                    }

                    try
                    {
                        string? parent = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent!);

                        long written = WriteBounded(entry, target, maxEntryBytes);

                        if (IsBinaryName(norm) && !HasPeHeader(target))
                        {
                            report.Errors.Add("refusing " + norm + ": a launcher package's .exe and .dll entries are "
                                              + "built binaries, and the bytes in this one do not start with an "
                                              + "executable header. A symbolic link stored in the archive arrives "
                                              + "as a text file holding its target, and so does a mistaken text "
                                              + "file - both would have installed as a launcher that does not start.");
                            continue;
                        }

                        report.TotalBytes += written;
                        report.FilesWritten++;
                    }
                    catch (Exception ex)
                    {
                        report.Errors.Add("could not extract " + norm + ": " + ex.Message);
                    }
                }
            }

            if (!report.IsValid) return report;

            if (report.FilesWritten == 0)
            {
                report.Errors.Add("the archive contained no files at all");
                return report;
            }

            return report;
        }

        /// <summary>
        /// Copy one entry out, counting bytes. <see cref="ZipArchiveEntry.Length"> is read from the
        /// archive's own directory and is a claim, not a fact - the entry could claim 10 bytes and expand to
        /// a gigabyte. The count here is of bytes actually written, which is the number that can fill a disk.
        /// </summary>
        private static long WriteBounded(ZipArchiveEntry entry, string target, long cap)
        {
            using (Stream src = entry.Open())
            using (var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[BufferSize];
                long total = 0;
                while (true)
                {
                    int n = src.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;
                    dst.Write(buffer, 0, n);
                    total += n;
                    if (total > cap)
                    {
                        dst.Close();
                        TryDelete(target);
                        throw new InvalidOperationException("it expanded past " + cap + " bytes");
                    }
                }
                return total;
            }
        }

        // ----------------------------------------------------------------------------------- scaffolding

        /// <summary>
        /// Renames <c>incoming</c> into <c>staged</c>, putting the previous package out of the way first.
        ///
        /// Both moves are renames inside one folder on one volume, so they are effectively atomic and no
        /// amount of copying is involved. The order matters: staged is moved aside BEFORE the new one takes
        /// its place, so there is never a moment when <c>staged</c> is a half-written package, and if the
        /// second rename fails the first one is undone, leaving the old package where the installer expects it.
        /// </summary>
        public static void PromoteIncoming(string installRoot)
        {
            string staged = PackageLayout.ScaffoldPath(installRoot, PackageLayout.StagedSubfolder);
            string incoming = PackageLayout.ScaffoldPath(installRoot, PackageLayout.StagedIncomingSubfolder);
            string old = PackageLayout.ScaffoldPath(installRoot, PackageLayout.StagedOldSubfolder);

            if (!Directory.Exists(incoming))
                throw new DirectoryNotFoundException("nothing was extracted into " + incoming);

            ClearScaffold(installRoot, PackageLayout.StagedOldSubfolder);
            if (Directory.Exists(staged)) Directory.Move(staged, old);

            try
            {
                Directory.Move(incoming, staged);
            }
            catch (Exception)
            {
                // Put back what was moved aside, so a failed fetch leaves the install able to do exactly
                // what it could do before.
                if (!Directory.Exists(staged) && Directory.Exists(old)) Directory.Move(old, staged);
                throw;
            }

            ClearScaffold(installRoot, PackageLayout.StagedOldSubfolder);
        }

        /// <summary>
        /// Delete one of the updater's own working folders.
        ///
        /// The path has to be exactly <c>&lt;install&gt;\update\&lt;name&gt;</c> for a name this class
        /// knows, and that equality test is the point. A cleanup that recursively deletes "whatever is in
        /// the folder called staged" is a cleanup that deletes a player's folder; a cleanup that deletes the
        /// one path it built itself cannot.
        /// </summary>
        public static void ClearScaffold(string installRoot, string name)
        {
            if (name != PackageLayout.StagedSubfolder
                && name != PackageLayout.StagedIncomingSubfolder
                && name != PackageLayout.StagedOldSubfolder
                && name != PackageLayout.DownloadSubfolder)
            {
                throw new ArgumentException("refusing to clear a folder this updater did not create: " + name, nameof(name));
            }

            string path = PackageLayout.ScaffoldPath(installRoot, name);
            if (!Directory.Exists(path)) return;

            try { Directory.Delete(path, recursive: true); }
            catch (Exception)
            {
                // A staged folder that will not go away is not an emergency - the next run overwrites or
                // renames it - and it must never be the reason an update is reported as failed.
            }
        }

        /// <summary>
        /// Writes the note that explains what <c>update\</c> is, and records the release it last fetched.
        /// Lives beside the staged folders rather than inside them - see
        /// <see cref="PackageLayout.StagingMarkerFile"/>.
        /// </summary>
        public static void WriteStagingMarker(string installRoot, string? tag)
        {
            string dir = Path.Combine(installRoot, PackageLayout.StagingFolder);
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, PackageLayout.StagingMarkerFile),
                    "This folder belongs to " + PackageLayout.UpdaterExe + ".\n"
                    + "It holds release files that have been downloaded but not yet installed, and it is safe "
                    + "to delete its contents.\n"
                    + (string.IsNullOrEmpty(tag) ? string.Empty : "Last release fetched: " + tag + "\n"));
            }
            catch (Exception) { /* a note; nothing depends on it */ }
        }

        /// <summary>Names whose bytes have to be a built binary, not text.</summary>
        private static bool IsBinaryName(string normalized)
            => normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True when the file starts with 'M' 'Z', the first two bytes of every Windows executable.
        ///
        /// This is the portable version of "that is not really a binary". The archive's own flag for a
        /// symbolic link is not readable on every framework this library builds for, and a link stored in a
        /// zip arrives here as a plain text file containing its target path - which the allow list would
        /// happily install, because the NAME is fine. Checking the bytes catches that, and also an error page
        /// or a README that ended up named RenegadesLauncher.exe, on every target, with no conditional
        /// compilation to keep straight.
        /// </summary>
        private static bool HasPeHeader(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int a = fs.ReadByte();
                    int b = fs.ReadByte();
                    return a == 'M' && b == 'Z';
                }
            }
            catch (Exception) { return false; }
        }

        private static bool IsEmpty(string folder)
        {
            foreach (string ignored in Directory.EnumerateFileSystemEntries(folder)) return false;
            return true;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }
    }
}
