using System;
using System.IO;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// The lock is shared between two programs that can never see each other's code, so these tests
    /// are not about the lock's mechanics - they are about the NAME being a function of the install
    /// folder and nothing else. If the name depended on which program asked, the updater would take a
    /// different lock than the launcher holds and would swap files mid-patch without either of them
    /// ever noticing.
    /// </summary>
    public class InstallLockTests
    {
        private readonly string _root = MakeTempDir();

        private static string MakeTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        [Fact]
        public void The_same_folder_spelled_differently_is_the_same_lock()
        {
            string path = Path.Combine(_root, "game");
            Directory.CreateDirectory(path);

            string canonical = InstallLock.NameFor(path);

            Assert.Equal(canonical, InstallLock.NameFor(path + Path.DirectorySeparatorChar));
            Assert.Equal(canonical, InstallLock.NameFor(path + Path.AltDirectorySeparatorChar));
            Assert.Equal(canonical, InstallLock.NameFor(path.ToUpperInvariant()));
            Assert.Equal(canonical, InstallLock.NameFor(path.ToLowerInvariant()));
        }

        [Fact]
        public void A_different_install_is_a_different_lock()
        {
            string a = Path.Combine(_root, "one");
            string b = Path.Combine(_root, "two");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);

            Assert.NotEqual(InstallLock.NameFor(a), InstallLock.NameFor(b));
        }

        [Fact]
        public void The_lock_is_keyed_to_the_install_not_to_the_program_that_takes_it()
        {
            // RenegadesLauncher and RenegadesSelfUpdater must collide on this name. The prefix still
            // says "Launcher" for exactly that reason, and it is load-bearing, so it is asserted here
            // rather than left as a comment someone will tidily rename.
            Assert.StartsWith("Local\\RenegadesLauncher.", InstallLock.NameFor(_root));
        }

        [Fact]
        public void A_path_that_cannot_be_resolved_still_produces_a_name_instead_of_throwing()
        {
            // A caller that cannot name its lock cannot take it, and the guard must fail towards
            // "we could not check" rather than towards an exception on the way into an update.
            string name = InstallLock.NameFor("\\\\no-such-host\\share\\game");
            Assert.StartsWith(InstallLock.NamePrefix, name);
            Assert.True(name.Length > InstallLock.NamePrefix.Length);
        }
    }
}
