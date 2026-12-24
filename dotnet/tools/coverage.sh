#!/bin/bash
# Which components of the reference build exist in the port, by name.
# usage: coverage.sh [-m] [decoders|encoders|demuxers|muxers|filters|bsfs]...     -m lists the missing names
here="$(cd "$(dirname "$0")" && pwd)"; . "$here/env.sh"
m=; [ "${1:-}" = -m ] && { m=1; shift; }
[ $# -gt 0 ] || set -- decoders encoders demuxers muxers filters bsfs
for k; do
  # flags, name, description; everything after the " --" line (filters: after the "|" legend)
  ref="$("$FFREF" -hide_banner -$k 2>/dev/null | awk -v k=$k '
    k=="bsfs" { if (seen) print $1 } /^Bitstream filters:/ { seen=1 }
    k=="bsfs" { next }
    k=="filters" ? seen : seen { if (NF>1) print $2 } /^ *-+ *$/ { seen=1 }' | tr ',' '\n' | sort -u)"
  net="$(ffnet list $k | sort -u)"
  miss="$(comm -23 <(echo "$ref") <(echo "$net"))"; n=$(echo "$ref" | wc -l); g=$(printf %s "$miss" | grep -c .)
  echo "$k: $((n-g)) of $n"
  # both builds have the decoder av1, but it needs a hardware accelerator and refuses all frames ("Function not implemented")
  [ $k = decoders ] && echo "  av1: hardware only in C, too; the port does all but decoding"
  [ -n "$m" ] && echo "$miss" | paste -sd' ' | fold -sw 170
done
exit 0
