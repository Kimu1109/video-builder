#!/usr/bin/env bash
# Flatpak を作る。
#
#   packaging/flatpak/build.sh [--bundle] [--arch x64|arm64]
#
# 必要なもの: flatpak、flatpak-builder、Flathub の org.freedesktop.Platform//26.08・Sdk//26.08・Sdk.Extension.dotnet10//26.08
# (flatpak install flathub org.freedesktop.Platform//26.08 org.freedesktop.Sdk//26.08 org.freedesktop.Sdk.Extension.dotnet10//26.08)。
# 本体も FFmpeg 9・x264・x265 もマニフェストの中でソースから作るので、1 回目は時間がかかる (2 回目からは flatpak-builder が使い回す)。
# Flathub と同じく、ビルド中はネットにつながない (NuGet のパッケージは nuget-sources.json から)。
# git が追跡しているファイル (作業中の変更も含む) を artifacts/flatpak/source に写し、それを flatpak-builder で組み立てて、
# 利用者の環境 (--user) に入れる。
# --bundle を付けると、配布用の 1 ファイル (artifacts/flatpak/video-builder-<版>-linux-<x86_64|aarch64>.flatpak) も作る。
#
# --arch を省くと、この PC のアーキテクチャ (uname -m) にする。FFmpeg などはマニフェストの中でソースから作るので、
# ほかのアーキテクチャ向けに作るには、そのアーキテクチャのランタイムと qemu-user (binfmt) が要り、とても遅い。
# arm64 向けは arm64 の PC で作るのがよい。
#
# 環境変数 FLATPAK_BUILDER_ARGS に、flatpak-builder に足す引数を書ける (CI では --disable-rofiles-fuse など)。
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
out="$root/artifacts/flatpak"
mkdir -p "$out"

case "$(uname -m)" in
  x86_64) arch=x64 ;;
  aarch64|arm64) arch=arm64 ;;
  *) arch="" ;;
esac
bundle=0
while [ $# -gt 0 ]; do
  case "$1" in
    --bundle) bundle=1; shift ;;
    --arch) arch="$2"; shift 2 ;;
    *) echo "不明な引数: $1" >&2; exit 1 ;;
  esac
done
case "$arch" in
  x64) flatpak_arch=x86_64 ;;
  arm64) flatpak_arch=aarch64 ;;
  *) echo "対応していないアーキテクチャ: $arch" >&2; exit 1 ;;
esac

version="$("$root/packaging/version.sh")"

# ソースを写す (bin・obj・artifacts などの無視しているファイルは入れない。消したファイルは飛ばす)
rm -rf "$out/source"
mkdir -p "$out/source"
( cd "$root" && git ls-files -z --cached --others --exclude-standard \
    | tar --null -T - --ignore-failed-read -cf - 2>/dev/null ) | tar -xf - -C "$out/source"

# 版を入れたマニフェスト (元のマニフェストと同じフォルダに置き、相対パスをそのまま使う。.gitignore 済み)
manifest="$here/.build.yml"
sed "s/^\(        VB_VERSION:\) [^ ]*/\1 $version/" "$here/io.github.kimu1109.video_builder.VideoBuilder.yml" > "$manifest"
grep -q "VB_VERSION: $version" "$manifest" || { echo "マニフェストに版を入れられませんでした" >&2; exit 1; }

# flatpak-builder がなければ、Flathub の org.flatpak.Builder を使う
if command -v flatpak-builder >/dev/null; then builder=(flatpak-builder); else builder=(flatpak run org.flatpak.Builder); fi

# 書き出し先のリポジトリ (ostree) は、既定ではディスク全体の 3% の空きを残そうとする。
# 大きいディスクだと数十 GB になり、空きが足りていても書き出しで失敗するので、500MB にする
if [ ! -f "$out/repo/config" ]; then
  if command -v ostree >/dev/null; then ostree init --mode=archive-z2 --repo="$out/repo"
  else flatpak run --command=ostree --filesystem="$out" org.flatpak.Builder init --mode=archive-z2 --repo="$out/repo"; fi
fi
grep -q '^min-free-space-size=' "$out/repo/config" ||
  sed -i 's/^\[core\]$/[core]\nmin-free-space-size=500MB/' "$out/repo/config"
# shellcheck disable=SC2086  # FLATPAK_BUILDER_ARGS は空白で区切った引数として渡す
"${builder[@]}" --user --install --force-clean --arch="$flatpak_arch" ${FLATPAK_BUILDER_ARGS:-} --repo="$out/repo" --state-dir="$out/.flatpak-builder" \
  "$out/build-$flatpak_arch" "$manifest"

if [ "$bundle" = 1 ]; then
  name="video-builder-$version-linux-$flatpak_arch.flatpak"
  rm -f "$out"/video-builder-*.flatpak
  flatpak build-bundle --arch="$flatpak_arch" "$out/repo" "$out/$name" io.github.kimu1109.video_builder.VideoBuilder \
    --runtime-repo=https://flathub.org/repo/flathub.flatpakrepo
  echo "バンドル: $out/$name"
fi
echo "起動: flatpak run io.github.kimu1109.video_builder.VideoBuilder"
