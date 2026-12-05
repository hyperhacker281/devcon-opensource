using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevCon
{
    /// <summary>Constants shared by the host service and the tray app.</summary>
    static class Const
    {
        public const int Port = 47100;
        public const string ServiceName = "DevConHost";
        public const string PipeName = "DevConHost";
        public const string Platform = "windows";
        public const string UiHost = "devcon.ui";                  // WebView2 virtual host for the bundled ui/
        public const string UiOrigin = "https://" + UiHost;

        public static string Version
        {
            get { var v = typeof(Const).Assembly.GetName().Version; return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}"; }
        }

        public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    /// <summary>Where things live.</summary>
    static class Paths
    {
        /// <summary>Host (service) data: C:\ProgramData\DevCon — SYSTEM + Administrators only.</summary>
        public static readonly string HostDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DevCon");
        /// <summary>Client (tray) data, per user: %LOCALAPPDATA%\DevCon.</summary>
        public static readonly string ClientDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DevCon");
    }

    static class Log
    {
        static readonly object gate = new object();
        public static string Dir = Paths.ClientDir;
        public static string FileName = "app.log";

        public static void Write(string msg)
        {
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    var file = Path.Combine(Dir, FileName);
                    if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024)
                    {
                        var old = file + ".1";
                        try { File.Delete(old); } catch { }
                        File.Move(file, old);
                    }
                    File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}{Environment.NewLine}");
                }
                catch { }
            }
        }
    }

    /// <summary>Ids, fingerprints, pairing code, password hashing — PROTOCOL §1.</summary>
    static class Ids
    {
        public static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        /// <summary>Device id = first 16 hex chars of SHA-256(SubjectPublicKeyInfo DER).</summary>
        public static string DeviceId(System.Security.Cryptography.X509Certificates.X509Certificate2 cert) =>
            Hex(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo())).Substring(0, 16);

        public static string DeviceIdFromSpki(byte[] spki) => Hex(SHA256.HashData(spki)).Substring(0, 16);

        /// <summary>Fingerprint = SHA-256 of the certificate DER, lowercase hex.</summary>
        public static string Fingerprint(byte[] certDer) => Hex(SHA256.HashData(certDer));

        /// <summary>Code = first 4 bytes (big-endian) of SHA-256(sorted(fpA, fpB) joined by ":") mod 1 000 000, 6 digits.</summary>
        public static string PairCode(string fpA, string fpB)
        {
            var arr = new[] { fpA, fpB };
            Array.Sort(arr, StringComparer.Ordinal);
            var h = SHA256.HashData(Encoding.UTF8.GetBytes(arr[0] + ":" + arr[1]));
            uint v = ((uint)h[0] << 24) | ((uint)h[1] << 16) | ((uint)h[2] << 8) | h[3];
            return (v % 1000000).ToString("D6");
        }

        public static string ShowCode(string code) => code != null && code.Length == 6 ? code.Substring(0, 3) + " " + code.Substring(3) : code;

        public const int PbkdfIterations = 310000;

        public static (string hash, string salt) HashPassword(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, PbkdfIterations, HashAlgorithmName.SHA256, 32);
            return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
        }

        public static bool CheckPassword(string password, string hashB64, string saltB64, int iterations)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(hashB64) || string.IsNullOrEmpty(saltB64)) return false;
            var want = Convert.FromBase64String(hashB64);
            var got = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Convert.FromBase64String(saltB64),
                iterations > 0 ? iterations : PbkdfIterations, HashAlgorithmName.SHA256, want.Length);
            return CryptographicOperations.FixedTimeEquals(want, got);
        }

        /// <summary>32 random bytes, base64url without padding.</summary>
        public static string Token(int bytes = 32) => B64Url(RandomNumberGenerator.GetBytes(bytes));

        public static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static bool SecretEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        }

        /// <summary>Names coming from other devices: printable, at most 64 chars.</summary>
        public static string CleanName(string s, string fallback = "Unknown device")
        {
            var r = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (r.Length > 64) r = r.Substring(0, 64);
            return r.Length == 0 ? fallback : r;
        }
    }

    /// <summary>Tailnet address ranges (PROTOCOL §1.1).</summary>
    static class Tailnet
    {
        /// <summary>This PC's private IPv4 LAN addresses as "a.b.c.d/prefix" (not Tailscale, not loopback).</summary>
        public static string[] LanV4()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    if ((ni.Description + ni.Name).Contains("Tailscale", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = ua.Address.GetAddressBytes();
                        bool priv = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                        if (priv) list.Add(ua.Address + "/" + ua.PrefixLength);
                    }
                }
            }
            catch { }
            return list.ToArray();
        }

        public static IPAddress Normalize(IPAddress a) => a != null && a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

        public static bool Contains(IPAddress a)
        {
            a = Normalize(a);
            if (a == null) return false;
            var b = a.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetwork) return b[0] == 100 && (b[1] & 0xC0) == 64;      // 100.64.0.0/10
            if (a.AddressFamily == AddressFamily.InterNetworkV6)                                               // fd7a:115c:a1e0::/48
                return b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
            return false;
        }

        /// <summary>Addresses of the Tailscale adapter (Wintun "Tailscale Tunnel"), only those inside the tailnet ranges.</summary>
        public static List<IPAddress> LocalAddresses()
        {
            var list = new List<IPAddress>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    bool ts = (nic.Description ?? "").IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0
                           || (nic.Name ?? "").IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!ts) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        if (Contains(ua.Address)) list.Add(ua.Address);
                }
            }
            catch (Exception e) { Log.Write("tailscale addresses: " + e.Message); }
            return list.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ThenBy(a => a.ToString()).ToList();
        }

        public static string UrlHost(string address)
        {
            if (IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6) return "[" + ip + "]";
            return address;
        }
    }

    /// <summary>
    /// How Tailscale reaches another tailnet device, from "tailscale status --json" (cached 15 s):
    /// "lan" = direct over the local network (same Wi-Fi), "internet" = direct but over the internet,
    /// "relay" = through a Tailscale relay, null = unknown.
    /// </summary>
    static class TailscalePath
    {
        static DateTime at = DateTime.MinValue;
        static JsonElement status;
        static readonly object gate = new object();

        public static string Exe()
        {
            var c = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
                @"C:\Program Files\Tailscale\tailscale.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tailscale", "tailscale.exe"),
            };
            return c.FirstOrDefault(File.Exists);
        }

        static JsonElement Status()
        {
            lock (gate)
            {
                if (DateTime.UtcNow - at < TimeSpan.FromSeconds(15)) return status;
                at = DateTime.UtcNow;
                try
                {
                    var exe = Exe();
                    if (exe == null) return status = default;
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "status --json")
                        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 });
                    var t = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return status = default; }
                    status = JsonDocument.Parse(t.Result).RootElement.Clone();
                }
                catch { status = default; }
                return status;
            }
        }

        public static string Link(string tailnetIp)
        {
            if (string.IsNullOrEmpty(tailnetIp)) return null;
            var root = Status();
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object) return null;
            foreach (var kv in peers.EnumerateObject())
            {
                var v = kv.Value;
                if (!v.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind != JsonValueKind.Array) continue;
                if (!ips.EnumerateArray().Any(x => string.Equals(x.GetString(), tailnetIp, StringComparison.OrdinalIgnoreCase))) continue;
                var cur = v.TryGetProperty("CurAddr", out var c) ? c.GetString() : null;
                if (string.IsNullOrEmpty(cur)) return v.TryGetProperty("Online", out var on) && on.ValueKind == JsonValueKind.True ? "relay" : null;
                var host = cur.StartsWith("[") ? cur.Substring(1, Math.Max(0, cur.IndexOf(']') - 1)) : cur.Substring(0, Math.Max(0, cur.LastIndexOf(':')));
                if (!IPAddress.TryParse(host, out var a)) return "internet";
                if (a.AddressFamily == AddressFamily.InterNetwork)
                {
                    var b = a.GetAddressBytes();
                    bool priv = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
                    return priv ? "lan" : "internet";
                }
                return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal ? "lan" : "internet";
            }
            return null;
        }
    }

    static class J
    {
        public static readonly JsonSerializerOptions Opt = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static string S(object o) => JsonSerializer.Serialize(o, Opt);
        public static T D<T>(string s) => JsonSerializer.Deserialize<T>(s, Opt);

        public static JsonElement Parse(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return default;
            using var d = JsonDocument.Parse(s);
            return d.RootElement.Clone();
        }

        public static JsonElement Prop(this JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

        public static string Str(this JsonElement e, string name)
        {
            var v = e.Prop(name);
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
        }

        public static bool Bool(this JsonElement e, string name, bool def = false)
        {
            var v = e.Prop(name);
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            if (v.ValueKind == JsonValueKind.Number) return v.GetDouble() != 0;
            if (v.ValueKind == JsonValueKind.String) return v.GetString() == "1" || string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase);
            return def;
        }

        public static long Long(this JsonElement e, string name, long def = 0)
        {
            var v = e.Prop(name);
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
            if (v.ValueKind == JsonValueKind.Number) return (long)v.GetDouble();
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var p)) return p;
            return def;
        }

        /// <summary>Writes a file atomically (temp + replace).</summary>
        public static void WriteFileAtomic(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, true);
        }
    }
}
