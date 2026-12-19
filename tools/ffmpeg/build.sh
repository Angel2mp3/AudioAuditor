#!/bin/bash
set -euo pipefail
rid="$1"
case "$rid" in
 win-x64) host=x86_64-w64-mingw32; system=mingw32; arch=x86_64; extra='-static'; suffix=.exe ;;
 linux-arm64) host=aarch64-linux-gnu; system=linux; arch=aarch64; extra=''; suffix='' ;;
 linux-x64) host=x86_64-linux-gnu; system=linux; arch=x86_64; extra=''; suffix='' ;;
 *) exit 2 ;;
esac
work="/build/$rid"
mkdir -p "$work" "/out/$rid"
cd "$work"
prefix="$work/prefix"
export CC="$host-gcc" CXX="$host-g++" AR="$host-ar" RANLIB="$host-ranlib" STRIP="$host-strip"
export PKG_CONFIG_LIBDIR="$prefix/lib/pkgconfig"
export PKG_CONFIG_PATH="$prefix/lib/pkgconfig"
export CFLAGS='-O2' LDFLAGS="$extra"
if [ "$rid" = win-x64 ]; then export CFLAGS='-O2 -D_FORTIFY_SOURCE=0'; fi
build_library() {
 cd "$work/$1"
 ./configure --host="$host" --prefix="$prefix" --disable-shared --enable-static "${@:2}"
 make -j4
 make install
}
if [ ! -f "$prefix/lib/libmp3lame.a" ]; then
for archive in /sources/libogg-* /sources/libvorbis-* /sources/opus-* /sources/lame-*; do
 tar xf "$archive"
done
build_library libogg-1.3.6
build_library libvorbis-1.3.7 --disable-examples
build_library opus-1.6.1 --disable-extra-programs --disable-doc
build_library lame-3.100 --disable-frontend --disable-decoder --disable-analyzer-hooks
fi
if [ "$rid" = win-x64 ] && grep -q 'CFLAGS=.*-D_FORTIFY_SOURCE=2' "$work/opus-1.6.1/config.log"; then
 cd "$work/opus-1.6.1"
 make clean
 build_library opus-1.6.1 --disable-extra-programs --disable-doc
fi
cd "$work"
if [ ! -d ffmpeg-9.0.2 ]; then tar xf /sources/ffmpeg-9.0.2.tar.xz; fi
cd ffmpeg-9.0.2
./configure --prefix="$prefix" --target-os="$system" --arch="$arch" --enable-cross-compile --cross-prefix="$host-" \
 --disable-gpl --disable-nonfree --disable-version3 --disable-autodetect --disable-shared --enable-static \
 --disable-debug --disable-doc --disable-network --disable-avdevice --disable-ffplay \
 --enable-libmp3lame --enable-libopus --enable-libvorbis --pkg-config=pkg-config --pkg-config-flags=--static \
 --extra-cflags="-I$prefix/include" --extra-ldflags="-L$prefix/lib $extra"
make -j4
cp "ffmpeg$suffix" "ffprobe$suffix" "/out/$rid/"
"$STRIP" "/out/$rid/ffmpeg$suffix" "/out/$rid/ffprobe$suffix"
mkdir -p "/out/$rid/licenses"
cp COPYING.LGPLv2.1 "/out/$rid/licenses/FFmpeg-LGPL-2.1.txt"
cp "$work/lame-3.100/COPYING" "/out/$rid/licenses/LAME-LICENSE.txt"
cp "$work/libogg-1.3.6/COPYING" "/out/$rid/licenses/libogg-LICENSE.txt"
cp "$work/libvorbis-1.3.7/COPYING" "/out/$rid/licenses/libvorbis-LICENSE.txt"
cp "$work/opus-1.6.1/COPYING" "/out/$rid/licenses/Opus-LICENSE.txt"
cp ffbuild/config.mak "/out/$rid/build-configuration.txt"
dpkg-query -W > "/out/$rid/toolchain-packages.txt"
printf '%s\n' "Built from official FFmpeg 9.0.2 release source; LGPL 2.1 or later." \
 'FFmpeg source: https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz' \
 'FFmpeg release signature verified against FCF986EA15E6E293A5644F10B4322F04D67658D8.' \
 'Matching sources and build instructions are in the sources/ directory.' > "/out/$rid/NOTICE.txt"
