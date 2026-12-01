#!/usr/bin/env bash
# 作った FFmpeg で使うコーデック (x264・x265・libvpx) が、その CPU の SIMD (ARM64 は NEON、x64 は SSE・AVX) を使うかを確かめる。
#
#   packaging/ffmpeg/check-simd.sh <ffmpeg の実行ファイル> <aarch64|x86_64>
#
# 小さな動画を実際にエンコードして、各ライブラリが出す記録を見る (DLL を読み込めることも同時に確かめられる)。
#   x264・x265: "using cpu capabilities: ..."。SIMD なしで作られていると "none!" になる
#   libvpx    : 作ったときの configure の設定 (-loglevel verbose で出る)。--target=generic-gnu は SIMD なし
# MSYS2 の x265 は ARM64 では SIMD なしで作られていた (build.sh の X265_VERSION の説明)。
# 気づかないまま書き出しが数倍遅くなるので、配布物を作る CI で止める。
set -uo pipefail

ffmpeg="${1:?ffmpeg の実行ファイルを指定してください}"
arch="${2:?CPU (aarch64 か x86_64) を指定してください}"
case "$arch" in
  aarch64) want_x264="NEON"; want_x265="NEON" ;;
  x86_64)  want_x264="SSE2"; want_x265="SSE2" ;;
  *) echo "対応していない CPU: $arch" >&2; exit 1 ;;
esac

failed=0
fail() { echo "!! $*" >&2; failed=1; }

# encode <エンコーダ> [ffmpeg のログの細かさ]: 10 フレームをエンコードし、記録 (標準エラー) を返す
encode() {
  "$ffmpeg" -hide_banner -nostdin -loglevel "${2:-info}" -f lavfi -i testsrc2=size=320x240:rate=30 -frames:v 10 \
    -c:v "$1" -f null - 2>&1 | tr -d '\r'
}

# check_caps <エンコーダ> <あるべき機能>
check_caps() {
  local log caps
  log="$(encode "$1")"
  caps="$(printf '%s\n' "$log" | grep -m1 'using cpu capabilities:' | sed 's/.*using cpu capabilities: *//')"
  echo "$1: ${caps:-(記録なし)}"
  if [ -z "$caps" ]; then
    printf '%s\n' "$log" | tail -n 20 >&2
    fail "$1: CPU の機能の記録がありません (エンコードできない?)"
  elif [[ "$caps" == none* ]] || [[ " $caps " != *" $2"* ]]; then
    fail "$1: $2 を使っていません (SIMD なしで作られている)"
  fi
}

check_caps libx264 "$want_x264"
check_caps libx265 "$want_x265"

# libvpx: バージョンの次の行に、作ったときの configure の設定が出る
vpx="$(encode libvpx-vp9 verbose | grep -m1 -- '--target=')"
echo "libvpx-vp9: ${vpx:-(記録なし)}"
if [ -z "$vpx" ]; then
  fail "libvpx-vp9: 作ったときの設定の記録がありません (エンコードできない?)"
elif [[ "$vpx" == *generic-gnu* ]] || [[ "$vpx" == *--disable-neon* ]] || [[ "$vpx" == *--disable-sse2* ]]; then
  fail "libvpx-vp9: SIMD なしで作られています"
fi

exit $failed
