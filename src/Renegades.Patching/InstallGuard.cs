using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Renegades.Patching
{
    /// <summary>
    /// The two things that must be true before an install is touched at all.
    ///
    /// * One patcher per install. Two launchers applying the same plan race on the same .part files and
    ///   the same File.Replace calls; the loser gets "file in use" errors against a file the winner just
    ///   committed, and either can record a build the other did not apply. The mutex is keyed to the
    ///   install path, not to the program, so two copies of the launcher in two game folders are fine.
    /// * The game not running. Patching a client that is loading a .tre gives the player a corrupt
    ///   session and us a sharing violation halfway through a 163 MB replace. The old launcher did not
    ///   check, which is why "it patched while I was in-game" was a class of broken install.
    ///
    /// Both are advisory in one direction only: we can refuse to start, and we can refuse to patch, but
    /// nothing here stops another program from writing to the folder. That is not a gap to close - the
    /// player owns their own folder.
    /// </summary>
    public static class InstallGuard
    {
        /// <summary>Process names that mean a Renegades client is playing right now.</summary>
        public static readonly string[] GameProcessNames = { "SWGEmu", "SwgClient_r", "SWGEmu_Renegades" };

        private static Mutex? _mutex;

        public static string MutexNameFor(string gameRoot)
        {
            string full;
            try { full = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch (Exception) { full = gameRoot; }

            // Case-insensitive on Windows, and an install path can exceed the length limits of some
            // mutex namespaces, so the key is a hash of the normalized path rather than the path.
            using (SHA256 sha = SHA256.Create())
                return "Local\\RenegadesLauncher." + Hashing.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(
                    full.ToUpperInvariant()))).Substring(0, 16);
        }

        /// <summary>
        /// Takes the single-instance lock for this install. Returns false if another launcher already
        /// holds it. The Mutex is deliberately kept alive for the process lifetime and never disposed:
        /// disposing it would release the lock while this process is still patching.
        /// </summary>
        public static bool TryTakeInstanceLock(string gameRoot)
        {
            if (_mutex != null) return true;

            bool createdNew;
            try
            {
                _mutex = new Mutex(true, MutexNameFor(gameRoot), out createdNew);
                if (!createdNew)
                {
                    _mutex.Dispose();
                    _mutex = null;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                // A mutex we cannot create (restricted token, unusual session) must not become a
                // reason the launcher cannot run at all. Say so, and continue without the lock.
                _mutex = null;
                LastError = "could not take the single-instance lock (" + ex.Message + ")";
                return true;
            }
        }

        public static string? LastError { get; private set; }

        /// <summary>Name of the game process that is running, or null if none of them are.</summary>
        public static string? RunningGameProcess()
        {
            foreach (string name in GameProcessNames)
            {
                Process[] found = Process.GetProcessesByName(name);
                bool any = found.Length > 0;
                foreach (Process p in found) p.Dispose();
                if (any) return name;
            }
            return null;
        }

        /// <summary>
        /// True when the launcher can write where it has to write. A fresh install under Program Files
        /// fails this, and the answer is to move the game, not to demand administrator rights: patching
        /// and self-update are designed to run unelevated, and a game folder needing elevation means
        /// every patch needs an admin, which is how the old launcher ended up shelling out as one.
        /// </summary>
        public static bool IsWritable(string gameRoot, out string? error)
        {
            error = null;
            string probe = Path.Combine(gameRoot, ".renegades-write-test");
            try
            {
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "this folder is not writable by your user account: " + gameRoot
                        + ". Move the game somewhere you own (for example C:\\Games\\SWGEmuRenegades)"
                        + " rather than running the launcher as administrator.";
                return false;
            }
            catch (Exception ex)
            {
                error = "could not write to " + gameRoot + ": " + ex.Message;
                return false;
            }
        }
    }
}
