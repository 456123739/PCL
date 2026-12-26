using System;
using System.Threading;
using System.Windows.Forms;

namespace PCLPatcher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length >= 2 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
                return SelfTest.Run(args[1], args.Length >= 3 ? args[2] : null);

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\PCLPatcher_Instance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("NS Craft Launcher 接入工具已经在运行。", "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
                return 0;
            }
        }
    }
}
