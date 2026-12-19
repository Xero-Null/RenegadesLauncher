using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// Turning a downloaded zip into a staged folder.
    ///
    /// A release zip is a list of instructions from somebody else, and this is the code that turns those
    /// instructions into files on a player's machine. Every case here is an instruction that must not be
    /// followed, and the assertion that matters in each one is what DID NOT get written.
    /// </summary>
    public class PackageArchiveTests : IDisposable
    {
        private readonly string _root = MakeTempDir();

        private static string MakeTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "rg-zip-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        // ------------------------------------------------------------------------------------ the fixtures

        /// <summary>An .exe or .dll has to start like one, or the extraction check refuses it.</summary>
        private static byte[] Pe(string what)
        {
            var bytes = new List<byte> { (byte)'M', (byte)'Z' };
            bytes.AddRange(Encoding.UTF8.GetBytes(what));
            return bytes.ToArray();
        }

        /// <summary>The layout a real release ships, built by the same publish step either way.</summary>
        private string GoodZip(string name = "package.zip")
        {
            return Zip(name,
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<configuration/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
                ("RenegadesSelfUpdater.exe.config", Encoding.UTF8.GetBytes("<configuration/>")),
                ("Renegades.Update.dll", Pe("shared dll")),
                ("RGDLLS\\Renegades.Launcher.dll", Pe("launcher dll")),
                ("RGDLLS\\System.Text.Json.dll", Pe("dependency")));
        }

        private string Zip(string name, params (string Entry, byte[] Bytes)[] entries)
        {
            string path = Path.Combine(_root, name);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach ((string entry, byte[] bytes) in entries)
                {
                    ZipArchiveEntry e = zip.CreateEntry(entry);
                    using (Stream s = e.Open()) s.Write(bytes, 0, bytes.Length);
                }
            }
            return path;
        }

        private string Incoming() => Path.Combine(_root, "incoming");

        private static void SeedWithOldPackage(string installRoot)
        {
            string staged = PackageLayout.ScaffoldPath(installRoot, PackageLayout.StagedSubfolder);
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "RenegadesLauncher.exe"), "the package that was already here");
        }

        // --------------------------------------------------------------------------------------- the checks

        [Fact]
        public void A_normal_package_extracts_exactly_what_it_ships()
        {
            ExtractReport r = PackageArchive.Extract(GoodZip(), Incoming());

            Assert.True(r.IsValid, string.Join("; ", r.Errors));
            Assert.Equal(7, r.FilesWritten);
            Assert.True(File.Exists(Path.Combine(Incoming(), "RenegadesLauncher.exe")));
            Assert.True(File.Exists(Path.Combine(Incoming(), "RGDLLS", "System.Text.Json.dll")));
        }

        [Fact]
        public void An_entry_that_climbs_out_of_the_folder_is_refused_and_nothing_is_written()
        {
            string zip = Zip("slip.zip",
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
                ("RenegadesSelfUpdater.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("..\\RenegadesLauncher.exe", Encoding.UTF8.GetBytes("not the launcher")),
                ("..\\..\\planted.txt", Encoding.UTF8.GetBytes("planted two levels up")));

            string incoming = Incoming();
            ExtractReport r = PackageArchive.Extract(zip, incoming);

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("escapes the install folder"));

            // The whole point: the refusal happens before the archive is decompressed, so there is no
            // "extracted everything except the bad one".
            Assert.False(File.Exists(Path.Combine(_root, "RenegadesLauncher.exe")),
                "the archive's .. entry reached the parent folder");
            Assert.False(File.Exists(Path.Combine(_root, "..", "planted.txt")));
        }

        [Fact]
        public void A_file_the_launcher_does_not_own_is_refused()
        {
            string zip = Zip("player.zip",
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
                ("user.cfg", Encoding.UTF8.GetBytes("the player's settings")),
                ("launcher-state.json", Encoding.UTF8.GetBytes("{}")));

            ExtractReport r = PackageArchive.Extract(zip, Incoming());

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("user.cfg") && e.Contains("player config"));
            Assert.Contains(r.Errors, e => e.Contains("launcher-state.json"));
        }

        [Fact]
        public void A_package_wrapped_in_a_folder_is_refused_because_it_would_install_nothing()
        {
            // The most likely way a hand-built zip is wrong, and the install would "succeed" with the
            // launcher sitting in a subfolder and the game folder left without one.
            string zip = Zip("wrapped.zip",
                ("publish\\RenegadesLauncher.exe", Pe("launcher")),
                ("publish\\RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("publish\\RenegadesSelfUpdater.exe", Pe("updater")));

            ExtractReport r = PackageArchive.Extract(zip, Incoming());

            Assert.False(r.IsValid);
            // Spelled with the trailing backslash the message carries, because that backslash is the whole
            // point of the sentence: the files are one level down, not at the root.
            Assert.Contains(r.Errors, e => e.Contains("nests every file under \"publish\\\""));
            Assert.Single(r.Errors);
        }

        [Fact]
        public void A_release_that_omits_the_updater_is_refused_at_extraction()
        {
            string zip = Zip("no-updater.zip",
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RGDLLS\\Renegades.Launcher.dll", Pe("dll")));

            ExtractReport r = PackageArchive.Extract(zip, Incoming());

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("RenegadesSelfUpdater.exe"));
        }

        [Fact]
        public void An_entry_named_like_an_executable_that_is_not_one_is_refused()
        {
            // A symbolic link stored in a zip arrives here as a text file holding its target path. The name
            // is launcher-owned, so the allow list lets it through and the install would put a sentence
            // where RenegadesLauncher.exe belongs.
            string zip = Zip("linkish.zip",
                ("RenegadesLauncher.exe", Encoding.UTF8.GetBytes("/Users/builder/wine/drive_c/launcher.exe")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
                ("RGDLLS\\Renegades.Launcher.dll", Encoding.UTF8.GetBytes("symlink target")));

            ExtractReport r = PackageArchive.Extract(zip, Incoming());

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("RenegadesLauncher.exe") && e.Contains("executable header"));
            Assert.Contains(r.Errors, e => e.Contains("Renegades.Launcher.dll"));
        }

        [Fact]
        public void Extraction_refuses_to_write_into_a_folder_that_is_not_empty()
        {
            string incoming = Incoming();
            Directory.CreateDirectory(incoming);
            File.WriteAllText(Path.Combine(incoming, "something-else.txt"), "not ours");

            ExtractReport r = PackageArchive.Extract(GoodZip(), incoming);

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("not empty"));
            Assert.Equal("not ours", File.ReadAllText(Path.Combine(incoming, "something-else.txt")));
        }

        [Fact]
        public void An_entry_that_expands_past_its_cap_is_refused()
        {
            var filler = new byte[200_000];      // compresses to almost nothing, which is the whole trick
            string zip = Zip("bomb.zip",
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
                ("RGDLLS\\huge.dll", filler));

            ExtractReport r = PackageArchive.Extract(zip, Incoming(), maxEntryBytes: 1000);

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("expanded past") || e.Contains("more than a launcher file"));
        }

        [Fact]
        public void An_archive_with_an_absurd_entry_count_is_refused()
        {
            var entries = new List<(string, byte[])>
            {
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
            };
            for (int i = 0; i < 20; i++) entries.Add(("RGDLLS\\d" + i + ".dll", Pe("dll")));

            ExtractReport r = PackageArchive.Extract(Zip("many.zip", entries.ToArray()), Incoming(), maxEntries: 8);

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("more than 8"));
        }

        // --------------------------------------------------------------------------------- the staged folder

        [Fact]
        public void A_promoted_package_replaces_the_old_one_with_no_moment_of_half_a_package()
        {
            SeedWithOldPackage(_root);
            string staged = PackageLayout.ScaffoldPath(_root, PackageLayout.StagedSubfolder);

            ExtractReport r = PackageArchive.Extract(GoodZip(), PackageLayout.ScaffoldPath(_root, PackageLayout.StagedIncomingSubfolder));
            Assert.True(r.IsValid, string.Join("; ", r.Errors));

            PackageArchive.PromoteIncoming(_root);

            Assert.Equal("launcher", File.ReadAllText(Path.Combine(staged, "RenegadesLauncher.exe")).Substring(2));
            Assert.False(Directory.Exists(PackageLayout.ScaffoldPath(_root, PackageLayout.StagedOldSubfolder)),
                "the displaced package should be gone once the new one is in place");
        }

        [Fact]
        public void A_rejected_package_never_reaches_the_folder_the_installer_reads()
        {
            SeedWithOldPackage(_root);
            string staged = PackageLayout.ScaffoldPath(_root, PackageLayout.StagedSubfolder);

            string bad = Zip("bad.zip",
                ("RenegadesLauncher.exe", Pe("launcher")),
                ("RenegadesLauncher.exe.config", Encoding.UTF8.GetBytes("<x/>")),
                ("RenegadesSelfUpdater.exe", Pe("updater")),
                ("profiles\\grim\\saved.txt", Encoding.UTF8.GetBytes("somebody's character")));

            ExtractReport r = PackageArchive.Extract(bad, PackageLayout.ScaffoldPath(_root, PackageLayout.StagedIncomingSubfolder));
            Assert.False(r.IsValid);

            // No PromoteIncoming call: a failed fetch leaves the previous staged package exactly where it
            // was, so the next run still has something sane to work from.
            Assert.Equal("the package that was already here", File.ReadAllText(Path.Combine(staged, "RenegadesLauncher.exe")));
        }

        [Theory]
        [InlineData("staged")]
        [InlineData("staged.incoming")]
        [InlineData("staged.old")]
        [InlineData("download")]
        public void Only_the_folders_this_updater_builds_are_ever_cleared(string name)
        {
            string folder = PackageLayout.ScaffoldPath(_root, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "x.txt"), "ours");

            PackageArchive.ClearScaffold(_root, name);

            Assert.False(Directory.Exists(folder));
        }

        [Theory]
        [InlineData("..")]
        [InlineData("profiles")]
        [InlineData("RGDLLS")]
        [InlineData("update")]
        [InlineData("")]
        public void Clearing_a_folder_that_is_not_one_of_ours_is_refused_outright(string name)
        {
            // "staged" is a name a player may use for something else entirely, and a cleanup that deletes
            // "a folder called staged" is a cleanup that eats their data. The only names this accepts are
            // the scaffold this class creates, and the path is rebuilt rather than taken from a caller.
            Assert.Throws<ArgumentException>(() => PackageArchive.ClearScaffold(_root, name));
        }

        [Fact]
        public void The_staging_note_lives_beside_the_staged_folder_not_inside_it()
        {
            // Anything inside update\staged would be enumerated as a package entry and reported as a file
            // the launcher does not own.
            PackageArchive.WriteStagingMarker(_root, "v1.4.0");

            // The claim is about location, so say the location directly rather than reaching it through a
            // sibling folder and a "..".
            string marker = Path.Combine(_root, PackageLayout.StagingFolder, PackageLayout.StagingMarkerFile);

            Assert.True(File.Exists(marker));
            Assert.Contains("RenegadesSelfUpdater.exe", File.ReadAllText(marker));
            Assert.Contains("v1.4.0", File.ReadAllText(marker));

            string staged = PackageLayout.ScaffoldPath(_root, PackageLayout.StagedSubfolder);
            Directory.CreateDirectory(staged);
            PackageArchive.WriteStagingMarker(_root, "v1.4.1");
            foreach (string f in Directory.EnumerateFiles(staged))
                Assert.False(f.EndsWith(PackageLayout.StagingMarkerFile, StringComparison.Ordinal));
        }

        [Fact]
        public void The_scaffold_paths_are_always_under_the_update_folder()
        {
            string p = PackageLayout.ScaffoldPath(@"C:\Games\SWGEmuRenegades", PackageLayout.StagedSubfolder);
            Assert.Equal(@"C:\Games\SWGEmuRenegades\update\staged", p);
        }
    }
}
