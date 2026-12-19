using System;
using System.IO;
using System.Threading;
using Xunit;

namespace Renegades.Patching.Tests
{
    /// <summary>
    /// The preflight checks. Small, but they decide whether an install gets patched at all, and the two
    /// ways they are wrong are the two ways players break a client: two patchers in one folder, and a
    /// patch attempt against a folder the player's account cannot write to.
    /// </summary>
    public sealed class InstallGuardTests : IDisposable
    {
        private readonly string _root = MakeTempDir();

        private static string MakeTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-guard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        [Fact]
        public void The_lock_belongs_to_an_install_not_to_a_spelling_of_it()
        {
            string path = Path.Combine(_root, "game");
            Directory.CreateDirectory(path);

            string canonical = InstallGuard.MutexNameFor(path);

            // The same folder reached differently has to be the same lock, or two launchers can both
            // start against one install because one path had a trailing separator.
            Assert.Equal(canonical, InstallGuard.MutexNameFor(path + Path.DirectorySeparatorChar));
            Assert.Equal(canonical, InstallGuard.MutexNameFor(path.ToUpperInvariant()));

            // And a different install has to be a different lock: two game folders, two launchers, both fine.
            string other = Path.Combine(_root, "other-game");
            Directory.CreateDirectory(other);
            Assert.NotEqual(canonical, InstallGuard.MutexNameFor(other));

            Assert.StartsWith("Local\\RenegadesLauncher.", canonical);
        }

        [Fact]
        public void A_second_launcher_in_the_same_install_is_refused_and_the_first_one_still_runs()
        {
            // This is the only test that takes the process-wide lock, which is deliberate: the lock is
            // never released on purpose (disposing it would free the install mid-patch), so a second test
            // here could not tell refusal from "we already hold it".
            var holder = new Mutex(true, InstallGuard.MutexNameFor(_root), out bool weCreatedIt);
            Assert.True(weCreatedIt, "nothing else should hold this install's lock in a test run");

            try
            {
                Assert.False(InstallGuard.TryTakeInstanceLock(_root),
                    "another launcher already owns this install; two of them would race on the same .part files");
            }
            finally
            {
                holder.ReleaseMutex();
                holder.Dispose();
            }

            // With the other holder gone, this launcher takes it and keeps it for the rest of the process.
            Assert.True(InstallGuard.TryTakeInstanceLock(_root));
        }

        [Fact]
        public void A_writable_install_passes_without_leaving_a_probe_file()
        {
            Assert.True(InstallGuard.IsWritable(_root, out string? error), error);
            Assert.Null(error);
            Assert.False(File.Exists(Path.Combine(_root, ".renegades-write-test")));
        }

        [Fact]
        public void An_install_that_cannot_be_written_names_the_folder_it_cannot_write_to()
        {
            string missing = Path.Combine(_root, "does-not-exist", "game");

            Assert.False(InstallGuard.IsWritable(missing, out string? error));
            Assert.NotNull(error);
            Assert.Contains(missing, error!);
        }

        [Fact]
        public void The_game_check_looks_for_the_client_not_for_any_process()
        {
            // The launcher itself, and every other program on the machine, must not count as "the game is
            // running". The names are the client exe names, with or without the old .exe suffix convention.
            Assert.Contains("SWGEmu", InstallGuard.GameProcessNames);
            Assert.DoesNotContain("RenegadesLauncher", InstallGuard.GameProcessNames);
            Assert.DoesNotContain("patchtool", InstallGuard.GameProcessNames);
        }
    }
}
