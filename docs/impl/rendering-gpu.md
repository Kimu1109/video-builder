# 実装記録: GPU 描画

[設計書](../DESIGN.md) 22 章 (実装状況) のうち、GPU 描画 (EGL / OpenGL ES・SkSL)、GPU と CPU の受け渡し、ハードウェアデコードのフレームを GPU 上のまま扱う仕組み、SkiaSharp 3 の地雷。
節の番号は 22 章の通し番号のまま (ソースコードのコメントが「設計書 22.NN」で参照している)。番号から探すときは [CLAUDE.md](../../CLAUDE.md) の索引を使う。

## この文書の節

- [22.5 GPU 描画](#225-gpu-描画)
- [22.23 使う GPU の選択 (CPU 内蔵 + 外付け)](#2223-使う-gpu-の選択-cpu-内蔵--外付け)
- [22.28 GPU 描画のプレビューを読み戻さずに表示する](#2228-gpu-描画のプレビューを読み戻さずに表示する)
- [22.52 GPU と CPU の間の受け渡しを減らす (Linux の GPU 描画)](#2252-gpu-と-cpu-の間の受け渡しを減らす-linux-の-gpu-描画)
- [22.53 SkiaSharp 3 の CPU 描画の地雷と、自前の合成 (検証中)](#2253-skiasharp-3-の-cpu-描画の地雷と自前の合成-検証中)
- [22.54 GPU 描画で SkSL を使う (SkiaSharp 3、検証中)](#2254-gpu-描画で-sksl-を使う-skiasharp-3検証中)
- [22.57 ハイブリッドの GPU の PC で、プレビューを画面の GPU で描く](#2257-ハイブリッドの-gpu-の-pc-でプレビューを画面の-gpu-で描く)
- [22.58 ハードウェアデコードのフレームを CPU に写さない・書き出しの色変換を GPU で](#2258-ハードウェアデコードのフレームを-cpu-に写さない書き出しの色変換を-gpu-で)
- [22.62 画面の描画を EGL・NVENC に CUDA のフレーム・10 ビットのフレームを GPU 上のまま](#2262-画面の描画を-eglnvenc-に-cuda-のフレーム10-ビットのフレームを-gpu-上のまま)
- [22.82 画面と共有しない GPU 描画のプレビューを、待たずに・RGBA のまま読み戻す](#2282-画面と共有しない-gpu-描画のプレビューを待たずにrgba-のまま読み戻す)

---

### 22.5 GPU 描画

| 項目 | 内容 |
|---|---|
| 方式 | 描画スレッドが画面に出さない OpenGL ES コンテキスト (EGL) を作り、その上の Skia GPU サーフェスに合成する。結果は読み戻して、プレビュー表示と出力に使う |
| GPU で処理するもの | オブジェクトの合成 (移動・拡大・回転・合成モード)、ぼかし・縁取り・シャドー・色調補正などのフィルタ、フィルタオブジェクト、シーンの入れ子 |
| CPU のままのもの | 動画のデコード、テキスト・図形の生成 (結果はキャッシュ)、クロマキー。動画の YUV → RGB の変換は、OpenGL ES 3 なら GPU で行う ([22.52](#2252-gpu-と-cpu-の間の受け渡しを減らす-linux-の-gpu-描画)) |
| 設定 | 環境設定 > 描画方式: **自動** / GPU / CPU。自動では、本物の GPU があれば GPU、なければ CPU を使う (ソフトウェア実装の OpenGL は CPU 描画より遅いため選ばない) |
| フォールバック | GPU コンテキストを作れない場合や読み戻しに失敗した場合は、自動的に CPU 描画になる |
| 出力 | プレビューと同じ方式で描く。出力用スレッドが自分の GPU コンテキストを作る |
| 対応 OS | Linux (`libEGL.so.1`)・Windows (Avalonia が同梱する ANGLE の `av_libglesv2.dll`。[22.35](windows-macos.md#2235-windows-の-gpu-描画-angle))。macOS は未対応で、CPU 描画になる |
| 確認方法 | 同じシーンを CPU と GPU で描いて比較するテスト (平均の差 0.27 / 255) |
| 実機での確認 | Linux の NVIDIA GeForce RTX 4070 Laptop GPU (NVIDIA のドライバ、`software=False`) で、GPU のテスト (`dotnet test --filter "FullyQualifiedName~Gpu"`、`VB_REQUIRE_GPU=1`) を流し、GPU 描画のテストはすべて通った (2026-11-27)。`Gpu_output_matches_cpu_output` は平均の差 0.026・最大 4。SkSL の効果 (22.54)・YUV の GPU での変換・待たない読み戻し (22.52) も CPU 描画と一致した。速さは未計測 |

---

### 22.23 使う GPU の選択 (CPU 内蔵 + 外付け)

ノート PC などで CPU 内蔵の GPU と外付けの GPU (NVIDIA など) の両方があると、これまでは EGL の既定のディスプレイ
(デスクトップの表示に使っている GPU。多くは CPU 内蔵) で描いていたため、遅い GPU が使われていた。

- GPU の一覧: EGL のデバイス列挙 (`EGL_EXT_device_enumeration` + `EGL_EXT_platform_device`) で GPU を 1 つずつ開き、
  `GL_RENDERER` の名前・DRM のデバイスファイル (`EGL_EXT_device_drm`)・レンダーノードを調べる (`GpuContext.Adapters`)。結果は覚えておく。
  ソフトウェアのもの (llvmpipe・`EGL_MESA_device_software`) も一覧に入るが、自動では選ばない。
- 環境設定の「使う GPU」: 自動 (外付けの GPU を優先) か、一覧の GPU を選ぶ。設定には `名前|デバイスファイル` を覚え、
  デバイスファイルの番号が変わっても同じ名前の GPU を選ぶ。見つからなければ自動。環境変数 `VIDEO_BUILDER_GPU` (名前の一部でもよい) が優先。
- 自動の優先度 (`GpuAdapter.Score`): NVIDIA (プロプライエタリ) > AMD Radeon RX / Pro・Intel Arc > そのほか > nouveau の NVIDIA は少し下 >
  CPU 内蔵 (Intel の UHD / Iris・AMD Radeon Graphics) > ソフトウェア。
- 開き方: 選んだ GPU のデバイスのディスプレイで、pbuffer → サーフェスなし (`EGL_KHR_surfaceless_context`) の順に試す。
  開けなければ、これまでどおりデスクトップのディスプレイ → 画面なしの Mesa。デバイス列挙がない環境・ソフトウェアしかない環境もこれまでどおり。
- プレビュー・出力・ベンチマークは、どれも `GpuContext.TryCreate` を通るので、同じ GPU を使う。
- 動画のデコードも合わせる (`HardwareDecoding.DeviceHint`): NVIDIA を選んだら NVDEC (CUDA) を先に、Intel / AMD を選んだら
  VAAPI を先に、その GPU のレンダーノードで開く (指定しないと VAAPI は既定のデバイス = 多くは CPU 内蔵になる)。
  選び直したら、デコードのデバイスを作り直す (`HardwareDecoding.ResetDevices`)。
- 実機 (内蔵 + NVIDIA) では確かめていない。この環境では Mesa のソフトウェアの GPU で、列挙と、ID を指定して開けることを確かめた。

---

### 22.28 GPU 描画のプレビューを読み戻さずに表示する

以前は GPU で描いた絵を毎フレーム読み戻し (`ReadPixels`。GPU の処理が終わるのを待ち、1080p で 8 MB を写す)、
それを Avalonia が画面の描画のためにまた GPU へ送っていた。

| 項目 | 内容 |
|---|---|
| 仕組み | Avalonia の画面の描画 (コンポジタ) が OpenGL でテクスチャの共有に対応していれば (`IOpenGlTextureSharingRenderInterfaceContextFeature`)、それと共有する GL コンテキストを作り (`SharedPreviewTarget`)、描画のスレッドの Skia をそのコンテキストで動かす (`GpuContext.FromExternal`)。共有のテクスチャ (最大 3 枚を順に使う) に直接描き (`RenderEngine.RenderToGpuSurface`)、`CompositionDrawingSurface` に渡して、`PreviewView` の子のビジュアルとしてフレームの位置に出す。読み戻しも、メモリ上の複製も、送り直しもない |
| 同期 | 画面に渡す前に、GPU の処理が終わったことを確かめる。GL (Linux) ではフェンスを置いて待たずに次のフレームを組み立て、GPU に渡す直前に前のフレームのフェンスを待って画面に渡す ([22.55](linux.md#2255-linux-の高速化-画面と共有するプレビューvaapi-のエンコードreadytorun))。Direct3D 11 (Windows) も同じくフェンスで待たずに組み立て、フェンスを待ってから鍵 (keyed mutex) を画面の描画に渡す ([22.64](windows-macos.md#2264-windows-の高速化-共有のプレビューで待たないreadytorunffmpeg-の-gpu-機能の明示))。画面に出ている・出す途中・GPU を待っているテクスチャには描かない (次の絵に切り替わったら空く。最大 4 枚) |
| 選択の枠 | 子のビジュアルはコントロール自身の描画より上に出るので、選択の枠は別の層 (`PreviewView.Selection`) に描いて上に重ねる |
| 使う条件 | Linux (Windows は Direct3D 11 の共有テクスチャで。[22.35](windows-macos.md#2235-windows-の-gpu-描画-angle))・描画方式が GPU (自動を含む)・画面の GPU と描画に選んだ GPU が同じ (`GL_RENDERER` で比べる。違う GPU の間では共有できないので、これまでどおり読み戻す。環境設定の「プレビューを描く GPU」を「画面の表示と同じ GPU」にすると、選んだ GPU と違っても画面の GPU で描いて共有する。[22.57](#2257-ハイブリッドの-gpu-の-pc-でプレビューを画面の-gpu-で描く))・自動のときは画面の GPU がソフトウェアでない。`--screenshot` のときは使わない (ウィンドウを画像に描く方法では写らないため)。環境変数 `VIDEO_BUILDER_SHARED_PREVIEW=0` で使わない、`=1` で条件を問わず使う |
| 表示 | 使っているときは、描画方式の説明に「画面と共有」と出る。使える環境なのに使わないときは理由を添える |
| 使えないとき | ヘッドレス・Vulkan・ソフトウェアの画面の描画など。これまでどおり読み戻して `PreviewView` が描く (UI のテストはこちらを通る) |

確かめたこと: Xvfb + Mesa のソフトウェアの GL (llvmpipe) で Avalonia の画面の描画を OpenGL にして (検証用に llvmpipe の除外を外して起動)、
共有のテクスチャで出した画面と、読み戻して出した画面を比べて同じ (RMSE 0.00003) こと、再生中にウィンドウの大きさを 2 回変えても
表示が続き、正しい向き・位置であること。実際の GPU での速さは測れていない。

---

### 22.52 GPU と CPU の間の受け渡しを減らす (Linux の GPU 描画)

GPU 描画のときに、フレームが GPU と CPU の間を往復する回数と量を減らす。画面との共有 ([22.28](#2228-gpu-描画のプレビューを読み戻さずに表示する)) で残っていた、書き出しと動画の素材の経路が対象。

| 手法 | 内容 |
|---|---|
| 書き出しは RGBA のまま読み戻す | GPU の描画先は RGBA なので、BGRA で読み戻すと読み戻しのたびに R と B を入れ替える処理が入っていた。書き出し (動画・連番 PNG) では RGBA のビットマップで受け取り (`RenderEngine.ReadbackColorType`)、FFmpeg には RGBA として渡す (`MediaWriter.PrepareVideoFrame(…, rgba: true)`)。GPU が使えなくなって CPU で描くときは、BGRA で描いてから並べ替える (CPU 描画は BGRA が前提) |
| レベル補正・ポスタリゼーションを GPU のまま | 以前は GPU 描画中も読み戻して CPU の表引きをしていた。Skia の表のカラーフィルタ (`SKColorFilter.CreateTable`。アルファを外してから表を引き、掛け戻す。CPU と同じ考え方) で、読み戻さずに処理する (`Effects.ApplyLut`)。フィルタオブジェクトでも同じ |
| 動画のフレームを YUV のまま GPU へ | 以前は CPU で YUV → BGRA に変換してから (1080p で約 2.5 ms)、4 バイト/画素を GPU へ送っていた。GPU 描画中は、デコードしたままの YUV を GPU へ送り (4:2:0 なら 1.5 バイト/画素)、GPU で RGBA にする。ソフトウェアでデコードしたフレームは、複製せずにデコーダのフレームを参照して持つ |
| 書き出しの読み戻しを待たない | `SKSurface.ReadPixels` は GPU が描き終えるまで待つ。書き出しでは、描き終えたら読み戻しの命令だけを出し (`glReadPixels` を PBO へ + フェンス)、次のフレームを描いてから受け取る (`AsyncReadback`。2 枚分)。GPU がフレーム N を描く間に、CPU はフレーム N-1 の色変換を進める。受け取った PBO を写さずに、そのまま YUV に変換する |

#### YUV のまま送る仕組み

| 項目 | 内容 |
|---|---|
| 対象 | 8 ビットの YUV420P・YUV422P・YUV444P (J 形式も)・NV12 (ハードウェアデコードの転送結果)。透明な部分のある動画 (アニメーション WebP・GIF) は除く |
| デコーダ側 | `VideoReader.PreferYuv` のとき、BGRA に変換するかわりに YUV のフレームを置き場ごとに持つ。先読み中も前のフレームを描けるよう、置き場を 2 つ使う決まり (`PinCurrentFrame`) は BGRA と同じ。縮めるとき (`OutputDivisor`) は YUV のまま縮める。V4L2 のデコーダは受け取り用の置き場が少ないので、参照を持たずに複製する。`TryGetYuv` で面を、`EnsureBgra` で BGRA を受け取る (GPU へ送れなかったとき) |
| GPU 側 | `YuvTextures`。SkiaSharp 2.88 には YUV の画像を作る API (`SKYuvaPixmaps`) がなく、SkSL も描画時に落ちるので、OpenGL ES 3 を直接使う。Y・U・V の面を R8 / RG8 のテクスチャに送り (`GL_UNPACK_ROW_LENGTH` で行の余白を飛ばす)、自前のシェーダで RGBA8 のテクスチャに描いて、`SKImage.FromTexture` で包む。使い終えたテクスチャは戻ってきて使い回す。GL を使ったあとは `GRContext.ResetContext` で Skia に知らせる |
| 色 | CPU 描画と同じ絵になるように、sws の既定に合わせる。係数は BT.601 (J 形式はフルレンジ、ほかはリミテッド)。U・V は補間せずに 2x2 画素で同じ値 (sws の拡大縮小しない変換と同じ)。NV12 は sws の振る舞いが CPU の種類で違う (x64 は縦だけ補間し、U・V の行 k が Y の行 2k+1 の位置にあるとみなす。arm64 の NEON 版は補間しない)。初めて使うときに小さな NV12 を sws で変換して調べ (`VideoReader.SwsInterpolatesNv12ChromaVertically`)、同じ読み方にする |
| 使わないとき | OpenGL ES 3 でも OpenGL 3 でもない (画面と共有するデスクトップの OpenGL も使う。[22.55](linux.md#2255-linux-の高速化-画面と共有するプレビューvaapi-のエンコードreadytorun))・シェーダを作れない・U・V を間引いた形式で幅か高さが奇数 (sws が別の変換を使うので絵が合わない)・行の長さが画素の大きさで割り切れない。これまでどおり BGRA で送る。環境変数 `VIDEO_BUILDER_GPU_YUV=0` で使わない |

#### 読み戻しを待たない仕組み

| 項目 | 内容 |
|---|---|
| 描画先 | 自前の GL テクスチャ (RGBA8) を `SKSurface.Create(GRContext, GRBackendTexture, TopLeft, Rgba8888)` で包んで、Skia に描かせる。同じテクスチャを付けた自前の FBO から読む |
| 順番 | フレーム N を描く → Skia の命令を GL に出す (`Flush`) → `glReadPixels` (PBO へ) とフェンス → フレーム N-1 のフェンスを待って PBO を読み、色変換して、音声と一緒にエンコードの待ち行列へ。GL の命令は出した順に実行されるので、同じ描画先に次のフレームを描いても、前の読み戻しの中身は変わらない |
| 失敗したとき | 作れない (OpenGL ES 3 でないなど) ときは、これまでどおり。途中で読み戻せなかったときは、読み戻しをやめ、受け取っていないフレームも含めてこれまでどおり描き直す (順番は保つ)。`ExportStats.AsyncReadbackFrames`・`AsyncReadbackError` で分かる。環境変数 `VIDEO_BUILDER_ASYNC_READBACK=0` で使わない |
| 対象 | 動画の書き出し。連番 PNG は PNG の圧縮が大半なので、これまでどおり |

#### 確かめたこと

Mesa のソフトウェアの GL (llvmpipe, OpenGL ES 3.2) で、テスト (`GpuTransferTests`) を流した。

- RGBA で読み戻した絵が BGRA と同じ (差 0)。GPU で書き出した動画が CPU で書き出したものと同じ色 (R と B が入れ替わっていない)。連番 PNG も同じ。
- レベル補正・ポスタリゼーション: オブジェクトにかけたとき平均の差 0.015、フィルタオブジェクトで 0.006 (ポスタリゼーションの段の境目ちょうどの色で、1 段ずれる画素がある)。
- YUV のまま送ったフレーム: x264 (YUV420P)・VP9 の動画で、CPU 描画との平均の差 0.9・最大 3。面を直接作って sws と比べると、YUV420P・YUVJ420P・YUV422P・YUVJ444P・YUV444P (37x23)・NV12 (下端の 2 行を除く) で最大 3。
- 読み戻しを待たない書き出し: 動く図形の 12 フレームが、CPU で書き出したものとフレームごとに同じ (順番がずれていない)。3 フレームで失敗させても、残りがこれまでどおり書き出される。

**実際の GPU での速さは測れていない** (開発環境に GPU がない)。llvmpipe では GPU の処理も CPU で動くので、シェーダでの色変換は sws より遅い (1080p の書き出しで 78 fps → 65 fps、読み戻しを待たないと 70〜76 fps)。描画方式の「自動」はソフトウェアの GL を選ばないので、ふだんはこの経路にならない。実際の GPU では、CPU の色変換 (1080p で約 2.5 ms/フレーム) と送る量が減り、読み戻しの待ちが色変換と重なるはず。`GpuTransferTests.Report_gpu_export_speed` を、環境変数を変えて (`VIDEO_BUILDER_GPU_YUV=0`・`VIDEO_BUILDER_ASYNC_READBACK=0`) 流すと比べられる。

残っていること: ~~動画の書き出しで、YUV への変換も GPU で行う、ハードウェアデコードのフレームを CPU に写さずに使う、VAAPI のエンコードに GPU 上のフレームを渡す~~ (この 3 つは [22.58](#2258-ハードウェアデコードのフレームを-cpu-に写さない書き出しの色変換を-gpu-で) で入れた)、ピクセルを直接扱うほかの効果 (モザイク・グローの明部抽出など) を GPU で処理する (SkiaSharp 3 への更新が必要)。

---

### 22.53 SkiaSharp 3 の CPU 描画の地雷と、自前の合成 (検証中)

Avalonia 12・SkiaSharp 3.119 への移行を検証している (まだ取り込んでいない)。SkiaSharp 3 以降の CPU 描画には、2.88 にない遅い経路がある。

#### 測った結果 (1080p、Linux x64、AVX2 の CPU。Avalonia を使わない小さなプログラムで、SkiaSharp だけを入れ替えた)

| 描き方 | 2.88.9 | 3.119.4 |
|---|---|---|
| BGRA の描画先に SrcOver で画像を描く | 0.79 ms | 1.10 ms (`SKSamplingOptions` を明示すると 0.61 ms) |
| RGBA の描画先に SrcOver で描く | 2.16 ms | 15.5 ms |
| 加算・スクリーン・乗算 (`SKPaint.BlendMode`・`SKBlender` のどちらでも) | 0.6〜3.0 ms | 20〜29 ms |
| 単色の塗り (加算) | 2.2 ms | 21 ms |
| SkSL のブレンダー・シェーダー (`SKRuntimeEffect`) | (2.88 では描画時に落ちる) | 83〜156 ms |

- 速いのは「BGRA の描画先に SrcOver」だけ。それ以外は汎用の描画経路 (ラスタパイプライン) を通り、1 画素あたり約 10 ns かかる。色空間の有無は関係ない。SkiaSharp 4.157 でも同じ。
- SkSL は CPU では高速化されていない (SkiaSharp の説明にも「CPU is NOT accelerated and may be very slow」とある)。SkSL は GPU 描画でだけ使う。
- 2.88 の地雷: RGBA の描画先は BGRA の 2〜3 倍遅い。画像をシェーダーにして塗るのは `DrawImage` より遅い。

#### CPU 描画での回避: 自前の合成 (`PixelBlend`)

CPU 描画では、Skia には「BGRA の描画先に SrcOver で描く」ことだけをさせる。

| 項目 | 内容 |
|---|---|
| 手順 | 重ねる絵を、範囲だけの作業用の BGRA の画像に SrcOver で描き (拡大縮小・回転・不透明度・アンチエイリアスはここで)、背景と自前で合成する |
| 式 | Skia の合成モードと同じ (乗算済みアルファの値で計算)。加算・減算・乗算・スクリーン・比較 (明/暗)・差の絶対値は 16 ビットの整数で 8 画素ずつ (SIMD)、オーバーレイ・ハードライト・焼き込みカラー・カラー・輝度は浮動小数点で 1 画素ずつ。どちらも行ごとに並列 |
| 減算 | 以前の描き方 (背景を反転 → 加算 → もう一度反転) と同じ結果 (色は max(d - s, 0)、アルファは 1)。以前は反転を画面全体に 2 回かけていたが、絵の範囲だけを計算する |
| Skia に任せるとき | GPU 描画・クリップが矩形でない・遠近の変換でカメラの後ろに回る角がある・範囲が大きすぎる |
| 確かめ方 | 乱数の絵 (半透明を含む) で Skia の合成モードと比べて最大の差 2 (加算・スクリーン・カラー・減算は一致)。回転・拡大・半透明のオブジェクトを描いて Skia で描いたものと比べて最大の差 2 (`PixelBlendTests`) |

1080p で画面の大半を覆うオブジェクトを 1 つ重ねる時間 (Release、準備運転のあと):

| 合成モード | 2.88 | 3.119 + Skia | 3.119 + 自前の合成 |
|---|---|---|---|
| 加算 | 1.9 ms | 13 ms | 2.5 ms |
| 減算 | 6.1 ms | 55 ms | 2.7 ms |
| 乗算 | 2.7 ms | 14 ms | 3.6 ms |
| スクリーン | 2.0 ms | 13 ms | 3.1 ms |
| オーバーレイ | 3.2 ms | 14 ms | 4.6〜5.1 ms |
| 輝度・カラー | 7.0 ms | 30 ms | 6.1〜7.1 ms |

2.88 との残りの差 (0.5〜2 ms) は、作業用の画像を用意して描く分。

#### 効果の中の合成

効果の中で合成モードを使う描画も、CPU 描画では同じ方法で自前で合成する。

| 項目 | 内容 |
|---|---|
| 描画先のピクセル | SkiaSharp の `SKCanvas` からは描画先のピクセルを取り出せないので、CPU 描画で canvas を作るところ (`Redraw` の帯ごとの描画 `PixelOps.DrawParallel`・自前の作業用レイヤー) で、canvas と描画先のピクセルの組を覚えておく (`PixelBlend.Register`) |
| `PixelBlend.Draw` / `DrawImage` | paint の合成モードで 1 つ描く。CPU 描画なら作業用の画像に SrcOver で描いて自前で合成、GPU 描画ならそのまま Skia で描く |
| `PixelBlend.BeginLayer` | `SaveLayer(合成モード)` 〜 `Restore` の代わり。CPU 描画なら自前の作業用の画像、GPU 描画なら Skia のレイヤー |
| マスク | DstIn (d·sa)・DstOut (d(1 - sa))・SrcATop (s·da + d(1 - sa))・SrcOver も自前で合成する。DstIn は描いていない所の背景を消すので、作業用の画像の範囲は描くものとちょうど同じにする (画像を整数の位置に描くとき) |
| 置き換えたもの | 拡散光・閃光・反射・内側の影・光彩・発光・周辺減光・グラデーション・文字アート・光漏れ・縁取り (縁だけ)・虹色 (アニメーション効果)・形のワイプ・光漏れ (トランジション)・画像/動画ファイル合成 |
| 置き換えないもの | レンズフレア (グラデーションの円を 1 つずつ作業用の画像に描くと、Skia で直接描くより遅い)、矩形でないクリップの中の描画 (トランジションの境界線・ページめくりの影) |
| 縁取り (縁だけ) | 縁だけのときは Skia の画像フィルタ (太らせる → 色 → ぼかし) を使っていたが、SkiaSharp 3 の CPU 描画では 1080p で 310 ms かかる (2.88 は 6 ms)。縁だけのときも自前の処理 (`BorderOnCpu` の `only`) で描く (7.5 ms) |
| 確かめ方 | 効果ごとに、CPU 描画で自前の合成と Skia の合成で描いて比べ、最大の差 3 (`PixelBlendTests.Effects_with_blend_modes_render_the_same_as_with_skia`)。縁だけの縁取りは、Skia の画像フィルタで描く GPU 描画と比べて最大の差 2 |

#### SrcOver でも遅いもの (置き換えていない)

1080p、SrcOver で描いたとき:

| 描き方 | 2.88.9 | 3.119.4 |
|---|---|---|
| グラデーションの矩形 | 0.6 ms | 23 ms |
| カラーフィルタ (色の行列) で画像を描く | 9.8 ms | 61 ms |
| 画像を回転 (補間 Low) | 10 ms | 36 ms |
| 画像を 2 倍に拡大 (補間 High) | 48 ms | 100 ms |
| 単色の矩形・補間なしの画像・図形・線・文字・`SaveLayer`・ぼかしのフィルタ | ほぼ同じ | ほぼ同じ |

グラデーションを使う効果 (光漏れ・虹色・レンズフレア・グラデーション・周辺減光など) は、自前の合成にしても 2.88 の 1.5〜3 倍かかる。動画編集は GPU 描画を主に使うので、CPU 描画ではこれで十分とする。

#### 原因 (推測)

SkiaSharp 3 以降の Linux x64 版は、Spectre の対策として `-mretpoline` 付きでビルドされている (SkiaSharp の `native/linux/build.cake`)。3.119.4 のライブラリには、retpoline を通る呼び出しが 22,340 か所ある (2.88.9 は 0)。Skia の汎用の描画経路は、画素を処理する段階を関数ポインタでつないで動くので、retpoline の影響を強く受けると考えられる。arm64 版は別の対策 (`-mharden-sls=all`) なので、影響は小さいはず (未計測)。retpoline なしでビルドしたライブラリでは確かめていない。

注意: Debug 構成のテストでは SIMD の計算が最適化されないので、速さは Release で、準備運転のあとに測ること。効果の速さを測るときは、フィルタ結果のキャッシュが効かないように、毎回元の絵を変えること。

---

### 22.54 GPU 描画で SkSL を使う (SkiaSharp 3、検証中)

SkiaSharp 2.88 では SKRuntimeEffect (SkSL) が描画時に落ちたので、ピクセルを直接扱う効果は GPU 描画中も絵を読み戻して CPU で処理していた
(GPU が描き終えるのを待ち、写して、また GPU に送る)。SkiaSharp 3 では GPU で動くので、読み戻さずに GPU のまま処理する (`Effects/Common/GpuShaders.cs` と、各分類の `*.Gpu.cs`)。
SkSL は CPU 描画では高速化されていない (22.53) ので、CPU 描画ではこれまでどおり C# の処理を使う。

| 項目 | 内容 |
|---|---|
| 仕組み | SkSL は一度だけコンパイルして使い回す (`SKRuntimeEffect` は書き換えられないので、プレビューと書き出しのスレッドで共有できる)。効果の絵を子のシェーダー `image` (補間なし) として渡し、同じ大きさの GPU の描画先に描く (`ApplyGpuShader`)。コンパイルできない・GPU 描画でないときは、これまでどおり |
| クロマキー | `PixelOps.ChromaKey` と同じ式 (アルファを外してから HSV。色相・彩度の距離で残す割合)。プレビューでも正確な計算 (CPU のプレビューは 6 ビットの表で近似) |
| 明るい所だけを残す | 光彩・発光・閃光のしきい値。`PixelFx.BrightPass` と同じ式 (整数の明るさ・なめらかな切り替え) |
| シャープ | ぼかしは Skia の GPU のぼかし (端は延ばす)、差を強める計算を SkSL で。CPU のぼかし (自前の 8 ビットの重み) とは少し違う |
| 方向ブラー・放射ブラー | `PixelFx.DirectionalBlur` / `RadialBlur` と同じく、2 か所の平均を、ずらす量を半分ずつにして繰り返す。1 回を 1 枚の描画にする (`MultiPassOnGpu`)。読み方 (8 ビットの重みの双線形補間) と平均の丸め (回ごとに切り上げ・切り捨て) も CPU と同じ。方向ブラー・放射ブラー・モーションブラー・閃光の光の筋・光彩の十字の筋・トランジション (ズーム・何処からともなく登場など) で使う |
| 読む位置を変える効果 | 色収差・ラスター・波紋・極座標・ずらし (移動・拡大・回転)・万華鏡。読む位置を計算して、CPU と同じ補間で読む 1 回の描画。絵の外の読み方 (透明・端のピクセル・横は繰り返し) は子のシェーダーのタイルで決める |
| 色を変える効果 | LUT (3D LUT は半精度の画像にして 8 点の補間)・トーンカーブ・シャドウ/ハイライト・グラデーションマップ・ルック・色相変換・カラーキー・ルミナンスキー。`MapColors` と同じ式を 1 回の描画で |
| ぼかしを使う効果 | リムライト・ベベル・縁ぼかし (アルファのぼかしは Skia の GPU のぼかし)・輪郭抽出 |
| マスごとの効果 | モザイク・ドット絵化: マスの平均を 1 画素 = 1 マスの小さな画像に描いてから、補間なしで広げる (`CellsOnGpu`)。SkSL のループは回数が定数で展開され、2 重ループは 32 × 32 までなので、それより大きいマスは横の合計 (1 行ぶん) → 縦の合計の 2 段で求める (`BigCellSums`)。1 重のループは 1025 回まで通るので、1 回の描画で 1024 個ずつの塊を合計し、マスが 1024 より大きければ塊をもう一度合計する。合計 (最大 16384² × 255) とマスの画素の数 (最大 16384²) は 24 ビットを超えうるので、4096 単位の上位と下位に分けて持ち、割り算は浮動小数点の見積もりを正確な整数の差で直す (`divHL`)。マスの大きさに上限はない (トランジションのピクセル化はマスが絵より大きくなりうる) |
| 乱数・格子を使う効果 | SkSL には整数のビット演算がなく `PixelFx.Hash` を GPU で同じに計算できないので、乱数 (行ごとのずれ・ブロックごとの乱数・`ValueNoise` の格子) は CPU で作り、24 ビットの値の小さな画像 (`ValueImage`) で送る (送るのは GPU を待たない)。ノイズ・フィルム粒子・VHS・グリッチ・水彩の紙のむら・トランジション (ディゾルブ・グリッチ・焼けて消える・フィルム焼け) |
| 区切りを CPU で決める | 「x / 幅 の切り捨て」で決める列・行の番号は、GPU が割り算を逆数の掛け算にして境目ちょうどで 1 つずれることがあるので、CPU で求めて 1 列の画像 (`IndexImage`) で送る (ブラウン管の格子・グリッチのブロック・ルールワイプ・ASCII アートの点) |
| 途中の値を持つ | GLES の GPU 描画では 32 ビット浮動小数点の描画先を作れず 16 ビットでは足りないので、0〜1 の値を 8 ビットの RGBA の RGB に 24 ビットで持たせる (`enc24` / `val24`)。スケッチのぼかし (箱型 6 回)・カーソル点滅の最大 (32 個ずつ) |
| そのほか専用の計算 | ブラウン管・網点・スケッチ (ぼかしは半径 512 までは 1 回の描画、それより大きければ絵の中の範囲を 1024 個ずつの塊に分けて順に足す。上限なし)・油絵/水彩 (4 区画の平均とばらつき。区画の合計は総和の表 (左上からの累積和) 4 か所の足し引きで求める (筆の大きさに上限なし)。以前は筆 15 までを 1 回の描画で窓を足して求めていたが、Windows の GPU で CPU と違う区画を選ぶ画素が多かった (平均の差 0.36) ので、どの大きさでも総和の表を使う。累積和は 24 ビットを超えるので 4096 単位の上位・下位に分けて持ち、平均は商を正確な整数で求める。(明るさ - 128)² は ×64 して 256 進 3 桁で足すので、1/128 未満のばらつきは 0 とみなす (一色の区画どうしの順を CPU とそろえるため))・レンズブラー (サンプルの位置と重みを画像で送る。大きな半径は GPU で縮小)・球体・渦巻き・膨張/収縮・魚眼・ミラータイル・マップでずらす・インターレース解除・旗 |
| ASCII アート | マスの色と文字を SkSL で求め、文字は Skia で描く: 行ごと・文字ごと・列の偶数/奇数ごとに、そのすべてのマスにその文字を描き、色を決めるシェーダーで違う文字のマスを消す (左右に重なる所は帯で描き分けて CPU と同じ順)。Skia は文字の縁の濃さ (ガンマ) を塗りの色から決めるが、シェーダーの色では中間の値を使うので、縁や網目の文字の半端な画素が少し違う (平均 0.9 程度) |
| カーソル点滅 | 最後の行のまとまりと右端を、32 個ずつの最大を何回か取って GPU で求め、棒も SkSL で描く (位置を CPU に戻さない)。余白は棒が届きうるいちばん外まで付ける |
| 読み戻しの回数 | `Effects.GpuReadbacks` で数える (読み戻す絵が GPU のテクスチャのとき)。上の効果では 0 回になる (シャープは以前 2 回) |
| 確かめ方 | 効果ごとに、GPU 描画で SkSL と以前の描き方 (読み戻して CPU の処理) で描いて比べる (`GpuShaderTests`、95 通り)。ほとんどは平均の差 0.0 (最大 0〜1)。平均の差は 0.3 まで (ぼかしを Skia で作るものと ASCII アートは 1.0 まで)。SkSL では読み戻しが 0 回であることも確かめる。llvmpipe に加えて、実機の NVIDIA GeForce RTX 4070 Laptop GPU (Linux) でもすべて通った (2026-11-27) |
| 速さ | 開発環境の GPU はソフトウェア (llvmpipe) で、読み戻しがメモリのコピーにすぎず、GPU の処理も CPU で動くので、速さの差はほとんど出ない (シャープは GPU のぼかしの分だけ遅い)。実際の GPU では、読み戻しの待ちがなくなるぶん速くなるはず (未計測) |

まだ読み戻すもの: プラグインのピクセル効果 (`IPixelEffect`。C# の処理なので GPU では動かせない)。

---

### 22.57 ハイブリッドの GPU の PC で、プレビューを画面の GPU で描く

CPU 内蔵の GPU で画面を出し、外付けの GPU で描く PC (ハイブリッドの GPU のノート PC など) では、描画の GPU の自動の選び方 (外付けを優先) と、画面との共有 ([22.28](#2228-gpu-描画のプレビューを読み戻さずに表示する)) の条件 (同じ GPU) がぶつかり、プレビューは毎フレーム読み戻して画面の GPU へ送り直していた。

| 項目 | 内容 |
|---|---|
| 設定 | 環境設定 > 描画 >「プレビューを描く GPU」: **使う GPU と同じ** (既定。これまでどおり) / **画面の表示と同じ GPU (読み戻さない)**。Linux だけに出す (Windows は画面の表示も「使う GPU」で行う。[22.35](windows-macos.md#2235-windows-の-gpu-描画-angle)) |
| 画面の表示と同じ GPU のとき | 選んだ GPU が画面の GPU と違っても、画面と共有するコンテキスト (画面の GPU) で描く。読み戻しと送り直しがなくなる。出力 (書き出し) と動画のデコードは、これまでどおり「使う GPU」で行う。画面の GPU がソフトウェアなら、自動のときは使わない (CPU 描画の方が速い) |
| 既定を変えない理由 | 重い効果では、CPU 内蔵の GPU で描く方が、外付けの GPU で描いて読み戻すより遅いことがある。どちらが速いかは PC と効果で変わり、開発環境 (GPU なし) では測れない。共有しないときは、理由に「プレビューを描く GPU で、画面の表示と同じ GPU にすると共有できる」と書く (描画方式の説明・パフォーマンスチェックに出る) |
| 確かめたこと | 判定 (`PreviewService.GlSharingAllowed`) のテスト: 画面が Intel・描画が NVIDIA のとき、既定では共有しない、設定を変えると共有する、同じ GPU なら設定にかかわらず共有する、画面がソフトウェアなら自動のときは使わない。環境設定に行が出ることを画面で確かめた。実際のハイブリッドの GPU の PC では確かめていない |

---

### 22.58 ハードウェアデコードのフレームを CPU に写さない・書き出しの色変換を GPU で

[22.52](#2252-gpu-と-cpu-の間の受け渡しを減らす-linux-の-gpu-描画) で残っていた 3 つを入れた。どれも Linux の GPU 描画のとき。

| 手法 | 内容 |
|---|---|
| VAAPI のフレームを DMA-BUF で取り込む | 以前は GPU でデコードしたフレームを毎回メモリへ写し (`av_hwframe_transfer_data`)、また GPU へ送っていた。`av_hwframe_map` で DRM PRIME (DMA-BUF) として取り出し、`EGL_EXT_image_dma_buf_import` (並び方 (modifier) があれば `_modifiers` も) で EGL の画像にして、GL のテクスチャにする (`EglDmaBuf`)。VAAPI は NV12 を R8 (Y) と GR88 (U・V) の 2 つの層で返すので、YUV のまま送るときと同じシェーダでそのまま RGBA にできる |
| NVDEC のフレームを CUDA から GL へ | CUDA と GL の相互運用 (`cuGraphicsGLRegisterImage`)。Y・U・V の面のテクスチャを CUDA に登録し、フレームのストリームの上で `cuMemcpy2DAsync` で GPU の中で写す (`CudaGl`)。`libcuda.so.1` は実行時に読む (なければ使わない)。GL が NVIDIA の GPU のときだけ |
| 書き出しの色変換を GPU で | 以前は RGBA で読み戻して、CPU の sws でエンコーダの形式にしていた。エンコーダの形式が 8 ビットの NV12 か YUV420P なら、読み戻す前に GPU のシェーダで変換し (`GpuYuvExport`)、1.5 バイト/画素だけ読み戻す。変換先は RGBA8 のテクスチャで、1 画素に 4 つの値を詰める (OpenGL ES 3 で必ず読み戻せる形式は RGBA だけのため)。色の式は sws と同じ (高さ 720 以上は BT.709、それより小さければ BT.601。リミテッドレンジ)。U・V は 2x2 画素の平均。x264 (YUV420P) にも効く |
| VAAPI のエンコーダのフレームへ直接描く | VAAPI でエンコードするときは、エンコーダのフレームの置き場から 1 つ取り (`MediaWriter.AllocateHardwareFrame`)、書き込み用に DMA-BUF として取り出して EGL で取り込み、その Y・U・V の面へ直接 NV12 を描く。描き終えたら (フェンス) そのままエンコーダへ渡す (`PrepareHardwareFrame`)。CPU を一度も通らない |

#### GPU 上のまま持つ仕組み

| 項目 | 内容 |
|---|---|
| デコーダ側 | `VideoReader.AcceptHardwareFrames` に受け取れる種類 (VAAPI・CUDA) を指定すると、その種類の 8 ビットの NV12 のフレームは写さずに、置き場にフレームの参照を持つ (`HardwareFramesKept`)。描画のスレッドが `TryTakeHardwareFrame` で参照を受け取る。受け取らずに `TryGetYuv`・`EnsureBgra` を呼べば、そこで初めてメモリへ写す (取り込めなかったときの戻り道)。参照を持つ分、デコーダの置き場を 4 つ多く用意する (`extra_hw_frames`) |
| 描画側 | `YuvTextures.ConvertHardware`。元の大きさなら、メモリへ写したときと同じ読み方 (CPU 描画と同じ絵)。縮めてデコードするとき (プレビュー) は、出力を縮めた大きさで描き、テクスチャの補間 (双線形) で縮める (以前は sws で YUV のまま縮めていた) |
| 待ち合わせ | VAAPI: 取り出すときに FFmpeg がデコードの終わりを待つ (`vaSyncSurface`)。描いたあとはフェンスを置き、GPU が読み終えるまでフレームを手放さない (デコーダが置き場を使い回すため。溜まりすぎたら待つ)。CUDA: 写す命令はデコードと同じストリームに出し、`cuGraphicsUnmapResources` で GL がテクスチャを使う前に終わることが保証される |
| 使えないとき | 画面と共有するコンテキスト (GLX) では DMA-BUF を取り込めない (EGL のディスプレイがない)。CUDA は GLX でも使える。取り込めなかった種類は、その描画では使わない (`MediaCache.GpuHardwareError` に理由)。描画の GPU とデコードの GPU が違うと、多くは取り込めない (NVIDIA の GL に Intel のタイル化された DMA-BUF を渡すと `EGL_BAD_MATCH`)。環境変数 `VIDEO_BUILDER_GPU_FRAMES=0` で使わない |

#### 書き出しの経路

`AsyncReadback` (読み戻しを待たない。22.52) の中で、次の順に試す。途中で使えなくなったら、次の方法に戻る (順番は保つ)。

1. VAAPI のエンコーダのフレームへ直接描く (`EnableDirect`。エンコーダが VAAPI・GPU で NV12 に変換できる・EGL で DMA-BUF を取り込める)。`ExportStats.VaapiDirectFrames`・`VaapiDirectError`。環境変数 `VIDEO_BUILDER_VAAPI_DIRECT=0` で使わない
2. GPU で NV12 / YUV420P にしてから読み戻す (`ExportStats.GpuYuvFrames`・`GpuYuvError`)。環境変数 `VIDEO_BUILDER_GPU_YUV_EXPORT=0` で使わない
3. これまでどおり RGBA で読み戻して sws で変換する

#### 確かめたこと

Intel UHD Graphics 770 (Alder Lake-HX、iHD のドライバ 24.1、Mesa) と NVIDIA GeForce RTX 4070 Laptop GPU (ドライバの GL) の載ったノート PC で、FFmpeg 9 (`--enable-vaapi --enable-libdrm --enable-nvdec`) を使って確かめた (2026-11-27)。

- 取り込んだフレームの色: x264 の 640x360 の動画を、GPU 上のまま変換したものと CPU 描画 (メモリへ写して sws) で比べて、平均の差 0.92〜0.95・最大 3〜4 (YUV のまま送る 22.52 と同じ程度)。縮めてデコードするとき (1/2) は平均 0.96〜1.06・最大 4。VAAPI (描画も Intel) と CUDA (描画も NVIDIA) のどちらも (`GpuTransferTests.Hardware_decoded_frames_are_converted_without_copying_to_memory`。`VB_REQUIRE_GPU_FRAMES=1` で、GPU 上のまま変換できなければ失敗にする)
- GPU での色変換の書き出し: x264 で、フレームごとに CPU で書き出したものと同じ (`Gpu_export_with_async_readback_matches_cpu_frame_by_frame`。途中で読み戻せなくなったときも)
- VAAPI のエンコード (`Gpu_export_to_vaapi_matches_cpu`): 描画も Intel なら 12 フレームすべてエンコーダのフレームへ直接描いた。CPU で描いて sws で変換したものと比べて、デコードした絵の平均の差 0.04・最大 16〜19 (エンコードの誤差。読み戻す経路でも同じ値)。描画が NVIDIA のときは取り込めず (`EGL_BAD_MATCH`、modifier 0x100000000000002 = Intel の 4 タイル)、NV12 で読み戻す経路に戻って同じ絵になる

速さ (Release ではなくテストのビルド。2 回ずつ流して、ほぼ同じ値):

| 動画を 1080p に描く (240 フレーム、`Report_hardware_decode_speed`) | 写す (以前) | 写さない |
|---|---|---|
| 1080p の H.264、NVIDIA (NVDEC) | 4.03 ms (CPU 6.68 ms) | 2.86 ms (CPU 4.32 ms) |
| 4K の H.264、NVIDIA (NVDEC) | 11.47 ms (CPU 11.32 ms) | 5.96 ms (CPU 7.31 ms) |
| 1080p の H.264、Intel (VAAPI) | 10.08 ms (CPU 8.85 ms) | 7.30 ms (CPU 6.08 ms) |
| 4K の H.264、Intel (VAAPI) | 18.81 ms (CPU 20.27 ms) | 10.36 ms (CPU 7.25 ms) |

(CPU はプロセスの CPU 時間の 1 フレームあたり。4K では、22.12 に書いた「写す時間がかかって速くならない」がなくなる。)

| 1080p の書き出し (`Report_gpu_export_speed`) | 色変換 (読み戻しの受け取りを含む) | fps |
|---|---|---|
| x264、NVIDIA、RGBA で読み戻して sws (以前) | 1.7〜1.8 ms | 58〜64 |
| x264、NVIDIA、GPU で YUV420P にして読み戻す | 0.7〜0.9 ms | 64 |
| h264_vaapi、Intel、RGBA で読み戻して sws (以前) | 5.2〜6.1 ms | 56〜58 |
| h264_vaapi、Intel、GPU で NV12 にして読み戻す | 3.3〜3.4 ms | 63〜65 |
| h264_vaapi、Intel、エンコーダのフレームへ直接描く | 1.0〜1.3 ms (フェンスを待つ時間) | 68〜70 |

この書き出しの測り方では、1 フレームあたり約 10 ms の描画 (動画のデコードを含む) が大半なので、fps の差は色変換の分だけ。

しなかったこと: DMA-BUF の取り込みを画面と共有する GLX のコンテキストでも使う (GLX には DMA-BUF を取り込む方法がない。Avalonia が EGL で画面を描くようになれば使える)。NVENC に CUDA のフレームを直接渡す (GL のテクスチャを CUDA で読んで NVENC へ。今回は VAAPI だけ)。10 ビット (P010) のフレームは、これまでどおりメモリへ写す。 (この 3 つは [22.62](#2262-画面の描画を-eglnvenc-に-cuda-のフレーム10-ビットのフレームを-gpu-上のまま) で入れた)

---

### 22.62 画面の描画を EGL・NVENC に CUDA のフレーム・10 ビットのフレームを GPU 上のまま

[22.58](#2258-ハードウェアデコードのフレームを-cpu-に写さない書き出しの色変換を-gpu-で) で残した 3 つを入れた。どれも Linux。

| 手法 | 内容 |
|---|---|
| 画面の描画を EGL で | Avalonia 12 の X11 には EGL で画面を描く設定がある (`X11PlatformOptions.RenderingMode` に `X11RenderingMode.Egl`。既定は Glx → Software)。Egl → Glx → Software の順にした (`Platform/ScreenGl`)。画面と共有するプレビューのコンテキストも EGL のものになり、そのディスプレイ (`eglGetCurrentDisplay`。GLX なら 0) で DMA-BUF を取り込める (`GpuContext.EglDisplay`・`IsExternalEgl`)。環境設定 > 描画 の「画面の描画 (Linux)」(EGL / GLX。起動し直すと反映) と、環境変数 `VIDEO_BUILDER_SCREEN_GL=glx` / `egl` (環境変数が優先) で選べる。描画方式の説明に「画面と共有・EGL」「画面と共有・GLX」と出す |
| NVENC に CUDA のフレームを渡す | 書き出しの GPU が NVIDIA で NVENC なら、エンコーダに CUDA のデバイスと NV12 のフレームの置き場を付けて開く (`ExportSettings.CudaFrames`・`VideoEncoderSetup.CudaFrames`)。描いた絵は GPU で NV12 にし (`GpuYuvExport.Convert`。読み戻さない)、その面のテクスチャ (RGBA8 に 4 バイトずつ詰めたもの) を CUDA に登録して、エンコーダのフレームへ GPU の中で写す (`CudaGl` の `toFrame`。`cuMemcpy2DAsync` で配列からデバイスのメモリへ)。受け取るときにストリームの終わりを待って (`cuStreamSynchronize`)、そのままエンコーダへ渡す。CUDA を使えなければ、これまでどおり NV12 で読み戻してメモリ上のフレームを渡す (そのときは FFmpeg がフレームを GPU へ送る)。`ExportStats.CudaDirectFrames`・`CudaDirectError`。環境変数 `VIDEO_BUILDER_NVENC_DIRECT=0` で使わない |
| 10 ビット (P010) を GPU 上のまま | デコーダ側は P010 のフレームも置き場に持つ (`HardwareFrame.Surface`。受け取る側が `HardwareFrameKinds.TenBit` を指定したときだけ)。VAAPI は DMA-BUF の R16 + GR1616、CUDA は R16・RG16 のテクスチャへ写す。シェーダで値を 65535 / (64 × 1020) 倍して (リミテッドの 64〜940 が 8 ビットの 16〜235 と同じ位置になる。フルレンジは 1023)、8 ビットと同じ式で RGBA にする。16 ビットのテクスチャは OpenGL ES では `GL_EXT_texture_norm16` が要る (`GlFunctions.Norm16`)。10 ビットだけ取り込めなくなったときは、8 ビットはそのまま使う。環境変数 `VIDEO_BUILDER_GPU_FRAMES_10BIT=0` で、これまでどおりメモリへ写す |

#### 途中で見つけて直したこと

| 問題 | 内容 |
|---|---|
| VAAPI の置き場が I420 | この PC (iHD 24.1・FFmpeg 9) では、H.264 (yuv420p) を VAAPI でデコードすると、置き場が NV12 ではなく I420 (yuv420p) になっていた。FFmpeg は、ドライバが対応する置き場の形式のうち元の形式と同じものを選ぶため。22.58 の確認のあとで変わったらしく、`Hardware_decoded_frames_are_converted_without_copying_to_memory` は色の比べ合いだけ通って、GPU 上のまま変換したフレームは 0 だった (`VB_REQUIRE_GPU_FRAMES=1` でないと失敗にならない)。I420 の DMA-BUF (R8 x3) も取り込むようにした (`HardwareSurface.I420`)。プロキシ (MJPEG) を VAAPI でデコードしたときも I420 になる |
| 先読み中に受け取る種類が伝わらない | 受け取れる種類 (`AcceptHardwareFrames`) は YUV の変換 (`YuvTextures`) を作ったときに決まるが、先読み ([22.61](performance.md#2261-先読みを-2-フレーム先まで深くする)) が続く間は描画のスレッドがデコーダに触らないので、再生中は最初の値 (なし) のままだった。先読みのスレッドが読む前に今の値にする。また、ハードウェアデコードの動画なら YUV の変換を先に作る (10 ビットの動画はメモリ上の 8 ビットの YUV にならず、作るきっかけがなかった) |
| フルレンジが伝わらない | MJPEG (yuvj420p) をハードウェアでデコードしてメモリへ写すと、形式は yuv420p・nv12 になり、レンジの区別がなくなる。これまでの経路 (CPU 描画も) はリミテッドレンジとして変換していて、ソフトウェアでデコードしたときより明るさの幅が広がっていた (平均の差 5.4)。写したフレームに `color_range` を写し、YUV の面 (`YuvPlanes.FullRange`) と sws の BGRA への変換 (`sws_setColorspaceDetails`) に伝える。GPU 上のまま変換するときも `color_range` を見る |

#### 確かめたこと

Intel UHD Graphics 770 (iHD 24.1、Mesa) と NVIDIA GeForce RTX 4070 Laptop GPU (ドライバ 595) の載ったノート PC (X11)、FFmpeg 9 で確かめた (2026-11-27)。

- 画面の描画: EGL で起動し、画面と共有するプレビュー (Intel) で VAAPI のフレームを GPU 上のまま変換した (`--report-preview <動画>` で、動画を読み込んで 3 秒再生し、描画方式と GPU 上のまま変換したフレームの数を出す)。1080p の H.264 (プロキシの MJPEG を VAAPI で) 87 フレーム、HEVC の 10 ビット 42 フレーム。GLX では、これまでどおり「画面の描画が EGL ではありません」で取り込まない
- 色 (`Hardware_decoded_frames_are_converted_without_copying_to_memory`、640x360、元の大きさと 1/2): CPU 描画と比べた平均の差は、H.264 0.92〜1.05、HEVC の 10 ビット 0.84〜0.98 (最大 3〜4)、MJPEG 0.49〜0.58。VAAPI (描画も Intel、`VIDEO_BUILDER_HWDEC=vaapi`) と CUDA (描画も NVIDIA) の両方で、6 フレームすべて GPU 上のまま変換した (`VB_REQUIRE_GPU_FRAMES=1`。10 ビットは `GpuHardwareFrames10Bit` も見る)
- NVENC (`Gpu_export_to_nvenc_matches_cpu`): 描画が NVIDIA なら 12 フレームすべて CUDA のフレームで渡し、CPU で描いて sws で変換したものと比べて、デコードした絵の平均の差 0.05 (最大 17。エンコードの誤差。読み戻す経路でも同じ値)。描画が Intel なら使わず (「描画の GPU が NVIDIA ではありません」)、読み戻す経路で同じ絵になる
- 1080p の書き出しの速さ (`Report_gpu_export_speed`、h264_nvenc、2 回ずつ): NV12 で読み戻す 61.8〜64.0 fps → CUDA のフレームで渡す 65.8〜66.1 fps。この測り方では 1 フレームあたり約 6.5 ms の描画が大半なので、差は読み戻しとメモリ上の受け渡しの分だけ
- テストの全体: 変更の前 (HEAD) でもこの PC で失敗するもの (縦書き・カラオケの文字、`Yuv_frames_can_still_be_read_as_bgra`、`Without_a_gpu_auto_mode_decodes_in_software_with_identical_frames`、Xdnd、重いシーンの再生の解像度) のほかは通る

#### しなかったこと

- Wayland: Avalonia の X11 の設定だけを変えた。Wayland のセッションで確かめてはいない
- 10 ビットで書き出す (hevc_nvenc の main10 など): 書き出しは今も 8 ビット (NV12・YUV420P)。読み込んだ 10 ビットの動画は、合成の段階で 8 ビットの RGBA になる
- 画面の描画の GPU とデコードの GPU が違うときの受け渡し (Intel の画面に NVDEC のフレームなど): これまでどおりメモリへ写す
- 画面の描画を EGL にしたときの見た目や速さを、目で長く確かめてはいない (起動・再生・プレビューの表示までを確かめた)

---

### 22.82 画面と共有しない GPU 描画のプレビューを、待たずに・RGBA のまま読み戻す

GPU 描画のプレビューは、画面とテクスチャを共有できれば読み戻さない ([22.28](#2228-gpu-描画のプレビューを読み戻さずに表示する))。共有できないとき (描画の GPU と画面の GPU が違うハイブリッドの PC、共有に失敗したとき、画面のない環境など) は、毎フレーム `SKSurface.ReadPixels` で GPU が描き終えるのを待ってから、表示用の BGRA の置き場へ読み戻していた。書き出しはすでに待たない読み戻し (`AsyncReadback`、[22.52](#2252-gpu-と-cpu-の間の受け渡しを減らす-linux-の-gpu-描画)) を使っていたので、プレビューでも使うようにした。

| 項目 | 内容 |
|---|---|
| 待たない読み戻し | `RenderEngine.BeginRenderToBitmap` で描いて、読み戻しの命令 (PBO へ `glReadPixels` + フェンス) だけを出す。受け取るのは `EndRenderToBitmap` (いちばん古いものから。PBO の RGBA を CPU で BGRA に並べ替えて写す)。途中のフレームは 2 つまで (`AsyncReadback.Depth`) |
| 受け取る時 | `PreviewService` は、次のフレームを組み立てて GPU に渡したあとで、前のフレームを受け取って出す。次に描くものがないときは、すぐに受け取る (画面と共有するときのフェンスと同じ考え方)。描画が間に合っているときは表示が遅れず、間に合っていないときだけ GPU と CPU が重なって進む |
| 大きさの変化 | 再生中の解像度 ([22.60](linux.md#2260-linux-の高速化-その-4-cpu-のプレビューの表示再生中の解像度スケッチ)) などで大きさが変わったら、前の大きさの途中のフレームは出さずに捨てる |
| 使えないとき | `AsyncReadback` を作れない (GL の関数がないなど) ときは、エンジンを作り直すまで試さず、これまでどおり待って読み戻す。受け取りに失敗したら、残りを捨てて、いちばん新しいフレームを待って読み戻す方法で描き直す |
| 待って読み戻すときも RGBA で | 待って読み戻す経路 (`RenderToBitmap`) でも、表示用の BGRA へ Skia に直接読み戻させず、RGBA で読み戻してから CPU で並べ替える。Skia に BGRA で読み戻させると、GPU 側での並べ替えが入って遅かった (下の表。これが遅さの大半だった) |
| 切り替え | 環境変数 `VIDEO_BUILDER_PREVIEW_ASYNC_READBACK=0` で待たない読み戻しを使わない (`VIDEO_BUILDER_ASYNC_READBACK=0` は書き出しと両方)。`VIDEO_BUILDER_RGBA_READBACK=0` で、待って読み戻すときに以前どおり BGRA で読む |

#### 確かめたこと

Intel UHD Graphics 770 と NVIDIA GeForce RTX 4070 Laptop GPU の載ったノート PC (Linux、X11) で確かめた (2026-12-05)。

- 1080p のプレビュー 1 フレーム (図形 37 個、`Report_preview_async_readback_speed`、Release、120 フレームの平均を 3 回):

  | GPU | 以前 (待って BGRA で) | 待って RGBA で読んで並べ替え | 待たない読み戻し |
  |---|---|---|---|
  | NVIDIA RTX 4070 Laptop | 13.3〜13.6 ms | 3.3〜3.5 ms | 1.0〜2.0 ms |
  | Intel UHD 770 (`VIDEO_BUILDER_GPU=Intel`) | 18.4〜19.0 ms | 8.8〜9.9 ms | 5.2〜5.9 ms |

  待たない読み戻しの値は、1 つ先を描いてから受け取る (間に合っていないときの流れ) ときのもの。間に合っているときは、描いてすぐに受け取るので、待って読み戻すのに近い
- 絵: 待たない読み戻しで受け取ったフレームが、待って読み戻したものとピクセルの差 1 以内で、描いた順に返る。BGRA・RGBA の置き場の両方、途中で大きさが変わるとき、捨てたあと (`Preview_async_readback_returns_the_same_frames_in_order`)。CPU 描画では使わない (`Preview_async_readback_is_not_used_on_cpu`)。NVIDIA・Intel の両方で通った
- アプリ: 画面と共有しない GPU 描画 (Avalonia.Headless の UI テスト) で、待たない読み戻しのフレームが出る (`UiTests.Render_backend_can_be_switched_while_running`)
- テストの全体: 変更の前でもこの PC で失敗するもの (縦書き・カラオケの文字、Xdnd、重いシーンの再生の解像度 (この PC では描画が 7 ms で重くならない)) のほかは通る。この環境では FFmpeg 9 のライブラリを読み込めないため、動画を使うテストは何も確かめずに通っている

#### しなかったこと

- 実際の画面で、再生の飛ばしたフレームの割合がどれだけ減るかは測っていない (上の値は描画エンジンだけの計測)
- Windows (ANGLE) で、共有できないときにこの経路が動くかは確かめていない (書き出しでは `AsyncReadback` を使っている)
- 止めているときの描画 (トラックバーの操作) も同じ経路を通る。次の要求がなければすぐに受け取るので遅れないはずだが、操作の感触は確かめていない
