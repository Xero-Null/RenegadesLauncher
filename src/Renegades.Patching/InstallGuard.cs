using Renegades.Update;

namespace Renegades.Patching
{
    /// <summary>
    /// The two things that must be true before an install is touched at all.
    ///
    /// * One patcher per install. Two launchers applying the same plan race on the same .part files and
    ///   the same File.Replace calls; the loser gets "file in use" errors against a file the winner just
    ///   committed, and either can record a build the other did not apply. The mutex is keyed to the
    ///   install path, not to the program, so two copies of the launcher in two game folders are fine.
    /// * The game not running. Patching a client that is loading a .tre gives the player a corrupt
    ///   session and us a sharing violation halfway through a 163 MB replace. The old launcher did not
    ///   check, which is why "it patched while I was in-game" was a class of broken install.
    ///
    /// Both are advisory in one direction only: we can refuse to start, and we can refuse to patch, but
    /// nothing here stops another program from writing to the folder. That is not a gap to close - the
    /// player owns their own folder.
    /// </summary>
    public static class InstallGuard
    {
        /// <summary>
        /// The list lives in Renegades.Update.GameProcess, for the same reason the mutex name does: the
        /// updater has to give the same answer about whether a client is in-game, and it cannot reference
        /// this assembly. Kept here as a pass-through so existing callers are unchanged.
        /// </summary>
        public static string[] GameProcessNames => GameProcess.Names;

        // The handle is deliberately kept for the process lifetime and never disposed: disposing it
        // would release the lock while this process is still patching.
        private static InstallLockHandle? _handle;

        /// <summary>
        /// The name comes from Renegades.Update.InstallLock, not from here. The updater takes the same
        /// lock to keep a swap from happening underneath a patch apply, and it cannot reference this
        /// assembly (a dependency it loads is a dll it then cannot replace), so the derivation lives in
        /// the one library both of them can reference.
        /// </summary>
        public static string MutexNameFor(string gameRoot) => InstallLock.NameFor(gameRoot);

        /// <summary>
        /// Takes the single-instance lock for this install. Returns false if another launcher - or the
        /// updater - already holds it.
        /// </summary>
        public static bool TryTakeInstanceLock(string gameRoot)
        {
            if (_handle != null) return true;

            _handle = InstallLockHandle.TryAcquire(gameRoot, out string? error);
            if (_handle == null) return false;

            LastError = error;
            return true;
        }

        public static string? LastError { get; private set; }

        /// <summary>Name of the game process that is running, or null if none of them are.</summary>
        public static string? RunningGameProcess() => GameProcess.Running();

        /// <summary>
        /// True when the launcher can write where it has to write. A fresh install under Program Files
        /// fails this, and the answer is to move the game, not to demand administrator rights: patching
        /// and self-update are designed to run unelevated, and a game folder needing elevation means
        /// every patch needs an admin, which is how the old launcher ended up shelling out as one.
        /// </summary>
        public static bool IsWritable(string gameRoot, out string? error)
            => InstallAccess.IsWritable(gameRoot, out error);
    }
}
