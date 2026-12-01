#!/usr/bin/env bash
# SHA256SUMS に署名して SHA256SUMS.sig を作る (ECDSA P-256・SHA-256。DER)。docs/RELEASE_LINUX.md の 6 章。
#
#   RELEASE_SIGNING_KEY="$(cat 秘密鍵.pem)" packaging/release/sign.sh <SHA256SUMS のあるフォルダ>
#
# 秘密鍵は環境変数 RELEASE_SIGNING_KEY (PEM) で渡す (CI では Environment「release」のシークレット)。ファイルには書かない。
# 署名したあと、リポジトリの公開鍵 (packaging/release/signing-key.pub.pem) で確かめる
# (シークレットと公開鍵の組が違っていれば、ここで止まる)。
# 鍵は packaging/release/new-signing-key.sh で作る。
#
# 利用者は次のように確かめられる:
#   openssl dgst -sha256 -verify signing-key.pub.pem -signature SHA256SUMS.sig SHA256SUMS
#   sha256sum -c --ignore-missing SHA256SUMS
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
dist="${1:?SHA256SUMS のあるフォルダを指定してください}"
pub="$root/packaging/release/signing-key.pub.pem"

[ -f "$dist/SHA256SUMS" ] || { echo "$dist/SHA256SUMS がありません" >&2; exit 1; }
[ -f "$pub" ] || { echo "公開鍵 $pub がありません (packaging/release/new-signing-key.sh で鍵を作る)" >&2; exit 1; }
[ -n "${RELEASE_SIGNING_KEY:-}" ] || { echo "環境変数 RELEASE_SIGNING_KEY (署名の秘密鍵) がありません" >&2; exit 1; }
openssl pkey -pubin -in "$pub" -noout -text | grep -q 'prime256v1' \
  || { echo "公開鍵が ECDSA P-256 (prime256v1) ではありません" >&2; exit 1; }

openssl dgst -sha256 -sign <(printf '%s\n' "$RELEASE_SIGNING_KEY") -out "$dist/SHA256SUMS.sig" "$dist/SHA256SUMS"
openssl dgst -sha256 -verify "$pub" -signature "$dist/SHA256SUMS.sig" "$dist/SHA256SUMS"
cp "$pub" "$dist/signing-key.pub.pem"
