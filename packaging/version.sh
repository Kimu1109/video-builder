#!/usr/bin/env bash
# 配布物に入れる版 (SemVer。先頭の v は付けない) を出す。docs/RELEASE_LINUX.md の 3 章。
#
#   packaging/version.sh
#
# 決め方 (上から順に):
#   1. 環境変数 VB_VERSION
#   2. GitHub Actions でタグ (v0.2.0) から動いているときは、そのタグ
#   3. 今のコミットにちょうど付いているタグ (v*)
#   4. どれもなければ 0.0.0-dev (手元のビルド)
# SemVer の形 (0.2.0・0.2.0-beta.1) でなければ失敗する (タグの付け間違いを、ビルドの前に止める)。
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"

if [ -n "${VB_VERSION:-}" ]; then
  version="$VB_VERSION"
elif [ "${GITHUB_REF_TYPE:-}" = tag ] && [[ "${GITHUB_REF_NAME:-}" == v* ]]; then
  version="${GITHUB_REF_NAME#v}"
elif tag="$(git -C "$root" describe --tags --exact-match --match 'v[0-9]*' 2>/dev/null)"; then
  version="${tag#v}"
else
  version="0.0.0-dev"
fi

if ! [[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$ ]]; then
  echo "版が SemVer の形ではありません: $version (タグは v0.2.0・v0.2.0-beta.1 のように付ける)" >&2
  exit 1
fi
echo "$version"
