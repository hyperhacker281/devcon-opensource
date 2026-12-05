using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DevCon.Host
{
    /// <summary>/v1/screen query: ?maxSize=&amp;bitrate=&amp;fps=&amp;display=</summary>
    sealed class ScreenOpts
    {
        public int MaxSize = 1600, Bitrate = 8_000_000, Fps = 60, Display = -1;

        public static ScreenOpts From(IQueryCollection q)
        {
            int I(string k, int def) => q.TryGetValue(k, out var v) && int.TryParse(v.ToString(), out var n) ? n : def;
            var o = new ScreenOpts();
            o.MaxSize = Math.Clamp(I("maxSize", o.MaxSize), 320, 4096);
            o.Bitrate = Math.Clamp(I("bitrate", o.Bitrate), 200_000, 50_000_000);
            o.Fps = Math.Clamp(I("fps", o.Fps), 1, 60);
            o.Display = Math.Clamp(I("display", -1), -1, 15);
            return o;
        }
    }

    /// <summary>
    /// /v1/screen on Windows (§5, Windows host): the service (session 0) can't see the screen, so it starts
    /// "DevCon.exe --capture &lt;pipe&gt;" as SYSTEM inside the active console session (the real console desktop, the lock and
    /// sign-in screen and UAC included), reads H.264 frames from it over a SYSTEM-only pipe and relays them to the viewer;
    /// the viewer's input goes the other way (Ctrl+Alt+Del and lock are done here in the service).
    /// One main viewer at a time (a new one replaces the old). The helper follows console-session changes and is stopped
    /// a few seconds after the last viewer leaves.
    /// </summary>
    sealed class ScreenHub
    {
        readonly HostCore core;
        readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        volatile Viewer viewer;
        volatile Helper helper;
        volatile byte[] lastConfig;
        long stopAt;
        long lastKeyAsk;
        readonly List<long> restarts = new List<long>();
        JsonElement displays; long displaysAt; int listing;
        int ticking;
        long lastSessionTouch;
        readonly System.Threading.Timer timer;

        public ScreenHub(HostCore core)
        {
            this.core = core;
            timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
        }

        // ================================================================== viewer
        public async Task Serve(WebSocket ws, Session s, PairedDevice dev, ScreenOpts o, CancellationToken ct)
        {
            var v = new Viewer(ws, s, o);
            await gate.WaitAsync();
            try
            {
                var old = viewer;
                viewer = v;
                stopAt = 0;
                old?.Close("The screen was opened on " + dev.Name + ".", "busy");
                var h = helper;
                if (h != null && (h.Exited || h.Session != Native.WTSGetActiveConsoleSessionId())) { Stop(h); h = null; }
                if (h == null)
                {
                    try { await StartHelper(o); }
                    catch (Exception e)
                    {
                        Log.Write("screen: helper failed to start: " + e.Message);
                        v.PostText(J.S(new { error = "Couldn't start screen capture on " + Environment.MachineName + ": " + e.Message, code = "unsupported" }));
                        v.Close(null, null);
                    }
                }
                else
                {
                    await h.Send(new { t = "config", maxSize = o.MaxSize, bitrate = o.Bitrate, fps = o.Fps });
                    if (o.Display >= 0) await h.Send(new { t = "display", index = o.Display });
                    var cfg = lastConfig;
                    if (cfg != null) v.Post(cfg, false);
                    await h.Send(new { t = "keyframe" });
                }
            }
            finally { gate.Release(); }

            core.Pipe.Broadcast("notify", new { title = "DevCon", text = "🖥 " + dev.Name + " is viewing this screen" });
            var sender = v.SendLoop();
            try { await Receive(v, ct); }
            finally
            {
                v.Cts.Cancel();
                try { await sender; } catch { }
                await gate.WaitAsync();
                try
                {
                    if (viewer == v)
                    {
                        viewer = null;
                        stopAt = Environment.TickCount64 + 5000;    // keep the helper briefly (pop-out takeover, reconnect)
                        var h = helper;
                        if (h != null) await h.Send(new { t = "releaseAll" });
                    }
                }
                finally { gate.Release(); }
            }
        }

        /// <summary>Answers a refused /v1/screen on the socket itself (every client shell shows the text).</summary>
        public static async Task Refuse(WebSocket ws, string error, string code)
        {
            try
            {
                await ws.SendAsync(Encoding.UTF8.GetBytes(J.S(new { error, code })), WebSocketMessageType.Text, true, CancellationToken.None);
                var reason = error.Length > 100 ? error.Substring(0, 100) : error;
                while (Encoding.UTF8.GetByteCount(reason) > 120) reason = reason.Substring(0, reason.Length - 2);
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None);
            }
            catch { }
        }

        static readonly HashSet<string> Forwarded = new HashSet<string>
        {
            "mouse", "touch", "scroll", "key", "text", "clipboard", "win", "wake",
        };

        async Task Receive(Viewer v, CancellationToken ct)
        {
            var buf = new byte[16 * 1024];
            long lastTouch = 0;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, v.Cts.Token);
            try
            {
                while (v.Ws.State == WebSocketState.Open && !linked.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await v.Ws.ReceiveAsync(new ArraySegment<byte>(buf), linked.Token);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, r.Count);
                        if (ms.Length > 256 * 1024) return;
                    } while (!r.EndOfMessage);
                    if (r.MessageType != WebSocketMessageType.Text) continue;
                    var now = Environment.TickCount64;
                    if (now - lastTouch > 20000) { lastTouch = now; core.Sessions.Touch(v.S); }   // an active screen keeps the session alive
                    JsonElement m;
                    try { m = J.Parse(Encoding.UTF8.GetString(ms.ToArray())); } catch { continue; }
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    if (viewer != v) return;       // replaced
                    await Handle(v, m, ms.ToArray());
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
        }

        async Task Handle(Viewer v, JsonElement m, byte[] raw)
        {
            var t = m.Str("t");
            var h = helper;
            switch (t)
            {
                case "cad":
                    _ = Task.Run(() => Sas(v));
                    return;
                case "lock":
                    _ = Task.Run(() => { try { Power.Do("lock", core.LockViaTray); } catch (Exception e) { Log.Write("screen lock: " + e.Message); } });
                    return;
                case "config":
                    v.O.MaxSize = (int)Math.Clamp(m.Long("maxSize", v.O.MaxSize), 320, 4096);
                    v.O.Bitrate = (int)Math.Clamp(m.Long("bitrate", v.O.Bitrate), 200_000, 50_000_000);
                    v.O.Fps = (int)Math.Clamp(m.Long("fps", v.O.Fps), 1, 60);
                    if (h != null) await h.Send(new { t = "config", maxSize = v.O.MaxSize, bitrate = v.O.Bitrate, fps = v.O.Fps });
                    return;
                case "keyframe":
                    AskKey(h);
                    return;
                case "display":
                    v.O.Display = (int)Math.Clamp(m.Long("index", 0), 0, 15);
                    if (h != null) await h.Send(new { t = "display", index = v.O.Display });
                    return;
            }
            if (t != null && Forwarded.Contains(t) && h != null) await h.SendRaw(raw);
        }

        void AskKey(Helper h)
        {
            var now = Environment.TickCount64;
            if (h == null || now - Interlocked.Read(ref lastKeyAsk) < 500) return;
            Interlocked.Exchange(ref lastKeyAsk, now);
            _ = h.Send(new { t = "keyframe" });
        }

        /// <summary>Ctrl+Alt+Del: SendSAS from the service (needs the SoftwareSASGeneration policy, set by the installer and here).</summary>
        void Sas(Viewer v)
        {
            try
            {
                using (var k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"))
                {
                    var cur = k.GetValue("SoftwareSASGeneration") as int?;
                    if (cur != 1 && cur != 3)
                    {
                        using (var d = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\DevCon"))
                            if (d.GetValue("SasPolicyWas") == null) d.SetValue("SasPolicyWas", cur ?? 0, RegistryValueKind.DWord);   // restored on uninstall
                        k.SetValue("SoftwareSASGeneration", cur == 2 ? 3 : 1, RegistryValueKind.DWord);
                    }
                }
                Launcher.SendSAS(false);
                core.Audit.Write(new AuditEntry { Time = Const.Now, Client = v.S.Name, ClientId = v.S.DeviceId, Address = v.S.Address, Action = "SCREEN", Target = "Ctrl+Alt+Del", Result = "ok" });
            }
            catch (Exception e)
            {
                Log.Write("SendSAS: " + e.Message);
                v.PostText(J.S(new { error = "Ctrl+Alt+Del couldn't be sent: " + e.Message, code = "unsupported" }));
            }
        }

        // ================================================================== helper process
        /// <summary>Starts a helper for the console session (caller holds the gate).</summary>
        async Task<Helper> StartHelper(ScreenOpts o)
        {
            uint session = Native.WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) throw new InvalidOperationException("no console session (the PC is between sessions; try again)");
            lastConfig = null;
            var h = await Helper.Launch(session, false);
            helper = h;
            _ = Task.Run(() => ReadLoop(h));
            await h.Send(new { t = "start", maxSize = o.MaxSize, bitrate = o.Bitrate, fps = o.Fps, display = o.Display });
            Log.Write($"screen: helper {h.Proc.Id} started in session {session}");
            return h;
        }

        void Stop(Helper h)
        {
            if (h == null) return;
            if (helper == h) helper = null;
            h.Dispose();
        }

        async Task ReadLoop(Helper h)
        {
            try
            {
                while (true)
                {
                    var m = await Helper.ReadAsync(h.Pipe);
                    if (m == null) break;
                    Dispatch(h, m);
                }
            }
            catch (Exception e) { if (!h.Disposed) Log.Write("screen: helper pipe: " + e.Message); }
            await HelperGone(h);
        }

        void Dispatch(Helper h, byte[] m)
        {
            switch (m[0])
            {
                case 0x11:   // displays
                    try { var d = J.Parse(Encoding.UTF8.GetString(m, 1, m.Length - 1)).Prop("displays"); if (d.ValueKind == JsonValueKind.Array) { displays = d; displaysAt = Environment.TickCount64; } } catch { }
                    return;
            }
            if (h != helper) return;
            var v = viewer;
            switch (m[0])
            {
                case 0x01: lastConfig = m; v?.Post(m, false); break;
                case 0x02: if (v != null && v.PostVideo(m)) AskKey(h); break;
                case 0x04: v?.PostCursor(m); break;
                case 0x10:
                {
                    var text = Encoding.UTF8.GetString(m, 1, m.Length - 1);
                    try { var j = J.Parse(text); if (j.Bool("fatal")) { h.Fatal = true; h.FatalMessage = j.Str("error"); } } catch { }
                    v?.PostText(text);
                    break;
                }
            }
        }

        async Task HelperGone(Helper h)
        {
            await gate.WaitAsync();
            try
            {
                if (helper != h) { h.Dispose(); return; }
                helper = null;
                int code = -1;
                try { if (h.Proc.WaitForExit(2000)) code = h.Proc.ExitCode; } catch { }
                h.Dispose();
                lastConfig = null;
                var v = viewer;
                if (v == null) return;
                if (h.Fatal) { v.Close(null, null); return; }
                var now = Environment.TickCount64;
                restarts.RemoveAll(x => now - x > 60000);
                if (restarts.Count >= 3)
                {
                    v.PostText(J.S(new { error = "Screen capture keeps stopping on " + Environment.MachineName + " (see C:\\ProgramData\\DevCon\\capture.log).", code = "unsupported" }));
                    v.Close(null, null);
                    return;
                }
                restarts.Add(now);
                Log.Write($"screen: helper exited ({code}); restarting");
                try { await StartHelper(v.O); }
                catch (Exception e)
                {
                    v.PostText(J.S(new { error = "Couldn't restart screen capture: " + e.Message, code = "unsupported" }));
                    v.Close(null, null);
                }
            }
            finally { gate.Release(); }
        }

        void Tick()
        {
            if (Interlocked.Exchange(ref ticking, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var v = viewer; var h = helper;
                    var now = Environment.TickCount64;
                    if (v != null && now - lastSessionTouch > 60000)
                    {
                        // watching without touching anything still counts as activity (like the live channel's info pushes)
                        lastSessionTouch = now;
                        if (core.Sessions.Validate(v.S.Token, v.S.Fp) != null) core.Sessions.Touch(v.S);
                    }
                    if (v != null && !core.Store.Cap("screen"))
                    {
                        v.PostText(J.S(new { error = "Screen control was switched off on " + Environment.MachineName + ".", code = "forbidden" }));
                        v.Close(null, null);
                    }
                    if (h == null) return;
                    if (v == null)
                    {
                        if (stopAt > 0 && Environment.TickCount64 > stopAt)
                        {
                            await gate.WaitAsync();
                            try { if (viewer == null && helper == h) { Stop(h); Log.Write("screen: no viewer, helper stopped"); } }
                            finally { gate.Release(); }
                        }
                        return;
                    }
                    // user switch / Remote Desktop took the console: follow the new console session
                    uint s = Native.WTSGetActiveConsoleSessionId();
                    if (s != 0xFFFFFFFF && s != h.Session)
                    {
                        await gate.WaitAsync();
                        try
                        {
                            if (helper == h && viewer != null)
                            {
                                Log.Write($"screen: console session {h.Session} → {s}");
                                Stop(h);
                                try { await StartHelper(viewer.O); }
                                catch (Exception e) { viewer?.PostText(J.S(new { error = "Couldn't follow the console session: " + e.Message, code = "unsupported" })); viewer?.Close(null, null); }
                            }
                        }
                        finally { gate.Release(); }
                    }
                }
                catch (Exception e) { Log.Write("screen tick: " + e.Message); }
                finally { Interlocked.Exchange(ref ticking, 0); }
            });
        }

        public void EndSession(Session s, string reason)
        {
            var v = viewer;
            if (v != null && v.S.Token == s.Token) v.Close("Session ended (" + reason + ").", "no_session");
        }

        public void Shutdown()
        {
            try { timer.Dispose(); } catch { }
            viewer?.Close("The DevCon Host service is stopping.", "busy");
            var h = helper; helper = null;
            h?.Dispose();
        }

        // ================================================================== displays for /v1/info
        /// <summary>The console's monitors as last reported by a helper; refreshed in the background every 10 minutes.</summary>
        public JsonElement? Displays()
        {
            if (!core.Store.Cap("screen")) return null;
            var age = Environment.TickCount64 - displaysAt;
            if ((displaysAt == 0 || age > 600_000) && helper == null && Interlocked.Exchange(ref listing, 1) == 0)
                _ = Task.Run(RefreshDisplays);
            return displays.ValueKind == JsonValueKind.Array ? displays : (JsonElement?)null;
        }

        async Task RefreshDisplays()
        {
            Helper h = null;
            try
            {
                uint session = Native.WTSGetActiveConsoleSessionId();
                if (session == 0xFFFFFFFF) return;
                h = await Helper.Launch(session, true);
                using var cts = new CancellationTokenSource(10000);
                var m = await Helper.ReadAsync(h.Pipe, cts.Token);
                if (m != null) Dispatch(h, m);
            }
            catch (Exception e) { Log.Write("screen: display list: " + e.Message); }
            finally
            {
                h?.Dispose();
                if (displaysAt == 0 || Environment.TickCount64 - displaysAt > 600_000) displaysAt = Math.Max(1, Environment.TickCount64 - 300_000);   // retry in 5 min
                Interlocked.Exchange(ref listing, 0);
            }
        }
    }

    /// <summary>One /v1/screen viewer: a send queue that drops stale video (and asks for a key frame) when the link falls behind.</summary>
    sealed class Viewer
    {
        public readonly WebSocket Ws;
        public readonly Session S;
        public readonly ScreenOpts O;
        public readonly CancellationTokenSource Cts = new CancellationTokenSource();
        readonly object q = new object();
        readonly LinkedList<(byte[] data, bool text, bool video)> queue = new LinkedList<(byte[], bool, bool)>();
        readonly SemaphoreSlim signal = new SemaphoreSlim(0);
        int videoQueued; long bytesQueued;
        bool waitKey = true, closing;

        public Viewer(WebSocket ws, Session s, ScreenOpts o) { Ws = ws; S = s; O = o; }

        void Enqueue(byte[] d, bool text, bool video)
        {
            lock (q)
            {
                if (closing) return;
                queue.AddLast((d, text, video));
                if (video) videoQueued++;
                bytesQueued += d.Length;
            }
            signal.Release();
        }

        public void Post(byte[] frame, bool text) => Enqueue(frame, text, false);
        public void PostText(string json) => Enqueue(Encoding.UTF8.GetBytes(json), true, false);

        /// <summary>Pointer position: skipped while video is backing up.</summary>
        public void PostCursor(byte[] frame) { lock (q) if (videoQueued > 2) return; Enqueue(frame, false, false); }

        /// <summary>Queues a video frame ([0x02][pts][flags][data]); true = a key frame should be requested.</summary>
        public bool PostVideo(byte[] frame)
        {
            bool key = frame.Length > 9 && (frame[9] & 1) != 0;
            bool ask = false;
            lock (q)
            {
                if (closing) return false;
                if (videoQueued >= 6 || bytesQueued > 8 * 1024 * 1024)
                {
                    // the link fell behind: drop the queued pictures and restart from the next key frame
                    for (var n = queue.First; n != null;)
                    {
                        var next = n.Next;
                        if (n.Value.video) { bytesQueued -= n.Value.data.Length; queue.Remove(n); }
                        n = next;
                    }
                    videoQueued = 0;
                    waitKey = true;
                    ask = true;
                }
                if (waitKey && !key) return true;
                waitKey = false;
                queue.AddLast((frame, false, true));
                videoQueued++;
                bytesQueued += frame.Length;
            }
            signal.Release();
            return ask;
        }

        public async Task SendLoop()
        {
            try
            {
                while (!Cts.IsCancellationRequested)
                {
                    await signal.WaitAsync(Cts.Token);
                    (byte[] data, bool text, bool video) item;
                    lock (q)
                    {
                        if (queue.First == null) continue;
                        item = queue.First.Value;
                        queue.RemoveFirst();
                        if (item.video) videoQueued--;
                        bytesQueued -= item.data.Length;
                    }
                    if (Ws.State != WebSocketState.Open) break;
                    await Ws.SendAsync(new ArraySegment<byte>(item.data), item.text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, Cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
        }

        /// <summary>Ends this viewer; with a message it is sent first (as {error, code}).</summary>
        public void Close(string message, string code)
        {
            if (message != null) PostText(J.S(new { error = message, code = code ?? "busy" }));
            lock (q) { if (closing) return; closing = true; }
            _ = Task.Run(async () =>
            {
                // give the send loop a moment to deliver the last messages
                for (int i = 0; i < 20; i++) { lock (q) if (queue.Count == 0) break; await Task.Delay(50); }
                try { await Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "screen closed", CancellationToken.None); } catch { }
                try { Cts.Cancel(); } catch { }
                await Task.Delay(1000);
                try { Ws.Abort(); } catch { }
            });
        }
    }

    /// <summary>A running capture helper (process + its private pipe).</summary>
    sealed class Helper : IDisposable
    {
        public Process Proc;
        public NamedPipeServerStream Pipe;
        public uint Session;
        public volatile bool Fatal;
        public string FatalMessage;
        public volatile bool Disposed;
        readonly SemaphoreSlim wlock = new SemaphoreSlim(1, 1);

        public bool Exited { get { try { return Disposed || Proc.HasExited; } catch { return true; } } }

        /// <summary>Starts "DevCon.exe --capture &lt;pipe&gt;" as SYSTEM in <paramref name="session"/> and waits for it to connect.</summary>
        public static async Task<Helper> Launch(uint session, bool list)
        {
            var name = "DevConCapture-" + Ids.Token(18);
            var ps = new PipeSecurity();
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1 << 20, 1 << 16, ps);
            Process proc = null;
            try
            {
                var exe = Environment.ProcessPath;
                proc = Launcher.StartInSession(exe, "--capture " + name + (list ? " list" : ""), session);
                using var cts = new CancellationTokenSource(20000);
                var wait = pipe.WaitForConnectionAsync(cts.Token);
                var exited = proc.WaitForExitAsync(cts.Token);
                if (await Task.WhenAny(wait, exited) != wait) throw new InvalidOperationException("the capture helper exited at start (see capture.log)");
                await wait;
                // only the process we started may be on the other end
                if (!Launcher.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != (uint)proc.Id)
                    throw new InvalidOperationException("unexpected process on the capture pipe");
                return new Helper { Proc = proc, Pipe = pipe, Session = session };
            }
            catch
            {
                try { pipe.Dispose(); } catch { }
                try { if (proc != null && !proc.HasExited) proc.Kill(); } catch { }
                try { proc?.Dispose(); } catch { }
                throw;
            }
        }

        public Task Send(object msg) => SendRaw(Encoding.UTF8.GetBytes(J.S(msg)));

        /// <summary>Control message (type 0x20) with a JSON body.</summary>
        public async Task SendRaw(byte[] json)
        {
            if (Disposed) return;
            var frame = new byte[5 + json.Length];
            BitConverter.TryWriteBytes(new Span<byte>(frame, 0, 4), (uint)(json.Length + 1));
            frame[4] = 0x20;
            Buffer.BlockCopy(json, 0, frame, 5, json.Length);
            await wlock.WaitAsync();
            try { await Pipe.WriteAsync(frame, 0, frame.Length); }
            catch (Exception e) { if (!Disposed) Log.Write("screen: helper write: " + e.Message); }
            finally { wlock.Release(); }
        }

        /// <summary>Next helper message as [type][payload]; null when the helper is gone.</summary>
        public static async Task<byte[]> ReadAsync(Stream s, CancellationToken ct = default)
        {
            var head = new byte[4];
            try { await s.ReadExactlyAsync(head, ct); }
            catch (EndOfStreamException) { return null; }
            uint len = BitConverter.ToUInt32(head, 0);
            if (len == 0 || len > 64 * 1024 * 1024) throw new InvalidDataException("bad frame length " + len);
            var buf = new byte[len];
            try { await s.ReadExactlyAsync(buf, ct); }
            catch (EndOfStreamException) { return null; }
            return buf;
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            try { Pipe.Dispose(); } catch { }
            try { if (!Proc.WaitForExit(1500)) Proc.Kill(); } catch { }
            try { Proc.Dispose(); } catch { }
        }
    }

    /// <summary>Process start into another session (CreateProcessAsUser with the service's own SYSTEM token) and SendSAS.</summary>
    static class Launcher
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES { public int Count; public LUID Luid; public int Attributes; }

        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attributes, int impersonationLevel, int tokenType, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LookupPrivilegeValueW(string system, string name, out LUID luid);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int len, IntPtr prev, IntPtr retLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessAsUserW(IntPtr token, string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
        [DllImport("sas.dll")] public static extern void SendSAS(bool asUser);

        static void EnablePrivileges(IntPtr token, params string[] names)
        {
            foreach (var n in names)
            {
                if (!LookupPrivilegeValueW(null, n, out var luid)) continue;
                var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = 2 /* SE_PRIVILEGE_ENABLED */ };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }

        public static Process StartInSession(string exe, string args, uint session)
        {
            const uint TOKEN_ASSIGN_PRIMARY = 0x1, TOKEN_DUPLICATE = 0x2, TOKEN_QUERY = 0x8, TOKEN_ADJUST_PRIVILEGES = 0x20,
                TOKEN_ADJUST_DEFAULT = 0x80, TOKEN_ADJUST_SESSIONID = 0x100, MAXIMUM_ALLOWED = 0x02000000;
            const uint CREATE_NO_WINDOW = 0x08000000, ABOVE_NORMAL_PRIORITY_CLASS = 0x8000;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_PRIVILEGES | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID, out var own))
                throw new InvalidOperationException("OpenProcessToken: " + Marshal.GetLastWin32Error());
            IntPtr dup = IntPtr.Zero;
            try
            {
                EnablePrivileges(own, "SeTcbPrivilege", "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege");
                if (!DuplicateTokenEx(own, MAXIMUM_ALLOWED, IntPtr.Zero, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out dup))
                    throw new InvalidOperationException("DuplicateTokenEx: " + Marshal.GetLastWin32Error());
                uint s = session;
                if (!SetTokenInformation(dup, 12 /* TokenSessionId */, ref s, 4))
                    throw new InvalidOperationException("SetTokenInformation(session " + session + "): " + Marshal.GetLastWin32Error());
                var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
                var cmd = new StringBuilder("\"" + exe + "\" " + args, 1024);
                if (!CreateProcessAsUserW(dup, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW | ABOVE_NORMAL_PRIORITY_CLASS, IntPtr.Zero,
                        Path.GetDirectoryName(exe), ref si, out var pi))
                    throw new InvalidOperationException("CreateProcessAsUser: " + Marshal.GetLastWin32Error());
                try { return Process.GetProcessById(pi.dwProcessId); }
                finally { CloseHandle(pi.hThread); CloseHandle(pi.hProcess); }
            }
            finally
            {
                if (dup != IntPtr.Zero) CloseHandle(dup);
                CloseHandle(own);
            }
        }
    }
}
