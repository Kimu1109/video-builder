# Linux の配布と更新の構成 (案)

video-builder を Linux で正式にリリースし、利用者が新しい版へ更新できるようにするための構成をまとめる。
設計書 [16.2 配布](DESIGN.md#162-配布) を具体化したもの。

## 1. 現状

| 項目 | 今あるもの | 足りないもの |
|---|---|---|
| ビルド | `package.yml` が x64・arm64 の tar.gz・AppImage・Flatpak バンドルを作る (`v*` タグでも動く) | GitHub Release への公開。Actions の Artifacts はログインしないと取れず、90 日で消える |
| バージョン | `git describe` を AppImage の名前にだけ使う | アセンブリのバージョンが未設定 (About は `1.0.0` か既定の `0.1.0` を表示)。タグもまだない |
| 署名・検証 | なし | チェックサム・署名・ビルドの出所 (provenance) |
| 更新 | なし | 新しい版の通知、AppImage の差分更新、Flatpak のリポジトリ |
| 設定の互換 | `settings.json`・プロジェクトの `FormatVersion` | 版をまたいだ移行と、移行前のバックアップ |

注意すべき点が 1 つある: **Linux のジョブは `ubuntu-24.04` で動いている**。同梱の FFmpeg・x264・x265 はそのランナーの glibc (2.39) に対してリンクされるので、
README の「Ubuntu 22.04+」(glibc 2.35) では起動しないおそれがある。下の 4.1 で直す。

## 2. 方針

1. **配る形式は 3 つ + 1**。それぞれの「更新の仕組み」に任せ、アプリが自分を書き換えるのは AppImage だけにする。

   | 形式 | 位置付け | 更新の仕組み |
   |---|---|---|
   | **Flatpak (Flathub)** | おすすめ。ストアから入れられ、OpenAL も入っている | `flatpak update` / ソフトウェアセンター。**アプリは通知もしない** |
   | **AppImage** | 入れずに試す・どのディストリでも 1 ファイルで動く | zsync の差分更新 (アプリの中から、または AppImageUpdate) |
   | **tar.gz** | 手で置きたい人・パッケージを作る人向け | アプリは新しい版を知らせるだけ。置き換えは手で |
   | AUR (`video-builder-bin`) | Arch 向け。tar.gz を包むだけ | `pacman` / AUR ヘルパー。アプリは通知しない |

   `.deb` / `.rpm` は当面作らない (Flatpak と AppImage で足りる。依存の解決とリポジトリの維持が重い)。要望があれば openSUSE Build Service で作る。

2. **リリースの置き場所は GitHub Releases** に一本化する。どの形式も、同じタグ・同じソースから CI だけで作る (手元で作ったものは配らない)。
3. **アプリの更新確認は、静的な JSON (更新情報) を読むだけ**にする。GitHub API は使わない (回数制限がなく、壊れた版を取り下げられる)。送る情報はない。
4. **すべての配布物にチェックサムと署名を付け**、アプリが自分で取ってくるときは必ず検証する。

## 3. バージョンとチャンネル

- **SemVer**: `vMAJOR.MINOR.PATCH`。プレリリースは `v0.2.0-beta.1`。最初の正式版は `v0.1.0` から始め、`1.0.0` まではプロジェクトの形式の非互換を MINOR で上げてよいことにする。
- **版の出どころはタグだけ**。CI がタグから `-p:Version=0.2.0 -p:InformationalVersion=0.2.0+<commit>` を渡す。
  `Directory.Build.props` には開発用の `<Version>0.0.0-dev</Version>` だけ書く。About・PerformanceMonitor は `InformationalVersion` を表示する。
- **チャンネル**は 2 つ。

  | チャンネル | タグ | GitHub Release | Flathub | AppImage の更新先 |
  |---|---|---|---|---|
  | stable | `v0.2.0` | 通常の Release (Latest) | `stable` ブランチ | stable の zsync |
  | beta | `v0.2.0-beta.1` | Pre-release | `beta` ブランチ (flathub-beta) | beta の zsync |

## 4. ビルドとリリースの流れ

```
git tag v0.2.0 && git push --tags
        │
        ▼
package.yml (タグで起動)
  ├─ linux (x64 / arm64)      → tar.gz・AppImage・.zsync
  ├─ flatpak (x64 / arm64)    → .flatpak バンドル (確認用。配るのは Flathub)
  ├─ windows / macos          → zip (今は Release に載せない。下の「段階 1〜3 で決めたこと」)
  └─ release (新しいジョブ。上がすべて成功したら)
        1. Artifacts を集めて名前をそろえる
        2. SHA256SUMS を作り、署名する (SHA256SUMS.sig)
        3. actions/attest-build-provenance で出所の証明を付ける
        4. 更新情報 (update.json) を作る
        5. GitHub Release を「下書き」で作り、すべてを載せる
        │
        ▼
人が下書きを確認して公開 (リリースノートを直す)
        │
        ▼
release-published ワークフロー (Release の公開で起動)
  ├─ 更新情報を GitHub Pages の updates/<channel>.json に置く (ここで初めて利用者に届く)
  ├─ Flathub のリポジトリに、タグとハッシュを書き換えた PR を出す
  └─ AUR の PKGBUILD を更新する (任意)
```

「下書き → 人が公開 → 更新情報を出す」の順にするのは、壊れた版が自動で利用者に届かないようにするため。

### 4.1 Linux のビルド環境

- AppImage・tar.gz は **`ubuntu-22.04` / `ubuntu-22.04-arm` のランナー**で作る (対応する最も古い glibc に合わせる)。
  22.04 の `libffmpeg-nvenc-dev` は古いので、NVENC のヘッダは Windows のジョブと同じく `NV_CODEC_HEADERS_COMMIT` を git から入れる。
- CI に「同梱物が要求する glibc の版」を確かめる手順を足す (`objdump -T *.so* | grep -o 'GLIBC_[0-9.]*' | sort -V | tail -1` が 2.35 以下)。
- **OpenAL Soft を AppImage・tar.gz に同梱する** (LGPL)。→ main の設計書 22.80 で、NuGet の Silk.NET.OpenAL.Soft.Native を同梱するようになった。

### 4.2 配布物の名前

```
video-builder-0.2.0-linux-x86_64.AppImage
video-builder-0.2.0-linux-x86_64.AppImage.zsync
video-builder-0.2.0-linux-aarch64.AppImage
video-builder-0.2.0-linux-aarch64.AppImage.zsync
video-builder-0.2.0-linux-x64.tar.gz
video-builder-0.2.0-linux-arm64.tar.gz
video-builder-0.2.0-source.tar.gz        ← GPL のため、同梱 FFmpeg などのソースの入手先も含める
SHA256SUMS
SHA256SUMS.sig
update.json
```

FFmpeg・x264・x265 を同梱する配布物は GPL-3.0-or-later で配るので、**対応するソースを同じ Release に置く**
(本体のソースの tar.gz と、FFmpeg・x264・x265・OpenAL の取得元とハッシュを書いた `SOURCES.txt`、またはそれらの tarball そのもの)。

### 4.3 Flathub

Flathub は原則「ソースからビルドしたもの」しか受け付けない。そこで、マニフェストの中で `dotnet publish` するように変えた ([22.93](impl/media.md#2293-flatpak-をソースからビルドする-flathub-向けのマニフェスト))。

- `org.freedesktop.Sdk.Extension.dotnet10` を使い、マニフェストの中で `dotnet publish` する。✅
- NuGet のパッケージは、ネットにつながずに取れるよう `nuget-sources.json` に並べ、リポジトリに置く。作り直すのは `packaging/flatpak/update-nuget-sources.sh` (`Directory.Packages.props` が変わったら作り直してコミットする。CI の flatpak ジョブが古くないかを確かめる)。✅
- Flathub のリポジトリに置くマニフェストは `packaging/flatpak/flathub-manifest.sh <タグ>` で作る (`video-builder` モジュールの `sources` を `type: git` + `tag` + `commit` にし、版を入れる)。✅ リリースのたびに Flathub のリポジトリへ PR にする (いずれ release-published ワークフローで自動にする)。
- metainfo に `<releases>` (版・日付・概要)・`<screenshot>`・`<developer>`・`<branding>` などを足し、表示名を「Video Builder」にした ([22.95](impl/media.md#2295-flathub-に出す情報-metainfo表示名mime-type)。リリースのたびに `<releases>` に足す: 10.2)。✅
- 権限: `--filesystem=home` は残し (プロジェクトが素材をパスで覚えているので、ポータルだけでは素材が読めない)、外付けのドライブ (`/media`・`/run/media`) と、VOICEVOX につなぐためのネット (`--share=network`) を足した ([22.94](impl/media.md#2294-flatpak-の権限-ファイルネット-の見直し))。審査で聞かれたら、そこの理由を答える。✅
- **アプリの ID** は、Flathub の linter がリポジトリ (`video-builder`) と照らすので `io.github.kimu1109.video_builder.VideoBuilder` にした ([22.93](impl/media.md#2293-flatpak-をソースからビルドする-flathub-向けのマニフェスト))。✅

#### Flathub への提出 (残っていること)

**Flathub の生成 AI のルール** ([requirements の Generative AI policy](https://docs.flathub.org/docs/for-app-authors/requirements)、2026-12-07 に読んだ):

- 「Flathub manifests must not contain AI-generated or AI-assisted content.」
- AI のツールやエージェントは、提出の PR を開いたり自動で進めたりしてはいけない。PR のコミットメッセージ・説明・レビューへの返事を AI が書くのも駄目。
- アプリやパッケージに AI が作ったものが入っているなら、提出する人が申告する。

このリポジトリのマニフェスト・`flathub-manifest.sh`・metainfo などは Claude Code (AI) と作った。そのため、このまま Flathub のリポジトリに置くマニフェストとして出すと、上のルールに当たる。提出は、開発者が自分で行う。マニフェストは自分で書くか、扱いを Flathub に問い合わせて決める。Claude Code では PR を出さない。

提出の手順 ([submission](https://docs.flathub.org/docs/for-app-authors/submission)):

1. https://github.com/flathub/flathub/fork で fork する (「Copy the master branch only」を外す)。
2. `git clone --branch=new-pr git@github.com:<自分>/flathub.git` して、`git checkout -b <ブランチ> new-pr`。
3. マニフェスト (`io.github.kimu1109.video_builder.VideoBuilder.yml`) と `nuget-sources.json` を置く。`flathub-manifest.sh <タグ>` の出力は、このリポジトリのソースからの手順の見本になる。
4. **`new-pr` に向けて** PR を出す。題は `Add io.github.kimu1109.video_builder.VideoBuilder`。PR のテンプレートは消さない。権限の理由 (22.94) と、AI を使ったことを書く。
5. レビューで直すときは、PR を閉じない。直したら `bot, build` とコメントすると、試しのビルドが走る。

手元で確かめたこと (v0.1.1、2026-12-07): `flathub-manifest.sh v0.1.1` で作ったマニフェストを、Flathub と同じ `flatpak run --command=flathub-build org.flatpak.Builder --install` でビルドできた。`--version` は `video-builder 0.1.1 (5dbb0cb)` を返した。`flatpak-builder-lint` は manifest・repo のどちらもエラーなしで、runtime 26.08 があるという警告だけが出た。
Flathub は「runtime はいちばん新しいもの」を求める。そのため、runtime を 26.08 に上げることを別に試している ([22.96](impl/media.md#2296-flatpak-の-runtime-を-2608-に上げる))。

Flathub に出すまでのつなぎとして、GitHub Release の `.flatpak` バンドルを配ることもできるが、バンドルは更新されない。
自前の Flatpak リポジトリ (OSTree を GitHub Pages に置き `.flatpakref` を配る) は維持の手間が大きいので作らない。

## 5. アプリの中の更新

### 5.1 入れ方の判定

起動時に、どの形式で動いているかを決める (`InstallKind`)。

| 判定 | 形式 | 更新の扱い |
|---|---|---|
| `/.flatpak-info` がある | Flatpak | 何もしない |
| 環境変数 `APPIMAGE` がある | AppImage | 通知 + アプリ内で差分更新 |
| 実行ファイルの隣に `update-policy.json` があり `"managed": true` | パッケージ (AUR など) | 何もしない |
| それ以外 | tar.gz / 開発中のビルド | 通知だけ (開発中のビルド `0.0.0-dev` は確認しない) |

AUR などのパッケージを作る人は `update-policy.json` を置くだけで更新確認を止められる (ビルドし直さなくてよい)。

### 5.2 更新情報 (`update.json`)

`https://kimu1109.github.io/video-builder/updates/stable.json` (beta は `beta.json`) に置く。

```json
{
  "schema": 1,
  "channel": "stable",
  "version": "0.2.0",
  "released": "2027-01-15",
  "notes": { "ja": "https://github.com/Kimu1109/video-builder/releases/tag/v0.2.0", "en": "…" },
  "summary": { "ja": "音声のエフェクトを追加…", "en": "Added audio effects…" },
  "minimumUpdatableFrom": "0.1.0",
  "assets": {
    "linux-x86_64.AppImage": { "url": "…/video-builder-0.2.0-linux-x86_64.AppImage", "size": 183500000,
                               "sha256": "…", "zsync": "…/video-builder-0.2.0-linux-x86_64.AppImage.zsync" },
    "linux-x64.tar.gz":      { "url": "…", "size": 0, "sha256": "…" }
  },
  "signature": "<update.json 本体 (signature を除く) への署名>"
}
```

- 壊れた版を出してしまったときは、この JSON を前の版に戻すだけで新しい人に届かなくなる。
- `minimumUpdatableFrom` より古い版には、アプリ内の更新ではなく「ダウンロードページを開く」を出す (設定の移行が大きく変わったときなど)。

### 5.3 確認のしかた

- 環境設定に「更新」の項目を作る: **起動時に新しい版を確認する** (オン / オフ)・**チャンネル** (安定版 / ベータ版)・今すぐ確認。
- 初回起動で「新しい版を自動で確認しますか?」と 1 回だけ聞く。確認で送るのは HTTP の GET だけ (User-Agent は `video-builder/<版>` のみ)。
- 確認は起動から数秒後に裏で行い、**1 日 1 回まで** (`CacheDir/update-check.json` に最後の結果と時刻を残す)。失敗しても何も表示しない。
- 新しい版があれば、メインウィンドウの上に細い帯で「video-builder 0.2.0 があります [内容を見る] [更新する] [この版は飛ばす]」を出す。
  ダイアログで作業を止めない。出力 (エンコード) 中は出さない。

### 5.4 AppImage の更新

- appimagetool に `-u "zsync|https://github.com/Kimu1109/video-builder/releases/latest/download/video-builder-linux-x86_64.AppImage.zsync"`
  のような更新情報を埋め込み、外の AppImageUpdate / Gear Lever などでも更新できるようにする
  (`latest/download/` は名前が固定でないといけないので、zsync だけは版を含まない名前でも Release に載せる)。
- アプリの中の更新は次の順:
  1. `update.json` の署名を確かめる。
  2. zsync で、今の `$APPIMAGE` を元に差分だけ取る (FFmpeg などが変わっていなければ数 MB)。zsync が使えなければ全体を取る。
     同じフォルダに `video-builder-0.2.0-….AppImage.part` として書く (別のファイルシステムに書くと最後の置き換えが原子的にならない)。
  3. SHA-256 を `update.json` と比べ、実行権を付ける。
  4. 編集中なら保存を促してから、`rename()` で `$APPIMAGE` を置き換える (動いている AppImage はマウントされたイメージなので、置き換えても今のプロセスは困らない)。
     古いものは `….AppImage.old` として 1 つだけ残し、次の起動が成功したら消す。
  5. 「再起動して更新を終える」を出し、`$APPIMAGE` を起動し直す。
- `$APPIMAGE` のフォルダに書けない (`/opt` に置いた等) ときは、ダウンロードページを開くだけにする。

### 5.5 tar.gz の更新

通知とダウンロードページを開くところまで。フォルダの中身を自分で置き換えることはしない (`/opt` などに root で置かれていることが多く、
動いているプロセスのファイルを部分的に置き換えると壊れやすいため)。

## 6. 署名と検証

| 何に | どうやって | 誰が確かめる |
|---|---|---|
| `SHA256SUMS` | **ECDSA P-256** の秘密鍵で署名 (`SHA256SUMS.sig`)。鍵は GitHub の Environment `release` のシークレットに置き、Release ジョブだけが使える | 利用者 (README に `openssl dgst -verify` の手順) とアプリ |
| `update.json` | 同じ鍵 | アプリ (公開鍵をアプリに埋め込む) |
| すべての配布物 | `actions/attest-build-provenance` (Sigstore) | 利用者 (`gh attestation verify`) |
| Flatpak | Flathub が署名する | flatpak |

- ECDSA P-256 にするのは、.NET の標準 (`System.Security.Cryptography.ECDsa`) だけで検証でき、依存を増やさないため。
- 鍵を替えるときに備えて、アプリには公開鍵を **2 つまで** 埋め込めるようにしておく (今の鍵と次の鍵)。
- AppImage 自体への埋め込み署名 (`appimagetool --sign`) は検証する側がほとんどないので使わない。

## 7. 更新しても壊れないために

- **設定**: `settings.json` に `"schemaVersion"` を持たせ、読み込み時に前へ向かって移行する。移行する前に `settings.json.bak-<元の版>` を残す。
  新しい版で書いた設定を古い版で開いたときは、知らない項目を消さずに残す (戻しても困らないように)。
- **プロジェクト**: 今の `FormatVersion` を使い、新しい形式のプロジェクトを古い版で開いたら「新しい版で作られたため開けません / 一部が失われます」を出す。
  形式を上げる版では、保存のときに元のファイルを `.bak` として残す。
- **プラグイン**: プラグイン API の版 (設計書 22.17) を `plugin.json` で宣言させ、合わない版は読み込まずに「プラグインの管理」で理由を出す (今と同じ)。
  同梱のプラグイン (VOICEVOX) は本体と一緒に更新される。
- **キャッシュ**: プロキシ・サムネイルのキャッシュのキーにアプリの版 (MINOR まで) を含め、形式が変わったら作り直す。

## 8. 作業の順番

| 段階 | 内容 | 主なファイル |
|---|---|---|
| 1 ✅ | タグから版を入れる (`packaging/version.sh`)・About と `--version` に表示・配布物の名前をそろえる | `Directory.Build.props`・`Services/AppInfo.cs`・`Program.cs`・`package.yml`・`appimage/build.sh` |
| 2 ✅ | Linux を 22.04 のランナーで作る・glibc の確認 (`packaging/check-glibc.sh`)。OpenAL の同梱は main の設計書 22.80 (NuGet の Silk.NET.OpenAL.Soft.Native) を使う | `package.yml`・`publish-all.sh` |
| 3 ✅ | Release ジョブ (下書き・SHA256SUMS・署名・provenance・ソース) | `package.yml` の `release`・`packaging/release/` |
| 4 ✅ | **最初のリリース `v0.1.0`** (更新の仕組みはまだなし)。README のインストールを Releases に向ける | `README.md` |
| 5 | アプリ内の更新確認 (通知だけ)・`update.json`・GitHub Pages | `Services/UpdateService.cs` (新規)・環境設定 |
| 6 | AppImage の zsync とアプリ内の差分更新 | `appimage/build.sh`・`UpdateService.cs` |
| 7 (途中) | Flathub 用のマニフェスト (dotnet の拡張・nuget-sources) ✅・`v0.1.1` ✅・申請 (開発者が自分で行う。4.3) | `packaging/flatpak/`・Flathub のリポジトリ |
| 8 | 設定の `schemaVersion` と移行・キャッシュのキー | `AppSettings.cs` ほか |
| 9 | AUR の `video-builder-bin` (任意) | 別リポジトリ |

段階 4 で一度リリースしておけば、段階 5 以降を入れた版から先は更新の通知が届く (`v0.1.0` の利用者には README と Release で知らせる)。

### 段階 1〜3 で決めたこと

- 版の決め方は `packaging/version.sh` 1 か所 (`VB_VERSION` → Actions のタグ → 今のコミットのタグ → `0.0.0-dev`)。SemVer の形でなければ、どのジョブも最初に止まる。
  各ジョブは最初に `VB_VERSION` を決めて `GITHUB_ENV` に入れ、発行・名前付け・`--version` の確認がすべて同じ値を使う。
- Linux のジョブは、発行したアプリを `--version` で起動して、版がタグと合っていることを確かめる (画面は出さない)。
- OpenAL は、main で先に入った設計書 22.80 の方法 (Linux・macOS は NuGet の Silk.NET.OpenAL.Soft.Native、Windows は `build-windows.ps1` で作ったもの) を使う。
  この PR で最初に作った Linux 用のソースからのビルド (`packaging/openal/build.sh`) は、main とのマージで取りやめた。
  この方法では、利用者の環境に OpenAL があっても同梱の `libopenal.so` が使われる (`--report-audio` で確かめた)。
  NuGet の `libopenal.so` も 22.04 で動くかは、`check-glibc.sh` が発行したフォルダごと確かめる。
  release ジョブは、その版 (今は 1.23.1) の openal-soft のソースを `*-linux-third-party-sources.tar` に入れる。
- 同梱した x264・x265 などが Ubuntu のどのソースパッケージの何版かは、`ffmpeg/build.sh --bundle` が `ffmpeg/licenses/system-packages.txt` に書く。
  release ジョブはそれを tar.gz から読み、`apt-get source` で同じ版のソースを取って `*-linux-third-party-sources.tar` に入れる。
- Windows・macOS の zip に同梱した MSYS2・Homebrew のライブラリのソースは、まだ Release に入れていない (残り。段階 3 の続き)。
  GPL の条件を満たさないまま配らないよう、ソースを入れられるまでは **zip を Release に載せない** (`v0.1.0` は Linux だけ)。
  `assemble.sh` は `VB_RELEASE_ZIPS=1` のときだけ zip を求める。載せるようにするときは、`package.yml` の release ジョブで
  `VB_RELEASE_ZIPS=1` にし、`needs` に `windows`・`macos` を戻す。zip は今までどおり Actions の Artifacts から取れる。

### 段階 4 で決めたこと

- `v0.1.0` は 2026-12-07 に公開した ([Release](https://github.com/Kimu1109/video-builder/releases/tag/v0.1.0))。載せたのは **Linux の配布物だけ** (AppImage・Flatpak バンドル・tar.gz を x64 と arm64、本体と同梱ライブラリのソース、`SHA256SUMS` と署名)。
  Windows・macOS の zip は、同梱したライブラリのソースを添えられるまで載せない (段階 1〜3 の最後の項目)。
- 公開の前に、下書きの x86_64 の AppImage で次を確かめた: `SHA256SUMS` の署名 (`Verified OK`)・ハッシュ・出所の証明 (タグ `v0.1.0`・`package.yml`)・`--version` が `video-builder 0.1.0 (fd2e2ca)`。
- 自動で作られるリリースノートは PR の一覧だけなので、先頭にダウンロードの表・ライセンスとソース・確かめ方を手で足した。
- AppImageLauncher を入れた PC では、AppImage を直接起動すると AppImageLauncher が横取りしてダイアログを出す。確かめるときは `APPIMAGELAUNCHER_DISABLE=1` を付ける。

### 段階 7 で決めたこと

- `v0.1.1` は 2026-12-07 に公開した ([Release](https://github.com/Kimu1109/video-builder/releases/tag/v0.1.1))。Flathub に出す準備 (ソースからのビルド・アプリの ID・権限・metainfo) を入れた版。載せたものは `v0.1.0` と同じ (Linux だけ)。
- 公開の前に、`v0.1.0` と同じことを確かめた。
  - `SHA256SUMS` の署名 (`Verified OK`)・ハッシュ・出所の証明 (タグ `v0.1.1`・`5dbb0cb`)
  - `--version` が `video-builder 0.1.1 (5dbb0cb)` を返すこと
- リリースノートの先頭に「変わったこと」を足した。Flatpak のアプリの ID が変わったので、0.1.0 の `.flatpak` とは別のアプリとして入ることと、古いものの消し方を書いた。
- Flathub への提出は、生成 AI のルール (4.3) のため、開発者が自分で行う。

## 9. 決めておきたいこと

- ~~Flathub に出すか~~ → 出す (2026-12-07 に決めた)。段階 7 の作業 (dotnet の拡張・`nuget-sources.json`・metainfo・権限の見直し) を進める。
- 更新確認の既定をオンにするか、初回に聞くか (この案は初回に聞く)。
- ベータのチャンネルを最初から作るか。
- 署名の鍵を誰が持つか (今は 1 人。鍵を失ったときの手順も README に書く)。

## 10. リリースの手順

### 10.1 最初に 1 回だけ

1. 署名の鍵を作る (秘密鍵はリポジトリの外に置く):

   ```bash
   packaging/release/new-signing-key.sh ~/video-builder-release-keys
   ```

   `packaging/release/signing-key.pub.pem` (公開鍵) ができるのでコミットする。秘密鍵は別の場所にも控える。
2. GitHub のリポジトリの Settings → Environments で `release` を作る。
   - Deployment branches and tags: タグ `v*` と、試しに作るとき用に `main` を許可する。
   - 必要なら Required reviewers に自分を入れる (タグを push しても、承認するまで Release ジョブが待つ)。
3. 秘密鍵をシークレットに入れる (`new-signing-key.sh` が出すコマンド):

   ```bash
   gh secret set RELEASE_SIGNING_KEY --env release --repo Kimu1109/video-builder < ~/video-builder-release-keys/video-builder-release-key.pem
   ```

### 10.2 リリースのたび

1. `packaging/flatpak/io.github.kimu1109.video_builder.VideoBuilder.metainfo.xml` の `<releases>` の先頭に、その版の `<release version="0.2.0" date="...">` (概要とリリースのページの URL) を足してコミットする。Flathub のアプリのページの「変更点」に出る。
2. (任意) Actions の Package を手で動かし、`release_dry_run` を付けて、Artifacts の `release-dry-run` の中身を確かめる。
3. タグを付けて push する (ベータは `v0.2.0-beta.1`):

   ```bash
   git tag -a v0.2.0 -m "video-builder 0.2.0"
   ```

   ```bash
   git push origin v0.2.0
   ```

4. Package ワークフローが終わると、GitHub Release の**下書き**ができる。リリースノートを直し、配布物を 1 つ落として起動を確かめてから「Publish release」を押す。
5. 失敗したとき: 原因を直したコミットに、タグを付け直さずに**新しい版**を付ける (公開した版の中身は変えない)。
   下書きのまま直す場合はジョブを再実行すれば、下書きのファイルが上書きされる。

### 10.3 利用者が確かめる方法

```bash
openssl dgst -sha256 -verify signing-key.pub.pem -signature SHA256SUMS.sig SHA256SUMS
```

```bash
sha256sum -c --ignore-missing SHA256SUMS
```

```bash
gh attestation verify video-builder-0.2.0-linux-x86_64.AppImage --repo Kimu1109/video-builder
```
