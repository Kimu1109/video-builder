# 実装記録: メディア入出力・FFmpeg・配布物の同梱

[設計書](../DESIGN.md) 22 章 (実装状況) のうち、ハードウェアエンコード / デコード、プロキシ、ドロップ、FFmpeg 9、WebP / GIF、ライセンスと同梱物、OpenAL、動画の変換ツール、Flatpak (Flathub) のマニフェストと権限。
節の番号は 22 章の通し番号のまま (ソースコードのコメントが「設計書 22.NN」で参照している)。番号から探すときは [CLAUDE.md](../../CLAUDE.md) の索引を使う。

## この文書の節

- [22.11 ハードウェアエンコード](#2211-ハードウェアエンコード)
- [22.12 ハードウェアデコード](#2212-ハードウェアデコード)
- [22.13 プロキシ](#2213-プロキシ)
- [22.14 ほかのアプリからのファイルのドロップ](#2214-ほかのアプリからのファイルのドロップ)
- [22.31 FFmpeg 9 への移行](#2231-ffmpeg-9-への移行)
- [22.32 アニメーション WebP・GIF を動画として読む](#2232-アニメーション-webpgif-を動画として読む)
- [22.33 ライセンスと FFmpeg の同梱](#2233-ライセンスと-ffmpeg-の同梱)
- [22.80 OpenAL Soft (音声の再生) をどの配布物にも同梱する](#2280-openal-soft-音声の再生-をどの配布物にも同梱する)
- [22.81 「動画の変換」ツール (同梱の ffmpeg コマンドで、形式の変更・圧縮・音声の取り出し)](#2281-動画の変換ツール-同梱の-ffmpeg-コマンドで形式の変更圧縮音声の取り出し)
- [22.93 Flatpak をソースからビルドする (Flathub 向けのマニフェスト)](#2293-flatpak-をソースからビルドする-flathub-向けのマニフェスト)
- [22.94 Flatpak の権限 (ファイル・ネット) の見直し](#2294-flatpak-の権限-ファイルネット-の見直し)
- [22.95 Flathub に出す情報 (metainfo・表示名・MIME type)](#2295-flathub-に出す情報-metainfo表示名mime-type)
- [22.96 Flatpak の runtime を 26.08 に上げる](#2296-flatpak-の-runtime-を-2608-に上げる)

---

### 22.11 ハードウェアエンコード

出力ダイアログの「形式」に、そのマシンで使えるハードウェアエンコーダが自動で加わる
(例: 「MP4 (H.264 + AAC) - ハードウェア (NVENC)」)。使えるものがなければ何も増えない。

| 仕組み | エンコーダ | 対象 | フレームの渡し方 | 品質の指定 |
|---|---|---|---|---|
| NVENC | `h264_nvenc` `hevc_nvenc` `av1_nvenc` | NVIDIA | メモリ上のフレームをそのまま渡す | 品質一定 (`rc=vbr`, `cq`)、速度は `p1`〜`p7` |
| Quick Sync | `h264_qsv` `hevc_qsv` `av1_qsv` | Intel | 同上 | 品質一定 (ICQ, `global_quality`) |
| VAAPI | `h264_vaapi` `hevc_vaapi` `av1_vaapi` | Linux の Intel / AMD | GPU 上のフレームへ転送してから渡す。デバイスは描画に選んだ GPU のレンダーノードから開く ([22.55](linux.md#2255-linux-の高速化-画面と共有するプレビューvaapi-のエンコードreadytorun)) | 量子化値を固定 (`rc_mode=CQP`, `qp`) |
| AMF | `h264_amf` `hevc_amf` `av1_amf` | Windows の AMD | メモリ上のフレームをそのまま渡す | 量子化値を固定 (`rc=cqp`) |
| VideoToolbox | `h264_videotoolbox` `hevc_videotoolbox` | macOS | 同上 | ビットレート (品質の値から目安を計算) |
| V4L2 | `h264_v4l2m2m` | ARM ボードなど | 同上 | ビットレート (同上) |

- **検出**: FFmpeg に組み込まれているだけでは使えるとは限らない (GPU やドライバが必要)。
  そこで、小さな設定で実際にエンコーダを開いてみて、開けたものだけを選択肢に出す。結果は覚えておく。
- **品質の目盛り**: 出力ダイアログの「品質」は x264 の CRF と同じ 0〜51 のまま使い、エンコーダごとの指定に置き換える。
  同じ数値でも、ソフトウェア (x264) とはファイルの大きさや見た目が一致しない。
- **色変換**: BGRA → NV12 / YUV420P の変換は CPU で行う (ソフトウェアエンコードと同じ)。

**実機での確認**: NVIDIA GeForce RTX 4070 Laptop GPU (NVENC) で、問題なく高速に出力できることを確認した (2026-11-18)。
Intel / AMD (VAAPI)・Apple (VideoToolbox) などほかのエンコーダは未確認。
確認したのは、(1) 使えない環境で検出が「なし」になり、出力を試みても安全に失敗すること、(2) エンコーダごとの設定の組み立て、
(3) ソフトウェアエンコードが従来どおり動くこと、の 3 点。GPU のある環境でテストを実行すると、使えるエンコーダそれぞれで
短い動画を書き出して読み戻すテスト (`Usable_hardware_encoders_produce_a_readable_file`) が動く。

---

### 22.12 ハードウェアデコード

動画を開くとき、GPU でデコードできれば GPU を使い、できなければソフトウェアでデコードする。

| OS | 試す順番 |
|---|---|
| Linux | NVDEC (CUDA) → VAAPI (Intel / AMD) → V4L2 M2M。arm64 では、NVIDIA の装置 (`/dev/nvidiactl`) がなく、描画にも NVIDIA を選んでいなければ CUDA は試さない ([22.37](linux.md#2237-arm-の-gpu-描画と-v4l2-でのデコード)) |
| Windows | D3D11VA → NVDEC (CUDA) → DXVA2 (D3D11VA のフレームはメモリへ写さずに描画へ渡せるので先に。[22.65](windows-macos.md#2265-windows-の-gpu-上のフレームの受け渡し-d3d11va-の取り込みエンコーダへ直接描く)。D3D11VA はその GPU で開く。`VIDEO_BUILDER_GPU_FRAMES=0` なら以前どおり NVDEC が先) |
| macOS | VideoToolbox |

- **仕組み**: FFmpeg の hwaccel を使う。デコーダに GPU のデバイスを渡し、出力形式を GPU 上の形式にする。
  表示するフレームだけをメモリへ写して (`av_hwframe_transfer_data`)、あとは従来どおり BGRA に変換する。
  シークの途中で読み飛ばすフレームは写さない。
- **デバイスの共有**: デバイスは種類ごとに 1 つだけ作り、すべての動画で共有する。開けなかった種類は覚えておき、2 回目からは試さない。
- **自動で戻る**: 次のどの場合も、ソフトウェアのデコーダに切り替えて同じ位置を取り出し直す。
  デバイスがない / その動画の形式に GPU が対応していない (開くとき) / デコードが途中で失敗した / GPU からフレームを写せない。
- **設定**: 環境設定の「動画のデコード」(自動 / ソフトウェアのみ)。変えると開いている動画を開き直す。
  環境変数 `VIDEO_BUILDER_HWDEC` で、試すデバイスを 1 つに絞れる (`vaapi` `cuda` など。`off` で使わない)。
- **確認方法**: テストでは、ソフトウェアでデコードしながら「ハードウェアで開いた」扱いにして途中で失敗させ、
  切り替え後も前後へのシークを含めてソフトウェアと同じフレームを返すことを確かめている
  (この確認で、切り替え直後に 1 つ前のフレームを返す不具合を見つけて直した)。

**実機での確認**: NVIDIA GeForce RTX 4070 Laptop GPU (NVDEC) で、問題なく高速にデコードできることを確認した (2026-11-18)。
Intel / AMD (VAAPI) などほかの方式は未確認。GPU のない環境では、自動的にソフトウェアになることを確認している。
NVDEC が使える PC でテストを流すと、次の 2 つは失敗する (2026-11-27)。テストが GPU のない環境を前提にしているためで、デコードの不具合ではない。
NVDEC の結果は NV12 で、ソフトウェアの結果 (YUV420P) とは sws の変換の経路が違うので、画素の値がわずかにずれる。
`VIDEO_BUILDER_HWDEC=off` を付ければ通るはず (未確認)。

- `HardwareDecodingTests.Without_a_gpu_auto_mode_decodes_in_software_with_identical_frames`: 自動で NVDEC が使われ、ソフトウェアと完全には一致しない (値の差 1)
- `GpuTransferTests.Yuv_frames_can_still_be_read_as_bgra`: 1/2 に縮めたときの差の平均が 2.30 で、許容 (2.0 未満。YUV420P で決めた値) を超える

また、GPU でデコードしても、フレームをメモリへ写す時間がかかるため、1080p 程度では速くならないこともある。
4K 以上や H.265 / AV1 など、CPU でのデコードが重い素材で効果が出るはず。
GPU 描画のときは、フレームをメモリへ写さずに GPU 上のまま使うようにした ([22.58](rendering-gpu.md#2258-ハードウェアデコードのフレームを-cpu-に写さない書き出しの色変換を-gpu-で))。4K の H.264 を描く時間が NVDEC で 11.5 → 6.0 ms、VAAPI で 18.8 → 10.4 ms になった。

---

### 22.13 プロキシ

重い動画 (4K・H.265 など) のかわりに、プレビューでだけ使う小さな動画 (プロキシ) を作る。出力には使わない。

| 項目 | 内容 |
|---|---|
| 形式 | MJPEG (すべてのフレームが単独で読める形式) を Matroska (.mkv) に入れる。どの位置へもすぐ移動できる。音声は入れない (元のファイルから読む) |
| 大きさ | 縦横 1/2 または 1/4 (環境設定)。画質は MJPEG の量子化 4 |
| 時刻 | 元の動画と同じ時刻の目盛りでフレームを書くので、プロキシと元の動画で同じ時刻に同じフレームが出る |
| 置き場所 | `$XDG_CACHE_HOME/video-builder/proxy/`。フォルダ名は「元のパス・大きさ・更新日時・縮小率」から決めるので、元の動画を書き換えると古いプロキシは使われない |
| 区切り | 元の動画を 20 秒ごとに区切り、別々のファイル (`00000.mkv`, `00001.mkv`, …) にする (22.25)。すべて書き終えたら印のファイル (`complete`) を置く。以前の版の 1 ファイルのプロキシ (`フォルダ名.mkv`) も、そのまま使う |
| 作るとき | 再生が重くなりそうな動画を読み込んだとき・それを含むプロジェクトを開いたときに自動で (環境設定で切れる。22.25)。タイムラインの右クリック「プロキシを作成」、ファイルメニュー「プロキシ > すべての動画のプロキシを作成」でも作れる |
| 作っている間 | 裏で 1 本ずつ作る。ツールバーに進み具合を出す。区切りができるたびに、その時刻からプレビューがプロキシに切り替わる |
| プレビューでの使い方 | 小さな絵を、元の動画と同じ大きさで描く (`Sprite.Scale`)。そのオブジェクトにフィルタがあるときは、ぼかしの範囲などがずれないよう、元の大きさに戻してからフィルタをかける |
| 壊れたプロキシ | 開けなければ元の動画を読む |

計測結果 (3840x2160・30fps・10 秒の H.264、1/2 プレビュー、4 コアの VM):

| | 再生 (1 フレーム) | 任意の位置へ移動 | 作成時間 | 大きさ |
|---|---|---|---|---|
| 元の動画 | 16.4 ms | 163.8 ms | – | 23.9 MB |
| 1/2 プロキシ | 4.4 ms | 18.0 ms | 2.6 秒 | 30.9 MB |
| 1/4 プロキシ | 1.6 ms | 4.7 ms | 2.2 秒 | 9.9 MB |

プラグイン API の互換性: `Sprite` に `Scale` を足したが、以前のコンストラクタ `Sprite(image, cx, cy)` も残しているので、作成済みのプラグインはそのまま動く。

---

### 22.14 ほかのアプリからのファイルのドロップ

ファイルマネージャなどからタイムラインへファイルをドラッグ&ドロップすると、落とした位置 (レイヤー・時刻) に置く。
複数のファイルは下のレイヤーへ順に置き、動画は音声と連結する。ドラッグ中は、置かれる行と時刻を色で示す。
タイムラインの外 (プレビューなど) に落としたときは、現在位置に置く。

| OS | 仕組み |
|---|---|
| Windows / macOS | Avalonia の DragDrop |
| Linux (X11・XWayland) | 自前の XDND 受け取り口 (`Platform/XdndDropTarget`) |

**Linux で自前にした理由**: 使っている Avalonia 11.3 の X11 版は、ほかのアプリからのドロップ (XDND) の受け取りに対応していない
(ドロップしても何も起きなかった)。そこで Avalonia とは別に X サーバーへつなぎ、見えない「代理ウィンドウ」を作って、
アプリのウィンドウに `XdndProxy` (ドロップのやり取りは代理と行ってほしいという目印) を付ける。
ドラッグ元 (GTK・Qt などのファイルマネージャ) は代理ウィンドウとやり取りするので、Avalonia を通さずに受け取れる。

- 受け付けるのは `text/uri-list` (ファイルの一覧) だけ。文字だけのドラッグは断る。
- X のエラー (ドラッグ元が途中で閉じられたなど) でアプリが終了しないよう、エラーの処理を差し替える。
  Avalonia 側の接続のエラーは、元の処理に回す。
- **確認方法**: テストの中で XDND の手順どおりに動く「ドラッグ元」を作り、仮想の X サーバー (Xvfb) 上でやり取りして、
  ファイルの一覧と位置を受け取れることを確かめている。また、実際のアプリを Xvfb 上で動かし、同じ方法でドロップして
  タイムラインに置かれることを画面で確認した。
- **確認できていないこと**: 実際のファイルマネージャ (Nautilus・Dolphin など) からのドロップと、Wayland 環境 (XWayland 経由) での動作。

---

### 22.31 FFmpeg 9 への移行

`FFmpeg.AutoGen` を 6.1.0.1 から **9.0.1.1** に上げ、FFmpeg 9 (libavcodec.so.63) を読み込むようにした。主な目的はアニメーション WebP の読み込み (FFmpeg 9.0 で追加)。ほかに、7.0〜9.0 で入った不具合・脆弱性の修正、VVC / MV-HEVC / APV / ProRes RAW の読み込み、D3D12VA・Vulkan・AMF まわりの改善が使えるようになる。

| 変更 | 内容 |
|---|---|
| エンコーダの対応形式 | `AVCodec.pix_fmts` / `sample_fmts` は 7.1 で非推奨、8.0 で削除された。代わりの `avcodec_get_supported_config` を使う (`CodecSupport`) |
| 拡大縮小の方式 | `ffmpeg.SWS_BILINEAR` などの定数が `SwsFlags` の列挙に移った。引数は int のままなので、キャストして渡す |
| 読み込むライブラリ | 探すファイル名をバインディングの `LibraryVersionMap` から決める (`libavcodec.so.63` / `avcodec-63.dll` / `libavcodec.63.dylib`)。見つからないときの文言も FFmpeg 9 にした |
| 音声のチャンネル | すでに新しい `AVChannelLayout` (`ch_layout`) を使っていたので、変更なし |

確かめたこと (FFmpeg 9.0.2 を ffmpeg.org のソースから共有ライブラリでビルドして使った):
- テストはすべて通る (VideoBuilder.Tests 194、VideoBuilder.App.Tests 45)。1 回目だけ `PreviewSpeedTests.A_clip_starting_soon_is_opened_ahead_and_the_cut_shows_the_same_frames` が落ちたが、単独で 5 回・全体でさらに 2 回流して再現しなかった。負荷が高いときに先読みが間に合わない、時間に依存するテスト。
- アニメーション WebP は `MediaInfo.Probe` で映像 (`webp_anim`、10 fps) として読める。

まだのこと:
- ~~アニメーション WebP を動画として扱う~~ → [22.32](#2232-アニメーション-webpgif-を動画として読む) で対応した。
- ~~配布物への同梱・Flatpak・ライセンスの表示~~ → [22.33](#2233-ライセンスと-ffmpeg-の同梱) で対応した。

---

### 22.32 アニメーション WebP・GIF を動画として読む

アニメーションする WebP・GIF を、動画オブジェクトとして読み込む。アニメーションしないものは、これまでどおり画像オブジェクトになる。

| 項目 | 内容 |
|---|---|
| 見分け方 | ファイルの先頭を読む (`AnimatedImageFiles`、Core)。WebP は拡張 (VP8X) チャンクのアニメーションの印、GIF は画像が 2 枚以上あるか。`ObjectFactory.DefinitionForFile` で使うので、タイムライン・シンプル編集のどちらから読み込んでも同じになる。動画オブジェクトのファイル選択でも選べる |
| 長さ | アニメーション WebP (`webp_anim`) は入れ物に長さが入っていないので、パケットを最後まで数えて求める (`AnimatedImageMedia.ScanDuration`)。GIF は FFmpeg が長さを出す |
| シーク | `webp_anim` はシークすると末尾まで進んでしまう (索引がない)。前へ戻るときや 2 秒より先へ飛ぶときは、ファイルを開き直して先頭からデコードする。小さなファイルなので速い |
| 透明な部分 | アニメーション画像 (`webp_anim` / `gif` / `apng`) のときだけ、`VideoReader` がアルファを掛けた BGRA を返し (`HasAlpha`)、描画は Premul として扱う。下のレイヤーが透けて見える。ほかの動画はこれまでどおり不透明 (アルファを掛ける処理が増えないように) |
| プロキシ | 作らない (`MediaInfo.IsAnimatedImage`)。小さく、MJPEG のプロキシにすると透明な部分がなくなるため |
| ループ | 動画オブジェクトの「ループ再生」をそのまま使える |

テスト (`AnimatedImageTests`): 素材は `tests/VideoBuilder.Tests/Assets` の 32x24・4 フレーム (左半分が赤→緑→青→黄、右半分が透明) の WebP (可逆) と GIF。どの順で取り出しても正しいフレームになること、透明な部分から下のレイヤー (白) が見えることを確かめる。描画を不透明のまま (`SKAlphaType.Opaque`) にすると、透明な部分が黒になってテストが落ちることも確かめた。

- アルファ付きの動画 (ProRes 4444・VP9 のアルファなど) の透明な部分は、まだ使っていない。必要になったら `HasAlpha` を広げる (4K ではアルファを掛ける処理の速さに注意)。

---

### 22.33 ライセンスと FFmpeg の同梱

| 項目 | 決めたこと |
|---|---|
| 本体のライセンス | **LGPL-3.0-or-later** (`COPYING.LESSER`・`COPYING`)。v2.1 にしないのは、同梱するアイコン (Material Symbols) が Apache-2.0 で、GPL/LGPL の v2 と両立しないため |
| 同梱する FFmpeg | **9.0.2 を libx264・libx265 入りで作る** (`--enable-gpl --enable-version3`。GPL-3.0-or-later のビルド)。ほかに libvpx・dav1d・Opus |
| 配布物のライセンス | GPL の FFmpeg と一緒に動く形で配るので、**全体を GPL-3.0-or-later の条件で配る**。本体のソースは LGPL-3.0-or-later のまま (GPL-3.0 と両立する) |
| 表示 | 「バージョン情報」に本体のライセンスと、読み込んだ FFmpeg のバージョン・ライセンス (`avcodec_license`) を出す。一覧は `THIRD_PARTY_NOTICES.md`。配布物には `licenses` に条文と FFmpeg の configure の設定を入れる |

FFmpeg の作り方は `packaging/ffmpeg/build.sh` にまとめた (バージョンと SHA-256 を固定して ffmpeg.org から取る)。CI・AppImage・開発用はこれを使う。

| 配布の形 | FFmpeg |
|---|---|
| AppImage | `build.sh --bundle` で、FFmpeg と、それが使うコーデックのライブラリ (x264・x265・libvpx・dav1d・Opus・libnuma) を `usr/bin/ffmpeg` に写す。RPATH を `$ORIGIN` にするので、`LD_LIBRARY_PATH` なしで互いを見つける。libc や GPU のドライバ (libva など) は利用者の環境のものを使う。FFmpeg はその PC 向けにしか作れないので、arm64 の AppImage は arm64 の PC で作る |
| Flatpak | ランタイムを **Freedesktop 25.08** に上げた (23.08 はサポート終了)。25.08 では ffmpeg-full 拡張がなくなったので、x264・x265・FFmpeg 9 をマニフェストのモジュールとしてソースから作り、`/app/lib` に入れる。libvpx・dav1d・Opus はランタイムのもの。OpenAL Soft は 1.24.3 に上げた (1.23.1 は 25.08 の CMake 4 で configure できず、1.25.0 は GCC 15 で C++ モジュールのビルドに失敗する) |
| CI | `build.sh --prefix ~/ffmpeg` で作り、`actions/cache` に入れる (build.sh が変わったら作り直す) |

Flatpak と `build.sh` で configure の設定・FFmpeg のソースが食い違わないことを、テスト (`PackagingTests`) で確かめる。

注意すること:
- GPL の求めに従い、配布物を公開するときは、同梱したものと同じバージョンのソース (video-builder・FFmpeg・x264・x265) を同じ場所から入手できるようにする (リリースに添付する)。
- プラグインは同じプロセスで動くので、GPL の FFmpeg を同梱した配布物と一緒に配るプラグインは、GPL-3.0 と両立するライセンスにする。
- H.264・H.265 には特許がある (著作権のライセンスとは別の話)。配布する国や方法によっては確認が要る。
- Windows・macOS 向けの FFmpeg の同梱 → [22.34](windows-macos.md#2234-windowsmacos-向けの-ffmpeg-の同梱)。

---

### 22.80 OpenAL Soft (音声の再生) をどの配布物にも同梱する

音声の再生は OpenAL (Silk.NET.OpenAL) で行うが、OpenAL Soft を同梱していたのは Flatpak だけだった。Windows には OpenAL が入っていないので、**Windows (x64・ARM64) では音が出なかった** (OpenAL を自分で入れた PC を除く)。macOS は OS の古い OpenAL (OpenAL.framework。float の形式 `AL_EXT_FLOAT32` がない) を、Linux の tar.gz・AppImage は利用者が入れた `libopenal1` を使っていた。

| 配布物 | 同梱するもの |
|---|---|
| Windows (x64・ARM64) | ソース (OpenAL Soft 1.24.3、Flatpak と同じ) から MSVC で作った `soft_oal.dll` (`packaging/openal/build-windows.ps1`)。Visual C++ の実行時ライブラリを中に入れる (`/MT`)。NuGet の Silk.NET.OpenAL.Soft.Native の `soft_oal.dll` は MSVCP140・VCRUNTIME140 を使うので、それが入っていない PC (入れたばかりの Windows など) では読み込めない。出力は WASAPI |
| Linux (tar.gz・AppImage) | NuGet の Silk.NET.OpenAL.Soft.Native 1.23.1 の `libopenal.so` (glibc 2.34 以降。出力は PulseAudio (PipeWire の PulseAudio 互換でも)・ALSA・JACK)。`libopenal1` を入れなくてよくなった |
| Flatpak | これまでどおりマニフェストで作るもの (1.24.3。PipeWire の出力もある)。発行したものに入る NuGet の `libopenal.so` は外す (取り違えないように) |
| macOS | NuGet の `libopenal.dylib` (使うのは OS の CoreAudio などだけ) |

Silk.NET は OpenAL Soft の名前 (`soft_oal.dll`・`libopenal.so`・`libopenal.dylib`) で探し、なければ OS の OpenAL の名前 (`OpenAL32.dll`・`libopenal.so.1`・OpenAL.framework) で探す。発行したものではアプリのフォルダに置くので、同梱のものを使う (Linux で `libopenal1` が入っていても、同梱のもの)。

#### 確かめ方 (`--report-audio`)

`video-builder --report-audio` は、音声の出力を開いて、開けたか・float で渡せるか・読み込んだ OpenAL のファイルを出力して終わる (`AudioReport`)。CI (`package.yml`) の `linux` (仮想の X サーバー)・`windows` (x64・ARM64) の job で、発行したものをこれで動かし、同梱の OpenAL Soft で音声の出力を開けることを確かめる。ランナーには音の装置がないので、OpenAL Soft の出力しない出力 (`ALSOFT_DRIVERS=null`) を使う。Windows は、`soft_oal.dll` が Visual C++ の実行時ライブラリを使わないこと (DLL の import) も確かめる。

手元 (Linux x64) で、発行したもの (`publish-all.sh linux-x64`) が `libopenal1` があってもなくても同梱の `libopenal.so` を使い、float で渡せることを確かめた。**実機の Windows・macOS で、実際に音が出ることは確かめていない**。

#### ほかに同梱しなくてよいもの (調べた結果)

- Windows: SkiaSharp・HarfBuzzSharp・ANGLE (`av_libglesv2.dll`) は、Visual C++ の実行時ライブラリを使わない (中に入っている)。FFmpeg が使う MSYS2 の DLL は `packaging/ffmpeg/build.sh --bundle` が参照をたどって同梱する。ICU (文字の扱い) は Windows 10 1903 以降の OS のものを使う
- Linux: SkiaSharp は `libfontconfig.so.1` を、.NET は ICU (`libicu`) を使う。どちらもデスクトップの Linux には入っているので、同梱しない。GPU のドライバと組で動く libva・libdrm・EGL は、利用者の環境のものを使う (これまでどおり)

---

### 22.81 「動画の変換」ツール (同梱の ffmpeg コマンドで、形式の変更・圧縮・音声の取り出し)

編集とは別に、手持ちの動画・音声を変換するだけの小さなツールを入れる。XMedia Recode を簡単にしたような画面で、**上にファイルの一覧、下に設定のタブ (形式・映像・音声・切り出し・その他)、その下に出力先**を置く。何個でもまとめて変換できる。

| 開き方 | |
|---|---|
| メニュー | 「ツール」→「動画の変換 (形式・圧縮・音声の取り出し)...」 |
| 単独で | `video-builder --converter [ファイル・フォルダ...]` (編集画面を出さない)。Linux のデスクトップのアイコンの右クリック (`.desktop` の `Actions`) からも |

#### 変換は ffmpeg コマンドで行う

アプリの中から FFmpeg のライブラリ (FFmpeg.AutoGen) で変換を組むこともできるが、形式・コーデックの組み合わせ、字幕・チャプター・メタデータ、フィルター (縮小・回転・パレットの GIF・ラウドネスの正規化)、2 パスなどを全部作り直すことになる。ffmpeg コマンドなら、これらが揃っていて、壊れたファイルなどへの対処も済んでいる。そこで、FFmpeg を作るときにできる `ffmpeg`・`ffprobe` コマンドも配布物に同梱し (これまでは同梱していなかった)、ツールはそれを子プロセスで動かす。

- `packaging/ffmpeg/build.sh --bundle`: ライブラリと同じ `ffmpeg` フォルダに `ffmpeg`・`ffprobe` を写す。Linux は RPATH を `$ORIGIN`、macOS は参照先を `@loader_path` に書き換え、Windows は exe と同じフォルダの DLL が読まれる。どれも同梱のライブラリだけで動く (`package.yml` で確かめる)
- Flatpak: `--disable-programs` をやめて (`--disable-ffplay` だけ)、`/app/bin/ffmpeg` に入れる
- 探す順番 (`FFmpegTools`): `VIDEO_BUILDER_FFMPEG` (と、その隣の `bin`。開発用に `--prefix` へ入れたもの)、実行ファイルの隣の `ffmpeg` フォルダ、実行ファイルのフォルダ、`/app/bin` (Flatpak)、PATH
- MP3 を出せるように、FFmpeg に LAME (`--enable-libmp3lame`。LGPL) を足した。各 OS の CI で入れるパッケージにも足す

#### 作り

| | |
|---|---|
| `VideoBuilder.Media/Conversion/ConvertSettings` | 設定 (形式・映像・音声・切り出し・出力先)。環境設定 (`settings.json` の `Converter`) にそのまま保存し、次に開いたときも同じ設定にする |
| `ConvertFormats` | 形式 (MP4・MKV・WebM・MOV・AVI・MPEG-TS・GIF・音声だけの MP3・M4A・WAV・FLAC・Opus・Ogg・「音声をそのまま取り出す」) と、それぞれに入れられるコーデック、プリセット。この ffmpeg が持っていないエンコーダ (`ffmpeg -encoders`) は出さない。GPU のエンコーダは、書き出しと同じ `HardwareEncoders.FindAvailable` で使えると確かめたものだけを足す |
| `MediaProbe` | `ffprobe -print_format json` で長さ・ストリーム・回転・ジャケット画像などを調べる (なければライブラリの `MediaInfo`) |
| `ConvertCommand` | 設定と入力から ffmpeg の引数を組み立てる (テストしやすいよう、ここは純粋な関数) |
| `ConvertJob` | ffmpeg を動かし、`-progress pipe:1` の `out_time_us` から進み具合を出す。出力は `~名前.part.拡張子` に書いて、成功したら名前を変える (失敗・中止しても、上書きしようとした元のファイルを壊さない)。中止は ffmpeg を止めて書きかけを消す。アプリが終わるときも、動いている ffmpeg を止める |
| `App/Converter/ConverterWindow` | 画面。ドロップ (X11 は `XdndDropTarget`) でもファイル・フォルダを足せる |

#### できること

- 形式の変更。映像・音声は「変換する」「そのままコピー (再エンコードしない)」「なし」から選ぶ。コピーできない組み合わせ (H.264 を WebM に、など) は、変換を始める前に理由を出す
- 圧縮: 品質 (5 段階。x264 の CRF に直す。x265 は +3)・ビットレート・**ファイルサイズ** (長さと音声のビットレートから映像のビットレートを割り出す) で指定。ビットレート・ファイルサイズのときは 2 パスも選べる (x264・x265・VP9・VP8・MPEG-4。x265 は `-x265-params` の `:` 区切りにパスを書けないので、作業フォルダからの相対の名前にする)。速度 3 段階
- 解像度: 短い辺を 2160〜240 に (縦横比を保ち、元より大きくしない。スマートフォンの縦の動画は回転を考えて幅を短い辺にする)、または幅 × 高さ (縦横比を保って収めるか、そのまま)。フレームレート・回転・左右反転・インターレース解除
- 音声: コーデック・ビットレート・サンプリング周波数・チャンネル・音量 (dB)・ラウドネスの正規化 (`loudnorm`。出力が 192 kHz になるので、元の周波数に戻す)・すべての音声トラックを残すか
- 音声の取り出し: MP3・M4A・WAV・FLAC・Opus・Ogg に変換、または「そのまま取り出す」(無劣化。拡張子は元のコーデックから決める: AAC → .m4a など)
- そのほか: 切り出し (開始・終了)、字幕 (MKV はそのまま、MP4・MOV は文字の字幕だけ mov_text に)、メタデータ・チャプターを残すか、GIF (パレットを作って使う)、出力先 (元と同じフォルダ / 指定)・名前の後ろに付ける文字・同じ名前があるとき (連番 / 上書き / スキップ。元のファイルには上書きしない)、終わったらフォルダを開く
- **GPU で速く** (`UseGpu`): x264・x265 を、この PC で使えると確かめた同じコーデックの GPU のエンコーダに置き換える (`ConvertCommand.ChooseEncoder`。速い順に NVENC → Quick Sync → AMF → VideoToolbox → VAAPI → Media Foundation)。GPU のエンコーダは 2 パスにできないので、置き換えたときは 1 パスにする。ファイルサイズの指定では、平均を目標の 9 割・上限を目標のビットレートにし、それでもできたファイルが指定を超えたら、ソフトウェアの 2 パスで作り直す (`ConvertCommand.ExceedsTarget`)。GPU での変換が失敗したら、そのファイルだけソフトウェアでやり直す
- **解像度の自動の引き下げ** (`AutoDownscale`。ファイルサイズで指定したとき): 割り出したビットレートで 1 ピクセルあたり 0.04 bit (GPU のエンコーダなら 0.05 bit) 未満になるなら、1080 → 720 → 540 → 480 → 360 → 240 と下げる (`ConvertCommand.DownscaleFor`)。画面と変換は、どちらも `ConvertCommand.Resolve` で置き換えた設定を使う
- プリセット: いちばん互換性が高い / とにかく速く圧縮 (H.264・H.265。720p・画質低・GPU) / フル HD・720p・480p にする (GPU) / H.265 で小さく / Discord 向け (9.5 MB を狙う。GPU・自動で縮小) / SNS・メール向け (25 MB。GPU) / YouTube などへのアップロード向け / H.265 の保存用 / WebM / 形式だけ変える (MKV・MP4) / 音声を消す / GIF / 音声の取り出し (元の形式・MP3・M4A・Opus・WAV・FLAC)。画質・解像度が落ちてもよい H.264・H.265 のもの (速く圧縮・解像度を変える・大きさを決める) は GPU を使い、画質を優先するもの (互換性・H.265 で小さく・YouTube・保存用) は使わない
- 選んでいるファイルを今の設定で変換したときの説明 (形式・コーデック・大きさ・長さ・見込みのファイルサイズ・出力先) を一覧の下に出す

#### 確かめたこと

テスト (`ConversionTests`・`ConverterTests`) で、引数の組み立てと、ffmpeg コマンドで実際に変換できること (縮小・2 パスのファイルサイズ指定・コピー・WAV/MP3 の取り出し・中止したときに書きかけが残らないこと) を確かめる (ffmpeg がない環境では飛ばす)。手元 (Linux x64、Ubuntu の FFmpeg 6.1) で動かした。**同梱の FFmpeg 9 の ffmpeg コマンドでの変換と、Windows・macOS の配布物で ffmpeg コマンドが動くことは、CI (`package.yml`) で確かめる前提で、手元では確かめていない**。

### 22.93 Flatpak をソースからビルドする (Flathub 向けのマニフェスト)

Flathub はソースからビルドしたものしか受け付けない。これまでのマニフェストは、手元で発行したフォルダ (`type: dir`) をそのまま入れていたので、マニフェストの中で `dotnet publish` する形に変えた ([RELEASE_LINUX.md 4.3](../RELEASE_LINUX.md#43-flathub))。

| もの | 中身 |
|---|---|
| `packaging/flatpak/io.github.kimu1109.video_builder.VideoBuilder.yml` | `org.freedesktop.Sdk.Extension.dotnet10` で、本体 (自己完結・ReadyToRun の Composite、今の配布物と同じ設定) と VOICEVOX プラグインを発行する。NuGet のパッケージは `nuget-sources.json` のものだけを使う (`--source`)。版は `VB_VERSION` で渡す |
| `packaging/flatpak/nuget-sources.json` | NuGet のパッケージの一覧 (URL と sha512)。ビルド中はネットにつながらないので、flatpak-builder が先に落としておく |
| `packaging/flatpak/update-nuget-sources.sh` | 上の一覧を作り直す。Flathub と同じ SDK の中で、x64 と arm64 の両方を restore する |
| `packaging/flatpak/flathub-manifest.sh <タグ>` | Flathub のリポジトリに置くマニフェストを作る。本体のソースをタグの git (`tag` と `commit`) にし、版を入れる |
| `packaging/flatpak/build.sh` | git が追跡しているファイルを `artifacts/flatpak/source` に写し、それをソースにしてビルドする。手元の .NET は使わない |
| CI の flatpak ジョブ | dotnet10 の拡張を入れる。`nuget-sources.json` を作り直して、コミットしたものと違えば失敗する |

flatpak-builder-tools の `flatpak-dotnet-generator.py` は使わず、同じことをする短いスクリプトにした。違いは次の 2 つ。

- 自己完結の発行に入る .NET の実行時のパッケージと crossgen2 の版は、SDK の版で決まる。手元の dotnet で restore すると版がずれるので、Flatpak の SDK の中で restore する。
- ReadyToRun の crossgen2 は、ビルドする PC の CPU のものが要る。Flathub は aarch64 を arm64 の PC で作るが、x64 の PC で restore すると x64 の crossgen2 しか落ちてこない。そこで、見つかった crossgen2 のほかの CPU のもの (同じ版) を足す。

#### 確かめたこと

- 手元 (Linux x64、Ubuntu、NVIDIA GeForce RTX 4070 Laptop GPU + Intel UHD) で `update-nuget-sources.sh` を動かした。パッケージは 52 個で、.NET の実行時のパッケージと crossgen2 は x64・arm64 の両方 (10.0.8) が入った。SDK は 10.0.300。ネットが遅く、31 分かかった。
- `build.sh` で x86_64 をソースからビルドし、入れて動かした。
  - `--version` が出る。
  - `--demo --screenshot` で画面が出る。
  - `--report-setup` で、GPU 描画 (NVIDIA・Intel)・NVDEC・x264・NVENC・VAAPI の書き出しが動く。
  - FFmpeg 9 (`libavcodec.so.63`)・x264・x265・OpenAL が `/app/lib` に入っている。
- `flathub-manifest.sh v0.1.0` で Flathub 用のマニフェストを作った。`flatpak-builder-lint manifest` の結果は次のとおり。
  - エラー: アプリの ID とリポジトリ名が合わない (下の「アプリの ID を変えた」で直した)。
  - 警告: runtime 26.08 がある。
  - ほかの問題は出なかった。
- **aarch64 のビルドは CI (`package.yml` の flatpak ジョブ、arm64 のランナー) で確かめる前提で、手元では確かめていない**。

#### 途中で見つけて直したこと

- 書き出し先の OSTree のリポジトリは、既定でディスク全体の 3% の空きを残そうとする。手元の 938GB のディスクでは約 28GB で、空きが 18GB あっても書き出しで失敗した。`build.sh` で、リポジトリの `min-free-space-size` を 500MB にした。
- `PackagingTests` の、マニフェストが発行済みのフォルダを入れることを確かめるテストが、この変更で通らなくなった。ソースからビルドすること・`nuget-sources.json` と同じ設定 (ReadyToRun・自己完結・x64 と arm64) で発行すること・crossgen2 が両方の CPU のものであることを確かめるテストに置き換えた。

#### アプリの ID を変えた

アプリの ID を `io.github.kimu1109.VideoBuilder` から `io.github.kimu1109.video_builder.VideoBuilder` に変えた。

- Flathub の linter は、`io.github.` で始まる ID から GitHub のリポジトリの URL を作り、あるかを確かめる (`appid-url-not-reachable`)。前の ID では `github.com/kimu1109/videobuilder` を探して見つからなかった。
- linter が `_` を `-` に読み替えるのは、リポジトリ名の部分が ID の最後ではないときだけ (最後の部分はアプリの名前で、`-` を使えないため)。そこで 4 つめをリポジトリ名 (`video_builder` → `video-builder`)、5 つめをアプリの名前 (`VideoBuilder`) にした。
- 4 つに区切った `io.github.kimu1109.video_builder` も試したが、linter はこれを読み替えず `github.com/kimu1109/video_builder` を探して通らなかった。
- リポジトリ名を変える案もあったが、Flathub にまだ出しておらず、使っている人もいないので、ID を変えた。
- マニフェスト・metainfo のファイル名、desktop ファイル・アイコンの名前、CI・README・テストの中の ID を変えた。前の ID の Flatpak は別のアプリとして扱われ、`~/.var/app/<ID>/` の下にある設定も引き継がれない。

#### しなかったこと

- **runtime を 26.08 にすること**: dotnet10 の拡張は 25.08・26.08 のどちらにもある。runtime の上げ下げは、FFmpeg などのビルドを確かめ直してから別に行う。 → [22.96](#2296-flatpak-の-runtime-を-2608-に上げる) で上げた。
- **権限・metainfo の見直しと Flathub への提出**: 次の段階で行う。linter が `repo` で出す、metainfo の `<releases>`・`<screenshot>`・`<developer>` がないというエラーもそのときに直す。

### 22.94 Flatpak の権限 (ファイル・ネット) の見直し

Flathub に出す前に、Flatpak の権限 (`finish-args`) を見直した。

| 権限 | 変えたこと | 理由 |
|---|---|---|
| `--filesystem=home` | 残す | プロジェクトは素材をパスで覚えていて、開き直すと同じパスで読む。ポータル (ファイル選択) で渡されたファイルしか読めないと、プロジェクトを開いても素材が見つからない。ほかのアプリからのドロップ ([22.14](#2214-ほかのアプリからのファイルのドロップ))・最近使ったプロジェクト・書き出し先も同じ |
| `--filesystem=/media`・`/run/media` | 足した | 外付けのドライブの素材を、ホームと同じように扱えるようにする |
| `--filesystem=xdg-videos`・`xdg-music`・`xdg-pictures` | 消した | ホームの中にあるので、`home` と重なる |
| `--share=network` | 足した | VOICEVOX のプラグインが、同じ PC のエンジン (`http://127.0.0.1:50021`) につなぐ。ネットを共有しないと、Flatpak の中の 127.0.0.1 は外とは別になり、エンジンに届かない |
| `--device=dri`・`--socket=x11`・`--socket=pulseaudio`・`--share=ipc` | そのまま | GPU 描画・ハードウェアデコード / エンコード、画面、音 |

Flathub の審査では、`home` とネットの理由を聞かれることがある。そのときは上の表の理由を答える (マニフェストのコメントにも書いた)。

#### 確かめたこと

- 手元 (Linux x64) でビルドして入れ、`flatpak info --show-permissions` で上の権限になっていることを確かめた。
- 中から、ホームのフォルダと `/media` が見えた。`/run/media` は手元にないので、中でも見えない (ドライブをつないだときに見えるかは確かめていない)。
- 外の PC の `127.0.0.1:50021` で動かした仮の HTTP のサーバー (VOICEVOX の代わり) に、中からつないで `200 OK` が返った。本物の VOICEVOX のエンジンとはつないでいない。
- `flatpak-builder-lint manifest` で、権限のエラー・警告は出なかった (runtime 26.08 の警告だけ)。
- `--device=dri` だけで NVDEC・NVENC が動くことは、[22.93](#2293-flatpak-をソースからビルドする-flathub-向けのマニフェスト) の `--report-setup` で確かめた。

#### しなかったこと

- **ポータルだけにすること**: 上の理由で、プロジェクトの素材が読めなくなる。ポータルで渡されたファイルのパスは `/run/user/<uid>/doc/...` になり、プロジェクトに書いたパスが外 (AppImage など) と食い違うことにもなる。
- **`--filesystem=host`**: ホームと外付けのドライブで足りる。システムのフォルダ (`/usr` など) の素材は考えない。
- **Wayland (`--socket=wayland`)**: Avalonia を X11 で動かしているので、今は足さない。

### 22.95 Flathub に出す情報 (metainfo・表示名・MIME type)

Flathub のアプリのページに出る情報 (metainfo) をそろえた。前は名前・概要・説明だけで、Flathub の linter が `<releases>`・スクリーンショット・`<developer>` がないというエラーを出していた。

| もの | 中身 |
|---|---|
| 表示名 | `Video Builder` (metainfo の `<name>` と desktop ファイルの `Name`)。コマンドの名前・設定のフォルダは `video-builder` のまま |
| 概要 (`<summary>`) | 「Edit videos with layers and keyframes」/「レイヤーとキーフレームで動画を編集」。Flathub の決まり (短く、ほかのアプリの名前に頼らない) に合わせ、「AviUtl ライク」はやめた。AviUtl は検索の言葉 (`<keywords>`・desktop の `Keywords`) に入れた |
| 説明 (`<description>`) | 2 つの編集モードと、主な機能 (エフェクト・テンプレート・GPU 描画とハードウェアデコード / エンコード・Lua とプラグイン・VOICEVOX・動画の変換ツール・日本語と英語)。英語と日本語 |
| `<developer>` | `Kimu1109` (`io.github.kimu1109`) |
| `<screenshots>` | `packaging/flatpak/screenshots` の 3 枚 (詳細編集・シンプル編集・ダークテーマ)。英語の画面。URL は GitHub の `main` の raw |
| `<releases>` | 0.1.0 (2026-12-07)。リリースのたびに足す ([RELEASE_LINUX.md 10.2](../RELEASE_LINUX.md#102-リリースのたび)) |
| そのほか | `<url>` (ホームページ・不具合の報告・ソース)、`<branding>` (アイコンの青に合わせた色)、`<provides>` (コマンド・MIME type)、`<requires>` (画面の幅 1024 以上)、`<supports>` (マウス・キーボード)、`<categories>` |
| MIME type | `packaging/video-builder-mime.xml`: `application/x-video-builder-project` (`*.vbproj`。中身は ZIP なので `application/zip` の一種)。Flatpak では `/app/share/mime/packages` に入れる。desktop ファイルの `MimeType` は前からあったが、型の定義がなかった |

スクリーンショットは、ビルドした Flatpak で次のように撮る。Flatpak は `XDG_CONFIG_HOME` を自分の場所 (`~/.var/app/<ID>/config`) にするので、シンプル編集で撮るときは、そこの `video-builder/settings.json` に `{"editorMode":"simple"}` を置いてから撮り、撮ったら消す。

```sh
flatpak run --filesystem=<保存先> io.github.kimu1109.video_builder.VideoBuilder --demo --lang en --theme light --screenshot <保存先>/advanced.png
```

`--demo` は、シンプル編集で起動したときは、タイトルのクリップだけで作ったシンプル編集のサンプルを読み込むようにした (前は詳細編集のサンプルだけで、シンプル編集では「取り込むか」を聞く画面になっていた)。サンプルの文字は、画面の言語 (日本語 / 英語) に合わせる。

#### 確かめたこと

- 手元 (Linux x64) で Flatpak をビルドして入れた。`/app/share/mime/packages` に MIME type の定義が入り、スクリーンショットが撮れた。
- `appstreamcli validate --no-net` が通った。ネットありだと、スクリーンショットの URL がまだないという警告が出る (この変更が `main` に入るまでは画像がない)。
- **Flathub に出すのは、この変更が `main` に入り、スクリーンショットの URL が開けるようになってから**。

#### 途中で見つけて直したこと

- 英語の画面で、オブジェクトの設定の「文字の間隔」「1 文字の長さ」が日本語のまま出ていた。名前の後ろの「(秒)」などを外して縮めてから訳していたので、縮めた名前が対応表になかった。訳してから縮めるようにした (`ObjectSettingsView`)。縮め方は `ObjectSettingsView.ShortName` にまとめ、UI のテスト (`Shape_settings_show_only_the_params_of_the_selected_type`) も「訳してから縮めた名前」を探すようにした (前のテストは、英語の画面でも縮めた日本語の名前が出ることを当てにしていて、この直しで CI の 4 つのジョブが失敗した)。
- metainfo の XML のコメントに `--demo` と書いたら、XML のコメントには `--` を書けないので、metainfo が壊れた (Flatpak のビルドは通ってしまう)。コメントを書き直した。

#### しなかったこと

- **スクリーンショットの URL をタグに固定すること**: 画像を `main` の raw の URL にした。タグに固定すると、新しく撮った画像は次のタグまで使えない。Flathub はビルドのときに画像を写し取る (ミラーする) ので、あとで `main` の画像が変わっても、出したアプリのページは変わらない。
- **アプリの中の名前 (ウィンドウのタイトルなど) を「Video Builder」にすること**: 今回は Flathub と desktop ファイルの表示名だけにした。

### 22.96 Flatpak の runtime を 26.08 に上げる

Flathub は「runtime は Flathub にあるいちばん新しい版」を求める。`flatpak-builder-lint` も、25.08 では `runtime-update-available-to-org.freedesktop.Platform-26.08` の警告を出していた。そこで、Flatpak の runtime を Freedesktop 25.08 から 26.08 に上げた。

| もの | 変えたこと |
|---|---|
| マニフェスト | `runtime-version: '26.08'` (SDK も dotnet10 の拡張も 26.08 のもの) |
| `nuget-sources.json` | 26.08 の dotnet10 の拡張の SDK で作り直した。.NET の実行時のパッケージと crossgen2 が 10.0.8 → 10.0.12 になった (数は 52 のまま) |
| `update-nuget-sources.sh`・`build.sh`・`package.yml` | 入れる runtime と拡張を 26.08 にした |

#### 確かめたこと

手元 (Linux x64、NVIDIA GeForce RTX 4070 Laptop GPU + Intel UHD) で、26.08 でソースからビルドした。FFmpeg 9・x264・x265・lame・OpenAL も 26.08 の SDK でビルドできた。入れて動かした結果は次のとおり。

- `--version` が出て、`--demo --screenshot` で画面が出る。
- `--report-setup`:

| 項目 | 結果 |
|---|---|
| GPU 描画 (NVIDIA) | 2.2 ms |
| GPU 描画 (Intel) | 7.2 ms |
| NVDEC | 4.4 ms |
| 書き出し (x264) | 75 fps |
| 書き出し (NVENC) | 143 fps |
| 書き出し (VAAPI) | 301 fps |

- `--report-audio`: 同梱の OpenAL (`/app/lib/libopenal.so.1.24.3`) で float の出力が使える。
- `flatpak-builder-lint manifest` は何も出さない (エラー・警告なし)。

**aarch64 は CI (`package.yml` の flatpak ジョブ) で確かめる前提で、手元では確かめていない**。`flathub-build` (Flathub と同じビルド) は 25.08 の `v0.1.1` で確かめ、26.08 ではまだ試していない。26.08 が入ったタグで試す。
