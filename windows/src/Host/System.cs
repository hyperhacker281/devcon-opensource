using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DevCon.Host
{
    /// <summary>Windows Firewall rules via netsh/PowerShell (runs as SYSTEM or elevated installer).</summary>
    static class Firewall
    {
        public const string HostRule = "DevCon Host (TCP 47100, tailnet only)";
        public const string RdpRule = "DevCon RDP (temporary)";
        public const string RdpGroup = "@FirewallAPI.dll,-28752";       // built-in "Remote Desktop" rule group

        public static string Run(string exe, string args, int timeoutMs = 30000)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                using var p = Process.Start(psi);
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
                return outTask.Result + errTask.Result;
            }
            catch (Exception e) { Log.Write($"{exe} failed: {e.Message}"); return null; }
        }

        static string Netsh(string args) => Run("netsh.exe", "advfirewall firewall " + args);

        public static string PowerShell(string script) =>
            Run("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"", 60000);

        /// <summary>Allow 47100 only from the tailnet ranges (§1.1).</summary>
        public static void EnsureHostRule()
        {
            Netsh($"delete rule name=\"{HostRule}\"");
            Netsh($"add rule name=\"{HostRule}\" dir=in action=allow protocol=TCP localport={Const.Port} remoteip=100.64.0.0/10,fd7a:115c:a1e0::/48 profile=any");
        }

        /// <summary>The temporary RDP rule allows exactly these caller IPs; no IPs = no rule.</summary>
        public static void SetRdpAllowed(IEnumerable<string> ips)
        {
            var list = ips.Where(i => IPAddress.TryParse(i, out _)).Distinct().ToList();
            Netsh($"delete rule name=\"{RdpRule}\"");
            if (list.Count > 0)
                Netsh($"add rule name=\"{RdpRule}\" dir=in action=allow protocol=TCP localport=3389 remoteip={string.Join(",", list)} profile=any");
        }

        /// <summary>Keeps 3389 closed: the built-in Remote Desktop allow rules are switched off (Settings re-enables them when RDP is toggled).</summary>
        public static void DisableBuiltInRdpRules() =>
            PowerShell($"Get-NetFirewallRule -Group '{RdpGroup}' -ErrorAction SilentlyContinue | Where-Object {{ $_.Enabled -eq 'True' }} | Disable-NetFirewallRule");

        public static void RemoveAll()
        {
            Netsh($"delete rule name=\"{HostRule}\"");
            Netsh($"delete rule name=\"{RdpRule}\"");
        }
    }

    /// <summary>Remote Desktop: enabled with NLA, 3389 closed except a 120 s window for the caller's tailnet IP (§3 /v1/rdp/open).</summary>
    sealed class RdpGate
    {
        const string TsKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
        const string RdpTcpKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
        readonly Dictionary<string, long> open = new Dictionary<string, long>();   // ip -> earliest close time
        readonly object gate = new object();
        System.Threading.Timer timer;
        DateTime lastHarden = DateTime.MinValue;

        public void Start()
        {
            Firewall.SetRdpAllowed(Array.Empty<string>());        // leftovers from a crash
            timer = new System.Threading.Timer(_ => Tick(), null, 5000, 5000);
        }

        public static void EnableRemoteDesktop()
        {
            using (var k = Registry.LocalMachine.CreateSubKey(TsKey)) k.SetValue("fDenyTSConnections", 0, RegistryValueKind.DWord);
            using (var k = Registry.LocalMachine.CreateSubKey(RdpTcpKey)) k.SetValue("UserAuthentication", 1, RegistryValueKind.DWord);  // NLA
            Firewall.DisableBuiltInRdpRules();
        }

        public static bool Enabled
        {
            get { using var k = Registry.LocalMachine.OpenSubKey(TsKey); return k != null && Convert.ToInt32(k.GetValue("fDenyTSConnections", 1)) == 0; }
        }

        public long Open(string ip)
        {
            if (!Enabled) EnableRemoteDesktop();
            long until = Const.Now + 120_000;
            lock (gate) { open[ip] = until; Firewall.SetRdpAllowed(open.Keys); }
            return until;
        }

        void Tick()
        {
            try
            {
                lock (gate)
                {
                    if (open.Count > 0)
                    {
                        var now = Const.Now;
                        HashSet<string> connected;
                        try
                        {
                            connected = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                                .Where(c => c.LocalEndPoint.Port == 3389 && c.State == TcpState.Established)
                                .Select(c => Tailnet.Normalize(c.RemoteEndPoint.Address).ToString()).ToHashSet();
                        }
                        catch { connected = new HashSet<string>(); }
                        // closed after 120 s, or later once the RDP connection from that IP has ended
                        var expired = open.Where(kv => now > kv.Value && !connected.Contains(kv.Key)).Select(kv => kv.Key).ToList();
                        if (expired.Count > 0)
                        {
                            foreach (var ip in expired) open.Remove(ip);
                            Firewall.SetRdpAllowed(open.Keys);
                        }
                    }
                }
                if ((DateTime.UtcNow - lastHarden).TotalMinutes > 10)
                {
                    lastHarden = DateTime.UtcNow;
                    Firewall.DisableBuiltInRdpRules();
                }
            }
            catch (Exception e) { Log.Write("rdp tick: " + e.Message); }
        }

        public void Stop()
        {
            timer?.Dispose();
            lock (gate) { open.Clear(); Firewall.SetRdpAllowed(Array.Empty<string>()); }
        }
    }

    /// <summary>GET /v1/info.</summary>
    static class SysInfo
    {
        static string model, os;

        public static object Get()
        {
            Native.GetSystemPowerStatus(out var ps);
            bool hasBattery = ps.BatteryFlag != 128 && ps.BatteryFlag != 255;
            long free = 0, total = 0;
            foreach (var d in DriveInfo.GetDrives())
                try { if (d.DriveType == DriveType.Fixed && d.IsReady) { free += d.AvailableFreeSpace; total += d.TotalSize; } } catch { }
            return new
            {
                battery = hasBattery && ps.BatteryLifePercent <= 100 ? (int?)ps.BatteryLifePercent : null,
                charging = hasBattery ? (ps.BatteryFlag & 8) != 0 || ps.ACLineStatus == 1 : (bool?)null,
                pluggedIn = ps.ACLineStatus == 1,
                storage = new { free, total },
                network = Network(),
                lan = Tailnet.LanV4(),
                locked = Native.ConsoleLocked(),
                user = Native.ConsoleUser(),
                uptime = Environment.TickCount64,
                model = Model(),
                os = Os(),
                name = Environment.MachineName,
                time = Const.Now,
            };
        }

        static object Network()
        {
            string type = "none";
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                             && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel
                             && (n.Description ?? "").IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) < 0
                             && n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)));
                foreach (var n in nics)
                {
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) { type = "wifi"; break; }
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) type = "ethernet";
                    else if (n.NetworkInterfaceType == NetworkInterfaceType.Wwanpp || n.NetworkInterfaceType == NetworkInterfaceType.Wwanpp2) { if (type == "none") type = "cellular"; }
                    else if (type == "none") type = "other";
                }
            }
            catch { }
            return new { type, ssid = type == "wifi" ? Ssid() : null };
        }

        static string Ssid()
        {
            var o = Firewall.Run("netsh.exe", "wlan show interfaces", 5000) ?? "";
            foreach (var line in o.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) && !t.StartsWith("SSID BSSID", StringComparison.OrdinalIgnoreCase) && t.Contains(':'))
                {
                    var v = t.Substring(t.IndexOf(':') + 1).Trim();
                    if (v.Length > 0) return v;
                }
            }
            return null;
        }

        static string Model()
        {
            if (model != null) return model;
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
                model = $"{k?.GetValue("SystemManufacturer")} {k?.GetValue("SystemFamily") ?? k?.GetValue("SystemProductName")}".Trim();
            }
            catch { model = ""; }
            return model;
        }

        static string Os()
        {
            if (os != null) return os;
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var name = (k?.GetValue("ProductName") as string) ?? "Windows";
                var build = Environment.OSVersion.Version.Build;
                if (build >= 22000) name = name.Replace("Windows 10", "Windows 11");
                os = $"{name} {k?.GetValue("DisplayVersion")}".Trim() + $" (build {build})";
            }
            catch { os = RuntimeInformation.OSDescription; }
            return os;
        }
    }

    /// <summary>POST /v1/power. Lock goes through the tray app (LockWorkStation in the user's session); without one the console session is disconnected.</summary>
    static class Power
    {
        public static void Do(string action, Func<bool> lockViaTray)
        {
            switch (action)
            {
                case "lock":
                    if (!lockViaTray())
                    {
                        uint s = Native.WTSGetActiveConsoleSessionId();
                        if (s != 0xFFFFFFFF && s != 0) Native.WTSDisconnectSession(Native.WTS_CURRENT_SERVER_HANDLE, s, false);
                    }
                    break;
                case "sleep":
                    Native.EnableShutdownPrivilege();
                    if (!Native.SetSuspendState(false, false, false)) Log.Write("sleep failed: " + Marshal.GetLastWin32Error());
                    break;
                case "restart":
                case "shutdown":
                    Native.EnableShutdownPrivilege();
                    if (!Native.InitiateSystemShutdownExW(null, "DevCon: " + action + " requested from a paired device", 10, true, action == "restart",
                            Native.SHTDN_REASON_MAJOR_OTHER | Native.SHTDN_REASON_MINOR_OTHER | Native.SHTDN_REASON_FLAG_PLANNED))
                        Log.Write($"{action} failed: " + Marshal.GetLastWin32Error());
                    break;
            }
        }
    }
}
