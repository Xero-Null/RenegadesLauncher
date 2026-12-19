using System;
using System.Diagnostics;

namespace Renegades.Update
{
    /// <summary>
    /// Which running processes mean "a Renegades client is playing right now".
    ///
    /// This lives here, in the library both the launcher and the updater reference, for the same reason
    /// the install lock's name derivation does: two programs have to agree on the answer and nothing
    /// warns you when they stop agreeing. If the updater used a different list, it could relaunch the
    /// launcher on top of a playing client, or refuse to relaunch for a process name that stopped
    /// existing three patches ago.
    /// </summary>
    public static class GameProcess
    {
        /// <summary>Process names (without .exe) that mean a client is in-game.</summary>
        public static readonly string[] Names = { "SWGEmu", "SwgClient_r", "SWGEmu_Renegades" };

        /// <summary>Name of the game process that is running, or null when none of them are.</summary>
        public static string? Running()
        {
            foreach (string name in Names)
            {
                Process[] found = Process.GetProcessesByName(name);
                bool any = found.Length > 0;
                foreach (Process p in found) p.Dispose();
                if (any) return name;
            }
            return null;
        }
    }
}
