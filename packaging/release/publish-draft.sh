#!/usr/bin/env bash
# GitHub Release を「下書き」で作り、出力先のものをすべて載せる。公開は人が確かめてから GitHub の画面で行う。
# docs/RELEASE_LINUX.md の 4 章。
#
#   GH_TOKEN=... packaging/release/publish-draft.sh <assemble.sh の出力先> <タグ (v0.2.0)>
#
# - 版に「-」が入る (v0.2.0-beta.1) ときはプレリリースにする。
# - 同じタグの下書きがすでにあれば (ジョブのやり直し)、ファイルを上書きして載せ直す。
# - 公開済みの Release は書き換えない (失敗する)。
set -euo pipefail

dist="${1:?出力先を指定してください}"
tag="${2:?タグを指定してください}"
version="${tag#v}"

flags=()
[[ "$version" == *-* ]] && flags+=(--prerelease)

if draft="$(gh release view "$tag" --json isDraft --jq .isDraft 2>/dev/null)"; then
  if [ "$draft" != true ]; then
    echo "$tag の Release はもう公開されています。書き換えません" >&2
    exit 1
  fi
  echo "$tag の下書きに載せ直します"
  gh release upload "$tag" "$dist"/* --clobber
else
  gh release create "$tag" "$dist"/* --draft --verify-tag --generate-notes \
    --title "video-builder $version" ${flags[@]+"${flags[@]}"}
fi
gh release view "$tag" --json url --jq .url
