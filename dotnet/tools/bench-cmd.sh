#!/usr/bin/env bash
# CPU time (user + system) of a whole command line (encode, scale, filter, remux), port vs. reference, single threaded, best of N.
# The port runs it repeatedly in one process after untimed warm-up passes, so start-up and JIT are excluded; jit_ms must be ~0.
# The reference time includes its (~10-30 ms) process start: use inputs that take >= 300 ms.
# usage: [N=5] bench-cmd.sh -i in.y4m -c:v ffv1 -f null -      the output is overwritten; use a scratch file or "-f null -"
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
bench_machine
n="${N:-5}"
e=$(mktemp); trap 'rm -f "$e"' EXIT
"$FFREF" -v error -nostdin -threads 1 -y -bitexact "$@" >/dev/null 2>"$e" || { echo "REFERENCE FAILED: $*" >&2; cat "$e" >&2; exit 2; }
ref=$(for _ in $(seq "$n"); do "$FFREF" -v info -nostdin -benchmark -threads 1 -filter_threads 1 -y -bitexact "${@:1:2}" -threads 1 "${@:3}" 2>&1 >/dev/null | sed -n 's/.*bench: utime=\([0-9.]*\)s stime=\([0-9.]*\)s.*/\1 \2/p' | awk '{print $1+$2}'; done | sort -n | head -1)
out=$(ffnet bench run -n "$n" -- "$@" -y 2>"$e" >/dev/null) || { echo "PORT FAILED: $*" >&2; cat "$e" >&2; exit 1; }
out=$(grep best_ms "$e")
net=$(sed -n 's/.*best_ms=\([0-9.]*\).*/\1/p' <<<"$out")
awk -v r="$ref" -v n="$net" -v o="$out" -v c="$*" 'BEGIN{r*=1000; printf "ref_ms=%.0f net_ms=%.0f ratio=%.2f [%s] %s\n", r, n, (r>0?n/r:0), o, c}'
