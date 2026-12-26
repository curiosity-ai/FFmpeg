#!/usr/bin/env bash
# Decodes the JVT conformance streams listed in tests/fate/h264.mak and compares every frame hash and timestamp with the reference.
# usage: h264-conformance.sh [name regex]     H264_CACHE=dir keeps the reference output between runs
# DECODER_OPTS="-threads 4 [-thread_type slice]" is passed to the port only; the reference always runs single threaded.
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
tools="$(dirname "${BASH_SOURCE[0]}")"
t="${H264_CACHE:-$(mktemp -d)}"; mkdir -p "$t"
pass=0; total=0; failed=()
while IFS='|' read -r name inopts file; do
  [[ $name =~ ${1:-.} ]] || continue
  f=$("$tools/fate-get.sh" "h264-conformance/$file") || { failed+=("$name(download)"); total=$((total+1)); continue; }
  total=$((total+1))
  if [ ! -s "$t/$name.ref" ]; then
    "$FFREF" -v error -nostdin -copyts -threads 1 -bitexact $inopts -i "$f" -fps_mode passthrough -enc_time_base demux -bitexact -f framecrc -y "$t/$name.ref" 2>/dev/null
  fi
  timeout 120 dotnet "$SHARPFF_DLL" -copyts ${DECODER_OPTS:-} $inopts -bitexact -i "$f" -fps_mode passthrough -enc_time_base demux -bitexact -f framecrc -y "$t/$name.$$.net" 2>"$t/$name.$$.err"
  if cmp -s "$t/$name.ref" "$t/$name.$$.net"; then pass=$((pass+1)); rm -f "$t/$name.$$.net" "$t/$name.$$.err"
  else
    failed+=("$name")
    echo "DIFF $name: frames $(grep -vc '^#' "$t/$name.ref") / $(grep -vc '^#' "$t/$name.$$.net"), $(diff <(grep -v '^#' "$t/$name.ref") <(grep -v '^#' "$t/$name.$$.net") | grep -c '^<') lines differ; $(head -c 200 "$t/$name.$$.err" | tr '\n' ' ')"
  fi
done < <(sed -n 's/^fate-h264-conformance-\([^:]*\):.*framecrc \(.*\)-i $(TARGET_SAMPLES)\/h264-conformance\/\([^ ]*\).*/\1|\2|\3/p' "$tools/../../tests/fate/h264.mak")
echo "$pass of $total pass"; [ ${#failed[@]} -eq 0 ] || { printf '%s\n' "failed: ${failed[*]}"; exit 1; }
