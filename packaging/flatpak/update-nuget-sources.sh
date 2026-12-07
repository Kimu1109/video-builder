#!/usr/bin/env bash
# Flatpak (Flathub) のビルドで使う NuGet のパッケージの一覧 (nuget-sources.json) を作り直す。
#
#   packaging/flatpak/update-nuget-sources.sh
#
# Flathub のビルドはネットにつながらないので、マニフェストはこの一覧のパッケージを先に落としておき、
# dotnet publish はそれだけを使う (--source)。Directory.Packages.props などを変えたら作り直してコミットする
# (CI の flatpak ジョブが、作り直したものと違わないかを確かめる)。
#
# Flathub と同じ .NET SDK (org.freedesktop.Sdk.Extension.dotnet10) の中で restore する。
# 自己完結の発行に入る .NET の実行時のパッケージや crossgen2 の版は SDK の版で決まるので、手元の dotnet では作らない。
# 必要なもの: flatpak と、flathub の org.freedesktop.Sdk//26.08・org.freedesktop.Sdk.Extension.dotnet10//26.08
# (flatpak install --user flathub org.freedesktop.Sdk//26.08 org.freedesktop.Sdk.Extension.dotnet10//26.08)。
#
# flatpak-builder-tools の flatpak-dotnet-generator.py と同じことをする。違いは次の 2 つ:
# - x64・arm64 の両方の RID で、ReadyToRun (Composite) の発行と同じ設定で restore する
# - crossgen2 は「ビルドする PC の CPU」のものが要るが、restore はこの PC の CPU のものしか落とさない。
#   Flathub は aarch64 を arm64 の PC で作るので、見つかった crossgen2 のほかの CPU のものも足す
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
runtime_version=26.08
dotnet=dotnet10
out="$here/nuget-sources.json"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

restore() {
  # $1 プロジェクト、残りは dotnet restore に足す引数
  flatpak run --user \
    --env=DOTNET_CLI_TELEMETRY_OPTOUT=1 --env=DOTNET_NOLOGO=1 --env=DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    --env=NUGET_PACKAGES="$work/packages" --env=HOME="$work/home" \
    --command=sh --runtime="org.freedesktop.Sdk//$runtime_version" --share=network \
    --filesystem="$root" --filesystem="$work" \
    "org.freedesktop.Sdk.Extension.$dotnet//$runtime_version" \
    -c "PATH=\"\$PATH:/usr/lib/sdk/$dotnet/bin\" LD_LIBRARY_PATH=\"\$LD_LIBRARY_PATH:/usr/lib/sdk/$dotnet/lib\" exec dotnet restore \"\$@\"" \
    sh "$@"
}

mkdir -p "$work/packages" "$work/home"
for rid in linux-x64 linux-arm64; do
  # packaging/flatpak/io.github.kimu1109.video_builder.VideoBuilder.yml の dotnet publish と同じ設定にする
  restore "$root/src/VideoBuilder.App/VideoBuilder.App.csproj" -r "$rid" -p:SelfContained=true \
    -p:PublishReadyToRun=true -p:PublishReadyToRunComposite=true -p:NuGetAudit=false
done
restore "$root/plugins/VoicevoxPlugin/VoicevoxPlugin.csproj" -p:NuGetAudit=false

python3 -I - "$work/packages" "$out" <<'EOF'
import base64, hashlib, json, os, sys, urllib.request

packages, out = sys.argv[1], sys.argv[2]
URL = "https://api.nuget.org/v3-flatcontainer/{id}/{ver}/{id}.{ver}.nupkg"

found = {}
for pid in sorted(os.listdir(packages)):
    for ver in sorted(os.listdir(os.path.join(packages, pid))):
        sha = os.path.join(packages, pid, ver, f"{pid}.{ver}.nupkg.sha512")
        if os.path.exists(sha):
            with open(sha) as f:
                found[(pid, ver)] = base64.b64decode(f.read().strip()).hex()

# crossgen2 は、ビルドする PC の CPU のものが要る。x64・arm64 の両方をそろえる
for (pid, ver) in list(found):
    for arch in ("x64", "arm64"):
        prefix = "microsoft.netcore.app.crossgen2.linux-"
        if pid.startswith(prefix) and (prefix + arch, ver) not in found:
            other = prefix + arch
            with urllib.request.urlopen(URL.format(id=other, ver=ver)) as r:
                found[(other, ver)] = hashlib.sha512(r.read()).hexdigest()
            print(f"足した: {other} {ver}", file=sys.stderr)

sources = [
    {
        "type": "file",
        "url": URL.format(id=pid, ver=ver),
        "sha512": sha,
        "dest": "nuget-sources",
        "dest-filename": f"{pid}.{ver}.nupkg",
    }
    for (pid, ver), sha in sorted(found.items())
]
with open(out, "w") as f:
    json.dump(sources, f, indent=2)
    f.write("\n")
print(f"{out}: {len(sources)} 個のパッケージ", file=sys.stderr)
EOF
