using System;
using System.Collections.Generic;
using Xunit;

namespace Renegades.Update.Tests
{
    /// <summary>
    /// A package is refused here or it writes into a player's game folder. Everything on this list is
    /// a way an update can damage an install that the swap code would otherwise discover halfway
    /// through, with the old files already gone.
    /// </summary>
    public class PackageValidatorTests
    {
        /// <summary>
        /// Exactly what a build produces, so the layout the tests approve is the layout the release tool
        /// ships. That
        /// includes the updater's own .config and its ROOT-level copy of Renegades.Update.dll - the
        /// updater loads that dll, and a dll loaded from RGDLLS is a dll the updater cannot rename while
        /// it is swapping RGDLLS.
        /// </summary>
        private static readonly string[] GoodPackage =
        {
            "RenegadesLauncher.exe",
            "RenegadesLauncher.exe.config",
            "RenegadesSelfUpdater.exe",
            "RenegadesSelfUpdater.exe.config",
            "Renegades.Update.dll",
            "RGDLLS/Renegades.Patching.dll",
            "RGDLLS/Renegades.Update.dll",
            "RGDLLS/System.Text.Json.dll",
        };

        private static PackageReport Check(IEnumerable<string> entries, bool requireUpdater = true)
            => PackageValidator.Validate(entries, requireUpdater);

        [Fact]
        public void A_package_in_the_shipped_layout_is_accepted()
        {
            PackageReport r = Check(GoodPackage);
            Assert.True(r.IsValid, r.ToString());
        }

        [Fact]
        public void A_launcher_only_package_is_fine_when_the_updater_is_not_required()
        {
            var entries = new List<string>(GoodPackage);
            entries.Remove("RenegadesSelfUpdater.exe");

            Assert.True(Check(entries, requireUpdater: false).IsValid);

            // ...and the same package is a refusal when the caller asked for the updater, because
            // silently shipping no updater is how an install loses the ability to update again.
            Assert.False(Check(entries, requireUpdater: true).IsValid);
        }

        [Fact]
        public void A_zip_that_nests_everything_in_a_folder_is_refused_rather_than_half_installed()
        {
            // This is the most likely way a hand-built zip is wrong. The extract would "succeed" and
            // leave the game folder with no launcher at its root and a mysterious subfolder in it.
            var nested = new List<string>();
            foreach (string e in GoodPackage) nested.Add("publish/" + e);

            PackageReport r = Check(nested);
            Assert.False(r.IsValid);

            // Not merely "the word publish appears somewhere in the errors" - every refusal names its entry,
            // so a loose assertion here passes even when the one sentence a builder needs is never produced.
            Assert.Contains(r.Errors, e => e.Contains("nests every file under \"publish\\"));
            Assert.Single(r.Errors);
        }

        [Fact]
        public void RGDLLS_is_the_one_folder_allowed_to_be_nested()
        {
            // A wrapper check that is not told about RGDLLS rejects every correct package, so the
            // exception is asserted directly rather than assumed by the passing test above.
            var entries = new List<string> { "RenegadesLauncher.exe", "RenegadesLauncher.exe.config", "RGDLLS/a.dll" };
            PackageReport r = Check(entries, requireUpdater: false);
            Assert.True(r.IsValid, r.ToString());
        }

        [Theory]
        [InlineData("renegades.tre")]                    // game content
        [InlineData("swgemu_live.cfg")]                  // a generated game config
        [InlineData("user.cfg")]                         // player settings
        [InlineData("profiles/main/pref_options.txt")]   // a player profile
        [InlineData("launcher-state.json")]              // the patch engine's state
        [InlineData("launcher_background.png")]          // the player's own skin
        [InlineData("SomeOtherGame.exe")]                // an exe this launcher does not own
        [InlineData("Renegades.Patching.dll")]           // a dll outside RGDLLS
        [InlineData("RGDLLS/nested/deep.dll")]           // RGDLLS is flat by construction
        [InlineData("RGDLLS/tool.exe")]                  // not a dll
        [InlineData("update/staged/x.dll")]              // the updater's own staging area
        public void Anything_not_launcher_owned_is_refused_by_name(string entry)
        {
            var entries = new List<string>(GoodPackage) { entry };
            PackageReport r = Check(entries);

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains(entry.Replace('/', '\\')));
        }

        [Theory]
        [InlineData("../RenegadesLauncher.exe")]
        [InlineData("RGDLLS/../../evil.dll")]
        [InlineData("/absolute/path.dll")]
        [InlineData("\\server\\share\\x.dll")]
        [InlineData("C:/Windows/system.dll")]
        public void A_package_entry_cannot_write_outside_the_install_folder(string entry)
        {
            PackageReport r = Check(new[] { entry });
            Assert.False(r.IsValid);
        }

        [Theory]
        [InlineData("RGDLLS/Foo.dll", "RGDLLS/foo.dll")]
        [InlineData("RenegadesLauncher.exe", "RENEGADESLAUNCHER.EXE")]
        public void The_same_file_named_twice_is_refused(string a, string b)
        {
            // Windows resolves those to one file, so which copy wins would depend on the order the
            // archive happens to store them in. A build that is nondeterministic is a bug report that
            // is unreproducible.
            var entries = new List<string>(GoodPackage) { a, b };
            PackageReport r = Check(entries);

            Assert.False(r.IsValid);
            Assert.Contains(r.Errors, e => e.Contains("twice"));
        }

        [Fact]
        public void A_package_without_the_exe_or_without_its_config_is_refused()
        {
            Assert.Contains(Check(new[] { "RGDLLS/a.dll" }).Errors, e => e.Contains("RenegadesLauncher.exe"));

            // The .config holds the binding redirects and cannot live anywhere else, so shipping an
            // exe without it produces a launcher that dies on startup on some machines.
            PackageReport noConfig = Check(new[] { "RenegadesLauncher.exe", "RenegadesSelfUpdater.exe" });
            Assert.False(noConfig.IsValid);
            Assert.Contains(noConfig.Errors, e => e.Contains("binding redirects"));
        }

        [Fact]
        public void The_two_named_config_files_are_allowed_and_no_other_one_is()
        {
            // Named, not "anything ending in .config". The launcher's config holds its binding
            // redirects, so a package that ships a differently-spelled config next to the exe has found a
            // way to change how the launcher loads, and a game folder full of .cfg and .config files means
            // the extension is not a permission slip.
            Assert.True(PackageLayout.IsLauncherOwnedPath(PackageLayout.UpdaterConfig));
            Assert.True(Check(GoodPackage).IsValid, Check(GoodPackage).ToString());

            foreach (string name in new[] { "RenegadesLauncher.config", "RenegadesSelfUpdater.config",
                                            "RGDLLS\\RenegadesLauncher.exe.config", "SWGEmu.config" })
            {
                Assert.False(PackageLayout.IsLauncherOwnedPath(name), name);
                var entries = new List<string>(GoodPackage) { name };
                PackageReport r = Check(entries);
                Assert.False(r.IsValid, name + " was accepted");
                Assert.Contains(r.Errors, e => e.Contains("binding redirects"));
            }
        }

        [Fact]
        public void Our_own_old_and_new_names_are_cleanable_and_nobody_elses_are()
        {
            // The swap creates X.old and X.new names for files it could not overwrite, and the cleanup has
            // to be able to delete them - which means the allow list alone is not enough, because
            // "Renegades.Update.dll.old" is not on it. Found by running the updater against a real install:
            // it swapped itself and then reported it would not remove its own leftovers.
            foreach (string ours in new[] { "Renegades.Update.dll.old", "RenegadesSelfUpdater.exe.old",
                                            "RenegadesLauncher.exe.new", "RGDLLS\\Renegades.Patching.dll.old" })
                Assert.True(PackageLayout.IsOwnBackupPath(ours), ours);

            // Stripping the suffix has to land on a launcher-owned name first. A game folder is full of
            // .old files - the client's own updater leaves them behind - and none of them are ours to delete.
            foreach (string notOurs in new[] { "SWGEmu.exe.old", "Mss32.dll.old", "user.cfg.old",
                                               "profiles\\grim.old", "launcher-state.json.old",
                                               "RenegadesLauncher.exe", "RGDLLS\\Renegades.Patching.dll" })
                Assert.False(PackageLayout.IsOwnBackupPath(notOurs), notOurs);

            // And the cleanup allowance does not leak into what a package may WRITE: an archive carrying a
            // .old file is still a refusal, because that is not a swap leftover, it is a build mistake.
            var entries = new List<string>(GoodPackage) { "RenegadesLauncher.exe.old" };
            Assert.False(Check(entries).IsValid);
        }

        [Fact]
        public void An_empty_archive_is_a_refusal_not_a_no_op()
        {
            // Zero entries means "install nothing", which the swap would report as success. It means
            // the download was wrong, and the player needs to hear that.
            Assert.False(Check(Array.Empty<string>()).IsValid);
            Assert.False(Check(new[] { "", "  ", "just/a/dir/" }).IsValid);
        }
    }
}
