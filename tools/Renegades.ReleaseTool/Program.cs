using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Renegades.Update;

namespace Renegades.ReleaseTool
{
    /// <summary>
    /// Turns a finished build into the zip a GitHub release of this project has to contain.
    ///
    /// The reason this is a program and not a couple of commands in a script is that "make a zip of the
    /// build folder" is easy and WRONG in four different ways, and every one of them is invisible until
    /// a player's update fails:
    ///
    ///   - the zip has to have the names the updater asks GitHub for, which are spelled in
    ///     <see cref="ReleaseFeed"/> and nowhere else. This program gets them from there.
    ///   - the zip has to contain exactly what the updater is allowed to write. It runs the updater's own
    ///     <see cref="PackageArchive.Validate"/> over the archive it just wrote, so a package that the
    ///     updater would refuse never leaves this machine.
    ///   - everything in it has to carry the version the release is named after. A zip uploaded under
    ///     tag v1.0.2 whose files report 1.0.1 offers players the same update for ever: they install it,
    ///     the launcher still says 1.0.1, and the next start offers 1.0.2 again. That loop is the worst
    ///     failure this project can ship, and it is the one a hand-made zip falls into.
    ///   - the two copies of Renegades.Update.dll (the launcher's in RGDLLS\, the updater's at the root)
    ///     have to be the same build, or the two programs disagree about what an update may do.
    ///
    /// It does not build, does not bump the version, and does not touch git. The script next to this
    /// project does those things and then calls this one.
    /// </summary>
    public static class Program
    {
        /// <summary>
        /// The assemblies this solution builds. Only these are checked against the release version: the
        /// other dlls in RGDLLS\ come from NuGet and carry their own versions, which is normal and is not
        /// this release's business.
        /// </summary>
        private static readonly string[] OwnAssemblyNames =
        {
            "RenegadesLauncher", "Renegades.Patching", "Renegades.Update", "RenegadesSelfUpdater",
        };

        /// <summary>One file in the package: where it came from, and the name a player will see.</summary>
        private sealed class Shipped
        {
            public string Entry = string.Empty;
            public string Source = string.Empty;
        }

        public static int Main(string[] args)
        {
            string? version = null;
            string? root = null;
            string? outDir = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--version": version = Value(args, ref i); break;
                    case "--root": root = Value(args, ref i); break;
                    case "--out": outDir = Value(args, ref i); break;
                    case "--help":
                    case "-h":
                        Usage();
                        return 0;
                    default:
                        Fail("I do not know the option \"" + args[i] + "\".");
                        Usage();
                        return 1;
                }
            }

            if (version == null)
            {
                Fail("--version is required: the number the release is named after, like 1.0.1.");
                Usage();
                return 1;
            }

            if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"))
            {
                Fail("\"" + version + "\" is not a version this project releases with. Use three numbers: 1.0.1.");
                return 1;
            }

            string tag = "v" + version;
            if (!ReleaseFeed.IsSafeTag(tag, out string whyNot))
            {
                Fail("the tag \"" + tag + "\" is not one the updater can fetch: " + whyNot + ".");
                return 1;
            }

            string repo = root ?? FindRepoRoot();
            if (!Directory.Exists(repo))
            {
                Fail("I could not find the repository. Pass --root <folder>.");
                return 1;
            }

            // Where the package is going, settled before anything can fail. A refusal that leaves an older
            // package of the same name sitting in dist\ has to say so: "RenegadesLauncher-v1.0.1.zip is
            // right there" and "RenegadesLauncher-v1.0.1.zip from a build that was not this one" look the
            // same in a folder listing, and only one of them is safe to upload.
            string dist = outDir ?? Path.Combine(repo, "dist");
            string zipName = ReleaseFeed.ZipAssetName(tag);
            string shaName = ReleaseFeed.Sha256AssetName(tag);
            string zipPath = Path.Combine(dist, zipName);
            string shaPath = Path.Combine(dist, shaName);

            int Refuse()
            {
                if (File.Exists(zipPath))
                {
                    Console.Error.WriteLine("note: " + zipName + " is still in that folder from an earlier run. It was "
                                            + "not made from this build, so do not upload it.");
                }
                return 1;
            }

            // -------------------------------------------------------------------------------- version
            //
            // The whole solution is stamped from one number in Directory.Build.props. If that number and
            // the release number disagree, either the build was stamped by hand or the wrong zip is being
            // uploaded under this tag. Both end with a player offered an update that never sticks, so the
            // check is here rather than in the script that normally sets both.
            string propsPath = Path.Combine(repo, "Directory.Build.props");
            string? propsVersion = ReadPropsVersion(propsPath);
            if (propsVersion is null)
            {
                Fail("I could not read <Version> from " + propsPath + ". That file is where the whole solution's "
                     + "version lives, and this tool needs it to be sure the zip matches its release.");
                return Refuse();
            }
            if (propsVersion != version)
            {
                Fail("Directory.Build.props says " + propsVersion + ", but this package is for " + version + ". "
                     + "Whatever is in bin\\ was built as " + propsVersion + ", so it would be uploaded under the "
                     + "wrong tag. Run release.ps1, which writes the new number and builds again.");
                return Refuse();
            }

            // -------------------------------------------------------------------------------- inputs
            string launcherOut = Path.Combine(repo, "bin", "Release");
            string updaterOut = Path.Combine(repo, "src", "Renegades.SelfUpdater", "bin", "Release", "net48");

            if (!File.Exists(Path.Combine(launcherOut, PackageLayout.LauncherExe)))
            {
                Fail("there is no " + PackageLayout.LauncherExe + " in " + launcherOut + ". Build first "
                     + "(dotnet build -c Release), or run release.ps1.");
                return Refuse();
            }
            if (!File.Exists(Path.Combine(updaterOut, PackageLayout.UpdaterExe)))
            {
                Fail("there is no " + PackageLayout.UpdaterExe + " in " + updaterOut + ". Without it a release "
                     + "can update the launcher but nothing can ever update itself, so it is not a release.");
                return Refuse();
            }

            var files = new List<Shipped>();
            var notes = new List<string>();

            Add(files, launcherOut, PackageLayout.LauncherExe);
            Add(files, launcherOut, PackageLayout.LauncherConfig);

            string rgdlls = Path.Combine(launcherOut, PackageLayout.DependencyFolder);
            if (!Directory.Exists(rgdlls))
            {
                Fail("there is no " + PackageLayout.DependencyFolder + "\\ folder in " + launcherOut
                     + ". The launcher's dependencies belong there; a build that left them beside the exe is a "
                     + "build this package cannot describe.");
                return Refuse();
            }
            foreach (string dll in Directory.GetFiles(rgdlls, "*.dll").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                files.Add(new Shipped { Entry = PackageLayout.DependencyFolder + "/" + Path.GetFileName(dll), Source = dll });

            // Anything else in RGDLLS\ is a file the updater would refuse, and a package built by this tool
            // is never supposed to reach that refusal. Saying so here keeps the answer "what is in the zip"
            // the same as the answer "what is in the folder".
            foreach (string extra in Directory.GetFiles(rgdlls).Where(f => !f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                notes.Add(Path.GetFileName(extra) + " is in " + PackageLayout.DependencyFolder + "\\ but is not a dll, "
                          + "so it is not in the package. If it belongs there, the allow list in PackageLayout is what has to change.");

            if (!files.Any(f => f.Source.StartsWith(rgdlls, StringComparison.OrdinalIgnoreCase)))
            {
                Fail("there are no dlls in " + rgdlls + ". The launcher needs " + PackageLayout.DependencyFolder
                     + "\\ to hold its dependencies, so an empty one means the build did not finish.");
                return Refuse();
            }

            Add(files, updaterOut, PackageLayout.UpdaterExe);
            Add(files, updaterOut, PackageLayout.UpdaterConfig);
            foreach (string rootDll in PackageLayout.UpdaterRootDlls) Add(files, updaterOut, rootDll);

            var missing = files.Where(f => !File.Exists(f.Source)).ToList();
            if (missing.Count > 0)
            {
                foreach (Shipped m in missing) Fail("there is no " + Path.GetFileName(m.Source) + " in " + Path.GetDirectoryName(m.Source));
                Fail("Build first (dotnet build -c Release), or run release.ps1.");
                return Refuse();
            }

            // -------------------------------------------------------------------------------- checks
            var problems = new List<string>();
            CheckStampedVersion(files, version, problems);
            CheckTwinCopies(files, problems);

            if (problems.Count > 0)
            {
                Fail("the build does not match the release it would be uploaded under:");
                foreach (string p in problems) Console.Error.WriteLine("  - " + p);
                Fail("Nothing was written to dist\\. A package whose files disagree with its tag offers players the "
                     + "same update every time they start, so it must not be published.");
                return Refuse();
            }

            // -------------------------------------------------------------------------------- output
            Directory.CreateDirectory(dist);

            string digest;
            try
            {
                WriteZip(zipPath, files);
                digest = Hashing.Sha256File(zipPath);
                // The sha256sum spelling: digest, two spaces, the file it describes, and a plain \n rather
                // than Windows' \r\n. The updater finds the digest by shape and takes either, but this file
                // is also read by ordinary checksum tools - certutil, sha256sum, a browser extension - and a
                // CRLF is how those start reporting "no properly formatted lines" about a release that is
                // fine. Naming the right file beside the digest is what lets a publisher tell whether the two
                // assets belong together; a checksum line naming some other file gets a note in the player's
                // log instead.
                File.WriteAllText(shaPath, digest + "  " + zipName + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                // A zip that stopped halfway is not a package, and a half-written one in dist\ is precisely
                // the file that gets uploaded by mistake - it has the right name and a plausible size.
                try { File.Delete(zipPath); File.Delete(shaPath); } catch (Exception) { }
                Fail("could not write " + zipName + ": " + ex.Message);
                return Refuse();
            }

            // The check the updater itself will run. If this fails, the tool - not a player - got it wrong.
            PackageReport report = PackageArchive.Validate(zipPath, requireUpdater: true);
            foreach (string w in report.Warnings) Console.WriteLine("  note    " + w);
            if (!report.IsValid)
            {
                Fail("the updater would refuse this package:");
                foreach (string e in report.Errors) Console.Error.WriteLine("  - " + e);
                try { File.Delete(zipPath); File.Delete(shaPath); } catch (Exception) { }
                Fail("Nothing was left in dist\\. This is a fault in the packaging, not in the build; report it.");
                return Refuse();
            }

            Console.WriteLine("packed " + zipName + " (" + files.Count + " files, "
                              + ReleaseDownloader.HumanBytes(new FileInfo(zipPath).Length) + ")");
            foreach (Shipped f in files) Console.WriteLine("  " + f.Entry);
            Console.WriteLine();
            Console.WriteLine("sha256 " + digest);
            Console.WriteLine();
            // The two names spelled here and nowhere else on the machine. The script reads them back off
            // these lines instead of building them again, so "what the release must contain" stays a fact
            // with one home in ReleaseFeed, and a person following the script's instructions cannot be
            // told to upload a name the updater never asks for.
            Console.WriteLine("asset   " + zipPath);
            Console.WriteLine("asset   " + shaPath);
            Console.WriteLine();
            foreach (string n in notes) Console.WriteLine("  note    " + n);
            return 0;
        }

        // ------------------------------------------------------------------------------------ checks

        /// <summary>
        /// Every assembly this solution built has to report the release's version, twice over: once as its
        /// assembly version, which is what the launcher uses to find its dlls at startup, and once as its
        /// file version, which is the number the launcher shows the player and the updater compares against
        /// the newest release.
        /// </summary>
        private static void CheckStampedVersion(List<Shipped> files, string version, List<string> problems)
        {
            foreach (Shipped f in files)
            {
                string name = Path.GetFileName(f.Source);
                string stem = Path.GetFileNameWithoutExtension(name);
                if (!OwnAssemblyNames.Contains(stem, StringComparer.OrdinalIgnoreCase)) continue;

                // Assembly version: a launcher at 1.0.2 loading a Renegades.Patching stamped 1.0.1 does not
                // run at all, which is a far worse symptom than an update that never finishes.
                Version? assemblyVersion = null;
                try { assemblyVersion = AssemblyName.GetAssemblyName(f.Source).Version; }
                catch (Exception ex) { problems.Add(name + " could not be read as an assembly (" + ex.Message + ")"); }

                if (assemblyVersion != null)
                {
                    string got = assemblyVersion.Major + "." + assemblyVersion.Minor + "." + assemblyVersion.Build;
                    if (got != version)
                        problems.Add(name + " was built as " + got + ", not " + version + " (its assembly version)");
                }

                // File version: the number on the launcher's own window, and the number the update check
                // reads off disk. If this lags the tag, the update is offered again on the next start.
                try
                {
                    FileVersionInfo info = FileVersionInfo.GetVersionInfo(f.Source);
                    string? fileVersion = info.FileVersion;
                    if (string.IsNullOrWhiteSpace(fileVersion))
                    {
                        problems.Add(name + " reports no file version at all, so an install of it cannot be "
                                     + "recognised as this release");
                    }
                    else if (FirstThree(fileVersion!) != version)
                    {
                        problems.Add(name + " reports file version " + fileVersion + " on disk, not " + version
                                     + ". A player who installs it will be offered " + version + " again.");
                    }
                }
                catch (Exception ex)
                {
                    problems.Add(name + " could not be read for its file version (" + ex.Message + ")");
                }
            }
        }

        /// <summary>
        /// The launcher reads its copy of Renegades.Update.dll from RGDLLS\ and the updater reads its copy
        /// from the install root - two files so that neither locks a dll inside the folder it is swapping.
        /// Two copies is only safe while they are the same build. If they drift, the program deciding what
        /// may be written to a player's folder and the program doing the writing disagree.
        /// </summary>
        private static void CheckTwinCopies(List<Shipped> files, List<string> problems)
        {
            foreach (string rootDll in PackageLayout.UpdaterRootDlls)
            {
                Shipped? atRoot = files.FirstOrDefault(f =>
                    string.Equals(f.Entry, rootDll, StringComparison.OrdinalIgnoreCase));
                Shipped? inRgdlls = files.FirstOrDefault(f =>
                    string.Equals(f.Entry, PackageLayout.DependencyFolder + "/" + rootDll, StringComparison.OrdinalIgnoreCase));

                if (atRoot is null || inRgdlls is null) continue;   // absence is reported by the layout above

                if (!Hashing.FilesMatch(atRoot.Source, inRgdlls.Source))
                {
                    problems.Add(rootDll + " exists twice in the package, as it must, but the two copies are not "
                                 + "the same build. The launcher and the updater would then disagree about the rules.");
                }
            }
        }

        // ------------------------------------------------------------------------------------ writing

        private static void WriteZip(string zipPath, List<Shipped> files)
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);

            using (var stream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (Shipped f in files)
                {
                    // Forward slashes, because they are what the zip format stores and what the updater's
                    // validator reads. A backslash in an entry name is a name some unpackers turn into a
                    // folder and others turn into a file with a backslash in it.
                    ZipArchiveEntry entry = zip.CreateEntry(f.Entry, CompressionLevel.Optimal);
                    using (Stream source = File.OpenRead(f.Source))
                    using (Stream target = entry.Open())
                        source.CopyTo(target);
                }
            }
        }

        // ----------------------------------------------------------------------------------- helpers

        private static void Add(List<Shipped> files, string folder, string name)
            => files.Add(new Shipped { Entry = name, Source = Path.Combine(folder, name) });

        private static string? ReadPropsVersion(string propsPath)
        {
            if (!File.Exists(propsPath)) return null;
            Match m = Regex.Match(File.ReadAllText(propsPath), @"<Version>([^<]*)</Version>");
            if (!m.Success) return null;
            string v = m.Groups[1].Value.Trim();
            return v.Length == 0 ? null : v;
        }

        /// <summary>"1.4.0.0" and "1.4.0" and "1.4" all say the same thing about a release; this compares that.</summary>
        private static string FirstThree(string version)
        {
            string[] parts = version.Split('.');
            var taken = new List<string>();
            for (int i = 0; i < 3; i++) taken.Add(i < parts.Length && parts[i].Length > 0 ? parts[i] : "0");
            return string.Join(".", taken);
        }

        private static string? Value(string[] args, ref int i)
        {
            if (i + 1 >= args.Length) { Fail("\"" + args[i] + "\" needs a value."); return null; }
            i++;
            return args[i];
        }

        private static string FindRepoRoot()
        {
            // Walking up from wherever this exe happens to be, rather than trusting the current folder:
            // the script calls it from the repository root, and a person calling it by hand might not.
            DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "RenegadesLauncher.slnx"))) return dir.FullName;
                dir = dir.Parent;
            }
            return Directory.GetCurrentDirectory();
        }

        private static void Fail(string message) => Console.Error.WriteLine(message);

        private static void Usage()
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("  Renegades.ReleaseTool --version <major.minor.patch> [--root <repo>] [--out <folder>]");
            Console.Error.WriteLine();
            Console.Error.WriteLine("  Writes <repo>\\dist\\RenegadesLauncher-v<version>.zip and its .sha256 from the");
            Console.Error.WriteLine("  finished Release build. Normally called by release.ps1.");
        }
    }
}
