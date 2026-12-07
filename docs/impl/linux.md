# 実装記録: Linux 固有 (arm64・VAAPI・V4L2 など)

[設計書](../DESIGN.md) 22 章 (実装状況) のうち、Linux の arm64、ARM の GPU 描画と V4L2、Linux 向けの高速化 (VAAPI・画面と共有するプレビューなど)。
節の番号は 22 章の通し番号のまま (ソースコードのコメントが「設計書 22.NN」で参照している)。番号から探すときは [CLAUDE.md](../../CLAUDE.md) の索引を使う。

## この文書の節

- [22.36 Linux の arm64](#2236-linux-の-arm64)
- [22.37 ARM の GPU 描画と V4L2 でのデコード](#2237-arm-の-gpu-描画と-v4l2-でのデコード)
- [22.55 Linux の高速化 (画面と共有するプレビュー・VAAPI のエンコード・ReadyToRun)](#2255-linux-の高速化-画面と共有するプレビューvaapi-のエンコードreadytorun)
- [22.56 Linux の高速化 (その 2): FFmpeg の GPU 機能の明示・待機中に起きない・音声を float で・GPU の一覧](#2256-linux-の高速化-その-2-ffmpeg-の-gpu-機能の明示待機中に起きない音声を-float-でgpu-の一覧)
- [22.59 Linux の高速化 (その 3): 使わないストリームを読まない・サムネイル・再生の時計](#2259-linux-の高速化-その-3-使わないストリームを読まないサムネイル再生の時計)
- [22.60 Linux の高速化 (その 4): CPU のプレビューの表示・再生中の解像度・スケッチ](#2260-linux-の高速化-その-4-cpu-のプレビューの表示再生中の解像度スケッチ)

---

### 22.36 Linux の arm64

Linux の arm64 (aarch64) にも、x64 と同じ作り (CPU で描画・デコード、FFmpeg 9 を同梱) で対応する。コードは変えずに、ビルド・テスト・配布物の作り方を arm64 でも回す。

| 項目 | 内容 |
|---|---|
| コード | 変更なし。SIMD は `Vector128`/`Vector256` (機種に依存しない API) で書いてあり、arm64 では `Vector256` が速く動かないので `Vector128` (NEON) の処理になる。SkiaSharp・HarfBuzzSharp は linux-arm64 のライブラリが NuGet に入っている。`FFmpegLoader` は `/usr/lib/aarch64-linux-gnu` も探す |
| CI (`ci.yml`) | `test` の job を `ubuntu-24.04` と `ubuntu-24.04-arm` (GitHub の arm64 ランナー。エミュレーションなし) の 2 つで流す。FFmpeg のキャッシュはアーキテクチャごとに分ける (`runner.arch` をキーに入れる) |
| 配布物 (`package.yml`) | `linux` の job (x64・arm64): FFmpeg を作って同梱 → 同梱したライブラリが同梱のものを参照していること (`ldd`) → 同梱の FFmpeg だけでテストの一部 → 発行して tar.gz → AppImage。`flatpak` の job (x64・arm64): その CPU のランナーに flatpak-builder と Freedesktop 25.08 を入れ、`packaging/flatpak/build.sh --bundle` をそのまま実行する。入れたアプリの中に FFmpeg 9 と、その CPU 向けの本体があることを確かめる。flatpak-github-actions のコンテナは、入っている SDK の更新に失敗する (Invalid cross-device link) ので使わない |
| AppImage | `packaging/appimage/build.sh [x64\|arm64]`。省くとこの PC のアーキテクチャ。FFmpeg を同梱するので、ほかのアーキテクチャを指定したら、発行の前に止める。CI では appimagetool を FUSE なしで動かす (`APPIMAGE_EXTRACT_AND_RUN=1`) |
| Flatpak | `packaging/flatpak/build.sh [--bundle] [--arch x64\|arm64]`。省くとこの PC のアーキテクチャ。マニフェストには変数を書けないので、発行したものを決まった場所 (`artifacts/flatpak/publish`) に写して、マニフェストはそこから入れる。バンドルの名前は `video-builder-<arch>.flatpak` |

Flatpak の build.sh とマニフェストで、入れるものの場所が食い違わないことを、テスト (`PackagingTests`) で確かめる。

CI の arm64 で分かったこと: 書き出しの拡大を Skia の bicubic と比べるテストで、Skia の側が x64 と違う絵になる (暗い色が 0 に切られる透明との境目で、最大 9 の差。3 より大きい差は全体の 0.01%)。自前の拡大の絵は x64 と同じだった (いちばん差の大きい画素で比べた)。arm64 では、このテストの許す差を広げ、代わりに大きな差の数を 0.02% までに抑える。

注意すること:
- arm64 の実機 (Raspberry Pi 5 など) での動作は、まだ確かめていない (22.4)。確かめるのは CI のランナー (Ubuntu 24.04) の上で、テストと、配布物を作れることまで。
- ARM の GPU 描画と V4L2 でのデコード → [22.37](#2237-arm-の-gpu-描画と-v4l2-でのデコード)。
- GitHub の arm64 ランナーは、公開リポジトリでは無料。非公開にすると、有料のランナーになる。

---

### 22.37 ARM の GPU 描画と V4L2 でのデコード

Linux の arm64 ([22.36](#2236-linux-の-arm64)) で、ARM の SoC の GPU (V3D・Mali・Adreno など) での描画と、V4L2 の装置での動画のデコード・エンコードを使えるようにする。

| 項目 | 内容 |
|---|---|
| GPU 描画 | 作りは x64 と同じ (EGL のデバイスを 1 つずつ開き、OpenGL ES 3 → 2 の順にコンテキストを作る)。ARM の GPU は名前で区別しないので、優先度は「その他の GPU」(10)。ソフトウェア (llvmpipe) より優先する |
| レンダーノード | EGL がレンダーノードを教えないとき、`/sys/class/drm/cardN/device/drm/renderD*` (同じ装置の下) から探す。これまでは「card N ↔ renderD(128+N)」と推測していたが、ARM の SoC では画面を出す装置 (vc4・rockchip-drm など) と GPU (v3d・panfrost など) が別の DRM デバイスで、番号の対応が外れる。sysfs が読めないときだけ、番号で推測する |
| 二重に並ぶ GPU | 画面を出すだけの装置 (レンダーノードがない) の EGL のデバイスも、実際には GPU で描くので、同じ GL_RENDERER が 2 つ並ぶ。レンダーノードのある、同じ名前の GPU があれば、ない方を一覧から外す |
| デコード (V4L2 M2M) | Linux では、hwaccel (CUDA・VAAPI) のあとに、FFmpeg の V4L2 M2M のデコーダ (`h264_v4l2m2m`・`hevc_v4l2m2m`・`vp9_v4l2m2m` など) を試す。hwaccel ではなく別のデコーダで、デコードしたフレームはふつうのメモリにある (GPU 上の形式は NONE) ので、`VideoReader`・プロキシの作成はそのまま扱える。デコーダは `/dev/video*` からデコードできる装置を探す。開けなかったデコーダは覚えて、2 回目からは試さない |
| arm64 の CUDA | NVIDIA の装置 (`/dev/nvidiactl`) がなければ試さない (ARM の SoC では失敗するだけで、環境設定にも使えない NVDEC の行が出ていた)。DGX Spark・Grace など NVIDIA の GPU を積んだ ARM64 の機械や、描画に NVIDIA を選んだときは x64 と同じ。VAAPI は ARM64 の機械に AMD の GPU を挿したときに使えるので残す。V4L2 を先にはしない (CUDA・VAAPI のフレームは GPU 上のまま描画に渡せるが、V4L2 のフレームはふつうのメモリにある) |
| 指定 | `VIDEO_BUILDER_HWDEC=v4l2m2m` で V4L2 だけを試す。ほかの種類 (`vaapi` など) を指定したら V4L2 は試さない |
| 表示 | 環境設定 > 動画のデコード に、V4L2 の行 (FFmpeg にデコーダがあるか・開けたもの「使用中」・開けなかった理由) を出す |
| エンコード | `h264_v4l2m2m` に加えて `hevc_v4l2m2m` を候補にした。使えるかは、これまでどおり開いてみて確かめる (`HardwareEncoders.Probe`) |
| FFmpeg | `--enable-v4l2-m2m` は Linux で自動で有効になる (linux/videodev2.h があれば)。CI で、読み込んだ FFmpeg に `h264_v4l2m2m` などがあることを確かめる |
| 実機の確認 | `tools/arm-check.sh` で、DRM デバイスとドライバ・レンダーノード・EGL・V4L2 の装置を表示する (何も変えない)。出力の最後に、アプリで見るところを出す |

使えないもの:
- ステートレスの V4L2 デコーダ (Raspberry Pi 5 の HEVC、Rockchip の rkvdec・hantro、Allwinner の cedrus など。`/dev/media*` と組で使う) は、FFmpeg の本体に入っていないので使えない。これらの SoC ではソフトウェアでデコードする。Raspberry Pi 5 には H.264 のデコーダがなく (CPU でデコードする前提)、エンコーダもない。
- Rockchip の MPP (`h264_rkmpp`)・Jetson の NVMPI も FFmpeg の本体にない。
- Flatpak: サンドボックスに入れる装置は `--device=dri` (GPU) だけで、`/dev/video*` は入らない。Flatpak には V4L2 の装置だけを許す設定がなく、`--device=all` は広すぎるので既定にはしない。使うときは `flatpak override --user --device=all io.github.kimu1109.video_builder.VideoBuilder`。AppImage・tar.gz では使える。

確かめたこと: CI (x64・arm64 のランナー。GPU も V4L2 の装置もない) で、V4L2 を試してからソフトウェアに戻り、絵が同じこと。sysfs の探し方と、二重に並ぶ GPU を外すこと (テスト用に作ったフォルダで)。**実機ではまだ確かめていない** (22.4)。

**実機で確かめること**:

| 機種の例 | GPU 描画 | デコード | エンコード |
|---|---|---|---|
| Raspberry Pi 4 (V3D 4.2・bcm2835-codec) | V3D で描けるか。CPU 描画より速いか | `h264_v4l2m2m` (ステートフル) で使えるはず | `h264_v4l2m2m` |
| Raspberry Pi 5 (V3D 7.1) | 同上。画面を出す装置 (vc4) と GPU (v3d) が別の DRM デバイス | H.264 は CPU、HEVC はステートレスなので使えない | なし |
| Rockchip RK3588 など (Mali-G610・Panfrost) | Panfrost で描けるか | ステートレスなので使えない | (ベンダーのカーネルなら MPP。使えない) |
| Qualcomm (Adreno・Freedreno・venus) | Freedreno で描けるか | `h264_v4l2m2m`・`hevc_v4l2m2m` | `h264_v4l2m2m`・`hevc_v4l2m2m` |

---

### 22.55 Linux の高速化 (画面と共有するプレビュー・VAAPI のエンコード・ReadyToRun)

Linux でのパフォーマンスの見直しで挙げた改善のうち、変更の範囲が狭い 4 つを入れた。

| 手法 | 内容 |
|---|---|
| 画面と共有するプレビューでも YUV のまま GPU へ | Linux の画面の描画 (Avalonia の GLX) と共有するコンテキストはデスクトップの OpenGL なので、OpenGL ES 3 だけに限っていた YUV の変換 ([22.52](rendering-gpu.md#2252-gpu-と-cpu-の間の受け渡しを減らす-linux-の-gpu-描画)) が使われず、いちばん速いはずの共有のプレビューで、毎フレーム CPU で YUV → BGRA に変換していた。`GlFunctions` がデスクトップの OpenGL 3.0 以上も受け付け、シェーダの先頭の版の指定だけを付け替える (OpenGL ES 3 は `#version 300 es`、OpenGL 3.3 以上は `#version 330 core`、3.0〜3.2 は `#version 130`。本文はどれでも同じ意味になる書き方) |
| 共有のプレビューで毎フレーム GPU を待たない | 以前は描き終えるたびに GPU の処理が全部終わるまで待っていた (`Flush(submit, synchronous)`。実質 `glFinish`)。GL ではフェンス (`glFenceSync`) を置いて待たずに次のフレームを組み立て、GPU に渡す直前か、次に描くものがなくなったときに前のフレームのフェンスを待って画面に渡す (`PreviewService.PresentPending`)。GPU がフレーム N を描く間に CPU がフレーム N+1 を組み立てられる。画面の描画が読む前に GPU の処理が終わっていることは同じ。待てなかったとき (1 秒) は以前どおり全部待つ。テクスチャは最大 4 枚 (画面に出ている・出す途中・GPU を待っている・描いている)。描画の時間 (パフォーマンスチェック) は、組み立てと GPU に渡す時間に、フェンスを待った時間を足したもの。環境変数 `VIDEO_BUILDER_SHARED_PREVIEW_FENCE=0` で以前どおり。Windows (Direct3D 11 の共有テクスチャ) にも [22.64](windows-macos.md#2264-windows-の高速化-共有のプレビューで待たないreadytorunffmpeg-の-gpu-機能の明示) で入れた |
| VAAPI のエンコードを、選んだ GPU で | 以前は既定のデバイス → `renderD128` → `renderD129` の順に決め打ちで開いていたので、外付けの AMD の GPU を選んでいても CPU 内蔵の GPU でエンコードすることがあった。デコードと同じく、描画に選んだ GPU のレンダーノード (`HardwareDecoding.DevicePath`) を先に試す (`VideoEncoderSetup.VaapiDeviceCandidates`)。NVIDIA を選んだときは指定なし (NVENC を使う) |
| Flatpak・tar.gz も ReadyToRun | AppImage (`packaging/appimage/build.sh`) だけ ReadyToRun で発行していた。Flatpak と tar.gz が使う `packaging/publish-all.sh` でも、Linux 向け (`linux-*`) は ReadyToRun にする。Windows 向けは [22.64](windows-macos.md#2264-windows-の高速化-共有のプレビューで待たないreadytorunffmpeg-の-gpu-機能の明示) で入れた。macOS 向けは変えていない |

#### 確かめたこと

Mesa のソフトウェアの GL (llvmpipe) と Xvfb で確かめた。

- デスクトップの OpenGL での YUV の変換: テストでは GLX の代わりに、EGL でデスクトップの OpenGL のコンテキスト (コア プロファイル 3.3 と互換プロファイル) を作って `GpuContext.FromExternal` で包む (`DesktopGlContext`)。面を直接作って sws と比べると、YUV420P・YUVJ420P・NV12・YUV422P・YUV444P (37x23) で最大 3 (OpenGL ES 3 と同じ)。x264 の動画を CPU 描画と比べて平均の差 0.95・最大 3 (`GpuTransferTests`)。GL_VERSION の読み方 (`GlFunctions.ParseVersion`) もテストする
- 実際のアプリ: Xvfb の上で Avalonia の画面の描画を GLX (llvmpipe) にして (検証用に llvmpipe の除外を外して起動)、`VIDEO_BUILDER_SHARED_PREVIEW=1` で 1080p の動画を再生し、画面と共有したまま YUV のまま GPU へ送っていること (CPU での変換が 0 回) を確かめた。止めたときの画面は、フェンスありとなしで同じ (差 0)、読み戻して出したものとは RMSE 0.0002 (拡大縮小の補間の分)
- フェンスの速さ: llvmpipe では効果が出ない。重いシーン (1080p の動画にレンズブラー・グロー、ぼかした図形 6 つ) を 15 秒再生して描けたフレームは、フェンスありで 120・119、なしで 122・119 (差は誤差の範囲)。llvmpipe では、組み立てを終えたあとの GPU の処理が 1 フレーム約 128 ms のうち約 4 ms しかなく、重ねて縮む分がほとんどないため。実際の GPU では、組み立ての間に GPU が描くので、GPU の処理の時間の分だけ縮むはず (未計測)
- VAAPI のデバイスの順番 (`GpuSelectionTests.Vaapi_encoding_opens_the_chosen_gpu_first`)。この環境には VAAPI の GPU がないので、実際のエンコードは確かめていない
- ReadyToRun: `publish-all.sh linux-x64` で発行したアセンブリが ReadyToRun になっていること (PE の ManagedNativeHeader)。起動の時間は下の表
- テストすべて (Xvfb の上で、CI と同じ流し方): VideoBuilder.Tests 518 件・VideoBuilder.App.Tests 104 件が通った

起動の時間 (`--startup-time`。プロセスの開始からウィンドウが出るまで。Xvfb、4 コアの VM で 4 回ずつ):

| 発行のしかた | 起動 | ランタイムと Avalonia の起動 | ウィンドウ作成 | 表示まで |
|---|---|---|---|---|
| ReadyToRun なし (以前の Flatpak・tar.gz) | 1127〜1173 ms | 371〜387 ms | 263〜303 ms | 428〜437 ms |
| ReadyToRun (今の Flatpak・tar.gz・AppImage) | 639〜660 ms | 228〜251 ms | 129〜132 ms | 212〜216 ms |

**実際の GPU での速さは測れていない** (開発環境に GPU がない)。

---

### 22.56 Linux の高速化 (その 2): FFmpeg の GPU 機能の明示・待機中に起きない・音声を float で・GPU の一覧

| 手法 | 内容 |
|---|---|
| FFmpeg の GPU 機能を明示する | Linux 向けの FFmpeg (`packaging/ffmpeg/build.sh` の `LINUX_FLAGS` と Flatpak のマニフェスト) で `--enable-vaapi --enable-libdrm --enable-v4l2-m2m --enable-ffnvcodec --enable-nvdec --enable-nvenc` を指定する。以前は configure の自動検出に任せていたので、開発用パッケージ (libva-dev・libdrm-dev・libffmpeg-nvenc-dev など) が足りないと、黙って GPU でのデコード・エンコードなしで作られていた。今は足りなければ configure が失敗する。libdrm は、VAAPI のフレームを DMA-BUF として取り出すのに要る (22.52 の残り)。Flatpak と同じ設定であることはテストで確かめる (`PackagingTests`) |
| ドロップの受け取り口が待機中に起きない | `XdndDropTarget` のイベントのスレッドは、終了の指示を確かめるために 100ms ごとに起きていた (何もしなくても 1 秒に 10 回)。X の接続と eventfd を一緒に待ち、終了のときは eventfd に書いて起こす。eventfd が作れなければ以前どおり。何もないときに 1 秒間で起きた回数が 9 回 → 0〜2 回になることをテストで確かめる (`/proc/self/task/*/status` の `voluntary_ctxt_switches`) |
| 音声を float のまま OpenAL へ | OpenAL が `AL_EXT_FLOAT32` に対応していれば (OpenAL Soft にはある)、ミックスした float をそのまま渡す。16 ビットの整数への変換がなくなり、小さな音の細かさも落ちない。再生中に確かめる間隔も、4ms ごとから、バッファ 1 つを鳴らす時間の 1/4 (48kHz で 10ms) ごとにした (バッファは 4 つ積むので途切れない)。環境変数 `VIDEO_BUILDER_AUDIO_FLOAT=0` で以前どおり 16 ビット |
| GPU の一覧で Skia を作らない | GPU の一覧を作るとき、GPU ごとに Skia の GPU コンテキストまで作っていた。名前 (GL_RENDERER) を読むだけなので、EGL のコンテキストだけにする |

#### 確かめたこと

- FFmpeg: `LINUX_FLAGS` を付けて configure が通り、VAAPI・libdrm・V4L2 M2M・NVDEC・NVENC が有効になる (Ubuntu 24.04)。Flatpak のビルドは CI で確かめる
- 音声: OpenAL Soft の wave 出力 (`ALSOFT_CONF` で `drivers=wave`) に 440Hz・振幅 0.25 の正弦波を 1 秒流し、書き出された音を正弦波と比べた。float でも 16 ビットでも正しく出る (差の最大 0.0013。float は振幅がちょうど 0.25、16 ビットは 0.24997)。実際の音声デバイスでは確かめていない
- GPU の一覧: llvmpipe しかない環境では差が出ない (列挙 49 → 42 ms、Skia の初期化が開くときに移る分、合計は同じ)。GPU が 2 枚以上あると、選ばない GPU の分の Skia の初期化がなくなる (未計測)
- テストすべて (Xvfb の上で、CI と同じ流し方): VideoBuilder.Tests 519 件・VideoBuilder.App.Tests 105 件が通った

#### しなかったこと

- GPU の一覧を覚えておく (起動のたびに GPU を開かない): GPU の名前 (GL_RENDERER) にはドライバや LLVM の版が入ることがあり (例: AMD の "(radeonsi, navi23, LLVM 17.0.6, DRM 3.54, ...)")、覚えた名前が古くなると、画面の GPU と同じかの判定 (22.28) を間違えて画面との共有が止まる。ドライバの更新を確実に見分ける方法がないので、入れていない。ハイブリッドの GPU の PC では、選ばない外付けの GPU も起動のたびに開くので、その GPU が眠りから覚める

---

### 22.59 Linux の高速化 (その 3): 使わないストリームを読まない・サムネイル・再生の時計

Linux でのパフォーマンスの見直しで挙げた改善のうち、変更の範囲が狭い 3 つを入れた。

| 手法 | 内容 |
|---|---|
| 使わないストリームを読まない | 動画ファイルから音声だけを読むとき (`AudioReader`。再生中のミックス・波形)、映像のパケットまで読み込んで捨てていた。映像だけを読むとき (`VideoReader`・プロキシの作成) の音声も同じ。読むストリーム以外に `discard = AVDISCARD_ALL` を付ける (`FFmpegLoader.DiscardOtherStreams`)。MP4・MKV などでは、そのデータを読み飛ばす。高ビットレートの動画ほど、ディスクから読む量が減る。環境変数 `VIDEO_BUILDER_DISCARD_STREAMS=0` で以前どおり |
| サムネイルを速く | (1) ハードウェアデコードの設定にかかわらず、ソフトウェアでデコードする (`VideoReader(path, absoluteTime, allowHardware: false)`)。高さ 40 ピクセルの絵を少し取り出すだけなので、GPU のデコーダを開く時間とメモリへ写す時間の方が長い。参照されないフレームのデブロッキングも省く (プロキシの作成と同じ)。(2) 求めた時刻の 1 秒以内前にキーフレームがあれば、キーフレームだけをデコードしてそれを使う (`VideoReader.GetFrameNear`。`skip_frame = AVDISCARD_NONKEY`)。遠ければ、これまでどおりその時刻までデコードする。キーフレームだけをデコードしたあとは、参照するフレームが欠けているので、次は必ずシークし直す。(3) 作ったサムネイルをディスクに残す (`$XDG_CACHE_HOME/video-builder/thumbnail/`。ファイルのパス・大きさ・更新日時・時刻から名前を決める。波形と同じ考え方)。開き直したときに、動画をデコードし直さない |
| 再生の時計を画面の更新に合わせる | 再生中に今のフレームを進めるきっかけが、8ms ごとの `DispatcherTimer` だけだった (1 秒に 125 回 UI スレッドを起こし、画面の更新の間隔とずれるので、フレームの間隔が不揃いになりうる)。プレビューを表示しているウィンドウの `TopLevel.RequestAnimationFrame` で、画面の更新ごとに進める (`PreviewService.FrameClock`。`PreviewView` が付け外しのときに設定する)。画面が更新されないとき (最小化など) にも末尾で止まれるよう、タイマーも 100ms ごとに残す。ウィンドウがないときは、以前どおり 8ms ごと。時刻は、これまでどおり音声の再生位置で決める。環境変数 `VIDEO_BUILDER_PLAYBACK_TIMER=1` で以前どおりタイマーだけ |

#### 確かめたこと

4 コアの VM (GPU なし)、FFmpeg 9 で確かめた。

- 使わないストリーム: 映像と音声の入った動画を読んで、捨てたパケットが 0 になる (`MediaTests.Readers_skip_the_streams_they_do_not_decode`。`VIDEO_BUILDER_DISCARD_STREAMS=0` では 60 になって失敗する)。30 秒・117MB の 1080p の動画 (音声付き) から音声を全部読む時間: 46〜55 ms → 29〜34 ms (ファイルはページキャッシュに乗った状態。ディスクから読むときは、読む量が映像の分だけ減る)
- サムネイル: キーフレームで足りるときはキーフレームの絵、足りないときはその時刻の絵、そのあと続けて読むフレームも、ふつうにデコードしたものと同じ (`MediaTests.Thumbnail_frames_use_a_nearby_keyframe_and_leave_later_frames_exact`)。ディスクに残したものを 2 回目に読み、元のファイルが変わったら作り直す (`UiTests.Thumbnails_are_kept_on_disk`)。速さ (1080p の動画から 2.9 秒おきに 11 枚、ソフトウェアデコード): GOP 1 秒の動画で 201〜208 ms → 64〜69 ms。GOP 8 秒の動画では、1 秒以内にキーフレームがないことが多いので、ほぼ同じ (1049〜1062 ms → 962〜1006 ms)。以前はハードウェアデコードが使えればそれで開いていたので、GPU のある PC ではデコーダを開く時間の分も縮むはず (未計測)
- 再生の時計: プレビューのウィンドウが時計になり、画面の更新で進んで末尾で止まる (`UiTests.Playback_is_driven_by_the_screen_updates_of_the_preview_window`)。これまでの再生のテストもそのまま通る。実際の画面でフレームの間隔が揃うかは、目で確かめていない

#### しなかったこと

- サムネイルのディスクのキャッシュに上限を付ける: 1 枚約 11KB (16:9 で 71x40) なので、波形と同じく上限なしにした
- 許すキーフレームの差を設定にする: タイムラインに出るのは 40 ピクセルの絵で、1 秒以内の違いはほとんど見分けられないので、決め打ち (`ThumbnailCache.KeyframeTolerance`)

---

### 22.60 Linux の高速化 (その 4): CPU のプレビューの表示・再生中の解像度・スケッチ

Linux でのパフォーマンスの見直しで挙げた改善のうち、進めやすいものを 5 つ試し、効果のあった 3 つを入れた。残りの 2 つは測ったうえで入れなかった (下の「しなかったこと」)。

| 手法 | 内容 |
|---|---|
| CPU のプレビューを、変わったときだけ画面の GPU へ送る | 画面と共有しないプレビュー (CPU 描画・読み戻し) では、画面を描き直すたびに (選択の枠を動かす・マウスを乗せるなど、フレームが変わっていなくても)、フレームの画像を作り直していたので、毎回画面の GPU へ送り直し (1080p で 8MB)、縮小表示のミップマップも作り直していた。フレームを画面の GPU のテクスチャにして持ち、フレームが変わったとき (またはミップマップが要るようになったとき) だけ送る (`PreviewService.UploadedFrame`)。送るのは画面の描画のスレッドで、フレームの置き場を押さえるのは送る命令を GPU に渡すまで。描き直すときは、フレームが変わったかを確かめる間だけ押さえる (以前は描き終えるまで押さえていたので、描画のスレッドが次のフレームと入れ替えるのを待たせていた)。環境変数 `VIDEO_BUILDER_PREVIEW_TEXTURE_CACHE=0` で以前どおり |
| 再生が間に合わないとき、再生中だけ解像度を下げる | プレビュー品質が自動のとき、再生中に描画がフレームの間隔に 3 回続けて間に合わなければ、再生中だけ縦横 1/2 (さらに 1/4 まで) で描く。間隔の 0.2 倍以内で描けるのが 30 回続いたら 1 段戻す (縦横 2 倍で描く画素は 4 倍になるため、余裕を見る)。止めたら元の大きさで描き直す (`PreviewService.NextPlaybackDivisor`)。環境設定 > 編集 の「再生が間に合わないときは、再生中だけ解像度を下げる」(既定でオン) と、環境変数 `VIDEO_BUILDER_ADAPTIVE_PLAYBACK=0` で切れる。プレビュー品質を「フル」「1/2」「1/4」に決めているときは変えない |
| CPU 描画のスケッチ | 毎フレーム、画像と同じ大きさの float の配列 3 つ (1080p で 8MB ずつ) を確保していたのを、使い回す (`ArrayPool`)。明るさの計算を複数スレッドで行う。縦の箱型のぼかしは、列ごとに縦にたどるとメモリを飛び飛びに読むので、列の帯ごとに行の順に読みながら列ごとの合計を足す (足す順番は同じなので、結果も同じ) |

#### 確かめたこと

4 コアの VM (GPU なし)、Xvfb、Mesa のソフトウェアの GL (llvmpipe) で確かめた。

- プレビューのテクスチャ: 同じフレームを描き直しても送り直さず、ミップマップが要る画質に変わったときと、フレームが変わったときだけ送る。描いた色も正しい (`UiTests.Preview_frame_is_sent_to_the_screen_gpu_only_when_it_changes`。画面の GPU の代わりに EGL のコンテキストに描く。`VIDEO_BUILDER_PREVIEW_TEXTURE_CACHE=0` では失敗する)。1080p のフレームを 960x540 に描き直す時間 (llvmpipe): 補間が軽いとき 2.2〜3.5 ms → 1.3〜1.4 ms、ミップマップを使うとき 5.2〜6.5 ms → 2.9〜3.5 ms。実際の GPU では、送る 8MB (PCIe) の分も縮むはず (未計測)
- 再生中の解像度: 判定のテスト (`UiTests.Playback_resolution_drops_when_frames_are_late_and_returns_when_they_are_fast`)。重いシーン (4K に大きなぼかしとスケッチ) を再生すると縮めて描き、止めると元の大きさで描き直す (`UiTests.Heavy_scene_is_played_at_a_lower_resolution_and_redrawn_in_full_when_stopped`。`VIDEO_BUILDER_ADAPTIVE_PLAYBACK=0` では失敗する)。1080p に大きなぼかしとスケッチをかけた 30fps のシーンを 5 秒再生して、出たフレーム: 21.0〜21.2 fps (1 フレーム 46〜47 ms) → 28.0〜28.4 fps (1/2 で 15 ms)
- スケッチ: 1920x1080 (色を残す・残さない) と 333x217 で、描いた絵が以前とバイト単位で同じ。1080p のシーン (図形・テキスト・スケッチ) の描画: 色を残さないとき 101〜138 ms → 51〜83 ms、色を残すとき 88〜110 ms → 62〜68 ms (3 回ずつ。ばらつきは VM の負荷)

#### しなかったこと

- 作業用のバッファに透過的ヒュージページを使う (`PixelPool` を 2MB の境目にそろえた mmap と `madvise(MADV_HUGEPAGE)` で確保する): 4K に大きなぼかし・グロー・スケッチをかけたシーンで、ページフォールトは約 18.2 万回 → 14.0 万回に減ったが、描画の時間は 202〜205 ms → 207〜227 ms、最初のフレームも 1222〜1397 ms → 1245〜1495 ms で、速くならなかった (バッファは使い回すので、フォールトは最初だけ)
- 動画デコーダのスレッドを、同時に開いている本数で割り振る: 1080p の動画 4 本を同時にデコードして、1 本 4 スレッド (今の 4 コアでの値) と 2 スレッドで、再生の 1 フレームは 4.6〜5.2 ms と 4.8〜5.1 ms (同じ)、シークは 70〜75 ms と 61〜63 ms、メモリは 268 MB と 205 MB。1 本だけなら 4 スレッドの方がはっきり速い (1.2 ms と 1.9 ms)。デコーダのスレッドの数は開いたあとに変えられず、開く順番で割り振りが変わってしまうので、差の小ささに見合わないと判断した
- 同じファイルを何度も開くときの解析 (`avformat_find_stream_info`) を覚えておく: 開く時間は MP4 で約 5 ms、WebM で約 9 ms、MPEG-TS でも約 23 ms と小さかったので入れていない
