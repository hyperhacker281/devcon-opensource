using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DevCon.Capture
{
    /// <summary>
    /// Framed messages on the helper ↔ service pipe: [u32 length LE][1 byte type][payload], length = 1 + payload.
    /// helper → service: 0x01 config JSON, 0x02 video ([8 pts µs BE][flags][Annex-B]), 0x04 cursor JSON,
    ///                   0x10 status/error JSON (forwarded to the viewer as text), 0x11 displays JSON.
    /// service → helper: 0x20 control JSON (start / config / keyframe / display / input messages / releaseAll).
    /// The 0x01/0x02/0x04 bodies are exactly the /v1/screen binary frames (§5), so the service relays them unchanged.
    /// </summary>
    sealed class PipeLink
    {
        readonly Stream s;
        readonly object wlock = new object();
        public PipeLink(Stream s) { this.s = s; }

        public void Send(byte type, byte[] payload)
        {
            var head = new byte[5];
            BitConverter.TryWriteBytes(new Span<byte>(head, 0, 4), (uint)(payload.Length + 1));
            head[4] = type;
            lock (wlock)
            {
                s.Write(head, 0, 5);
                s.Write(payload, 0, payload.Length);   // pipe writes go straight to the kernel (no Flush: that would wait for the reader)
            }
        }

        public void SendJson(byte type, object o) => Send(type, Encoding.UTF8.GetBytes(J.S(o)));

        /// <summary>Next message as [type][payload]; null at end of stream.</summary>
        public static byte[] Read(Stream s, int max = 64 * 1024 * 1024)
        {
            var head = new byte[4];
            if (!ReadExactly(s, head, 4)) return null;
            uint len = BitConverter.ToUInt32(head, 0);
            if (len == 0 || len > max) throw new InvalidDataException("bad frame length " + len);
            var buf = new byte[len];
            if (!ReadExactly(s, buf, (int)len)) return null;
            return buf;
        }

        static bool ReadExactly(Stream s, byte[] b, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }
    }

    /// <summary>
    /// DevCon.exe --capture &lt;pipe&gt; [list]: the screen helper. Started by the DevCon Host service as SYSTEM inside the
    /// active console session (so it can see the signed-in desktop as well as the lock/sign-in screen and UAC),
    /// it streams H.264 to the service over a SYSTEM-only pipe and injects the viewer's input. Exits when the pipe closes.
    /// </summary>
    sealed class CaptureHost
    {
        public PipeLink Link { get; private set; }
        public InputInjector Input { get; } = new InputInjector();
        public volatile bool Stopping;
        public volatile bool WantKey = true;
        public volatile int DisplayRequest = -1;
        public int MaxSize = 1600, Fps = 60, Bitrate = 8_000_000;
        readonly object cfgLock = new object();
        (int maxSize, int bitrate, int fps)? pendingCfg;
        readonly BlockingCollection<JsonElement> inputQueue = new BlockingCollection<JsonElement>(new ConcurrentQueue<JsonElement>(), 512);
        readonly ManualResetEventSlim started = new ManualResetEventSlim(false);

        public static int RunHelper(string[] args)
        {
            Log.Dir = Paths.HostDir; Log.FileName = "capture.log";
            try { User32.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }   // PER_MONITOR_AWARE_V2: physical pixels everywhere
            int i = Array.IndexOf(args, "--capture");
            var pipeName = i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
            if (string.IsNullOrEmpty(pipeName)) return 2;
            try
            {
                // overlapped handle: a synchronous pipe handle serialises I/O, so the blocking read of control messages
                // would stall every frame write
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(15000);
                var host = new CaptureHost { Link = new PipeLink(pipe) };
                host.SendDisplays();
                if (args.Contains("list"))
                {
                    try { PipeLink.Read(pipe, 1 << 20); } catch { }   // until the service has read the list and closes the pipe
                    return 0;
                }
                return host.Run(pipe);
            }
            catch (Exception e)
            {
                Log.Write("capture helper: " + e);
                return 1;
            }
        }

        List<DisplayInfo> SendDisplays()
        {
            List<DisplayInfo> list;
            try { list = DisplayInfo.List(); } catch (Exception e) { Log.Write("displays: " + e.Message); list = new List<DisplayInfo>(); }
            try { Link.SendJson(0x11, new { displays = list.Select(d => d.Json()).ToArray() }); } catch { }
            return list;
        }

        int Run(Stream pipe)
        {
            var reader = new Thread(() => ReadLoop(pipe)) { IsBackground = true, Name = "pipe" };
            reader.Start();
            if (!started.Wait(15000) || Stopping) return 0;
            var input = new Thread(InputLoop) { IsBackground = true, Name = "input" };
            input.Start();
            var cap = new Thread(CaptureLoop) { IsBackground = true, Name = "capture", Priority = ThreadPriority.AboveNormal };
            cap.SetApartmentState(ApartmentState.MTA);
            cap.Start();
            cap.Join();
            Stopping = true;
            try { inputQueue.CompleteAdding(); } catch { }
            input.Join(2000);
            return 0;
        }

        void ReadLoop(Stream pipe)
        {
            try
            {
                while (true)
                {
                    var m = PipeLink.Read(pipe, 1 << 20);
                    if (m == null) break;
                    if (m[0] != 0x20) continue;
                    JsonElement msg;
                    try { msg = J.Parse(Encoding.UTF8.GetString(m, 1, m.Length - 1)); } catch { continue; }
                    OnControl(msg);
                }
            }
            catch (Exception e) { Log.Write("pipe read: " + e.Message); }
            Stopping = true;
            started.Set();
            try { inputQueue.CompleteAdding(); } catch { }
        }

        void OnControl(JsonElement m)
        {
            switch (m.Str("t"))
            {
                case "start":
                    SetConfig(m, initial: true);
                    if (m.Prop("display").ValueKind == JsonValueKind.Number) DisplayRequest = (int)m.Long("display");
                    started.Set();
                    break;
                case "config": SetConfig(m, initial: false); break;
                case "keyframe": WantKey = true; break;
                case "display": DisplayRequest = (int)m.Long("index", -1); WantKey = true; break;
                default:
                    try { if (!inputQueue.IsAddingCompleted) inputQueue.TryAdd(m); } catch (InvalidOperationException) { }
                    break;
            }
        }

        void SetConfig(JsonElement m, bool initial)
        {
            int max = (int)Math.Clamp(m.Long("maxSize", MaxSize), 320, 4096);
            int br = (int)Math.Clamp(m.Long("bitrate", Bitrate), 200_000, 50_000_000);
            int fps = (int)Math.Clamp(m.Long("fps", Fps), 1, 60);
            lock (cfgLock)
            {
                if (initial) { MaxSize = max; Bitrate = br; Fps = fps; pendingCfg = null; }
                else if (max != MaxSize || br != Bitrate || fps != Fps) { MaxSize = max; Bitrate = br; Fps = fps; pendingCfg = (max, br, fps); }
            }
            WantKey = true;
        }

        /// <summary>A changed {maxSize, bitrate, fps} since the last call, or null.</summary>
        public (int maxSize, int bitrate, int fps)? TakeConfig()
        {
            lock (cfgLock) { var c = pendingCfg; pendingCfg = null; return c; }
        }

        void InputLoop()
        {
            try
            {
                foreach (var m in inputQueue.GetConsumingEnumerable())
                {
                    try { Input.Handle(m); } catch (Exception e) { Log.Write("input: " + e.Message); }
                }
            }
            catch { }
            try { Input.ReleaseAll(); } catch { }
        }

        void CaptureLoop()
        {
            Api.CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
            int hr = Api.MFStartup(Api.MF_VERSION, Api.MFSTARTUP_LITE);
            if (hr < 0) { Fatal($"Media Foundation isn't available on this PC (0x{hr:X8}). On Windows N editions install the Media Feature Pack."); return; }
            // keep the display on and the PC awake while someone is watching (cleared when this thread ends)
            try { SetThreadExecutionState(0x80000000 | 0x2 | 0x1 /* CONTINUOUS | DISPLAY_REQUIRED | SYSTEM_REQUIRED */); } catch { }
            var desk = new DesktopFollower();
            desk.Sync();
            int failures = 0;
            try
            {
                while (!Stopping)
                {
                    var all = SendDisplays();
                    if (all.Count == 0)
                    {
                        if (++failures > 20) { Fatal("No display is attached to this PC's desktop (lid closed without an external monitor?)."); return; }
                        Thread.Sleep(500);
                        continue;
                    }
                    int want = DisplayRequest;
                    var disp = want >= 0 && want < all.Count ? all[want] : all.FirstOrDefault(d => d.Primary) ?? all[0];
                    DisplayRequest = disp.Index;
                    var p = new Pipeline(this, disp, all, desk);
                    try
                    {
                        p.Run();
                        failures = 0;
                    }
                    catch (UnsupportedException e) { Fatal(e.Message); return; }
                    catch (Exception e)
                    {
                        Log.Write("capture: " + e);
                        if (++failures > 6) { Fatal("Screen capture keeps failing: " + e.Message); return; }
                        Thread.Sleep(300 * failures);
                    }
                    finally { try { p.Dispose(); } catch { } }
                    WantKey = true;
                }
            }
            finally { try { Api.MFShutdown(); } catch { } }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

        /// <summary>Tells the viewer why the screen can't be shown (error text, code "unsupported") and ends the helper.</summary>
        void Fatal(string reason)
        {
            Log.Write("unsupported: " + reason);
            try { Link.SendJson(0x10, new { error = reason, code = "unsupported", fatal = true }); } catch { }
            Thread.Sleep(500);    // let the service read it before the pipe closes
            Stopping = true;
        }
    }
}
