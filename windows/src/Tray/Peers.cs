using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace DevCon.Tray
{
    sealed class Peer
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Platform { get; set; }
        public string Fingerprint { get; set; }
        public string Address { get; set; }
        public int Port { get; set; } = Const.Port;
        public long PairedAt { get; set; }
        public string[] Capabilities { get; set; }
        public string Version { get; set; }
        public string Hostname { get; set; }
    }

    sealed class PeerSession
    {
        public string Token;
        public long StepUpUntil;
        public long OpenedAt;
    }

    /// <summary>
    /// The client side of DevCon: our per-user client key, paired hosts (peers.json), sessions (memory only),
    /// pinned mutual-TLS HTTP clients, pairing and discovery.
    /// </summary>
    static class Client
    {
        public static DeviceIdentity Identity { get; private set; }
        static readonly string PeersFile = Path.Combine(Paths.ClientDir, "peers.json");
        static readonly object gate = new object();
        static List<Peer> peers = new List<Peer>();
        static readonly ConcurrentDictionary<string, PeerSession> sessions = new ConcurrentDictionary<string, PeerSession>();
        static readonly ConcurrentDictionary<string, HttpClient> clients = new ConcurrentDictionary<string, HttpClient>();
        static readonly ConcurrentDictionary<string, PairJob> pairing = new ConcurrentDictionary<string, PairJob>();
        static readonly ConcurrentDictionary<string, bool> online = new ConcurrentDictionary<string, bool>();

        /// <summary>(event name, data) for the page — "pair", "session", "peers".</summary>
        public static event Action<string, object> Notify;

        public static void Init()
        {
            // Separate per-user client key (TPM user key or DPAPI CurrentUser): the service's machine key is not reachable
            // from the user's process, and SChannel needs the private key in-process for the TLS client certificate.
            Identity = DeviceIdentity.LoadOrCreate(Path.Combine(Paths.ClientDir, "identity"), "DevConClientKey", machine: false);
            try { if (File.Exists(PeersFile)) peers = J.D<List<Peer>>(File.ReadAllText(PeersFile)) ?? new List<Peer>(); }
            catch (Exception e) { Log.Write("peers.json: " + e.Message); }
        }

        static void Save() { lock (gate) J.WriteFileAtomic(PeersFile, J.S(peers)); }

        public static Peer Find(string id) { lock (gate) return peers.FirstOrDefault(p => p.Id == id); }
        public static List<Peer> All() { lock (gate) return peers.ToList(); }
        public static PeerSession SessionOf(string id) => id != null && sessions.TryGetValue(id, out var s) ? s : null;
        public static void DropSession(string id) { if (id != null && sessions.TryRemove(id, out _)) Notify?.Invoke("session", new { id, open = false }); }

        // ------------------------------------------------------------------ TLS
        /// <summary>HttpClient doing TLS 1.3 with our client certificate; pins <paramref name="expectedFp"/> (null = trust on first use, reports it).</summary>
        public static HttpClient Create(string expectedFp, Action<string> seen = null, TimeSpan? timeout = null)
        {
            var cert = Identity.Cert;
            var h = new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ClientCertificates = new X509CertificateCollection { cert },
                    LocalCertificateSelectionCallback = (s, host, local, remote, issuers) => cert,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (s, c, chain, errors) =>
                    {
                        if (c == null) return false;
                        var fp = Ids.Fingerprint(c.GetRawCertData());
                        seen?.Invoke(fp);
                        if (expectedFp == null || Ids.SecretEquals(fp, expectedFp)) return true;
                        Mismatched[expectedFp] = true;   // reported as "identity changed" instead of a TLS error
                        return false;                     // mismatch aborts before any HTTP byte
                    },
                },
            };
            return new HttpClient(h) { Timeout = timeout ?? Timeout.InfiniteTimeSpan };
        }

        public static RemoteCertificateValidationCallback Pin(string fp) =>
            (s, c, chain, errors) =>
            {
                if (c != null && Ids.SecretEquals(Ids.Fingerprint(c.GetRawCertData()), fp)) return true;
                if (c != null) Mismatched[fp] = true;
                return false;
            };

        /// <summary>Pinned fingerprints a peer no longer presents (DevCon on it was reinstalled/reset → re-pair).</summary>
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Mismatched = new();

        /// <summary>Error for a failed connection: "identity_changed" if the pin didn't match, else "offline".</summary>
        public static ShellError Unreachable(Peer p, Exception e, string what = "Can't reach")
        {
            if (p?.Fingerprint != null && Mismatched.ContainsKey(p.Fingerprint))
                return new ShellError("identity_changed", p.Name + "'s DevCon identity changed (it was reinstalled or reset). For your safety it is blocked: remove it under Devices and pair it again.");
            return new ShellError("offline", what + " " + (p?.Name ?? "the device") + ": " + (e.InnerException?.Message ?? e.Message));
        }

        public static HttpClient Http(Peer p) => clients.GetOrAdd(p.Id + "|" + p.Fingerprint, _ => Create(p.Fingerprint));

        public static string BaseUrl(Peer p) => $"https://{Tailnet.UrlHost(p.Address)}:{p.Port}";
        static string BaseUrl(string address) => $"https://{Tailnet.UrlHost(address)}:{Const.Port}";

        // ------------------------------------------------------------------ requests
        public static async Task<JsonElement> Send(HttpClient http, HttpMethod method, string url, object body, string token, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(method, url);
            if (body != null) req.Content = new StringContent(J.S(body), Encoding.UTF8, "application/json");
            if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage res;
            try { res = await http.SendAsync(req, ct); }
            catch (HttpRequestException e) { throw new ShellError("offline", "Can't reach the device: " + (e.InnerException?.Message ?? e.Message)); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ShellError("offline", "The device didn't answer in time"); }
            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct);
                JsonElement json = default;
                try { json = J.Parse(text); } catch { }
                if (!res.IsSuccessStatusCode)
                    throw new ShellError(json.Str("code") ?? "http_" + (int)res.StatusCode, json.Str("error") ?? res.ReasonPhrase, (int)res.StatusCode, json);
                return json;
            }
        }

        public static async Task<JsonElement> Api(string id, HttpMethod method, string path, object body = null, CancellationToken ct = default)
        {
            var p = Find(id) ?? throw new ShellError("not_paired", "Unknown device");
            var s = SessionOf(id) ?? throw new ShellError("no_session", "Open a session first");
            try { return await Send(Http(p), method, BaseUrl(p) + path, body, s.Token, ct); }
            catch (ShellError e) when (e.Code == "no_session") { DropSession(id); throw; }
        }

        // ------------------------------------------------------------------ peers.list / discover
        public static async Task<object> List()
        {
            var list = All();
            await Task.WhenAll(list.Select(async p =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(2500);
                    var sw = Stopwatch.StartNew();
                    var h = await Send(Http(p), HttpMethod.Get, BaseUrl(p) + "/v1/hello", null, null, cts.Token);
                    online[p.Id] = true;
                    UpdateFromHello(p, h);
                    latency[p.Id] = (int)sw.ElapsedMilliseconds;
                }
                catch { online[p.Id] = false; }
            }));
            return list.Select(Describe).ToArray();
        }

        static readonly ConcurrentDictionary<string, int> latency = new ConcurrentDictionary<string, int>();

        static object Describe(Peer p)
        {
            var s = SessionOf(p.Id);
            return new
            {
                id = p.Id, name = p.Name, platform = p.Platform, address = p.Address, port = p.Port, fingerprint = p.Fingerprint,
                pairedAt = p.PairedAt, capabilities = p.Capabilities ?? Array.Empty<string>(), version = p.Version, hostname = p.Hostname,
                online = online.TryGetValue(p.Id, out var o) && o,
                latencyMs = latency.TryGetValue(p.Id, out var l) ? l : (int?)null,
                link = TailscalePath.Link(p.Address),
                session = s != null, stepUpUntil = s?.StepUpUntil ?? 0,
                passwordSaved = Hello.Has(p.Id),
            };
        }

        static void UpdateFromHello(Peer p, JsonElement h)
        {
            var caps = h.Prop("capabilities");
            lock (gate)
            {
                if (h.Str("name") != null) p.Name = Ids.CleanName(h.Str("name"));
                if (h.Str("version") != null) p.Version = h.Str("version");
                if (caps.ValueKind == JsonValueKind.Array) p.Capabilities = caps.EnumerateArray().Select(x => x.GetString()).ToArray();
            }
        }

        public static string FindTailscale()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tailscale", "tailscale.exe"),
                @"C:\Program Files\Tailscale\tailscale.exe",
            };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                if (dir.Trim().Length > 0) candidates.Add(Path.Combine(dir.Trim(), "tailscale.exe"));
            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>Tailscale peers (tailscale status --json) that answer /v1/hello on 47100.</summary>
        public static async Task<object> Discover()
        {
            var exe = FindTailscale() ?? throw new ShellError("unsupported", "tailscale.exe not found — is Tailscale installed?");
            string json;
            using (var p = Process.Start(new ProcessStartInfo(exe, "status --json") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 }))
            {
                var readTask = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } throw new ShellError("busy", "tailscale status timed out"); }
                json = await readTask;
            }
            var root = J.Parse(json);
            var cands = new List<(string ip, string host, string os, bool online)>();
            var peerMap = root.Prop("Peer");
            if (peerMap.ValueKind == JsonValueKind.Object)
                foreach (var kv in peerMap.EnumerateObject())
                {
                    var v = kv.Value;
                    var ips = v.Prop("TailscaleIPs");
                    string ip = null;
                    if (ips.ValueKind == JsonValueKind.Array)
                        ip = ips.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => x != null && x.Contains('.'))
                          ?? ips.EnumerateArray().Select(x => x.GetString()).FirstOrDefault();
                    if (ip == null) continue;
                    cands.Add((ip, v.Str("HostName") ?? (v.Str("DNSName") ?? "").Split('.')[0], v.Str("OS"), v.Bool("Online", true)));
                }
            var results = new ConcurrentBag<object>();
            await Task.WhenAll(cands.Where(c => c.online).Select(async c =>
            {
                string fp = null;
                try
                {
                    using var http = Create(null, f => fp = f, TimeSpan.FromSeconds(4));
                    var h = await Send(http, HttpMethod.Get, BaseUrl(c.ip) + "/v1/hello", null, null);
                    var id = h.Str("id");
                    var known = Find(id);
                    if (known != null && fp != null && Ids.SecretEquals(known.Fingerprint, fp) && known.Address != c.ip)
                    {
                        lock (gate) known.Address = c.ip;           // same key, new address
                        Save();
                    }
                    results.Add(new
                    {
                        address = c.ip, id, name = h.Str("name") ?? c.host, platform = h.Str("platform"), hostname = c.host, os = c.os,
                        version = h.Str("version"), capabilities = h.Prop("capabilities").ValueKind == JsonValueKind.Array ? (object)h.Prop("capabilities") : null,
                        paired = known != null && fp != null && Ids.SecretEquals(known.Fingerprint, fp),
                        hostPaired = h.Bool("paired"),
                        fingerprint = fp,
                    });
                }
                catch { /* not a DevCon host */ }
            }));
            return results.ToArray();
        }

        // ------------------------------------------------------------------ pairing
        sealed class PairJob
        {
            public string Address, Fp, Code, State = "pending", Note;
            public JsonElement Hello;
            public CancellationTokenSource Cts = new CancellationTokenSource();
            public TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public static async Task<object> Pair(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) throw new ShellError("not_found", "No address");
            address = address.Trim();
            if (pairing.TryRemove(address, out var old)) old.Cts.Cancel();
            string fp = null;
            using var http = Create(null, f => fp = f, TimeSpan.FromSeconds(10));
            var hello = await Send(http, HttpMethod.Get, BaseUrl(address) + "/v1/hello", null, null);
            if (fp == null) throw new ShellError("offline", "No certificate from the device");
            var res = await Send(http, HttpMethod.Post, BaseUrl(address) + "/v1/pair",
                new { name = Environment.MachineName, platform = Const.Platform }, null);
            var job = new PairJob { Address = address, Fp = fp, Hello = hello, Code = Ids.PairCode(Identity.Fingerprint, fp), State = res.Str("state") ?? "pending", Note = res.Str("note") };
            var hostCode = res.Str("code");
            if (hostCode != null && hostCode.Replace(" ", "") != job.Code)
                throw new ShellError("forbidden", "The pairing code doesn't match — something is between you and that device. Pairing aborted.");
            pairing[address] = job;
            if (job.State == "accepted") Finish(job);
            else _ = Task.Run(() => Poll(job));
            return new { state = job.State, code = job.Code, id = hello.Str("id"), name = hello.Str("name"), platform = hello.Str("platform"), address, note = job.Note };
        }

        static async Task Poll(PairJob job)
        {
            using var http = Create(job.Fp, null, TimeSpan.FromSeconds(40));
            var deadline = DateTime.UtcNow.AddSeconds(135);
            while (!job.Cts.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                try
                {
                    var r = await Send(http, HttpMethod.Get, BaseUrl(job.Address) + "/v1/pair", null, null, job.Cts.Token);
                    var st = r.Str("state") ?? "pending";
                    if (st != "pending") { job.State = st; break; }
                }
                catch (OperationCanceledException) { return; }
                catch (ShellError) { try { await Task.Delay(2000, job.Cts.Token); } catch { return; } }
            }
            if (job.State == "pending") job.State = "expired";
            if (job.State == "accepted") Finish(job);
            else { job.Done.TrySetResult(true); Notify?.Invoke("pair", new { address = job.Address, state = job.State }); }
        }

        static void Finish(PairJob job)
        {
            var h = job.Hello;
            var peer = new Peer
            {
                Id = h.Str("id"), Name = Ids.CleanName(h.Str("name")), Platform = h.Str("platform"), Fingerprint = job.Fp,
                Address = job.Address, Port = Const.Port, PairedAt = Const.Now, Version = h.Str("version"),
            };
            UpdateFromHello(peer, h);
            lock (gate) { peers.RemoveAll(x => x.Id == peer.Id); peers.Add(peer); }
            Save();
            job.State = "accepted";
            job.Done.TrySetResult(true);
            Notify?.Invoke("pair", new { address = job.Address, state = "accepted", device = Describe(peer) });
            Notify?.Invoke("peers", new { });
        }

        public static async Task<object> PairWait(string address)
        {
            if (address == null) address = pairing.Keys.FirstOrDefault();
            if (address == null || !pairing.TryGetValue(address, out var job)) return new { state = "expired" };
            await Task.WhenAny(job.Done.Task, Task.Delay(140_000));
            var p = job.State == "accepted" ? Find(job.Hello.Str("id")) : null;
            if (job.State != "pending") pairing.TryRemove(address, out _);
            return new { state = job.State, device = p != null ? Describe(p) : null };
        }

        public static object PairCancel(string address)
        {
            foreach (var k in pairing.Keys.Where(k => address == null || k == address).ToList())
                if (pairing.TryRemove(k, out var j)) { j.Cts.Cancel(); j.State = "cancelled"; j.Done.TrySetResult(true); }
            return new { ok = true };
        }

        public static async Task<object> Unpair(string id)
        {
            var p = Find(id);
            if (p != null && SessionOf(id) != null) { try { await Api(id, HttpMethod.Delete, "/v1/session"); } catch { } }
            DropSession(id);
            lock (gate) peers.RemoveAll(x => x.Id == id);
            foreach (var k in clients.Keys.Where(k => k.StartsWith(id + "|")).ToList()) if (clients.TryRemove(k, out var c)) c.Dispose();
            Save();
            return new { ok = true };
        }

        // ------------------------------------------------------------------ sessions
        public static async Task<object> OpenSession(string id, string password)
        {
            var p = Find(id) ?? throw new ShellError("not_paired", "Unknown device");
            var r = await Send(Http(p), HttpMethod.Post, BaseUrl(p) + "/v1/session", new { password }, null);
            sessions[id] = new PeerSession { Token = r.Str("token"), OpenedAt = Const.Now };
            var host = r.Prop("host");
            if (host.ValueKind == JsonValueKind.Object) { UpdateFromHello(p, host); Save(); }
            online[id] = true;
            Notify?.Invoke("session", new { id, open = true });
            return new { expiresIn = r.Long("expiresIn", 600), expiresAt = r.Long("expiresAt"), host = host.ValueKind == JsonValueKind.Object ? (object)host : null };
        }

        public static async Task<object> StepUp(string id, string password)
        {
            var r = await Api(id, HttpMethod.Post, "/v1/session/stepup", new { password });
            var s = SessionOf(id);
            if (s != null) s.StepUpUntil = r.Long("stepUpUntil");
            return new { stepUpUntil = r.Long("stepUpUntil") };
        }

        public static async Task<object> CloseSession(string id)
        {
            try { await Api(id, HttpMethod.Delete, "/v1/session"); } catch { }
            DropSession(id);
            return new { ok = true };
        }

        // ------------------------------------------------------------------ downloads
        public static Task Download(string id, string remotePath, string dest, Action<long, long> progress, CancellationToken ct) =>
            DownloadV1(id, "/v1/fs/file?path=" + Uri.EscapeDataString(remotePath), dest, progress, ct);

        /// <summary>Downloads any GET resource of the peer, given as a "/v1/…" path (+ query), e.g. /v1/photos/&lt;id&gt;/file.</summary>
        public static async Task DownloadV1(string id, string v1PathAndQuery, string dest, Action<long, long> progress, CancellationToken ct)
        {
            var p = Find(id) ?? throw new ShellError("not_paired", "Unknown device");
            var s = SessionOf(id) ?? throw new ShellError("no_session", "Open a session first");
            if (v1PathAndQuery == null || !v1PathAndQuery.StartsWith("/v1/", StringComparison.Ordinal))
                throw new ShellError("bad_request", "Not a /v1/ path", 400);
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl(p) + v1PathAndQuery);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.Token);
            using var res = await Http(p).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
            {
                JsonElement j = default;
                try { j = J.Parse(await res.Content.ReadAsStringAsync(ct)); } catch { }
                if ((int)res.StatusCode == 401) DropSession(id);
                throw new ShellError(j.Str("code") ?? "http_" + (int)res.StatusCode, j.Str("error") ?? res.ReasonPhrase, (int)res.StatusCode, j);
            }
            long total = res.Content.Headers.ContentLength ?? -1, done = 0;
            var part = dest + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            try
            {
                await using (var src = await res.Content.ReadAsStreamAsync(ct))
                await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                {
                    var buf = new byte[1 << 16];
                    var last = Stopwatch.StartNew();
                    int n;
                    while ((n = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await fs.WriteAsync(buf.AsMemory(0, n), ct);
                        done += n;
                        if (last.ElapsedMilliseconds > 200) { progress?.Invoke(done, total); last.Restart(); }
                    }
                }
                File.Move(part, dest, true);
                progress?.Invoke(done, total < 0 ? done : total);
            }
            catch { try { File.Delete(part); } catch { } throw; }
        }

        public static string Sha(string s) => Ids.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 16);
    }
}
