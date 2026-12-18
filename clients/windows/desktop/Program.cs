using System;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: TargetFramework(".NETFramework,Version=v4.7.2", FrameworkDisplayName = ".NET Framework 4.7.2")]

namespace Freefall.Desktop
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            int build;
            // PerMonitorV2 arrived in Win10 1703. Earlier builds with
            // .NET 4.7.2 can use the original per-monitor awareness API.
            if (int.TryParse(WindowsBuildNumber(), out build) && build < 15063)
                SetProcessDpiAwareness(2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }

        internal static string WindowsBuildNumber()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    return key == null ? string.Empty : Convert.ToString(key.GetValue("CurrentBuildNumber"));
            }
            catch (System.Security.SecurityException) { return string.Empty; }
            catch (UnauthorizedAccessException) { return string.Empty; }
            catch (System.IO.IOException) { return string.Empty; }
        }

        [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int awareness);
    }
}
