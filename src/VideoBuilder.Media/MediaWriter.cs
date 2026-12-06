using FFmpeg.AutoGen;
using VideoBuilder.Core;

namespace VideoBuilder.Media;

public sealed class ExportSettings
{
    public string Path { get; set; } = "";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public Rational Fps { get; set; } = new(30, 1);
    public int SampleRate { get; set; } = 48000;
    /// <summary>FFmpeg のエンコーダ名。空なら映像なし。</summary>
    public string VideoCodec { get; set; } = "libx264";
    /// <summary>品質 (CRF)。小さいほど高画質。</summary>
    public int Crf { get; set; } = 20;
    public string Preset { get; set; } = "medium";
    /// <summary>FFmpeg のエンコーダ名。空なら音声なし。</summary>
    public string AudioCodec { get; set; } = "aac";
    public int AudioBitrate { get; set; } = 192_000;
    /// <summary>
    /// ソフトウェアのエンコーダに渡す形式 (FFmpeg の名前。"yuv420p10le" など)。空ならエンコーダに合わせて決める。
    /// エンコーダが対応していなければ使わない。10 ビットの動画を作るとき (テストなど) に使う。
    /// </summary>
    public string PixelFormat { get; set; } = "";
    /// <summary>
    /// NVENC のとき、エンコーダに CUDA のフレーム (GPU 上の NV12) を渡せるようにする (Linux。設計書 22.62)。
    /// GPU で描いた絵を、CUDA と GL の相互運用で GPU の中でエンコーダのフレームへ写して渡す。CUDA を使えなければ、これまでどおりメモリ上のフレームを渡す。
    /// </summary>
    public bool CudaFrames { get; set; }
    /// <summary>
    /// Windows: NVENC・AMF・Quick Sync・Media Foundation に、このデバイス (ID3D11Device。描画の ANGLE のもの) の
    /// Direct3D 11 のフレーム (GPU 上の NV12) を渡せるようにする (設計書 22.65)。GPU で描いた絵を、エンコーダのフレームの面へ直接描いて渡す。
    /// 使えなければ (エンコーダが受け取らない・開けない)、これまでどおりメモリ上のフレームを渡す。IntPtr.Zero なら使わない。
    /// </summary>
    public IntPtr D3D11Device { get; set; }
}

/// <summary>BGRA のフレームと float の音声を受け取って、動画ファイルに書き出す。</summary>
public sealed unsafe class MediaWriter : IDisposable
{
    private AVFormatContext* _oc;
    private AVCodecContext* _venc, _aenc;
    private AVStream* _vst, _ast;
    private SwsContext* _sws;
    private bool _swsThreaded;
    // RGBA で渡されたフレーム用の変換 (GPU 描画の書き出しで使う。初めて使うときに作る)
    private SwsContext* _swsRgba;
    private bool _swsRgbaThreaded;
    private AVPixelFormat _softwareFormat;

    /// <summary>BGRA → YUV の変換に使うスレッドの数 (1 なら今までどおり 1 スレッド)。テストで変える。</summary>
    internal static int ConvertThreads { get; set; } = Math.Clamp(Environment.ProcessorCount, 1, 8);

    /// <summary>
    /// 色変換の準備をする。threads が 2 以上なら、FFmpeg の中で画面を帯に分けて複数スレッドで変換する設定にする
    /// (sws_scale_frame で使う)。そうできなければ 1 スレッドの変換 (sws_scale で使う) にする。
    /// </summary>
    internal static SwsContext* CreateScaler(int sw, int sh, AVPixelFormat sf, int dw, int dh, AVPixelFormat df, int flags, int threads, out bool threaded)
    {
        threaded = false;
        if (threads > 1)
        {
            var c = ffmpeg.sws_alloc_context();
            if (c != null)
            {
                ffmpeg.av_opt_set_int(c, "srcw", sw, 0); ffmpeg.av_opt_set_int(c, "srch", sh, 0);
                ffmpeg.av_opt_set_int(c, "src_format", (long)sf, 0);
                ffmpeg.av_opt_set_int(c, "dstw", dw, 0); ffmpeg.av_opt_set_int(c, "dsth", dh, 0);
                ffmpeg.av_opt_set_int(c, "dst_format", (long)df, 0);
                ffmpeg.av_opt_set_int(c, "sws_flags", flags, 0);
                if (ffmpeg.av_opt_set_int(c, "threads", threads, 0) >= 0 && ffmpeg.sws_init_context(c, null, null) >= 0)
                {
                    threaded = true;
                    return c;
                }
                ffmpeg.sws_freeContext(c);
            }
        }
        return ffmpeg.sws_getContext(sw, sh, sf, dw, dh, df, flags, null, null, null);
    }

    // 描画したフレーム (BGRA) を、複製せずに FFmpeg のフレームとして渡すための「何もしない解放」
    private static readonly av_buffer_create_free NoFreeCallback = (_, _) => { };
    private static readonly av_buffer_create_free_func NoFree = new() { Pointer = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(NoFreeCallback) };
    private SwrContext* _swr;
    private AVFrame* _vframe, _aframe;
    private AVPacket* _pkt;
    private long _videoPts, _audioPts;
    private readonly int _width, _height;
    private int _audioFrameSize;
    private float[] _audioQueue = new float[1 << 15];
    private int _audioQueued;   // フレーム数
    private bool _headerWritten, _finished;
    private AVBufferRef* _hwDevice;
    private bool _uploadToHardware;

    public bool HasVideo => _venc != null;
    public bool HasAudio => _aenc != null;

    public MediaWriter(ExportSettings s)
    {
        if (!FFmpegLoader.EnsureLoaded()) throw new InvalidOperationException(FFmpegLoader.Error);
        _width = s.Width; _height = s.Height;
        AVFormatContext* oc = null;
        FFmpegLoader.Check(ffmpeg.avformat_alloc_output_context2(&oc, null, null, s.Path), "出力形式を判定できません");
        _oc = oc;
        try
        {
            bool globalHeader = (_oc->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0;
            if (!string.IsNullOrEmpty(s.VideoCodec)) OpenVideo(s, globalHeader);
            if (!string.IsNullOrEmpty(s.AudioCodec)) OpenAudio(s, globalHeader);
            if (_venc == null && _aenc == null) throw new InvalidOperationException("映像も音声も出力対象になっていません");

            if ((_oc->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
                FFmpegLoader.Check(ffmpeg.avio_open(&_oc->pb, s.Path, ffmpeg.AVIO_FLAG_WRITE), "出力ファイルを開けません");
            FFmpegLoader.Check(ffmpeg.avformat_write_header(_oc, null), "ヘッダの書き込みに失敗");
            _headerWritten = true;
            _pkt = ffmpeg.av_packet_alloc();
        }
        catch { Dispose(); throw; }
    }

    private void OpenVideo(ExportSettings s, bool globalHeader)
    {
        _vst = ffmpeg.avformat_new_stream(_oc, null);
        AVBufferRef* device;
        _venc = VideoEncoderSetup.Open(s, _width, _height, globalHeader, out device, out var softwareFormat);
        _hwDevice = device;
        _uploadToHardware = _venc->hw_frames_ctx != null;
        HardwareInputError = VideoEncoderSetup.LastCudaError ?? VideoEncoderSetup.LastD3D11Error;
        FFmpegLoader.Check(ffmpeg.avcodec_parameters_from_context(_vst->codecpar, _venc), "映像ストリームの設定に失敗");
        _vst->time_base = _venc->time_base;
        _vst->avg_frame_rate = _venc->framerate;

        // BGRA から変換した結果を入れるフレーム (ハードウェアへ送る場合も、まずここに作る)
        _vframe = ffmpeg.av_frame_alloc();
        _vframe->format = (int)softwareFormat;
        _vframe->width = _venc->width; _vframe->height = _venc->height;
        FFmpegLoader.Check(ffmpeg.av_frame_get_buffer(_vframe, 0), "フレームの確保に失敗");
        _softwareFormat = softwareFormat;
        _sws = CreateConverter(AVPixelFormat.AV_PIX_FMT_BGRA, out _swsThreaded);
    }

    /// <summary>source の形式からエンコーダの形式への変換を作る。BT.709 (HD 以上) の設定もする。</summary>
    private SwsContext* CreateConverter(AVPixelFormat source, out bool threaded)
    {
        var sws = CreateScaler(_width, _height, source, _venc->width, _venc->height, _softwareFormat,
            (int)SwsFlags.SWS_BICUBIC, ConvertThreads, out threaded);
        if (sws == null) throw new InvalidOperationException("色変換の準備に失敗");
        // BT.709 で変換する (HD 以上の標準)
        if (_height >= 720)
        {
            var coef = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
            var arr = new int_array4(); for (uint i = 0; i < 4; i++) arr[i] = coef[i];
            ffmpeg.sws_setColorspaceDetails(sws, arr, 1, arr, 0, 0, 1 << 16, 1 << 16);
        }
        return sws;
    }

    private void OpenAudio(ExportSettings s, bool globalHeader)
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name(s.AudioCodec);
        if (codec == null) throw new InvalidOperationException($"エンコーダ {s.AudioCodec} が使えません");
        _ast = ffmpeg.avformat_new_stream(_oc, null);
        _aenc = ffmpeg.avcodec_alloc_context3(codec);
        var sampleFormats = CodecSupport.SampleFormats(codec);
        _aenc->sample_fmt = sampleFormats.Count > 0 ? sampleFormats[0] : AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _aenc->sample_rate = s.SampleRate;
        ffmpeg.av_channel_layout_default(&_aenc->ch_layout, 2);
        _aenc->bit_rate = s.AudioBitrate;
        _aenc->time_base = new AVRational { num = 1, den = s.SampleRate };
        if (globalHeader) _aenc->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        FFmpegLoader.Check(ffmpeg.avcodec_open2(_aenc, codec, null), $"音声エンコーダ {s.AudioCodec} を開けません");
        FFmpegLoader.Check(ffmpeg.avcodec_parameters_from_context(_ast->codecpar, _aenc), "音声ストリームの設定に失敗");
        _ast->time_base = _aenc->time_base;
        _audioFrameSize = _aenc->frame_size > 0 ? _aenc->frame_size : 1024;

        _aframe = ffmpeg.av_frame_alloc();
        _aframe->format = (int)_aenc->sample_fmt;
        _aframe->sample_rate = _aenc->sample_rate;
        _aframe->nb_samples = _audioFrameSize;
        ffmpeg.av_channel_layout_copy(&_aframe->ch_layout, &_aenc->ch_layout);
        FFmpegLoader.Check(ffmpeg.av_frame_get_buffer(_aframe, 0), "音声フレームの確保に失敗");

        SwrContext* swr = null;
        FFmpegLoader.Check(ffmpeg.swr_alloc_set_opts2(&swr, &_aenc->ch_layout, _aenc->sample_fmt, _aenc->sample_rate,
            &_aenc->ch_layout, AVSampleFormat.AV_SAMPLE_FMT_FLT, s.SampleRate, 0, null), "リサンプラの作成に失敗");
        _swr = swr;
        FFmpegLoader.Check(ffmpeg.swr_init(_swr), "リサンプラの初期化に失敗");
    }

    /// <summary>
    /// GPU で YUV に変換して渡せるときの形式 (エンコーダの形式が 8 ビットの NV12 か YUV420P で、大きさを変えないとき)。
    /// 色の式は BGRA から変換するときと同じ (高さ 720 以上は BT.709、それより小さければ BT.601。リミテッドレンジ)。設計書 22.58。
    /// </summary>
    public (YuvLayout Layout, bool Bt709)? GpuConversionTarget
    {
        get
        {
            if (_venc == null || _venc->width != _width || _venc->height != _height) return null;
            bool bt709 = _height >= 720;
            return _softwareFormat switch
            {
                AVPixelFormat.AV_PIX_FMT_NV12 => (YuvLayout.Nv12, bt709),
                AVPixelFormat.AV_PIX_FMT_YUV420P => (YuvLayout.Planar, bt709),
                _ => null,
            };
        }
    }

    /// <summary>
    /// GPU で変換済みの YUV の面 (GpuConversionTarget の形式) を、エンコーダに渡すフレームに写す。WritePreparedVideoFrame に渡すこと。
    /// </summary>
    public IntPtr PrepareVideoFrame(in YuvPlanes planes)
    {
        if (_venc == null) return IntPtr.Zero;
        var handle = TakePooledFrame();
        var frame = (AVFrame*)handle;
        int w = _venc->width, h = _venc->height;
        void Copy(IntPtr src, int srcStride, byte* dst, int dstStride, int rowBytes, int rows)
        {
            for (int y = 0; y < rows; y++)
                Buffer.MemoryCopy((byte*)src + (long)y * srcStride, dst + (long)y * dstStride, rowBytes, rowBytes);
        }
        Copy(planes.Y, planes.YStride, frame->data[0], frame->linesize[0], w, h);
        if (planes.Layout == YuvLayout.Nv12) Copy(planes.U, planes.UStride, frame->data[1], frame->linesize[1], w, h / 2);
        else
        {
            Copy(planes.U, planes.UStride, frame->data[1], frame->linesize[1], w / 2, h / 2);
            Copy(planes.V, planes.VStride, frame->data[2], frame->linesize[2], w / 2, h / 2);
        }
        return handle;
    }

    /// <summary>
    /// エンコーダに直接渡せる GPU 上のフレーム (VAAPI の NV12) を取れるか。取れるなら AllocateHardwareFrame で取り、
    /// DMA-BUF として GPU で描いてから PrepareHardwareFrame で渡す (CPU を通さない。設計書 22.58)。
    /// </summary>
    public bool AcceptsHardwareFrames => HardwareFrameKind != HardwareFrameKinds.None;

    /// <summary>エンコーダに直接渡せる GPU 上のフレームの種類 (VAAPI・CUDA・Direct3D 11 の NV12)。渡せなければ None。</summary>
    public HardwareFrameKinds HardwareFrameKind
    {
        get
        {
            if (!_uploadToHardware || _venc->hw_frames_ctx == null || _softwareFormat != AVPixelFormat.AV_PIX_FMT_NV12
                || _venc->width != _width || _venc->height != _height) return HardwareFrameKinds.None;
            return ((AVHWFramesContext*)_venc->hw_frames_ctx->data)->format switch
            {
                AVPixelFormat.AV_PIX_FMT_VAAPI => HardwareFrameKinds.Vaapi,
                AVPixelFormat.AV_PIX_FMT_CUDA => HardwareFrameKinds.Cuda,
                AVPixelFormat.AV_PIX_FMT_D3D11 => HardwareFrameKinds.D3D11,
                _ => HardwareFrameKinds.None,
            };
        }
    }

    /// <summary>CudaFrames・D3D11Device を指定したのに、GPU 上のフレームを使えないとき、その理由。</summary>
    public string? HardwareInputError { get; private set; }

    /// <summary>エンコーダのフレーム置き場から、GPU 上のフレームを 1 つ取る。取れなければ null (error に理由)。どのスレッドからでもよい。</summary>
    public HardwareFrame? AllocateHardwareFrame(out string? error)
    {
        error = null;
        if (!AcceptsHardwareFrames) { error = "エンコーダが GPU 上のフレームを受け取りません"; return null; }
        var f = ffmpeg.av_frame_alloc();
        int ret = ffmpeg.av_hwframe_get_buffer(_venc->hw_frames_ctx, f, 0);
        if (ret < 0) { ffmpeg.av_frame_free(&f); error = "GPU 側のフレームを確保できません: " + FFmpegLoader.ErrorText(ret); return null; }
        return new HardwareFrame(f, HardwareFrameKind);
    }

    // PrepareHardwareFrame で渡された GPU 上のフレーム (WritePreparedVideoFrame で見分ける)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte> _hardwareHandles = new();

    /// <summary>GPU で描き終えたフレーム (AllocateHardwareFrame で取ったもの) を引き取り、WritePreparedVideoFrame に渡せる形にする。</summary>
    public IntPtr PrepareHardwareFrame(HardwareFrame frame)
    {
        var f = frame.Detach();
        if (f == null) return IntPtr.Zero;
        _hardwareHandles[(IntPtr)f] = 0;
        return (IntPtr)f;
    }

    /// <summary>変換先のフレームを使い回しから取り出す (なければ作る)。</summary>
    private IntPtr TakePooledFrame()
    {
        if (_framePool.TryTake(out var handle)) return handle;
        var f = ffmpeg.av_frame_alloc();
        f->format = _vframe->format; f->width = _vframe->width; f->height = _vframe->height;
        FFmpegLoader.Check(ffmpeg.av_frame_get_buffer(f, 0), "フレームの確保に失敗");
        handle = (IntPtr)f;
        lock (_allFrames) _allFrames.Add(handle);
        return handle;
    }

    /// <summary>Width*Height*4 バイトの BGRA を 1 フレームとして書き込む。</summary>
    public void WriteVideoFrame(ReadOnlySpan<byte> bgra, int stride)
    {
        if (_venc == null) return;
        var frame = PrepareVideoFrame(bgra, stride);
        WritePreparedVideoFrame(frame);
    }

    // 変換済みのフレームの使い回し (変換と書き込みを別のスレッドで行うときに使う)
    private readonly System.Collections.Concurrent.ConcurrentBag<IntPtr> _framePool = new();
    private readonly List<IntPtr> _allFrames = new();

    /// <summary>
    /// BGRA (rgba が true なら RGBA) を、エンコーダに渡せる形式 (YUV など) に変換したフレームを返す。WritePreparedVideoFrame に渡すこと。
    /// 変換 (PrepareVideoFrame) と書き込み (WritePreparedVideoFrame) は、それぞれ 1 つのスレッドからなら、別々のスレッドで呼んでよい。
    /// RGBA は GPU で描いたフレーム用 (GPU の描画先の並びのまま読み戻せば、読み戻しで R と B を入れ替えずに済む)。
    /// </summary>
    public IntPtr PrepareVideoFrame(ReadOnlySpan<byte> bgra, int stride, bool rgba = false)
    {
        if (_venc == null) return IntPtr.Zero;
        if (rgba && _swsRgba == null) _swsRgba = CreateConverter(AVPixelFormat.AV_PIX_FMT_RGBA, out _swsRgbaThreaded);
        var sws = rgba ? _swsRgba : _sws;
        bool threaded = rgba ? _swsRgbaThreaded : _swsThreaded;
        var handle = TakePooledFrame();
        var frame = (AVFrame*)handle;
        fixed (byte* p = bgra)
        {
            if (threaded)
            {
                // 複数スレッドで変換する。描画したフレームは複製せず、解放しないバッファとして包んで渡す
                var src = ffmpeg.av_frame_alloc();
                try
                {
                    src->format = (int)(rgba ? AVPixelFormat.AV_PIX_FMT_RGBA : AVPixelFormat.AV_PIX_FMT_BGRA);
                    src->width = _width; src->height = _height;
                    src->buf[0] = ffmpeg.av_buffer_create(p, (ulong)bgra.Length, NoFree, null, 0);
                    src->data[0] = p; src->linesize[0] = stride;
                    int ret = ffmpeg.sws_scale_frame(sws, frame, src);
                    FFmpegLoader.Check(ret, "色変換に失敗");
                }
                finally { ffmpeg.av_frame_free(&src); }
            }
            else
            {
                var src = new byte*[4] { p, null, null, null };
                var strides = new int[4] { stride, 0, 0, 0 };
                ffmpeg.sws_scale(sws, src, strides, 0, _height, frame->data, frame->linesize);
            }
        }
        return handle;
    }

    /// <summary>PrepareVideoFrame で作ったフレームを書き込む (フレームは使い回しに戻る)。</summary>
    public void WritePreparedVideoFrame(IntPtr handle)
    {
        if (_venc == null || handle == IntPtr.Zero) return;
        var frame = (AVFrame*)handle;
        if (_hardwareHandles.TryRemove(handle, out _))
        {
            // GPU で描いた VAAPI・CUDA のフレーム: そのままエンコーダに渡す
            try
            {
                frame->pts = _videoPts++;
                Encode(_venc, _vst, frame);
            }
            finally { ffmpeg.av_frame_free(&frame); }
            return;
        }
        try
        {
            frame->pts = _videoPts++;
            if (!_uploadToHardware) { Encode(_venc, _vst, frame); return; }

            // VAAPI・CUDA: メモリ上のフレームを GPU 側のフレームへ送ってから、エンコーダに渡す
            var hw = ffmpeg.av_frame_alloc();
            try
            {
                FFmpegLoader.Check(ffmpeg.av_hwframe_get_buffer(_venc->hw_frames_ctx, hw, 0), "GPU 側のフレームを確保できません");
                FFmpegLoader.Check(ffmpeg.av_hwframe_transfer_data(hw, frame, 0), "GPU へフレームを送れません");
                hw->pts = frame->pts;
                Encode(_venc, _vst, hw);
            }
            finally { ffmpeg.av_frame_free(&hw); }
        }
        finally
        {
            // エンコーダが中身を参照し続けることがあるので、書き込める状態にしてから戻す
            ffmpeg.av_frame_make_writable(frame);
            _framePool.Add(handle);
        }
    }

    /// <summary>インターリーブのステレオ float を追記する。</summary>
    public void WriteAudio(ReadOnlySpan<float> samples)
    {
        if (_aenc == null) return;
        int frames = samples.Length / 2;
        int need = (_audioQueued + frames) * 2;
        if (_audioQueue.Length < need) Array.Resize(ref _audioQueue, Math.Max(need, _audioQueue.Length * 2));
        samples.CopyTo(_audioQueue.AsSpan(_audioQueued * 2));
        _audioQueued += frames;
        int offset = 0;
        while (_audioQueued - offset >= _audioFrameSize)
        {
            EncodeAudioChunk(offset, _audioFrameSize);
            offset += _audioFrameSize;
        }
        if (offset > 0)
        {
            Array.Copy(_audioQueue, offset * 2, _audioQueue, 0, (_audioQueued - offset) * 2);
            _audioQueued -= offset;
        }
    }

    private void EncodeAudioChunk(int offsetFrames, int frames)
    {
        FFmpegLoader.Check(ffmpeg.av_frame_make_writable(_aframe), "音声フレームを書き込めません");
        _aframe->nb_samples = frames;
        fixed (float* p = &_audioQueue[offsetFrames * 2])
        {
            byte* inPtr = (byte*)p;
            ffmpeg.swr_convert(_swr, _aframe->extended_data, frames, &inPtr, frames);
        }
        _aframe->pts = _audioPts;
        _audioPts += frames;
        Encode(_aenc, _ast, _aframe);
    }

    private void Encode(AVCodecContext* enc, AVStream* st, AVFrame* frame)
    {
        FFmpegLoader.Check(ffmpeg.avcodec_send_frame(enc, frame), "エンコードに失敗");
        while (true)
        {
            int ret = ffmpeg.avcodec_receive_packet(enc, _pkt);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF) break;
            FFmpegLoader.Check(ret, "エンコードに失敗");
            ffmpeg.av_packet_rescale_ts(_pkt, enc->time_base, st->time_base);
            _pkt->stream_index = st->index;
            FFmpegLoader.Check(ffmpeg.av_interleaved_write_frame(_oc, _pkt), "書き込みに失敗");
        }
    }

    /// <summary>残りを書き出してファイルを閉じる。</summary>
    public void Finish()
    {
        if (_finished || !_headerWritten) return;
        _finished = true;
        if (_aenc != null)
        {
            if (_audioQueued > 0)
            {
                // 最後の端数。フレームサイズ固定のエンコーダには無音を足して渡す
                bool variable = (_aenc->codec->capabilities & ffmpeg.AV_CODEC_CAP_VARIABLE_FRAME_SIZE) != 0;
                int frames = _audioQueued;
                if (!variable && _aenc->frame_size > 0)
                {
                    Array.Clear(_audioQueue, frames * 2, Math.Min(_audioQueue.Length, _audioFrameSize * 2) - frames * 2);
                    frames = _audioFrameSize;
                }
                EncodeAudioChunk(0, frames);
                _audioQueued = 0;
            }
            Encode(_aenc, _ast, null);
        }
        if (_venc != null) Encode(_venc, _vst, null);
        ffmpeg.av_write_trailer(_oc);
    }

    public void Dispose()
    {
        foreach (var h in _hardwareHandles.Keys) { var f = (AVFrame*)h; ffmpeg.av_frame_free(&f); }
        _hardwareHandles.Clear();
        if (_vframe != null) { var f = _vframe; ffmpeg.av_frame_free(&f); _vframe = null; }
        lock (_allFrames)
        {
            foreach (var h in _allFrames) { var f = (AVFrame*)h; ffmpeg.av_frame_free(&f); }
            _allFrames.Clear();
        }
        if (_aframe != null) { var f = _aframe; ffmpeg.av_frame_free(&f); _aframe = null; }
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
        if (_swsRgba != null) { ffmpeg.sws_freeContext(_swsRgba); _swsRgba = null; }
        if (_swr != null) { var s = _swr; ffmpeg.swr_free(&s); _swr = null; }
        if (_venc != null) { var c = _venc; ffmpeg.avcodec_free_context(&c); _venc = null; }
        if (_hwDevice != null) { var d = _hwDevice; ffmpeg.av_buffer_unref(&d); _hwDevice = null; }
        if (_aenc != null) { var c = _aenc; ffmpeg.avcodec_free_context(&c); _aenc = null; }
        if (_oc != null)
        {
            if ((_oc->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0 && _oc->pb != null) ffmpeg.avio_closep(&_oc->pb);
            ffmpeg.avformat_free_context(_oc); _oc = null;
        }
    }

    /// <summary>この環境の FFmpeg で使えるエンコーダか。</summary>
    public static bool IsEncoderAvailable(string name) =>
        FFmpegLoader.EnsureLoaded() && ffmpeg.avcodec_find_encoder_by_name(name) != null;
}
