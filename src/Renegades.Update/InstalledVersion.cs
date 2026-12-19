using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace Renegades.Update
{
    /// <summary>
    /// What a file on disk says its own version is.
    ///
    /// <see cref="Version"/> is null when the file did not report one at all, which is NOT the same
    /// fact as version 0.0.0 - and the difference is what an update decision turns on. An install whose
    /// version cannot be read must be offered the update (that is how a broken install gets fixed);
    /// an install that genuinely is current must not be (that is how an update loop starts). Folding
    /// "unknown" into a plausible-looking zero loses both cases at once.
    /// </summary>
    public sealed class VersionRead
    {
        public string FilePath { get; }

        /// <summary>The version string exactly as the file reported it, for a log line a human can read.</summary>
        public string RawVersion { get; } = string.Empty;

        public ReleaseVersion? Version { get; }

        /// <summary>Why nothing could be read. Null when a version was found.</summary>
        public string? Error { get; }

        public bool IsKnown => Version != null;

        internal VersionRead(string filePath, string raw, ReleaseVersion? version, string? error)
        {
            FilePath = filePath; RawVersion = raw ?? string.Empty; Version = version; Error = error;
        }

        /// <summary>One line that says what this is, including when it cannot say.</summary>
        public string Describe()
        {
            if (IsKnown) return Version!.ToString();
            return "unknown (" + (Error ?? "no version recorded in " + Path.GetFileName(FilePath)) + ")";
        }

        public override string ToString() => Describe();
    }

    /// <summary>
    /// Reads the version a built program carries, from the FILE rather than from a state file.
    ///
    /// Why the file is the only honest source: <c>launcher-state.json</c> records what the patch engine
    /// believes it applied, and it is written by a different program at a different moment. A state file
    /// can say a swap succeeded that did not, and a launcher that trusts it will report itself current
    /// while running an exe that is not the one that was planned. Reading the bytes on disk is the same
    /// discipline as hashing a downloaded blob instead of trusting the name it was saved under.
    /// </summary>
    public static class InstalledVersion
    {
        /// <summary>
        /// The path of the exe this process is actually running as.
        ///
        /// Not <c>Assembly.GetExecutingAssembly().Location</c>: inside this library that names
        /// Renegades.Update.dll, not the launcher or the updater, and a program that asks the wrong
        /// question about its own version gets an answer that looks plausible. The process's main module
        /// is the file Windows loaded, which is the file whose lock and version matter.
        /// </summary>
        public static string? OwnExecutablePath()
        {
            try
            {
                using (Process self = Process.GetCurrentProcess())
                {
                    string? path = null;
                    try { path = self.MainModule != null ? self.MainModule.FileName : null; }
                    catch (Exception) { /* restricted token, or a 32/64 mismatch on a remote session */ }

                    if (!string.IsNullOrEmpty(path) && File.Exists(path!)) return path;

                    // Last resort, and only because an empty answer means "we cannot tell you which
                    // version you are running": the entry assembly's location is right for an ordinary
                    // .NET Framework exe launched from disk, which is exactly what this ships as.
                    string loc = Assembly.GetEntryAssembly() != null ? Assembly.GetEntryAssembly()!.Location : string.Empty;
                    return string.IsNullOrEmpty(loc) ? null : loc;
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The version of the exe this process is running as. Never throws; a program that cannot name
        /// its own version still has to be able to start.
        /// </summary>
        public static VersionRead ReadSelf()
        {
            string? path = OwnExecutablePath();
            if (string.IsNullOrEmpty(path))
                return new VersionRead(string.Empty, string.Empty, null, "could not determine which executable this is");
            return Read(path!);
        }

        /// <summary>
        /// The version stamped into a specific file. Safe to call on anything: a missing file, a text
        /// file and a PE built without version resources all come back as "not known" with a reason,
        /// because <c>FileVersionInfo</c> does not throw on those, it just reports nothing - and a
        /// caller that reads "nothing" as 0.0.0 will decide an install is ancient or current based on
        /// which way the comparison was written.
        /// </summary>
        public static VersionRead Read(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return new VersionRead(filePath ?? string.Empty, string.Empty, null, "no path given");

            bool exists;
            try { exists = File.Exists(filePath); }
            catch (Exception ex) { return new VersionRead(filePath, string.Empty, null, "could not look at " + filePath + ": " + ex.Message); }

            if (!exists)
                return new VersionRead(filePath, string.Empty, null, "the file is not there: " + filePath);

            string file = string.Empty, product = string.Empty;
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(filePath);
                file = info.FileVersion ?? string.Empty;
                product = info.ProductVersion ?? string.Empty;
            }
            catch (Exception ex)
            {
                return new VersionRead(filePath, string.Empty, null, "no version could be read from it: " + ex.Message);
            }

            // FileVersion first: it is the numeric one the SDK stamps and it carries no source-revision
            // metadata. ProductVersion is the fallback because it is the one a human sometimes edits,
            // and ReleaseVersion strips the "+<commit>" suffix an SDK build appends to it.
            if (ReleaseVersion.TryParse(file, out ReleaseVersion? v) && v != null)
                return new VersionRead(filePath, file, v, null);

            if (ReleaseVersion.TryParse(product, out ReleaseVersion? pv) && pv != null)
                return new VersionRead(filePath, product, pv, null);

            string said = file.Length > 0 ? file : product;
            return new VersionRead(filePath, said, null,
                said.Length == 0 ? "no version recorded in " + Path.GetFileName(filePath)
                                 : "\"" + said + "\" is not a version this launcher can compare");
        }
    }
}
