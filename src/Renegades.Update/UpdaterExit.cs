namespace Renegades.Update
{
    /// <summary>
    /// What the updater's exit code means, in one place.
    ///
    /// This is a contract between two programs that run at different times: the updater answers, and the
    /// launcher - or a player at a command line - reads the answer. It lives in the library both of them
    /// already reference rather than in either program, because a number written down twice is a number that
    /// eventually gets changed in one place only, and the failure is quiet: the launcher would read "nothing
    /// to do" from a program that was shouting that it had failed.
    ///
    /// The launcher also uses <see cref="NoAnswer"/> for itself, for the case where there was no answer to
    /// read at all - the updater was killed, or never started. It is not an exit code the updater produces.
    /// </summary>
    public static class UpdaterExit
    {
        /// <summary>Nothing to do: this install is the newest release, or no release has been published.</summary>
        public const int Ok = 0;

        /// <summary>It tried and could not: no release page, a bad download, a folder in use, a failed swap.</summary>
        public const int Failed = 1;

        /// <summary>
        /// The question was not understood. In practice this means an updater older than the switch being
        /// asked, which is worth distinguishing from a failure because the fix is different: one update needs
        /// to be installed by hand, and after that the automatic path works.
        /// </summary>
        public const int Usage = 2;

        /// <summary>
        /// A newer release exists than the files in this install. Only <c>--check-remote</c> answers this way,
        /// and the launcher's whole offer to the player hangs on it.
        /// </summary>
        public const int UpdateAvailable = 3;

        /// <summary>The launcher's own marker for "there was no answer", not a code the updater returns.</summary>
        public const int NoAnswer = -1;
    }
}
