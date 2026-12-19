using System;
using System.IO;

namespace Renegades.Update
{
    /// <summary>
    /// Whether this program is allowed to write the install folder at all.
    ///
    /// The check lives here because the launcher and the updater both need it, and they must give the
    /// player the same answer and the same advice. "Move the game somewhere you own" is a policy, not a
    /// detail: if the updater decided the answer was "run me as administrator instead", the launcher's
    /// whole no-elevation design - which is why it can write its own folder without a UAC prompt for
    /// every patch - would quietly stop being true.
    /// </summary>
    public static class InstallAccess
    {
        /// <summary>
        /// True when the folder can be written. The probe file is written and deleted rather than
        /// inferred from ACLs, because the question is "will these writes work on this machine as this
        /// user", and ACL arithmetic gets that wrong for inherited permissions, read-only attributes and
        /// network shares.
        /// </summary>
        public static bool IsWritable(string installRoot, out string? error)
        {
            error = null;
            string probe = Path.Combine(installRoot, ".renegades-write-test");
            try
            {
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "this folder is not writable by your user account: " + installRoot
                        + ". Move the game somewhere you own (for example C:\\Games\\SWGEmuRenegades)"
                        + " rather than running the launcher as administrator.";
                return false;
            }
            catch (Exception ex)
            {
                error = "could not write to " + installRoot + ": " + ex.Message;
                return false;
            }
        }
    }
}
