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

            try
            {
                Application.Run(new LauncherForm());
            }
            catch (Exception ex)
            {
                // Reaching here means the window itself could not start, which is rare enough that a box is
                // better than a crash dialog: the message has to say what to do next, because the player has
                // no log file to look at if the form never came up.
                MessageBox.Show(
                    "The launcher could not start: " + ex.Message + "\n\n"
                    + "It patches the folder its own .exe sits in, so it has to be inside the game folder and "
                    + "that folder has to be writable by your account.",
                    "Renegades launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// Resolves a dependency that is not beside the exe by loading the same-named dll from
        /// RGDLLS\. Returning null lets the normal failure surface (a FileNotFoundException naming the
        /// assembly) instead of masking a genuinely missing file.
        private static Assembly? ResolveDependencyFromRgdlls(object sender, ResolveEventArgs e)
        {
            string simpleName = new AssemblyName(e.Name).Name;
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, DependencyFolder, simpleName + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
    }
}
