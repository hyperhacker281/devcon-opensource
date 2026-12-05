using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;

namespace DevCon.Host
{
    /// <summary>The Windows service (session 0, LocalSystem, starts at boot).</summary>
    sealed class HostService : ServiceBase
    {
        HostCore core;
        public HostService() { ServiceName = Const.ServiceName; CanShutdown = true; CanHandlePowerEvent = true; CanStop = true; }
        protected override void OnStart(string[] args)
        {
            Log.Dir = Paths.HostDir; Log.FileName = "host.log";
            RequestAdditionalTime(60000);      // first start creates the TPM key and firewall rules
            core = new HostCore();
            core.Start();
        }
        protected override void OnStop() { try { core?.StopAsync().Wait(15000); } catch { } }
        protected override void OnShutdown() => OnStop();
        protected override bool OnPowerEvent(PowerBroadcastStatus s)
        {
            if (s == PowerBroadcastStatus.ResumeSuspend || s == PowerBroadcastStatus.ResumeAutomatic) core?.Kick();
            return true;
        }
    }

    /// <summary>Owns all host state; (re)binds the listener whenever the Tailscale addresses or the sharing switch change.</summary>
    sealed class HostCore
    {
        public DeviceIdentity Identity { get; private set; }
        public HostStore Store { get; } = new HostStore();
        public Audit Audit { get; } = new Audit();
        public Sessions Sessions { get; } = new Sessions();
        public Pairing Pairing { get; }
        public FileApi Files { get; }
        public LiveHub Live { get; }
        public RdpGate Rdp { get; } = new RdpGate();
        public PipeServer Pipe { get; }
        public ScreenHub Screen { get; }
        HostServer server;
        readonly SemaphoreSlim kick = new SemaphoreSlim(0);
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        Task loop;
        System.Threading.Timer sweep;

        public HostCore()
        {
            Pairing = new Pairing(Store);
            Files = new FileApi(Store);
            Live = new LiveHub(this);
            Pipe = new PipeServer(this);
            Screen = new ScreenHub(this);
        }

        public bool TrayConnected => Pipe.Count > 0;

        public void Start()
        {
            Directory.CreateDirectory(Paths.HostDir);
            Identity = DeviceIdentity.LoadOrCreate(Path.Combine(Paths.HostDir, "identity"), "DevConHostKey", machine: true);
            Log.Write($"DevCon Host {Const.Version} starting · id {Identity.DeviceId} · key {Identity.KeyKind}");
            server = new HostServer(this);
            Firewall.EnsureHostRule();
            Rdp.Start();
            Sessions.Ended += (s, reason) => { Live.EndSession(s, reason); Screen.EndSession(s, reason); };
            Sessions.Changed += () => Pipe.Broadcast("sessions", SessionList());
            Pairing.Requested += r => { Pipe.Broadcast("pairRequest", PairInfo(r)); Audit.Write(new AuditEntry { Time = Const.Now, Client = r.Name, Address = r.Address, Action = "PAIR", Target = "request", Result = "pending" }); };
            Pairing.Resolved += r => { Pipe.Broadcast("pairUpdate", PairInfo(r)); Audit.Write(new AuditEntry { Time = Const.Now, Client = r.Name, ClientId = r.DeviceId, Address = r.Address, Action = "PAIR", Target = "decision", Result = r.State }); };
            Pipe.Start(stop.Token);
            NetworkChange.NetworkAddressChanged += (_, __) => Kick();
            sweep = new System.Threading.Timer(_ => { try { Sessions.Sweep(); Live.PushInfo(); } catch (Exception e) { Log.Write("sweep: " + e.Message); } }, null, 30000, 30000);
            loop = Task.Run(BindLoop);
        }

        public void Kick() { try { kick.Release(); } catch { } }

        async Task BindLoop()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var want = Store.S.Sharing ? Tailnet.LocalAddresses() : new List<IPAddress>();
                    var have = server.Bound;
                    if (!want.Select(a => a.ToString()).SequenceEqual(have.Select(a => a.ToString())))
                    {
                        await server.StopAsync();
                        if (want.Count > 0)
                        {
                            try { await server.StartAsync(want); }
                            catch (Exception e) { Log.Write("listen failed (retrying): " + e.Message); await server.StopAsync(); }
                        }
                        else Log.Write(Store.S.Sharing ? "no Tailscale address: not listening" : "sharing is off: not listening");
                        Pipe.Broadcast("status", Status());
                    }
                }
                catch (Exception e) { Log.Write("bind loop: " + e); }
                try { await kick.WaitAsync(TimeSpan.FromSeconds(15), stop.Token); } catch (OperationCanceledException) { break; }
                await Task.Delay(1000);   // address changes come in bursts
                while (kick.CurrentCount > 0) kick.Wait(0);
            }
        }

        public async Task StopAsync()
        {
            stop.Cancel();
            sweep?.Dispose();
            Sessions.EndAll("host_stopped");
            try { Screen.Shutdown(); } catch { }
            try { await server.StopAsync(); } catch { }
            Rdp.Stop();
            Pipe.Stop();
        }

        /// <summary>Password check for /v1/session and /v1/session/stepup with the lockout rules.</summary>
        public Session Login(string fp, PairedDevice dev, string ip, string password, bool stepUp, Session existing)
        {
            if (!Store.PasswordSet) throw new ApiError(403, "forbidden", "No connection password is set on " + Environment.MachineName + " yet. Set one from the DevCon tray icon there.");
            VerifyPassword(fp, password, () =>
            {
                Pipe.Broadcast("notify", new { title = "DevCon: device locked out", text = $"{dev.Name} entered a wrong connection password {Sessions.MaxFailures} times and is locked out for 15 minutes." });
                Audit.Write(new AuditEntry { Time = Const.Now, Client = dev.Name, ClientId = dev.Id, Address = ip, Action = "LOCKOUT", Target = "", Result = "locked_out" });
            });
            if (stepUp) { existing.StepUpUntil = Const.Now + Sessions.StepUpMs; Sessions.Touch(existing); return existing; }
            var s = Sessions.Create(fp, dev.Id, dev.Name, ip);
            Pipe.Broadcast("notify", new { title = "DevCon", text = $"🔒 {dev.Name} connected" });
            return s;
        }

        /// <summary>Key for the lockout of password checks made on this PC through the tray pipe (change password, accept pairing).</summary>
        public const string OwnerKey = "(owner)";

        /// <summary>
        /// Checks the connection password with the lockout rules for <paramref name="key"/> (a client fingerprint or <see cref="OwnerKey"/>):
        /// one attempt in flight per key (others get 429 busy); the attempt is counted as a failure and saved before PBKDF2 runs,
        /// and forgotten only when the password is right. Throws 401/429; <paramref name="onLockout"/> runs when this attempt locks.
        /// </summary>
        public void VerifyPassword(string key, string password, Action onLockout = null)
        {
            if (!Sessions.BeginAttempt(key)) throw new ApiError(429, "busy", "Another password attempt is still being checked. Try again in a moment.");
            try
            {
                if (Sessions.IsLocked(key, out var until)) throw new ApiError(429, "locked_out", "Too many wrong passwords. Try again later.", new { until });
                var counted = Sessions.CountAttempt(key);
                if (Store.CheckPassword(password ?? "")) { Sessions.Succeeded(key); return; }
                if (Sessions.LockIfExceeded(key))
                {
                    try { onLockout?.Invoke(); } catch { }
                    throw new ApiError(429, "locked_out", "Too many wrong passwords. Try again in 15 minutes.", new { until = Const.Now + 15 * 60_000 });
                }
                throw new ApiError(401, "bad_password", "Wrong password", new { remaining = Math.Max(0, Sessions.MaxFailures - counted) });
            }
            finally { Sessions.EndAttempt(key); }
        }

        public bool LockViaTray() => Pipe.Broadcast("lock", new { }) > 0;

        public object Status() => new
        {
            sharing = Store.S.Sharing,
            listening = server?.Bound.Count > 0,
            passwordSet = Store.PasswordSet,
            address = server?.Bound.FirstOrDefault()?.ToString() ?? Tailnet.LocalAddresses().FirstOrDefault()?.ToString(),
            addresses = Tailnet.LocalAddresses().Select(a => a.ToString()).ToArray(),
            port = Const.Port,
            id = Identity?.DeviceId,
            name = Environment.MachineName,
            platform = Const.Platform,
            fingerprint = Identity?.Fingerprint,
            keyKind = Identity?.KeyKind,
            version = Const.Version,
            receiveFolder = Store.ReceiveFolder,
            sessions = SessionList(),
            pending = Pairing.Pending().Select(PairInfo).ToArray(),
        };

        public object[] SessionList() => Sessions.All().Select(s => (object)new
        {
            clientId = s.DeviceId, name = s.Name, address = s.Address, since = s.Created, lastActive = s.LastUsed, stepUpUntil = s.StepUpUntil,
        }).ToArray();

        public static object PairInfo(PairRequest r) => new
        {
            id = r.Id, deviceId = r.DeviceId, name = r.Name, platform = r.Platform, address = r.Address, code = r.Code, expiresAt = r.Expires, state = r.State,
        };

        public void SetSharing(bool on)
        {
            Store.S.Sharing = on; Store.Save();
            if (!on) Sessions.EndAll("sharing_off");
            Audit.Write(new AuditEntry { Time = Const.Now, Client = "(owner)", Action = "SHARING", Target = on ? "on" : "off", Result = "ok" });
            Kick();
        }

        public void Unpair(string id)
        {
            var d = Store.RemoveDevice(id);
            Sessions.EndDevice(id, "unpaired");
            if (d != null) Audit.Write(new AuditEntry { Time = Const.Now, Client = d.Name, ClientId = d.Id, Action = "UNPAIR", Target = "", Result = "ok" });
        }
    }

    /// <summary>/v1/ws live channel (§4): topics info (every 30 s) and session.</summary>
    sealed class LiveHub
    {
        sealed class Conn { public WebSocket Ws; public Session S; public HashSet<string> Subs = new HashSet<string>(); public SemaphoreSlim SendLock = new SemaphoreSlim(1, 1); }
        readonly HostCore core;
        readonly ConcurrentDictionary<Conn, byte> conns = new ConcurrentDictionary<Conn, byte>();
        public LiveHub(HostCore core) { this.core = core; }

        public async Task Serve(WebSocket ws, Session s, CancellationToken ct)
        {
            var c = new Conn { Ws = ws, S = s };
            conns[c] = 0;
            try
            {
                var buf = new byte[16 * 1024];
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, r.Count);
                        if (ms.Length > 64 * 1024) return;
                    } while (!r.EndOfMessage);
                    core.Sessions.Touch(s);       // an open, active live channel keeps the session from idling out
                    try
                    {
                        var msg = J.Parse(Encoding.UTF8.GetString(ms.ToArray()));
                        var sub = msg.Prop("sub");
                        if (sub.ValueKind == JsonValueKind.Array)
                        {
                            lock (c.Subs) foreach (var t in sub.EnumerateArray()) if (t.ValueKind == JsonValueKind.String) c.Subs.Add(t.GetString());
                            bool wantsInfo; lock (c.Subs) wantsInfo = c.Subs.Contains("info");
                            if (wantsInfo && core.Store.Cap("info")) await Send(c, "info", SysInfo.Get());
                        }
                    }
                    catch { }
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally { conns.TryRemove(c, out _); }
        }

        async Task Send(Conn c, string topic, object data)
        {
            var bytes = Encoding.UTF8.GetBytes(J.S(new { topic, data }));
            await c.SendLock.WaitAsync();
            try { if (c.Ws.State == WebSocketState.Open) await c.Ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None); }
            catch { }
            finally { c.SendLock.Release(); }
        }

        public void PushInfo()
        {
            if (conns.IsEmpty || !core.Store.Cap("info")) return;
            var targets = conns.Keys.Where(c => { lock (c.Subs) return c.Subs.Contains("info"); }).ToList();
            if (targets.Count == 0) return;
            foreach (var c in targets) { if (core.Sessions.Validate(c.S.Token, c.S.Fp) != null) core.Sessions.Touch(c.S); }
            var info = SysInfo.Get();
            foreach (var c in targets) _ = Send(c, "info", info);
        }

        public void EndSession(Session s, string reason)
        {
            foreach (var c in conns.Keys.Where(x => x.S.Token == s.Token).ToList())
            {
                _ = Task.Run(async () =>
                {
                    await Send(c, "session", new { @event = "ending", reason });
                    try { await c.Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None); } catch { }
                    try { c.Ws.Abort(); } catch { }
                });
            }
        }
    }

    /// <summary>
    /// Local named pipe \\.\pipe\DevConHost between the service and the tray app (session 0 can't show UI).
    /// ACL: SYSTEM + the owner's SID recorded at install (INTERACTIVE if none). Newline-delimited JSON:
    ///   tray → host  {id, op, args}          host → tray  {re, ok, data}  and events {ev, data}
    /// </summary>
    sealed class PipeServer
    {
        sealed class Conn { public NamedPipeServerStream Pipe; public StreamWriter W; public SemaphoreSlim Lock = new SemaphoreSlim(1, 1); public string User; }
        readonly HostCore core;
        readonly ConcurrentDictionary<Conn, byte> conns = new ConcurrentDictionary<Conn, byte>();
        CancellationToken ct;
        public PipeServer(HostCore core) { this.core = core; }
        public int Count => conns.Count;

        public static string OwnerSidFile => Path.Combine(Paths.HostDir, "owner.sid");
        static string OwnerSid() { try { return File.ReadAllText(OwnerSidFile).Trim(); } catch { return null; } }

        PipeSecurity Security()
        {
            var ps = new PipeSecurity();
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            var owner = OwnerSid();
            var user = owner != null ? new SecurityIdentifier(owner) : new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
            ps.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
            return ps;
        }

        public void Start(CancellationToken token)
        {
            ct = token;
            _ = Task.Run(AcceptLoop);
        }

        public void Stop() { foreach (var c in conns.Keys) try { c.Pipe.Dispose(); } catch { } }

        async Task AcceptLoop()
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream p = null;
                try
                {
                    p = NamedPipeServerStreamAcl.Create(Const.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security());
                    await p.WaitForConnectionAsync(ct);
                    string sid = null, name = null;
                    try { (sid, name) = Native.PipeClientUser(p.SafePipeHandle); } catch { }
                    var owner = OwnerSid();
                    if (sid == null || (owner != null && sid != owner && sid != "S-1-5-18"))
                    {
                        Log.Write($"pipe: refused {name ?? "unknown"}");
                        p.Dispose();
                        continue;
                    }
                    // Same account is not enough (any program the owner runs has it): the client must be the installed DevCon.exe.
                    string image = null;
                    try { image = Native.PipeClientImage(p.SafePipeHandle); } catch { }
                    if (!TrustedImage(image))
                    {
                        Log.Write($"pipe: refused {name ?? "unknown"} via {image ?? "unknown process"}");
                        p.Dispose();
                        continue;
                    }
                    var conn = new Conn { Pipe = p, W = new StreamWriter(p, new UTF8Encoding(false)) { AutoFlush = true }, User = name };
                    conns[conn] = 0;
                    _ = Task.Run(() => Serve(conn));
                }
                catch (OperationCanceledException) { p?.Dispose(); break; }
                catch (Exception e) { Log.Write("pipe accept: " + e.Message); p?.Dispose(); await Task.Delay(1000); }
            }
        }

        /// <summary>The installed DevCon.exe (HKLM InstallDir, recorded by the elevated installer) or this service's own exe.</summary>
        static bool TrustedImage(string image)
        {
            if (string.IsNullOrEmpty(image)) return false;
            string Norm(string x) { try { return string.IsNullOrEmpty(x) ? null : Path.GetFullPath(x); } catch { return null; } }
            var img = Norm(image);
            if (img == null) return false;
            string installed = null;
            try { installed = Norm(Installer.InstalledExe); } catch { }
            var self = Norm(Environment.ProcessPath);
            return (installed != null && string.Equals(img, installed, StringComparison.OrdinalIgnoreCase))
                || (self != null && string.Equals(img, self, StringComparison.OrdinalIgnoreCase));
        }

        async Task Serve(Conn c)
        {
            try
            {
                using var reader = new StreamReader(c.Pipe, Encoding.UTF8);
                await SendAsync(c, J.S(new { ev = "status", data = core.Status() }));
                foreach (var r in core.Pairing.Pending()) await SendAsync(c, J.S(new { ev = "pairRequest", data = HostCore.PairInfo(r) }));
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    JsonElement msg;
                    try { msg = J.Parse(line); } catch { continue; }
                    var id = msg.Str("id");
                    object data = null; bool ok = true;
                    try { data = Handle(msg.Str("op"), msg.Prop("args")); }
                    catch (ApiError e) { ok = false; data = new { error = e.Message, code = e.Code }; }
                    catch (Exception e) { ok = false; data = new { error = e.Message, code = "error" }; }
                    if (id != null) await SendAsync(c, J.S(new { re = id, ok, data }));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Write("pipe: " + e.Message); }
            finally { conns.TryRemove(c, out _); try { c.Pipe.Dispose(); } catch { } }
        }

        object Handle(string op, JsonElement a)
        {
            switch (op)
            {
                case "status": return core.Status();
                case "setPassword":
                {
                    var pw = a.Str("password") ?? "";
                    if (pw.Length < 8) throw new ApiError(400, "bad_request", "Use at least 8 characters");
                    // once a password exists, changing it needs the current one (constant-time PBKDF2 check, with lockout)
                    if (core.Store.PasswordSet)
                    {
                        try { core.VerifyPassword(HostCore.OwnerKey, a.Str("current") ?? "", OwnerLockout); }
                        catch (ApiError e) when (e.Code == "bad_password") { throw new ApiError(401, "bad_password", "The current password is wrong"); }
                    }
                    core.Store.SetPassword(pw);
                    core.Audit.Write(new AuditEntry { Time = Const.Now, Client = "(owner)", Action = "PASSWORD", Target = "changed", Result = "ok" });
                    Broadcast("status", core.Status());
                    return new { ok = true };
                }
                case "setSharing": core.SetSharing(a.Bool("on")); return new { sharing = core.Store.S.Sharing };
                case "pairedDevices":
                    return core.Store.Devices().Select(d => new { id = d.Id, name = d.Name, platform = d.Platform, fingerprint = d.Fingerprint, pairedAt = d.PairedAt }).ToArray();
                case "unpair": core.Unpair(a.Str("id")); return new { ok = true };
                case "disconnect": core.Sessions.EndDevice(a.Str("clientId") ?? a.Str("id"), "disconnected"); return new { ok = true };
                case "audit": return core.Audit.Read((int)a.Long("limit", 200));
                case "capabilities": return core.Store.Caps();
                case "setCapability": core.Store.SetCap(a.Str("name"), a.Bool("on")); return core.Store.Caps();
                case "pairDecision":
                {
                    // Declining needs nothing; accepting a new device needs the connection password typed on this PC.
                    bool accept = a.Bool("accept");
                    if (accept)
                    {
                        if (!core.Store.PasswordSet) throw new ApiError(403, "forbidden", "Set a connection password before accepting a device");
                        try { core.VerifyPassword(HostCore.OwnerKey, a.Str("password") ?? "", OwnerLockout); }
                        catch (ApiError e) when (e.Code == "bad_password") { throw new ApiError(401, "bad_password", "Wrong connection password"); }
                    }
                    return new { ok = core.Pairing.Decide(a.Str("id"), accept) };
                }
                case "setReceiveFolder":
                {
                    var f = a.Str("path");
                    if (string.IsNullOrWhiteSpace(f) || !Path.IsPathFullyQualified(f) || f.StartsWith(@"\\")) throw new ApiError(400, "forbidden", "Choose a folder on a local drive");
                    core.Files.CheckReceiveFolder(f);
                    Directory.CreateDirectory(f);
                    core.Store.ReceiveFolder = f;
                    return new { receiveFolder = f };
                }
                case "receiveFolderIsDefault": return new { isDefault = string.IsNullOrEmpty(core.Store.S.ReceiveFolder), receiveFolder = core.Store.ReceiveFolder };
                default: throw new ApiError(400, "unsupported", "Unknown op " + op);
            }
        }

        void OwnerLockout()
        {
            Broadcast("notify", new { title = "DevCon: password locked", text = $"The connection password was entered wrongly {Sessions.MaxFailures} times on this PC. Try again in 15 minutes." });
            core.Audit.Write(new AuditEntry { Time = Const.Now, Client = "(owner)", Action = "LOCKOUT", Target = "pipe", Result = "locked_out" });
        }

        async Task SendAsync(Conn c, string line)
        {
            await c.Lock.WaitAsync();
            try { await c.W.WriteLineAsync(line); }
            finally { c.Lock.Release(); }
        }

        /// <summary>Sends an event to every connected tray; returns how many got it.</summary>
        public int Broadcast(string ev, object data)
        {
            var line = J.S(new { ev, data });
            int n = 0;
            foreach (var c in conns.Keys.ToList())
            {
                n++;
                _ = Task.Run(async () => { try { await SendAsync(c, line); } catch { conns.TryRemove(c, out _); } });
            }
            return n;
        }
    }
}
