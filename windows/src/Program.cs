using System.ServiceProcess;

namespace DevCon
{
    /// <summary>
    /// One exe, four roles:
    ///   DevCon.exe --service     the DevCon Host Windows service (started by the SCM as LocalSystem)
    ///   DevCon.exe --install     install/update (elevates itself)
    ///   DevCon.exe --uninstall   remove (elevates itself)
    ///   DevCon.exe --capture &lt;pipe&gt; [list]  screen helper, started by the service as SYSTEM in the console session
    ///   DevCon.exe [--background] the per-user tray/client app; a downloaded copy that isn't installed yet installs itself.
    /// </summary>
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Contains("--capture")) return Capture.CaptureHost.RunHelper(args);
            if (args.Contains("--service"))
            {
                ServiceBase.Run(new Host.HostService());
                return 0;
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (_, e) => Log.Write("ui error: " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);

            if (args.Contains("--uninstall"))
            {
                if (!Installer.IsAdmin()) { Installer.LaunchElevated("--uninstall"); return 0; }
                Installer.Uninstall();
                return 0;
            }
            if (args.Contains("--install") || (!Installer.RunningInstalled() && !args.Contains("--tray")))
            {
                if (!Installer.IsAdmin())
                {
                    if (!Installer.LaunchElevated("--install"))
                        MessageBox.Show("DevCon needs administrator rights once to install its background service.", "DevCon");
                    return 0;
                }
                Installer.Install();
                return 0;
            }

            using var mutex = new Mutex(true, @"Local\DevConTray", out bool first);
            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DevConTrayShow");
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DevConTrayQuit");
            if (!first) { show.Set(); return 0; }
            Application.Run(new Tray.TrayApp(show, quit, args.Contains("--background")));
            return 0;
        }
    }
}
