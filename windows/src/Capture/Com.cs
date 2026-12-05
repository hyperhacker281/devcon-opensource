using System.Runtime.InteropServices;

namespace DevCon.Capture
{
    /// <summary>A failed HRESULT from D3D11 / DXGI / Media Foundation.</summary>
    sealed class HrException : Exception
    {
        public int Hr { get; }
        public HrException(string what, int hr) : base($"{what} failed (0x{hr:X8})") { Hr = hr; }
    }

    /// <summary>The capture path can't work on this PC (no GPU duplication / video processor / H.264 encoder).</summary>
    sealed class UnsupportedException : Exception
    {
        public UnsupportedException(string message) : base(message) { }
    }

    // ===================================================================== structs (x64 layouts, checked against the SDK headers)
    [StructLayout(LayoutKind.Sequential)]
    struct Tex2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public uint SampleCount, SampleQuality;
        public int Usage;
        public uint BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MappedSubresource { public IntPtr Data; public uint RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    struct RectI { public int Left, Top, Right, Bottom; }

    /// <summary>DXGI_OUTPUT_DESC (96 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct OutputDesc
    {
        public fixed char DeviceName[32];
        public RectI Desktop;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    /// <summary>DXGI_OUTDUPL_FRAME_INFO (48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct FrameInfo
    {
        public long LastPresentTime, LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced, ProtectedContentMaskedOut;
        public int PointerX, PointerY, PointerVisible;
        public uint TotalMetadataBufferSize, PointerShapeBufferSize;
    }

    /// <summary>D3D11_VIDEO_PROCESSOR_CONTENT_DESC.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct VpContentDesc
    {
        public int InputFrameFormat;
        public uint InRateNum, InRateDen, InputWidth, InputHeight;
        public uint OutRateNum, OutRateDen, OutputWidth, OutputHeight;
        public int Usage;
    }

    /// <summary>D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC (Texture2D).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct VpInViewDesc { public uint FourCC; public int ViewDimension; public uint MipSlice, ArraySlice; }

    /// <summary>D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC (union sized by Texture2DArray).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct VpOutViewDesc { public int ViewDimension; public uint MipSlice, FirstArraySlice, ArraySize; }

    /// <summary>D3D11_VIDEO_PROCESSOR_STREAM (72 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct VpStream
    {
        public int Enable;
        public uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
        public IntPtr PastSurfaces, InputSurface, FutureSurfaces, PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RegTypeInfo { public Guid Major, Sub; }

    [StructLayout(LayoutKind.Sequential)]
    struct OutStreamInfo { public uint Flags, Size, Alignment; }

    /// <summary>MFT_OUTPUT_DATA_BUFFER (32 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct OutDataBuffer { public uint StreamId; public IntPtr Sample; public uint Status; public IntPtr Events; }

    /// <summary>VARIANT (24 bytes) for ICodecAPI: VT_UI4 / VT_BOOL only.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint UI4;
        [FieldOffset(8)] public short Bool;
        public static Variant U4(uint v) => new Variant { Vt = 19, UI4 = v };
        public static Variant B(bool v) => new Variant { Vt = 11, Bool = (short)(v ? -1 : 0) };
    }

    // ===================================================================== GUIDs
    static class Iid
    {
        public static readonly Guid DXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        public static readonly Guid DXGIOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        public static readonly Guid DXGISurface1 = new Guid("4ae63092-6327-4c1b-80ae-bfe12ea32b86");
        public static readonly Guid D3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        public static readonly Guid D3D11VideoDevice = new Guid("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
        public static readonly Guid D3D11VideoContext = new Guid("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");
        public static readonly Guid D3D10Multithread = new Guid("9b7e4e00-342c-4106-a19f-4f2704f689f0");
        public static readonly Guid MFTransform = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d");
        public static readonly Guid MFMediaEventGenerator = new Guid("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
        public static readonly Guid MF2DBuffer = new Guid("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");
        public static readonly Guid CodecAPI = new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    }

    static class MfGuid
    {
        public static readonly Guid CategoryVideoEncoder = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a");
        public static readonly Guid MediaTypeVideo = new Guid("73646976-0000-0010-8000-00aa00389b71");
        public static readonly Guid FormatNV12 = new Guid("3231564e-0000-0010-8000-00aa00389b71");   // FCC('NV12')
        public static readonly Guid FormatH264 = new Guid("34363248-0000-0010-8000-00aa00389b71");   // FCC('H264')
        public static readonly Guid MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static readonly Guid MT_PIXEL_ASPECT_RATIO = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        public static readonly Guid MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid MT_AVG_BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        public static readonly Guid MT_MPEG2_PROFILE = new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036");
        public static readonly Guid MT_MPEG_SEQUENCE_HEADER = new Guid("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
        public static readonly Guid MT_YUV_MATRIX = new Guid("3e23d450-2c75-4d25-a00e-b91670d12327");
        public static readonly Guid MT_VIDEO_NOMINAL_RANGE = new Guid("c21b8ee5-b956-4071-8daf-325edf5cab11");
        public static readonly Guid MT_VIDEO_PRIMARIES = new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
        public static readonly Guid MT_TRANSFER_FUNCTION = new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93");
        public static readonly Guid TRANSFORM_ASYNC = new Guid("f81a699a-649a-497d-8c73-29f8fed6ad7a");
        public static readonly Guid TRANSFORM_ASYNC_UNLOCK = new Guid("e5666d6b-3422-4eb6-a421-da7db1f8e207");
        public static readonly Guid SA_D3D11_AWARE = new Guid("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
        public static readonly Guid LOW_LATENCY = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");          // = CODECAPI_AVLowLatencyMode
        public static readonly Guid FRIENDLY_NAME = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
        public static readonly Guid HARDWARE_VENDOR_ID = new Guid("3aecb0cc-035b-4bcc-8185-2b8d551ef3af");
        // ICodecAPI properties
        public static readonly Guid AVLowLatencyMode = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid AVEncCommonRateControlMode = new Guid("1c0608e9-370c-4710-8a58-cb6181c42423");
        public static readonly Guid AVEncCommonMeanBitRate = new Guid("f7222374-2144-4815-b550-a37f8e12ee52");
        public static readonly Guid AVEncCommonQualityVsSpeed = new Guid("98332df8-03cd-476b-89fa-3f9e442dec9f");
        public static readonly Guid AVEncMPVGOPSize = new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        public static readonly Guid AVEncMPVDefaultBPictureCount = new Guid("8d390aac-dc5c-4200-b57f-814d04babab2");
        public static readonly Guid AVEncVideoForceKeyFrame = new Guid("398c1b98-8353-475a-9ef2-8f265d260345");
    }

    // ===================================================================== raw COM calls by vtable slot
    /// <summary>
    /// COM through vtable function pointers (slot numbers from the Windows SDK / mingw-w64 headers): no RCWs, no
    /// interop assemblies, so nothing to get wrong at compile time and every pointer is released explicitly.
    /// </summary>
    static unsafe class Com
    {
        public const int S_OK = 0;
        public const int E_ACCESSDENIED = unchecked((int)0x80070005);
        public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
        public const int DXGI_ERROR_UNSUPPORTED = unchecked((int)0x887A0004);
        public const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        public const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
        public const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
        public const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        public const int DXGI_ERROR_SESSION_DISCONNECTED = unchecked((int)0x887A0028);
        public const int DXGI_ERROR_NOT_CURRENTLY_AVAILABLE = unchecked((int)0x887A0022);
        public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
        public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);
        public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);

        public static void** Vt(IntPtr p) => *(void***)p.ToPointer();
        public static void Check(int hr, string what) { if (hr < 0) throw new HrException(what, hr); }

        public static int QI(IntPtr p, Guid iid, out IntPtr o)
        {
            IntPtr r = IntPtr.Zero;
            int hr = ((delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)Vt(p)[0])(p, &iid, &r);
            o = r;
            return hr;
        }
        public static void AddRef(IntPtr p) { if (p != IntPtr.Zero) ((delegate* unmanaged<IntPtr, uint>)Vt(p)[1])(p); }
        public static void Release(ref IntPtr p)
        {
            var q = p; p = IntPtr.Zero;
            if (q != IntPtr.Zero) ((delegate* unmanaged<IntPtr, uint>)Vt(q)[2])(q);
        }

        // ---------------------------------------------------------------- DXGI
        public static int FactoryEnumAdapters1(IntPtr f, uint i, out IntPtr a)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Vt(f)[12])(f, i, &r); a = r; return hr; }
        public static int AdapterEnumOutputs(IntPtr a, uint i, out IntPtr o)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Vt(a)[7])(a, i, &r); o = r; return hr; }
        /// <summary>IDXGIAdapter::GetDesc → VendorId (DXGI_ADAPTER_DESC: WCHAR[128] then UINT VendorId).</summary>
        public static uint AdapterVendor(IntPtr a)
        {
            byte* buf = stackalloc byte[512];
            int hr = ((delegate* unmanaged<IntPtr, byte*, int>)Vt(a)[8])(a, buf);
            return hr < 0 ? 0 : *(uint*)(buf + 256);
        }
        public static int OutputGetDesc(IntPtr o, OutputDesc* d) => ((delegate* unmanaged<IntPtr, OutputDesc*, int>)Vt(o)[7])(o, d);
        public static int DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr dupl)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, IntPtr, IntPtr*, int>)Vt(output1)[22])(output1, device, &r); dupl = r; return hr; }
        public static int AcquireNextFrame(IntPtr dupl, uint timeoutMs, FrameInfo* info, out IntPtr resource)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, FrameInfo*, IntPtr*, int>)Vt(dupl)[8])(dupl, timeoutMs, info, &r); resource = r; return hr; }
        public static int ReleaseFrame(IntPtr dupl) => ((delegate* unmanaged<IntPtr, int>)Vt(dupl)[14])(dupl);
        public static int SurfaceGetDC(IntPtr surface1, out IntPtr hdc)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, int, IntPtr*, int>)Vt(surface1)[11])(surface1, 0, &r); hdc = r; return hr; }
        public static int SurfaceReleaseDC(IntPtr surface1) => ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(surface1)[12])(surface1, IntPtr.Zero);

        // ---------------------------------------------------------------- D3D11
        public static int CreateTexture2D(IntPtr dev, Tex2DDesc* d, out IntPtr tex)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, Tex2DDesc*, IntPtr, IntPtr*, int>)Vt(dev)[5])(dev, d, IntPtr.Zero, &r); tex = r; return hr; }
        public static void TextureGetDesc(IntPtr tex, Tex2DDesc* d) => ((delegate* unmanaged<IntPtr, Tex2DDesc*, void>)Vt(tex)[10])(tex, d);
        public static int Map(IntPtr ctx, IntPtr res, MappedSubresource* m) => ((delegate* unmanaged<IntPtr, IntPtr, uint, int, uint, MappedSubresource*, int>)Vt(ctx)[14])(ctx, res, 0, 1 /* D3D11_MAP_READ */, 0, m);
        public static void Unmap(IntPtr ctx, IntPtr res) => ((delegate* unmanaged<IntPtr, IntPtr, uint, void>)Vt(ctx)[15])(ctx, res, 0);
        public static void CopyResource(IntPtr ctx, IntPtr dst, IntPtr src) => ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)Vt(ctx)[47])(ctx, dst, src);
        public static void Flush(IntPtr ctx) => ((delegate* unmanaged<IntPtr, void>)Vt(ctx)[111])(ctx);
        public static int SetMultithreadProtected(IntPtr mt, bool on) => ((delegate* unmanaged<IntPtr, int, int>)Vt(mt)[5])(mt, on ? 1 : 0);

        // ID3D11VideoDevice
        public static int CreateVideoProcessorEnumerator(IntPtr vdev, VpContentDesc* d, out IntPtr e)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, VpContentDesc*, IntPtr*, int>)Vt(vdev)[10])(vdev, d, &r); e = r; return hr; }
        public static int CreateVideoProcessor(IntPtr vdev, IntPtr en, out IntPtr vp)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, IntPtr, uint, IntPtr*, int>)Vt(vdev)[4])(vdev, en, 0, &r); vp = r; return hr; }
        public static int CreateVideoProcessorInputView(IntPtr vdev, IntPtr res, IntPtr en, VpInViewDesc* d, out IntPtr v)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, VpInViewDesc*, IntPtr*, int>)Vt(vdev)[8])(vdev, res, en, d, &r); v = r; return hr; }
        public static int CreateVideoProcessorOutputView(IntPtr vdev, IntPtr res, IntPtr en, VpOutViewDesc* d, out IntPtr v)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, VpOutViewDesc*, IntPtr*, int>)Vt(vdev)[9])(vdev, res, en, d, &r); v = r; return hr; }

        // ID3D11VideoContext
        public static void VpSetOutputColorSpace(IntPtr vctx, IntPtr vp, uint cs) => ((delegate* unmanaged<IntPtr, IntPtr, uint*, void>)Vt(vctx)[15])(vctx, vp, &cs);
        public static void VpSetStreamFrameFormat(IntPtr vctx, IntPtr vp, int fmt) => ((delegate* unmanaged<IntPtr, IntPtr, uint, int, void>)Vt(vctx)[27])(vctx, vp, 0, fmt);
        public static void VpSetStreamColorSpace(IntPtr vctx, IntPtr vp, uint cs) => ((delegate* unmanaged<IntPtr, IntPtr, uint, uint*, void>)Vt(vctx)[28])(vctx, vp, 0, &cs);
        public static void VpSetStreamAutoProcessingMode(IntPtr vctx, IntPtr vp, bool on) => ((delegate* unmanaged<IntPtr, IntPtr, uint, int, void>)Vt(vctx)[37])(vctx, vp, 0, on ? 1 : 0);
        public static int VpBlt(IntPtr vctx, IntPtr vp, IntPtr outView, VpStream* s) => ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, uint, uint, VpStream*, int>)Vt(vctx)[53])(vctx, vp, outView, 0, 1, s);

        // ---------------------------------------------------------------- Media Foundation
        // IMFAttributes (also IMFMediaType, IMFSample, IMFActivate, IMFMediaEvent)
        public static int GetU32(IntPtr a, Guid key, out uint v) { uint r = 0; int hr = ((delegate* unmanaged<IntPtr, Guid*, uint*, int>)Vt(a)[7])(a, &key, &r); v = r; return hr; }
        public static int SetU32(IntPtr a, Guid key, uint v) => ((delegate* unmanaged<IntPtr, Guid*, uint, int>)Vt(a)[21])(a, &key, v);
        public static int SetU64(IntPtr a, Guid key, ulong v) => ((delegate* unmanaged<IntPtr, Guid*, ulong, int>)Vt(a)[22])(a, &key, v);
        public static int SetGuid(IntPtr a, Guid key, Guid v) => ((delegate* unmanaged<IntPtr, Guid*, Guid*, int>)Vt(a)[24])(a, &key, &v);
        public static string GetString(IntPtr a, Guid key)
        {
            char* s = null; uint len = 0;
            int hr = ((delegate* unmanaged<IntPtr, Guid*, char**, uint*, int>)Vt(a)[13])(a, &key, &s, &len);
            if (hr < 0 || s == null) return null;
            try { return new string(s, 0, (int)len); }
            finally { Marshal.FreeCoTaskMem((IntPtr)(void*)s); }
        }
        public static byte[] GetBlob(IntPtr a, Guid key)
        {
            uint size = 0;
            if (((delegate* unmanaged<IntPtr, Guid*, uint*, int>)Vt(a)[14])(a, &key, &size) < 0 || size == 0 || size > 1 << 20) return null;
            var b = new byte[size];
            uint got = 0;
            fixed (byte* p = b)
                if (((delegate* unmanaged<IntPtr, Guid*, byte*, uint, uint*, int>)Vt(a)[15])(a, &key, p, size, &got) < 0) return null;
            return b;
        }

        // IMFActivate
        public static int ActivateObject(IntPtr act, Guid iid, out IntPtr o)
        { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)Vt(act)[33])(act, &iid, &r); o = r; return hr; }
        public static int ShutdownObject(IntPtr act) => ((delegate* unmanaged<IntPtr, int>)Vt(act)[34])(act);

        // IMFTransform
        public static int MftGetOutputStreamInfo(IntPtr t, OutStreamInfo* i) => ((delegate* unmanaged<IntPtr, uint, OutStreamInfo*, int>)Vt(t)[7])(t, 0, i);
        public static int MftGetAttributes(IntPtr t, out IntPtr a) { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, IntPtr*, int>)Vt(t)[8])(t, &r); a = r; return hr; }
        public static int MftGetInputAvailableType(IntPtr t, uint idx, out IntPtr mt) { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, uint, IntPtr*, int>)Vt(t)[13])(t, 0, idx, &r); mt = r; return hr; }
        public static int MftGetOutputAvailableType(IntPtr t, uint idx, out IntPtr mt) { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, uint, IntPtr*, int>)Vt(t)[14])(t, 0, idx, &r); mt = r; return hr; }
        public static int MftSetInputType(IntPtr t, IntPtr mt) => ((delegate* unmanaged<IntPtr, uint, IntPtr, uint, int>)Vt(t)[15])(t, 0, mt, 0);
        public static int MftSetOutputType(IntPtr t, IntPtr mt) => ((delegate* unmanaged<IntPtr, uint, IntPtr, uint, int>)Vt(t)[16])(t, 0, mt, 0);
        public static int MftGetOutputCurrentType(IntPtr t, out IntPtr mt) { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Vt(t)[18])(t, 0, &r); mt = r; return hr; }
        public static int MftProcessMessage(IntPtr t, int msg, nuint param) => ((delegate* unmanaged<IntPtr, int, nuint, int>)Vt(t)[23])(t, msg, param);
        public static int MftProcessInput(IntPtr t, IntPtr sample) => ((delegate* unmanaged<IntPtr, uint, IntPtr, uint, int>)Vt(t)[24])(t, 0, sample, 0);
        public static int MftProcessOutput(IntPtr t, OutDataBuffer* b, uint* status) => ((delegate* unmanaged<IntPtr, uint, uint, OutDataBuffer*, uint*, int>)Vt(t)[25])(t, 0, 1, b, status);

        // IMFMediaEventGenerator / IMFMediaEvent
        public static int GetEventNoWait(IntPtr gen, out IntPtr ev) { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Vt(gen)[3])(gen, 1 /* MF_EVENT_FLAG_NO_WAIT */, &r); ev = r; return hr; }
        public static uint EventType(IntPtr ev) { uint t = 0; ((delegate* unmanaged<IntPtr, uint*, int>)Vt(ev)[33])(ev, &t); return t; }
        public static int EventStatus(IntPtr ev) { int s = 0; ((delegate* unmanaged<IntPtr, int*, int>)Vt(ev)[35])(ev, &s); return s; }

        // IMFSample
        public static int SampleGetTime(IntPtr s, out long t) { long r = 0; int hr = ((delegate* unmanaged<IntPtr, long*, int>)Vt(s)[35])(s, &r); t = r; return hr; }
        public static int SampleSetTime(IntPtr s, long t) => ((delegate* unmanaged<IntPtr, long, int>)Vt(s)[36])(s, t);
        public static int SampleSetDuration(IntPtr s, long d) => ((delegate* unmanaged<IntPtr, long, int>)Vt(s)[38])(s, d);
        public static int SampleToContiguous(IntPtr s, out IntPtr buf) { IntPtr r = IntPtr.Zero; int hr = ((delegate* unmanaged<IntPtr, IntPtr*, int>)Vt(s)[41])(s, &r); buf = r; return hr; }
        public static int SampleAddBuffer(IntPtr s, IntPtr buf) => ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(s)[42])(s, buf);

        // IMFMediaBuffer / IMF2DBuffer
        public static int BufLock(IntPtr b, out byte* p, out uint cur)
        { byte* q = null; uint max = 0, c = 0; int hr = ((delegate* unmanaged<IntPtr, byte**, uint*, uint*, int>)Vt(b)[3])(b, &q, &max, &c); p = q; cur = c; return hr; }
        public static int BufUnlock(IntPtr b) => ((delegate* unmanaged<IntPtr, int>)Vt(b)[4])(b);
        public static int BufSetLength(IntPtr b, uint len) => ((delegate* unmanaged<IntPtr, uint, int>)Vt(b)[6])(b, len);
        public static int Buf2DContiguousLength(IntPtr b2d, out uint len) { uint r = 0; int hr = ((delegate* unmanaged<IntPtr, uint*, int>)Vt(b2d)[7])(b2d, &r); len = r; return hr; }

        // IMFDXGIDeviceManager / ICodecAPI
        public static int ResetDevice(IntPtr mgr, IntPtr device, uint token) => ((delegate* unmanaged<IntPtr, IntPtr, uint, int>)Vt(mgr)[7])(mgr, device, token);
        public static int CodecSet(IntPtr codec, Guid api, Variant v) => ((delegate* unmanaged<IntPtr, Guid*, Variant*, int>)Vt(codec)[9])(codec, &api, &v);
    }

    // ===================================================================== exported functions
    static unsafe class Api
    {
        [DllImport("d3d11.dll")]
        public static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels, uint levels,
            uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);
        [DllImport("dxgi.dll")]
        public static extern int CreateDXGIFactory1(Guid* riid, IntPtr* factory);

        [DllImport("mfplat.dll")] public static extern int MFStartup(uint version, uint flags);
        [DllImport("mfplat.dll")] public static extern int MFShutdown();
        [DllImport("mfplat.dll")] public static extern int MFCreateMediaType(IntPtr* type);
        [DllImport("mfplat.dll")] public static extern int MFCreateSample(IntPtr* sample);
        [DllImport("mfplat.dll")] public static extern int MFCreateMemoryBuffer(uint maxLength, IntPtr* buffer);
        [DllImport("mfplat.dll")] public static extern int MFCreateDXGISurfaceBuffer(Guid* riid, IntPtr surface, uint subresource, int bottomUp, IntPtr* buffer);
        [DllImport("mfplat.dll")] public static extern int MFCreateDXGIDeviceManager(uint* token, IntPtr* manager);
        [DllImport("mfplat.dll")]
        public static extern int MFTEnumEx(Guid category, uint flags, RegTypeInfo* input, RegTypeInfo* output, IntPtr* activates, uint* count);

        [DllImport("ole32.dll")] public static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        public const uint MF_VERSION = 0x00020070;
        public const uint MFSTARTUP_LITE = 1;
    }
}
