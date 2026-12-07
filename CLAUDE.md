# CLAUDE.md

video-builder: AviUtl 風の動画編集ソフト (C# / .NET 10 / Avalonia / SkiaSharp / FFmpeg 9)。Linux を優先し、Windows・macOS にも対応する。
利用者への説明・文書・コメントは日本語で書く。

## まず読むもの

設計書は大きいので、全部は読まない。必要な部分だけ開く。

| 知りたいこと | 開く場所 |
|---|---|
| 全体の設計 (要件・アーキテクチャ・ドメインモデル・UI・デザインシステム・操作仕様) | [docs/DESIGN.md](docs/DESIGN.md) の 1〜21 章 |
| 何ができているか・設計との差分・未実装・未確認 | [docs/DESIGN.md](docs/DESIGN.md) の 22.1〜22.4 |
| コメントにある「設計書 22.NN」の中身 | 下の [索引](#設計書の節の索引-225-以降) で文書を引き、その文書の `### 22.NN` を開く |
| ある話題の過去の実装・決めたこと・しなかったこと | `docs/impl/` の該当する文書 (下の表) |
| プラグイン API の利用者向けの説明 | [docs/PLUGIN_API.md](docs/PLUGIN_API.md)・[plugins/VoicevoxPlugin/README.md](plugins/VoicevoxPlugin/README.md) |
| 配布物・リリースの手順 | [docs/RELEASE_LINUX.md](docs/RELEASE_LINUX.md) |
| 利用者向けの機能一覧・起動オプション | [README.md](README.md) |

`docs/impl/` の文書 (どれも 22 章の節を番号のまま収めたもの):

| 文書 | 内容 |
|---|---|
| [rendering-gpu.md](docs/impl/rendering-gpu.md) | GPU 描画 (EGL / OpenGL ES・SkSL)、GPU と CPU の受け渡し、デコードしたフレームを GPU 上のまま扱う、SkiaSharp 3 の地雷 |
| [performance.md](docs/impl/performance.md) | OS に依存しない高速化 (CPU 描画・SIMD・再生・先読み・プロキシ・起動)、計測 (パフォーマンスチェック・おすすめの構成) |
| [linux.md](docs/impl/linux.md) | Linux の arm64、ARM の GPU 描画と V4L2、Linux 向けの高速化 (VAAPI など) |
| [windows-macos.md](docs/impl/windows-macos.md) | Windows (ANGLE / Direct3D 11・D3D11VA / D3D12VA・EcoQoS・Windows on ARM)、Windows・macOS 向けの FFmpeg 同梱 |
| [media.md](docs/impl/media.md) | ハードウェアエンコード / デコード、プロキシ、ドロップ、FFmpeg 9、WebP / GIF、ライセンスと同梱物、OpenAL、動画の変換ツール |
| [plugins.md](docs/impl/plugins.md) | プラグイン API (バージョン 1〜5)、Lua スクリプト、VOICEVOX 連携 |
| [templates.md](docs/impl/templates.md) | テンプレート (.vbtemplate)・スタイル・ベクター画像 |
| [effects.md](docs/impl/effects.md) | エフェクト・フィルタ・トランジション・アニメーション効果・文字アニメーション・移動方法・図形・文字の飾り・音声エフェクト・カメラ制御 |
| [editing-ui.md](docs/impl/editing-ui.md) | AviUtl 由来の挙動の見直し、追加機能 (2) (字幕・マスク・EQ など雑多)、シンプル編集、エフェクト等の選び方、ショートカット、使い勝手の改善 |

## ソースの場所

詳しくは [DESIGN.md 19 章](docs/DESIGN.md#19-ソリューション構成)。

| プロジェクト | 中身 |
|---|---|
| `src/VideoBuilder.App` | Avalonia の画面 (実行ファイル名 `video-builder`)。`Shell/`・`Workspaces/Advanced` (詳細編集)・`Workspaces/Simple` (シンプル編集)・`Views/`・`Controls/`・`Services/`・`Themes/` |
| `src/VideoBuilder.Editing` | `EditorSession`・Undo (`UndoStack`・`IEditCommand`) |
| `src/VideoBuilder.Core` | モデル (`Project`・`Scene`・`TimelineObject`・`Effect`・`AnimatedValue`・`EffectRegistry`)、`Storyboard/` |
| `src/VideoBuilder.Rendering` | 描画エンジン・エフェクト (`Effects/<分類>/`、GPU 版は `*.Gpu.cs`)・`Pixels/` (CPU の画素処理)・`Gpu/`・`Audio/`・`Export/`・`Plugins/`・`Diagnostics/` |
| `src/VideoBuilder.Media` | FFmpeg の入出力 (`VideoReader`・`AudioReader`・`MediaWriter`)、`AudioOutput` (OpenAL)、ハードウェアデコード / エンコード |
| `src/VideoBuilder.Plugin.Abstractions` | プラグイン用の公開インターフェース |
| `plugins/VoicevoxPlugin`・`samples/SamplePlugin` | 同梱のプラグインと見本 |
| `tests/VideoBuilder.Tests`・`tests/VideoBuilder.App.Tests` | 単体テストと Avalonia.Headless の UI テスト |
| `tools/I18n`・`tools/IconGen` | 英語の対応表・アイコンの生成 |
| `packaging/` | AppImage・Flatpak・FFmpeg・OpenAL・リリースのスクリプト |

## ビルド・テスト・確認

```sh
dotnet build
dotnet test                                        # VB_REQUIRE_FFMPEG=1 で、ffmpeg がないときに失敗させる (CI と同じ)
dotnet run --project src/VideoBuilder.App -- --demo
```

- 動画・音声のテストは `ffmpeg` コマンドで素材を作る。ない環境では何も確かめずに成功するので、通ったことを過信しない。FFmpeg 9 の共有ライブラリは `VIDEO_BUILDER_FFMPEG` で指定する (`packaging/ffmpeg/build.sh --prefix` で作れる)。
- 動画のデコード・シーク・書き出し・プロキシ・音声の速さは `tools/bench/media.sh` で測る ([22.90](docs/impl/performance.md#2290-動画音声の計測の土台-再生シーク書き出しプロキシ音声))。
- 画面の確認用の起動オプション: `--screenshot <png>` (画像に保存して終了)、`--report-preview`・`--report-setup`・`--report-audio`・`--startup-time`、`--gpu` / `--cpu`、`--theme`、`--lang`。
- 画面の文言を足したら `tools/I18n/en.txt` に行を足して `python3 tools/I18n/generate.py`。アイコンは `tools/IconGen/icons.txt` に足して `tools/IconGen/generate.py`。

## 守ること

- 設計書の節番号 (22.NN) は変えない。ソースコードのコメントが「設計書 22.NN」で参照している。
- 新しく実装したことは、次の番号 (いまの最後は 22.96) の節として、話題の合う `docs/impl/` の文書の末尾に足し、下の索引にも 1 行足す。合う文書がなければ新しく作り、[DESIGN.md](docs/DESIGN.md) の「22.5 以降」の表とこのファイルの表にも足す。
- 節の書き方はこれまでに合わせる: やさしい日本語、要点は表、`#### 確かめたこと` (実機・環境・測った値)・`#### しなかったこと` (理由つき)・`#### 途中で見つけて直したこと` を必要に応じて付ける。未確認のことは未確認と書く。
- 設計 (1〜21 章) と違う作りにしたら、22.2 (設計書との差分) に書く。できていないこと・確かめていないことが変わったら 22.3・22.4 を直す。
- 文書の中のリンクは、ほかの文書の節なら `impl/xxx.md#見出しのアンカー` のようにファイル名を付ける。

## 設計書の節の索引 (22.5 以降)

| 節 | 見出し | 文書 |
|---|---|---|
| 22.5 | GPU 描画 | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.6 | プラグインの作り方 | [plugins.md](docs/impl/plugins.md) |
| 22.7 | スクリプト制御 (Lua) | [plugins.md](docs/impl/plugins.md) |
| 22.8 | CPU 描画の高速化 (ハードウェアに依存しないもの) | [performance.md](docs/impl/performance.md) |
| 22.9 | 再生中の画面側の負荷 | [performance.md](docs/impl/performance.md) |
| 22.10 | 高速化 (その 2) | [performance.md](docs/impl/performance.md) |
| 22.11 | ハードウェアエンコード | [media.md](docs/impl/media.md) |
| 22.12 | ハードウェアデコード | [media.md](docs/impl/media.md) |
| 22.13 | プロキシ | [media.md](docs/impl/media.md) |
| 22.14 | ほかのアプリからのファイルのドロップ | [media.md](docs/impl/media.md) |
| 22.15 | AviUtl 特有で不自然だった点の見直し | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.16 | 高速化 (その 3) | [performance.md](docs/impl/performance.md) |
| 22.17 | プラグイン API (バージョン 2) | [plugins.md](docs/impl/plugins.md) |
| 22.18 | カメラ制御の奥行きによる並べ替え・深度ぼけ | [effects.md](docs/impl/effects.md) |
| 22.19 | テンプレート | [templates.md](docs/impl/templates.md) |
| 22.20 | 追加機能 (2) | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.21 | シンプル編集 (ムービーメーカー風) | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.22 | パフォーマンスチェックモード | [performance.md](docs/impl/performance.md) |
| 22.23 | 使う GPU の選択 (CPU 内蔵 + 外付け) | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.24 | 高速化 (その 4): 縮めたデコード・先読み・シーンオブジェクト | [performance.md](docs/impl/performance.md) |
| 22.25 | プロキシの作成を速く・使い始めを早く、GPU 描画の複製を減らす | [performance.md](docs/impl/performance.md) |
| 22.26 | 高速化 (その 5): フィルタオブジェクト・出力・テキストアニメーション | [performance.md](docs/impl/performance.md) |
| 22.27 | 高速化 (その 6): 縁取り・ドラッグ・出力の拡大 | [performance.md](docs/impl/performance.md) |
| 22.28 | GPU 描画のプレビューを読み戻さずに表示する | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.29 | 音声の波形を少しずつ出す・プロキシを小さくする | [performance.md](docs/impl/performance.md) |
| 22.30 | クリップの切り替わりで止まらない・プロジェクトを開いたときに止まらない | [performance.md](docs/impl/performance.md) |
| 22.31 | FFmpeg 9 への移行 | [media.md](docs/impl/media.md) |
| 22.32 | アニメーション WebP・GIF を動画として読む | [media.md](docs/impl/media.md) |
| 22.33 | ライセンスと FFmpeg の同梱 | [media.md](docs/impl/media.md) |
| 22.34 | Windows・macOS 向けの FFmpeg の同梱 | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.35 | Windows の GPU 描画 (ANGLE) | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.36 | Linux の arm64 | [linux.md](docs/impl/linux.md) |
| 22.37 | ARM の GPU 描画と V4L2 でのデコード | [linux.md](docs/impl/linux.md) |
| 22.38 | 図形の種類と見た目の設定 | [effects.md](docs/impl/effects.md) |
| 22.39 | 組み込みのエフェクト・アニメーションの追加 | [effects.md](docs/impl/effects.md) |
| 22.40 | プラグイン API (バージョン 3): メニューのコマンド | [plugins.md](docs/impl/plugins.md) |
| 22.41 | VOICEVOX 連携 (同梱のプラグイン) | [plugins.md](docs/impl/plugins.md) |
| 22.42 | プラグイン API (バージョン 4): テンプレート / VOICEVOX の字幕テンプレート | [plugins.md](docs/impl/plugins.md) |
| 22.43 | プラグイン API (バージョン 5): 入力パネル / VOICEVOX のポンポン置くモード | [plugins.md](docs/impl/plugins.md) |
| 22.44 | 文字の飾り | [effects.md](docs/impl/effects.md) |
| 22.45 | トランジションの追加 (入りと出で別の動きをするもの) | [effects.md](docs/impl/effects.md) |
| 22.46 | アニメーション効果の追加 | [effects.md](docs/impl/effects.md) |
| 22.47 | 文字アニメーションの追加 | [effects.md](docs/impl/effects.md) |
| 22.48 | 移動方法の動き方 (イージング)・モーションパス・親オブジェクト | [effects.md](docs/impl/effects.md) |
| 22.49 | フィルタの追加 (色・質感・光・変形・時間・合成・生成) | [effects.md](docs/impl/effects.md) |
| 22.50 | 音声エフェクトの追加 | [effects.md](docs/impl/effects.md) |
| 22.51 | Windows on ARM (ARM64 の Windows) | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.52 | GPU と CPU の間の受け渡しを減らす (Linux の GPU 描画) | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.53 | SkiaSharp 3 の CPU 描画の地雷と、自前の合成 (検証中) | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.54 | GPU 描画で SkSL を使う (SkiaSharp 3、検証中) | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.55 | Linux の高速化 (画面と共有するプレビュー・VAAPI のエンコード・ReadyToRun) | [linux.md](docs/impl/linux.md) |
| 22.56 | Linux の高速化 (その 2): FFmpeg の GPU 機能の明示・待機中に起きない・音声を float で・GPU の一覧 | [linux.md](docs/impl/linux.md) |
| 22.57 | ハイブリッドの GPU の PC で、プレビューを画面の GPU で描く | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.58 | ハードウェアデコードのフレームを CPU に写さない・書き出しの色変換を GPU で | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.59 | Linux の高速化 (その 3): 使わないストリームを読まない・サムネイル・再生の時計 | [linux.md](docs/impl/linux.md) |
| 22.60 | Linux の高速化 (その 4): CPU のプレビューの表示・再生中の解像度・スケッチ | [linux.md](docs/impl/linux.md) |
| 22.61 | 先読みを 2 フレーム先まで深くする | [performance.md](docs/impl/performance.md) |
| 22.62 | 画面の描画を EGL・NVENC に CUDA のフレーム・10 ビットのフレームを GPU 上のまま | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.63 | おすすめの構成 (このパソコンでいちばん速い設定を測って出す) | [performance.md](docs/impl/performance.md) |
| 22.64 | Windows の高速化: 共有のプレビューで待たない・ReadyToRun・FFmpeg の GPU 機能の明示 | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.65 | Windows の GPU 上のフレームの受け渡し (D3D11VA の取り込み・エンコーダへ直接描く) | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.66 | エフェクトを探しやすくする (検索・別名・説明・最近使った) | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.67 | Linux (X11): エフェクトの検索欄で日本語が入力できない | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.68 | エフェクトの追加は分類のメニューを主に、検索はすぐ開けるサブに | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.69 | トランジションの種類を分類のメニュー + 検索で選ぶ | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.70 | フォントを検索・見本付きの一覧で選ぶ | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.71 | アニメーション効果・図形・文字の出し方の分類、ショートカットの設定の検索 | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.72 | 使い勝手の改善 (実際に操作して見つけた不便なところ) | [editing-ui.md](docs/impl/editing-ui.md) |
| 22.73 | 音声のエフェクトを増やす (ノイズ・声の変化・揺れ・ステレオ) と「音を作る」 | [effects.md](docs/impl/effects.md) |
| 22.74 | Windows: 動画のデコードを描画と同じ Direct3D 11 のデバイスで行う | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.75 | Windows on ARM: 書き出しの既定をハードウェアエンコーダ (Media Foundation) にする | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.76 | Windows: D3D12VA のフレームも写さずに取り込む | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.77 | CPU の画素の処理を SIMD にする (ARM64 の NEON) | [performance.md](docs/impl/performance.md) |
| 22.78 | 起動を速くする (Composite の ReadyToRun) | [performance.md](docs/impl/performance.md) |
| 22.79 | Windows: 再生のスレッドを省電力 (EcoQoS) で動かさない | [windows-macos.md](docs/impl/windows-macos.md) |
| 22.80 | OpenAL Soft (音声の再生) をどの配布物にも同梱する | [media.md](docs/impl/media.md) |
| 22.81 | 「動画の変換」ツール (同梱の ffmpeg コマンドで、形式の変更・圧縮・音声の取り出し) | [media.md](docs/impl/media.md) |
| 22.82 | 画面と共有しない GPU 描画のプレビューを、待たずに・RGBA のまま読み戻す | [rendering-gpu.md](docs/impl/rendering-gpu.md) |
| 22.83 | フィルタ結果のキャッシュで、毎フレーム変わる絵の署名を作らない | [performance.md](docs/impl/performance.md) |
| 22.84 | オブジェクトが多いときの 1 フレームの手間を減らす (キャッシュのキー・区間の配列・ラムダ) | [performance.md](docs/impl/performance.md) |
| 22.85 | タイムライン・ストーリーボードの文字を、描くたびに組版し直さない (TextLayout) | [performance.md](docs/impl/performance.md) |
| 22.86 | 起動の途中でプロセスの開始時刻を読まない | [performance.md](docs/impl/performance.md) |
| 22.87 | 設定ファイルをビルド時に作った型の情報で読む・起動時間の内訳を正しく出す | [performance.md](docs/impl/performance.md) |
| 22.88 | フィルタを全部測って遅いものを探す (ASCII アートを 4 倍速く) | [performance.md](docs/impl/performance.md) |
| 22.89 | GPU 描画のフィルタを全部測る (ASCII アートの切り抜きをシェーダーで) | [performance.md](docs/impl/performance.md) |
| 22.90 | 動画・音声の計測の土台 (再生・シーク・書き出し・プロキシ・音声) | [performance.md](docs/impl/performance.md) |
| 22.91 | プロキシの作成: 縮小を複数スレッドで・GPU からの写し取りを別の段に | [performance.md](docs/impl/performance.md) |
| 22.92 | シークで、目的のフレームより前の参照されないフレームをデコードしない | [performance.md](docs/impl/performance.md) |
| 22.93 | Flatpak をソースからビルドする (Flathub 向けのマニフェスト) | [media.md](docs/impl/media.md) |
| 22.94 | Flatpak の権限 (ファイル・ネット) の見直し | [media.md](docs/impl/media.md) |
| 22.95 | Flathub に出す情報 (metainfo・表示名・MIME type) | [media.md](docs/impl/media.md) |
| 22.96 | Flatpak の runtime を 26.08 に上げる | [media.md](docs/impl/media.md) |
