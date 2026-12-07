#!/usr/bin/env bash
# CI の各ジョブが作った配布物を集めて、GitHub Release に載せるものをそろえる。docs/RELEASE_LINUX.md の 4 章。
#
#   packaging/release/assemble.sh <Artifacts を展開したフォルダ> <出力先>
#
# 出力先に置くもの:
#   video-builder-<版>-linux-{x86_64,aarch64}.AppImage
#   video-builder-<版>-linux-{x64,arm64}.tar.gz
#   video-builder-<版>-linux-{x86_64,aarch64}.flatpak
#   video-builder-<版>-{win-x64,win-arm64,osx-arm64,osx-x64}.zip   VB_RELEASE_ZIPS=1 のときだけ (下の説明)
#   video-builder-<版>-source.tar.gz                    本体のソース (git archive)
#   video-builder-<版>-linux-third-party-sources.tar    Linux の配布物に同梱した GPL・LGPL のライブラリのソース (sources.sh)
#   SHA256SUMS                                         上のすべての SHA-256 (署名は sign.sh)
# どれか 1 つでも足りなければ失敗する (一部だけのリリースを作らない)。
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
in="${1:?Artifacts を展開したフォルダを指定してください}"
dist="${2:?出力先を指定してください}"
version="$("$root/packaging/version.sh")"

rm -rf "$dist"
mkdir -p "$dist"
dist="$(cd "$dist" && pwd)"

expected=()
for a in x86_64 aarch64; do expected+=("video-builder-$version-linux-$a.AppImage" "video-builder-$version-linux-$a.flatpak"); done
for r in linux-x64 linux-arm64; do expected+=("video-builder-$version-$r.tar.gz"); done
# Windows・macOS の zip は、同梱した MSYS2・Homebrew のライブラリのソースをまだ Release に入れられないので、
# 既定では載せない (GPL の条件を満たさないまま配らない。docs/RELEASE_LINUX.md の「段階 1〜3 で決めたこと」)。
# ソースを入れられるようになったら VB_RELEASE_ZIPS=1 にする (package.yml の release ジョブ)
if [ "${VB_RELEASE_ZIPS:-0}" = 1 ]; then
  for r in win-x64 win-arm64 osx-arm64 osx-x64; do expected+=("video-builder-$version-$r.zip"); done
fi

missing=0
for name in "${expected[@]}"; do
  mapfile -t found < <(find "$in" -type f -name "$name")
  case ${#found[@]} in
    1) cp "${found[0]}" "$dist/$name" ;;
    0) echo "!! ありません: $name" >&2; missing=1 ;;
    *) echo "!! 同じ名前のものが複数あります: $name (${found[*]})" >&2; missing=1 ;;
  esac
done
if [ "$missing" = 1 ]; then
  echo "見つかったもの:" >&2
  find "$in" -type f -printf '  %P\n' >&2
  exit 1
fi
chmod +x "$dist"/*.AppImage

# 本体のソース (タグのコミット)
git -C "$root" archive --format=tar.gz --prefix="video-builder-$version/" -o "$dist/video-builder-$version-source.tar.gz" HEAD

# 同梱したライブラリのソース
"$root/packaging/release/sources.sh" "$dist/video-builder-$version-linux-third-party-sources.tar" \
  "$dist/video-builder-$version-linux-x64.tar.gz" "$dist/video-builder-$version-linux-arm64.tar.gz"

( cd "$dist" && sha256sum -- * > "$dist/SHA256SUMS.tmp" && mv SHA256SUMS.tmp SHA256SUMS )
echo "== $dist"
ls -l "$dist"
