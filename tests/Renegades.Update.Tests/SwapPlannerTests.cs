using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// The plan is the dangerous decision, and it is decided entirely by one question the real
    /// filesystem answers: is this file locked. So the probe is faked, which is the point of the
    /// interface - a test can state "the launcher exe is in use" and check that the plan responds by
    /// renaming rather than overwriting. Get that backwards and the update fails on the only file
    /// that matters, on players' machines, and nowhere else.
    /// </summary>
    public class SwapPlannerTests
    {
        /// <summary>An install as the test describes it: which files exist, which are directories, which are locked.</summary>
        private sealed class FakeInstall : IInstallProbe
        {
            private readonly HashSet<string> _files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public FakeInstall Touch(params string[] paths) { foreach (string p in paths) _files.Add(PackageLayout.Normalize(p)); return this; }
            public FakeInstall Dir(params string[] paths) { foreach (string p in paths) _dirs.Add(PackageLayout.Normalize(p)); return this; }
            public FakeInstall Locked(params string[] paths) { foreach (string p in paths) _locked.Add(PackageLayout.Normalize(p)); return this; }

            public bool FileExists(string relativePath) => _files.Contains(PackageLayout.Normalize(relativePath));
            public bool IsDirectory(string relativePath) => _dirs.Contains(PackageLayout.Normalize(relativePath));
            public bool IsLocked(string relativePath) => _locked.Contains(PackageLayout.Normalize(relativePath));

            public IEnumerable<string> OwnedFiles()
                => _files.Where(f => f.StartsWith(SwapPlanner.RetireScope + "\\", StringComparison.OrdinalIgnoreCase));
        }

        private static SwapEntry EntryFor(SwapPlan plan, string path)
            => plan.Entries.FirstOrDefault(e => string.Equals(e.RelativePath, PackageLayout.Normalize(path), StringComparison.OrdinalIgnoreCase))!;

        private static readonly string[] FullPackage =
        {
            "RenegadesLauncher.exe",
            "RenegadesLauncher.exe.config",
            "RenegadesSelfUpdater.exe",
            "RGDLLS/Renegades.Patching.dll",
            "RGDLLS/Renegades.Update.dll",
        };

        [Fact]
        public void A_running_launcher_is_renamed_not_overwritten_because_windows_lets_you_rename_it()
        {
            var install = new FakeInstall().Touch("RenegadesLauncher.exe").Locked("RenegadesLauncher.exe");
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe" }, install);

            Assert.True(plan.IsValid, plan.ToString());

            SwapEntry e = EntryFor(plan, "RenegadesLauncher.exe");
            Assert.Equal(SwapMode.RenameThenCopy, e.Mode);
            Assert.Equal("RenegadesLauncher.exe.old", e.BackupRelativePath);
        }

        [Fact]
        public void A_file_that_is_not_running_is_replaced_in_place()
        {
            // The .config is never loaded into a running image, so it is always replaceable. Using the
            // rename dance anyway would leave a .old beside it for no reason.
            var install = new FakeInstall().Touch("RenegadesLauncher.exe.config");
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe.config" }, install);

            Assert.Equal(SwapMode.ReplaceInPlace, EntryFor(plan, "RenegadesLauncher.exe.config").Mode);
            Assert.Null(EntryFor(plan, "RenegadesLauncher.exe.config").BackupRelativePath);
        }

        [Fact]
        public void A_file_the_install_does_not_have_yet_is_a_plain_copy()
        {
            var install = new FakeInstall();
            SwapPlan plan = SwapPlanner.Plan(new[] { "RGDLLS/System.Text.Json.dll" }, install);

            Assert.Equal(SwapMode.CopyNew, EntryFor(plan, "RGDLLS/System.Text.Json.dll").Mode);
        }

        [Fact]
        public void A_dependency_that_stopped_being_shipped_is_moved_aside_not_deleted()
        {
            var install = new FakeInstall().Touch("RGDLLS/Obsolete.Library.dll");
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe" }, install);

            SwapEntry e = EntryFor(plan, "RGDLLS/Obsolete.Library.dll");
            Assert.Equal(SwapMode.RetireOld, e.Mode);
            Assert.Equal("RGDLLS\\Obsolete.Library.dll.old", e.BackupRelativePath);
        }

        [Fact]
        public void A_stale_dependency_is_retired_even_though_it_is_locked_the_same_way_the_old_exe_is()
        {
            var install = new FakeInstall().Touch("RGDLLS/Used.dll").Locked("RGDLLS/Used.dll");
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe" }, install);

            SwapEntry e = EntryFor(plan, "RGDLLS/Used.dll");
            Assert.Equal(SwapMode.RetireOld, e.Mode);
            Assert.NotNull(e.BackupRelativePath);
        }

        [Fact]
        public void A_new_file_lands_beside_a_locked_old_one_in_the_same_run()
        {
            // The shape of a real update against a real running launcher: rename the locked exe out of
            // the way, put the new one at the same path. If these two entries were merged or ordered
            // wrongly, the install would end up with an exe that is only ever the .old copy.
            var install = new FakeInstall().Touch("RenegadesLauncher.exe").Locked("RenegadesLauncher.exe");
            SwapPlan plan = SwapPlanner.Plan(FullPackage, install);

            Assert.True(plan.IsValid, plan.ToString());
            Assert.Equal(SwapMode.RenameThenCopy, EntryFor(plan, "RenegadesLauncher.exe").Mode);
            Assert.Equal(SwapMode.CopyNew, EntryFor(plan, "RenegadesSelfUpdater.exe").Mode);
            Assert.Equal(SwapMode.CopyNew, EntryFor(plan, "RGDLLS/Renegades.Update.dll").Mode);
        }

        [Fact]
        public void A_folder_sitting_where_a_file_belongs_stops_the_plan()
        {
            var install = new FakeInstall().Dir("RenegadesLauncher.exe");
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe" }, install);

            Assert.False(plan.IsValid);
            Assert.Contains(plan.Errors, e => e.Contains("as a folder"));
        }

        [Fact]
        public void A_plan_that_would_install_no_launcher_exe_is_refused()
        {
            var install = new FakeInstall();
            SwapPlan plan = SwapPlanner.Plan(new[] { "RGDLLS/a.dll" }, install);

            Assert.False(plan.IsValid);
            Assert.Contains(plan.Errors, e => e.Contains("RenegadesLauncher.exe"));
        }

        [Fact]
        public void A_path_the_launcher_does_not_own_is_refused_at_the_last_gate_too()
        {
            // The package validator already rejects this. The plan rejects it again, because the
            // validator being right is not a reason for the executor to trust its input.
            var install = new FakeInstall().Touch("user.cfg");
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe", "user.cfg" }, install);

            Assert.False(plan.IsValid);
            Assert.Contains(plan.Errors, e => e.Contains("user.cfg"));
            Assert.DoesNotContain(plan.Entries, e => e.RelativePath == "user.cfg");
        }

        [Fact]
        public void Nothing_outside_RGDLLS_is_ever_retired()
        {
            // Player content and the launcher's own required files are off limits regardless of what a
            // package happens to omit. Deleting the launcher exe because a package did not carry it is
            // the bricked install this design exists to prevent.
            var install = new FakeInstall()
                .Touch("user.cfg", "launcher-state.json", "profiles/main/x.txt", "renegades.tre",
                       "RenegadesSelfUpdater.exe", "RenegadesLauncher.exe.config");

            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe" }, install);

            Assert.DoesNotContain(plan.Entries, e => e.Mode == SwapMode.RetireOld);
        }

        [Fact]
        public void A_folder_that_cannot_be_listed_reports_itself_instead_of_guessing()
        {
            var install = new ThrowingInstall();
            SwapPlan plan = SwapPlanner.Plan(new[] { "RenegadesLauncher.exe" }, install);

            Assert.False(plan.IsValid);
            Assert.Contains(plan.Errors, e => e.Contains("could not list"));
        }

        private sealed class ThrowingInstall : IInstallProbe
        {
            public bool FileExists(string relativePath) => false;
            public bool IsDirectory(string relativePath) => false;
            public bool IsLocked(string relativePath) => false;
            public IEnumerable<string> OwnedFiles() => throw new UnauthorizedAccessException("access denied");
        }
    }
}
