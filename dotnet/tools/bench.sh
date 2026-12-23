#!/usr/bin/env bash
# Decoder speed: port vs. reference (C + asm), both single threaded, CPU time (user + system), best of N.
# The port is warmed up first (untimed passes until the JIT has settled); check jit_ms is ~0.
# usage: bench.sh FILE [v|a] [iterations]     Target: ratio <= 2.0
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
bench_machine
f="$1"; m="${2:-v}"; n="${3:-8}"
drop=-an; [ "$m" = a ] && drop=-vn
ref=$(for _ in $(seq "$n"); do "$FFREF" -v info -nostdin -benchmark -threads 1 -i "$f" -map "0:$m:0" $drop -f null - 2>&1 | sed -n 's/.*bench: utime=\([0-9.]*\)s stime=\([0-9.]*\)s.*/\1 \2/p' | awk '{print $1+$2}'; done | sort -n | head -1)
base=$("$FFREF" -v info -nostdin -benchmark -threads 1 -i "$f" -map "0:$m:0" -c copy -f null - 2>&1 | sed -n 's/.*bench: utime=\([0-9.]*\)s stime=\([0-9.]*\)s.*/\1 \2/p' | awk '{print $1+$2}')
out=$(ffnet bench -n "$n" -map "$m" -i "$f")
net=$(sed -n 's/.*best_ms=\([0-9.]*\).*/\1/p' <<<"$out")
awk -v r="$ref" -v b="$base" -v n="$net" -v o="$out" -v f="$f" 'BEGIN{c=(r-b)*1000; printf "ref_ms=%.0f (total %.0f, demux-only %.0f)  net_ms=%.0f  ratio=%.2f  [%s] %s\n", c, r*1000, b*1000, n, (c>0?n/c:0), o, f}'
