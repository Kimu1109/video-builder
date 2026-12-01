using FFmpeg.AutoGen;

namespace VideoBuilder.Media;

/// <summary>
/// Windows: 描画 (ANGLE) の Direct3D 11 のデバイスを、そのまま D3D11VA のデコーダのデバイスにしたもの (設計書 22.74)。
/// <para>
/// これまでは、デコーダは共有のデバイス (<see cref="HardwareDecoding"/>) で開き、デコードしたフレームを描画のデバイスと共有するテクスチャへ
/// 毎回写して、鍵 (keyed mutex) で受け渡していた。同じデバイスでデコードすれば、デコーダの置き場をそのまま描画に取り込める
/// (写す手間と、デバイスをまたぐ待ち合わせがなくなる。CPU と GPU がメモリを共有する Snapdragon の Adreno などで特に効く)。
/// </para>
/// <para>
/// 置き場は、シェーダから読めるように D3D11_BIND_SHADER_RESOURCE を付けて作る (AVD3D11VADeviceContext.BindFlags。
/// このデバイスから作るフレームの置き場すべてに付く)。デバイスの即時のコンテキストは、デコーダのスレッドと描画のスレッド (ANGLE) の両方が使うので、
/// 作る側 (GpuContext) で複数のスレッドから使えるようにしておく (ID3D10Multithread)。
/// </para>
/// 手放しても、開いたデコーダは自分の参照を持っているので影響しない (Direct3D 11 のデバイスも、最後の参照がなくなるまで残る)。
/// </summary>
public sealed unsafe class D3D11DecoderDevice : IDisposable
{
    private readonly object _gate = new();
    private AVBufferRef* _ref;

    /// <summary>元の Direct3D 11 のデバイス (ID3D11Device)。</summary>
    public IntPtr Device { get; }

    private D3D11DecoderDevice(AVBufferRef* r, IntPtr device) { _ref = r; Device = device; }

    /// <summary>
    /// device (ID3D11Device。参照はここで 1 つ増やし、FFmpeg が手放すときに減らす) で D3D11VA のデバイスを作る。
    /// bindFlags はフレームの置き場に足すもの (D3D11_BIND_SHADER_RESOURCE など)。作れなければ null (error に理由)。
    /// </summary>
    public static D3D11DecoderDevice? Create(IntPtr device, uint bindFlags, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows()) { error = "Windows でだけ使う"; return null; }
        if (device == IntPtr.Zero) { error = "Direct3D 11 のデバイスがありません"; return null; }
        if (!FFmpegLoader.EnsureLoaded()) { error = FFmpegLoader.Error; return null; }
        var r = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
        if (r == null) { error = "D3D11VA のデバイスを作れません"; return null; }
        var hw = (HardwareFrame.AVD3D11VADeviceContextLayout*)((AVHWDeviceContext*)r->data)->hwctx;
        // FFmpeg は手放すとき (device_uninit) にデバイスを Release するので、ここで AddRef しておく。
        // 初期化に失敗しても av_buffer_unref で device_uninit が呼ばれるので、数は合う
        AddRef(device);
        hw->Device = device;
        hw->BindFlags = bindFlags;
        // 排他 (lock) は FFmpeg の既定 (ミューテックス)。即時のコンテキスト・動画のデバイス (ID3D11VideoDevice) も FFmpeg が取る
        // (デバイスが D3D11_CREATE_DEVICE_VIDEO_SUPPORT なしで作られていると、動画のデバイスを取れずに失敗する)
        int ret = ffmpeg.av_hwdevice_ctx_init(r);
        if (ret < 0)
        {
            ffmpeg.av_buffer_unref(&r);
            error = "描画のデバイスで D3D11VA を使えません: " + FFmpegLoader.ErrorText(ret);
            return null;
        }
        return new D3D11DecoderDevice(r, device);
    }

    /// <summary>デバイスへの参照を 1 つ増やして返す (デコーダに渡す。呼び出し側か FFmpeg が手放す)。手放した後なら null。</summary>
    internal AVBufferRef* NewRef()
    {
        lock (_gate) return _ref == null ? null : ffmpeg.av_buffer_ref(_ref);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            var r = _ref;
            _ref = null;
            if (r != null) ffmpeg.av_buffer_unref(&r);
        }
    }

    private static void AddRef(IntPtr unknown) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)unknown)[1])(unknown);
}
