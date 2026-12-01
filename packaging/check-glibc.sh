#!/usr/bin/env bash
# 発行したフォルダの中の ELF (実行ファイル・.so) が、決めた版より新しい glibc・libstdc++ を求めていないかを確かめる。
# docs/RELEASE_LINUX.md の 4.1。対応する最も古いディストリ (Ubuntu 22.04: glibc 2.35・GLIBCXX 3.4.30) で起動できることを守る。
#
#   packaging/check-glibc.sh <フォルダ> [glibc の上限 (2.35)] [GLIBCXX の上限 (3.4.30)]
#
# 上限を超えるものがあれば、そのファイルと求めている版を出して失敗する。
set -euo pipefail

dir="${1:?フォルダを指定してください}"
max_glibc="${2:-2.35}"
max_glibcxx="${3:-3.4.30}"

# a が b 以下か (版の比べ方は sort -V)
le() { [ "$(printf '%s\n%s\n' "$1" "$2" | sort -V | tail -n1)" = "$2" ]; }

bad=0 count=0 top_glibc=0 top_glibcxx=0
while IFS= read -r -d '' f; do
  # ELF だけ (先頭が 0x7f 'E' 'L' 'F')
  [ "$(head -c4 "$f" | od -An -tx1 | tr -d ' \n')" = 7f454c46 ] || continue
  count=$((count + 1))
  # 求めている (未定義の *UND*) シンボルだけを見る (libstdc++ 自身などが定義している版は数えない)
  syms="$(objdump -T "$f" 2>/dev/null | grep -F '*UND*' || true)"
  g="$(grep -oE 'GLIBC_[0-9]+(\.[0-9]+)+' <<<"$syms" | sed 's/GLIBC_//' | sort -Vu | tail -n1 || true)"
  x="$(grep -oE 'GLIBCXX_[0-9]+(\.[0-9]+)+' <<<"$syms" | sed 's/GLIBCXX_//' | sort -Vu | tail -n1 || true)"
  if [ -n "$g" ]; then
    le "$g" "$top_glibc" || top_glibc="$g"
    if ! le "$g" "$max_glibc"; then echo "!! ${f#"$dir"/}: GLIBC_$g (上限 $max_glibc)" >&2; bad=1; fi
  fi
  if [ -n "$x" ]; then
    le "$x" "$top_glibcxx" || top_glibcxx="$x"
    if ! le "$x" "$max_glibcxx"; then echo "!! ${f#"$dir"/}: GLIBCXX_$x (上限 $max_glibcxx)" >&2; bad=1; fi
  fi
done < <(find "$dir" -type f -print0)

[ "$count" -gt 0 ] || { echo "ELF のファイルがありません: $dir" >&2; exit 1; }
[ "$top_glibcxx" = 0 ] && top_glibcxx="(なし)"
echo "ELF $count 個: 求める版の最大は GLIBC_$top_glibc・GLIBCXX_$top_glibcxx (上限 $max_glibc・$max_glibcxx)"
exit $bad
