using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace VideoBuilder.Media;

/// <summary>GPU 上のフレームの種類 (VideoReader.AcceptHardwareFrames で、受け取れるものを指定する)。</summary>
[Flags]
public enum HardwareFrameKinds
{
    None = 0,
    /// <summary>VAAPI のフレーム。DRM PRIME (DMA-BUF) として取り出し、EGL で GL のテクスチャに取り込む。</summary>
    Vaapi = 1,
    /// <summary>NVDEC (CUDA) のフレーム。CUDA と GL の相互運用で、GPU の中で GL のテクスチャへ写す。</summary>
    Cuda = 2,
    /// <summary>
    /// 10 ビットの P010 のフレームも受け取る (VAAPI・CUDA と組み合わせて指定する)。GL で 16 ビットのテクスチャを使えるときだけ (設計書 22.62)。
    /// </summary>
    TenBit = 4,
    /// <summary>
    /// Direct3D 11 (D3D11VA のデコード・Windows のエンコーダ) のフレーム。デコードしたものは、描画の Direct3D 11 のデバイスと共有するテクスチャへ
    /// GPU の中で写して ANGLE で取り込み、エンコーダのものは ANGLE で面へ直接描く (設計書 22.65)。
    /// </summary>
    D3D11 = 8,
    /// <summary>
    /// Direct3D 12 (D3D12VA のデコード) のフレーム。置き場は共有できる (D3D12_HEAP_FLAG_SHARED) ように作り、描画の Direct3D 11 のデバイスで開いて
    /// ANGLE で取り込む (設計書 22.76)。
    /// </summary>
    D3D12 = 16,
}

/// <summary>GPU 上のフレームの面の並び (設計書 22.58・22.62)。</summary>
public enum HardwareSurface
{
    /// <summary>8 ビットの NV12 (Y と、U・V が交互の面)。DMA-BUF は R8 + GR88。</summary>
    Nv12,
    /// <summary>8 ビットの I420 (Y・U・V が別々の面。VAAPI だけ。新しい iHD のドライバや MJPEG のデコード)。DMA-BUF は R8 x3。</summary>
    I420,
    /// <summary>10 ビットの P010 (NV12 と同じ並びで 1 画素 16 ビット、上位 10 ビットに値)。DMA-BUF は R16 + GR1616。</summary>
    P010,
}

/// <summary>GPU のデバイスへの参照 (<see cref="HardwareFrame.KeepDevice"/>)。どのスレッドで Dispose してもよい。</summary>
public sealed unsafe class HardwareDeviceRef : IDisposable
{
    private AVBufferRef* _ref;
    internal HardwareDeviceRef(AVBufferRef* r) { _ref = r; }
    public void Dispose()
    {
        var r = _ref;
        _ref = null;
        if (r != null) ffmpeg.av_buffer_unref(&r);
    }
}

/// <summary>
/// FFmpeg の Direct3D 11 のデバイス (AVD3D11VADeviceContext) の中身。Device・Context は COM のポインタで、参照は増やしていない
/// (フレームを持っている間は消えない)。Context を使う間は <see cref="Enter"/> と <see cref="Leave"/> で排他する。
/// </summary>
public readonly unsafe record struct D3D11DeviceAccess(IntPtr Device, IntPtr Context, IntPtr LockFn, IntPtr UnlockFn, IntPtr LockCtx)
{
    public void Enter() { if (LockFn != IntPtr.Zero) ((delegate* unmanaged<IntPtr, void>)LockFn)(LockCtx); }
    public void Leave() { if (UnlockFn != IntPtr.Zero) ((delegate* unmanaged<IntPtr, void>)UnlockFn)(LockCtx); }
}

/// <summary>DMA-BUF の 1 つの層 (1 つの面)。</summary>
/// <param name="DrmFormat">DRM の形式 (fourcc。'R8  ' や 'GR88')。</param>
/// <param name="Modifier">並び方 (タイル化など)。DRM_FORMAT_MOD_INVALID なら指定なし。</param>
public readonly record struct DmaBufLayer(uint DrmFormat, int Fd, long Offset, long Pitch, ulong Modifier, int Width, int Height);

/// <summary>
/// ハードウェアデコードした NV12・I420・P010 のフレーム (GPU 上のまま。メモリへ写していない)。設計書 22.58。
/// Dispose するまで、デコーダはこのフレームの置き場を使い回さない。
/// どのスレッドで Dispose してもよい。
/// </summary>
public sealed unsafe class HardwareFrame : IDisposable
{
    public const ulong DrmFormatModInvalid = 0x00ffffffffffffffUL;
    /// <summary>DRM_FORMAT_R8 / DRM_FORMAT_GR88 / DRM_FORMAT_NV12。</summary>
    public const uint DrmR8 = 0x20203852, DrmGR88 = 0x38385247, DrmNV12 = 0x3231564E;
    /// <summary>DRM_FORMAT_R16 / DRM_FORMAT_GR1616 / DRM_FORMAT_P010 / DRM_FORMAT_YUV420 (I420)。</summary>
    public const uint DrmR16 = 0x20363152, DrmGR1616 = 0x32335247, DrmP010 = 0x30313050, DrmYUV420 = 0x32315559;

    private AVFrame* _frame;
    private AVFrame* _mapped;

    public HardwareFrameKinds Kind { get; }
    /// <summary>面の並び。</summary>
    public HardwareSurface Surface { get; }
    /// <summary>フルレンジ (0〜255。MJPEG のプロキシなど) か。リミテッドレンジ (16〜235) なら false。</summary>
    public bool FullRange { get; }
    /// <summary>元のフレームの大きさ (縮めない)。</summary>
    public int Width { get; }
    public int Height { get; }

    internal HardwareFrame(AVFrame* frame, HardwareFrameKinds kind)
    {
        _frame = frame; Kind = kind; Width = frame->width; Height = frame->height;
        Surface = SurfaceOf(frame) ?? HardwareSurface.Nv12;
        FullRange = frame->color_range == AVColorRange.AVCOL_RANGE_JPEG;
    }

    /// <summary>GPU 上のフレームの面の並び。扱えない並び (4:2:2 など) なら null。</summary>
    internal static HardwareSurface? SurfaceOf(AVFrame* frame)
    {
        if (frame->hw_frames_ctx == null) return null;
        var fc = (AVHWFramesContext*)frame->hw_frames_ctx->data;
        return fc->sw_format switch
        {
            AVPixelFormat.AV_PIX_FMT_NV12 => HardwareSurface.Nv12,
            // VAAPI の置き場の形式は、ドライバが対応するもののうち元の形式に合うものを FFmpeg が選ぶ (iHD は yuv420p に I420 を出す)
            AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUVJ420P when (AVPixelFormat)frame->format == AVPixelFormat.AV_PIX_FMT_VAAPI => HardwareSurface.I420,
            AVPixelFormat.AV_PIX_FMT_P010LE => HardwareSurface.P010,
            _ => null,
        };
    }

    /// <summary>
    /// フレームが GPU 上の扱える並び (8 ビットの NV12・I420、10 ビットの P010) なら、その種類を返す (VAAPI・CUDA のどちらでもなければ None)。
    /// </summary>
    internal static HardwareFrameKinds KindOf(AVFrame* frame)
    {
        if (SurfaceOf(frame) == null) return HardwareFrameKinds.None;
        return (AVPixelFormat)frame->format switch
        {
            AVPixelFormat.AV_PIX_FMT_VAAPI => HardwareFrameKinds.Vaapi,
            AVPixelFormat.AV_PIX_FMT_CUDA => HardwareFrameKinds.Cuda,
            AVPixelFormat.AV_PIX_FMT_D3D11 => HardwareFrameKinds.D3D11,
            // D3D12VA は、置き場を共有できるように作れたときだけ (HardwareDecoding が試して決める)
            AVPixelFormat.AV_PIX_FMT_D3D12 when D3D12Shared(frame) => HardwareFrameKinds.D3D12,
            _ => HardwareFrameKinds.None,
        };
    }

    // ---------------- Direct3D 12 ----------------

    /// <summary>D3D12VA のフレームの置き場が、共有できるように (D3D12_HEAP_FLAG_SHARED) 作られているか。</summary>
    private static bool D3D12Shared(AVFrame* frame)
    {
        if (frame->hw_frames_ctx == null) return false;
        var fc = (AVHWFramesContext*)frame->hw_frames_ctx->data;
        return (((AVD3D12VAFramesContextLayout*)fc->hwctx)->HeapFlags & D3D12.HEAP_FLAG_SHARED) != 0;
    }

    /// <summary>
    /// Direct3D 12 のフレームのテクスチャ (ID3D12Resource) と、その中の番号 (subresource。1 枚ずつなら 0)。
    /// テクスチャは、このフレームを Dispose するまで使える。
    /// </summary>
    public (IntPtr Texture, int Subresource) D3D12Texture
    {
        get
        {
            if (Kind != HardwareFrameKinds.D3D12 || _frame == null) return default;
            var f = (AVD3D12VAFrameLayout*)_frame->data[0];
            return f == null ? default : (f->Texture, f->SubresourceIndex);
        }
    }

    /// <summary>
    /// Direct3D 12 のフレームのテクスチャの共有のハンドル (NT のハンドル。呼び出し側が CloseHandle する)。作れなければ IntPtr.Zero (error に理由)。
    /// </summary>
    public IntPtr CreateD3D12SharedHandle(out string? error)
    {
        error = null;
        var (texture, _) = D3D12Texture;
        if (texture == IntPtr.Zero || _frame->hw_frames_ctx == null) { error = "Direct3D 12 のフレームではありません"; return IntPtr.Zero; }
        var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
        var device = ((AVD3D12VADeviceContextLayout*)fc->device_ctx->hwctx)->Device;
        int hr = D3D12.CreateSharedHandle(device, texture, out var handle);
        if (hr < 0) { error = $"Direct3D 12 のテクスチャの共有のハンドルを作れません (0x{hr:X8})"; return IntPtr.Zero; }
        return handle;
    }

    /// <summary>
    /// Direct3D 12 のフレームのデコードが GPU で終わるまで待つ (フレームのフェンス)。描画のデバイス (Direct3D 11) からは、
    /// デコーダのフェンスを GPU の上で待てない (共有のフェンスではない) ので、CPU で待つ。待てなければ false。
    /// </summary>
    public bool WaitD3D12Decoded()
    {
        if (Kind != HardwareFrameKinds.D3D12 || _frame == null) return false;
        var f = (AVD3D12VAFrameLayout*)_frame->data[0];
        if (f == null || f->Fence == IntPtr.Zero) return false;
        if (D3D12.FenceCompletedValue(f->Fence) >= f->FenceValue) return true;
        // イベントを渡さなければ、終わるまでこの呼び出しが戻らない
        return D3D12.FenceSetEventOnCompletion(f->Fence, f->FenceValue, IntPtr.Zero) >= 0;
    }

    // libavutil/hwcontext_d3d12va.h の構造体 (FFmpeg.AutoGen にはない)
    [StructLayout(LayoutKind.Sequential)]
    internal struct AVD3D12VADeviceContextLayout
    {
        public IntPtr Device, VideoDevice, Lock, Unlock, LockCtx;
        public int ResourceFlags, HeapFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AVD3D12VAFramesContextLayout
    {
        public int Format, ResourceFlags, HeapFlags;
        public IntPtr TextureArray;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AVD3D12VAFrameLayout
    {
        public IntPtr Texture;
        public int SubresourceIndex;
        public IntPtr Fence, Event;
        public ulong FenceValue;
        public int Flags;
    }

    // ---------------- Direct3D 11 ----------------

    /// <summary>
    /// Direct3D 11 のフレームのテクスチャ (ID3D11Texture2D) と、その中の番号 (テクスチャの配列のときの位置。1 枚ずつなら 0)。
    /// テクスチャは、このフレームを Dispose するまで使える。
    /// </summary>
    public (IntPtr Texture, int Slice) D3D11Texture =>
        Kind == HardwareFrameKinds.D3D11 && _frame != null ? ((IntPtr)_frame->data[0], (int)(nint)_frame->data[1]) : default;

    /// <summary>
    /// Direct3D 11 のフレームのテクスチャを、シェーダから読めるか (置き場が D3D11_BIND_SHADER_RESOURCE 付きで作られているか)。
    /// 描画のデバイスでデコードしたもの (<see cref="D3D11DecoderDevice"/>) は読めるので、写さずにそのまま描画 (ANGLE) に取り込める。
    /// </summary>
    public bool D3D11ShaderReadable
    {
        get
        {
            if (Kind != HardwareFrameKinds.D3D11 || _frame == null || _frame->hw_frames_ctx == null) return false;
            var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
            return (((AVD3D11VAFramesContextLayout*)fc->hwctx)->BindFlags & D3D11BindShaderResource) != 0;
        }
    }

    /// <summary>
    /// Direct3D 11・12 のフレームのテクスチャ (置き場) の大きさ。デコーダの置き場は 16 などの倍数に切り上げてあるので、フレームより大きいことがある。
    /// </summary>
    public (int Width, int Height) GpuTextureSize
    {
        get
        {
            if (Kind is not (HardwareFrameKinds.D3D11 or HardwareFrameKinds.D3D12) || _frame == null || _frame->hw_frames_ctx == null) return default;
            var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
            return (fc->width, fc->height);
        }
    }

    internal const uint D3D11BindShaderResource = 0x8, D3D11BindDecoder = 0x200;

    /// <summary>
    /// Direct3D 11 のフレームのデバイス (AVD3D11VADeviceContext の device・device_context と、その排他の lock・unlock)。
    /// device_context は FFmpeg (デコーダ・エンコーダ) も別のスレッドで使うので、使う間は Lock で排他する。
    /// </summary>
    public D3D11DeviceAccess? D3D11Device
    {
        get
        {
            if (Kind != HardwareFrameKinds.D3D11 || _frame == null || _frame->hw_frames_ctx == null) return null;
            var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
            var d = (AVD3D11VADeviceContextLayout*)fc->device_ctx->hwctx;
            return new D3D11DeviceAccess(d->Device, d->DeviceContext, d->Lock, d->Unlock, d->LockCtx);
        }
    }

    // libavutil/hwcontext_d3d11va.h の AVD3D11VADeviceContext (FFmpeg.AutoGen にはない)
    [StructLayout(LayoutKind.Sequential)]
    internal struct AVD3D11VADeviceContextLayout
    {
        public IntPtr Device, DeviceContext, VideoDevice, VideoContext, Lock, Unlock, LockCtx;
        /// <summary>このデバイスで作るフレームの置き場に足す BindFlags・MiscFlags (FFmpeg 7.1 から)。</summary>
        public uint BindFlags, MiscFlags;
    }

    // libavutil/hwcontext_d3d11va.h の AVD3D11VAFramesContext (FFmpeg.AutoGen にはない)
    [StructLayout(LayoutKind.Sequential)]
    internal struct AVD3D11VAFramesContextLayout
    {
        public IntPtr Texture;
        public uint BindFlags, MiscFlags;
        public IntPtr TextureInfos;
    }

    // ---------------- VAAPI: DMA-BUF として取り出す ----------------

    /// <summary>
    /// VAAPI のフレームを DRM PRIME (DMA-BUF) として取り出す (av_hwframe_map。GPU のデコードが終わるのも待つ)。
    /// 取り出した fd は Dispose まで開いている。取り出せなければ false (error に理由)。
    /// write なら、書き込む (中身は捨ててよい) つもりで取り出す (エンコーダに渡すフレームに GPU で描くとき)。
    /// </summary>
    public bool TryMapDmaBuf(out DmaBufLayer[] layers, out string? error, bool write = false)
    {
        layers = Array.Empty<DmaBufLayer>();
        error = null;
        if (Kind != HardwareFrameKinds.Vaapi || _frame == null) { error = "VAAPI のフレームではありません"; return false; }
        if (_mapped == null)
        {
            var m = ffmpeg.av_frame_alloc();
            m->format = (int)AVPixelFormat.AV_PIX_FMT_DRM_PRIME;
            int ret = ffmpeg.av_hwframe_map(m, _frame, write ? 2 | 4 /* AV_HWFRAME_MAP_WRITE | OVERWRITE */ : 1 /* AV_HWFRAME_MAP_READ */);
            if (ret < 0)
            {
                ffmpeg.av_frame_free(&m);
                error = "DMA-BUF として取り出せません: " + FFmpegLoader.ErrorText(ret);
                return false;
            }
            _mapped = m;
        }
        var d = (DrmFrameDescriptor*)_mapped->data[0];
        if (d == null || d->NbLayers <= 0 || d->NbLayers > 4 || d->NbObjects <= 0 || d->NbObjects > 4) { error = "DMA-BUF の中身が読めません"; return false; }
        int cw = (Width + 1) / 2, ch = (Height + 1) / 2;
        var list = new List<DmaBufLayer>();
        for (int l = 0; l < d->NbLayers; l++)
        {
            ref var layer = ref d->Layers[l];
            for (int p = 0; p < layer.NbPlanes && p < 4; p++)
            {
                ref var plane = ref layer.Planes[p];
                if (plane.ObjectIndex < 0 || plane.ObjectIndex >= d->NbObjects) { error = "DMA-BUF の中身が読めません"; return false; }
                ref var obj = ref d->Objects[plane.ObjectIndex];
                // NV12・P010・I420 を 1 つの層で返されたら、面ごとの層 (R8・GR88 / R16・GR1616 / R8 x3) として扱う
                uint format = layer.Format switch
                {
                    DrmNV12 => p == 0 ? DrmR8 : DrmGR88,
                    DrmP010 => p == 0 ? DrmR16 : DrmGR1616,
                    DrmYUV420 => DrmR8,
                    _ => layer.Format,
                };
                // 2 つ目の面からは U・V (4:2:0 なので縦横半分)
                bool chroma = list.Count > 0;
                list.Add(new DmaBufLayer(format, obj.Fd, plane.Offset, plane.Pitch, obj.FormatModifier, chroma ? cw : Width, chroma ? ch : Height));
            }
        }
        layers = list.ToArray();
        return true;
    }

    // ---------------- CUDA ----------------

    /// <summary>CUDA のコンテキスト (CUcontext) とストリーム (CUstream)。フレームは、このストリームの上で使う。</summary>
    public (IntPtr Context, IntPtr Stream) CudaContext
    {
        get
        {
            if (Kind != HardwareFrameKinds.Cuda || _frame == null) return default;
            var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
            var cu = (IntPtr*)fc->device_ctx->hwctx;   // AVCUDADeviceContext { CUcontext cuda_ctx; CUstream stream; ... }
            return (cu[0], cu[1]);
        }
    }

    /// <summary>
    /// このフレームの GPU のデバイスへの参照 (Dispose で手放す)。持っている間は、デバイス (CUDA のコンテキストなど) が消えない。
    /// デコーダや共有のデバイスが先に手放されても、このデバイスで作ったもの (CUDA に登録した GL のテクスチャなど) を後から片付けられるようにする。
    /// </summary>
    public HardwareDeviceRef? KeepDevice()
    {
        if (_frame == null || _frame->hw_frames_ctx == null) return null;
        var fc = (AVHWFramesContext*)_frame->hw_frames_ctx->data;
        var r = ffmpeg.av_buffer_ref(fc->device_ref);
        return r == null ? null : new HardwareDeviceRef(r);
    }

    /// <summary>CUDA のフレームの面 (デバイスのアドレスと 1 行のバイト数)。0 が Y、1 が UV。</summary>
    public (ulong Pointer, int Pitch) CudaPlane(int i) =>
        Kind == HardwareFrameKinds.Cuda && _frame != null ? ((ulong)_frame->data[(uint)i], _frame->linesize[(uint)i]) : default;

    /// <summary>DMA-BUF として取り出したものを閉じる (書き込んだ中身を VAAPI 側に戻す)。</summary>
    public void Unmap()
    {
        if (_mapped != null) { var m = _mapped; ffmpeg.av_frame_free(&m); _mapped = null; }
    }

    /// <summary>元のフレームを引き取る (このオブジェクトは空になる)。</summary>
    internal AVFrame* Detach()
    {
        Unmap();
        var f = _frame;
        _frame = null;
        return f;
    }

    public void Dispose()
    {
        if (_mapped != null) { var m = _mapped; ffmpeg.av_frame_free(&m); _mapped = null; }
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
    }

    // libavutil/hwcontext_drm.h の構造体 (FFmpeg.AutoGen にはない)
    [StructLayout(LayoutKind.Sequential)]
    private struct DrmObject { public int Fd; public nuint Size; public ulong FormatModifier; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrmPlane { public int ObjectIndex; public nint Offset; public nint Pitch; }

    [InlineArray(4)] private struct DrmPlanes { private DrmPlane _p; }
    [InlineArray(4)] private struct DrmObjects { private DrmObject _o; }
    [InlineArray(4)] private struct DrmLayers { private DrmLayer _l; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrmLayer { public uint Format; public int NbPlanes; public DrmPlanes Planes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrmFrameDescriptor { public int NbObjects; public DrmObjects Objects; public int NbLayers; public DrmLayers Layers; }
}
