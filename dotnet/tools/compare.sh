#!/usr/bin/env bash
# Runs the same command line through the reference ffmpeg and the port and diffs the output.
# usage: compare.sh INPUT [output options...]      default options: -f framemd5
#   compare.sh clip.mkv -map 0:v:0 -f framemd5     decode check (hash, pts, duration of every frame)
#   compare.sh clip.mkv -c copy -f framecrc        demuxer check (timestamps, flags, side data, packet bytes)
#   HASH_ONLY=1 compare.sh ...                     ignore headers and timestamps; compare size+hash only
#   INOPTS="-f s16le -ar 44100"                    options placed before -i for both tools
#   DEFAULTS=1 compare.sh ...                      without -copyts -fps_mode passthrough -enc_time_base demux
set -uo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
in="$1"; shift
[ $# -gt 0 ] || set -- -f framemd5
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
raw=(-copyts); sync=(-fps_mode passthrough -enc_time_base demux)
[ -z "${DEFAULTS:-}" ] || { raw=(); sync=(); }
"$FFREF" -v error -nostdin "${raw[@]}" -threads 1 -filter_threads 1 -bitexact ${INOPTS:-} -i "$in" "${sync[@]}" -bitexact "$@" -y "$t/ref" 2>"$t/ref.err"; rr=$?
ffnet "${raw[@]}" -bitexact ${INOPTS:-} -i "$in" "${sync[@]}" -bitexact "$@" -y "$t/net" 2>"$t/net.err"; nr=$?
if [ -n "${HASH_ONLY:-}" ]; then for f in ref net; do grep -v '^#' "$t/$f" | awk -F, '{print $1","$5","$6}' > "$t/$f.h"; mv "$t/$f.h" "$t/$f"; done; fi
if [ $rr -ne 0 ] && [ ! -s "$t/ref" ]; then echo "REF-FAILED $in"; cat "$t/ref.err"; exit 2; fi
if cmp -s "$t/ref" "$t/net" && [ $((rr != 0)) -ne $((nr != 0)) ]; then echo "DIFF $in: same output, but ref exit $rr, net exit $nr"; exit 1; fi
if [ $rr -ne 0 ] && cmp -s "$t/ref" "$t/net"; then echo "BOTH-FAILED $in (ref exit $rr, net exit $nr): same partial output"; tail -1 "$t/ref.err"; exit 2; fi
if cmp -s "$t/ref" "$t/net"; then echo "OK   $(grep -vc '^#' "$t/ref") lines  $in"; exit 0; fi
echo "DIFF $in (ref exit $rr, net exit $nr)"; head -5 "$t/net.err"; diff "$t/ref" "$t/net" | head -${DIFF_LINES:-10}; exit 1
