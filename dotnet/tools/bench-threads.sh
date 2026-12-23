#!/usr/bin/env bash
# Decoder wall and CPU time with several threads: port vs. reference, best of N, measured alternately.
# The port is warmed up first like in bench.sh. The numbers mean something only if the machine has idle cores: check the load.
# usage: bench-threads.sh FILE [threads, default "1 2 4"] [iterations] [-thread_type slice]
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
bench_machine
export BENCH_NO_SYS=1
f="$1"; counts="${2:-1 2 4}"; n="${3:-5}"; shift $(( $# < 3 ? $# : 3 ))
run() { "$FFREF" -v info -nostdin -benchmark "${@:2}" -threads "$1" -i "$f" -map 0:v:0 "${out[@]}" -f null - 2>&1 |
    sed -n 's/.*bench: utime=\([0-9.]*\)s stime=\([0-9.]*\)s rtime=\([0-9.]*\)s.*/\1 \2 \3/p' | awk '{print ($1+$2)*1000, $3*1000}'; }
best() { awk 'NR==1||$1<c{c=$1} NR==1||$2<w{w=$2} END{print c, w}'; }
out=(-c copy); base=$(for _ in 1 2 3; do run 1; done | best); out=()
for t in $counts; do
    c1=$(for _ in $(seq "$n"); do run "$t" "$@"; done | best)
    net=$(ffnet bench -n "$n" -map v -threads "$t" "$@" -i "$f")
    c2=$(for _ in $(seq "$n"); do run "$t" "$@"; done | best)
    printf '%s\n%s\n' "$c1" "$c2" | best | awk -v b="$base" -v t="$t" -v o="$net" -v f="$(basename "$f")" -v load="$(cut -d' ' -f1 /proc/loadavg)" '
        { split(b, d); match(o, /best_ms=[0-9.]+/); nc=substr(o, RSTART+8, RLENGTH-8); match(o, /wall_ms=[0-9.]+/); nw=substr(o, RSTART+8, RLENGTH-8)
          printf "threads=%d wall: ref_ms=%.0f net_ms=%.0f ratio=%.2f  cpu: ref_ms=%.0f net_ms=%.0f ratio=%.2f  load=%s %s\n", t, $2-d[2], nw, nw/($2-d[2]), $1-d[1], nc, nc/($1-d[1]), load, f }'
done
