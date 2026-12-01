#!/usr/bin/env bash
# リリースの署名に使う鍵 (ECDSA P-256) を作る。docs/RELEASE_LINUX.md の 6 章。
#
#   packaging/release/new-signing-key.sh <秘密鍵を置くフォルダ (リポジトリの外)>
#
# - 秘密鍵は <フォルダ>/video-builder-release-key.pem に作る (自分だけが読める権限)。リポジトリには絶対に入れない。
# - 公開鍵は packaging/release/signing-key.pub.pem に書く。これはコミットする (sign.sh とアプリが署名を確かめるのに使う)。
# - 作ったあと、表示される gh のコマンドで、秘密鍵を GitHub の Environment「release」のシークレットに入れる。
# 秘密鍵をなくすと同じ鍵で署名できなくなる。パスワードマネージャーなど、別の場所にも控えておく。
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
dir="${1:?秘密鍵を置くフォルダ (リポジトリの外) を指定してください}"
dir="$(realpath -m "$dir")"
case "$dir/" in "$root"/*) echo "秘密鍵はリポジトリの外に置いてください: $dir" >&2; exit 1 ;; esac
mkdir -p "$dir"

key="$dir/video-builder-release-key.pem"
pub="$root/packaging/release/signing-key.pub.pem"
[ -e "$key" ] && { echo "$key はもうあります (上書きしません)" >&2; exit 1; }

( umask 077 && openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$key" )
openssl pkey -in "$key" -pubout -out "$pub"

echo "秘密鍵: $key"
echo "公開鍵: $pub (コミットする)"
echo
echo "GitHub に秘密鍵を入れる (Environment「release」がなければ、リポジトリの Settings → Environments で先に作る):"
echo "  gh secret set RELEASE_SIGNING_KEY --env release --repo Kimu1109/video-builder < \"$key\""
