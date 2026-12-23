#!/usr/bin/env bash
# Regenerates *.g.cs tables from the reference build (run tools/build-reference.sh first).
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"; dn="$here/../.."; root="$dn/.."; ref="$dn/artifacts/reference"
gcc -O1 -I"$root" -I"$ref" "$here/gen_tables.c" -o "$ref/gen_tables" "$ref"/libavcodec/libavcodec.a "$ref"/libswresample/libswresample.a "$ref"/libavutil/libavutil.a -lm -lz -lpthread
"$ref/gen_tables" pixfmt > "$dn/src/FFmpeg.Util/PixelFormat.g.cs"
"$ref/gen_tables" codec  > "$dn/src/FFmpeg.Codec/CodecId.g.cs"
"$ref/gen_tables" chlayout > "$dn/src/FFmpeg.Util/ChannelLayout.g.cs"
