#!/usr/bin/env bash
# CPU time (user + system) of a whole command line (encode, scale, filter, remux), port vs. reference, single threaded, best of N.
# The port runs it repeatedly in one process after untimed warm-up passes, so start-up and JIT are excluded; jit_ms must be ~0.
# The reference time is that of the whole process, less a start without work: use inputs that take >= 100 ms.
# usage: [N=5] bench-cmd.sh -i in.y4m -c:v ffv1 -f null -      the output is overwritten; use a scratch file or "-f null -"
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
bench_machine
n="${N:-5}"
e=$(mktemp); trap 'rm -f "$e"' EXIT
"$FFREF" -v error -nostdin -threads 1 -y -bitexact "$@" >/dev/null 2>"$e" || { echo "REFERENCE FAILED: $*" >&2; cat "$e" >&2; exit 2; }
# C's own -benchmark clock starts after the inputs have been opened and probed, which the port's time includes: take the CPU time of the
# whole process less that of a start without work.
cpu() { local TIMEFORMAT='%3U %3S'; for _ in $(seq "$n"); do { time "$FFREF" "$@" >/dev/null 2>&1 </dev/null; } 2>&1; done | awk '{t=$1+$2} NR==1||t<m{m=t} END{print m}'; }
ref=$(awk -v a="$(cpu -v error -nostdin -threads 1 -filter_threads 1 -y -bitexact "${@:1:2}" -threads 1 "${@:3}")" -v b="$(cpu -v error -version)" 'BEGIN{print a-b}')
out=$(ffnet bench run -n "$n" -- "$@" -y 2>"$e" >/dev/null) || { echo "PORT FAILED: $*" >&2; cat "$e" >&2; exit 1; }
out=$(grep best_ms "$e")
net=$(sed -n 's/.*best_ms=\([0-9.]*\).*/\1/p' <<<"$out")
awk -v r="$ref" -v n="$net" -v o="$out" -v c="$*" 'BEGIN{r*=1000; printf "ref_ms=%.0f net_ms=%.0f ratio=%.2f [%s] %s\n", r, n, (r>0?n/r:0), o, c}'
