#!/usr/bin/env bash
# Two more copies of the second reference (build-reference-encoders.sh, needed first) that differ only in how LAME is compiled.
# LAME is floating point and its configure finds no optimisation flags for current compilers, so the library in
# artifacts/reference-encoders is a -O0 build with one SSE function:
#   plain  -O2 without the SSE functions: what the port is compared with, bit for bit
#   fast   -O3 -ffast-math, the flags LAME's configure intends: what the speed of the port is compared with
# Usage: build-reference-lame.sh [output directory]   Output: artifacts/reference-lame/{plain,fast}/ffmpeg
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
art="$(cd "$here/../artifacts" && pwd)"
out="${1:-$art/reference-lame}"; mkdir -p "$out"; out="$(cd "$out" && pwd)"
lame="$art/encoders-src/lame"; enc="$(cd "$art/reference-encoders" && pwd -P)"
[ -x "$enc/ffmpeg" ] || { echo "run build-reference-encoders.sh first" >&2; exit 1; }

build() { # name flags...
    local dir="$out/$1"; shift
    mkdir -p "$dir/obj"
    # config.h is found next to nothing else, so that the copy without SSE is the one that is used
    if [ "$(basename "$dir")" = plain ]; then grep -v HAVE_XMMINTRIN_H "$lame/config.h" >"$dir/config.h"; else cp "$lame/config.h" "$dir/config.h"; fi
    local f
    for f in "$lame"/libmp3lame/*.c "$lame"/libmp3lame/vector/*.c "$lame"/mpglib/*.c; do
        gcc -w -DHAVE_CONFIG_H "$@" -I"$dir" -I"$lame/include" -I"$lame/libmp3lame" -I"$lame/mpglib" -c "$f" -o "$dir/obj/$(basename "$f" .c).o"
    done
    rm -f "$dir/libmp3lame.a"; ar crs "$dir/libmp3lame.a" "$dir"/obj/*.o
    # the link command of the second reference, with this library in front
    local link; link="$(cd "$enc" && make -n V=1 -W fftools/ffmpeg.o ffmpeg_g 2>/dev/null | grep -- ' -o ffmpeg_g ')"
    link="${link/ -o ffmpeg_g / -o "$dir/ffmpeg" -L"$dir" }"
    (cd "$enc" && eval "${link/ -Llibavcodec / -L"$dir" -Llibavcodec }")
    "$dir/ffmpeg" -v error -f lavfi -i sine=d=0.1 -c:a libmp3lame -f null - && echo "$dir/ffmpeg"
}
build plain -O2 -fno-fast-math -ffp-contract=off
build fast -O3 -fomit-frame-pointer -ffast-math
