# 実装記録: Windows・macOS 固有

[設計書](../DESIGN.md) 22 章 (実装状況) のうち、Windows の GPU 描画 (ANGLE / Direct3D 11)、D3D11VA / D3D12VA、Windows on ARM、EcoQoS、Windows・macOS 向けの FFmpeg 同梱。
節の番号は 22 章の通し番号のまま (ソースコードのコメントが「設計書 22.NN」で参照している)。番号から探すときは [CLAUDE.md](../../CLAUDE.md) の索引を使う。

## この文書の節

- [22.34 Windows・macOS 向けの FFmpeg の同梱](#2234-windowsmacos-向けの-ffmpeg-の同梱)
- [22.35 Windows の GPU 描画 (ANGLE)](#2235-windows-の-gpu-描画-angle)
- [22.51 Windows on ARM (ARM64 の Windows)](#2251-windows-on-arm-arm64-の-windows)
- [22.64 Windows の高速化: 共有のプレビューで待たない・ReadyToRun・FFmpeg の GPU 機能の明示](#2264-windows-の高速化-共有のプレビューで待たないreadytorunffmpeg-の-gpu-機能の明示)
- [22.65 Windows の GPU 上のフレームの受け渡し (D3D11VA の取り込み・エンコーダへ直接描く)](#2265-windows-の-gpu-上のフレームの受け渡し-d3d11va-の取り込みエンコーダへ直接描く)
- [22.74 Windows: 動画のデコードを描画と同じ Direct3D 11 のデバイスで行う](#2274-windows-動画のデコードを描画と同じ-direct3d-11-のデバイスで行う)
- [22.75 Windows on ARM: 書き出しの既定をハードウェアエンコーダ (Media Foundation) にする](#2275-windows-on-arm-書き出しの既定をハードウェアエンコーダ-media-foundation-にする)
- [22.76 Windows: D3D12VA のフレームも写さずに取り込む](#2276-windows-d3d12va-のフレームも写さずに取り込む)
- [22.79 Windows: 再生のスレッドを省電力 (EcoQoS) で動かさない](#2279-windows-再生のスレッドを省電力-ecoqos-で動かさない)

---

### 22.34 Windows・macOS 向けの FFmpeg の同梱

Linux と同じ FFmpeg (9.0.2、GPL-3.0、x264・x265 入り) を、Windows・macOS の配布物にも同梱する。FFmpeg はその OS の上でしか作れないので、GitHub Actions のそれぞれの OS のランナーで作る (`.github/workflows/package.yml`。手動・タグ・packaging を変えた PR で動く)。

| | Windows (x64) | macOS (arm64・x64) |
|---|---|---|
| 作る環境 | MSYS2 の UCRT64 (`windows-latest`) | Homebrew (`macos-latest`・`macos-15-intel`) |
| コーデックのライブラリ | MSYS2 のパッケージ (x264・x265・libvpx・dav1d・Opus) | Homebrew のもの |
| 同梱のしかた (`build.sh --bundle`) | FFmpeg の DLL と、`ldd` で見つかる MSYS2 の DLL (C:\Windows のもの以外) を写す。GCC の実行時ライブラリ・winpthreads・libva・zlib なども入る (22 個。CI で確かめた) | 参照先を `otool -L` でたどって集め、`install_name_tool` で `@loader_path` に書き換え、ad-hoc で署名し直す。Homebrew の X11 のライブラリを拾わないよう、`--disable-libxcb --disable-xlib --disable-sdl2` を足す |
| 読み込み | `FFmpegLoader` が `SetDllDirectory` で同梱のフォルダを足す。FFmpeg.AutoGen はフルパスで読むが、そこから読まれる DLL (x264 など) は、既定ではアプリのフォルダと PATH からしか探さないため | 変更なし (`@loader_path` で互いを見つける) |
| GPU | NVENC・NVDEC (ヘッダは nv-codec-headers 12.1)、AMF、D3D11VA・DXVA2 | VideoToolbox |

発行 (`publish-all.sh <RID>`) は、`artifacts/ffmpeg-bundle/<RID>` があれば、発行したフォルダの `ffmpeg/` に写す。`FFmpegLoader` は実行ファイルの隣の `ffmpeg` フォルダを最初に探す。ライセンスの文書は `licenses/` に入れる。

確かめ方 (package.yml): 同梱したものだけで動くことを確かめるため、Windows は MSYS2 の PATH を使わないシェルで、`VIDEO_BUILDER_FFMPEG` を同梱のフォルダにしてテストの一部 (`AnimatedImageTests`・`PackagingTests`・`FFmpegBuildTests`) を流す。macOS は、同梱したライブラリが同梱のもの・OS のもの以外を参照していないことも `otool -L` で確かめる。`FFmpegBuildTests` は、読み込んだ FFmpeg が GPL v3 のビルドで、libx264・libx265・libvpx・Opus・dav1d を持つことを確かめる (CI でも流す)。

NVENC のヘッダは、Linux (Ubuntu の `libffmpeg-nvenc-dev`)・Flatpak・Windows のすべてで 12.1 にした。13.x は新しいドライバ (570 以降) でないと NVENC が使えないため。

注意すること:
- macOS: Homebrew のライブラリは、ランナーの macOS 向けに作られている。そのため、配布物が動く macOS の下限は、ランナーの macOS のバージョンになる。古い macOS にも対応するなら、コーデックのライブラリも `MACOSX_DEPLOYMENT_TARGET` を指定して自分で作る必要がある。
- macOS の署名は ad-hoc だけ。配布するには、Developer ID での署名と公証 (notarization) が要る (Gatekeeper)。
- Windows・macOS で、アプリ全体の動作はまだ確かめていない (22.4)。確かめたのは、同梱した FFmpeg だけでの読み込み・アニメーション WebP のデコードと描画・エンコーダがあること (package.yml で 13 件のテストが通る) まで。
- Windows の arm64 は作っていない。

---

### 22.35 Windows の GPU 描画 (ANGLE)

Windows でも GPU で描画する。Linux と同じ「OpenGL ES + Skia」の作りのまま、OpenGL ES を ANGLE (Direct3D 11 の上で OpenGL ES を動かすライブラリ) で動かす。

| 項目 | 内容 |
|---|---|
| ライブラリ | Avalonia が画面の描画に使う ANGLE (`Avalonia.Angle.Windows.Natives` の `av_libglesv2.dll`)。描画のライブラリ (`VideoBuilder.Rendering`) も同じパッケージを参照する (テストでも読めるように) |
| EGL の呼び出し | `EglApi` が OS ごとにライブラリを読み、関数を取り出す (Linux は `libEGL.so.1` の `eglInitialize` など、ANGLE は `EGL_Initialize` のような名前か `eglGetProcAddress`)。それまでの `DllImport("libEGL.so.1")` をやめた |
| GPU の一覧 | DXGI (`CreateDXGIFactory1` → `EnumAdapters1` → `GetDesc1`) で、名前・ベンダー・PCI の ID・LUID・ソフトウェアかどうかを調べる。Linux と違ってコンテキストを開かないので速い。ソフトウェアの GPU (Microsoft Basic Render Driver = WARP) も一覧に入るが、自動では選ばない |
| 設定に覚える ID | `名前|ベンダー:デバイス:サブシステム` (例: `NVIDIA GeForce RTX 4070 Laptop GPU|10DE:2860:3FC817AA`)。LUID は起動のたびに変わるので覚えない |
| 開き方 | コンテキストごとに、選んだ GPU (DXGI のアダプタを LUID で探す) で Direct3D 11 のデバイスを作り (`D3D11CreateDevice`。機能レベル 11_1〜10_0)、ANGLE に渡して (`eglCreateDeviceANGLE`)、そのデバイスのディスプレイ (`EGL_PLATFORM_DEVICE_EXT`) で開く。Avalonia の画面の描画と同じやり方。開けなければ、Windows が選ぶ GPU (なければ WARP) で同じように開く。その上は Linux と同じ (pbuffer → サーフェスなし、OpenGL ES 3 → 2)。Dispose でディスプレイ・ANGLE のデバイス・Direct3D 11 のデバイスを手放す |
| デバイスを分ける理由 | 最初は ANGLE の既定のディスプレイ (`EGL_PLATFORM_ANGLE_ANGLE`) で開いていたが、ANGLE は同じ設定のディスプレイを使い回し、Direct3D 11 のデバイスも 1 つになる。プレビューと出力のように別々のスレッドで同時に描くと壊れた (CI で、並列に流れるテストが Skia の flush の中で落ち、モザイクの絵も崩れた) |
| 0.5 画素の位置 | 幅・高さが奇数の画像 (文字など) を等倍で中心に置くと、左上が x.5 になる。以前は補間なし (最近傍) で描いていたため、どちらの画素を拾うかが CPU と Direct3D で逆になり、文字が 1 画素ずれた (Linux の GPU は CPU と同じ向きだったので出なかった)。ちょうど x.5 のときは整数の位置に寄せて描く (`RenderEngine.SnapHalfPixel`)。補間するかどうかの判断も、キャンバスの移動量だけでなく、画像を置く位置で見る |
| 同じ ID の GPU | 同じ名前・PCI の ID の GPU が 2 つあれば、2 つ目からは ID に `#2` などを付ける。WARP は画面のない環境で 2 つ出ることがあるので 1 つにする |
| ソフトウェアの判定 | `GL_RENDERER` に llvmpipe・SwiftShader・"Basic Render Driver" などが入っていれば、ソフトウェアとして自動では使わない (`GpuContext.IsSoftwareRenderer`) |
| 名前の照合 | ANGLE の `GL_RENDERER` は `ANGLE (NVIDIA, NVIDIA GeForce RTX 4070 Laptop GPU (0x00002860) Direct3D11 vs_5_0 ps_5_0, D3D11)` のような形なので、アダプタの名前が含まれていれば同じ GPU とみなす (`GpuContext.SameGpu`) |
| 動画のデコード | `DeviceHint` は Windows では (`cuda` か `d3d11va`, DXGI の番号)。Intel / AMD を選べば D3D11VA を先に試し、D3D11VA はその番号の GPU で開く (FFmpeg の D3D11VA のデバイス名は DXGI の列挙の番号)。NVIDIA を選んだときも、NVDEC が使えなければ同じ GPU で D3D11VA を使う |
| 確かめ方 | CI (`ci.yml` の `windows-gpu`): GPU のない `windows-latest` で、WARP を使って GPU のテスト (CPU と GPU の絵の比較・GPU の選択・繰り返しの描画) を流す。`VB_REQUIRE_GPU=1` で、GPU を作れないことを失敗にする |

#### 画面との共有 (読み戻さずに表示する)

Windows の Avalonia (ANGLE) は GL のコンテキストの共有に対応していない (`UsesSharedContext => false`。コンテキストごとに別の Direct3D 11 のデバイス) ため、
Linux (22.28) と同じ方法は使えない。代わりに、Direct3D 11 の共有テクスチャで受け渡す。

| 項目 | 内容 |
|---|---|
| 使えるか | 画面の描画が `D3D11TextureGlobalSharedHandle` の取り込みと keyed mutex に対応していれば (`ICompositionGpuInterop`)、`SharedPreviewTarget` を Direct3D 11 のやり方で作る |
| テクスチャ | 描画の GPU コンテキスト (自分の Direct3D 11 のデバイス) で、`R8G8B8A8_UNORM`・`D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX` のテクスチャを作る (`SharedD3DTexture`)。ANGLE で pbuffer として包み (`eglCreatePbufferFromClientBuffer` + `EGL_D3D_TEXTURE_ANGLE`)、GL のテクスチャに結び付けて (`eglBindTexImage`)、Skia で直接描く。最大 3 枚を順に使う |
| 受け渡し | 描く側は鍵 0 を取って描き (`AcquireSync(0)`。画面の描画が返すのを最大 100 ms 待ち、返らなければそのフレームは飛ばす)、GPU の処理を終えてから鍵 1 で返す。画面の描画には、共有のハンドルで取り込ませ (`ImportImage`)、`UpdateWithKeyedMutexAsync(image, 1, 0)` で渡す |
| 同じ GPU | 共有のテクスチャは同じ GPU の間でしか開けない。起動のときに、画面の描画の GPU を描画に選んだ GPU にそろえる (`Win32PlatformOptions.GraphicsAdapterSelectionCallback` → `ScreenGpu.Choose`。LUID で、なければ名前で探す)。描画の CPU を選んでいれば、これまでどおり。描画の GPU コンテキストの LUID が画面の描画 (`ICompositionGpuInterop.DeviceLuid`) と違えば共有しない (「使う GPU」を変えた直後など。起動し直すと共有できる) |
| 失敗したとき | テクスチャを作れない・Skia で包めない・画面の描画が取り込めないときは、その場で読み戻して表示する方法に戻す (`SharedPreviewTarget.Broken` → `ReloadBackend`) |
| 環境変数 | `VIDEO_BUILDER_SHARED_PREVIEW=0` で使わない。`VIDEO_BUILDER_SCREEN_GPU=default` で画面の描画の GPU を選ばない (DXGI の最初の GPU)。`VIDEO_BUILDER_SHARED_PREVIEW_ORIGIN=top` で描く向きを上下逆にする (上下が逆に出る環境があったときに確かめる用) |
| 確かめ方 | CI (Windows・WARP): 共有のテクスチャを作り、Skia で描いて色が読めること、鍵 1 で渡したあとは描く側が取れないこと。画面の GPU の選び方 (LUID・名前)。実機 (内蔵 GPU + RTX 4070 Laptop GPU、2026-11-21): 「画面と共有」で表示され、向き (BottomLeft) も正しく、読み戻すときより速くなった |

画面の描画の GPU を描画の GPU にそろえるので、外付けの GPU を選ぶと、画面の描画も外付けの GPU で行う (電池の持ちは少し悪くなる)。

**実機での確認 (2026-11-20)**: 内蔵 GPU (既定) と NVIDIA GeForce RTX 4070 Laptop GPU があるノート PC で確認した。

- 描画方式の説明に ANGLE の GPU の名前が出て、GPU で描画できた。
- 「使う GPU」に内蔵 GPU と RTX 4070 の両方が出て、どちらでも描画できた。
- 2K の映像のプレビューが、どちらの GPU でも 60fps で安定した。CPU 描画との差はあまりなかった (プロキシが効いているため)。
- ハードウェアエンコード (NVENC) での出力ができ、速かった。

---

### 22.51 Windows on ARM (ARM64 の Windows)

Snapdragon の PC (Adreno の GPU) などの ARM64 の Windows で、エミュレーションなしの ARM64 版として動かし、GPU を使う。
描画の作り (ANGLE = Direct3D 11 の上の OpenGL ES、22.35) は x64 と同じで、GPU の会社ごとの仕組みがない分を、Windows の標準の仕組みで埋める。

| 項目 | 内容 |
|---|---|
| ネイティブのライブラリ | ANGLE (`Avalonia.Angle.Windows.Natives`)・SkiaSharp・HarfBuzzSharp は、NuGet に `win-arm64` のライブラリが入っている。`publish-all.sh win-arm64` で発行し、ANGLE (`av_libglesv2.dll`) が入っていることも確かめる |
| GPU の選択 | Adreno (`Qualcomm(R) Adreno(TM) X1-85 GPU`、ベンダー 0x5143) を `GpuAdapter.IsQualcomm` で見分ける。優先度は「その他の GPU」(10) で、WARP より優先する。Linux の freedreno (`FD750` など) も同じく見分ける |
| 動画のデコード | ARM64 の Windows には CUDA (NVDEC) がないので試さない。D3D11VA → D3D12VA (D3D11VA の対応がない形式・ドライバのとき) → DXVA2 の順 (`HardwareDecoding.WindowsOrder`)。D3D12VA も DXGI の番号で、描画と同じ GPU を開く |
| 動画のエンコード | NVENC・Quick Sync・AMF がないので、Media Foundation のハードウェアエンコーダ (`h264_mf`・`hevc_mf`・`av1_mf`) を候補にした。`hw_encoding=1` で CPU で動く Media Foundation のエンコーダには落とさない。品質の指定はドライバによって違うので、ビットレート (目安の値、上限はその 2 倍のピーク制限付き VBR) で指定し、速度の指定は `compression_level` (速度と品質の釣り合い) にする。B フレームは使わない。x64 の PC でも使えるが、同じ方式を NVENC などで使えるときは一覧に出さない (`WithoutCoveredMediaFoundation`) |
| FFmpeg | Windows では `--enable-d3d11va --enable-dxva2 --enable-mediafoundation` を必ず付ける (`packaging/ffmpeg/build.sh` の `WINDOWS_FLAGS`)。ARM64 は MSYS2 の CLANGARM64 で作り、NVENC・AMF のヘッダと nasm は入れない |
| x265 (ARM64) | MSYS2 の x265 は x86_64 以外では `ENABLE_ASSEMBLY=OFF` で作られていて、NEON を使わない C の実装だけになり、H.265 の書き出しがとても遅かった。ARM64 では MSYS2 の x265 を使わず、`build.sh` がソース (x265 4.3) から `ENABLE_ASSEMBLY=ON` で作る (8・10・12 ビットを 1 つの DLL に入れる、MSYS2 と同じ作り方)。x265 は NEON・DotProd・I8MM・SVE などの機能を実行時に調べて (`IsProcessorFeaturePresent`) 使う。x264・libvpx・dav1d の MSYS2 のものは ARM64 でも SIMD 付き |
| SIMD の確認 | `packaging/ffmpeg/check-simd.sh` で、作った FFmpeg で小さな動画をエンコードし、x264・x265 の「using cpu capabilities」に NEON (arm64)・SSE2 (x64) があること、libvpx が `generic-gnu` (SIMD なし) で作られていないことを確かめる。`package.yml` の linux・windows・macos のすべての job で流す。FFmpeg 自身の SIMD (`HAVE_NEON`・`HAVE_X86ASM`) は、`build.sh` が configure のあとに `config.h` を見て、なければ止める (configure はアセンブラで作れないと黙って切るため) |
| エミュレーション | x64 版を ARM64 の Windows で動かしているときは (`PlatformInfo.IsEmulatedOnArm64`。.NET の `OSArchitecture` はエミュレーションの中でも本当の CPU を返す)、描画方式の説明に「x64 版をエミュレーションで実行中」と添えて、ARM64 版を勧める |
| CI | `package.yml` の `windows` の job を、`windows-latest` (x64・UCRT64) と `windows-11-arm` (arm64・CLANGARM64) の 2 つで回す。作った FFmpeg に D3D11VA と `h264_mf` があること、本体・Skia・ANGLE・FFmpeg の DLL がその CPU 向け (PE の Machine が 0xAA64) であることを確かめる。`ci.yml` の `windows-gpu` も `windows-11-arm` で流す (WARP) |

注意すること:
- **実機 (Snapdragon X など) ではまだ確かめていない**。CI のランナーには GPU がないので、確かめるのは WARP での描画と、配布物を作れることまで。実機では、描画方式の説明に Adreno の名前と「画面と共有」が出るか、環境設定 > 動画のデコード で D3D11VA が使われるか、出力ダイアログに「ハードウェア (Media Foundation)」が出て出力できるかを見る。
- GitHub の `windows-11-arm` ランナーは、公開リポジトリでは無料。非公開にすると使えないことがある。

---

### 22.64 Windows の高速化: 共有のプレビューで待たない・ReadyToRun・FFmpeg の GPU 機能の明示

Windows でのパフォーマンスの見直しで、Linux だけに入っていた改善 (22.55・22.56) のうち、変更の範囲が狭いものを Windows にも入れた。

| 手法 | 内容 |
|---|---|
| 共有のプレビューで毎フレーム GPU を待たない | Direct3D 11 の共有テクスチャ (22.35) では、描き終えるたびに GPU の処理が全部終わるまで待っていた (`Flush(submit, synchronous)`)。GL (22.55) と同じく、フェンス (`glFenceSync`。ANGLE の OpenGL ES 3 にもある) を置いて待たずに次のフレームを組み立て、次のフレームを渡す直前に前のフレームのフェンスを待ってから、鍵を画面の描画に渡す (`ReleaseSync`)。鍵を渡す前に GPU が描き終えていることは以前と同じ。フェンスを作れなければ以前どおり。環境変数 `VIDEO_BUILDER_SHARED_PREVIEW_FENCE=0` で以前どおり |
| 空くテクスチャをすぐに受け取る | 共有のテクスチャがすべて使用中のとき、`Thread.Sleep(1)` を最大 50 回くり返して空くのを待っていた。Windows の標準のタイマーの精度では 1 回が約 15.6ms になるので、最大 0.8 秒止まりえた (フェンスで 1 枚多く使うので、待つことも増える)。テクスチャが空いたら知らせて (`Monitor.PulseAll`)、すぐに起きる。待つのは最大 50ms (`SharedPreviewTarget.AcquireTimeoutMs`) |
| Windows も ReadyToRun | `packaging/publish-all.sh` で、`win-*` も ReadyToRun で発行する (Linux の上でも、crossgen2 で Windows 向けに作れる)。Linux では起動が約 1150ms → 650ms になった (22.55) |
| FFmpeg の GPU 機能を明示する | Windows の FFmpeg (`packaging/ffmpeg/build.sh`) で、`--enable-d3d12va` を `WINDOWS_FLAGS` に足す。x64 だけ `WINDOWS_X64_FLAGS` (`--enable-ffnvcodec --enable-nvdec --enable-nvenc --enable-amf --enable-libvpl`) を足す。以前は自動検出に任せていて、Quick Sync (oneVPL) は自動検出の対象でもないので入っておらず、Intel の GPU のエンコードは Media Foundation だけだった。CI (`package.yml`) は MSYS2 の `libvpl` を入れ、作った FFmpeg に D3D12VA、x64 なら CUDA・`h264_nvenc`・`h264_amf`・`h264_qsv` があることを確かめる |

#### 確かめたこと

- ReadyToRun: Linux (GPU なし) の上で `win-x64` を ReadyToRun で発行し、本体と `VideoBuilder.*.dll` が ReadyToRun (PE の Machine が 0x8664 で、ManagedNativeHeader がある) になっていることを確かめた
- `PackagingTests`・`WindowsArmTests` (設定の確認) と、UI のテスト (Xvfb の上)
- **Windows の実機と、FFmpeg の Windows でのビルドは確かめていない** (開発環境が Linux で GPU もない)。FFmpeg のビルドと GPU の機能の確認は package.yml の CI で行う。共有のプレビューのフェンスは、Windows の実機で、パフォーマンスチェックの描画の時間と、表示に乱れがないことを確かめる

#### 残っていること (Windows)

~~D3D11VA・NVDEC でデコードしたフレームをメモリへ写さずに描画に使う、書き出しで GPU 上のフレームをそのままエンコーダに渡す、タイマーの精度と電力の制限~~ ([22.65](#2265-windows-の-gpu-上のフレームの受け渡し-d3d11va-の取り込みエンコーダへ直接描く) で入れた)

---

### 22.65 Windows の GPU 上のフレームの受け渡し (D3D11VA の取り込み・エンコーダへ直接描く)

Linux の 22.58・22.62 にあたるものを Windows (ANGLE = Direct3D 11 の上の OpenGL ES) で入れた。以前は、D3D11VA・NVDEC でデコードしたフレームを毎回メモリへ写して GPU へ送り直し、書き出しでは NV12 にした絵を読み戻してから、エンコーダが GPU へ送り直していた。

| 手法 | 内容 |
|---|---|
| D3D11VA のフレームを取り込む | デコーダ (FFmpeg の D3D11VA) の Direct3D 11 のデバイスは、描画の GPU コンテキストのデバイス (コンテキストごとに別。22.35) と違う。デコーダのデバイスで共有のテクスチャ (NV12 か P010、keyed mutex 付き) を作り、デコードしたテクスチャ (置き場の配列の 1 枚) からそこへ GPU の中で写す (`CopySubresourceRegion`。FFmpeg の排他 (`AVD3D11VADeviceContext.lock`) の中で)。描画のデバイスで開き (`OpenSharedResource`)、Y と U・V の面を EGL の画像にして (`EGL_ANGLE_image_d3d11_texture`、`EGL_D3D11_TEXTURE_PLANE_ANGLE`)、Linux と同じシェーダで RGBA にする (`D3D11FrameImport`)。写したあとはデコーダの置き場を持たない (デコーダの命令は同じデバイスで順に実行されるので、写し終える前に書き換えられない) |
| 鍵の受け渡し | デコーダ側が鍵 0 で取って写し、GPU に命令を渡して (`Flush`) 鍵 1 で渡す。描画側は鍵 1 で取って描き、GPU に命令を渡してから鍵 0 で返す。共有のテクスチャは 3 枚を順に使う。デコーダのデバイス・大きさ・形式が変わったら作り直す |
| デコードの順番 | x64 も D3D11VA → NVDEC (CUDA) → DXVA2 にした。NVIDIA の GPU でも D3D11VA は同じ NVDEC で動き、CUDA のフレームは ANGLE に取り込めない (CUDA と GL の相互運用は本物の OpenGL が要る) ため。`VIDEO_BUILDER_GPU_FRAMES=0` なら以前どおり (NVDEC が先、メモリへ写す) |
| エンコーダへ直接描く | NVENC・AMF・Quick Sync・Media Foundation が Direct3D 11 のフレーム (`AV_PIX_FMT_D3D11`) を受け取るなら、描画のデバイスを包んだ FFmpeg の D3D11VA のデバイス (`av_hwdevice_ctx_alloc` に ID3D11Device を渡す) と、描画先にできる NV12 の置き場 (`BindFlags` に RENDER_TARGET、20 枚の配列) を付けて開く (`ExportSettings.D3D11Device`・`VideoEncoderSetup.D3D11Frames`)。フレームの Y と U・V の面を EGL の画像にして (`EGL_D3D11_TEXTURE_ARRAY_SLICE_ANGLE` で配列の位置も)、GPU で NV12 に変換して直接描く (VAAPI の 22.58 と同じ描き方。`AsyncReadback`)。描き終えたら (フェンス) そのままエンコーダへ渡す。読み戻しも、メモリからエンコーダへの送り直しもない |
| 同じデバイスを 2 つのスレッドで | 描画 (ANGLE、書き出しのスレッド) とエンコーダ (エンコードのスレッド) が同じ即時のコンテキストを使うので、デバイスを複数のスレッドから使えるようにする (`ID3D10Multithread::SetMultithreadProtected`)。FFmpeg の D3D11VA のデバイスには動画の機能が要るので、描画のデバイスを `D3D11_CREATE_DEVICE_VIDEO_SUPPORT` 付きで作る (作れなければ付けずに作る) |
| 使えないとき | エンコーダが Direct3D 11 のフレームを受け取らない・その設定で開けないときは、これまでどおりメモリ上のフレームで開き直す (`ExportStats.D3D11DirectError` に理由)。描けなくなったら、NV12 で読み戻す経路に戻る。デコードの取り込みに失敗したら、その種類はメモリへ写す経路に戻る (`MediaCache.GpuHardwareError`)。環境変数 `VIDEO_BUILDER_D3D11_DIRECT=0` で書き出しの直接描くのを、`VIDEO_BUILDER_GPU_FRAMES=0` でデコードの取り込みを使わない |
| タイマーの精度 | 再生中だけ `timeBeginPeriod(1)` (`WindowsScheduling.FineTimer`)。標準の約 15.6ms だと、音声のバッファを積む間隔 (10ms の `Sleep`) や画面の更新がないときの再生の時計 (8ms) が 15.6ms 刻みになる |
| 電力の制限 | 書き出しの間だけ、このプロセスの省電力の実行 (Power Throttling・EcoQoS。前面にないアプリを低いクロック・E コアで動かす) を切る (`SetProcessInformation(ProcessPowerThrottling)`。`WindowsScheduling.NoPowerThrottling`)。書き出しの間に別のウィンドウを使っても遅くならないように |

#### 確かめたこと

CI (`ci.yml` の `windows-gpu`。GPU のない Windows で WARP を使う。FFmpeg はない) で、FFmpeg を使わずに確かめる (`GpuD3D11FramesTests`)。

- デコードの取り込み: 別の Direct3D 11 のデバイスに NV12 の配列 (置き場のように高さ 48、2 枚) を作り、`D3D11FrameImport` で 7 回取り込んで (共有のテクスチャが 2 周以上する)、Y と U・V の面のテクスチャを読み戻して元の値と同じこと
- エンコーダへ直接描く: 描画のデバイスに描画先にできる NV12 の配列を作り、2 枚目の面を EGL の画像にして描き、Direct3D 11 で読み戻して、これまでの経路 (RGBA8 に詰めた NV12) と同じこと
- 数え方 (`WindowsScheduling`): 最初の 1 つで入れ、最後の 1 つで戻す

**実機 (NVIDIA・Intel・AMD の GPU) と、実際のデコーダ・エンコーダ (D3D11VA・NVENC・AMF・Quick Sync・Media Foundation) では確かめていない** (開発環境が Linux で GPU もない。WARP には動画のデコーダ・エンコーダがない)。実機では、パフォーマンスチェックで GPU 上のまま変換したフレームの数と、書き出しの速さ (`ExportStats.D3D11DirectFrames`) を確かめる。Quick Sync・Media Foundation が Direct3D 11 のフレームを受け取るかは、FFmpeg のエンコーダの対応する形式 (`pix_fmts`) で決める (受け取らなければ使わない)。開けても、エンコードの途中で失敗するドライバがあれば、`VIDEO_BUILDER_D3D11_DIRECT=0` で以前どおりにできる

#### しなかったこと

- NVDEC (CUDA) のフレームを Direct3D 11 との相互運用で取り込む: D3D11VA を先にしたので、NVIDIA の GPU でも D3D11VA で取り込める。CUDA になるのは D3D11VA が開けない形式だけ
- 描画の GPU とデコーダの GPU が違うとき (共有のテクスチャを開けない): これまでどおりメモリへ写す

---

### 22.74 Windows: 動画のデコードを描画と同じ Direct3D 11 のデバイスで行う

22.65 では、D3D11VA のデコーダは共有のデバイス (`HardwareDecoding.SharedDevice`) で開き、デコードしたフレームを毎回、描画のデバイスと共有するテクスチャへ写して (`CopySubresourceRegion`)、鍵 (keyed mutex) で受け渡していた。1 フレームごとに、フレーム 1 枚分のコピーと、デバイスをまたぐ待ち合わせがあった。CPU と GPU がメモリを共有する Snapdragon (Adreno) などでは、コピーがそのままメモリの帯域を使う。

GPU で描くときは、D3D11VA のデコーダを描画の GPU コンテキストの Direct3D 11 のデバイスで開き、デコーダの置き場をそのまま描画に取り込む。

| 項目 | 内容 |
|---|---|
| デコーダのデバイス | `GpuContext.DecoderDevice` (初めて使うときに作る)。描画のデバイス (ANGLE に渡したもの) を FFmpeg の D3D11VA のデバイスにする (`D3D11DecoderDevice`。`av_hwdevice_ctx_alloc` に `ID3D11Device` を入れて `av_hwdevice_ctx_init`)。`MediaCache` は GPU で描くとき、動画を開くときにこれを渡す (`VideoReader` の `d3d11Device`)。`HardwareDecoding.Open` は D3D11VA をまずこのデバイスで開き、開けなければ共有のデバイスで開く。デコーダの名前は「D3D11VA (描画と同じデバイス)」 |
| 置き場をシェーダから読む | FFmpeg 7.1 からの `AVD3D11VADeviceContext.BindFlags` に `D3D11_BIND_SHADER_RESOURCE` を入れる。このデバイスから作るフレームの置き場 (テクスチャの配列) すべてに付く (`BIND_DECODER` と一緒に)。ドライバによっては作れないので、デバイスを作る前に小さな置き場 (NV12・P010、2 枚の配列) を作ってみる (`D3D11.DecoderOutputReadableError`)。デコーダの置き場そのものを作れない形式は問わない。作れなければ、これまでどおり共有のデバイスでデコードする |
| 同じ即時のコンテキスト | デコーダ (デコードのスレッド) と ANGLE (描画のスレッド) が同じ即時のコンテキストを使うので、デバイスを複数のスレッドから使えるようにする (`SetMultithreadProtected`。書き出しのエンコーダ (22.65) と同じ)。FFmpeg の排他 (`lock`) は既定のミューテックス |
| 取り込み | フレームのデバイスが描画のデバイスで、置き場がシェーダから読めれば (`HardwareFrame.D3D11ShaderReadable`)、置き場の配列の位置 (`EGL_D3D11_TEXTURE_ARRAY_SLICE_ANGLE`) の Y と U・V の面を、そのまま EGL の画像にして読む (`D3D11FrameImport.ImportDirect`)。コピーも鍵もない。デコーダの命令と描画の命令は同じコンテキストで順に実行される |
| 置き場の余白 | デコーダの置き場はフレームより大きい (16 などの倍数。1080p なら 1088 行)。シェーダに Y の面のうちフレームの部分 (`extent`) を渡す (`Draw` の `texture`)。U・V の面は、フレームの部分の U・V の画素数を、シェーダで分かるテクスチャの大きさ (`textureSize`) で割って読む。ANGLE で Direct3D 11 の NV12 の U・V の面を取り込むと、GL のテクスチャは Y と同じ大きさで、左上に U・V が入っている (WARP で確かめた。U・V の面の大きさを決め打ちすると、U・V を 2 倍の速さで読んでいた)。これまでの経路 (面のテクスチャがフレームと同じ大きさ) では値は変わらない |
| フレームを持つ間 | 描いたあと、GPU が読み終えるまで (フェンス) フレームを持ち、デコーダに置き場を使い回させない (VAAPI の 22.58 と同じ `_inUse`)。そのためデコーダの置き場は多めにしてある (`extra_hw_frames` 5) |
| 使えないとき | 取り込めなければ (`YuvTextures.D3D11DirectError`)、このあとは同じデバイスのまま、これまでどおり共有のテクスチャへ写して取り込む。描画のデバイスで開けない・動画の機能 (`D3D11_CREATE_DEVICE_VIDEO_SUPPORT`) がない・置き場を読めないときは、共有のデバイスでデコードする (`GpuContext.DecoderDeviceError`)。環境変数 `VIDEO_BUILDER_D3D11_SAME_DEVICE=0` で使わない |
| 手放す順 | `GpuContext` を手放すと `DecoderDevice` も手放すが、開いているデコーダは自分の参照を持つ (Direct3D 11 のデバイスも、最後の参照がなくなるまで残る) |

使う GPU コンテキストごとにデバイスが違う (プレビューと書き出しは別) ので、デコーダはそれぞれの `MediaCache` が開いた動画ごとに、そのコンテキストのデバイスで開く。プロキシの作成・サムネイルは、これまでどおり共有のデバイス (またはソフトウェア) でデコードする。

#### 確かめたこと

CI (`windows-gpu`。WARP、FFmpeg なし) で、描画のデバイスに置き場のように大きめ (80 x 48) の NV12 の配列を作り、フレーム (62 x 34) の外に目立つ値を入れて、`ImportDirect` で 2 枚目を取り込んで RGBA にした絵が、フレームの大きさちょうどの面のテクスチャから作った絵と画素まで同じこと (U・V の 2 つの読み方とも。`GpuD3D11FramesTests`)。
Linux (Mesa) と Windows の両方で、GL だけで、余白に目立つ値を入れた大きめの面のテクスチャ (80 x 48) と、フレームの大きさちょうどの面のテクスチャ (62 x 34・61 x 33) から作った絵が画素まで同じこと (`GpuTransferTests`)。U・V の面のテクスチャが Y と同じ大きさのとき (ANGLE の取り込み方) も確かめる。余白の扱いを外すと、このテストは失敗する。

**実機と、実際の D3D11VA のデコーダでは確かめていない** (WARP には動画のデコーダがない)。実機では、パフォーマンスチェックのデコーダの名前に「描画と同じデバイス」が出ること、GPU 上のまま変換したフレームの数が増えること、`D3D11DirectError` が出ないことを見る。ドライバが置き場の読み取りに対応していない、デコードの途中で失敗するときは、`VIDEO_BUILDER_D3D11_SAME_DEVICE=0` で以前どおりにできる。

---

### 22.75 Windows on ARM: 書き出しの既定をハードウェアエンコーダ (Media Foundation) にする

Windows on ARM (Snapdragon などの ARM64 の PC) では、書き出しの画面で最初に選ぶ形式を、Media Foundation のハードウェアエンコーダ (`h264_mf`) にする。
ARM64 の PC は x64 のデスクトップより CPU が弱く、薄いノート PC が多いので、x264 (ソフトウェア) では発熱と電力の制限で書き出しが遅くなりやすい。GPU のエンコーダなら CPU をほとんど使わず、描いた絵を GPU 上のまま渡せる (22.65)。

| 項目 | 内容 |
|---|---|
| 既定 (`ExportDefaults`) | 設定の「書き出しで最初に選ぶエンコーダ」(`AppSettings.PreferredVideoEncoder`) が空のとき、ARM64 版を Windows on ARM で動かしていて (`PlatformInfo.IsWindowsArm64`)、`h264_mf` がこの PC で開ければ (`HardwareEncoders.Probe`) それを、そうでなければ x264 を選ぶ。x64 の PC・x64 版をエミュレーションで動かしているときは変わらない |
| 書き出しの画面 | ハードウェアエンコーダは裏で調べてから並べる (22.63) ので、見つかった時点で、利用者がまだ形式を選び直していなければ既定のものを選ぶ |
| おすすめの構成 (`SetupAdvisor`) | 測っていちばん速いものが既定と同じなら、設定は空のまま (既定のまま)。違えば名前を入れる。ARM で x264 の方が速ければ `libx264` を入れて、既定 (Media Foundation) に戻されないようにする。以前は x264 を空で表していたので、x264 を選んだことと既定のままを区別できなかった。今の設定と比べるときは、空を既定のエンコーダに読み替える |

確かめたこと: おすすめの構成の決め方 (ARM で Media Foundation が速いとき・x264 が速いとき・x264 からまた Media Foundation に戻るとき・Media Foundation が開けないとき) と、既定の決め方を、テストで確かめる (`SetupAdvisorTests`)。**実機 (Snapdragon X など) で、Media Foundation で書き出せることと速さは確かめていない** (22.51)。

---

### 22.76 Windows: D3D12VA のフレームも写さずに取り込む

D3D11VA の対応がない形式・ドライバでは、D3D12VA でデコードする (22.51)。以前は、D3D12VA のフレームを毎回メモリへ写して (`av_hwframe_transfer_data`)、CPU で色を変換し、GPU へ送り直していた。ハードウェアでデコードしても、1 フレームごとに GPU → メモリ → GPU の往復があった。

| 項目 | 内容 |
|---|---|
| 置き場を共有できるように | 共有の D3D12VA のデバイスを作ったあと、`AVD3D12VADeviceContext.heap_flags` に `D3D12_HEAP_FLAG_SHARED` を入れる (FFmpeg はフレームの置き場を作るときにこれを写す)。ドライバによっては共有できる NV12 のテクスチャを作れず、付けるとデコードできなくなるので、先に小さなものを作って共有のハンドルも取ってみる (`D3D12.SharedNv12Error`)。だめなら付けず、これまでどおりメモリへ写す (`HardwareDecoding.D3D12SharingError`)。環境変数 `VIDEO_BUILDER_D3D12_SHARED=0` で付けない |
| フレームの種類 | 共有できる置き場の `AV_PIX_FMT_D3D12` のフレームを `HardwareFrameKinds.D3D12` として、メモリへ写さずに持つ (`VideoReader.AcceptHardwareFrames`)。`YuvTextures` は D3D11VA のフレームを取り込めるとき、これも受け取る |
| 描画のデバイスで開く | 置き場 (`ID3D12Resource`) の共有のハンドル (`CreateSharedHandle`) を、描画の Direct3D 11 のデバイスで開く (`ID3D11Device1::OpenSharedResource1`)。開いたものは置き場ごとに覚えて使い回す (`D3D11FrameImport.OpenD3D12`)。置き場の参照も持ち、デコーダが手放したあとに同じアドレスが別の置き場に使い回されても取り違えないようにする。32 を超えたら、こちらしか持っていない (デコーダを閉じた) ものを手放す |
| 取り込み | 開いたテクスチャの Y と U・V の面を EGL の画像にして読む (22.74 の `ImportDirect` と同じ。置き場の余白の扱いも同じ) |
| 待ち合わせ | デコーダのフェンス (`AVD3D12VAFrame.sync_ctx`) は共有していないので、描画のデバイスから GPU の上では待てない。取り込む前に、デコードが終わるのを CPU で待つ (`HardwareFrame.WaitD3D12Decoded`。終わっていればすぐ戻る)。描いたあとは GPU が読み終えるまで (フェンス) フレームを持ち、デコーダに置き場を使い回させない |
| 使えないとき | 開けない (描画と違う GPU など)・取り込めないときは、D3D12VA の種類を外して、これまでどおりメモリへ写す (`MediaCache.GpuHardwareError`) |

確かめたこと: CI (`windows-gpu`。WARP、FFmpeg なし) の WARP では、Direct3D 12 の共有のテクスチャを Direct3D 11 のデバイスで開けない (NV12 だけでなく RGBA も、アダプタを指定して作った Direct3D 11 のデバイスでも `E_INVALIDARG`。アダプタの LUID は同じ)。そのため CI では次の 2 つに分けて確かめる (`GpuD3D11FramesTests`)。
- Direct3D 12 に関係しないところ: NT のハンドルで共有した NV12 (Direct3D 11 で作る) を `OpenD3D12` で描画のデバイスで開き (2 回目は開き直さない)、模様を書き込んで写さずに取り込んだ絵が、ちょうどの大きさの面から作った絵と画素まで同じこと。開いている間は元のテクスチャの参照を持ち、手放すと元に戻ること
- Direct3D 12 から開くところ: 実際に Direct3D 12 の共有の NV12 を開いて同じように確かめる。ただし、その環境で Direct3D 12 と 11 の間で RGBA のテクスチャも受け渡せない (WARP) ときは確かめない

**Direct3D 12 から Direct3D 11 へ開くところは、どこでも確かめられていない** (実機と、実際の D3D12VA のデコーダ (FFmpeg) でも)。開けないときは、D3D12VA の種類を外してメモリへ写す経路に戻るので、表示が壊れることはない。デコーダのフェンスで待つところも、CI では通らない。

---

### 22.79 Windows: 再生のスレッドを省電力 (EcoQoS) で動かさない

Windows は、前面にないアプリのスレッドを省電力 (EcoQoS。低いクロック、速いコアと遅いコアのある CPU では遅いコア) で動かすことがある。書き出しの間はプロセスの省電力を切っていた (22.65) が、再生は対象外だった。再生中にほかのウィンドウ (メモ・ブラウザなど) を使うと、描画・デコード・音声が遅いコアや低いクロックに回され、コマ落ちや音の途切れになりうる。Snapdragon の一部 (8cx など) や Intel の P コア + E コアの PC で起きやすい。

| 対象 | 内容 |
|---|---|
| 再生中のプロセス | 再生を始めてから止めるまで、このプロセスの省電力を切る (`WindowsScheduling.NoPowerThrottling`。書き出しと同じ。数を数えるので、書き出しと重なっても最後に戻す)。FFmpeg が自分で作るデコードのスレッドも含む |
| 音声のスレッド (`AudioOutput`) | スレッドの省電力を切り (`SetThreadInformation(ThreadPowerThrottling)` で EXECUTION_SPEED を自分で決めて、省電力にしない = HighQoS)、MMCSS の "Audio" に登録する (`AvSetMmThreadCharacteristics`。音声の処理を優先して動かす)。スレッドが終わるときに戻す |
| 描画のスレッド (`PreviewService`) | スレッドの省電力だけ切る。重い処理をするので MMCSS には登録しない。待っている間は電力を使わない |
| 変えなかったもの | プロキシの作成 (裏の仕事) を省電力で動かすこと: 遅いコア・低いクロックで遅くなり、プロキシを待っている利用者には遅く感じるので、しない |

Windows 以外・古い Windows (関数がない) では何もしない (`WindowsScheduling.PlaybackThread`)。

確かめたこと: CI (`windows-gpu`、x64・ARM64) で、`PlaybackThread` を使ったスレッドの省電力の設定 (`GetThreadInformation`) が「自分で決めて省電力にしない」(ControlMask 1、StateMask 0) になり、Dispose で「Windows に任せる」(0, 0) に戻ること。**実機で、再生中にほかのウィンドウを使ったときのコマ落ち・音の途切れが減るかは確かめていない** (CI のランナーは前面・裏の区別がなく、速いコア・遅いコアもない)。
