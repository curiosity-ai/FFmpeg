#!/usr/bin/env bash
# A second reference: ffmpeg from THIS tree with the C libraries whose encoders are ported (OpenH264, kvazaar, libvpx, LAME).
# The versions are fixed, because the output of the port has to be that of exactly these.
# Output: dotnet/artifacts/reference-encoders/ffmpeg, sources in dotnet/artifacts/encoders-src
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
art="$here/../artifacts"; mkdir -p "$art/encoders-src/dl"; art="$(cd "$art" && pwd)"
src="$art/encoders-src"; inst="$src/inst"; out="$art/reference-encoders"
ubuntu=http://archive.ubuntu.com/ubuntu/pool; debian=http://deb.debian.org/debian/pool

fetch() { # name url sha256
    [ -d "$src/$1" ] && return
    curl -sfL -o "$src/dl/$1.tar" "$2"
    echo "$3  $src/dl/$1.tar" | sha256sum -c --quiet
    mkdir -p "$src/$1"; tar xf "$src/dl/$1.tar" -C "$src/$1" --strip-components=1
}
fetch openh264 "$ubuntu/universe/o/openh264/openh264_2.6.0+dfsg.orig.tar.xz" 52fc65775e03abe70f3f453c3c57fa7b31c71fe240de84da53d75f2ddc7dd519
fetch kvazaar "$ubuntu/universe/k/kvazaar/kvazaar_2.3.2.orig.tar.gz" b95d2e20f2b0d8d7ed320055740be2e7a730abe28b153b5a788cfca371cc38b2
fetch libvpx "$ubuntu/main/libv/libvpx/libvpx_1.15.0.orig.tar.xz" a6cfd199c5c567cfa4e6d991ec36690d9af801585b5db959c1494b5b15f821a5
fetch lame "$debian/main/l/lame/lame_3.100.orig.tar.gz" ddfe36cab873794038ae2c1210557ad34857a4b6bdc515785d1da9e175b1da1e

j=-j"${JOBS:-$(nproc)}"
[ -f "$inst/lib/libopenh264.a" ] || (cd "$src/openh264" && make $j PREFIX="$inst" libraries && make PREFIX="$inst" install-static) >"$src/openh264.log" 2>&1
[ -f "$inst/lib/libkvazaar.a" ] || (cd "$src/kvazaar" && ./configure --prefix="$inst" --disable-shared --enable-static && make $j && make install) >"$src/kvazaar.log" 2>&1
[ -f "$inst/lib/libvpx.a" ] || (mkdir -p "$src/libvpx-build" && cd "$src/libvpx-build" &&
    ../libvpx/configure --prefix="$inst" --as=nasm --enable-vp9-highbitdepth --disable-examples --disable-tools --disable-docs --disable-unit-tests &&
    make $j && make install) >"$src/libvpx.log" 2>&1
[ -f "$inst/lib/libmp3lame.a" ] || (cd "$src/lame" && ./configure --prefix="$inst" --disable-shared --disable-frontend --enable-nasm && make $j && make install) >"$src/lame.log" 2>&1

mkdir -p "$out"; cd "$out"
[ -f ffbuild/config.mak ] || PKG_CONFIG_PATH="$inst/lib/pkgconfig" "$root/configure" --disable-doc --disable-ffplay --disable-debug --disable-autodetect --enable-zlib --enable-gpl \
    --enable-libopenh264 --enable-libkvazaar --enable-libvpx --enable-libmp3lame --pkg-config-flags=--static --extra-cflags="-I$inst/include" --extra-ldflags="-L$inst/lib"
make $j ffmpeg ffprobe
./ffmpeg -version | head -1
