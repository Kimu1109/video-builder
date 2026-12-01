#!/usr/bin/env bash
# AV1 のデコーダ dav1d (BSD-2-Clause) を、videolan.org のソースから作る。Linux の配布物 (AppImage・tar.gz) 用。
#
#   packaging/dav1d/build.sh --prefix <インストール先>
#
# 配布物は対応する最も古い Ubuntu (22.04) で作るが、22.04 の libdav1d は 0.9.2 で、FFmpeg 9 は dav1d 1.0.0 以上を求める。
# そのため 22.04 のランナーでは、これで作ったものを /usr/local に入れてから FFmpeg を作る (package.yml)。
# FFmpeg の --bundle は /usr/local の libdav1d も同梱し、release ジョブは同じ版のソースを Release に入れる (packaging/release/sources.sh)。
#
# 必要なもの: meson・ninja・nasm (x86_64)
set -euo pipefail

DAV1D_VERSION="1.5.1"
DAV1D_SHA256="401813f1f89fa8fd4295805aa5284d9aed9bc7fc1fdbe554af4292f64cbabe21"
DAV1D_URL="https://downloads.videolan.org/pub/videolan/dav1d/$DAV1D_VERSION/dav1d-$DAV1D_VERSION.tar.xz"

prefix=""
while [ $# -gt 0 ]; do
  case "$1" in
    --prefix) prefix="$2"; shift 2 ;;
    --print-version) echo "$DAV1D_VERSION"; exit 0 ;;
    --print-source) echo "$DAV1D_URL $DAV1D_SHA256"; exit 0 ;;
    *) echo "不明な引数: $1" >&2; exit 1 ;;
  esac
done
[ -n "$prefix" ] || { echo "--prefix を指定してください" >&2; exit 1; }

work="${DAV1D_WORK_DIR:-$(mktemp -d)}"
mkdir -p "$work"
tarball="$work/dav1d-$DAV1D_VERSION.tar.xz"
src="$work/dav1d-$DAV1D_VERSION"

[ -f "$tarball" ] || curl -sSfL --retry 3 -o "$tarball" "$DAV1D_URL"
echo "$DAV1D_SHA256  $tarball" | sha256sum -c -
rm -rf "$src"
tar -C "$work" -xJf "$tarball"
# libdir は lib にする (/usr/local/lib は ld.so と pkg-config が最初から探す)
meson setup "$src/build" "$src" --prefix="$prefix" --libdir=lib --buildtype=release --default-library=shared \
  -Denable_tools=false -Denable_tests=false
ninja -C "$src/build"
meson install -C "$src/build"
echo "dav1d $DAV1D_VERSION: $prefix"
