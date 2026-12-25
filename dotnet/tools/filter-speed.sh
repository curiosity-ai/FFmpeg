#!/usr/bin/env bash
# Speed of every filter with one input and one output of the same type, with default options: port / C, one thread, warmed up, sorted by ratio.
# Filters that C cannot run without options, or that take C longer than 20 s, are left out. Input: the 720p and 48 kHz media of perf-report.sh.
# usage: [JOBS=2] filter-speed.sh [filter name regex] > out.tsv        columns: ratio, C ms, C# ms, V|A, filter, frames
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"; . "$here/env.sh"
d="$here/../artifacts/perf"; export here d FFREF BENCH_NO_SYS=1
[ -s "$d/src.y4m" ] && [ -s "$d/src.wav" ] || { echo "run tools/perf-report.sh first" >&2; exit 2; }
measure() { # V|A, filter
  local m=$1 f=$2 in n=30 t o
  run() { if [ "$m" = V ]; then in=(-stream_loop -1 -i "$d/src.y4m" -frames:v "$n" -vf "$f"); else in=(-stream_loop -1 -i "$d/src.wav" -t "$n" -af "$f"); fi; in+=(-f null -); }
  run
  t=$( { TIMEFORMAT=%U; time timeout 20 "$FFREF" -v quiet -nostdin -threads 1 -filter_threads 1 "${in[@]}" </dev/null >/dev/null 2>&1; } 2>&1) || return 0
  n=$(awk -v t="$t" -v n="$n" 'BEGIN{x=(t<0.02?0.02:t); k=int(n*0.4/x); print (k<n?(t>4?int(n/4):n):(k>n*8?n*8:k))}'); run
  o=$(N=3 timeout 200 "$here/bench-cmd.sh" "${in[@]}" 2>&1 </dev/null | grep -m1 -E 'ratio=|FAILED') || o=timeout
  if [[ "$o" == ref_ms* ]]; then sed -E "s/ref_ms=([0-9]+) net_ms=([0-9]+) ratio=([0-9.]+).*/\3\t\1\t\2/" <<<"$o" | tr '\n' '\t'; else printf 'failed\t\t\t'; fi
  printf '%s\t%s\t%s\n' "$m" "$f" "$n"
}
export -f measure
"$FFREF" -hide_banner -filters 2>/dev/null | awk -v re="${1:-.}" '$3=="V->V"||$3=="A->A"{if ($2 ~ re) print substr($3,1,1), $2}' |
  xargs -P"${JOBS:-2}" -L1 bash -c 'measure "$1" "$2"' _ | sort -rn
