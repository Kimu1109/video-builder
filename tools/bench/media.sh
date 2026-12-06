#!/usr/bin/env bash
# 動画のデコード・シーク・書き出し・プロキシ・音声を測る (設計書 22.90)。
#
#   tools/bench/media.sh [場面...]          場面: Playback PacedPlayback Seek Export Proxy Audio (省略するとすべて)
#
# 環境変数:
#   VIDEO_BUILDER_FFMPEG  FFmpeg 9 の共有ライブラリのフォルダ。なければ ~/.local/ffmpeg9/lib → ~/ffmpeg/lib の順に探す
#                         (packaging/ffmpeg/build.sh --prefix で作ったもの。CI と同じ)
#   VB_MEDIA_BENCH_DIR    素材を置くフォルダ (既定: ~/.cache/video-builder-bench。一度作った素材は使い回す)
#   VIDEO_BUILDER_GPU     使う GPU (nvidia・intel など。既定は自動)
#
# 結果は bench-results/media-<日時>-<コミット>.txt に書く (1 行 1 計測、「BENCH 場面 項目=値 ...」)。
# 前の結果と比べるときは、同じ PC で続けて流して diff などで見る (時間帯で 1 割ほど動くことがある)。
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)

if [ -z "${VIDEO_BUILDER_FFMPEG:-}" ]; then
  for d in "$HOME/.local/ffmpeg9/lib" "$HOME/ffmpeg/lib"; do
    if [ -e "$d/libavcodec.so.63" ] || [ -e "$d/libavcodec.63.dylib" ]; then VIDEO_BUILDER_FFMPEG=$d; break; fi
  done
fi
if [ -z "${VIDEO_BUILDER_FFMPEG:-}" ]; then
  echo "FFmpeg 9 の共有ライブラリが見つかりません。VIDEO_BUILDER_FFMPEG に指定するか、packaging/ffmpeg/build.sh --prefix ~/ffmpeg で作ってください" >&2
  exit 1
fi
export VIDEO_BUILDER_FFMPEG
export LD_LIBRARY_PATH="$VIDEO_BUILDER_FFMPEG${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
# 素材を作る ffmpeg コマンドも、同じ FFmpeg のものを先に使う
[ -x "$VIDEO_BUILDER_FFMPEG/../bin/ffmpeg" ] && export PATH="$(cd "$VIDEO_BUILDER_FFMPEG/../bin" && pwd):$PATH"

scenes=("$@")
[ ${#scenes[@]} -eq 0 ] && scenes=(Playback PacedPlayback Seek Export Proxy Audio)
filter=$(printf 'FullyQualifiedName=VideoBuilder.Tests.MediaBenchmarks.%s|' "${scenes[@]}")
filter=${filter%|}

mkdir -p "$root/bench-results"
out="$root/bench-results/media-$(date +%Y%m%d-%H%M%S)-$(git -C "$root" rev-parse --short HEAD 2>/dev/null || echo unknown).txt"
{
  echo "# $(date -Iseconds) $(git -C "$root" rev-parse --short HEAD 2>/dev/null) $(git -C "$root" status --porcelain 2>/dev/null | grep -q . && echo '(変更あり)')"
  echo "# $(uname -srm), CPU: $(grep -m1 'model name' /proc/cpuinfo 2>/dev/null | cut -d: -f2- | sed 's/^ //') x $(nproc 2>/dev/null)"
  echo "# FFmpeg: $VIDEO_BUILDER_FFMPEG, GPU: ${VIDEO_BUILDER_GPU:-自動}"
} > "$out"

export VB_MEDIA_BENCH=1 VB_MEDIA_BENCH_OUT="$out" VB_REQUIRE_FFMPEG=1
dotnet test "$root/tests/VideoBuilder.Tests" -c Release --filter "$filter" --logger "console;verbosity=detailed" 2>&1 \
  | grep -E '^ *(BENCH|成功!|失敗!|  失敗)|error' || true
echo "結果: $out"
