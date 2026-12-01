# Windows 向けに OpenAL Soft (音声の再生) をソースから作り、配布物に入れる soft_oal.dll を用意する (設計書 22.80)。
#
#   pwsh packaging/openal/build-windows.ps1 -Arch x64|ARM64 -Out <同梱先>
#
# NuGet の Silk.NET.OpenAL.Soft.Native の soft_oal.dll は、Visual C++ の実行時ライブラリ (MSVCP140.dll・VCRUNTIME140.dll) を
# 使うので、それが入っていない Windows (入れたばかりの PC など) では読み込めず、音が出ない。
# ここでは MSVC で実行時ライブラリを中に入れて (/MT) 作り、ほかに何も要らない DLL にする。
# 要るもの: Visual Studio (C++ のビルドツール。ARM64 向けなら ARM64 のツールも)・CMake (GitHub の Windows のランナーにはある)。
# <同梱先> に soft_oal.dll と、ライセンスの文書 (licenses/openal-soft-COPYING) を置く。
param(
    [Parameter(Mandatory)] [ValidateSet('x64', 'ARM64')] [string] $Arch,
    [Parameter(Mandatory)] [string] $Out
)
$ErrorActionPreference = 'Stop'

# Flatpak のマニフェストと同じ版にする
$Version = '1.24.3'
$Sha256 = 'cb5e6197a1c0da0edcf2a81024953cc8fa8545c3b9474e48c852af709d587892'

$work = Join-Path ([IO.Path]::GetTempPath()) "openal-soft-$Version-$Arch"
New-Item -ItemType Directory -Force $work | Out-Null
$tarball = Join-Path $work "openal-soft-$Version.tar.bz2"
if (-not (Test-Path $tarball)) {
    Invoke-WebRequest "https://openal-soft.org/openal-releases/openal-soft-$Version.tar.bz2" -OutFile $tarball
}
$hash = (Get-FileHash $tarball -Algorithm SHA256).Hash.ToLowerInvariant()
if ($hash -ne $Sha256) { throw "openal-soft-$Version.tar.bz2 の sha256 が違います: $hash" }
$src = Join-Path $work "openal-soft-$Version"
if (Test-Path $src) { Remove-Item -Recurse -Force $src }
tar -xjf $tarball -C $work
if ($LASTEXITCODE -ne 0) { throw "展開できません" }

$build = Join-Path $work 'build'
if (Test-Path $build) { Remove-Item -Recurse -Force $build }
# /MT: 実行時ライブラリを DLL の中に入れる (CMAKE_MSVC_RUNTIME_LIBRARY は CMake 3.15 の書き方なので、古い書き方の CMakeLists でも効くようにする)。
# 使う出力は WASAPI (と、なければ DirectSound・WinMM)。小さな道具・例・インストールは作らない
cmake -S $src -B $build -A $Arch `
    -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded -DFORCE_STATIC_VCRT=ON `
    -DLIBTYPE=SHARED -DALSOFT_UTILS=OFF -DALSOFT_EXAMPLES=OFF -DALSOFT_TESTS=OFF -DALSOFT_INSTALL=OFF
if ($LASTEXITCODE -ne 0) { throw "cmake (configure) に失敗しました" }
cmake --build $build --config Release --parallel
if ($LASTEXITCODE -ne 0) { throw "cmake (build) に失敗しました" }

$dll = Get-ChildItem -Recurse $build -Filter 'OpenAL32.dll' | Where-Object { $_.FullName -match '[\\/]Release[\\/]' } | Select-Object -First 1
if (-not $dll) { throw "OpenAL32.dll が作られていません" }
New-Item -ItemType Directory -Force $Out, (Join-Path $Out 'licenses') | Out-Null
# Silk.NET.OpenAL は OpenAL Soft を soft_oal.dll の名前で探す
Copy-Item $dll.FullName (Join-Path $Out 'soft_oal.dll')
Copy-Item (Join-Path $src 'COPYING') (Join-Path $Out 'licenses/openal-soft-COPYING')
"openal-soft $Version ($Arch, MSVC /MT): https://openal-soft.org/openal-releases/openal-soft-$Version.tar.bz2 (sha256 $Sha256)" |
    Set-Content (Join-Path $Out 'licenses/openal-soft-SOURCE.txt')
Write-Host "soft_oal.dll: $Out"
