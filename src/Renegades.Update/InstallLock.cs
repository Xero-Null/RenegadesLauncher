using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Renegades.Update
{
    /// <summary>
    /// The one-installed-program-per-folder lock, shared by the launcher and the updater.
    ///
    /// This name derivation lives here rather than in the caller because two programs must agree on
    /// it and nothing warns you when they stop agreeing. If the updater takes a lock named differently
    /// from the launcher's, it will cheerfully swap the launcher's files underneath a patch apply that
    /// is halfway through a 163 MB File.Replace - and the symptom is a corrupt install on some
    /// player's machine, not a failure anyone can reproduce.
    ///
    /// Keyed to the INSTALL PATH, not to the program, so two copies of the launcher in two game
    /// folders stay independent.
    /// </summary>
    public static class InstallLock
    {
        /// <summary>
        /// Prefix of the mutex name. Kept as the launcher's historical name so an already-running
        /// launcher and a new updater still see each other; the lock is about the folder, and the
        /// folder was the launcher's first.
        /// </summary>
        public const string NamePrefix = "Local\\RenegadesLauncher.";

        public static string NameFor(string installRoot)
        {
            string full;
            try { full = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch (Exception) { full = installRoot; }

            // Case-insensitive on Windows, and an install path can exceed the length limits of some
            // mutex namespaces, so the key is a hash of the normalized path rather than the path.
            using (SHA256 sha = SHA256.Create())
                return NamePrefix + ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(full.ToUpperInvariant()))).Substring(0, 16);
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    /// <summary>
    /// A held lock. Acquire it, keep it referenced for as long as the folder is being written to, and
    /// dispose it on the way out. Disposing is what releases it, so a caller that disposes early while
    /// still patching has opened the door it thought it closed - which is why acquisition is an object
    /// with a lifetime rather than a bare bool, and why the launcher holds one for its whole process.
    /// </summary>
    public sealed class InstallLockHandle : IDisposable
    {
        private Mutex? _mutex;

        public string Name { get; }

        private InstallLockHandle(string name, Mutex mutex) { Name = name; _mutex = mutex; }

        /// <summary>
        /// Takes the lock for this install. Returns null when another process holds it.
        ///
        /// A mutex that cannot be created at all (restricted token, unusual session) is reported
        /// through <paramref name="error"/> and returns a handle anyway: the lock is a guard against
        /// our own two programs colliding, and a machine that cannot make a named object should not
        /// be unable to patch. Saying so out loud matters more than refusing.
        /// </summary>
        public static InstallLockHandle? TryAcquire(string installRoot, out string? error)
        {
            error = null;
            string name = InstallLock.NameFor(installRoot);

            bool createdNew;
            try
            {
                var m = new Mutex(true, name, out createdNew);
                if (!createdNew)
                {
                    m.Dispose();
                    return null;
                }
                return new InstallLockHandle(name, m);
            }
            catch (Exception ex)
            {
                error = "could not take the single-instance lock (" + ex.Message + ")";
                return new InstallLockHandle(name, null!);
            }
        }

        public void Dispose()
        {
            // Deliberately NOT released on AbandonedMutexException terms: whoever held it is gone, and
            // the next acquirer will find the install in whatever state that left, which is a question
            // for the recovery path, not for the lock.
            _mutex?.Dispose();
            _mutex = null;
        }
    }
}
