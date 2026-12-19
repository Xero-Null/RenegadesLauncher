using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace Renegades.Launcher
{
    internal static class Program
    {
        /// The subfolder beside the exe where the published dependency dlls live. The move step in the
        /// csproj puts them there after every build and publish, and this resolver is what lets the exe
        /// find them: the default binder only probes the exe's own folder and the GAC, so without this
        /// hook a dll in RGDLLS\ would be invisible to it. The exe's own .config cannot move with them -
        /// the configuration loader derives its path from the executable - so the root keeps the exe and
        /// its config, and everything else lives in RGDLLS\.
        private const string DependencyFolder = "RGDLLS";

        [STAThread]
        private static void Main()
        {
            // Registered before anything else can touch a dependency type, so the first load of
            // Renegades.Patching or System.Text.Json already knows to look in RGDLLS\.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveDependencyFromRgdlls;

            // No command line today, on purpose. A player gets one .exe in the game folder and one button
            // that means "make my client current". When a headless mode is wanted (a support script, a
            // silent lab install) it belongs in a separate entry point, not in branching UI code that the
            // player then has to not-trip over.
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // An error thrown inside one of the window's own handlers does not come back to the catch below:
            // once the message loop is running, WinForms deals with it itself, and with nothing registered it
            // answers a player with the JIT-debugging dialog - a page of assembly paths written for whoever
            // built this program, and not one instruction they could follow. Registered here, because the mode
            // has to be set before any window exists, so that the box they get is the one further down.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, e) => ShowFailure(e.Exception);

            // An error on a thread the window does not own ends the process whatever happens here, but this
            // event runs first, so the player reads a sentence about it instead of watching the window vanish.
            AppDomain.CurrentDomain.UnhandledException += (sender, e) => ShowFailure(e.ExceptionObject as Exception);

            try
            {
                Application.Run(new LauncherForm());
            }
            catch (Exception ex)
            {
                // Reaching here means the window itself could not start, which is rare enough that a box is
                // better than a crash dialog: the message has to say what to do next, because the player has
                // no log file to look at if the form never came up.
                ShowFailure(ex);
            }
        }

        /// <summary>
        /// The one box for an error this program was not written to expect, wherever it came from. It says what
        /// to do next rather than what threw: a player has no log to compare against and no use for a stack
        /// trace, and showing them one is exactly what happens if nobody catches the error at all.
        /// </summary>
        private static void ShowFailure(Exception? ex)
        {
            if (ex == null) return;

            // The one failure worth naming in its own words, because the remedy is something only the player
            // can do and the generic text below would send them looking in the wrong place. This is an install
            // folder whose files still carry Windows' mark for "downloaded from another computer", on a build
            // where the .config beside the exe is missing or was edited away - that file is what normally
            // allows the load, see loadFromRemoteSources in App.config.
            if (IsMarkedAsDownloaded(ex))
            {
                MessageBox.Show(
                    "Windows would not let the launcher load one of its own files, because those files are "
                    + "marked as downloaded from another computer.\n\n"
                    + "Right-click the zip you downloaded, choose Properties, tick Unblock, and extract it "
                    + "again. And check that RenegadesLauncher.exe.config is still here beside the .exe - it is "
                    + "part of the launcher, not something the game owns.",
                    "Renegades launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            MessageBox.Show(
                "The launcher ran into an error it was not written to expect: " + ex.Message + "\n\n"
                + "It patches the folder its own .exe sits in, so it has to be inside the game folder and that "
                + "folder has to be writable by your account.\n\n"
                + "Note what the launcher's own console said, close the launcher and open it again. Patching "
                + "decides every file on its own hash, so starting it over cannot leave the install half-done.",
                "Renegades launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /// <summary>
        /// True when the error chain is .NET refusing to load a file Windows marked as a download: HRESULT
        /// 0x80131515, raised as a FileLoadException over a NotSupportedException. Matched on the number and
        /// not the wording, because the wording is translated on a non-English Windows.
        /// </summary>
        private static bool IsMarkedAsDownloaded(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
                if (e.HResult == BlockedLoadHResult) return true;
            return false;
        }

        /// <summary>0x80131515, "Operation is not supported" - the refusal a marked file gets from LoadFrom.</summary>
        private const int BlockedLoadHResult = unchecked((int)0x80131515);

        /// Resolves a dependency that is not beside the exe by loading the same-named dll from
        /// RGDLLS\. Returning null lets the normal failure surface (a FileNotFoundException naming the
        /// assembly) instead of masking a genuinely missing file.
        ///
        /// LoadFrom is also why the shipped folder needs its .config: .NET refuses to LoadFrom a dll that
        /// carries Windows' "downloaded from another computer" mark, which every file in a hand-unzipped
        /// release does. App.config turns that refusal off with loadFromRemoteSources - if someone reads this
        /// line and wonders whether that switch is doing anything, it is doing exactly this.
        private static Assembly? ResolveDependencyFromRgdlls(object sender, ResolveEventArgs e)
        {
            string simpleName = new AssemblyName(e.Name).Name;
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, DependencyFolder, simpleName + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
    }
}
