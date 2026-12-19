using System;
using System.Collections.Generic;

namespace Renegades.Update
{
    /// <summary>
    /// What a launcher update package is allowed to contain, and how its entry names are read.
    ///
    /// This is an ALLOW list, not a block list, and that choice is the whole point. A block list is
    /// how a launcher ends up rewriting a player's settings: whoever writes it forgets one name, and
    /// the forgetting is invisible until a player loses something. Here, a package entry that is not
    /// explicitly launcher-owned is refused, so a package that carries "user.cfg" or any .tre fails
    /// the check even though nobody thought to name it.
    /// </summary>
    public static class PackageLayout
    {
        public const string LauncherExe = "RenegadesLauncher.exe";
        public const string LauncherConfig = "RenegadesLauncher.exe.config";
        public const string UpdaterExe = "RenegadesSelfUpdater.exe";

        /// <summary>
        /// The updater's own .config, named explicitly rather than covered by "any .config". The
        /// distinction matters: the launcher's config carries its binding redirects, and a package that
        /// rewrote it could pin an assembly version the install does not have. Shipping a built exe
        /// without the config file the build produced is a package assembled by hand, so this one is
        /// allowed and nothing else with a .config ending is.
        /// </summary>
        public const string UpdaterConfig = "RenegadesSelfUpdater.exe.config";

        public const string DependencyFolder = "RGDLLS";

        /// <summary>
        /// The updater's own dependencies, which sit at the install ROOT, beside its exe - never inside
        /// RGDLLS. The reason is a lock: a dll a program has loaded is a dll that program cannot
        /// overwrite, and RGDLLS is precisely the folder the updater is swapping. So the launcher takes
        /// its copy from RGDLLS\Renegades.Update.dll and the updater takes its own copy from
        /// Renegades.Update.dll at the root, each locking a different file.
        ///
        /// Two copies of one small dll is the price of that separation, and it is deliberate: the
        /// alternative is an updater that has to rename its own loaded dependency out from under itself.
        /// Kept as an explicit list rather than "any .dll at the root", so a package that drops a stray
        /// dll beside the launcher is still a refusal.
        /// </summary>
        public static readonly string[] UpdaterRootDlls = { "Renegades.Update.dll" };

        /// <summary>
        /// The staging folder inside the install. ContentFilter already protects "update/**", so
        /// patchtool scan will never publish it and the patch engine will never write into or delete
        /// anything in it. Same volume as the install, which is what makes the final swap a rename
        /// rather than a copy.
        /// </summary>
        public const string StagingFolder = "update";

        /// <summary>The folder a fetched package is extracted into, and the one the install step reads.</summary>
        public const string StagedSubfolder = "staged";

        /// <summary>
        /// The name the extraction writes to before it becomes <see cref="StagedSubfolder"/>. Extraction
        /// is the step most likely to be interrupted - a huge zip, a disk that fills - and the install
        /// step must never see a half-extracted package. A folder with this name is only ever a whole
        /// package or absent, and it is renamed into place when it is complete.
        /// </summary>
        public const string StagedIncomingSubfolder = "staged.incoming";

        /// <summary>Where the previous staged package goes during that rename, and what gets deleted after.</summary>
        public const string StagedOldSubfolder = "staged.old";

        /// <summary>Where the downloaded zip and its checksum live, separate from the extracted files.</summary>
        public const string DownloadSubfolder = "download";

        /// <summary>
        /// A note the updater writes inside <c>update\</c> explaining what the folder is, and recording
        /// the last release it fetched.
        ///
        /// It is deliberately in <c>update\</c> and NOT inside <c>update\staged\</c>: the install step
        /// enumerates the staged folder and feeds every name it finds to the validator, and a file of our
        /// own sitting in there would be reported as a package that tries to install a file the launcher
        /// does not own. Safety does not depend on it either - a folder is deletable because its full path
        /// is one of ours, not because a file inside it says so.
        /// </summary>
        public const string StagingMarkerFile = ".renegades-staging";

        /// <summary>
        /// <c>&lt;installRoot&gt;\update\&lt;name&gt;</c> for one of the updater's own subfolders.
        ///
        /// The strict form of this matters for the cleanup passes: <c>staged</c> is a name a player could
        /// have in their game folder for a completely unrelated reason, and an updater that recursively
        /// deletes "a folder called staged" is an updater that eats someone's data. The only paths this
        /// program may delete recursively are the ones this function produced.
        /// </summary>
        public static string ScaffoldPath(string installRoot, string name)
        {
            if (string.IsNullOrEmpty(installRoot)) return name;
            return System.IO.Path.Combine(installRoot, StagingFolder, name);
        }

        /// <summary>Normalizes a package entry or install path to install-relative form with backslashes.</summary>
        public static string Normalize(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            string p = path.Replace('/', '\\').TrimStart('\\').TrimStart('/');
            while (p.StartsWith(".\\", StringComparison.Ordinal)) p = p.Substring(2);
            return p;
        }

        /// <summary>
        /// Rejects anything that could write outside the install folder once combined with it: an
        /// absolute path, a drive, a UNC share, or a '..' segment. A zip is free to contain any of
        /// these, and a package built by someone else (or an old build with a different layout) can
        /// contain them by accident.
        ///
        /// This takes the RAW entry, deliberately, and must be run before Normalize: trimming leading
        /// separators first would turn "\\server\share" into "server\share", which then looks like an
        /// ordinary relative path. Validate, then normalize - never the other way round.
        /// </summary>
        public static bool IsSafeRelativePath(string? rawEntry, out string reason)
        {
            reason = string.Empty;
            if (rawEntry == null || rawEntry.Trim().Length == 0) { reason = "an empty path"; return false; }

            string s = rawEntry.Trim();

            if (s.StartsWith("\\\\", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal))
            { reason = "it is a UNC path: " + rawEntry; return false; }

            if (s.StartsWith("\\", StringComparison.Ordinal) || s.StartsWith("/", StringComparison.Ordinal))
            { reason = "it is an absolute path: " + rawEntry; return false; }

            if (s.IndexOf(':') >= 0)
            { reason = "it names a drive: " + rawEntry; return false; }

            foreach (string seg in s.Split('/', '\\'))
            {
                if (seg == "..") { reason = "it escapes the install folder: " + rawEntry; return false; }
            }
            return true;
        }

        /// <summary>
        /// True when this path is launcher-owned, meaning an update package may write it and the
        /// updater may retire it. Everything else - game files, player settings, generated cfg files,
        /// the patch state, the staging folder itself - is not launcher-owned and must not appear in
        /// a package.
        /// </summary>
        public static bool IsLauncherOwnedPath(string normalized)
        {
            string p = Normalize(normalized);
            if (p.Length == 0) return false;

            string pLower = p.ToLowerInvariant();

            if (string.Equals(pLower, LauncherExe.ToLowerInvariant(), StringComparison.Ordinal)) return true;
            if (string.Equals(pLower, LauncherConfig.ToLowerInvariant(), StringComparison.Ordinal)) return true;
            if (string.Equals(pLower, UpdaterExe.ToLowerInvariant(), StringComparison.Ordinal)) return true;
            if (string.Equals(pLower, UpdaterConfig.ToLowerInvariant(), StringComparison.Ordinal)) return true;

            foreach (string rootDll in UpdaterRootDlls)
                if (string.Equals(pLower, rootDll.ToLowerInvariant(), StringComparison.Ordinal)) return true;

            // The shipped deliverable puts every dependency dll, flat, in RGDLLS\. Only one level and
            // only .dll: a nested tree or a stray .exe in there means the package was built wrong.
            string dir = DependencyFolder.ToLowerInvariant() + "\\";
            if (pLower.StartsWith(dir, StringComparison.Ordinal))
            {
                string rest = pLower.Substring(dir.Length);
                return rest.Length > 0
                       && rest.IndexOf('\\') < 0
                       && rest.EndsWith(".dll", StringComparison.Ordinal);
            }

            return false;
        }

        /// <summary>
        /// True when this is a name OUR OWN swap could have produced: a launcher-owned name with
        /// <c>.old</c> or <c>.new</c> on the end.
        ///
        /// The cleanup pass needs this, and it needs it narrower than "ends in .old". Without it the
        /// updater can never delete the files its own rename dance creates - <c>Renegades.Update.dll.old</c>
        /// is not in the allow list, only <c>Renegades.Update.dll</c> is - and every player who updates
        /// once accumulates a permanent pile of dead exes in their game folder. With it, a name like
        /// <c>SWGEmu.exe.old</c> is still not ours to delete: stripping the suffix has to land on a
        /// launcher-owned path first.
        /// </summary>
        public static bool IsOwnBackupPath(string normalized)
        {
            string p = Normalize(normalized);
            if (!p.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".new", StringComparison.OrdinalIgnoreCase)) return false;

            return IsLauncherOwnedPath(p.Substring(0, p.Length - 4));
        }

        /// <summary> They are already excluded by the allow list; the point of listing them is that
        /// the refusal says what happened instead of a generic "not allowed", because the person
        /// reading it built the zip and needs to know which file to drop.
        /// </summary>
        public static string NotOwnedReason(string normalized)
        {
            string pLower = Normalize(normalized).ToLowerInvariant();

            if (pLower.EndsWith(".tre", StringComparison.Ordinal)) return "game content (a .tre file)";
            if (pLower.EndsWith(".cfg", StringComparison.Ordinal)) return "a game or player config file";
            if (pLower.EndsWith(".config", StringComparison.Ordinal))
                return "a .config that is not " + LauncherConfig + " or " + UpdaterConfig
                       + ". The launcher's holds its binding redirects and the updater's holds its own startup "
                       + "settings; nothing else belongs in the package";
            if (pLower.EndsWith(".dll", StringComparison.Ordinal) && !pLower.StartsWith(DependencyFolder.ToLowerInvariant() + "\\"))
                return "a dll that is not inside " + DependencyFolder + "\\";
            if (pLower == "launcher-state.json") return "the patch state file";
            if (pLower.StartsWith("profiles" + "\\", StringComparison.Ordinal)) return "player profiles";
            if (pLower.StartsWith(StagingFolder.ToLowerInvariant() + "\\", StringComparison.Ordinal)) return "the updater's own staging folder";
            if (pLower.StartsWith("keys" + "\\", StringComparison.Ordinal)) return "signing keys";
            if (pLower.EndsWith(".log", StringComparison.Ordinal)) return "a log file";
            if (pLower == "launcher_background.png" || pLower == "background.png")
                return "the player's own launcher background image";
            if (pLower.EndsWith(".exe", StringComparison.Ordinal) && pLower != LauncherExe.ToLowerInvariant() && pLower != UpdaterExe.ToLowerInvariant())
                return "an executable this launcher does not own";

            return "not a launcher-owned path";
        }
    }
}
