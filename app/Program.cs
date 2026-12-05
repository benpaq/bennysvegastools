using System;
using System.Threading;
using System.Windows.Forms;

namespace BennysVegasTools
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // Called by the installer / uninstaller to put VST3 plug-ins in (or take them out of) the system folder.
            if (args.Length > 0 && (args[0] == "--install-plugins" || args[0] == "--uninstall-plugins"))
            {
                var tools = ToolCatalog.LoadInstalled();
                var error = args[0] == "--install-plugins"
                    ? PluginInstaller.Install(PluginInstaller.OutOfDate(tools))
                    : PluginInstaller.Uninstall(PluginInstaller.Bundles(tools));
                if (error != null && args[0] == "--install-plugins")
                    MessageBox.Show(error + "\n\nYou can try again later from the " + AppInfo.ProductName + " app.",
                        AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return error == null ? 0 : 1;
            }

            // Start menu shortcut "Sync Lav Mics" opens just that window.
            if (args.Length > 0 && args[0] == "--sync-mics")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new SyncMicsForm());
                return 0;
            }

            // One window at a time: a second launch just exits.
            using (var mutex = new Mutex(true, "BennysVegasTools.App", out var first))
            {
                if (!first) return 0;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            return 0;
        }
    }
}
