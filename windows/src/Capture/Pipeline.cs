using System.Diagnostics;

namespace DevCon.Capture
{
    /// <summary>One monitor of the console session (DXGI output attached to the desktop).</summary>
    sealed class DisplayInfo
    {
        public int Index { get; set; }
        public string Name { get; set; }
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Primary { get; set; }
        internal uint Adapter, Output;

        /// <summary>All desktop-attached outputs on all adapters, in DXGI order.</summary>
        public static unsafe List<DisplayInfo> List()
        {
            var list = new List<DisplayInfo>();
            IntPtr f = IntPtr.Zero;
            var iid = Iid.DXGIFactory1;
            if (Api.CreateDXGIFactory1(&iid, &f) < 0 || f == IntPtr.Zero) return list;
            try
            {
                for (uint a = 0; a < 16; a++)
                {
                    if (Com.FactoryEnumAdapters1(f, a, out var ad) < 0) break;
                    try
                    {
                        for (uint o = 0; o < 16; o++)
                        {
                            if (Com.AdapterEnumOutputs(ad, o, out var op) < 0) break;
                            try
                            {
                                OutputDesc d;
                                if (Com.OutputGetDesc(op, &d) < 0 || d.AttachedToDesktop == 0) continue;
                                var r = d.Desktop;
                                list.Add(new DisplayInfo
                                {
                                    Left = r.Left, Top = r.Top, Width = r.Right - r.Left, Height = r.Bottom - r.Top,
                                    Primary = r.Left == 0 && r.Top == 0, Adapter = a, Output = o,
                                });
                            }
                            finally { Com.Release(ref op); }
                        }
                    }
                    finally { Com.Release(ref ad); }
                }
            }
            finally { Com.Release(ref f); }
            for (int i = 0; i < list.Count; i++)
            {
                list[i].Index = i;
                list[i].Name = "Display " + (i + 1) + (list[i].Primary ? " (main)" : "");
            }
            return list;
        }

        public object Json() => new { index = Index, name = Name, width = Width, height = Height, left = Left, top = Top, primary = Primary };
    }

    /// <summary>
    /// Desktop Duplication of one display → BGRA copy with the mouse pointer drawn in (GDI on a GDI-compatible texture) →
    /// ID3D11VideoProcessor (scale + BGRA→NV12, BT.709 limited) → <see cref="MfEncoder"/>. Runs on the helper's capture thread,
    /// which follows input-desktop switches (lock screen, UAC) and re-creates the duplication when it is lost.
    /// </summary>
    sealed unsafe class Pipeline : IDisposable
    {
        const int Ring = 6;
        readonly CaptureHost host;
        readonly DisplayInfo disp;
        readonly List<DisplayInfo> all;
        readonly DesktopFollower desk;
        IntPtr device, ctx, vdev, vctx, output1, dupl;
        uint vendor;
        // copies of the desktop: clean (desk) and with the pointer drawn on it (comp)
        IntPtr deskTex, comp, compSurface;
        int cw, ch, cfmt;
        bool gdi = true;
        // video processor
        IntPtr vpEnum, vp, vpIn;
        readonly IntPtr[] nv12 = new IntPtr[Ring], vpOut = new IntPtr[Ring];
        int ow, oh, ring;
        MfEncoder enc;
        bool allowHardware = true;
        // stream state
        byte[] sps, pps;
        bool configSent;
        int maxSize, fps, bitrate;
        // pointer
        readonly Dictionary<IntPtr, (int x, int y)> hotspots = new Dictionary<IntPtr, (int, int)>();
        long lastCursorSent; int lastCurX = int.MinValue, lastCurY = int.MinValue; bool lastCurVis;

        public Pipeline(CaptureHost host, DisplayInfo disp, List<DisplayInfo> all, DesktopFollower desk)
        {
            this.host = host; this.disp = disp; this.all = all; this.desk = desk;
            maxSize = host.MaxSize; fps = host.Fps; bitrate = host.Bitrate;
        }

        // ================================================================== setup
        void CreateDevice()
        {
            IntPtr f = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero;
            var iid = Iid.DXGIFactory1;
            Com.Check(Api.CreateDXGIFactory1(&iid, &f), "CreateDXGIFactory1");
            try
            {
                Com.Check(Com.FactoryEnumAdapters1(f, disp.Adapter, out adapter), "EnumAdapters1");
                vendor = Com.AdapterVendor(adapter);
                Com.Check(Com.AdapterEnumOutputs(adapter, disp.Output, out output), "EnumOutputs");
                Com.Check(Com.QI(output, Iid.DXGIOutput1, out output1), "IDXGIOutput1 (Windows 8 or later)");
                int hr = Api.D3D11CreateDevice(adapter, 0 /* UNKNOWN: the given adapter */, IntPtr.Zero, 0x20 | 0x800 /* BGRA | VIDEO */, IntPtr.Zero, 0, 7, out device, out _, out ctx);
                if (hr < 0) throw new UnsupportedException($"The graphics driver refused a Direct3D 11 video device (0x{hr:X8})");
                if (Com.QI(device, Iid.D3D10Multithread, out var mt) >= 0) { Com.SetMultithreadProtected(mt, true); Com.Release(ref mt); }
                Com.Check(Com.QI(device, Iid.D3D11VideoDevice, out vdev), "ID3D11VideoDevice");
                Com.Check(Com.QI(ctx, Iid.D3D11VideoContext, out vctx), "ID3D11VideoContext");
            }
            finally { Com.Release(ref output); Com.Release(ref adapter); Com.Release(ref f); }
            host.Input.Rect = new[] { disp.Left, disp.Top, disp.Width, disp.Height };
        }

        /// <summary>(Re)creates the duplication on the current input desktop; returns the HRESULT.</summary>
        int Duplicate()
        {
            Com.Release(ref dupl);
            desk.Sync();
            int hr = Com.DuplicateOutput(output1, device, out var d);
            if (hr >= 0) dupl = d;
            return hr;
        }

        void EnsureCopies(int w, int h, int fmt)
        {
            if (deskTex != IntPtr.Zero && w == cw && h == ch && fmt == cfmt) return;
            ReleaseCopies();
            ReleaseVp();
            cw = w; ch = h; cfmt = fmt;
            var d = new Tex2DDesc { Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = fmt, SampleCount = 1 };
            Com.Check(Com.CreateTexture2D(device, &d, out deskTex), "CreateTexture2D(desktop copy)");
            if (gdi && fmt == 87 /* B8G8R8A8_UNORM */)
            {
                d.BindFlags = 0x20 | 0x8; d.MiscFlags = 0x200;   // RENDER_TARGET | SHADER_RESOURCE, GDI_COMPATIBLE
                if (Com.CreateTexture2D(device, &d, out comp) >= 0 && Com.QI(comp, Iid.DXGISurface1, out compSurface) >= 0) return;
                Com.Release(ref compSurface); Com.Release(ref comp);
                gdi = false;
                Log.Write("pointer drawing unavailable (GDI-compatible texture refused)");
            }
            d.BindFlags = 0x20; d.MiscFlags = 0;
            Com.Check(Com.CreateTexture2D(device, &d, out comp), "CreateTexture2D(frame)");
        }

        void EnsureVp()
        {
            double scale = Math.Min(1.0, (double)maxSize / Math.Max(cw, ch));
            int w = Math.Max(64, (int)Math.Round(cw * scale) & ~1), h = Math.Max(64, (int)Math.Round(ch * scale) & ~1);
            if (vp != IntPtr.Zero && w == ow && h == oh && enc != null) return;
            ReleaseVp();
            ow = w; oh = h;
            var cd = new VpContentDesc
            {
                InputFrameFormat = 0, InRateNum = (uint)fps, InRateDen = 1, InputWidth = (uint)cw, InputHeight = (uint)ch,
                OutRateNum = (uint)fps, OutRateDen = 1, OutputWidth = (uint)ow, OutputHeight = (uint)oh, Usage = 1 /* OPTIMAL_SPEED */,
            };
            int hr = Com.CreateVideoProcessorEnumerator(vdev, &cd, out vpEnum);
            if (hr < 0) throw new UnsupportedException($"The GPU has no video processor for {cw}x{ch} → {ow}x{oh} (0x{hr:X8})");
            Com.Check(Com.CreateVideoProcessor(vdev, vpEnum, out vp), "CreateVideoProcessor");
            var iv = new VpInViewDesc { FourCC = 0, ViewDimension = 1 };
            hr = Com.CreateVideoProcessorInputView(vdev, comp, vpEnum, &iv, out vpIn);
            if (hr < 0 && gdi)
            {
                // some drivers refuse GDI-compatible textures as video input: drop the pointer drawing
                gdi = false; ReleaseVp(); ReleaseCopies(); throw new RetryException("video input view on GDI texture refused");
            }
            Com.Check(hr, "CreateVideoProcessorInputView");
            for (int i = 0; i < Ring; i++)
            {
                var d = new Tex2DDesc { Width = (uint)ow, Height = (uint)oh, MipLevels = 1, ArraySize = 1, Format = 103 /* NV12 */, SampleCount = 1, BindFlags = 0x20 /* RENDER_TARGET */ };
                Com.Check(Com.CreateTexture2D(device, &d, out nv12[i]), "CreateTexture2D(NV12)");
                var ovd = new VpOutViewDesc { ViewDimension = 1 };
                Com.Check(Com.CreateVideoProcessorOutputView(vdev, nv12[i], vpEnum, &ovd, out vpOut[i]), "CreateVideoProcessorOutputView");
            }
            Com.VpSetStreamFrameFormat(vctx, vp, 0 /* progressive */);
            Com.VpSetStreamAutoProcessingMode(vctx, vp, false);
            Com.VpSetStreamColorSpace(vctx, vp, 0);                       // RGB full range
            Com.VpSetOutputColorSpace(vctx, vp, (1u << 2) | (1u << 4));    // YCbCr BT.709, nominal range 16-235

            int encFps = fps, encBitrate = bitrate;
            enc = MfEncoder.Create(device, ctx, vendor, ow, oh, encFps, encBitrate, allowHardware, OnEncoded);
            if (!enc.Hardware && (ow > 1920 || oh > 1920 || fps > 30))
                Log.Write("software encoder: consider Data saver quality for a smoother picture");
            configSent = false; sps = null; pps = null;
            host.WantKey = true;
        }

        sealed class RetryException : Exception { public RetryException(string m) : base(m) { } }

        // ================================================================== main loop
        /// <summary>Runs until the host stops or asks for another display (returns), or throws on errors.</summary>
        public void Run()
        {
            CreateDevice();
            var clock = Stopwatch.StartNew();
            double usPerTick = 1_000_000.0 / Stopwatch.Frequency;
            long Us() => (long)(clock.ElapsedTicks * usPerTick);
            long nextDue = 0, lastEncode = long.MinValue / 2, lastDupTry = long.MinValue / 2, lastDeskCheck = 0, firstTry = Us();
            bool dirty = false, haveImage = false, everDuplicated = false;
            int lastDupHr = 0;
            int encErrors = 0;

            while (!host.Stopping)
            {
                if (host.DisplayRequest >= 0 && host.DisplayRequest != disp.Index) return;
                var cfg = host.TakeConfig();
                if (cfg != null) ApplyConfig(cfg.Value.maxSize, cfg.Value.bitrate, cfg.Value.fps);

                long now = Us();
                // follow lock screen / UAC (the duplication also reports ACCESS_LOST then)
                if (now - lastDeskCheck > 250_000)
                {
                    lastDeskCheck = now;
                    if (desk.Sync()) Com.Release(ref dupl);
                }
                if (dupl == IntPtr.Zero && now - lastDupTry > 200_000)
                {
                    lastDupTry = now;
                    lastDupHr = Duplicate();
                    if (lastDupHr >= 0)
                    {
                        if (!everDuplicated) Log.Write($"duplicating {disp.Name} {disp.Width}x{disp.Height} on desktop {desk.Name}");
                        everDuplicated = true;
                    }
                    else if (!everDuplicated && now - firstTry > 10_000_000)
                        throw new UnsupportedException(DupMessage(lastDupHr));
                }

                PollEncoder(ref encErrors);

                int interval = 1_000_000 / Math.Max(1, fps);
                bool due = now >= nextDue;
                uint timeoutMs;
                if (dirty && !due) timeoutMs = (uint)Math.Max(0, Math.Min(50, (nextDue - now) / 1000));
                else if (enc != null && enc.InFlight > 0) timeoutMs = 2;
                else timeoutMs = (uint)Math.Min(50, interval / 1000);

                if (dupl != IntPtr.Zero)
                {
                    if (Acquire(timeoutMs)) { dirty = true; haveImage = true; }
                }
                else Thread.Sleep((int)Math.Max(1, Math.Min(20, timeoutMs)));

                now = Us();
                bool repeat = haveImage && now - lastEncode > 1_000_000;    // keep the stream alive on a still screen
                bool key = host.WantKey;
                if (haveImage && (key || ((dirty || repeat) && now >= nextDue)))
                {
                    try
                    {
                        EnsureVp();
                        if (enc.CanAccept)
                        {
                            key = host.WantKey; host.WantKey = false;
                            EncodeFrame(now, key);
                            dirty = false; lastEncode = now; nextDue = Math.Max(nextDue + interval, now - interval / 2);
                            encErrors = 0;
                        }
                    }
                    catch (RetryException) { haveImage = false; Com.Release(ref dupl); }
                    catch (UnsupportedException) { throw; }
                    catch (Exception e) when (++encErrors < 4)
                    {
                        Log.Write("encode: " + e.Message);
                        ReleaseVp();
                        if (encErrors == 3) allowHardware = false;   // last try with the software encoder
                    }
                }
                PollEncoder(ref encErrors);
            }
        }

        void PollEncoder(ref int errors)
        {
            if (enc == null) return;
            try { enc.Poll(); }
            catch (Exception e) when (++errors < 4)
            {
                Log.Write("encoder: " + e.Message);
                ReleaseVp();
                if (errors == 3) allowHardware = false;
            }
        }

        static string DupMessage(int hr) => hr switch
        {
            Com.E_ACCESSDENIED => "Windows refused to share the screen (access denied).",
            Com.DXGI_ERROR_UNSUPPORTED => "This display can't be captured with Desktop Duplication (graphics driver/adapter mismatch).",
            Com.DXGI_ERROR_NOT_CURRENTLY_AVAILABLE => "Too many programs are capturing the screen right now.",
            Com.DXGI_ERROR_SESSION_DISCONNECTED => "The console session is disconnected (someone is using Remote Desktop).",
            _ => $"Screen capture failed (0x{hr:X8}).",
        };

        void ApplyConfig(int newMax, int newBitrate, int newFps)
        {
            bool rebuild = newMax != maxSize || newFps != fps;
            maxSize = newMax; fps = newFps;
            if (newBitrate != bitrate)
            {
                bitrate = newBitrate;
                if (!rebuild && enc != null && !enc.SetBitrate(bitrate)) rebuild = true;
            }
            if (rebuild) ReleaseVp();   // re-created (with a new config message) on the next frame
            host.WantKey = true;
        }

        /// <summary>Takes the next desktop frame (or pointer move); true when the composed copy changed.</summary>
        bool Acquire(uint timeoutMs)
        {
            FrameInfo fi;
            int hr = Com.AcquireNextFrame(dupl, timeoutMs, &fi, out var res);
            if (hr == Com.DXGI_ERROR_WAIT_TIMEOUT) return false;
            if (hr < 0)
            {
                // ACCESS_LOST: desktop switch (lock screen, UAC), mode change, full-screen app; re-created next round
                Com.Release(ref dupl);
                return false;
            }
            bool changed = false;
            try
            {
                if (fi.LastPresentTime != 0 || deskTex == IntPtr.Zero)
                {
                    if (Com.QI(res, Iid.D3D11Texture2D, out var tex) >= 0)
                    {
                        try
                        {
                            Tex2DDesc d;
                            Com.TextureGetDesc(tex, &d);
                            EnsureCopies((int)d.Width, (int)d.Height, d.Format);
                            Com.CopyResource(ctx, deskTex, tex);
                            changed = true;
                        }
                        finally { Com.Release(ref tex); }
                    }
                }
                if (fi.LastMouseUpdateTime != 0) changed = true;
            }
            finally
            {
                Com.Release(ref res);
                Com.ReleaseFrame(dupl);
            }
            if (!changed || deskTex == IntPtr.Zero) return false;
            Com.CopyResource(ctx, comp, deskTex);
            DrawPointer();
            return true;
        }

        /// <summary>Draws the current mouse pointer onto the frame copy (GetCursorInfo + DrawIconEx through the texture's DC).</summary>
        void DrawPointer()
        {
            var ci = new User32.CURSORINFO { Size = System.Runtime.InteropServices.Marshal.SizeOf<User32.CURSORINFO>() };
            bool visible = User32.GetCursorInfo(ref ci) && (ci.Flags & 1) != 0 && ci.Cursor != IntPtr.Zero;
            int px = ci.Pos.X - disp.Left, py = ci.Pos.Y - disp.Top;
            SendCursor(px, py, visible);
            if (!visible || !gdi || compSurface == IntPtr.Zero) return;
            if (!hotspots.TryGetValue(ci.Cursor, out var hs))
            {
                hs = (0, 0);
                if (User32.GetIconInfo(ci.Cursor, out var ii))
                {
                    hs = (ii.HotX, ii.HotY);
                    if (ii.Mask != IntPtr.Zero) User32.DeleteObject(ii.Mask);
                    if (ii.Color != IntPtr.Zero) User32.DeleteObject(ii.Color);
                }
                if (hotspots.Count > 64) hotspots.Clear();
                hotspots[ci.Cursor] = hs;
            }
            int x = px - hs.x, y = py - hs.y;
            if (x < -256 || y < -256 || x > cw || y > ch) return;
            if (Com.SurfaceGetDC(compSurface, out var hdc) < 0) return;
            try { User32.DrawIconEx(hdc, x, y, ci.Cursor, 0, 0, 0, IntPtr.Zero, 0x3 /* DI_NORMAL */); }
            finally { Com.SurfaceReleaseDC(compSurface); }
        }

        /// <summary>Pointer position for the viewer's trackpad mode: type 0x04 {x, y, visible} (normalised), at most ~30/s.</summary>
        void SendCursor(int px, int py, bool visible)
        {
            long t = Environment.TickCount64;
            if (px == lastCurX && py == lastCurY && visible == lastCurVis) return;
            if (t - lastCursorSent < 33 && visible == lastCurVis) return;
            lastCursorSent = t; lastCurX = px; lastCurY = py; lastCurVis = visible;
            double nx = disp.Width > 1 ? (double)px / (disp.Width - 1) : 0, ny = disp.Height > 1 ? (double)py / (disp.Height - 1) : 0;
            host.Link.SendJson(0x04, new { x = Math.Round(nx, 5), y = Math.Round(ny, 5), visible });
        }

        void EncodeFrame(long tsUs, bool key)
        {
            int i = ring++ % Ring;
            var st = new VpStream { Enable = 1, InputSurface = vpIn };
            Com.Check(Com.VpBlt(vctx, vp, vpOut[i], &st), "VideoProcessorBlt");
            enc.Encode(nv12[i], tsUs, key);
        }

        // ================================================================== output
        void OnEncoded(byte[] data, long tsUs)
        {
            bool key = false, hasSps = false;
            foreach (var (off, len) in AnnexB.Nals(data))
            {
                int type = data[off] & 0x1F;
                if (type == 5) key = true;
                else if (type == 7) { hasSps = true; key = true; sps = data.AsSpan(off, len).ToArray(); }
                else if (type == 8) pps = data.AsSpan(off, len).ToArray();
            }
            if (!configSent)
            {
                if (sps == null)
                {
                    var hdr = enc?.SequenceHeader();
                    if (hdr != null)
                        foreach (var (off, len) in AnnexB.Nals(hdr))
                        {
                            int type = hdr[off] & 0x1F;
                            if (type == 7) sps = hdr.AsSpan(off, len).ToArray();
                            else if (type == 8) pps = hdr.AsSpan(off, len).ToArray();
                        }
                }
                if (!key) { host.WantKey = true; return; }        // the viewer can only start on a key frame
                SendConfig();
            }
            if (key && !hasSps && sps != null)
            {
                // make every key frame self-contained (decoders that join late need SPS/PPS in-band)
                var start = new byte[] { 0, 0, 0, 1 };
                var m = new MemoryStream(data.Length + sps.Length + (pps?.Length ?? 0) + 8);
                m.Write(start); m.Write(sps);
                if (pps != null) { m.Write(start); m.Write(pps); }
                m.Write(data);
                data = m.ToArray();
            }
            var frame = new byte[9 + data.Length];
            long pts = Math.Max(0, tsUs);
            for (int i = 0; i < 8; i++) frame[i] = (byte)(pts >> (56 - 8 * i));
            frame[8] = (byte)(key ? 1 : 0);
            Buffer.BlockCopy(data, 0, frame, 9, data.Length);
            host.Link.Send(0x02, frame);
        }

        void SendConfig()
        {
            // codec string from the SPS (profile_idc, constraint flags, level_idc)
            string codec = sps != null && sps.Length >= 4 ? $"avc1.{sps[1]:x2}{sps[2]:x2}{sps[3]:x2}" : "avc1.4d0028";
            host.Link.SendJson(0x01, new
            {
                codec, width = ow, height = oh,
                display = disp.Index, displays = all.Select(d => d.Json()).ToArray(),
                encoder = enc?.Name, hardware = enc?.Hardware ?? false,
                desktop = desk.Name,
            });
            configSent = true;
        }

        // ================================================================== cleanup
        void ReleaseVp()
        {
            enc?.Dispose(); enc = null;
            for (int i = 0; i < Ring; i++) { Com.Release(ref vpOut[i]); Com.Release(ref nv12[i]); }
            Com.Release(ref vpIn); Com.Release(ref vp); Com.Release(ref vpEnum);
            ow = oh = 0;
        }

        void ReleaseCopies() { Com.Release(ref compSurface); Com.Release(ref comp); Com.Release(ref deskTex); cw = ch = 0; }

        public void Dispose()
        {
            ReleaseVp();
            ReleaseCopies();
            Com.Release(ref dupl);
            Com.Release(ref output1);
            Com.Release(ref vctx); Com.Release(ref vdev);
            Com.Release(ref ctx); Com.Release(ref device);
        }
    }
    /// <summary>H.264 Annex-B helpers (kept out of the unsafe pipeline class: iterators can't live in unsafe code).</summary>
    static class AnnexB
    {
        /// <summary>(offset, length) of each NAL unit payload in an Annex-B buffer.</summary>
        public static IEnumerable<(int, int)> Nals(byte[] b)
        {
            int i = 0, n = b.Length, start = -1;
            while (i + 3 <= n)
            {
                if (b[i] == 0 && b[i + 1] == 0 && (b[i + 2] == 1 || (i + 3 < n && b[i + 2] == 0 && b[i + 3] == 1)))
                {
                    int sc = b[i + 2] == 1 ? 3 : 4;
                    if (start >= 0)
                    {
                        int end = i;
                        while (end > start && b[end - 1] == 0) end--;
                        if (end > start) yield return (start, end - start);
                    }
                    i += sc; start = i;
                    continue;
                }
                i++;
            }
            if (start >= 0 && start < n) yield return (start, n - start);
        }
    }
}
