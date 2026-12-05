using System.Collections.Concurrent;
using System.Text.Json;

namespace DevCon.Host
{
    sealed class PairedDevice
    {
        public string Id { get; set; }
        public string Fingerprint { get; set; }
        public string Name { get; set; }
        public string Platform { get; set; }
        public long PairedAt { get; set; }
    }

    sealed class HostSettings
    {
        public string PasswordHash { get; set; }
        public string PasswordSalt { get; set; }
        public int PasswordIterations { get; set; }
        public List<PairedDevice> Devices { get; set; } = new List<PairedDevice>();
        public bool Sharing { get; set; } = true;
        public Dictionary<string, bool> Caps { get; set; } = new Dictionary<string, bool>();
        public string ReceiveFolder { get; set; }
    }

    /// <summary>host.json in C:\ProgramData\DevCon (SYSTEM + Administrators only).</summary>
    sealed class HostStore
    {
        public static readonly string[] AllCaps = { "info", "files", "screen", "power", "rdp" };
        readonly string file = Path.Combine(Paths.HostDir, "host.json");
        readonly object gate = new object();
        public HostSettings S { get; private set; }

        public HostStore()
        {
            try { if (File.Exists(file)) S = J.D<HostSettings>(File.ReadAllText(file)); }
            catch (Exception e) { Log.Write("host.json unreadable: " + e.Message); }
            S ??= new HostSettings();
            S.Devices ??= new List<PairedDevice>();
            S.Caps ??= new Dictionary<string, bool>();
            foreach (var c in AllCaps) if (!S.Caps.ContainsKey(c)) S.Caps[c] = true;
        }

        public void Save() { lock (gate) J.WriteFileAtomic(file, J.S(S)); }

        public bool PasswordSet => !string.IsNullOrEmpty(S.PasswordHash);

        public void SetPassword(string pw)
        {
            var (h, s) = Ids.HashPassword(pw);
            lock (gate) { S.PasswordHash = h; S.PasswordSalt = s; S.PasswordIterations = Ids.PbkdfIterations; }
            Save();
        }

        public bool CheckPassword(string pw) => PasswordSet && Ids.CheckPassword(pw, S.PasswordHash, S.PasswordSalt, S.PasswordIterations);

        public PairedDevice FindByFp(string fp) { lock (gate) return S.Devices.FirstOrDefault(d => d.Fingerprint == fp); }
        public PairedDevice FindById(string id) { lock (gate) return S.Devices.FirstOrDefault(d => d.Id == id); }
        public List<PairedDevice> Devices() { lock (gate) return S.Devices.ToList(); }

        public void AddDevice(PairedDevice d)
        {
            lock (gate) { S.Devices.RemoveAll(x => x.Fingerprint == d.Fingerprint || x.Id == d.Id); S.Devices.Add(d); }
            Save();
        }

        public PairedDevice RemoveDevice(string id)
        {
            PairedDevice d;
            lock (gate) { d = S.Devices.FirstOrDefault(x => x.Id == id); if (d != null) S.Devices.Remove(d); }
            if (d != null) Save();
            return d;
        }

        public bool Cap(string name) { lock (gate) return S.Caps.TryGetValue(name, out var v) && v; }
        public string[] EnabledCaps() { lock (gate) return AllCaps.Where(c => S.Caps.TryGetValue(c, out var v) && v).ToArray(); }
        public Dictionary<string, bool> Caps() { lock (gate) return new Dictionary<string, bool>(S.Caps); }
        public void SetCap(string name, bool on)
        {
            if (!AllCaps.Contains(name)) throw new ArgumentException("Unknown capability " + name);
            lock (gate) S.Caps[name] = on;
            Save();
        }

        public string ReceiveFolder
        {
            get
            {
                var f = S.ReceiveFolder;
                if (!string.IsNullOrEmpty(f)) return f;
                return Directory.Exists(@"E:\") ? @"E:\FromPhone" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "FromPhone");
            }
            set { lock (gate) S.ReceiveFolder = value; Save(); }
        }
    }

    // ===================================================================== audit
    sealed class AuditEntry
    {
        public long Time { get; set; }
        public string Client { get; set; }
        public string ClientId { get; set; }
        public string Address { get; set; }
        public string Action { get; set; }
        public string Target { get; set; }
        public string Result { get; set; }
    }

    /// <summary>Audit log: one JSON line per request in C:\ProgramData\DevCon\audit\yyyy-MM-dd.jsonl, kept 30 days.</summary>
    sealed class Audit
    {
        readonly string dir = Path.Combine(Paths.HostDir, "audit");
        readonly object gate = new object();
        DateTime lastPrune = DateTime.MinValue;

        public void Write(AuditEntry e)
        {
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, DateTime.UtcNow.ToString("yyyy-MM-dd") + ".jsonl"), J.S(e) + "\n");
                    if ((DateTime.UtcNow - lastPrune).TotalHours > 6) Prune();
                }
                catch { }
            }
        }

        void Prune()
        {
            lastPrune = DateTime.UtcNow;
            foreach (var f in Directory.GetFiles(dir, "*.jsonl"))
                if (DateTime.TryParse(Path.GetFileNameWithoutExtension(f), out var d) && d < DateTime.UtcNow.Date.AddDays(-30))
                    try { File.Delete(f); } catch { }
        }

        /// <summary>Newest first.</summary>
        public List<AuditEntry> Read(int limit)
        {
            limit = Math.Clamp(limit, 1, 5000);
            var list = new List<AuditEntry>();
            lock (gate)
            {
                if (!Directory.Exists(dir)) return list;
                foreach (var f in Directory.GetFiles(dir, "*.jsonl").OrderByDescending(x => x))
                {
                    string[] lines;
                    try { lines = File.ReadAllLines(f); } catch { continue; }
                    for (int i = lines.Length - 1; i >= 0 && list.Count < limit; i--)
                        try { list.Add(J.D<AuditEntry>(lines[i])); } catch { }
                    if (list.Count >= limit) break;
                }
            }
            return list;
        }
    }

    // ===================================================================== sessions
    sealed class Session
    {
        public string Token;
        public string Fp;
        public string DeviceId;
        public string Name;
        public string Address;
        public long Created;
        public long LastUsed;
        public long StepUpUntil;
    }

    /// <summary>Lockout bookkeeping for one fingerprint (persisted in lockout.json).</summary>
    sealed class LockState
    {
        public List<long> Attempts { get; set; } = new List<long>();
        public long LockedUntil { get; set; }
    }

    /// <summary>
    /// Session tokens (§1.5): bound to the client fingerprint, idle 10 min, absolute 12 h; lockout after 5 wrong passwords in 15 min.
    /// Password attempts: one at a time per fingerprint; each attempt is counted (and saved to disk) BEFORE the slow PBKDF2
    /// check and removed again only when the password was right, so neither parallel requests nor a restart reset the count.
    /// </summary>
    sealed class Sessions
    {
        public const long IdleMs = 10 * 60 * 1000, AbsoluteMs = 12L * 3600 * 1000, StepUpMs = 5 * 60 * 1000;
        public const int MaxFailures = 5;
        const long LockWindowMs = 15 * 60 * 1000;
        readonly ConcurrentDictionary<string, Session> byToken = new ConcurrentDictionary<string, Session>();
        readonly Dictionary<string, LockState> locks;
        readonly HashSet<string> inFlight = new HashSet<string>();
        readonly string lockFile = Path.Combine(Paths.HostDir, "lockout.json");

        public Sessions()
        {
            try { if (File.Exists(lockFile)) locks = J.D<Dictionary<string, LockState>>(File.ReadAllText(lockFile)); }
            catch (Exception e) { Log.Write("lockout.json unreadable: " + e.Message); }
            locks ??= new Dictionary<string, LockState>();
        }

        /// <summary>(session, reason) — "logout", "expired", "unpaired", "disconnected", "sharing_off".</summary>
        public event Action<Session, string> Ended;
        public event Action Changed;

        public Session Create(string fp, string deviceId, string name, string address)
        {
            var now = Const.Now;
            var s = new Session { Token = Ids.Token(), Fp = fp, DeviceId = deviceId, Name = name, Address = address, Created = now, LastUsed = now };
            byToken[s.Token] = s;
            Changed?.Invoke();
            return s;
        }

        /// <summary>Valid only over the same client certificate and within the timeouts; touches the idle timer.</summary>
        public Session Validate(string token, string fp)
        {
            if (string.IsNullOrEmpty(token) || !byToken.TryGetValue(token, out var s)) return null;
            if (!Ids.SecretEquals(s.Fp, fp)) return null;
            var now = Const.Now;
            if (now - s.LastUsed > IdleMs || now - s.Created > AbsoluteMs) { End(s, "expired"); return null; }
            s.LastUsed = now;
            return s;
        }

        public void Touch(Session s) { if (s != null) s.LastUsed = Const.Now; }

        public void End(Session s, string reason)
        {
            if (s != null && byToken.TryRemove(s.Token, out _)) { Ended?.Invoke(s, reason); Changed?.Invoke(); }
        }

        public void EndDevice(string deviceId, string reason)
        {
            foreach (var s in byToken.Values.Where(x => x.DeviceId == deviceId).ToList()) End(s, reason);
        }

        public void EndAll(string reason) { foreach (var s in byToken.Values.ToList()) End(s, reason); }

        public void Sweep()
        {
            var now = Const.Now;
            foreach (var s in byToken.Values.ToList())
                if (now - s.LastUsed > IdleMs || now - s.Created > AbsoluteMs) End(s, "expired");
        }

        public List<Session> All() => byToken.Values.OrderBy(s => s.Created).ToList();

        /// <summary>Starts the only password attempt allowed in flight for <paramref name="fp"/>; false if one is running.</summary>
        public bool BeginAttempt(string fp) { lock (inFlight) return inFlight.Add(fp); }
        public void EndAttempt(string fp) { lock (inFlight) inFlight.Remove(fp); }

        LockState StateOf(string fp, long now)
        {
            if (!locks.TryGetValue(fp, out var st)) locks[fp] = st = new LockState();
            st.Attempts ??= new List<long>();
            st.Attempts.RemoveAll(t => now - t > LockWindowMs);
            return st;
        }

        void SaveLocks(long now)
        {
            foreach (var k in locks.Where(kv => kv.Value.LockedUntil <= now && (kv.Value.Attempts == null || kv.Value.Attempts.All(t => now - t > LockWindowMs))).Select(kv => kv.Key).ToList())
                locks.Remove(k);
            try { Directory.CreateDirectory(Paths.HostDir); J.WriteFileAtomic(lockFile, J.S(locks)); }
            catch (Exception e) { Log.Write("lockout.json: " + e.Message); }
        }

        /// <summary>True while <paramref name="fp"/> is locked out (also when 5 attempts are already counted, e.g. before a crash).</summary>
        public bool IsLocked(string fp, out long until)
        {
            lock (locks)
            {
                var now = Const.Now;
                var st = StateOf(fp, now);
                if (st.LockedUntil <= now && st.Attempts.Count >= MaxFailures)
                {
                    st.Attempts.Clear(); st.LockedUntil = now + LockWindowMs; SaveLocks(now);
                }
                until = st.LockedUntil;
                return until > now;
            }
        }

        /// <summary>Counts an attempt as a failure (saved) before the password is checked; returns how many are now counted.</summary>
        public int CountAttempt(string fp)
        {
            lock (locks)
            {
                var now = Const.Now;
                var st = StateOf(fp, now);
                st.Attempts.Add(now);
                SaveLocks(now);
                return st.Attempts.Count;
            }
        }

        /// <summary>After a wrong password: locks <paramref name="fp"/> out if the limit is reached; true when this one triggers it.</summary>
        public bool LockIfExceeded(string fp)
        {
            lock (locks)
            {
                var now = Const.Now;
                var st = StateOf(fp, now);
                if (st.Attempts.Count < MaxFailures) return false;
                st.Attempts.Clear(); st.LockedUntil = now + LockWindowMs;
                SaveLocks(now);
                return true;
            }
        }

        /// <summary>Right password: forgets the counted attempts of <paramref name="fp"/>.</summary>
        public void Succeeded(string fp)
        {
            lock (locks)
            {
                if (locks.Remove(fp)) SaveLocks(Const.Now);
            }
        }
    }

    // ===================================================================== pairing
    sealed class PairRequest
    {
        public string Id;
        public string Fp;
        public string DeviceId;
        public string Name;
        public string Platform;
        public string Address;
        public string Code;
        public long Created;
        public long Expires;
        public string State = "pending";       // pending | accepted | declined | expired
        public TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Pairing requests (§1.4): accept only on the host, 120 s, max 3 open, max 10/hour per address.</summary>
    sealed class Pairing
    {
        const long TimeoutMs = 120_000, HourMs = 3_600_000;
        readonly object gate = new object();
        readonly Dictionary<string, PairRequest> byFp = new Dictionary<string, PairRequest>();
        readonly Dictionary<string, List<long>> perAddress = new Dictionary<string, List<long>>();
        readonly Dictionary<string, long> ignoredUntil = new Dictionary<string, long>();
        readonly HostStore store;

        public event Action<PairRequest> Requested;
        public event Action<PairRequest> Resolved;

        public Pairing(HostStore store) { this.store = store; }

        public sealed class Refused : Exception { public Refused(string m) : base(m) { } }

        public PairRequest Start(string fp, string deviceId, string name, string platform, string address, string hostFp)
        {
            PairRequest r;
            lock (gate)
            {
                var now = Const.Now;
                Expire(now);
                if (ignoredUntil.TryGetValue(address, out var ig) && ig > now) throw new Refused("Too many pairing requests; try again later");
                if (!perAddress.TryGetValue(address, out var l)) perAddress[address] = l = new List<long>();
                l.RemoveAll(t => now - t > HourMs);
                l.Add(now);
                if (l.Count > 10) { ignoredUntil[address] = now + HourMs; throw new Refused("Too many pairing requests; try again in an hour"); }

                if (byFp.TryGetValue(fp, out var existing) && existing.State == "pending") return existing;
                if (byFp.Values.Count(x => x.State == "pending") >= 3) throw new Refused("Too many open pairing requests");
                r = new PairRequest
                {
                    Id = Ids.Token(9), Fp = fp, DeviceId = deviceId, Name = Ids.CleanName(name), Platform = Ids.CleanName(platform, "unknown"),
                    Address = address, Code = Ids.PairCode(fp, hostFp), Created = now, Expires = now + TimeoutMs,
                };
                byFp[fp] = r;
            }
            Requested?.Invoke(r);
            _ = Task.Delay(TimeSpan.FromMilliseconds(TimeoutMs + 500)).ContinueWith(_ => { lock (gate) Expire(Const.Now); });
            return r;
        }

        void Expire(long now)
        {
            foreach (var r in byFp.Values.ToList())
            {
                if (r.State == "pending" && now > r.Expires) { r.State = "expired"; r.Done.TrySetResult(true); Resolved?.Invoke(r); }
                if (r.State != "pending" && now - r.Created > 10 * 60_000) byFp.Remove(r.Fp);
            }
        }

        public PairRequest Get(string fp) { lock (gate) { Expire(Const.Now); return byFp.TryGetValue(fp, out var r) ? r : null; } }

        public List<PairRequest> Pending() { lock (gate) { Expire(Const.Now); return byFp.Values.Where(r => r.State == "pending").ToList(); } }

        /// <summary>Only called from the tray app's dialog (a tap on the host).</summary>
        public bool Decide(string id, bool accept)
        {
            PairRequest r;
            lock (gate)
            {
                Expire(Const.Now);
                r = byFp.Values.FirstOrDefault(x => x.Id == id && x.State == "pending");
                if (r == null) return false;
                r.State = accept ? "accepted" : "declined";
            }
            if (accept)
                store.AddDevice(new PairedDevice { Id = r.DeviceId, Fingerprint = r.Fp, Name = r.Name, Platform = r.Platform, PairedAt = Const.Now });
            r.Done.TrySetResult(true);
            Resolved?.Invoke(r);
            return true;
        }
    }
}
