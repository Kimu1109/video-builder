#!/usr/bin/env bash
# Flathub のリポジトリ (flathub/io.github.kimu1109.video_builder.VideoBuilder) に置くマニフェストを作る。
#
#   packaging/flatpak/flathub-manifest.sh <タグ (v0.2.0)> [出力先 (既定: artifacts/flathub)]
#
# このリポジトリのマニフェスト (io.github.kimu1109.video_builder.VideoBuilder.yml) との違いは 2 つだけ:
# - 本体のソースを、このリポジトリのフォルダから、タグの git (tag と commit) にする
# - 版 (VB_VERSION) をタグのものにする
# 出力先には、マニフェストと nuget-sources.json を置く。これを Flathub のリポジトリに写して PR にする。
# タグは GitHub に push してあること (Flathub はそこから取る)。
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
tag="${1:?タグを指定してください (v0.2.0 など)}"
out="${2:-$root/artifacts/flathub}"
version="${tag#v}"
url="https://github.com/Kimu1109/video-builder.git"

commit="$(git -C "$root" ls-remote "$url" "refs/tags/$tag^{}" | cut -f1)"
[ -n "$commit" ] || commit="$(git -C "$root" ls-remote "$url" "refs/tags/$tag" | cut -f1)"
if [ -z "$commit" ]; then echo "GitHub に $tag のタグがありません" >&2; exit 1; fi
VB_VERSION="$version" "$root/packaging/version.sh" >/dev/null   # SemVer の形か確かめる

mkdir -p "$out"
python3 -I - "$here/io.github.kimu1109.video_builder.VideoBuilder.yml" "$out/io.github.kimu1109.video_builder.VideoBuilder.yml" "$url" "$tag" "$commit" "$version" <<'EOF'
import re, sys
src, dst, url, tag, commit, version = sys.argv[1:]
s = open(src, encoding="utf-8").read()
begin, end = "      # -- source:begin --\n", "      # -- source:end --\n"
i, j = s.index(begin), s.index(end) + len(end)
s = s[:i] + f"""      - type: git
        url: {url}
        tag: {tag}
        commit: {commit}
        x-checker-data:
          type: git
          tag-pattern: ^v([\\d.]+)$
""" + s[j:]
s, n = re.subn(r"^(        VB_VERSION:) \S+", rf"\g<1> {version}", s, flags=re.M)
assert n == 1, "VB_VERSION が見つかりません"
open(dst, "w", encoding="utf-8").write(s)
EOF
cp "$here/nuget-sources.json" "$out/"
echo "$out/io.github.kimu1109.video_builder.VideoBuilder.yml ($tag = $commit)"
