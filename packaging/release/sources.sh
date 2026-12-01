#!/usr/bin/env bash
# Linux の配布物 (AppImage・tar.gz) に同梱した GPL・LGPL のライブラリのソースを、1 つの tar にまとめる。
# x264・x265 が GPL なので、配布物と一緒に対応するソースを置く (THIRD_PARTY_NOTICES.md・docs/RELEASE_LINUX.md の 4.2)。
#
#   packaging/release/sources.sh <出力する .tar> <linux の tar.gz> [...]
#
# 入れるもの:
#   - FFmpeg: 作るのに使った tarball (packaging/ffmpeg/build.sh と同じ URL と sha256)
#   - OpenAL Soft: Linux の配布物には NuGet の Silk.NET.OpenAL.Soft.Native が入るので、その版の openal-soft の tarball
#     (版は Directory.Packages.props から読む。下の OPENAL_SHA256 にない版になったら、sha256 を足すまで失敗させる)
#   - dav1d: 22.04 のランナーではソースから作る (packaging/dav1d/build.sh) ので、その tarball
#   - x264・x265・libvpx など、Ubuntu のパッケージから同梱したもの: その版のソースパッケージ (apt-get source)。
#     どのパッケージの何版かは、配布物の ffmpeg/licenses/system-packages.txt (ffmpeg/build.sh --bundle が書く) から読む
# apt-get source を使うので、deb-src を有効にした、配布物を作ったのと同じ Ubuntu (22.04) で実行する。
# Flatpak は Flathub と同じくマニフェストの中でソースから作り、ソースの場所はマニフェストに書いてある。
set -euo pipefail

# openal-soft の tarball の sha256 (版ごと。https://openal-soft.org/openal-releases/)
declare -A OPENAL_SHA256=(
  [1.23.1]=796f4b89134c4e57270b7f0d755f0fa3435b90da437b745160a49bd41c845b21
)

root="$(cd "$(dirname "$0")/../.." && pwd)"
out="${1:?出力する .tar を指定してください}"
shift
[ $# -gt 0 ] || { echo "Linux の tar.gz を指定してください" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
name="$(basename "$out" .tar)"
dir="$work/$name"
mkdir -p "$dir/ubuntu"

fetch() {   # <URL> <sha256>
  local file="$dir/$(basename "$1")"
  curl -sSfL --retry 3 -o "$file" "$1"
  echo "$2  $file" | sha256sum -c - >/dev/null
  echo "  $(basename "$1")"
}
echo "ソースを集めます: $out"
# shellcheck disable=SC2046  # URL と sha256 を 2 つの引数として渡す
fetch $("$root/packaging/ffmpeg/build.sh" --print-source)
openal_version="$(grep -oP 'Include="Silk\.NET\.OpenAL\.Soft\.Native" Version="\K[^"]+' "$root/Directory.Packages.props")"
[ -n "${OPENAL_SHA256[$openal_version]:-}" ] \
  || { echo "openal-soft $openal_version の sha256 が sources.sh にありません (Silk.NET.OpenAL.Soft.Native の版が変わったら足す)" >&2; exit 1; }
fetch "https://openal-soft.org/openal-releases/openal-soft-$openal_version.tar.bz2" "${OPENAL_SHA256[$openal_version]}"

# 配布物の中の system-packages.txt (「ソースパッケージ 版 ファイル名」の行)
for t in "$@"; do
  tar -xzf "$t" -O --wildcards '*/ffmpeg/licenses/system-packages.txt' >> "$work/packages.txt" \
    || { echo "$t に ffmpeg/licenses/system-packages.txt がありません" >&2; exit 1; }
done
# ディストリのパッケージでないもの (unpackaged) は、ソースから作ったものとして知っているものだけを認める
while read -r _ _ file; do
  case "$file" in
    libdav1d.so.*) dav1d=1 ;;
    *) echo "$file はディストリのパッケージでなく、ソースの入れ方が分かりません" >&2; exit 1 ;;
  esac
done < <(awk '$1 == "unpackaged"' "$work/packages.txt")
if [ "${dav1d:-0}" = 1 ]; then
  # shellcheck disable=SC2046
  fetch $("$root/packaging/dav1d/build.sh" --print-source)
fi
mapfile -t pkgs < <(awk 'NF >= 2 && $1 != "unpackaged" {print $1 "=" $2}' "$work/packages.txt" | sort -u)
[ ${#pkgs[@]} -gt 0 ] || { echo "同梱したパッケージの一覧が空です" >&2; exit 1; }
for p in "${pkgs[@]}"; do
  echo "  $p"
  ( cd "$dir/ubuntu" && apt-get source --download-only -qq "$p" ) \
    || { echo "$p のソースを取れません (deb-src が有効か、その版がまだアーカイブにあるかを確かめる)" >&2; exit 1; }
done

{
  echo "video-builder の Linux の配布物 (AppImage・tar.gz) に同梱したライブラリのソース"
  echo
  echo "ffmpeg-*.tar.xz        FFmpeg。設定は配布物の ffmpeg/licenses/CONFIGURATION.txt"
  echo "openal-soft-*.tar.bz2  OpenAL Soft。配布物の libopenal.so は NuGet の Silk.NET.OpenAL.Soft.Native ($openal_version) のもの"
  [ "${dav1d:-0}" = 1 ] && echo "dav1d-*.tar.xz         dav1d。作り方は packaging/dav1d/build.sh"
  echo "ubuntu/                Ubuntu 22.04 のパッケージから同梱したライブラリのソースパッケージ (dpkg-source -x で展開)"
  echo
  echo "同梱したファイルとソースパッケージ:"
  sort -u "$work/packages.txt" | awk '$1 == "unpackaged" {print "  " $3 "  <-  ソースから作ったもの"; next} {print "  " $3 "  <-  " $1 " " $2}'
  echo
  echo "作り方 (configure の設定など) は、同じ版の本体のソース (video-builder-*-source.tar.gz) の packaging/ にある。"
} > "$dir/README.txt"

tar -C "$work" -cf "$out" "$name"
echo "  $(du -h "$out" | cut -f1)  $out"
