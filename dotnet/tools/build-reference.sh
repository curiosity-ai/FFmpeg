#!/usr/bin/env bash
# Builds the reference (C + hand-written asm) ffmpeg/ffprobe from THIS source tree, out of tree.
# Output: dotnet/artifacts/reference/{ffmpeg,ffprobe}
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
out="${1:-$here/../artifacts/reference}"
mkdir -p "$out"; cd "$out"
[ -f ffbuild/config.mak ] || "$root/configure" --disable-doc --disable-ffplay --disable-debug --disable-autodetect --enable-zlib --enable-gpl
make -j"$(nproc)" ffmpeg ffprobe
./ffmpeg -version | head -1
