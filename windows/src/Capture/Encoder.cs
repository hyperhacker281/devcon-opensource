namespace DevCon.Capture
{
    /// <summary>
    /// H.264 with the Windows Media Foundation encoder MFT: hardware first (async MFT, NV12 GPU textures handed over through
    /// an IMFDXGIDeviceManager; system-memory NV12 if the MFT won't take our device), the Microsoft software encoder as
    /// fallback. Low-latency mode, CBR, no B-frames, GOP 2 s, key frame on request. Output: Annex-B access units.
    /// </summary>
    sealed unsafe class MfEncoder : IDisposable
    {
        IntPtr activate, mft, events, codec, manager, staging;
        readonly IntPtr device, ctx;
        readonly int w, h, fps;
        int bitrate;
        bool providesSamples;
        uint outSize;
        int needInput;
        public bool Async { get; private set; }
        public bool Gpu { get; private set; }
        public bool Hardware { get; private set; }
        public string Name { get; private set; } = "";
        /// <summary>Frames given to the encoder whose output hasn't come back yet.</summary>
        public int InFlight { get; private set; }
        /// <summary>Called with (Annex-B bytes, timestamp µs) for every encoded access unit.</summary>
        public Action<byte[], long> Output;

        MfEncoder(IntPtr device, IntPtr ctx, int w, int h, int fps, int bitrate)
        {
            this.device = device; this.ctx = ctx; this.w = w; this.h = h; this.fps = fps; this.bitrate = bitrate;
        }

        /// <summary>The encoder accepts a new frame now (async MFTs ask for input with METransformNeedInput).</summary>
        public bool CanAccept => !Async || needInput > 0;

        // ================================================================== creation
        public static MfEncoder Create(IntPtr device, IntPtr ctx, uint vendor, int w, int h, int fps, int bitrate, bool allowHardware, Action<byte[], long> output)
        {
            var errors = new List<string>();
            if (allowHardware)
            {
                var e = TryAll(Enumerate(0x4 | 0x40 /* HARDWARE | SORTANDFILTER */, vendor), true, device, ctx, w, h, fps, bitrate, output, errors);
                if (e != null) return e;
            }
            var s = TryAll(Enumerate(0x1 | 0x10 | 0x40 /* SYNCMFT | LOCALMFT | SORTANDFILTER */, 0), false, device, ctx, w, h, fps, bitrate, output, errors);
            if (s != null) return s;
            throw new UnsupportedException("No H.264 encoder could be started on this PC" + (errors.Count > 0 ? " (" + errors[0] + ")" : ""));
        }

        static MfEncoder TryAll(List<IntPtr> acts, bool hardware, IntPtr device, IntPtr ctx, int w, int h, int fps, int bitrate, Action<byte[], long> output, List<string> errors)
        {
            try
            {
                for (int i = 0; i < acts.Count; i++)
                {
                    var act = acts[i];
                    acts[i] = IntPtr.Zero;        // owned by the encoder from here (released by its Dispose)
                    var e = new MfEncoder(device, ctx, w, h, fps, bitrate) { Output = output };
                    try { e.Init(act, hardware); return e; }
                    catch (Exception x) { errors.Add(x.Message); Log.Write((hardware ? "hardware" : "software") + " encoder: " + x.Message); e.Dispose(); }
                }
                return null;
            }
            finally
            {
                for (int i = 0; i < acts.Count; i++) { var a = acts[i]; Com.Release(ref a); }
            }
        }

        /// <summary>IMFActivate pointers (each owned by the caller), encoders of the GPU's vendor first.</summary>
        static List<IntPtr> Enumerate(uint flags, uint vendor)
        {
            var list = new List<IntPtr>();
            var input = new RegTypeInfo { Major = MfGuid.MediaTypeVideo, Sub = MfGuid.FormatNV12 };
            var output = new RegTypeInfo { Major = MfGuid.MediaTypeVideo, Sub = MfGuid.FormatH264 };
            IntPtr arr = IntPtr.Zero; uint n = 0;
            int hr = Api.MFTEnumEx(MfGuid.CategoryVideoEncoder, flags, &input, &output, &arr, &n);
            if (hr < 0 || arr == IntPtr.Zero) return list;
            var p = (IntPtr*)arr.ToPointer();
            for (int i = 0; i < n; i++) if (p[i] != IntPtr.Zero) list.Add(p[i]);
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(arr);
            if (vendor != 0)
            {
                var tag = "VEN_" + vendor.ToString("X4");
                list = list.OrderBy(a => string.Equals(Com.GetString(a, MfGuid.HARDWARE_VENDOR_ID), tag, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            }
            return list;
        }

        void Init(IntPtr act, bool hardware)
        {
            activate = act;    // owned from here (released in Dispose)
            Hardware = hardware;
            Name = Com.GetString(act, MfGuid.FRIENDLY_NAME) ?? (hardware ? "hardware encoder" : "software encoder");
            Com.Check(Com.ActivateObject(act, Iid.MFTransform, out mft), "ActivateObject(" + Name + ")");

            bool d3dAware = false;
            if (Com.MftGetAttributes(mft, out var attrs) >= 0 && attrs != IntPtr.Zero)
            {
                if (Com.GetU32(attrs, MfGuid.TRANSFORM_ASYNC, out var isAsync) >= 0 && isAsync != 0)
                {
                    Com.Check(Com.SetU32(attrs, MfGuid.TRANSFORM_ASYNC_UNLOCK, 1), "MF_TRANSFORM_ASYNC_UNLOCK");
                    Async = true;
                }
                Com.SetU32(attrs, MfGuid.LOW_LATENCY, 1);
                d3dAware = Com.GetU32(attrs, MfGuid.SA_D3D11_AWARE, out var aware) >= 0 && aware != 0;
                Com.Release(ref attrs);
            }
            if (Async) Com.Check(Com.QI(mft, Iid.MFMediaEventGenerator, out events), "IMFMediaEventGenerator");

            if (hardware && d3dAware)
            {
                uint token = 0; IntPtr m = IntPtr.Zero;
                if (Api.MFCreateDXGIDeviceManager(&token, &m) >= 0)
                {
                    manager = m;
                    if (Com.ResetDevice(manager, device, token) >= 0 && Com.MftProcessMessage(mft, 2 /* SET_D3D_MANAGER */, (nuint)(void*)manager) >= 0) Gpu = true;
                    else Com.Release(ref manager);
                }
            }

            if (Com.QI(mft, Iid.CodecAPI, out codec) < 0) codec = IntPtr.Zero;
            ApplyCodecSettings();

            // output type first (encoders need it before the input type)
            int hr = SetOutput(77 /* Main */);
            if (hr < 0) hr = SetOutput(66 /* Baseline */);
            Com.Check(hr, "SetOutputType(H.264 " + w + "x" + h + ")");
            Com.Check(SetInput(), "SetInputType(NV12)");
            ApplyCodecSettings();   // some encoders reset properties when the types are set

            OutStreamInfo info;
            if (Com.MftGetOutputStreamInfo(mft, &info) >= 0)
            {
                providesSamples = (info.Flags & (0x100 | 0x200)) != 0;   // PROVIDES_SAMPLES | CAN_PROVIDE_SAMPLES
                outSize = info.Size;
            }
            if (outSize < 64 * 1024) outSize = (uint)Math.Max(256 * 1024, w * h * 3 / 2);

            if (!Gpu)
            {
                var d = new Tex2DDesc { Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 103 /* NV12 */, SampleCount = 1, Usage = 3 /* STAGING */, CpuAccessFlags = 0x20000 /* READ */ };
                Com.Check(Com.CreateTexture2D(device, &d, out staging), "CreateTexture2D(NV12 staging)");
            }
            Com.MftProcessMessage(mft, 0x10000000 /* NOTIFY_BEGIN_STREAMING */, (nuint)0);
            Com.MftProcessMessage(mft, 0x10000003 /* NOTIFY_START_OF_STREAM */, (nuint)0);
            Log.Write($"encoder: {Name} ({(Hardware ? "hardware" : "software")}, {(Async ? "async" : "sync")}, {(Gpu ? "GPU input" : "system-memory input")}) {w}x{h} {fps} fps {bitrate / 1000} kbps");
        }

        void ApplyCodecSettings()
        {
            if (codec == IntPtr.Zero) return;
            Com.CodecSet(codec, MfGuid.AVLowLatencyMode, Variant.B(true));
            Com.CodecSet(codec, MfGuid.AVEncCommonRateControlMode, Variant.U4(0 /* CBR */));
            Com.CodecSet(codec, MfGuid.AVEncCommonMeanBitRate, Variant.U4((uint)bitrate));
            Com.CodecSet(codec, MfGuid.AVEncMPVGOPSize, Variant.U4((uint)Math.Max(1, fps * 2)));
            Com.CodecSet(codec, MfGuid.AVEncMPVDefaultBPictureCount, Variant.U4(0));
            if (!Hardware) Com.CodecSet(codec, MfGuid.AVEncCommonQualityVsSpeed, Variant.U4(0));   // fastest
        }

        static ulong Pack(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

        int SetOutput(uint profile)
        {
            IntPtr t = IntPtr.Zero;
            int hr = Api.MFCreateMediaType(&t);
            if (hr < 0) return hr;
            try
            {
                Com.SetGuid(t, MfGuid.MT_MAJOR_TYPE, MfGuid.MediaTypeVideo);
                Com.SetGuid(t, MfGuid.MT_SUBTYPE, MfGuid.FormatH264);
                Com.SetU32(t, MfGuid.MT_AVG_BITRATE, (uint)bitrate);
                Com.SetU64(t, MfGuid.MT_FRAME_SIZE, Pack(w, h));
                Com.SetU64(t, MfGuid.MT_FRAME_RATE, Pack(fps, 1));
                Com.SetU64(t, MfGuid.MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
                Com.SetU32(t, MfGuid.MT_INTERLACE_MODE, 2 /* progressive */);
                Com.SetU32(t, MfGuid.MT_MPEG2_PROFILE, profile);
                Colour(t);
                return Com.MftSetOutputType(mft, t);
            }
            finally { Com.Release(ref t); }
        }

        int SetInput()
        {
            IntPtr t = IntPtr.Zero;
            int hr = Api.MFCreateMediaType(&t);
            if (hr < 0) return hr;
            try
            {
                Com.SetGuid(t, MfGuid.MT_MAJOR_TYPE, MfGuid.MediaTypeVideo);
                Com.SetGuid(t, MfGuid.MT_SUBTYPE, MfGuid.FormatNV12);
                Com.SetU64(t, MfGuid.MT_FRAME_SIZE, Pack(w, h));
                Com.SetU64(t, MfGuid.MT_FRAME_RATE, Pack(fps, 1));
                Com.SetU64(t, MfGuid.MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
                Com.SetU32(t, MfGuid.MT_INTERLACE_MODE, 2);
                Colour(t);
                hr = Com.MftSetInputType(mft, t);
            }
            finally { Com.Release(ref t); }
            if (hr >= 0) return hr;
            // fall back to the encoder's own NV12 input type with our size/rate
            for (uint i = 0; i < 32; i++)
            {
                if (Com.MftGetInputAvailableType(mft, i, out var a) < 0) break;
                try
                {
                    Com.SetGuid(a, MfGuid.MT_SUBTYPE, MfGuid.FormatNV12);
                    Com.SetU64(a, MfGuid.MT_FRAME_SIZE, Pack(w, h));
                    Com.SetU64(a, MfGuid.MT_FRAME_RATE, Pack(fps, 1));
                    var r = Com.MftSetInputType(mft, a);
                    if (r >= 0) return r;
                }
                finally { Com.Release(ref a); }
            }
            return hr;
        }

        /// <summary>BT.709 limited range, matching the video processor's output colour space.</summary>
        static void Colour(IntPtr t)
        {
            Com.SetU32(t, MfGuid.MT_YUV_MATRIX, 1);
            Com.SetU32(t, MfGuid.MT_VIDEO_NOMINAL_RANGE, 2);
            Com.SetU32(t, MfGuid.MT_VIDEO_PRIMARIES, 2);
            Com.SetU32(t, MfGuid.MT_TRANSFER_FUNCTION, 5);
        }

        /// <summary>Live bitrate change; false = the encoder must be rebuilt for it.</summary>
        public bool SetBitrate(int bps)
        {
            if (codec == IntPtr.Zero) return false;
            if (Com.CodecSet(codec, MfGuid.AVEncCommonMeanBitRate, Variant.U4((uint)bps)) < 0) return false;
            bitrate = bps;
            return true;
        }

        /// <summary>SPS/PPS from the output media type (MF_MT_MPEG_SEQUENCE_HEADER), if the encoder publishes it.</summary>
        public byte[] SequenceHeader()
        {
            if (mft == IntPtr.Zero || Com.MftGetOutputCurrentType(mft, out var t) < 0) return null;
            try { return Com.GetBlob(t, MfGuid.MT_MPEG_SEQUENCE_HEADER); }
            finally { Com.Release(ref t); }
        }

        // ================================================================== encoding
        /// <summary>Encodes one NV12 texture (w×h); <paramref name="key"/> forces an IDR frame.</summary>
        public void Encode(IntPtr nv12, long tsUs, bool key)
        {
            if (key && codec != IntPtr.Zero) Com.CodecSet(codec, MfGuid.AVEncVideoForceKeyFrame, Variant.U4(1));
            IntPtr sample = IntPtr.Zero, buf = IntPtr.Zero;
            try
            {
                Com.Check(Api.MFCreateSample(&sample), "MFCreateSample");
                if (Gpu)
                {
                    var iid = Iid.D3D11Texture2D;
                    Com.Check(Api.MFCreateDXGISurfaceBuffer(&iid, nv12, 0, 0, &buf), "MFCreateDXGISurfaceBuffer");
                    if (Com.QI(buf, Iid.MF2DBuffer, out var b2d) >= 0)
                    {
                        if (Com.Buf2DContiguousLength(b2d, out var len) >= 0) Com.BufSetLength(buf, len);
                        Com.Release(ref b2d);
                    }
                }
                else
                {
                    uint size = (uint)(w * h * 3 / 2);
                    Com.Check(Api.MFCreateMemoryBuffer(size, &buf), "MFCreateMemoryBuffer");
                    Com.CopyResource(ctx, staging, nv12);
                    MappedSubresource m;
                    Com.Check(Com.Map(ctx, staging, &m), "Map(NV12)");
                    try
                    {
                        Com.Check(Com.BufLock(buf, out var dst, out _), "IMFMediaBuffer.Lock");
                        try
                        {
                            byte* src = (byte*)m.Data.ToPointer();
                            for (int y = 0; y < h; y++) Buffer.MemoryCopy(src + (long)y * m.RowPitch, dst + (long)y * w, w, w);
                            byte* uv = src + (long)m.RowPitch * h;
                            byte* duv = dst + (long)w * h;
                            for (int y = 0; y < h / 2; y++) Buffer.MemoryCopy(uv + (long)y * m.RowPitch, duv + (long)y * w, w, w);
                        }
                        finally { Com.BufUnlock(buf); }
                        Com.BufSetLength(buf, size);
                    }
                    finally { Com.Unmap(ctx, staging); }
                }
                Com.Check(Com.SampleAddBuffer(sample, buf), "AddBuffer");
                Com.SampleSetTime(sample, tsUs * 10);
                Com.SampleSetDuration(sample, 10_000_000L / Math.Max(1, fps));
                int hr = Com.MftProcessInput(mft, sample);
                if (hr == Com.MF_E_NOTACCEPTING && !Async) { Drain(); hr = Com.MftProcessInput(mft, sample); }
                if (Async && needInput > 0) needInput--;
                if (hr == Com.MF_E_NOTACCEPTING) return;     // dropped: the next frame goes in instead
                Com.Check(hr, "ProcessInput");
                InFlight++;
            }
            finally { Com.Release(ref buf); Com.Release(ref sample); }
            if (!Async) Drain();
        }

        /// <summary>Collects finished output (async: pumps the MFT's events without waiting).</summary>
        public void Poll()
        {
            if (!Async) { Drain(); return; }
            for (int guard = 0; guard < 64; guard++)
            {
                int hr = Com.GetEventNoWait(events, out var ev);
                if (hr == Com.MF_E_NO_EVENTS_AVAILABLE) return;
                Com.Check(hr, "GetEvent");
                uint type; int status;
                try { type = Com.EventType(ev); status = Com.EventStatus(ev); }
                finally { Com.Release(ref ev); }
                if (type == 601) needInput++;                                     // METransformNeedInput
                else if (type == 602) PullOne();                                  // METransformHaveOutput
                else if (type == 1 || status < 0) Com.Check(status < 0 ? status : unchecked((int)0x80004005), "encoder event " + type);   // MEError
            }
        }

        void Drain() { for (int i = 0; i < 16 && PullOne(); i++) { } }

        /// <summary>One ProcessOutput; false when the encoder needs more input.</summary>
        bool PullOne()
        {
            IntPtr own = IntPtr.Zero;
            if (!providesSamples)
            {
                IntPtr b = IntPtr.Zero;
                Com.Check(Api.MFCreateSample(&own), "MFCreateSample(out)");
                Com.Check(Api.MFCreateMemoryBuffer(outSize, &b), "MFCreateMemoryBuffer(out)");
                Com.SampleAddBuffer(own, b);
                Com.Release(ref b);
            }
            var db = new OutDataBuffer { StreamId = 0, Sample = own };
            uint st = 0;
            int hr = Com.MftProcessOutput(mft, &db, &st);
            if (db.Events != IntPtr.Zero) { var e = db.Events; Com.Release(ref e); }
            IntPtr sample = db.Sample != IntPtr.Zero ? db.Sample : own;
            if (sample != own) Com.Release(ref own);
            try
            {
                if (hr == Com.MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
                if (hr == Com.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (Com.MftGetOutputAvailableType(mft, 0, out var t) >= 0) { Com.MftSetOutputType(mft, t); Com.Release(ref t); }
                    return true;
                }
                Com.Check(hr, "ProcessOutput");
                if (sample == IntPtr.Zero) return true;
                Com.SampleGetTime(sample, out var t100);
                Com.Check(Com.SampleToContiguous(sample, out var cb), "ConvertToContiguousBuffer");
                byte[] data;
                try
                {
                    Com.Check(Com.BufLock(cb, out var p, out var len), "Lock(out)");
                    try { data = new ReadOnlySpan<byte>(p, (int)len).ToArray(); }
                    finally { Com.BufUnlock(cb); }
                }
                finally { Com.Release(ref cb); }
                if (InFlight > 0) InFlight--;
                if (data.Length > 0) Output?.Invoke(data, t100 / 10);
                return true;
            }
            finally { Com.Release(ref sample); }
        }

        public void Dispose()
        {
            if (mft != IntPtr.Zero)
            {
                try { Com.MftProcessMessage(mft, 0x10000002 /* NOTIFY_END_OF_STREAM */, (nuint)0); } catch { }
                try { Com.MftProcessMessage(mft, 0 /* COMMAND_FLUSH */, (nuint)0); } catch { }
            }
            Com.Release(ref codec);
            Com.Release(ref events);
            Com.Release(ref mft);
            if (activate != IntPtr.Zero) { try { Com.ShutdownObject(activate); } catch { } Com.Release(ref activate); }
            Com.Release(ref manager);
            Com.Release(ref staging);
        }
    }
}
