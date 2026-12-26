#!/usr/bin/env bash
# Compares demuxing (-c copy -f framecrc), decoding (framecrc, SNR for float audio) and remuxing (same container and one other,
# byte for byte) of all FATE samples of the ported containers with the reference binary. One line per sample, then a summary.
# usage: fate-sweep.sh [-v] [-j JOBS] [-only demux,decode,remux] [GLOB...]      fate-sweep.sh -v 'mov/*' '*.avi'
#   -v prints the first differing lines. Exit code 1: there are differences that fate-sweep-gaps.txt does not explain.
# Samples: fate-sweep.txt (missing ones are downloaded). Known gaps (features that are not ported): fate-sweep-gaps.txt
# Results of the reference are cached in artifacts/sweep.
set -euo pipefail
here="$(dirname "${BASH_SOURCE[0]}")"
. "$here/env.sh"
work="$_dn/artifacts/sweep"; mkdir -p "$work"; rm -f "$work"/tmp-*
grep -v '^#' "$here/fate-sweep.txt" | while read -r f; do [ -s "$FATE/$f" ] || echo "$f"; done | xargs -r -P8 -d '\n' -n8 "$here/fate-get.sh" >/dev/null
exec dotnet "$SHARPFF_DLL" sweep -ref "$FFREF" -fate "$FATE" -work "$work" -list "$here/fate-sweep.txt" -gaps "$here/fate-sweep-gaps.txt" "$@"
