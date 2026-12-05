using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace DevCon
{
    /// <summary>
    /// Install / update / uninstall (needs admin; the exe re-launches itself with "runas").
    ///  * copies DevCon.exe into the folder the owner picks (default C:\Program Files\DevCon), locked to Admins/SYSTEM-write
    ///    because the same exe runs as the LocalSystem service;
    ///  * creates/updates the "DevConHost" service (auto start, restart on failure), firewall rule, Remote Desktop + NLA,
    ///    the SoftwareSASGeneration policy (Ctrl+Alt+Del from the screen view);
    ///  * records the owner's SID for the pipe ACL; HKCU Run for the tray; Start-menu shortcut.
    /// </summary>
    static class Installer
    {
        const string HklmKey = @"SOFTWARE\DevCon";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static readonly string StartMenuLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DevCon.lnk");

        public static string InstallDir
        {
            get { try { using var k = Registry.LocalMachine.OpenSubKey(HklmKey); return k?.GetValue("InstallDir") as string; } catch { return null; } }
        }
        public static string InstalledExe => InstallDir == null ? null : Path.Combine(InstallDir, "DevCon.exe");

        public static bool RunningInstalled() =>
            InstalledExe != null && string.Equals(Path.GetFullPath(Environment.ProcessPath), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

        public static bool IsAdmin()
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>Starts this exe elevated with <paramref name="args"/>; false if the UAC prompt was declined.</summary>
        public static bool LaunchElevated(string args)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath, args) { UseShellExecute = true, Verb = "runas" });
                return true;
            }
            catch (Win32Exception) { return false; }
        }

        public static bool StartsWithWindows
        {
            get { try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("DevCon") != null; } catch { return false; } }
            set
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value && InstalledExe != null) k.SetValue("DevCon", $"\"{InstalledExe}\" --background");
                else k.DeleteValue("DevCon", false);
            }
        }

        // ================================================================== install
        public static void Install()
        {
            Log.Dir = Paths.HostDir; Log.FileName = "install.log";
            try
            {
                var source = Environment.ProcessPath;
                var existing = InstallDir;
                string dir;
                if (existing != null)
                {
                    if (MessageBox.Show($"Update DevCon in {existing} to version {Const.Version}?", "DevCon", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                    dir = existing;
                }
                else
                {
                    dir = ChooseFolder();
                    if (dir == null) return;
                }
                var exe = Path.Combine(dir, "DevCon.exe");

                StopService();
                StopTrays();
                Directory.CreateDirectory(dir);
                if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
                    for (int i = 0; ; i++)
                    {
                        try { File.Copy(source, exe, true); break; }
                        catch (IOException) when (i < 30) { Thread.Sleep(500); }
                    }
                Harden(dir, usersRead: true);
                using (var k = Registry.LocalMachine.CreateSubKey(HklmKey)) { k.SetValue("InstallDir", dir); k.SetValue("Version", Const.Version); }

                // host data: SYSTEM + Administrators only; the owner's SID for the pipe ACL
                Directory.CreateDirectory(Paths.HostDir);
                Harden(Paths.HostDir, usersRead: false);
                using (var me = WindowsIdentity.GetCurrent()) File.WriteAllText(Host.PipeServer.OwnerSidFile, me.User.Value);

                CreateOrUpdateService(exe);
                Host.Firewall.EnsureHostRule();
                try { Host.RdpGate.EnableRemoteDesktop(); } catch (Exception e) { Log.Write("rdp enable: " + e.Message); }
                try { EnableSoftwareSas(); } catch (Exception e) { Log.Write("SoftwareSASGeneration: " + e.Message); }
                StartService();

                StartsWithWindows = true;
                MakeStartMenuLink(exe);
                // start the tray un-elevated (via Explorer) so drag & drop into Explorer works
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + exe + "\"") { UseShellExecute = false });
                Log.Write($"installed {Const.Version} into {dir}");
                MessageBox.Show(
                    "DevCon is installed.\n\n" +
                    "• The DevCon Host service shares this PC over Tailscale only (port 47100), from boot, even when locked.\n" +
                    "• Remote Desktop is on (with Network Level Authentication) but port 3389 stays closed until a paired device asks for it.\n\n" +
                    "Next: right-click the DevCon tray icon → \"Set connection password…\".",
                    "DevCon", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception e)
            {
                Log.Write("install failed: " + e);
                MessageBox.Show("DevCon could not be installed:\n" + e.Message, "DevCon", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

        /// <summary>
        /// Lets the service send Ctrl+Alt+Del (SendSAS) for the screen view: policy SoftwareSASGeneration = 1 (services)
        /// or 3 (services + Ease of Access apps). The previous value is kept in HKLM\SOFTWARE\DevCon to restore on uninstall.
        /// </summary>
        static void EnableSoftwareSas()
        {
            using var k = Registry.LocalMachine.CreateSubKey(PolicyKey);
            var cur = k.GetValue("SoftwareSASGeneration") as int?;
            if (cur == 1 || cur == 3) return;
            using (var d = Registry.LocalMachine.CreateSubKey(HklmKey))
                if (d.GetValue("SasPolicyWas") == null) d.SetValue("SasPolicyWas", cur ?? 0, RegistryValueKind.DWord);
            k.SetValue("SoftwareSASGeneration", cur == 2 ? 3 : 1, RegistryValueKind.DWord);
        }

        static void RestoreSoftwareSas(object was)
        {
            if (!(was is int w)) return;
            using var k = Registry.LocalMachine.CreateSubKey(PolicyKey);
            if (w == 0) k.DeleteValue("SoftwareSASGeneration", false);
            else k.SetValue("SoftwareSASGeneration", w, RegistryValueKind.DWord);
        }

        static string ChooseFolder()
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "Choose where to install DevCon. A \"DevCon\" folder is created inside the folder you pick.",
                UseDescriptionForTitle = true,
                SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            };
            if (dlg.ShowDialog() != DialogResult.OK) return null;
            var dir = dlg.SelectedPath;
            if (!string.Equals(Path.GetFileName(dir.TrimEnd('\\')), "DevCon", StringComparison.OrdinalIgnoreCase)) dir = Path.Combine(dir, "DevCon");
            return dir;
        }

        /// <summary>No inheritance; SYSTEM + Administrators full control; Users read/execute when <paramref name="usersRead"/>.</summary>
        static void Harden(string dir, bool usersRead)
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            if (usersRead)
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(sec);
        }

        static bool ServiceExists() => ServiceController.GetServices().Any(s => s.ServiceName == Const.ServiceName);

        static void CreateOrUpdateService(string exe)
        {
            var bin = $"\"\\\"{exe}\\\" --service\"";
            if (ServiceExists())
                Sc($"config {Const.ServiceName} binPath= {bin} start= auto obj= LocalSystem DisplayName= \"DevCon Host\"");
            else
                Sc($"create {Const.ServiceName} binPath= {bin} start= auto obj= LocalSystem DisplayName= \"DevCon Host\"");
            Sc($"description {Const.ServiceName} \"Shares this PC with the owner's paired devices over Tailscale (DevCon).\"");
            Sc($"failure {Const.ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/30000");
        }

        static void Sc(string args)
        {
            var o = Host.Firewall.Run("sc.exe", args);
            Log.Write("sc " + args + " → " + (o ?? "").Trim());
        }

        static void StartService()
        {
            try
            {
                using var sc = new ServiceController(Const.ServiceName);
                if (sc.Status != ServiceControllerStatus.Running) { sc.Start(); sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)); }
            }
            catch (Exception e) { Log.Write("service start: " + e.Message); }
        }

        static void StopService()
        {
            try
            {
                if (!ServiceExists()) return;
                using var sc = new ServiceController(Const.ServiceName);
                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            catch (Exception e) { Log.Write("service stop: " + e.Message); }
        }

        /// <summary>Ask running tray copies to quit, then make sure no other DevCon.exe holds the file.</summary>
        static void StopTrays()
        {
            try { if (EventWaitHandle.TryOpenExisting(@"Local\DevConTrayQuit", out var q)) { q.Set(); q.Dispose(); } } catch { }
            var me = Environment.ProcessId;
            for (int i = 0; i < 30; i++)
            {
                var others = Process.GetProcessesByName("DevCon").Where(p => p.Id != me).ToList();
                if (others.Count == 0) return;
                if (i == 15) foreach (var p in others) try { p.Kill(); } catch { }
                Thread.Sleep(200);
            }
        }

        static void MakeStartMenuLink(string exe)
        {
            var ps = "$s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:DC_LNK);$s.TargetPath=$env:DC_EXE;$s.Description='DevCon';$s.Save()";
            try
            {
                var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + ps + "\"")
                { CreateNoWindow = true, UseShellExecute = false };
                psi.Environment["DC_LNK"] = StartMenuLink;
                psi.Environment["DC_EXE"] = exe;
                Process.Start(psi)?.WaitForExit(10000);
            }
            catch (Exception e) { Log.Write("start menu link: " + e.Message); }
        }

        // ================================================================== uninstall
        public static void Uninstall()
        {
            Log.Dir = Paths.HostDir; Log.FileName = "install.log";
            if (MessageBox.Show("Remove DevCon from this PC? The DevCon Host service, its firewall rules and the app are removed.",
                    "DevCon", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            bool wipe = MessageBox.Show("Also delete this PC's DevCon keys, pairings, password and audit log?\n(No = keep them for a later reinstall.)",
                    "DevCon", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            try
            {
                var dir = InstallDir;
                StopService();
                StopTrays();
                Sc($"delete {Const.ServiceName}");
                Host.Firewall.RemoveAll();
                StartsWithWindows = false;
                try { File.Delete(StartMenuLink); } catch { }
                try { using var k = Registry.LocalMachine.OpenSubKey(HklmKey); RestoreSoftwareSas(k?.GetValue("SasPolicyWas")); } catch (Exception e) { Log.Write("SoftwareSASGeneration restore: " + e.Message); }
                try { Registry.LocalMachine.DeleteSubKeyTree(HklmKey, false); } catch { }
                if (wipe)
                {
                    DeviceIdentity.Delete(Path.Combine(Paths.HostDir, "identity"), machine: true);
                    try { Directory.Delete(Paths.HostDir, true); } catch { }
                    DeviceIdentity.Delete(Path.Combine(Paths.ClientDir, "identity"), machine: false);
                    try { Directory.Delete(Paths.ClientDir, true); } catch { }
                }
                if (dir != null)
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 3 /nobreak >nul & rmdir /s /q \"{dir}\"") { CreateNoWindow = true, UseShellExecute = false });
                MessageBox.Show("DevCon has been removed from this PC.\n(Remote Desktop itself stays enabled; turn it off in Settings → System → Remote Desktop if you like.)", "DevCon");
            }
            catch (Exception e)
            {
                Log.Write("uninstall failed: " + e);
                MessageBox.Show("Uninstall failed:\n" + e.Message, "DevCon", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
