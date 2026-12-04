#!/usr/bin/env bash
# video-builder で使う FFmpeg (共有ライブラリ) を、ffmpeg.org のソースから作る。Linux・macOS・Windows (MSYS2) で動く。
#
#   packaging/ffmpeg/build.sh --prefix <インストール先> [--bundle <同梱先>]
#
# --prefix  : make install する場所 (CI・開発用。Linux・macOS は <prefix>/lib、Windows は <prefix>/bin を VIDEO_BUILDER_FFMPEG に指定する)
# --bundle  : 配布物に入れるライブラリを <同梱先> に集める (発行したアプリの ffmpeg フォルダにする)。
#             FFmpeg のライブラリと、それが使うコーデックのライブラリ (x264・x265 など) を写し、同じフォルダから互いを見つけられるようにする。
#             ffmpeg・ffprobe コマンドも写す (アプリの「動画の変換」ツールが使う。同じフォルダのライブラリを読む)。
#               Linux  : RPATH を $ORIGIN にする (patchelf が要る)
#               macOS  : 参照先を @loader_path にして、署名し直す (ad-hoc。install_name_tool・codesign は Xcode のコマンドラインツール)
#               Windows: 必要な DLL を写すだけ (読み込むときに FFmpegLoader が SetDllDirectory でこのフォルダを足す)
#             ライセンスの文書は <同梱先>/licenses に入れる。
#
# ライセンス: --enable-gpl --enable-version3 で作るので、出来上がる FFmpeg は GPL-3.0-or-later になる
# (libx264・libx265 が GPL のため)。video-builder 本体は LGPL-3.0-or-later で、配布物全体は GPL-3.0 の条件で配る。
# THIRD_PARTY_NOTICES.md と設計書 22.33・22.34 を参照。
#
# 必要なもの:
#   Ubuntu 22.04 では dav1d が古い (0.9.2。FFmpeg 9 は 1.0.0 以上) ので、先に packaging/dav1d/build.sh --prefix /usr/local で作る
#   Ubuntu 22.04 / 24.04 : build-essential nasm pkg-config libx264-dev libx265-dev libvpx-dev libdav1d-dev libopus-dev libmp3lame-dev libffmpeg-nvenc-dev
#                  libva-dev libdrm-dev (VAAPI。libva は同梱せず、利用者の環境のものを使う。GPU のドライバと組で動くため)
#                  (--bundle のときは patchelf も)
#   macOS        : Xcode のコマンドラインツール、Homebrew の nasm pkgconf x264 x265 libvpx dav1d opus lame
#   Windows      : MSYS2 の UCRT64 環境で、mingw-w64-ucrt-x86_64-{toolchain,nasm,pkgconf,x264,x265,libvpx,dav1d,opus,lame,ffnvcodec-headers,amf-headers}
#                  と make diffutils curl xz。UCRT64 のシェルから実行する
#   Windows ARM64: MSYS2 の CLANGARM64 環境で、mingw-w64-clang-aarch64-{toolchain,pkgconf,cmake,ninja,x264,libvpx,dav1d,opus,lame}
#                  と make diffutils curl xz。CLANGARM64 のシェルから、ARM64 の Windows の上で実行する
#                  (NVENC・AMF・nasm は要らない。GPU は D3D11VA・D3D12VA・Media Foundation で使う)
#                  x265 は MSYS2 のものを使わず、ここでソースから作る (下の X265_VERSION。cmake・ninja はそのため)
# NVENC (NVIDIA) のヘッダ (ffnvcodec) と AMF のヘッダは、あれば configure が見つけて有効にする (macOS にはない)。
set -euo pipefail

FFMPEG_VERSION="9.0.2"
FFMPEG_SHA256="8c3850283eb25fa026482078a04051e0be17347b09ef81a0849bec15a96e002e"

# Windows ARM64 だけ、x265 をソースから作る。MSYS2 の x265 は x86_64 以外では ENABLE_ASSEMBLY=OFF で作られていて
# (mingw-w64-x265 の PKGBUILD)、NEON を使わない C の実装だけになり、H.265 の書き出しがとても遅い。
# x265 4.x は Windows の ARM64 でも NEON・SVE などの機能を実行時に調べて (IsProcessorFeaturePresent) 使う。
# MSYS2 と同じく 8・10・12 ビットを 1 つの DLL にまとめる (10 ビットの書き出しに使う)
X265_VERSION="4.3"
X265_SHA256="83c53e4c8bbb8f1e33ed59e10a7d621d1d7801ca853910c3eb41f038b8ffb121"

# 配布物 (GPL) に入れて有効にするコーデック。ここを変えたら THIRD_PARTY_NOTICES.md と Flatpak のマニフェストも直す
CONFIGURE_FLAGS=(
  --enable-shared --disable-static --disable-doc --disable-debug
  --enable-gpl --enable-version3
  --enable-libx264 --enable-libx265
  --enable-libvpx --enable-libdav1d --enable-libopus
  --enable-libmp3lame
)

# macOS だけに足す設定: Homebrew の X11 のライブラリ (libxcb など) を見つけて画面取り込みを有効にしてしまい、
# 同梱するものが増えるので切る (アプリは使わない)
MACOS_FLAGS=(--disable-libxcb --disable-xlib --disable-sdl2)

# Windows だけに足す設定: GPU でのデコード (D3D11VA・DXVA2) と、Media Foundation のエンコーダ (h264_mf など) を必ず入れる。
# Windows on ARM (Snapdragon) では NVENC・Quick Sync・AMF がないので、GPU のエンコーダは Media Foundation からしか使えない。
# D3D12VA (D3D11VA が使えない形式・ドライバのときのデコード) も明示する (以前は自動検出に任せていて、ヘッダが古いと黙って無効になった)。
# 画面の取り込み (gfxcapture。Windows.Graphics.Capture を使う C++ のフィルタ) はアプリが使わないうえ、
# CLANGARM64 の libc++ では作れない (<chrono> の中で ratio などが見つからない) ので切る
WINDOWS_FLAGS=(--enable-d3d11va --enable-d3d12va --enable-dxva2 --enable-mediafoundation --disable-filter=gfxcapture)

# x64 の Windows だけに足す設定: NVIDIA (NVDEC・NVENC)・AMD (AMF)・Intel (Quick Sync。oneVPL = libvpl) の GPU のデコード・エンコード。
# どれも自動検出に任せると、ヘッダやライブラリが足りないときに黙って無効になる (Quick Sync は自動検出の対象でもなく、
# 以前は入っていなかったので、Intel の GPU では Media Foundation しか使えなかった)。足りなければ configure を失敗させる。
# ARM64 の Windows にはどれもない
WINDOWS_X64_FLAGS=(--enable-ffnvcodec --enable-nvdec --enable-nvenc --enable-amf --enable-libvpl)

# Linux だけに足す設定: GPU でのデコード・エンコード (VAAPI・NVDEC・NVENC・V4L2 M2M) と、VAAPI のフレームを DRM (DMA-BUF) として
# 取り出すための libdrm。どれも configure の自動検出に任せると、開発用パッケージ (libva-dev・libdrm-dev・libffmpeg-nvenc-dev など) が
# 足りないときに黙って無効になるので、明示して、足りなければ configure を失敗させる。Flatpak のマニフェストにも同じものを入れる
LINUX_FLAGS=(--enable-vaapi --enable-libdrm --enable-v4l2-m2m --enable-ffnvcodec --enable-nvdec --enable-nvenc)

# Linux の --bundle で写すライブラリ (ファイル名の先頭)。libc や GPU のドライバ (libva・libdrm) などは利用者の環境のものを使う
BUNDLE_PATTERN='^(libavcodec|libavformat|libavutil|libavfilter|libavdevice|libswscale|libswresample|libx264|libx265|libvpx|libdav1d|libopus|libmp3lame|libnuma)\.so'

# --bundle で一緒に写すコマンド (ffplay は写さない)
PROGRAMS="ffmpeg ffprobe"

prefix="" bundle=""
while [ $# -gt 0 ]; do
  case "$1" in
    --prefix) prefix="$2"; shift 2 ;;
    --bundle) bundle="$2"; shift 2 ;;
    --print-version) echo "$FFMPEG_VERSION"; exit 0 ;;
    --print-source) echo "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz $FFMPEG_SHA256"; exit 0 ;;
    --print-configure) echo "${CONFIGURE_FLAGS[*]}"; exit 0 ;;
    --print-windows-configure) echo "${WINDOWS_FLAGS[*]}"; exit 0 ;;
    --print-windows-x64-configure) echo "${WINDOWS_X64_FLAGS[*]}"; exit 0 ;;
    --print-linux-configure) echo "${LINUX_FLAGS[*]}"; exit 0 ;;
    *) echo "不明な引数: $1" >&2; exit 1 ;;
  esac
done
[ -n "$prefix" ] || { echo "--prefix を指定してください" >&2; exit 1; }
prefix="$(mkdir -p "$prefix" && cd "$prefix" && pwd)"

case "$(uname -s)" in
  Linux*) os=linux ;;
  Darwin*) os=macos ;;
  MINGW*|MSYS*|UCRT*|CLANG*) os=windows ;;   # CLANGARM64 (ARM64 の Windows) もここ
  *) echo "対応していない OS: $(uname -s)" >&2; exit 1 ;;
esac

cpus() { nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4; }
# check_sha256 <ファイル> [<sha256>] (省くと FFmpeg のもの)
check_sha256() {
  local want="${2:-$FFMPEG_SHA256}"
  if command -v sha256sum >/dev/null; then echo "$want  $1" | sha256sum -c -
  else echo "$want  $1" | shasum -a 256 -c -; fi
}

# 作る CPU (x86_64 か aarch64)。ARM64 の Windows の MSYS2 はシェルが x64 のエミュレーションで動き、uname -m が x86_64 を返すので MSYSTEM_CARCH を先に見る
carch="${MSYSTEM_CARCH:-$(uname -m)}"
[ "$carch" = arm64 ] && carch=aarch64   # macOS

# x265 を <prefix> に作って入れる (Windows ARM64 だけ。上の X265_VERSION の説明)。
# 10・12 ビットを静的ライブラリで作り、8 ビットの DLL (libx265-<番号>.dll) に一緒に入れる (MSYS2 の PKGBUILD と同じ作り方)。
# FFmpeg の configure がこれを見つけるよう、<prefix>/lib/pkgconfig を PKG_CONFIG_PATH の先頭に足す
build_x265() {
  local src="$work/x265_$X265_VERSION" tarball="$work/x265_$X265_VERSION.tar.gz" pfx d
  if [ ! -f "$tarball" ]; then
    curl -sSfL --retry 3 -o "$tarball" "https://github.com/Multicorewareinc/x265/releases/download/$X265_VERSION/x265_$X265_VERSION.tar.gz"
  fi
  check_sha256 "$tarball" "$X265_SHA256"
  rm -rf "$src" "$work"/x265-build-*
  tar -C "$work" -xzf "$tarball"
  # MSYS2 の cmake (Windows のプログラム) には Windows の形のパスで渡す
  pfx="$prefix"; command -v cygpath >/dev/null && pfx="$(cygpath -m "$prefix")"
  x265_cmake() {
    local dir="$1"; shift
    cmake -S "$src/source" -B "$dir" -G Ninja -Wno-dev -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$pfx" \
      -DENABLE_CLI=OFF -DENABLE_ASSEMBLY=ON "$@"
    cmake --build "$dir"
  }
  x265_cmake "$work/x265-build-12" -DHIGH_BIT_DEPTH=ON -DMAIN12=ON -DEXPORT_C_API=OFF -DENABLE_SHARED=OFF
  x265_cmake "$work/x265-build-10" -DHIGH_BIT_DEPTH=ON -DEXPORT_C_API=OFF -DENABLE_SHARED=OFF
  d="$work/x265-build-8"
  mkdir -p "$d"
  cp "$work/x265-build-10/libx265.a" "$d/libx265_main10.a"
  cp "$work/x265-build-12/libx265.a" "$d/libx265_main12.a"
  x265_cmake "$d" -DENABLE_SHARED=ON -DCMAKE_DLL_NAME_WITH_SOVERSION=ON \
    -DEXTRA_LIB='x265_main10.a;x265_main12.a' -DEXTRA_LINK_FLAGS='-L .' -DLINKED_10BIT=ON -DLINKED_12BIT=ON
  cmake --install "$d"
  # 静的ライブラリ (8 ビットだけのもの) は入れない: FFmpeg が 10・12 ビットのない方とつながらないように
  rm -f "$prefix/lib/libx265.a"
  mkdir -p "$licenses"
  cp "$src/COPYING" "$licenses/x265-COPYING"
}

work="${FFMPEG_WORK_DIR:-$(mktemp -d)}"
mkdir -p "$work"
tarball="$work/ffmpeg-$FFMPEG_VERSION.tar.xz"
licenses="$prefix/share/licenses/ffmpeg"

# 作り終えた印は CONFIGURATION.txt (ライブラリのファイル名は OS ごとに違うため)
if [ ! -f "$licenses/CONFIGURATION.txt" ]; then
  if [ ! -f "$tarball" ]; then
    curl -sSfL --retry 3 -o "$tarball" "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"
  fi
  check_sha256 "$tarball"
  rm -rf "$work/ffmpeg-$FFMPEG_VERSION"
  tar -C "$work" -xJf "$tarball"
  if [ "$os" = windows ] && [ "$carch" = aarch64 ]; then
    build_x265
    export PKG_CONFIG_PATH="$prefix/lib/pkgconfig${PKG_CONFIG_PATH:+:$PKG_CONFIG_PATH}"
  fi
  extra=()
  [ "$os" = macos ] && extra=("${MACOS_FLAGS[@]}")
  # Homebrew の LAME は pkg-config の設定 (.pc) を入れないので、configure がヘッダとライブラリを探せるよう、場所を教える
  if [ "$os" = macos ] && lame_prefix="$(brew --prefix lame 2>/dev/null)" && [ -d "$lame_prefix/include" ]; then
    extra+=(--extra-cflags="-I$lame_prefix/include" --extra-ldflags="-L$lame_prefix/lib")
  fi
  [ "$os" = windows ] && extra=("${WINDOWS_FLAGS[@]}")
  [ "$os" = windows ] && [ "$carch" = x86_64 ] && extra+=("${WINDOWS_X64_FLAGS[@]}")
  [ "$os" = linux ] && extra=("${LINUX_FLAGS[@]}")
  # MSYS2 の CLANG64・CLANGARM64: コンパイラは clang。何も指定しないと configure は gcc を探し、
  # Windows の PATH にある別の gcc (ランナーの x64 の MinGW など) を使ってしまう。
  # また ARM64 の Windows の MSYS2 はシェル自体が x64 のエミュレーションで動き、uname -m が x86_64 を返すので、CPU も指定する
  if [ "$os" = windows ] && [[ "${MSYSTEM:-}" == CLANG* ]]; then
    extra+=(--cc=clang --cxx=clang++ --target-os=mingw32 --arch="${MSYSTEM_CARCH:-$(uname -m)}")
  fi
  (
    cd "$work/ffmpeg-$FFMPEG_VERSION"
    if ! ./configure --prefix="$prefix" "${CONFIGURE_FLAGS[@]}" ${extra[@]+"${extra[@]}"}; then
      # 何が見つからなかったのか分かるよう、configure の記録の最後を出す
      tail -n 60 ffbuild/config.log >&2 || true
      exit 1
    fi
    # FFmpeg 自身の SIMD (aarch64 は NEON、x86_64 は nasm のアセンブリ) が入ること。
    # configure はアセンブラで作れないと、警告だけ出して黙って切るので、ここで止める
    case "$carch" in
      aarch64) simd=HAVE_NEON ;;
      x86_64)  simd=HAVE_X86ASM ;;
      *)       simd="" ;;
    esac
    if [ -n "$simd" ] && ! grep -q "^#define $simd 1" config.h; then
      echo "FFmpeg の SIMD ($simd) が有効になっていません" >&2
      exit 1
    fi
    make -j"$(cpus)"
    make install
  )
  # 配布するときにソースと一緒に置けるよう、ライセンスの文書と configure の設定を残す
  mkdir -p "$licenses"
  cp "$work/ffmpeg-$FFMPEG_VERSION/COPYING.GPLv3" "$work/ffmpeg-$FFMPEG_VERSION/LICENSE.md" "$licenses/"
  {
    echo "ffmpeg $FFMPEG_VERSION ($os ${MSYSTEM_CARCH:-$(uname -m)}): ${CONFIGURE_FLAGS[*]}${extra[@]+ ${extra[*]}}"
    echo "source: https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz (sha256 $FFMPEG_SHA256)"
    if [ "$os" = windows ] && [ "$carch" = aarch64 ]; then
      echo "x265 $X265_VERSION (ENABLE_ASSEMBLY=ON, 8/10/12 bit): https://github.com/Multicorewareinc/x265/releases/download/$X265_VERSION/x265_$X265_VERSION.tar.gz (sha256 $X265_SHA256)"
    fi
  } > "$licenses/CONFIGURATION.txt"
else
  echo "FFmpeg はすでに $prefix にあります (作り直すときは消してから実行)"
fi

[ -n "$bundle" ] || exit 0
mkdir -p "$bundle/licenses"
bundle="$(cd "$bundle" && pwd)"

bundle_linux() {
  command -v patchelf >/dev/null || { echo "--bundle には patchelf が要ります" >&2; exit 1; }
  # FFmpeg のライブラリと、それが使うコーデックのライブラリ (ldd で見つかるもの) を写す
  # 読み込むのは soname の名前 (libavcodec.so.63 など) だけなので、それだけを写す (libavcodec.so.63.1.102 は写さない)
  local libs deps f name system=()
  libs=$(ls "$prefix"/lib/lib*.so.* 2>/dev/null | grep -E '\.so\.[0-9]+$')
  deps=$(for l in $libs; do ldd "$l" | awk '$3 ~ /^\// {print $3}'; done | sort -u)
  for f in $libs $deps; do
    name="$(basename "$f")"
    if [[ "$name" =~ $BUNDLE_PATTERN ]]; then
      cp -L "$f" "$bundle/$name"
      chmod 644 "$bundle/$name"
      patchelf --set-rpath '$ORIGIN' "$bundle/$name"
      [[ "$f" == "$prefix"/* ]] || system+=("$f")
    fi
  done
  # ffmpeg・ffprobe コマンド (「動画の変換」ツールが使う)。同梱したライブラリを $ORIGIN から読む
  for name in $PROGRAMS; do
    cp -L "$prefix/bin/$name" "$bundle/$name"
    chmod 755 "$bundle/$name"
    patchelf --set-rpath '$ORIGIN' "$bundle/$name"
  done
  # 同梱した x264・x265 などが、ディストリのどのソースパッケージから来たかを残す (GPL のソースを配るため。packaging/release/sources.sh)
  if command -v dpkg-query >/dev/null; then
    local out="$bundle/licenses/system-packages.txt" pkg real
    : > "$out"
    for f in ${system[@]+"${system[@]}"}; do
      real="$(readlink -f "$f")"
      # usrmerge の環境では /lib と /usr/lib のどちらで登録されているか分からないので両方を試す
      pkg="$(dpkg-query -S "$real" 2>/dev/null || dpkg-query -S "/usr${real#/usr}" 2>/dev/null || dpkg-query -S "${real#/usr}" 2>/dev/null || true)"
      pkg="${pkg%%:*}"
      if [ -z "$pkg" ]; then
        # ディストリのパッケージでないもの (22.04 のランナーで /usr/local に作った dav1d など)。ソースは sources.sh が別に入れる
        [[ "$real" == /usr/local/* ]] || { echo "$(basename "$f") のパッケージが分かりません" >&2; exit 1; }
        echo "unpackaged - $(basename "$f")" >> "$out"
        continue
      fi
      dpkg-query -W -f='${source:Package} ${source:Version} '"$(basename "$f")"'\n' "$pkg" >> "$out"
    done
    sort -u -o "$out" "$out"
  fi
}

# macOS: OS に入っているもの (/usr/lib・/System) 以外の参照先を、たどって全部集める
mac_deps() { otool -L "$1" | tail -n +2 | awk '{print $1}' | grep -vE '^(/usr/lib/|/System/)' || true; }
mac_resolve() {
  # @rpath/… や @loader_path/… は、prefix と Homebrew の lib から探す
  local ref="$1" from="$2" name d
  case "$ref" in
    @rpath/*|@loader_path/*|@executable_path/*)
      name="${ref##*/}"
      for d in "$(dirname "$from")" "$prefix/lib" "$(brew --prefix 2>/dev/null)/lib"; do
        [ -e "$d/$name" ] && { echo "$d/$name"; return; }
      done
      echo "見つからない参照: $ref ($from)" >&2; exit 1 ;;
    *) echo "$ref" ;;
  esac
}
bundle_macos() {
  local queue=() seen=" " f ref path name
  # libavcodec.63.dylib のような名前 (AutoGen が読む名前) のものだけを起点にする
  for f in "$prefix"/lib/lib*.dylib; do
    [[ "$(basename "$f")" =~ ^lib[a-z0-9_]+\.[0-9]+\.dylib$ ]] && queue+=("$f")
  done
  # ffmpeg・ffprobe コマンドも (「動画の変換」ツールが使う)
  for name in $PROGRAMS; do queue+=("$prefix/bin/$name"); done
  while [ ${#queue[@]} -gt 0 ]; do
    f="${queue[0]}"; queue=("${queue[@]:1}")
    name="$(basename "$f")"
    case "$seen" in *" $name "*) continue ;; esac
    seen="$seen$name "
    cp -L "$f" "$bundle/$name"
    if [[ "$name" == *.dylib ]]; then chmod 644 "$bundle/$name"; else chmod 755 "$bundle/$name"; fi
    for ref in $(mac_deps "$f"); do
      path="$(mac_resolve "$ref" "$f")"
      queue+=("$path")
    done
  done
  # 参照先を @loader_path (同じフォルダ) に書き換え、書き換えで壊れた署名を付け直す
  for f in "$bundle"/*.dylib $(for name in $PROGRAMS; do echo "$bundle/$name"; done); do
    [[ "$f" == *.dylib ]] && install_name_tool -id "@loader_path/$(basename "$f")" "$f"
    for ref in $(mac_deps "$f"); do
      [ "$ref" = "@loader_path/$(basename "$ref")" ] && continue
      install_name_tool -change "$ref" "@loader_path/$(basename "$ref")" "$f"
    done
    codesign --force --sign - "$f"
  done
}

bundle_windows() {
  # FFmpeg の DLL (avcodec-63.dll など) と、MSYS2 から来る DLL (x264・x265・コンパイラの実行時ライブラリなど) を写す。
  # 参照先は objdump で DLL の import を読んでたどる (ldd は DLL を実際に読み込むので、
  # ARM64 の Windows で x64 のエミュレーションで動く MSYS2 からは ARM64 の DLL を調べられない)。
  # prefix と MSYS2 (MINGW_PREFIX) の bin にないもの (Windows に入っている DLL) は写さない
  local objdump queue=() seen=" " f name dep imports
  # llvm-objdump はどの CPU の DLL も読めるので先に使う (CLANGARM64 にある。UCRT64 は binutils の objdump)
  objdump="$(command -v llvm-objdump || command -v objdump)" || { echo "--bundle には objdump が要ります" >&2; exit 1; }
  for f in "$prefix"/bin/*.dll; do queue+=("$f"); done
  # ffmpeg.exe・ffprobe.exe (「動画の変換」ツールが使う)。DLL は exe と同じフォルダから読まれる
  for name in $PROGRAMS; do queue+=("$prefix/bin/$name.exe"); done
  while [ ${#queue[@]} -gt 0 ]; do
    f="${queue[0]}"; queue=("${queue[@]:1}")
    name="$(basename "$f")"
    case "$seen" in *" ${name,,} "*) continue ;; esac
    seen="$seen${name,,} "
    cp "$f" "$bundle/"
    # 読めなければ止める (参照先を写し漏らした配布物を作らない)
    imports="$("$objdump" -p "$f")" || { echo "$f の参照先を読めません" >&2; exit 1; }
    for dep in $(printf '%s\n' "$imports" | awk '/DLL Name:/ {print $3}' | tr -d '\r'); do
      for d in "$prefix/bin" "${MINGW_PREFIX:-/nonexistent}/bin"; do
        if [ -e "$d/$dep" ]; then queue+=("$d/$dep"); break; fi
      done
    done
  done
}

"bundle_$os"
cp "$licenses/"* "$bundle/licenses/"
echo "同梱するライブラリ: $bundle"
ls "$bundle"
