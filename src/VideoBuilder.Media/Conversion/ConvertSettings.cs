namespace VideoBuilder.Media.Conversion;

/// <summary>映像・音声をどう扱うか。</summary>
public enum StreamMode { Convert, Copy, None }

/// <summary>映像の品質の指定方法。</summary>
public enum RateMode { Quality, Bitrate, FileSize }

/// <summary>画質の段階 (x264 の CRF に直して使う。ConvertCommand.QualityValue)。</summary>
public enum QualityLevel { Highest, High, Standard, Low, Lowest }

/// <summary>エンコードの速さ (遅いほど同じ画質で小さくなる)。</summary>
public enum EncodeSpeed { Fast, Normal, Slow }

/// <summary>出力先にもう同じ名前のファイルがあるとき。</summary>
public enum ExistingFile { Rename, Overwrite, Skip }

/// <summary>「動画の変換」ツールの設定。環境設定 (settings.json) にそのまま保存する。</summary>
public sealed class ConvertSettings
{
    /// <summary>出力の形式 (ConvertFormats.All の Id)。</summary>
    public string Format { get; set; } = "mp4";

    // ---- 映像 ----
    public StreamMode VideoMode { get; set; } = StreamMode.Convert;
    public string VideoCodec { get; set; } = "libx264";
    public RateMode RateMode { get; set; } = RateMode.Quality;
    public QualityLevel Quality { get; set; } = QualityLevel.Standard;
    public EncodeSpeed Speed { get; set; } = EncodeSpeed.Normal;
    /// <summary>映像のビットレート (kbps。RateMode.Bitrate のとき)。</summary>
    public int VideoBitrate { get; set; } = 4000;
    /// <summary>目標のファイルサイズ (MB。RateMode.FileSize のとき)。</summary>
    public double TargetSizeMB { get; set; } = 50;
    /// <summary>2 パスでエンコードする (ビットレート・ファイルサイズを指定したとき。対応しているエンコーダだけ)。</summary>
    public bool TwoPass { get; set; }
    /// <summary>
    /// H.264・H.265 は、使える GPU のエンコーダ (NVENC・Quick Sync・AMF・VideoToolbox・VAAPI・Media Foundation) で速く変換する。
    /// 同じ大きさならソフトウェア (x264・x265) より少し画質が落ちる。2 パスのときは使わない (GPU のエンコーダは 2 パスにできない)。
    /// </summary>
    public bool UseGpu { get; set; }
    /// <summary>ファイルサイズを指定したとき、ビットレートが足りなければ解像度を自動で下げる (ConvertCommand.Resolve)。</summary>
    public bool AutoDownscale { get; set; }
    /// <summary>
    /// 解像度。0 = 元のまま、正の数 = 短い辺をこの長さに (縦横比を保つ。元より大きくはしない)、-1 = Width × Height を指定。
    /// </summary>
    public int Resolution { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    /// <summary>Width × Height を指定したとき、縦横比を保って収める (余白は付けない)。</summary>
    public bool KeepAspect { get; set; } = true;
    /// <summary>フレームレート。0 = 元のまま。</summary>
    public double FrameRate { get; set; }
    /// <summary>回転 (0・90・180・270 度。時計回り)。</summary>
    public int Rotate { get; set; }
    public bool FlipHorizontal { get; set; }
    /// <summary>インターレースを解除する (yadif)。</summary>
    public bool Deinterlace { get; set; }

    // ---- 音声 ----
    public StreamMode AudioMode { get; set; } = StreamMode.Convert;
    public string AudioCodec { get; set; } = "aac";
    /// <summary>音声のビットレート (kbps。非可逆の形式だけ)。</summary>
    public int AudioBitrate { get; set; } = 192;
    /// <summary>サンプリング周波数 (Hz)。0 = 元のまま。</summary>
    public int SampleRate { get; set; }
    /// <summary>チャンネル数。0 = 元のまま、1 = モノラル、2 = ステレオ。</summary>
    public int Channels { get; set; }
    /// <summary>音量の調整 (dB)。</summary>
    public double VolumeDb { get; set; }
    /// <summary>音量をそろえる (ラウドネスの正規化。-16 LUFS)。</summary>
    public bool Normalize { get; set; }
    /// <summary>すべての音声トラックを残す (オフなら最初のトラックだけ)。</summary>
    public bool AllAudioTracks { get; set; }

    // ---- その他 ----
    /// <summary>字幕を残す (MKV・MP4・MOV)。</summary>
    public bool KeepSubtitles { get; set; } = true;
    /// <summary>タイトルなどの情報 (メタデータ)・チャプターを残す。</summary>
    public bool KeepMetadata { get; set; } = true;
    /// <summary>切り出しの開始 (秒)。0 なら先頭から。</summary>
    public double TrimStart { get; set; }
    /// <summary>切り出しの終了 (秒)。0 なら最後まで。</summary>
    public double TrimEnd { get; set; }

    // ---- 出力先 ----
    /// <summary>出力先のフォルダ。空なら元のファイルと同じフォルダ。</summary>
    public string OutputFolder { get; set; } = "";
    /// <summary>ファイル名の後ろに付ける文字 ("_converted" など)。</summary>
    public string Suffix { get; set; } = "";
    public ExistingFile Existing { get; set; } = ExistingFile.Rename;

    public ConvertSettings Clone() => (ConvertSettings)MemberwiseClone();
}
