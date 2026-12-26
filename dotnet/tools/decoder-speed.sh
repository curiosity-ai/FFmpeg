#!/usr/bin/env bash
# Speed of every decoder that has a FATE sample: port / C, one thread, warmed up (bench-cmd.sh), sorted by ratio.
# The sample that takes C longest is used and repeated (-stream_loop) until C needs about 0.25 s; codecs with tiny samples stay imprecise.
# usage: [JOBS=2] decoder-speed.sh [decoder name regex] > out.tsv        columns: ratio, C ms, C# ms, v|a, decoder, implementation, loops, sample
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"; . "$here/env.sh"
w="$here/../artifacts/speed"; mkdir -p "$w"; export here w FFREF FATE BENCH_NO_SYS=1
scan() { # one line per stream type: v|a, decoder, implementation, CPU seconds of C, sample
  local m o c t
  for m in v a; do
    o=$(timeout 20 "$FFREF" -v info -nostdin -benchmark -threads 1 -i "$FATE/$1" -map "0:$m:0" -f null - 2>&1 </dev/null) || continue
    c=$(grep -oE -- '-> #0:0 \([^ ]+ \([^)]*\)' <<<"$o" | head -1 | sed -E 's/.*0 \(([^ ]+) \((.*)\)/\1\t\2/')
    t=$(sed -n 's/.*bench: utime=\([0-9.]*\)s stime=\([0-9.]*\)s.*/\1 \2/p' <<<"$o" | awk '{print $1+$2}')
    if [ -n "$c" ] && [ -n "$t" ]; then printf '%s\t%s\t%s\t%s\n' "$m" "$c" "$t" "$1"; fi
  done
}
measure() { # a line of scan
  local m c i t f n o
  IFS=$'\t' read -r m c i t f <<<"$1"
  n=$(awk -v t="$t" 'BEGIN{n=(t>0?0.25/t:200); n=int(n)+1; print (n>200?200:n)}')
  o=$(N=3 timeout 150 "$here/bench-cmd.sh" -stream_loop "$((n-1))" -i "$FATE/$f" -map "0:$m:0" -f null - 2>&1 | grep -m1 -E 'ratio=|FAILED') || o=timeout
  if [[ "$o" != ref_ms* ]]; then # not seekable: the file is opened several times instead
    n=$((n>40?40:n)); local in=() map=() k
    for ((k=0;k<n;k++)); do in+=(-threads 1 -i "$FATE/$f"); map+=(-map "$k:$m:0"); done
    o=$(N=3 timeout 150 "$here/bench-cmd.sh" "${in[@]}" "${map[@]}" -f null - 2>&1 | grep -m1 -E 'ratio=|FAILED') || o=timeout
  fi
  if [[ "$o" == ref_ms* ]]; then sed -E "s/ref_ms=([0-9]+) net_ms=([0-9]+) ratio=([0-9.]+).*/\3\t\1\t\2/" <<<"$o" | tr '\n' '\t'; else printf 'failed\t\t\t'; fi
  printf '%s\t%s\t%s\t%s\t%s\n' "$m" "$c" "$i" "$n" "$f"
}
export -f scan measure
[ -s "$w/scan.tsv" ] || grep -v '^#' "$here/fate-sweep.txt" | xargs -P4 -d '\n' -I{} bash -c 'scan "$1"' _ {} > "$w/scan.tsv"
sort -t$'\t' -k1,2 -k4,4rn "$w/scan.tsv" | awk -F'\t' -v re="${1:-.}" '!s[$1 $2]++ && $2 ~ re' | xargs -P"${JOBS:-2}" -d '\n' -I{} bash -c 'measure "$1"' _ {} | sort -rn
