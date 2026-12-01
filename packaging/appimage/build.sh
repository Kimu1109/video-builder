#!/usr/bin/env bash
# AppImage を作る。
#
#   packaging/appimage/build.sh [x64|arm64]
#
# アーキテクチャを省くと、この PC のもの (uname -m) にする。FFmpeg を同梱するので、作れるのはこの PC と同じアーキテクチャだけ。
#
# 必要なもの: .NET 10 SDK。appimagetool が PATH にあれば AppImage まで作り、
# なければ AppDir (展開した状態) を作ったところで止まる。
#
# FFmpeg 9 (x264・x265 入りの GPL ビルド) は packaging/ffmpeg/build.sh で作り、usr/bin/ffmpeg に同梱する
# (そのための開発用パッケージと patchelf が要る。README の「必要なもの」を参照)。
# 作った FFmpeg は artifacts/ffmpeg に残し、2 回目からは使い回す。
# OpenAL Soft も packaging/openal/build.sh で作って同梱する (利用者の環境に libopenal.so.1 があれば、そちらを使う)。
# 版は packaging/version.sh で決め、video-builder-<版>-linux-<x86_64|aarch64>.AppImage という名前にする。
# 配布物全体は GPL-3.0-or-later の条件で配る (THIRD_PARTY_NOTICES.md)。
set -euo pipefail

case "$(uname -m)" in
  x86_64) host=x64 ;;
  aarch64|arm64) host=arm64 ;;
  *) host="" ;;
esac
arch="${1:-$host}"
case "$arch" in
  x64) appimage_arch=x86_64 ;;
  arm64) appimage_arch=aarch64 ;;
  *) echo "対応していないアーキテクチャ: $arch" >&2; exit 1 ;;
esac
# FFmpeg はこの PC 向けにしか作れないので、ほかのアーキテクチャの AppImage は、そのアーキテクチャの PC で作る
if [ "$arch" != "$host" ]; then
  echo "FFmpeg を同梱するため、$appimage_arch の AppImage は $appimage_arch の PC で作ってください (この PC は $(uname -m))" >&2
  exit 1
fi

root="$(cd "$(dirname "$0")/../.." && pwd)"
out="$root/artifacts/appimage"
appdir="$out/video-builder.AppDir"
version="$("$root/packaging/version.sh")"

rm -rf "$appdir"
mkdir -p "$appdir/usr/bin" "$appdir/usr/share/applications" "$appdir/usr/share/icons/hicolor/scalable/apps"

dotnet publish "$root/src/VideoBuilder.App" -c Release -r "linux-$arch" --self-contained true \
  -p:DebugType=none -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:Version="$version" -o "$appdir/usr/bin"

# 同梱するプラグイン (VOICEVOX 連携など)
"$root/packaging/publish-plugins.sh" "$appdir/usr/bin"

# FFmpeg と、それが使うコーデックのライブラリを同梱する (FFmpegLoader は実行ファイルの隣の ffmpeg フォルダを探す)
"$root/packaging/ffmpeg/build.sh" --prefix "$root/artifacts/ffmpeg/linux-$arch" --bundle "$appdir/usr/bin/ffmpeg"
# OpenAL Soft (音声の再生)。実行ファイルの隣に置く (アプリは利用者の環境のものを先に探す)
"$root/packaging/openal/build.sh" --prefix "$root/artifacts/openal/linux-$arch" --bundle "$out/openal-bundle"
cp "$out/openal-bundle/libopenal.so.1" "$appdir/usr/bin/"
mkdir -p "$appdir/usr/share/licenses/openal-soft"
cp -R "$out/openal-bundle/licenses/." "$appdir/usr/share/licenses/openal-soft/"
# ライセンスの文書
mkdir -p "$appdir/usr/share/licenses/video-builder"
cp "$root/LICENSE" "$root/COPYING" "$root/COPYING.LESSER" "$root/THIRD_PARTY_NOTICES.md" "$appdir/usr/share/licenses/video-builder/"

cp "$root/packaging/video-builder.desktop" "$appdir/usr/share/applications/"
cp "$root/packaging/video-builder.desktop" "$appdir/"
cp "$root/packaging/video-builder.svg" "$appdir/usr/share/icons/hicolor/scalable/apps/"
cp "$root/packaging/video-builder.svg" "$appdir/"

cat > "$appdir/AppRun" <<'APPRUN'
#!/bin/sh
here="$(dirname "$(readlink -f "$0")")"
exec "$here/usr/bin/video-builder" "$@"
APPRUN
chmod +x "$appdir/AppRun" "$appdir/usr/bin/video-builder"

echo "AppDir: $appdir"
if command -v appimagetool >/dev/null 2>&1; then
  ARCH="$appimage_arch" appimagetool "$appdir" "$out/video-builder-$version-linux-$appimage_arch.AppImage"
  echo "AppImage: $out/video-builder-$version-linux-$appimage_arch.AppImage"
else
  echo "appimagetool が見つからないため、AppDir までで終了します。"
  echo "https://github.com/AppImage/appimagetool から入手して、もう一度実行してください。"
fi
