#!/usr/bin/env bash
# 音声の再生に使う OpenAL Soft (LGPL-2.0-or-later) を、openal-soft.org のソースから作る。Linux だけ。
#
#   packaging/openal/build.sh --prefix <インストール先> [--bundle <同梱先>]
#
# --prefix : make install する場所 (2 回目からは作り直さずに使い回す)
# --bundle : 配布物に入れる libopenal.so.1 と、ライセンスの文書 (<同梱先>/licenses) を <同梱先> に集める。
#            publish-all.sh は artifacts/openal-bundle/<RID> を、AppImage は自分で作ったものを、実行ファイルの隣に置く。
#
# アプリは利用者の環境の libopenal.so.1 を先に探し (Silk.NET)、なければ実行ファイルの隣のものを使う。
# PipeWire・PulseAudio・ALSA は実行時に dlopen で読む (ALSOFT_DLOPEN) ので、どれも同梱しない。
# 版と sha256 は Flatpak のマニフェストと同じにする (PackagingTests で確かめている)。
#
# 必要なもの (Ubuntu 22.04): build-essential cmake libpulse-dev libasound2-dev libpipewire-0.3-dev
set -euo pipefail

OPENAL_VERSION="1.24.3"
OPENAL_SHA256="cb5e6197a1c0da0edcf2a81024953cc8fa8545c3b9474e48c852af709d587892"

# 同梱する libopenal.so.1 が直接読んでよいライブラリ (これ以外は利用者の環境にあるとは限らない)
ALLOWED_NEEDED='^(libc|libm|libdl|libpthread|librt|libstdc\+\+|libgcc_s|libatomic|ld-linux.*)\.so'

prefix="" bundle=""
while [ $# -gt 0 ]; do
  case "$1" in
    --prefix) prefix="$2"; shift 2 ;;
    --bundle) bundle="$2"; shift 2 ;;
    --print-version) echo "$OPENAL_VERSION"; exit 0 ;;
    --print-source) echo "https://openal-soft.org/openal-releases/openal-soft-$OPENAL_VERSION.tar.bz2 $OPENAL_SHA256"; exit 0 ;;
    *) echo "不明な引数: $1" >&2; exit 1 ;;
  esac
done
[ -n "$prefix" ] || { echo "--prefix を指定してください" >&2; exit 1; }
[ "$(uname -s)" = Linux ] || { echo "OpenAL Soft を同梱するのは Linux だけです" >&2; exit 1; }
prefix="$(mkdir -p "$prefix" && cd "$prefix" && pwd)"

work="${OPENAL_WORK_DIR:-$(mktemp -d)}"
mkdir -p "$work"
tarball="$work/openal-soft-$OPENAL_VERSION.tar.bz2"
src="$work/openal-soft-$OPENAL_VERSION"

if [ ! -f "$prefix/share/licenses/openal-soft/COPYING" ]; then
  [ -f "$tarball" ] || curl -sSfL --retry 3 -o "$tarball" "https://openal-soft.org/openal-releases/openal-soft-$OPENAL_VERSION.tar.bz2"
  echo "$OPENAL_SHA256  $tarball" | sha256sum -c -
  rm -rf "$src"
  tar -C "$work" -xjf "$tarball"
  # 音の出力先は、Linux で使われているもの (PipeWire・PulseAudio・ALSA) を必ず入れる (開発用パッケージが足りなければ失敗させる)。
  # JACK・sndio・SDL2・PortAudio は使わない (sndio は dlopen で読めず、libsndio を直接読んでしまう)
  cmake -S "$src" -B "$src/build" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_PREFIX="$prefix" \
    -DCMAKE_INSTALL_LIBDIR=lib \
    -DALSOFT_EXAMPLES=OFF -DALSOFT_UTILS=OFF \
    -DALSOFT_INSTALL_CONFIG=OFF -DALSOFT_INSTALL_HRTF_DATA=OFF -DALSOFT_INSTALL_AMBDEC_PRESETS=OFF \
    -DALSOFT_DLOPEN=ON \
    -DALSOFT_REQUIRE_PIPEWIRE=ON -DALSOFT_REQUIRE_PULSEAUDIO=ON -DALSOFT_REQUIRE_ALSA=ON \
    -DALSOFT_BACKEND_JACK=OFF -DALSOFT_BACKEND_SNDIO=OFF -DALSOFT_BACKEND_SDL2=OFF -DALSOFT_BACKEND_PORTAUDIO=OFF
  cmake --build "$src/build" -j"$(nproc)"
  cmake --install "$src/build"
  mkdir -p "$prefix/share/licenses/openal-soft"
  cp "$src/COPYING" "$prefix/share/licenses/openal-soft/"
  [ -f "$src/BSD-3Clause" ] && cp "$src/BSD-3Clause" "$prefix/share/licenses/openal-soft/"
  echo "source: https://openal-soft.org/openal-releases/openal-soft-$OPENAL_VERSION.tar.bz2 (sha256 $OPENAL_SHA256)" \
    > "$prefix/share/licenses/openal-soft/SOURCE.txt"
else
  echo "OpenAL Soft はすでに $prefix にあります (作り直すときは消してから実行)"
fi

[ -n "$bundle" ] || exit 0
mkdir -p "$bundle/licenses"
cp -L "$prefix/lib/libopenal.so.1" "$bundle/libopenal.so.1"
chmod 644 "$bundle/libopenal.so.1"
cp "$prefix/share/licenses/openal-soft/"* "$bundle/licenses/"

# 利用者の環境にないかもしれないライブラリ (libpulse など) を直接読んでいないこと
needed() { LC_ALL=C readelf -d "$1" | grep -F '(NEEDED)' | grep -oE '\[[^]]+\]' | tr -d '[]'; }
[ -n "$(needed "$bundle/libopenal.so.1")" ] || { echo "libopenal.so.1 の依存を読めません" >&2; exit 1; }
bad=$(needed "$bundle/libopenal.so.1" | grep -vE "$ALLOWED_NEEDED" || true)
if [ -n "$bad" ]; then
  echo "libopenal.so.1 が、同梱しないライブラリを直接読んでいます: $bad" >&2
  exit 1
fi
echo "OpenAL Soft $OPENAL_VERSION: $bundle/libopenal.so.1"
