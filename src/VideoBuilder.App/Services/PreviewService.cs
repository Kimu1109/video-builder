using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Editing;
using VideoBuilder.Media;
using VideoBuilder.Rendering;

namespace VideoBuilder.App.Services;

/// <summary>
/// プレビューの描画 (別スレッド) と再生を受け持つ。
/// UI スレッドのモデルは直接触らず、変更のたびに複製 (スナップショット) を渡す。
/// </summary>
public sealed class PreviewService : IDisposable
{
    private readonly EditorSession _session;
    private readonly AppSettings _settings;
    private RenderEngine? _engine;      // 描画スレッドの中で作って捨てる (GPU コンテキストがスレッドに結び付くため)
    private volatile bool _backendDirty = true;
    private readonly AudioMixer _mixer = new();
    private AudioOutput? _audio;

    private readonly Thread _thread;
    private readonly AutoResetEvent _signal = new(false);
    private volatile bool _quit;

    private sealed record Snapshot(Project Project, string SceneId);
    private volatile Snapshot? _snapshot;

    private readonly object _requestLock = new();
    private Snapshot? _requested;
    private int _requestedFrame;

    private readonly object _frameLock = new();
    private SKBitmap? _front, _back;
    private List<(string Id, SKPoint[] Quad)> _quads = new();
    private bool _postPending;

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private long _playStartSample;
    private int _playEndFrame;

    public bool IsPlaying { get; private set; }
    public event Action? FrameReady;
    public event Action? PlayStateChanged;
    /// <summary>直近 1 フレームの描画にかかった時間 (ミリ秒)。</summary>
    public double LastRenderMs { get; private set; }
    /// <summary>1 フレーム描いた (描画のスレッドから呼ばれる)。(かかった時間 ms, 幅, 高さ)</summary>
    public event Action<double, int, int>? Rendered;
    /// <summary>再生中に音声を 1 回ぶんミックスした (音声のスレッドから呼ばれる)。(かかった時間 ms, 音声の長さ ms)</summary>
    public event Action<double, double>? AudioMixed;
    /// <summary>直近の描画の大きさ。</summary>
    public (int Width, int Height) LastRenderSize { get; private set; }
    /// <summary>
    /// プレビューが画面に表示される大きさ (物理ピクセル)。PreviewView が知らせる。
    /// 自動のときは、これより大きく描いても見えないので、この大きさで描く。
    /// </summary>
    public (int Width, int Height) DisplaySize
    {
        get { lock (_frameLock) return _displaySize; }
        set
        {
            lock (_frameLock)
            {
                if (_displaySize == value) return;
                _displaySize = value;
            }
            Request();
        }
    }
    private (int Width, int Height) _displaySize;

    /// <summary>描く大きさ。設定が自動なら、表示される大きさ (プロジェクトより大きくはしない)。</summary>
    internal (int Width, int Height) TargetSize(int projectWidth, int projectHeight)
    {
        var (w, h) = FullTargetSize(projectWidth, projectHeight);
        // 再生が間に合わないので、再生中だけ縮めている (自動のときだけ)
        int play = _playDivisor;
        if (play > 1 && _settings.PreviewDivisor < 1) return (Math.Max(2, w / play), Math.Max(2, h / play));
        return (w, h);
    }

    private (int Width, int Height) FullTargetSize(int projectWidth, int projectHeight)
    {
        int div = _settings.PreviewDivisor;
        if (div >= 1)
        {
            div = Math.Clamp(div, 1, 8);
            return (Math.Max(2, projectWidth / div), Math.Max(2, projectHeight / div));
        }
        var (dw, dh) = DisplaySize;
        if (dw <= 0 || dh <= 0) return (projectWidth, projectHeight);
        double k = Math.Min(1.0, Math.Min((double)dw / projectWidth, (double)dh / projectHeight));
        // 少しの大きさの違いで作り直さないよう、8 ピクセル単位に切り上げる
        int w = Math.Min(projectWidth, (int)Math.Ceiling(projectWidth * k / 8) * 8);
        int h = Math.Min(projectHeight, (int)Math.Round((double)w * projectHeight / projectWidth));
        return (Math.Max(2, w), Math.Max(2, h));
    }

    /// <summary>今使っている描画方式の説明 (環境設定に表示する)。</summary>
    public string BackendDescription { get; private set; } = "";

    /// <summary>
    /// GPU 上のまま (CPU へ写さずに) 変換した動画のフレームの数と、取り込めない理由 (計測・確認用。描画のスレッドの値を読むだけ)。
    /// </summary>
    public (long Frames, string? Error, string Decoders) HardwareFrameStatus =>
        _engine is { } e ? (e.Media.GpuHardwareFrames, e.Media.GpuHardwareError, e.Media.DecoderSummary) : (0, null, "");
    public bool IsGpuActive { get; private set; }
    public event Action? BackendChanged;

    /// <summary>描画方式の設定が変わったので、エンジンを作り直す。</summary>
    public void ReloadBackend()
    {
        _backendDirty = true;
        Request();
    }

    /// <summary>設定と環境から、GPU を使うかどうかを決めてエンジンを作る。描画スレッドから呼ぶ。</summary>
    // ---------------- 画面と共有するテクスチャ ----------------

    private volatile SharedPreviewTarget? _sharedRequested;   // UI スレッドが渡したもの
    private SharedPreviewTarget? _shared;                      // 描画のスレッドが使っているもの
    private IDisposable? _sharedCurrent;                        // 共有の GL コンテキストを、描画のスレッドで有効にしている間

    /// <summary>
    /// 画面と共有する GL のテクスチャ (PreviewView が作る)。渡すと、使えるときは GPU で描いた絵を読み戻さずに画面に出す。
    /// null にすると、これまでどおり読み戻して PreviewView が描く。
    /// </summary>
    public SharedPreviewTarget? SharedTarget
    {
        get => _sharedRequested;
        set
        {
            if (ReferenceEquals(_sharedRequested, value)) return;
            _sharedRequested = value;
            // 画面への受け渡しに失敗したら、読み戻して表示する方法に戻す
            if (value != null) value.Broken += ReloadBackend;
            ReloadBackend();
        }
    }

    /// <summary>
    /// 画面と共有するテクスチャを使ってよいか。画面を画像として保存するとき (--screenshot) は false にする
    /// (共有のテクスチャの絵は、画面の描画が直接合成するので、コントロールを画像に描く方法では写らない)。
    /// </summary>
    public bool AllowSharedTarget
    {
        get => _allowShared;
        set { if (_allowShared == value) return; _allowShared = value; ReloadBackend(); }
    }
    private volatile bool _allowShared = true;

    /// <summary>今、描いた絵を共有のテクスチャで画面に出しているか (PreviewView は自分で描かない)。</summary>
    public bool PresentsToShared => _presentsToShared;
    private volatile bool _presentsToShared;

    /// <summary>
    /// 共有のテクスチャを使ってよいか。画面の GPU が、描画に選んだ GPU と同じときだけ (違う GPU の間では共有できない)。
    /// onScreenGpu (環境設定の「プレビューを描く GPU: 画面の表示と同じ GPU」) なら、選んだ GPU と違っても、画面の GPU で描いて共有する。
    /// </summary>
    internal static bool SharedAllowed(SharedPreviewTarget shared, RenderBackend mode, bool onScreenGpu, out string reason)
    {
        reason = "";
        var env = Environment.GetEnvironmentVariable("VIDEO_BUILDER_SHARED_PREVIEW");
        if (env == "0") { reason = "使わない設定"; return false; }
        if (shared.IsBroken) { reason = shared.BrokenReason ?? "画面への受け渡しに失敗"; return false; }
        // Windows (Direct3D 11) は、描画の GPU コンテキストを作ってから、画面の描画と同じ GPU か確かめる (CreateEngine)
        if (shared.IsD3D) return OperatingSystem.IsWindows();
        // GL での共有は Linux でだけ確かめている
        if (!OperatingSystem.IsLinux()) { reason = "この OS ではまだ使わない"; return false; }
        return GlSharingAllowed(shared.Renderer, SafeSelectedAdapter(), mode, onScreenGpu, force: env == "1", out reason);
    }

    /// <summary>
    /// GL (Linux) で、画面の GPU (screenRenderer。画面と共有するコンテキストの GL_RENDERER) と共有して描いてよいか。
    /// selected は描画に選んだ GPU (分からなければ null)。
    /// </summary>
    internal static bool GlSharingAllowed(string screenRenderer, GpuAdapter? selected, RenderBackend mode, bool onScreenGpu, bool force, out string reason)
    {
        reason = "";
        if (force) return true;
        if (GpuContext.IsSoftwareRenderer(screenRenderer) && mode == RenderBackend.Auto) { reason = "画面の描画がソフトウェアの GPU"; return false; }
        // 違う GPU の間では共有できない。画面の表示と同じ GPU で描く設定なら、選んだ GPU と違っても画面の GPU で描く
        if (!onScreenGpu && selected is { IsSoftware: false } adapter && !SameGpu(adapter.Name, screenRenderer))
        {
            reason = $"画面の GPU ({screenRenderer}) と描画の GPU ({adapter.Name}) が違う。環境設定の「プレビューを描く GPU」で、画面の表示と同じ GPU にすると共有できる";
            return false;
        }
        return true;
    }

    private static GpuAdapter? SafeSelectedAdapter()
    {
        try { return GpuContext.SelectedAdapter(); } catch { return null; }
    }

    /// <summary>GL の GPU の名前 (GL_RENDERER) が同じ GPU を指しているか。後ろの "/PCIe/SSE2" などは比べない。</summary>
    internal static bool SameGpu(string a, string b) => GpuContext.SameGpu(a, b);

    /// <summary>共有のテクスチャに描く SKSurface を作る (描画のスレッドで)。</summary>
    private static SKSurface? CreateTextureSurface(GRContext gr, SharedPreviewTarget.Texture texture)
    {
        int format = texture.InternalFormat;
        const int GL_RGBA = 0x1908, GL_RGBA8 = 0x8058, GL_TEXTURE_2D = 0x0DE1;
        if (format == GL_RGBA || format == 0) format = GL_RGBA8;   // Skia には大きさ付きの形式で渡す
        var info = new GRGlTextureInfo(GL_TEXTURE_2D, texture.TextureId, (uint)format);
        using var backend = new GRBackendTexture(texture.Size.Width, texture.Size.Height, false, info);
        return SKSurface.Create(gr, backend, OriginOf(texture), SKColorType.Rgba8888);
    }

    /// <summary>
    /// 共有のテクスチャに描く向き。GL のテクスチャは下が先 (BottomLeft)。
    /// Direct3D 11 のテクスチャは、画面の描画も ANGLE で GL のテクスチャとして読むので、同じく BottomLeft にしている。
    /// 上下が逆に出る環境があれば、環境変数 VIDEO_BUILDER_SHARED_PREVIEW_ORIGIN=top で逆にできる (確かめる用)。
    /// </summary>
    private static GRSurfaceOrigin OriginOf(SharedPreviewTarget.Texture texture) =>
        texture.D3D != null && Environment.GetEnvironmentVariable("VIDEO_BUILDER_SHARED_PREVIEW_ORIGIN") == "top" ? GRSurfaceOrigin.TopLeft : GRSurfaceOrigin.BottomLeft;

    /// <summary>今使っている共有のテクスチャと GL コンテキストを片付ける (描画のスレッドで、エンジンを捨てたあと)。</summary>
    private void ReleaseShared(GpuContext? oldGpu, bool disposeContext)
    {
        // テクスチャは、作った GL コンテキスト (GL のときは共有のもの、Direct3D 11 のときは描画のもの) で捨てる
        if (_shared != null && oldGpu != null && (oldGpu.IsExternal || ReferenceEquals(_shared.D3DOwner, oldGpu)))
        {
            oldGpu.MakeCurrent();
            _shared.DisposeResources(t => (t.Tag as SKSurface)?.Dispose());
        }
        oldGpu?.Dispose();   // 共有のものなら、ここで描画のスレッドでの有効化も解く
        if (disposeContext && _shared != null) _shared.DisposeContext();
    }

    private void CreateEngine()
    {
        _engine?.Gpu?.MakeCurrent();
        DropPending();
        DropReadbacks();
        var oldGpu = _engine?.Gpu;
        _engine?.Dispose();
        var requested = _sharedRequested;
        ReleaseShared(oldGpu, disposeContext: !ReferenceEquals(_shared, requested));
        _shared = requested;
        _presentsToShared = false;

        GpuContext? gpu = null;
        string description = "";
        string notShared = "";
        var mode = _settings.RenderBackend;
        if (mode == RenderBackend.Cpu) description = "CPU";
        else if (!_allowShared) notShared = "画面の保存中";
        else if (_shared is { IsD3D: true } d3dShared && SharedAllowed(d3dShared, mode, false, out notShared))
        {
            // Windows: 描画の GPU コンテキスト (自分の Direct3D 11 のデバイス) で共有のテクスチャを作って描く。
            // 画面の描画と同じ GPU でなければ、テクスチャを開けないので使わない
            gpu = GpuContext.TryCreate(out var error);
            if (gpu == null) description = $"CPU (GPU を使えません: {error})";
            else if (gpu.IsSoftware && mode == RenderBackend.Auto)
            {
                description = $"CPU (GPU が見つかりません: {gpu.Renderer})";
                gpu.Dispose(); gpu = null;
            }
            else
            {
                description = $"GPU ({gpu.Renderer})";
                if (d3dShared.DeviceLuid != 0 && gpu.DeviceLuid != d3dShared.DeviceLuid)
                    notShared = "画面の描画と描画で GPU が違う (使う GPU を変えたあとは、アプリを起動し直すと共有できる)";
                else
                {
                    d3dShared.D3DOwner = gpu;
                    _presentsToShared = true;
                    description = $"GPU ({gpu.Renderer}、画面と共有)";
                }
            }
        }
        else if (_shared is { IsD3D: false } shared && SharedAllowed(shared, mode, _settings.PreviewOnScreenGpu, out notShared))
        {
            // 画面と共有する GL コンテキストで描く (描いた絵を読み戻さずに、そのまま画面に出す)
            var gl = shared.Gl!;
            gpu = GpuContext.FromExternal(name => gl.GlInterface.GetProcAddress(name),
                gl.Version.Type == Avalonia.OpenGL.GlProfileType.OpenGLES, shared.Renderer, shared.Vendor,
                () => _sharedCurrent ??= gl.MakeCurrent(), () => { _sharedCurrent?.Dispose(); _sharedCurrent = null; }, out _);
            if (gpu != null)
            {
                _presentsToShared = true;
                // EGL なら DMA-BUF (VAAPI のフレーム) も取り込める。GLX では取り込めない (設計書 22.62)
                description = $"GPU ({gpu.Renderer}、画面と共有・{(gpu.IsExternalEgl ? "EGL" : "GLX")})";
            }
        }
        if (mode != RenderBackend.Cpu && gpu == null)
        {
            gpu = GpuContext.TryCreate(out var error);
            if (gpu == null) description = $"CPU (GPU を使えません: {error})";
            else if (gpu.IsSoftware && mode == RenderBackend.Auto)
            {
                // ソフトウェア実装の OpenGL は CPU 描画より遅いので使わない
                description = $"CPU (GPU が見つかりません: {gpu.Renderer})";
                gpu.Dispose(); gpu = null;
            }
            else description = $"GPU ({gpu.Renderer})";
        }
        _engine = new RenderEngine(gpu) { Draft = true };
        IsGpuActive = gpu != null;
        // 画面との共有ができる環境なのに使わないときは、理由を添える (環境設定・パフォーマンスチェックに出る)
        if (gpu != null && !_presentsToShared && _shared != null && notShared.Length > 0) description += $" ※画面との共有なし: {notShared}";
        // ARM64 の Windows で x64 版を動かしている: GPU のドライバへの呼び出しも画素の処理もエミュレーションを通るので、ARM64 版を勧める
        if (VideoBuilder.Media.PlatformInfo.IsEmulatedOnArm64) description += " ※x64 版をエミュレーションで実行中 (ARM64 版の方が速く動きます)";
        BackendDescription = description;
        Dispatcher.UIThread.Post(() => BackendChanged?.Invoke());
    }

    public PreviewService(EditorSession session, AppSettings settings)
    {
        _session = session; _settings = settings;
        session.ProjectChanged += () => { _snapshot = null; RequestSoon(); };
        session.FrameChanged += Request;
        session.SceneChanged += () => { _snapshot = null; Request(); };
        _timer = new DispatcherTimer(PollInterval, DispatcherPriority.Render, (_, _) => Tick());
        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "Render" };
        _thread.Start();
        Request();
    }

    private Snapshot Current()
    {
        var s = _snapshot;
        if (s == null) _snapshot = s = new Snapshot(_session.SnapshotForRead(), _session.Scene.Id);
        return s;
    }

    private bool _requestPosted;

    /// <summary>
    /// プロジェクトが変わったときの描き直し。ドラッグ中などに続けて何度も変わっても、
    /// 画面の更新 1 回につき 1 度だけ複製して描く。
    /// </summary>
    private void RequestSoon()
    {
        if (_requestPosted) return;
        _requestPosted = true;
        Dispatcher.UIThread.Post(() => { _requestPosted = false; Request(); }, DispatcherPriority.Render);
    }

    /// <summary>今の状態でプレビューを描き直す。</summary>
    public void Request()
    {
        var s = Current();
        lock (_requestLock) { _requested = s; _requestedFrame = _session.CurrentFrame; }
        _signal.Set();
    }

    private void RenderLoop()
    {
        // 描画のスレッドは、省電力 (EcoQoS) で動かさない (設計書 22.79)。待っている間は電力を使わない
        using var playback = WindowsScheduling.PlaybackThread();
        while (!_quit)
        {
            _signal.WaitOne();
            while (!_quit)
            {
                Snapshot? req; int frame;
                lock (_requestLock) { req = _requested; frame = _requestedFrame; _requested = null; }
                if (req == null)
                {
                    // 次に描くものがない: GPU の処理を待っている絵を、ここで画面に出す
                    try { PresentPending(); FinishReadbacks(); } catch (Exception ex) { Debug.WriteLine(ex); }
                    break;
                }
                try
                {
                    if (_backendDirty) { _backendDirty = false; CreateEngine(); }
                    RenderOne(req, frame);
                }
                catch (Exception ex) { Debug.WriteLine(ex); }
            }
        }
        // GPU のリソースは、作ったこのスレッドで片付ける
        var gpu = _engine?.Gpu;
        gpu?.MakeCurrent();
        DropPending();
        DropReadbacks();
        _engine?.Dispose();
        ReleaseShared(gpu, disposeContext: true);
        _shared = null;
        _engine = null;
    }

    private void RenderOne(Snapshot req, int frame)
    {
        var p = req.Project;
        var scene = p.FindScene(req.SceneId) ?? p.Root;
        var (w, h) = TargetSize(p.Settings.Width, p.Settings.Height);
        var sw = Stopwatch.StartNew();
        var engine = _engine!;
        // 再生中は次のフレームを裏でデコードしておく (止まっているときは、次にどこを描くか分からないので読まない)
        engine.Lookahead = IsPlaying;
        if (_presentsToShared && _shared != null && engine.Gpu is { } g && (g.IsExternal || ReferenceEquals(_shared.D3DOwner, g)))
        {
            RenderShared(engine, g, _shared, p, scene, frame, w, h, sw);
            return;
        }
        PresentPending();
        if (engine.Gpu != null && RenderPipelined(engine, req, frame, w, h, sw)) return;
        DropReadbacks();
        RenderSync(engine, req, frame, w, h, sw);
    }

    /// <summary>描いて、GPU なら待って読み戻し、そのフレームを出す。</summary>
    private void RenderSync(RenderEngine engine, Snapshot req, int frame, int w, int h, Stopwatch sw)
    {
        var p = req.Project;
        var scene = p.FindScene(req.SceneId) ?? p.Root;
        EnsureBack(w, h);
        engine.RenderToBitmap(p, scene, frame, _back!);
        PublishBack(sw.Elapsed.TotalMilliseconds, w, h, engine.LastQuads.ToList());
    }

    private void EnsureBack(int w, int h)
    {
        if (_back != null && _back.Width == w && _back.Height == h) return;
        _back?.Dispose();
        _back = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
    }

    // ---------------- 待たない読み戻し (画面と共有しない GPU 描画。設計書 22.82) ----------------
    //
    // 以前は毎フレーム、GPU が描き終えるまで止まってから読み戻していた (SKSurface.ReadPixels)。
    // 今は描いたら読み戻しの命令だけを出し (RenderEngine.BeginRenderToBitmap)、受け取って出すのは、
    // 次のフレームを組み立てて GPU に渡したあとか、次に描くものがなくなったとき (FinishReadbacks)。
    // 描くのが間に合っているとき (次の要求がまだ来ていない) は、すぐに受け取るので、表示が遅れることはない。
    // 間に合っていないときだけ、GPU がフレーム N を描いて読み戻す間に、CPU がフレーム N+1 を組み立てる。
    // 環境変数 VIDEO_BUILDER_PREVIEW_ASYNC_READBACK=0 で、以前どおり毎フレーム待つ。

    /// <summary>読み戻しを始めて、まだ出していないフレーム。</summary>
    private sealed record PendingReadback(Snapshot Request, int Frame, double SubmitMs, int Width, int Height, List<(string Id, SKPoint[] Quad)> Quads);
    private readonly Queue<PendingReadback> _readbacks = new();

    /// <summary>待たない読み戻しで出したフレームの数 (テスト用)。</summary>
    internal long PipelinedFrames { get; private set; }

    /// <summary>描いて読み戻しを始める。できなければ false (何も描いていない)。</summary>
    private bool RenderPipelined(RenderEngine engine, Snapshot req, int frame, int w, int h, Stopwatch sw)
    {
        var p = req.Project;
        var scene = p.FindScene(req.SceneId) ?? p.Root;
        // 大きさが変わった (再生中の解像度・プレビューの大きさ): 前の大きさのフレームは出さずに捨てる
        if (_readbacks.Count > 0 && (_readbacks.Peek().Width != w || _readbacks.Peek().Height != h)) DropReadbacks();
        while (_readbacks.Count >= RenderEngine.MaxPendingReadbacks) FinishReadback();
        if (!engine.BeginRenderToBitmap(p, scene, frame, w, h)) return false;
        _readbacks.Enqueue(new PendingReadback(req, frame, sw.Elapsed.TotalMilliseconds, w, h, engine.LastQuads.ToList()));
        // 前のフレームは、このフレームを組み立てている間に GPU で描き終えているはず。受け取って出す
        while (_readbacks.Count > 1) FinishReadback();
        return true;
    }

    /// <summary>いちばん古い読み戻しを受け取って出す。読み戻せなければ、いちばん新しいフレームを待って読み戻す方法で描き直す。</summary>
    private void FinishReadback()
    {
        if (!_readbacks.TryDequeue(out var r)) return;
        var engine = _engine;
        if (engine == null) { _readbacks.Clear(); return; }
        EnsureBack(r.Width, r.Height);
        var clock = Stopwatch.StartNew();
        if (engine.EndRenderToBitmap(_back!))
        {
            PipelinedFrames++;
            PublishBack(r.SubmitMs + clock.Elapsed.TotalMilliseconds, r.Width, r.Height, r.Quads);
            return;
        }
        // 読み戻せなかった (エンジンは残りを捨てて、これからは待って読み戻す): いちばん新しいフレームを描き直す
        var latest = _readbacks.Count > 0 ? _readbacks.Last() : r;
        _readbacks.Clear();
        RenderSync(engine, latest.Request, latest.Frame, latest.Width, latest.Height, Stopwatch.StartNew());
    }

    /// <summary>読み戻しの途中のフレームを、すべて受け取って出す (次に描くものがないとき)。</summary>
    private void FinishReadbacks()
    {
        while (_readbacks.Count > 0) FinishReadback();
    }

    /// <summary>読み戻しの途中のフレームを、出さずに捨てる (描画のスレッドで)。</summary>
    private void DropReadbacks()
    {
        if (_readbacks.Count == 0) return;
        _readbacks.Clear();
        try
        {
            _engine?.Gpu?.MakeCurrent();
            _engine?.DropPendingReadbacks();
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    /// <summary>_back に入れたフレームを表に出して、画面に知らせる。</summary>
    private void PublishBack(double ms, int w, int h, List<(string Id, SKPoint[] Quad)> quads)
    {
        LastRenderMs = ms;
        LastRenderSize = (w, h);
        AdaptPlayback(LastRenderMs);
        Rendered?.Invoke(LastRenderMs, w, h);
        bool post;
        lock (_frameLock)
        {
            (_front, _back) = (_back, _front);
            _frontVersion++;
            _quads = quads;
            post = !_postPending;
            _postPending = true;
        }
        if (post) Dispatcher.UIThread.Post(() =>
        {
            lock (_frameLock) _postPending = false;
            FrameReady?.Invoke();
        }, DispatcherPriority.Render);
    }

    /// <summary>
    /// 共有のテクスチャに描いて、画面に出す。テクスチャが空かなければ、このフレームは飛ばす。
    /// <para>
    /// GL (Linux) では、描いたあと GPU の処理が終わるのを待たない。Skia の命令を GPU に渡してフェンスを置き、
    /// 画面に出すのは、次のフレームの描画を組み立て終えて GPU に渡す直前か、次に描くものがなくなったとき (<see cref="PresentPending"/>)。
    /// GPU がフレーム N を描いている間に、CPU はフレーム N+1 を組み立てられる (以前は毎フレーム、GPU が描き終えるまで止まっていた)。
    /// 画面の描画 (別のコンテキスト) が読む前に、フェンスで GPU の処理が終わったことを確かめるのは同じ。
    /// 環境変数 VIDEO_BUILDER_SHARED_PREVIEW_FENCE=0 で、以前どおり毎フレーム待つ。
    /// </para>
    /// </summary>
    private void RenderShared(RenderEngine engine, GpuContext g, SharedPreviewTarget shared, Project p, Scene scene, int frame, int w, int h, Stopwatch sw)
    {
        g.MakeCurrent();
        var texture = shared.Acquire(new Avalonia.PixelSize(w, h), t => (t.Tag as SKSurface)?.Dispose());
        if (texture == null)
        {
            // 共有のテクスチャを作れない (Direct3D 11): これまでどおり読み戻す方法に戻す。そうでなければ、画面に出すのが追いつかない
            if (shared.CreateError != null) { DropPending(); FallBackFromShared(); }
            return;
        }
        var surface = texture.Tag as SKSurface;
        if (surface == null) texture.Tag = surface = CreateTextureSurface(g.Context, texture);
        if (surface == null)
        {
            // 共有のテクスチャに描けない: これまでどおり読み戻す方法に戻す
            shared.Release(texture);
            DropPending();
            FallBackFromShared();
            return;
        }
        engine.RenderToGpuSurface(p, scene, frame, surface);
        double recordMs = sw.Elapsed.TotalMilliseconds;
        var quads = engine.LastQuads.ToList();
        // 前のフレームは、ここまで (このフレームの組み立て) の間に GPU で描き終えているはず。画面に出す
        PresentPending();
        // GL (Linux) も Direct3D 11 の共有テクスチャ (Windows。ANGLE の OpenGL ES 3 にも glFenceSync がある) も、
        // フェンスを置いて待たずに次のフレームを組み立てる。Direct3D 11 の鍵 (keyed mutex) は、フェンスを待ってから画面の描画に渡す
        if (UsesFences)
        {
            var waitClock = Stopwatch.StartNew();
            g.Context.Flush(true, false);   // GPU に渡す (待たない)
            var fence = g.InsertFence();
            if (fence != IntPtr.Zero)
            {
                _pending = new PendingFrame(texture, fence, recordMs + waitClock.Elapsed.TotalMilliseconds, w, h, quads);
                return;
            }
        }
        // 画面の描画 (別のコンテキスト) が読む前に、GPU での描画を終わらせる
        g.Context.Flush(true, true);
        shared.Present(texture);
        AfterSharedPresent(sw.Elapsed.TotalMilliseconds, w, h, quads);
    }

    /// <summary>GPU の処理を待たずに描き終えた (まだ画面に出していない) フレーム。</summary>
    private sealed record PendingFrame(SharedPreviewTarget.Texture Texture, IntPtr Fence, double SubmitMs, int Width, int Height, List<(string Id, SKPoint[] Quad)> Quads);
    private PendingFrame? _pending;

    /// <summary>フェンスを使って、GPU の処理を待たずに次のフレームを組み立てるか (GL・Direct3D 11 の共有テクスチャのどちらも)。</summary>
    private static readonly bool UsesFences = Environment.GetEnvironmentVariable("VIDEO_BUILDER_SHARED_PREVIEW_FENCE") != "0";

    /// <summary>フェンスを待つ上限 (ナノ秒)。GPU が止まったときに、描画のスレッドがいつまでも待たないように。</summary>
    private const ulong FenceTimeoutNs = 1_000_000_000;

    /// <summary>
    /// 待っているフレームがあれば、GPU が描き終えるのを待って画面に出す (描画のスレッドで)。
    /// 描画の時間 (<see cref="LastRenderMs"/>) は、組み立てと GPU に渡す時間に、ここで待った時間を足したもの。
    /// </summary>
    private void PresentPending()
    {
        var pending = _pending;
        if (pending == null) return;
        _pending = null;
        var shared = _shared;
        var g = _engine?.Gpu;
        if (shared == null || g == null)
        {
            shared?.Release(pending.Texture);
            return;
        }
        g.MakeCurrent();
        var clock = Stopwatch.StartNew();
        bool done = g.WaitFence(pending.Fence, FenceTimeoutNs);
        g.DeleteFence(pending.Fence);
        // 待てなかった (時間切れ・失敗): 以前どおり、GPU の処理が全部終わるまで待ってから出す
        if (!done) g.Context.Flush(true, true);
        shared.Present(pending.Texture);
        AfterSharedPresent(pending.SubmitMs + clock.Elapsed.TotalMilliseconds, pending.Width, pending.Height, pending.Quads);
    }

    /// <summary>待っているフレームを、画面に出さずに捨てる (描き方を変えるとき・終わるとき。描画のスレッドで)。</summary>
    private void DropPending()
    {
        var pending = _pending;
        if (pending == null) return;
        _pending = null;
        try
        {
            if (_engine?.Gpu is { } g)
            {
                g.MakeCurrent();
                g.DeleteFence(pending.Fence);
            }
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
        _shared?.Release(pending.Texture);
    }

    /// <summary>共有のテクスチャで 1 フレーム出したあとの知らせ (描画の時間と、選択の枠の位置)。</summary>
    private void AfterSharedPresent(double ms, int w, int h, List<(string Id, SKPoint[] Quad)> quads)
    {
        LastRenderMs = ms;
        LastRenderSize = (w, h);
        AdaptPlayback(LastRenderMs);
        Rendered?.Invoke(LastRenderMs, w, h);
        bool post;
        lock (_frameLock)
        {
            _quads = quads;
            post = !_postPending;
            _postPending = true;
        }
        if (post) Dispatcher.UIThread.Post(() =>
        {
            lock (_frameLock) _postPending = false;
            FrameReady?.Invoke();
        }, DispatcherPriority.Render);
    }

    /// <summary>共有のテクスチャを使うのをやめて、読み戻して表示する方法に戻す (描画のスレッドで)。</summary>
    private void FallBackFromShared()
    {
        _presentsToShared = false;
        _sharedRequested = null;
        _backendDirty = true;
        Request();
    }

    /// <summary>描いたフレームがあるか。</summary>
    public bool HasFrame { get { lock (_frameLock) return _front != null; } }

    /// <summary>
    /// 最新のフレームを canvas の dest に描く (画面の描画のスレッドから呼ばれる)。フレームを複製せずにそのまま描く。
    /// GPU の画面なら、描き終える前にフレームが書き換わらないよう、ここで GPU へ送り終えてから戻る。
    /// </summary>
    public bool DrawFrame(SKCanvas canvas, SKRect dest, SKFilterQuality quality, GRContext? gpu)
    {
        if (gpu != null && !NoTextureCache && UploadedFrame(gpu, quality >= SKFilterQuality.Medium) is { } texture)
        {
            using var texturePaint = new SKPaint { FilterQuality = quality };
            canvas.DrawImage(texture, dest, texturePaint);
            return true;
        }
        lock (_frameLock)
        {
            if (_front == null) return false;
            using var pixmap = _front.PeekPixels();
            using var image = pixmap == null ? null : SKImage.FromPixels(pixmap);
            if (image == null) return false;
            using var paint = new SKPaint { FilterQuality = quality };
            canvas.DrawImage(image, dest, paint);
            gpu?.Flush();
            return true;
        }
    }

    // ---------------- 画面の GPU へ送ったフレーム ----------------
    //
    // CPU で描いた (または読み戻した) フレームを、画面の GPU のテクスチャにして持っておく。以前は画面を描き直すたびに
    // (選択の枠を動かす・マウスを乗せるなど、フレームが変わっていなくても) フレームの画像を作り直していたので、
    // 毎回 GPU へ送り直し (1080p で 8MB)、縮小表示のミップマップも作り直していた。今はフレームが変わったときだけ送る。
    // 送るのは画面の描画のスレッドで、フレームの置き場を押さえている間だけ (送り終えたら、置き場を描画のスレッドに返す)。
    // 環境変数 VIDEO_BUILDER_PREVIEW_TEXTURE_CACHE=0 で、以前どおり毎回送る。

    private static readonly bool NoTextureCache = Environment.GetEnvironmentVariable("VIDEO_BUILDER_PREVIEW_TEXTURE_CACHE") == "0";
    private long _frontVersion;
    private SKImage? _uploaded;
    private long _uploadedVersion = -1;
    private GRContext? _uploadedContext;
    private bool _uploadedMipmaps;

    /// <summary>フレームを画面の GPU へ送った回数 (テスト用)。</summary>
    internal long FrameUploads { get; private set; }

    /// <summary>今のフレームのテクスチャ。フレームが変わっていれば送り直す。作れなければ null (画像のまま描く)。画面の描画のスレッドで呼ぶ。</summary>
    internal SKImage? UploadedFrame(GRContext gpu, bool mipmaps)
    {
        lock (_frameLock)
        {
            if (_front == null) return null;
            if (_uploaded != null && _uploadedVersion == _frontVersion && ReferenceEquals(_uploadedContext, gpu) && (_uploadedMipmaps || !mipmaps))
                return _uploaded;
            using var pixmap = _front.PeekPixels();
            using var raster = pixmap == null ? null : SKImage.FromPixels(pixmap);
            var texture = raster?.ToTextureImage(gpu, mipmaps);
            if (texture == null) return null;
            // 送る命令を GPU に渡してから置き場を返す (このあと描画のスレッドが置き場を書き換えても、送った中身は変わらない)
            gpu.Flush();
            if (ReferenceEquals(_uploadedContext, gpu)) _uploaded?.Dispose();
            _uploaded = texture;
            _uploadedVersion = _frontVersion;
            _uploadedContext = gpu;
            _uploadedMipmaps = mipmaps;
            FrameUploads++;
            return texture;
        }
    }

    /// <summary>最新のフレームを受け取る。action の中でだけピクセルに触れる。</summary>
    public void WithFrame(Action<SKBitmap> action)
    {
        lock (_frameLock)
        {
            if (_front != null) action(_front);
        }
    }

    public List<(string Id, SKPoint[] Quad)> Quads
    {
        get { lock (_frameLock) return _quads; }
    }

    // ---------------- 再生 ----------------

    public void TogglePlay()
    {
        if (IsPlaying) Stop(); else Play();
    }

    public void Play()
    {
        if (IsPlaying) return;
        var project = _session.Project;
        _playEndFrame = _session.SceneLength;
        if (_session.CurrentFrame >= _playEndFrame - 1) _session.CurrentFrame = 0;
        _playStartSample = project.FrameToSample(_session.CurrentFrame);

        int rate = project.Settings.SampleRate;
        if (_audio == null || _audioRate != rate)
        {
            _audio?.Dispose();
            _audio = new AudioOutput(rate);
            _audioRate = rate;
        }
        if (_audio.IsAvailable)
        {
            _audio.Start(_playStartSample, (pos, buffer) =>
            {
                var s = _snapshot;
                if (s == null) { Array.Clear(buffer); return; }
                long t0 = Stopwatch.GetTimestamp();
                _mixer.Mix(s.Project, s.Project.FindScene(s.SceneId) ?? s.Project.Root, pos, buffer);
                AudioMixed?.Invoke(Stopwatch.GetElapsedTime(t0).TotalMilliseconds, buffer.Length / 2 * 1000.0 / rate);
            });
        }
        Current();
        _clock.Restart();
        _frameBudgetMs = 1000.0 * project.Settings.Fps.Den / Math.Max(1, project.Settings.Fps.Num);
        _slowFrames = 0; _fastFrames = 0;
        IsPlaying = true;
        // Windows: 再生中だけタイマーの精度を 1ms にする (音声のバッファを積む間隔・再生の時計が 15.6ms 刻みにならないように。設計書 22.65)
        _fineTimer ??= WindowsScheduling.FineTimer();
        // 再生中は、このプロセスを省電力 (EcoQoS。低いクロック・遅いコア) で動かさない。ほかのウィンドウを使っている間も、
        // 描画・デコード (FFmpeg が作るスレッドも)・音声が遅くならないように (設計書 22.79。書き出しと同じ)
        _noThrottling ??= WindowsScheduling.NoPowerThrottling();
        StartClock();
        PlayStateChanged?.Invoke();
    }

    private int _audioRate;

    // ---------------- 再生中の解像度の自動調整 ----------------
    //
    // プレビュー品質が自動のとき、再生中に描画がフレームの間隔に間に合わなければ、再生中だけ縦横 1/2 (さらに 1/4) で描く。
    // 間に合わないまま描くと、描けたフレームだけが飛び飛びに出る (コマ落ち) ため。止めたら元の大きさで描き直す。
    // 環境設定の「再生が間に合わないときは、再生中だけ解像度を下げる」と、環境変数 VIDEO_BUILDER_ADAPTIVE_PLAYBACK=0 で切れる。

    internal const int MaxPlaybackDivisor = 4;
    /// <summary>続けてこの回数だけ間に合わなければ縮める。</summary>
    internal const int SlowFramesToShrink = 3;
    /// <summary>続けてこの回数だけ、間隔の Restore 倍以内で描ければ戻す (縦横 2 倍で、描く画素は 4 倍になる)。</summary>
    internal const int FastFramesToRestore = 30;
    internal const double Restore = 0.2;
    private static readonly bool NoAdaptivePlayback = Environment.GetEnvironmentVariable("VIDEO_BUILDER_ADAPTIVE_PLAYBACK") == "0";
    private volatile int _playDivisor = 1;
    private double _frameBudgetMs = 1000.0 / 30;
    private int _slowFrames, _fastFrames;

    /// <summary>再生中だけ縮めている分母 (1 なら縮めていない)。</summary>
    public int PlaybackDivisor => _playDivisor;

    /// <summary>1 フレーム描くたびに (描画のスレッドで)、再生中なら解像度を見直す。</summary>
    private void AdaptPlayback(double ms)
    {
        if (!IsPlaying || NoAdaptivePlayback || !_settings.AdaptivePlaybackResolution || _settings.PreviewDivisor >= 1) return;
        int next = NextPlaybackDivisor(_playDivisor, ms, _frameBudgetMs, ref _slowFrames, ref _fastFrames);
        if (next != _playDivisor && IsPlaying) _playDivisor = next;
    }

    /// <summary>
    /// 描くのにかかった時間 ms と、フレームの間隔 budget から、次に使う分母を決める。
    /// 続けて SlowFramesToShrink 回間に合わなければ縦横 1/2 に、続けて FastFramesToRestore 回、間隔の Restore 倍以内で描ければ 2 倍に戻す。
    /// </summary>
    internal static int NextPlaybackDivisor(int divisor, double ms, double budget, ref int slow, ref int fast)
    {
        if (ms > budget)
        {
            fast = 0;
            if (++slow >= SlowFramesToShrink && divisor < MaxPlaybackDivisor) { slow = 0; return divisor * 2; }
            return divisor;
        }
        slow = 0;
        if (divisor > 1 && ms < budget * Restore)
        {
            if (++fast >= FastFramesToRestore) { fast = 0; return divisor / 2; }
        }
        else fast = 0;
        return divisor;
    }

    // ---------------- 再生の時計 ----------------
    //
    // 再生中に今のフレームを進めるきっかけ。以前は 8ms ごとのタイマー (1 秒に 125 回 UI スレッドを起こす) だけで、
    // 画面の更新の間隔とずれるため、フレームの間隔が不揃いになることがあった。
    // 今は画面の更新 (TopLevel.RequestAnimationFrame) ごとに進める。画面が更新されないとき (最小化など) にも
    // 末尾で止まれるよう、タイマーも 100ms ごとに残す。画面がない (テストなど) ときは、以前どおり 8ms ごと。
    // 環境変数 VIDEO_BUILDER_PLAYBACK_TIMER=1 で、以前どおりタイマーだけで進める。

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromMilliseconds(100);
    private static readonly bool TimerOnly = Environment.GetEnvironmentVariable("VIDEO_BUILDER_PLAYBACK_TIMER") == "1";
    private TopLevel? _frameClock;
    private TopLevel? _frameRequestedOn;

    /// <summary>画面の更新ごとに再生を進めるための、プレビューを表示しているウィンドウ (UI スレッドで設定する)。</summary>
    public TopLevel? FrameClock
    {
        get => _frameClock;
        set
        {
            if (ReferenceEquals(_frameClock, value)) return;
            _frameClock = value;
            if (IsPlaying) StartClock();
        }
    }

    /// <summary>画面の更新ごとに進めた回数 (テスト用)。</summary>
    internal long AnimationFrameTicks { get; private set; }

    private bool UsesAnimationFrames => !TimerOnly && _frameClock != null;

    private void StartClock()
    {
        _timer.Interval = UsesAnimationFrames ? FallbackInterval : PollInterval;
        _timer.Start();
        RequestAnimationTick();
    }

    private void RequestAnimationTick()
    {
        var clock = _frameClock;
        if (!IsPlaying || TimerOnly || clock == null || ReferenceEquals(_frameRequestedOn, clock)) return;
        _frameRequestedOn = clock;
        clock.RequestAnimationFrame(_ =>
        {
            if (!ReferenceEquals(_frameRequestedOn, clock)) return;   // 別のウィンドウに移った: そちらで頼み直している
            _frameRequestedOn = null;
            if (!IsPlaying) return;
            AnimationFrameTicks++;
            Tick();
            RequestAnimationTick();
        });
    }

    public void Stop()
    {
        if (!IsPlaying) return;
        IsPlaying = false;
        _timer.Stop();
        _frameRequestedOn = null;
        // 再生中だけ縮めていたなら、止めたフレームを元の大きさで描き直す
        if (_playDivisor > 1) { _playDivisor = 1; Request(); }
        _audio?.Stop();
        _fineTimer?.Dispose();
        _fineTimer = null;
        _noThrottling?.Dispose();
        _noThrottling = null;
        PlayStateChanged?.Invoke();
    }

    private IDisposable? _fineTimer, _noThrottling;

    private void Tick()
    {
        if (!IsPlaying) return;
        var project = _session.Project;
        int rate = project.Settings.SampleRate;
        // 音声が出せるときは音声の再生位置を時計にする (映像を音に合わせる)
        long sample = _audio is { IsAvailable: true }
            ? _audio.Position
            : _playStartSample + (long)(_clock.Elapsed.TotalSeconds * rate);
        var fps = project.Settings.Fps;
        int frame = (int)(sample * fps.Num / ((long)rate * fps.Den));
        if (frame >= _playEndFrame)
        {
            _session.CurrentFrame = Math.Max(0, _playEndFrame - 1);
            Stop();
            return;
        }
        _session.CurrentFrame = frame;
    }

    public void Dispose()
    {
        Stop();
        _quit = true;
        _signal.Set();
        _thread.Join(2000);
        _audio?.Dispose();
        _mixer.Dispose();
        _front?.Dispose(); _back?.Dispose();
    }
}
