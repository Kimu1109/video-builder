using FFmpeg.AutoGen;

namespace VideoBuilder.Media;

/// <summary>YUV のフレームの面の並び。</summary>
public enum YuvLayout
{
    /// <summary>Y と U と V が別々の面 (YUV420P・YUV422P・YUV444P)。</summary>
    Planar,
    /// <summary>Y の面と、U と V が交互に並んだ面 (NV12)。</summary>
    Nv12,
}

/// <summary>
/// デコードしたままの YUV (8 ビット) のフレーム。GPU 描画で、BGRA に変換せずに GPU へ送って、GPU で色を変換するのに使う。
/// 色の変換は、BGRA に変換するとき (sws の既定) と同じく BT.601。FullRange は J 形式 (yuvj420p など) のとき。
/// </summary>
public readonly record struct YuvPlanes(
    int Width, int Height, YuvLayout Layout, int ChromaShiftX, int ChromaShiftY, bool FullRange,
    IntPtr Y, int YStride, IntPtr U, int UStride, IntPtr V, int VStride)
{
    public int ChromaWidth => (Width + (1 << ChromaShiftX) - 1) >> ChromaShiftX;
    public int ChromaHeight => (Height + (1 << ChromaShiftY) - 1) >> ChromaShiftY;
}

/// <summary>動画ファイルから、指定した時刻のフレームを BGRA で取り出す。スレッドセーフではない。</summary>
public sealed unsafe class VideoReader : IDisposable
{
    private AVFormatContext* _fmt;
    private AVCodecContext* _dec;
    private SwsContext* _sws;
    private AVFrame* _frame;
    private AVFrame* _swFrame;      // GPU からメモリへ写したフレーム (ハードウェアデコードのときだけ使う)
    private AVPacket* _pkt;
    private AVCodec* _codec;
    private AVPixelFormat _hwFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    private bool _hardware;
    private int _convertedCount;
    private bool _fellBack;
    private readonly int _stream;
    private readonly AVRational _tb;
    private readonly long _startPts;
    private readonly long _defaultDur;

    private long _curPts = long.MinValue;
    private long _curDur;
    private bool _hasFrame;
    private bool _converted;
    private bool _draining;
    private bool _eof;
    /// <summary>シークできない形式 (アニメーション WebP) なので、前へ戻るときは開き直す。</summary>
    private bool _reopenToSeek;
    // キーフレームだけをデコードした (GetFrameNear) あとは、参照するフレームが欠けているので、次は必ずシークし直す
    private bool _skippedFrames;
    private readonly bool _allowHardware = true;
    // Windows: D3D11VA を開くときに使う描画のデバイス (設計書 22.74。null なら共有のデバイス)
    private readonly D3D11DecoderDevice? _d3d11Device;
    // 変換済みフレーム (BGRA) の置き場を最大 3 つ持ち、変換のたびに、押さえられていない・今のものでない置き場を使う
    // (いちばん前に使ったもの)。直前に返したフレームは、もう 1 回変換するまで書き換わらない (先読みしている間も前のフレームを描ける)。
    // 3 つ目は、2 つが押さえられているとき (2 フレーム先まで先読みするとき。設計書 22.61) だけ確保する。
    // アンマネージドなので GC で動かない。大きさは元の動画の大きさで確保し、縮めて変換するときもそのまま使う
    /// <summary>置き場の数の上限 (同時に押さえられるのは、これより 1 つ少ない数まで)。</summary>
    public const int Slots = 3;
    private readonly byte*[] _native = new byte*[Slots];
    private readonly long[] _slotWritten = new long[Slots];
    private long _writes;
    private int _nativeCapacity;
    private int _nativeIndex;
    private bool _nativeValid;
    private int _divisor = 1;
    // 書き換えない置き場 (PinCurrentFrame・PinFrame) のビット。先読みのスレッドと描画のスレッドから触るので Interlocked で
    private int _pinnedMask;
    private byte[] _managed = Array.Empty<byte>();
    // PreferYuv のとき: 置き場ごとに、BGRA に変換するかわりに持っている YUV のフレーム (_slotYuv が true の置き場だけ)
    private readonly AVFrame*[] _yuv = new AVFrame*[Slots];
    private readonly bool[] _slotYuv = new bool[Slots];
    private SwsContext* _swsYuv;      // YUV のまま縮める
    private SwsContext* _swsLate;     // 持っている YUV を、あとから BGRA にする (先読みと同時に使うので _sws とは別)
    // AcceptHardwareFrames のとき: 置き場ごとに、メモリへ写さずに持っている GPU 上のフレーム (null ならなし)
    private readonly AVFrame*[] _hw = new AVFrame*[Slots];
    private SwsContext* _swsMaterialize;   // GPU 上のフレームをあとからメモリへ写して縮める (描画のスレッドで使うので _swsYuv とは別)
    // NV12 (GPU から写したフレーム) を BGRA にする前に、yuv420p に並べ直す置き場 (PlanarForBgra)。_sws 用と _swsLate 用
    private SwsContext* _repack, _repackLate;
    /// <summary>最後に BGRA へ変換したフレームの形式 (並べ直す前。原因を調べるため)。</summary>
    internal string? LastBgraSourceFormat { get; private set; }
    private AVFrame* _planar, _planarLate;

    public string Path { get; }
    public int Width { get; }
    public int Height { get; }
    public double FrameRate { get; }
    public double Duration { get; }
    /// <summary>デコードに使っているもの ("VAAPI" や "ソフトウェア")。</summary>
    public string DecoderName { get; private set; } = "ソフトウェア";

    /// <summary>
    /// 透明な部分がある (アニメーション WebP・GIF)。このときフレームは、アルファを掛けた BGRA (Skia の Premul) になる。
    /// ほかの動画は不透明として扱う (アルファがあっても使わない)。
    /// </summary>
    public bool HasAlpha { get; private set; }
    /// <summary>ハードウェアでデコードしているか。途中で失敗してソフトウェアに戻ったら false になる。</summary>
    public bool IsHardware => _hardware;
    /// <summary>ハードウェアデコードを使わなかった (または途中でやめた) 理由。</summary>
    public string? HardwareError { get; private set; }

    /// <summary>
    /// 取り出すフレームを縦横 1/n に縮める (1 = 元の大きさ)。プレビューで、表示より大きくデコードしないために使う。
    /// 変えると、今のフレームも次に取り出すときに新しい大きさで変換し直す。
    /// </summary>
    public int OutputDivisor
    {
        get => _divisor;
        set
        {
            value = Math.Clamp(value, 1, 16);
            if (value == _divisor) return;
            _divisor = value;
            // デコーダにフレームが残っていれば、新しい大きさで変換し直す (末尾を過ぎた後は残っていないので、前の大きさのまま)
            if (_hasFrame && !_eof) _converted = false;
        }
    }

    /// <summary>
    /// 対応する形式 (8 ビットの YUV420P・YUV422P・YUV444P・NV12。透明な部分のある動画は除く) なら、
    /// BGRA に変換せず、デコードしたままの YUV を持つ。GPU 描画で、GPU で色を変換するときに使う。
    /// このとき GetFramePointer が返すポインタは目印で、中身は BGRA ではない。TryGetYuv で面を受け取るか、EnsureBgra で BGRA にすること。
    /// </summary>
    public bool PreferYuv { get; set; }

    /// <summary>
    /// PreferYuv のとき、ハードウェアデコードしたフレームのうち、この種類のもの (8 ビットの NV12) は、メモリへ写さずに GPU 上のまま持つ
    /// (設計書 22.58)。TryTakeHardwareFrame で受け取る。受け取らずに TryGetYuv・EnsureBgra を呼べば、そこでメモリへ写す。
    /// </summary>
    public HardwareFrameKinds AcceptHardwareFrames { get; set; }

    /// <summary>メモリへ写さずに GPU 上のまま持ったフレームの数 (計測・テスト用)。</summary>
    public long HardwareFramesKept { get; private set; }

    /// <summary>OutputDivisor を n にしたときの、取り出すフレームの大きさ。</summary>
    public (int Width, int Height) OutputSizeFor(int divisor)
    {
        divisor = Math.Clamp(divisor, 1, 16);
        return (Math.Max(1, (Width + divisor - 1) / divisor), Math.Max(1, (Height + divisor - 1) / divisor));
    }

    /// <summary>
    /// 今のフレームの置き場を、UnpinFrame するまで書き換えないようにする。
    /// 返したフレームを別のスレッドで使っている間に、このデコーダで先を読ませるときに使う。
    /// </summary>
    public void PinCurrentFrame()
    {
        if (_nativeValid) Interlocked.Or(ref _pinnedMask, 1 << _nativeIndex);
    }

    /// <summary>確保した置き場の数 (計測・テスト用)。</summary>
    internal int AllocatedSlots
    {
        get { int n = 0; for (int i = 0; i < Slots; i++) if (_native[i] != null) n++; return n; }
    }

    /// <summary>最後に取り出したフレームの置き場 (GetFramePointer が最後に返したもの)。なければ IntPtr.Zero。</summary>
    public IntPtr CurrentFramePointer => _nativeValid ? (IntPtr)_native[_nativeIndex] : IntPtr.Zero;

    /// <summary>押さえた置き場をすべて放す。</summary>
    public void UnpinFrame() => Interlocked.Exchange(ref _pinnedMask, 0);

    /// <summary>
    /// GetFramePointer が返したフレームの置き場を、放すまで書き換えないようにする。ほかのスレッドがこのデコーダで先を読んでいる間に呼んでもよい。
    /// 同時に押さえられるのは Slots - 1 個まで (残りの 1 つに変換する)。
    /// </summary>
    public void PinFrame(IntPtr frame)
    {
        int i = SlotOf(frame);
        if (i >= 0) Interlocked.Or(ref _pinnedMask, 1 << i);
    }

    /// <summary>PinFrame で押さえた置き場を放す。ほかのスレッドがこのデコーダで先を読んでいる間に呼んでもよい。</summary>
    public void UnpinFrame(IntPtr frame)
    {
        int i = SlotOf(frame);
        if (i >= 0) Interlocked.And(ref _pinnedMask, ~(1 << i));
    }

    /// <summary>
    /// 次に変換する置き場。押さえられていない・今のフレームでないもののうち、いちばん前に使ったもの。
    /// 確保してある置き場で足りなければ、新しく確保する (押さえられているものが多いときだけ、3 つ目を確保する)。
    /// </summary>
    private int NextSlot()
    {
        int pinned = Volatile.Read(ref _pinnedMask);
        int best = -1, spare = -1;
        for (int i = 0; i < Slots; i++)
        {
            if ((pinned & (1 << i)) != 0 || (_nativeValid && i == _nativeIndex)) continue;
            if (_native[i] == null) { if (spare < 0) spare = i; continue; }
            if (best < 0 || _slotWritten[i] < _slotWritten[best]) best = i;
        }
        int index = best >= 0 ? best : spare;
        // すべて押さえられている (使い方の誤り): 今のフレームの置き場に書く (以前の 2 つのときと同じ振る舞い)
        if (index < 0) index = _nativeValid ? _nativeIndex : 0;
        if (_native[index] == null) _native[index] = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)_nativeCapacity);
        _slotWritten[index] = ++_writes;
        return index;
    }

    /// <summary>最後に取り出したフレームの大きさ (OutputDivisor で縮めた大きさ)。1 行は FrameWidth*4 バイト。</summary>
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }

    /// <summary>最後に GetFrame が返したフレームの時刻 (秒)。同じフレームかどうかの判定に使う。</summary>
    public long CurrentFrameId => _curPts;

    public VideoReader(string path) : this(path, false) { }

    /// <param name="absoluteTime">
    /// 時刻をファイルの時刻そのまま (最初のフレームの時刻を 0 にしない) で扱う。
    /// 元の動画の途中から始まるプロキシの区切り (元の動画と同じ時刻で書いてある) を読むときに使う。
    /// </param>
    public VideoReader(string path, bool absoluteTime) : this(path, absoluteTime, allowHardware: true) { }

    /// <param name="allowHardware">
    /// false なら、ハードウェアデコードの設定にかかわらずソフトウェアでデコードする。サムネイルのように小さな絵を
    /// 少しだけ取り出すときは、GPU のデコーダを開く時間とメモリへ写す時間の方が長くなるので使わない。
    /// このときは、参照されないフレームのデブロッキングも省く (小さな絵では見分けられず、後のフレームにも響かない)。
    /// </param>
    /// <param name="d3d11Device">
    /// Windows: D3D11VA でデコードするときに使う描画のデバイス (設計書 22.74)。null なら共有のデバイスで開く。
    /// </param>
    public VideoReader(string path, bool absoluteTime, bool allowHardware, D3D11DecoderDevice? d3d11Device = null)
    {
        _allowHardware = allowHardware;
        _d3d11Device = d3d11Device;
        if (!FFmpegLoader.EnsureLoaded()) throw new InvalidOperationException(FFmpegLoader.Error);
        Path = path;
        AVFormatContext* fmt = null;
        FFmpegLoader.Check(ffmpeg.avformat_open_input(&fmt, path, null, null), "ファイルを開けません");
        _fmt = fmt;
        try
        {
            FFmpegLoader.Check(ffmpeg.avformat_find_stream_info(_fmt, null), "ストリーム情報を取得できません");
            AVCodec* codec = null;
            _stream = ffmpeg.av_find_best_stream(_fmt, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
            FFmpegLoader.Check(_stream, "映像ストリームがありません");
            FFmpegLoader.DiscardOtherStreams(_fmt, _stream);
            var st = _fmt->streams[_stream];
            _codec = codec;
            if (!allowHardware || !HardwareDecoding.Wanted || !OpenHardwareDecoder(st)) OpenSoftwareDecoder(st);

            Width = _dec->width; Height = _dec->height;
            FrameWidth = Width; FrameHeight = Height;
            _tb = st->time_base;
            _startPts = !absoluteTime && st->start_time != ffmpeg.AV_NOPTS_VALUE ? st->start_time : 0;
            var r = st->avg_frame_rate.num != 0 ? st->avg_frame_rate : st->r_frame_rate;
            FrameRate = r.den != 0 && r.num != 0 ? (double)r.num / r.den : 30;
            _defaultDur = Math.Max(1, (long)Math.Round(1.0 / FrameRate / ffmpeg.av_q2d(_tb)));
            Duration = st->duration != ffmpeg.AV_NOPTS_VALUE && st->duration > 0
                ? st->duration * ffmpeg.av_q2d(_tb)
                : _fmt->duration > 0 ? _fmt->duration / (double)ffmpeg.AV_TIME_BASE : 0;
            HasAlpha = AnimatedImageMedia.IsAnimatedImage(st);
            if (AnimatedImageMedia.NeedsScan(st))
            {
                _reopenToSeek = true;
                if (Duration <= 0) Duration = AnimatedImageMedia.ScanDuration(path, _stream);
            }
            _frame = ffmpeg.av_frame_alloc();
            _pkt = ffmpeg.av_packet_alloc();
        }
        catch { Dispose(); throw; }
    }

    private void OpenSoftwareDecoder(AVStream* st)
    {
        var ctx = ffmpeg.avcodec_alloc_context3(_codec);
        try
        {
            FFmpegLoader.Check(ffmpeg.avcodec_parameters_to_context(ctx, st->codecpar), "デコーダの設定に失敗");
            ctx->thread_count = Math.Min(Environment.ProcessorCount, 8);
            if (!_allowHardware) ctx->skip_loop_filter = AVDiscard.AVDISCARD_NONREF;
            FFmpegLoader.Check(ffmpeg.avcodec_open2(ctx, _codec, null), "デコーダを開けません");
        }
        catch { ffmpeg.avcodec_free_context(&ctx); throw; }
        _dec = ctx;
        _hardware = false;
        _hwFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        DecoderName = "ソフトウェア";
    }

    /// <summary>使えるデバイスを順に試して、ハードウェアのデコーダを開く。開けなければ false。</summary>
    private bool OpenHardwareDecoder(AVStream* st)
    {
        if (HardwareDecoding.TestPretendHardware)
        {
            OpenSoftwareDecoder(st);
            _hardware = true;
            DecoderName = "TEST";
            return true;
        }
        // GPU 上のフレームを置き場 (最大 3 つ) と GPU での変換の途中で持つので、デコーダの置き場を多めに用意する
        var ctx = HardwareDecoding.Open(_codec, st, out var format, out var name, out var error, extraFrames: 5, d3d11: _d3d11Device);
        if (ctx == null) { HardwareError = error; return false; }
        _dec = ctx;
        _hardware = true;
        _hwFormat = format;
        DecoderName = name;
        return true;
    }

    /// <summary>
    /// ハードウェアデコードが途中で失敗したとき、ソフトウェアのデコーダに切り替える。
    /// 呼び出し側は、同じ位置をもう一度取り出し直す。
    /// </summary>
    private void FallBackToSoftware(string reason)
    {
        HardwareError = reason;
        // 押さえている置き場 (先読みしたフレーム・描画中のフレーム) は、ほかのスレッドが読んでいるかもしれないので残す
        // (GPU 上のフレームは参照を持っているので、デコーダを閉じても使える。次にその置き場に書くときに手放す)
        int pinned = Volatile.Read(ref _pinnedMask);
        for (int i = 0; i < Slots; i++)
            if ((pinned & (1 << i)) == 0) ReleaseHardware(i);
        if (_dec != null) { var d = _dec; ffmpeg.avcodec_free_context(&d); _dec = null; }
        OpenSoftwareDecoder(_fmt->streams[_stream]);
        _hasFrame = false; _converted = false; _draining = false; _eof = false;
        _fellBack = true;
    }

    /// <summary>
    /// seconds の位置のフレームを返す (FrameWidth*FrameHeight*4 バイトの BGRA)。
    /// 返す配列は内部バッファなので、次の呼び出しまでに使い切ること。
    /// </summary>
    public byte[]? GetFrame(double seconds)
    {
        return CopyOut(EnsureBgra(GetFramePointer(seconds)));
    }

    private byte[]? CopyOut(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        int size = FrameWidth * FrameHeight * 4;
        if (_managed.Length != size) _managed = new byte[size];
        System.Runtime.InteropServices.Marshal.Copy(p, _managed, 0, size);
        return _managed;
    }

    /// <summary>
    /// seconds の近くのフレームを返す (GetFrame と同じ形)。サムネイル用。
    /// seconds の前 tolerance 秒以内にキーフレームがあれば、キーフレームだけをデコードしてそれを返す
    /// (間のフレームをデコードしないので、GOP の長い動画ほど速い)。なければ GetFrame と同じく seconds のフレームを返す。
    /// ハードウェアデコード中・シークできない形式 (アニメーション WebP など) では、GetFrame と同じ。
    /// </summary>
    public byte[]? GetFrameNear(double seconds, double tolerance)
    {
        if (_dec != null && !_hardware && !_reopenToSeek && tolerance > 0)
        {
            long target = TargetPts(seconds);
            long limit = (long)(tolerance / ffmpeg.av_q2d(_tb));
            // 前に取り出したキーフレームで足りる (近い時刻のサムネイルを続けて作るとき)
            if (_skippedFrames && _hasFrame && Math.Abs(target - _curPts) <= limit) return CurrentFrameCopy();
            bool covers = _hasFrame && !_skippedFrames && target >= _curPts && target < _curPts + _curDur;
            if (!covers)
            {
                Seek(target);
                _skippedFrames = true;
                _dec->skip_frame = AVDiscard.AVDISCARD_NONKEY;
                bool got;
                try { got = DecodeNext(); }
                finally { _dec->skip_frame = AVDiscard.AVDISCARD_DEFAULT; }
                if (got && _hasFrame && Math.Abs(target - _curPts) <= limit)
                {
                    KeyframeShortcuts++;
                    return CurrentFrameCopy();
                }
                // キーフレームが遠い: 下の GetFrame がシークし直して、ふつうにデコードする
            }
        }
        return GetFrame(seconds);
    }

    private byte[]? CurrentFrameCopy()
    {
        if (!_converted) Convert();
        return CopyOut(EnsureBgra(_nativeValid ? (IntPtr)_native[_nativeIndex] : IntPtr.Zero));
    }

    /// <summary>GetFrameNear がキーフレームで済ませた回数 (計測・テスト用)。</summary>
    internal int KeyframeShortcuts { get; private set; }

    private long TargetPts(double seconds) =>
        _startPts + (long)Math.Floor(Math.Max(0, seconds) / ffmpeg.av_q2d(_tb) + 0.5 * 1e-6);

    /// <summary>
    /// seconds の位置のフレーム (BGRA, FrameWidth x FrameHeight, 1 行 FrameWidth*4 バイト) を指すポインタを返す。複製しないので速い。
    /// 中身は、このあと別のフレームを 2 回取り出すと書き換わる (1 回なら前のフレームはそのまま残る)。取り出せなければ IntPtr.Zero。
    /// </summary>
    public IntPtr GetFramePointer(double seconds)
    {
        // ハードウェアデコードが途中で失敗したら、ソフトウェアに切り替えて 1 回だけやり直す
        _fellBack = false;
        var result = GetFramePointerCore(seconds);
        if (_fellBack)
        {
            _fellBack = false;   // 切り替えは済んだので、ここからは普通に変換する
            result = GetFramePointerCore(seconds);
        }
        return result;
    }

    private IntPtr GetFramePointerCore(double seconds)
    {
        if (_dec == null) return IntPtr.Zero;
        long target = TargetPts(seconds);
        long seekAhead = (long)(2.0 / ffmpeg.av_q2d(_tb));

        bool covers = _hasFrame && !_skippedFrames && target >= _curPts && target < _curPts + _curDur;
        if (!covers)
        {
            if (!_hasFrame || _skippedFrames || target < _curPts || target > _curPts + seekAhead)
                Seek(target);
            while (!(_hasFrame && target < _curPts + _curDur))
            {
                // 末尾が近いときは、今のフレームを先に変換しておく (末尾に達するとデコーダ側のフレームが消えるため)
                if (_draining && _hasFrame && !_converted) Convert();
                if (!DecodeNext()) break;   // 末尾: 最後のフレームをそのまま使う
            }
        }
        if (!_hasFrame) return IntPtr.Zero;
        if (!_converted) Convert();
        // 変換できなかった場合 (末尾を過ぎた後など) は、最後に変換できたフレームを返す
        return _nativeValid ? (IntPtr)_native[_nativeIndex] : IntPtr.Zero;
    }

    /// <summary>読んだが、映像のストリームでなかったので捨てたパケットの数 (計測・テスト用)。</summary>
    internal int OtherStreamPackets { get; private set; }

    /// <summary>シークした回数 (計測・テスト用)。</summary>
    public int SeekCount { get; private set; }

    private void Seek(long target)
    {
        SeekCount++;
        // シークできない形式 (アニメーション WebP) は、開き直して先頭から読む
        if (_reopenToSeek) Reopen();
        else ffmpeg.av_seek_frame(_fmt, _stream, target, ffmpeg.AVSEEK_FLAG_BACKWARD);
        ffmpeg.avcodec_flush_buffers(_dec);
        _hasFrame = false; _draining = false; _eof = false; _skippedFrames = false;
    }

    /// <summary>ファイルを開き直して、読む位置を先頭に戻す (デコーダはそのまま使う)。</summary>
    private void Reopen()
    {
        var old = _fmt;
        ffmpeg.avformat_close_input(&old);
        _fmt = null;
        AVFormatContext* fmt = null;
        FFmpegLoader.Check(ffmpeg.avformat_open_input(&fmt, Path, null, null), "ファイルを開けません");
        _fmt = fmt;
        FFmpegLoader.Check(ffmpeg.avformat_find_stream_info(_fmt, null), "ストリーム情報を取得できません");
        FFmpegLoader.DiscardOtherStreams(_fmt, _stream);
    }

    private bool DecodeNext()
    {
        if (_eof) return false;
        while (true)
        {
            int ret = ffmpeg.avcodec_receive_frame(_dec, _frame);
            if (ret == 0)
            {
                long pts = _frame->best_effort_timestamp;
                if (pts == ffmpeg.AV_NOPTS_VALUE) pts = _hasFrame ? _curPts + _curDur : _startPts;
                _curPts = pts;
                _curDur = _frame->duration > 0 ? _frame->duration : _defaultDur;
                _hasFrame = true; _converted = false;
                return true;
            }
            if (ret == ffmpeg.AVERROR_EOF) { _eof = true; return false; }
            if (ret != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                // ハードウェアでのデコードに失敗した (対応していないプロファイルなど) → ソフトウェアでやり直す
                if (_hardware) { FallBackToSoftware("デコードに失敗: " + FFmpegLoader.ErrorText(ret)); return false; }
                _eof = true; return false;
            }
            if (_draining) { _eof = true; return false; }

            ret = ffmpeg.av_read_frame(_fmt, _pkt);
            if (ret < 0)
            {
                ffmpeg.avcodec_send_packet(_dec, null);
                _draining = true;
                continue;
            }
            if (_pkt->stream_index == _stream) ffmpeg.avcodec_send_packet(_dec, _pkt);
            else OtherStreamPackets++;
            ffmpeg.av_packet_unref(_pkt);
        }
    }

    private void Convert()
    {
        if (_fellBack) return;
        var source = _frame;
        if (_hardware)
        {
            if (HardwareDecoding.TestFailAfterFrames >= 0 && _convertedCount >= HardwareDecoding.TestFailAfterFrames)
            {
                FallBackToSoftware("テスト用の失敗");
                return;
            }
            if ((AVPixelFormat)_frame->format == _hwFormat && _hwFormat != AVPixelFormat.AV_PIX_FMT_NONE)
            {
                if (KeepHardware(_frame)) return;
                // GPU 上のフレームをメモリへ写す (変換に使うのは表示するフレームだけ。シーク途中のフレームは写さない)
                if (_swFrame == null) _swFrame = ffmpeg.av_frame_alloc();
                ffmpeg.av_frame_unref(_swFrame);
                int ret = ffmpeg.av_hwframe_transfer_data(_swFrame, _frame, 0);
                if (ret < 0) { FallBackToSoftware("GPU からフレームを写せません: " + FFmpegLoader.ErrorText(ret)); return; }
                MarkFullRange(_swFrame, _frame);
                source = _swFrame;
            }
        }
        int w = source->width, h = source->height;
        if (w <= 0 || h <= 0) return;
        var (ow, oh) = OutputSizeFor(_divisor);
        // 置き場は元の大きさで確保する (縮める大きさが変わっても確保し直さない)
        EnsureNative();
        // 直前に返したフレームを残すため、もう一方の置き場に変換する
        // (押さえられた置き場があれば、何回変換してもそちらには書かない)
        int index = NextSlot();
        ReleaseHardware(index);
        if (PreferYuv && !HasAlpha && StoreYuv(index, source, ow, oh))
        {
            _nativeIndex = index;
            FrameWidth = ow; FrameHeight = oh;
            _converted = true;
            _nativeValid = true;
            _convertedCount++;
            return;
        }
        ReleaseYuv(index);
        source = PlanarForBgra(source, ref _repack, ref _planar);
        _sws = ffmpeg.sws_getCachedContext(_sws, w, h, (AVPixelFormat)source->format, ow, oh,
            AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
        if (_sws == null) return;
        MatchRange(_sws, source);
        var dst = new byte*[4] { _native[index], null, null, null };
        var stride = new int[4] { ow * 4, 0, 0, 0 };
        ffmpeg.sws_scale(_sws, source->data, source->linesize, 0, h, dst, stride);
        if (HasAlpha) AnimatedImageMedia.Premultiply(_native[index], ow * oh);
        _nativeIndex = index;
        FrameWidth = ow; FrameHeight = oh;
        _converted = true;
        _nativeValid = true;
        _convertedCount++;
    }

    private static readonly Lazy<bool> Nv12Interpolated = new(ProbeNv12Interpolation);

    /// <summary>
    /// sws が NV12 → BGRA で U・V を縦に補間するか (x64 では補間し、arm64 の NEON 版では補間せず 2 行で同じ値を使う)。
    /// GPU で色を変換するとき、CPU 描画と同じ絵にするために使う。FFmpeg を読み込んでから呼ぶこと。
    /// </summary>
    public static bool SwsInterpolatesNv12ChromaVertically => Nv12Interpolated.Value;

    /// <summary>U・V の 1 行だけ値を変えた小さな NV12 を変換して、隣の行に影響が出るかで調べる。</summary>
    private static bool ProbeNv12Interpolation()
    {
        const int w = 64, h = 8;
        var y = new byte[w * h]; var uv = new byte[w * h / 2]; var bgra = new byte[w * h * 4];
        Array.Fill(y, (byte)128); Array.Fill(uv, (byte)128);
        for (int x = 0; x < w; x += 2) uv[1 * w + x] = 168;   // U・V の 1 行目の U だけ
        var sws = ffmpeg.sws_getContext(w, h, AVPixelFormat.AV_PIX_FMT_NV12, w, h, AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
        if (sws == null) return true;
        try
        {
            fixed (byte* py = y, puv = uv, pb = bgra)
            {
                var src = new byte*[4] { py, puv, null, null };
                var srcStride = new int[4] { w, w, 0, 0 };
                var dst = new byte*[4] { pb, null, null, null };
                var dstStride = new int[4] { w * 4, 0, 0, 0 };
                ffmpeg.sws_scale(sws, src, srcStride, 0, h, dst, dstStride);
            }
        }
        finally { ffmpeg.sws_freeContext(sws); }
        // U・V の 1 行目は Y の 2・3 行目に使われる。補間しなければ 2 行とも同じ値になる (青で比べる)
        int row2 = bgra[(2 * w + 8) * 4], row3 = bgra[(3 * w + 8) * 4];
        return row2 != row3;
    }

    /// <summary>形式が YUV として渡せるものなら、その並び (U・V の間引き方と、フルレンジか)。</summary>
    internal static (YuvLayout Layout, int ShiftX, int ShiftY, bool Full)? YuvFormatOf(AVPixelFormat f) => f switch
    {
        AVPixelFormat.AV_PIX_FMT_YUV420P => (YuvLayout.Planar, 1, 1, false),
        AVPixelFormat.AV_PIX_FMT_YUVJ420P => (YuvLayout.Planar, 1, 1, true),
        AVPixelFormat.AV_PIX_FMT_YUV422P => (YuvLayout.Planar, 1, 0, false),
        AVPixelFormat.AV_PIX_FMT_YUVJ422P => (YuvLayout.Planar, 1, 0, true),
        AVPixelFormat.AV_PIX_FMT_YUV444P => (YuvLayout.Planar, 0, 0, false),
        AVPixelFormat.AV_PIX_FMT_YUVJ444P => (YuvLayout.Planar, 0, 0, true),
        AVPixelFormat.AV_PIX_FMT_NV12 => (YuvLayout.Nv12, 1, 1, false),
        _ => null,
    };

    /// <summary>
    /// source を、置き場 index の YUV のフレームとして持つ。元の大きさならデコーダのフレームを参照するだけ (複製しない)。
    /// 縮めるときは、YUV のまま縮める。持てない形式なら false (BGRA に変換する)。
    /// </summary>
    private bool StoreYuv(int index, AVFrame* source, int ow, int oh) => StoreYuv(index, source, ow, oh, ref _swsYuv);

    private bool StoreYuv(int index, AVFrame* source, int ow, int oh, ref SwsContext* scaler)
    {
        var format = (AVPixelFormat)source->format;
        if (YuvFormatOf(format) is not { } layout) return false;
        // U・V を間引いた形式で幅・高さが奇数だと、sws は U・V を補間する別の変換を使うので、GPU の変換と絵が合わない。
        // そのときはこれまでどおり BGRA にする (このような動画はほとんどない)
        if ((layout.ShiftX > 0 && (ow & 1) != 0) || (layout.ShiftY > 0 && (oh & 1) != 0)) return false;
        var dst = _yuv[index];
        if (dst == null) _yuv[index] = dst = ffmpeg.av_frame_alloc();
        ffmpeg.av_frame_unref(dst);
        _slotYuv[index] = false;
        int w = source->width, h = source->height;
        if (ow == w && oh == h && DecoderName != "V4L2")
        {
            // V4L2 のデコーダは受け取り用の置き場が少ないので、参照を持ち続けずに複製する (下)
            if (ffmpeg.av_frame_ref(dst, source) < 0) return false;
        }
        else
        {
            dst->format = (int)format; dst->width = ow; dst->height = oh;
            dst->color_range = source->color_range;
            if (ffmpeg.av_frame_get_buffer(dst, 0) < 0) { ffmpeg.av_frame_unref(dst); return false; }
            if (ow == w && oh == h)
            {
                if (ffmpeg.av_frame_copy(dst, source) < 0) { ffmpeg.av_frame_unref(dst); return false; }
            }
            else
            {
                scaler = ffmpeg.sws_getCachedContext(scaler, w, h, format, ow, oh, format, (int)SwsFlags.SWS_BILINEAR, null, null, null);
                if (scaler == null) { ffmpeg.av_frame_unref(dst); return false; }
                ffmpeg.sws_scale(scaler, source->data, source->linesize, 0, h, dst->data, dst->linesize);
            }
        }
        _slotYuv[index] = true;
        return true;
    }

    /// <summary>
    /// GPU 上のフレームを、メモリへ写さずに置き場に持つ (AcceptHardwareFrames のとき)。持てなければ false (これまでどおり写す)。
    /// </summary>
    private bool KeepHardware(AVFrame* frame)
    {
        if (!PreferYuv || HasAlpha || AcceptHardwareFrames == HardwareFrameKinds.None) return false;
        var kind = HardwareFrame.KindOf(frame);
        if (kind == HardwareFrameKinds.None || (AcceptHardwareFrames & kind) == 0) return false;
        // 10 ビット (P010) は、受け取る側が 16 ビットのテクスチャを使えるときだけ
        if (HardwareFrame.SurfaceOf(frame) == HardwareSurface.P010 && (AcceptHardwareFrames & HardwareFrameKinds.TenBit) == 0) return false;
        var (ow, oh) = OutputSizeFor(_divisor);
        // U・V を間引いているので、奇数の大きさは CPU の変換と合わせられない (StoreYuv と同じ)
        if ((ow & 1) != 0 || (oh & 1) != 0 || (frame->width & 1) != 0 || (frame->height & 1) != 0) return false;
        EnsureNative();
        int index = NextSlot();
        ReleaseHardware(index);
        ReleaseYuv(index);
        var copy = ffmpeg.av_frame_clone(frame);
        if (copy == null) return false;
        _hw[index] = copy;
        _nativeIndex = index;
        FrameWidth = ow; FrameHeight = oh;
        _converted = true;
        _nativeValid = true;
        _convertedCount++;
        HardwareFramesKept++;
        return true;
    }

    /// <summary>
    /// GPU から写したフレームに、レンジ (フルレンジか) を写す (設計書 22.62)。av_hwframe_transfer_data は中身しか写さない。
    /// GPU の置き場の形式 (yuv420p・nv12) にはレンジの区別がないので、MJPEG のプロキシなどのフルレンジは color_range で伝える
    /// (<see cref="IsFullRange"/>・<see cref="MatchRange"/>)。伝えないと、ソフトウェアでデコードしたとき (yuvj420p) や
    /// GPU 上のまま変換したときと、明るさの幅が違ってしまう。
    /// </summary>
    private static void MarkFullRange(AVFrame* sw, AVFrame* hw) => sw->color_range = hw->color_range;

    /// <summary>フルレンジの YUV か (J 形式、または color_range がフルレンジ)。</summary>
    internal static bool IsFullRange(AVFrame* f) =>
        YuvFormatOf((AVPixelFormat)f->format) is { Full: true } || f->color_range == AVColorRange.AVCOL_RANGE_JPEG;

    // フルレンジに設定した sws の変換 (J 形式でない YUV から BGRA へ。使い回すとき、リミテッドに戻すため)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, byte> _fullRangeSws = new();

    /// <summary>
    /// YUV から BGRA への sws の変換を、source のレンジに合わせる。J 形式は sws がフルレンジとして扱うので何もしない。
    /// それ以外でも color_range がフルレンジなら、フルレンジとして変換する (BT.601 のまま)。
    /// </summary>
    private void MatchRange(SwsContext* sws, AVFrame* source)
    {
        if (sws == null || YuvFormatOf((AVPixelFormat)source->format) is not { Full: false }) return;
        bool full = source->color_range == AVColorRange.AVCOL_RANGE_JPEG;
        bool wasFull = _fullRangeSws.ContainsKey((nint)sws);
        // フルレンジは毎回設定する (sws_getCachedContext が作り直したとき、同じアドレスになることがあるため)
        if (!full && !wasFull) return;
        var coef = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_DEFAULT);
        var table = new int_array4();
        for (uint i = 0; i < 4; i++) table[i] = coef[i];
        ffmpeg.sws_setColorspaceDetails(sws, table, full ? 1 : 0, table, 1, 0, 1 << 16, 1 << 16);
        if (full) _fullRangeSws[(nint)sws] = 0; else _fullRangeSws.TryRemove((nint)sws, out _);
    }

    private void ReleaseHardware(int index)
    {
        if (_hw[index] != null) { var f = _hw[index]; ffmpeg.av_frame_free(&f); _hw[index] = null; }
    }

    /// <summary>置き場 (元の大きさの BGRA が入る大きさ) を用意する。</summary>
    private void EnsureNative()
    {
        int capacity = Width * Height * 4;
        if (_nativeCapacity == capacity) return;
        // 置き場そのものは、使うときに確保する (NextSlot)
        for (int i = 0; i < Slots; i++)
            if (_native[i] != null) { System.Runtime.InteropServices.NativeMemory.Free(_native[i]); _native[i] = null; }
        _nativeCapacity = capacity;
        _nativeValid = false;
    }

    /// <summary>
    /// GetFramePointer が返したフレームを GPU 上のまま持っていれば、その参照を返す (呼び出し側が Dispose する)。
    /// 置き場の中身はそのまま残るので、受け取ったあとで TryGetYuv・EnsureBgra を呼んでもよい (GPU で使えなかったとき)。
    /// </summary>
    public HardwareFrame? TryTakeHardwareFrame(IntPtr frame)
    {
        int i = SlotOf(frame);
        if (i < 0 || _hw[i] == null) return null;
        var kind = HardwareFrame.KindOf(_hw[i]);
        var copy = ffmpeg.av_frame_clone(_hw[i]);
        return copy == null ? null : new HardwareFrame(copy, kind);
    }

    /// <summary>GPU 上のまま持っている置き場の中身を、メモリへ写す (YUV で持つ。できなければ BGRA にする)。</summary>
    private bool MaterializeHardware(int i)
    {
        if (_hw[i] == null) return true;
        var sw = ffmpeg.av_frame_alloc();
        try
        {
            if (ffmpeg.av_hwframe_transfer_data(sw, _hw[i], 0) < 0) return false;
            MarkFullRange(sw, _hw[i]);
            var (ow, oh) = (FrameWidth, FrameHeight);
            if (StoreYuv(i, sw, ow, oh, ref _swsMaterialize)) { ReleaseHardware(i); return true; }
            var src = PlanarForBgra(sw, ref _repackLate, ref _planarLate);
            _swsLate = ffmpeg.sws_getCachedContext(_swsLate, src->width, src->height, (AVPixelFormat)src->format, ow, oh,
                AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
            if (_swsLate == null) return false;
            MatchRange(_swsLate, src);
            var dst = new byte*[4] { _native[i], null, null, null };
            var stride = new int[4] { ow * 4, 0, 0, 0 };
            ffmpeg.sws_scale(_swsLate, src->data, src->linesize, 0, src->height, dst, stride);
            ReleaseHardware(i);
            return true;
        }
        finally { ffmpeg.av_frame_free(&sw); }
    }

    /// <summary>
    /// BGRA に変換するフレームが NV12 (GPU でデコードして写したもの) なら、yuv420p に並べ直したものを返す。
    /// sws は NV12 から BGRA へは yuv420p からとは別の変換を使い、色の境目で値が大きく違う (最大 160 ほど)。
    /// ソフトウェアでデコードしたとき (yuv420p) と同じ絵にするため、U・V を分けるだけの並べ直し (値は変わらない) をしてから変換する。
    /// できなければ、そのまま返す。
    /// </summary>
    private AVFrame* PlanarForBgra(AVFrame* f, ref SwsContext* repack, ref AVFrame* buffer)
    {
        LastBgraSourceFormat = ffmpeg.av_get_pix_fmt_name((AVPixelFormat)f->format);
        if ((AVPixelFormat)f->format != AVPixelFormat.AV_PIX_FMT_NV12) return f;
        int w = f->width, h = f->height;
        if (buffer == null) buffer = ffmpeg.av_frame_alloc();
        if (buffer == null) return f;
        if (buffer->width != w || buffer->height != h || buffer->format != (int)AVPixelFormat.AV_PIX_FMT_YUV420P)
        {
            ffmpeg.av_frame_unref(buffer);
            buffer->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P; buffer->width = w; buffer->height = h;
            if (ffmpeg.av_frame_get_buffer(buffer, 0) < 0) { ffmpeg.av_frame_unref(buffer); return f; }
        }
        repack = ffmpeg.sws_getCachedContext(repack, w, h, AVPixelFormat.AV_PIX_FMT_NV12, w, h, AVPixelFormat.AV_PIX_FMT_YUV420P,
            (int)SwsFlags.SWS_POINT, null, null, null);
        if (repack == null) return f;
        ffmpeg.sws_scale(repack, f->data, f->linesize, 0, h, buffer->data, buffer->linesize);
        buffer->color_range = f->color_range;   // フルレンジかどうかは MatchRange が見る
        return buffer;
    }

    private void ReleaseYuv(int index)
    {
        _slotYuv[index] = false;
        if (_yuv[index] != null) ffmpeg.av_frame_unref(_yuv[index]);
    }

    /// <summary>GetFramePointer が返したポインタ (目印) の置き場の番号。なければ -1。</summary>
    private int SlotOf(IntPtr frame)
    {
        if (frame == IntPtr.Zero) return -1;
        for (int i = 0; i < Slots; i++)
            if ((IntPtr)_native[i] == frame) return i;
        return -1;
    }

    /// <summary>
    /// GetFramePointer が返したフレームが YUV のまま持っているものなら、その面を返す。
    /// 面の中身は、そのフレームの置き場が次に使われるまで (GetFramePointer の中身と同じ) 正しい。
    /// </summary>
    public bool TryGetYuv(IntPtr frame, out YuvPlanes planes)
    {
        planes = default;
        int i = SlotOf(frame);
        if (i < 0) return false;
        if (_hw[i] != null && !MaterializeHardware(i)) return false;
        if (!_slotYuv[i]) return false;
        var f = _yuv[i];
        var layout = YuvFormatOf((AVPixelFormat)f->format)!.Value;
        planes = new YuvPlanes(f->width, f->height, layout.Layout, layout.ShiftX, layout.ShiftY, IsFullRange(f),
            (IntPtr)f->data[0], f->linesize[0], (IntPtr)f->data[1], f->linesize[1],
            layout.Layout == YuvLayout.Nv12 ? IntPtr.Zero : (IntPtr)f->data[2], layout.Layout == YuvLayout.Nv12 ? 0 : f->linesize[2]);
        return true;
    }

    /// <summary>
    /// GetFramePointer が返したフレームを、BGRA (FrameWidth*4 バイトの行) で読めるようにして、同じポインタを返す。
    /// YUV のまま持っているフレームなら、ここで BGRA に変換する (GPU へ送れなかったときなど)。先読み中に呼んでもよい。
    /// </summary>
    public IntPtr EnsureBgra(IntPtr frame)
    {
        int i = SlotOf(frame);
        if (i >= 0 && _hw[i] != null && !MaterializeHardware(i)) return IntPtr.Zero;
        if (i < 0 || !_slotYuv[i]) return frame;
        var f = PlanarForBgra(_yuv[i], ref _repackLate, ref _planarLate);
        _swsLate = ffmpeg.sws_getCachedContext(_swsLate, f->width, f->height, (AVPixelFormat)f->format, f->width, f->height,
            AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
        if (_swsLate == null) return IntPtr.Zero;
        MatchRange(_swsLate, f);
        var dst = new byte*[4] { _native[i], null, null, null };
        var stride = new int[4] { f->width * 4, 0, 0, 0 };
        ffmpeg.sws_scale(_swsLate, f->data, f->linesize, 0, f->height, dst, stride);
        return frame;
    }

    public void Dispose()
    {
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
        for (int i = 0; i < Slots; i++)
        {
            ReleaseHardware(i);
            if (_yuv[i] != null) { var f = _yuv[i]; ffmpeg.av_frame_free(&f); _yuv[i] = null; }
        }
        if (_swsYuv != null) { ffmpeg.sws_freeContext(_swsYuv); _swsYuv = null; }
        if (_swsLate != null) { ffmpeg.sws_freeContext(_swsLate); _swsLate = null; }
        if (_swsMaterialize != null) { ffmpeg.sws_freeContext(_swsMaterialize); _swsMaterialize = null; }
        if (_repack != null) { ffmpeg.sws_freeContext(_repack); _repack = null; }
        if (_repackLate != null) { ffmpeg.sws_freeContext(_repackLate); _repackLate = null; }
        if (_planar != null) { var f = _planar; ffmpeg.av_frame_free(&f); _planar = null; }
        if (_planarLate != null) { var f = _planarLate; ffmpeg.av_frame_free(&f); _planarLate = null; }
        if (_swFrame != null) { var f = _swFrame; ffmpeg.av_frame_free(&f); _swFrame = null; }
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
        if (_dec != null) { var d = _dec; ffmpeg.avcodec_free_context(&d); _dec = null; }
        if (_fmt != null) { var f = _fmt; ffmpeg.avformat_close_input(&f); _fmt = null; }
        for (int i = 0; i < Slots; i++)
            if (_native[i] != null) { System.Runtime.InteropServices.NativeMemory.Free(_native[i]); _native[i] = null; }
    }
}
