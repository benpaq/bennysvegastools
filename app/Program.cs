using System;
using System.Threading;
using System.Windows.Forms;

namespace BennysVegasTools
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // One window at a time: a second launch just exits.
            using (var mutex = new Mutex(true, "BennysVegasTools.App", out var first))
            {
                if (!first) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}
