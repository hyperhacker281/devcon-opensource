using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using global::Windows.Security.Credentials;

namespace DevCon.Tray
{
    /// <summary>
    /// Windows Hello unlock of saved connection passwords (like the Android fingerprint / iPad Face ID unlock).
    /// A Windows Hello key (TPM, usable only after face, fingerprint or PIN) signs a fixed random challenge; the RSA
    /// signature is always the same, so its SHA-256 is a secret only Windows Hello can produce. That secret wraps each
    /// peer's password (AES-GCM) in %LOCALAPPDATA%\DevCon\hello.json, one entry per peer id. Same pattern as Clipvault.
    /// Unlocked passwords stay in memory for this app run so re-opens and step-ups don't prompt again.
    /// </summary>
    static class Hello
    {
        const string KeyName = "DevCon connection passwords";
        static string FileName => Path.Combine(Paths.ClientDir, "hello.json");
        static readonly object gate = new object();
        static readonly ConcurrentDictionary<string, string> mem = new ConcurrentDictionary<string, string>();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

        sealed class Entry { public string Nonce { get; set; } public string Ct { get; set; } public string Tag { get; set; } }
        sealed class Store { public string Challenge { get; set; } public Dictionary<string, Entry> Peers { get; set; } }

        static bool? supported;
        public static async Task<bool> Available()
        {
            if (supported == null)
            {
                try { supported = await KeyCredentialManager.IsSupportedAsync(); } catch { supported = false; }
            }
            return supported.Value;
        }

        static Store Load()
        {
            lock (gate)
            {
                Store s = null;
                try { if (File.Exists(FileName)) s = JsonSerializer.Deserialize<Store>(File.ReadAllText(FileName)); } catch { }
                s ??= new Store();
                s.Peers ??= new Dictionary<string, Entry>();
                return s;
            }
        }

        static void Write(Store s)
        {
            lock (gate)
            {
                Directory.CreateDirectory(Paths.ClientDir);
                if (s.Peers.Count == 0) { try { File.Delete(FileName); } catch { } return; }
                File.WriteAllText(FileName, JsonSerializer.Serialize(s));
            }
        }

        public static bool Has(string id) => id != null && Load().Peers.ContainsKey(id);

        /// <summary>Saves <paramref name="password"/> for peer <paramref name="id"/>. Asks for Windows Hello.</summary>
        public static async Task Save(string id, string password)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(password)) return;
            if (!await Available()) throw new ShellError("unsupported", "Windows Hello isn't set up on this PC", 400);
            var s = Load();
            KeyCredential cred = null;
            var o = await KeyCredentialManager.OpenAsync(KeyName);
            if (o.Status == KeyCredentialStatus.Success && s.Challenge != null) cred = o.Credential;
            else
            {
                // no key yet (or no file): a new key; earlier entries can't be read with it any more
                var r = await Prompt(() => KeyCredentialManager.RequestCreateAsync(KeyName, KeyCredentialCreationOption.ReplaceExisting).AsTask());
                Check(r.Status);
                cred = r.Credential;
                s = new Store { Challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), Peers = new Dictionary<string, Entry>() };
            }
            var wrap = await WrapKey(cred, Convert.FromBase64String(s.Challenge));
            var plain = Encoding.UTF8.GetBytes(password);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ct = new byte[plain.Length];
            var tag = new byte[16];
            using (var g = new AesGcm(wrap, 16)) g.Encrypt(nonce, plain, ct, tag);
            s.Peers[id] = new Entry { Nonce = Convert.ToBase64String(nonce), Ct = Convert.ToBase64String(ct), Tag = Convert.ToBase64String(tag) };
            Write(s);
            mem[id] = password;
        }

        /// <summary>The saved password of peer <paramref name="id"/> (memory first, else after Windows Hello).</summary>
        public static async Task<string> Unlock(string id)
        {
            if (id != null && mem.TryGetValue(id, out var cached)) return cached;
            var s = Load();
            if (id == null || s.Challenge == null || !s.Peers.TryGetValue(id, out var e))
                throw new ShellError("bad_password", "Enter the connection password", 401);
            var o = await KeyCredentialManager.OpenAsync(KeyName);
            if (o.Status == KeyCredentialStatus.NotFound) { Forget(id); throw Invalidated(); }
            Check(o.Status);
            var wrap = await WrapKey(o.Credential, Convert.FromBase64String(s.Challenge));
            var ct = Convert.FromBase64String(e.Ct);
            var plain = new byte[ct.Length];
            try { using var g = new AesGcm(wrap, 16); g.Decrypt(Convert.FromBase64String(e.Nonce), ct, Convert.FromBase64String(e.Tag), plain); }
            catch (CryptographicException) { Forget(id); throw Invalidated(); }
            var pw = Encoding.UTF8.GetString(plain);
            mem[id] = pw;
            return pw;
        }

        /// <summary>Deletes the saved password of a peer (and its in-memory copy).</summary>
        public static void Forget(string id)
        {
            if (id == null) return;
            mem.TryRemove(id, out _);
            try
            {
                lock (gate)
                {
                    var s = Load();
                    if (s.Peers.Remove(id)) Write(s);
                }
            }
            catch (Exception ex) { Log.Write("hello forget: " + ex.Message); }
        }

        static ShellError Invalidated() => new ShellError("bad_password", "The saved password can't be read any more (Windows Hello was reset). Enter it again.", 401);

        static async Task<byte[]> WrapKey(KeyCredential cred, byte[] challenge)
        {
            var r = await Prompt(() => cred.RequestSignAsync(challenge.AsBuffer()).AsTask());
            Check(r.Status);
            var sig = r.Result.ToArray();
            var label = Encoding.UTF8.GetBytes("devcon-hello-unlock\0");
            var all = new byte[label.Length + sig.Length];
            label.CopyTo(all, 0); sig.CopyTo(all, label.Length);
            return SHA256.HashData(all);
        }

        static void Check(KeyCredentialStatus s)
        {
            switch (s)
            {
                case KeyCredentialStatus.Success: return;
                case KeyCredentialStatus.UserCanceled:
                case KeyCredentialStatus.UserPrefersPassword: throw new ShellError("aborted", "Windows Hello cancelled", 400);
                case KeyCredentialStatus.NotFound: throw Invalidated();
                case KeyCredentialStatus.SecurityDeviceLocked: throw new ShellError("aborted", "Windows Hello is locked after too many tries. Use the password.", 400);
                default: throw new ShellError("error", "Windows Hello said " + s, 500);
            }
        }

        /// <summary>The Windows Hello dialog of a desktop app can open behind other windows: bring it to the front.</summary>
        static async Task<T> Prompt<T>(Func<Task<T>> op)
        {
            using var stop = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 40 && !stop.IsCancellationRequested; i++)
                {
                    var w = FindWindow("Credential Dialog Xaml Host", null);
                    if (w != IntPtr.Zero) { SetForegroundWindow(w); return; }
                    await Task.Delay(100);
                }
            });
            try { return await op(); } finally { stop.Cancel(); }
        }
    }
}
