#!/usr/bin/env bash
# Downloads single FATE samples into $FATE (default dotnet/artifacts/fate-suite) and prints local paths.
# usage: fate-get.sh h264-conformance/aud_mw_e.264 [...]        list a directory: fate-get.sh -l h264-conformance/
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
if [ "${1:-}" = -l ]; then curl -fsSL "https://fate-suite.ffmpeg.org/$2" | grep -o 'href="[^"?/][^"]*"' | sed 's/href="//; s/"$//'; exit; fi
for f in "$@"; do
  if [ ! -s "$FATE/$f" ]; then mkdir -p "$(dirname "$FATE/$f")"; curl -fsSL --retry 3 "https://fate-suite.ffmpeg.org/$f" -o "$FATE/$f.$$" || { rm -f "$FATE/$f.$$"; echo "not found: $f (use -l to list)" >&2; exit 1; }; mv "$FATE/$f.$$" "$FATE/$f"; fi
  echo "$FATE/$f"
done
