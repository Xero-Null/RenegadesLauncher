using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// "What version am I?" is the question an update decision turns on, and it is answered by reading
    /// a file. So these tests read real built assemblies off real disk rather than feeding strings to a
    /// parser: the thing that goes wrong in real life is that the number the SDK stamped and the number
    /// the program reports are not the same number, and that is only visible if something actually
    /// looks at a built file.
    /// </summary>
    public class InstalledVersionTests : IDisposable
    {
        private readonly string _scratch = MakeScratch();

        private static string MakeScratch()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-ver-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>
        /// The version the shared stamp declares, read out of Directory.Build.props. Found by walking up
        /// from wherever this test assembly happens to be rather than trusting the current folder - the
        /// same rule the release tool follows, because a test host is free to start somewhere else.
        /// </summary>
        private static string DeclaredVersion()
        {
            string? dir = Path.GetDirectoryName(typeof(InstalledVersionTests).Assembly.Location);
            while (dir != null && !File.Exists(Path.Combine(dir, "Directory.Build.props")))
                dir = Path.GetDirectoryName(dir);

            Assert.True(dir != null, "no Directory.Build.props above the test assembly, so there is no "
                                  + "declared version to compare a stamped file against.");

            string props = Path.Combine(dir!, "Directory.Build.props");
            Match m = Regex.Match(File.ReadAllText(props), "<Version>([^<]*)</Version>");
            Assert.True(m.Success, "Directory.Build.props has no <Version> in it: " + props);
            return m.Groups[1].Value.Trim();
        }

        public void Dispose()
        {
            try { Directory.Delete(_scratch, true); } catch (IOException) { }
        }

        [Fact]
        public void A_version_stamped_by_the_build_reads_back_from_disk()
        {
            string dll = typeof(InstalledVersion).Assembly.Location;
            Assert.False(string.IsNullOrEmpty(dll), "the test assembly must be loaded from disk for this to mean anything");

            VersionRead r = InstalledVersion.Read(dll);

            // The number compared against is the one the shared stamp declares, read back out of
            // Directory.Build.props rather than written into this file. What this test is for is the stamp
            // ARRIVING intact - not any particular value - and release.ps1 rewrites that value on every
            // release, so an assertion pinned to last release's number turns the whole suite red for
            // nothing but the bump. A mismatch still means exactly what it always meant: the shared stamp
            // did not reach this assembly, and the launcher would report a version nobody can compare.
            Assert.True(r.IsKnown, r.Describe());
            Assert.Equal(DeclaredVersion(), r.Version!.ToString());
        }

        [Fact]
        public void The_version_in_the_file_and_the_version_the_runtime_sees_agree()
        {
            // Two readers of the same fact: the file resource table and the assembly metadata. If a
            // project ever opts out of the shared <Version>, they drift, and the drift shows up as a
            // player being offered an update they already have.
            Assembly self = typeof(InstalledVersion).Assembly;
            VersionRead fromDisk = InstalledVersion.Read(self.Location);

            Version? meta = self.GetName().Version;
            Assert.NotNull(meta);
            Assert.Equal(meta!.Major, fromDisk.Version!.Major);
            Assert.Equal(meta.Minor, fromDisk.Version.Minor);
            Assert.Equal(meta.Build, fromDisk.Version.Patch);
        }

        [Fact]
        public void A_missing_file_is_reported_as_missing_not_as_version_zero()
        {
            string absent = Path.Combine(_scratch, "RenegadesLauncher.exe");

            VersionRead r = InstalledVersion.Read(absent);

            Assert.False(r.IsKnown);
            Assert.NotNull(r.Error);
            Assert.Contains("not there", r.Error!);

            // The distinction is load-bearing: "unknown" must lead to "offer the update", while a
            // fabricated 0.0.0 would too, but for the wrong reason - and the same fabricated zero would
            // make a current install look ancient forever.
            Assert.Null(r.Version);
        }

        [Fact]
        public void A_file_that_is_not_a_program_reports_no_version_instead_of_guessing_one()
        {
            string text = Path.Combine(_scratch, "notes.txt");
            File.WriteAllText(text, "Renegades Launcher 1.4.0 - definitely a version in there");

            VersionRead r = InstalledVersion.Read(text);

            Assert.False(r.IsKnown);
            Assert.Null(r.Version);
        }

        [Fact]
        public void An_empty_path_is_refused_without_throwing()
        {
            Assert.False(InstalledVersion.Read(string.Empty).IsKnown);
            Assert.False(InstalledVersion.Read(null!).IsKnown);
        }

        [Fact]
        public void Describing_an_unknown_version_says_why_instead_of_printing_a_blank()
        {
            VersionRead r = InstalledVersion.Read(Path.Combine(_scratch, "nothing.exe"));

            Assert.StartsWith("unknown (", r.Describe());
            Assert.Contains("not there", r.Describe());
        }

        [Fact]
        public void Asking_a_process_for_its_own_executable_does_not_throw_when_it_cannot_say()
        {
            // Inside a test host this returns the host's exe, not RenegadesLauncher.exe, which is
            // exactly why the launcher and the updater each call ReadSelf rather than naming a path:
            // the answer is always "the file Windows loaded for this process". The contract being
            // tested here is that it never explodes and always yields something readable.
            VersionRead r = InstalledVersion.ReadSelf();
            Assert.NotNull(r.Describe());
        }
    }
}
