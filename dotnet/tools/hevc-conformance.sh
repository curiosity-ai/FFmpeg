#!/usr/bin/env bash
# Decodes the JCT-VC conformance streams listed in tests/fate/hevc.mak and compares every frame hash and timestamp with the reference.
# usage: hevc-conformance.sh [name regex]     HEVC_CACHE=dir keeps the reference output between runs
# DECODER_OPTS="-threads 4 [-thread_type slice]" is passed to the port only; the reference always runs single threaded.
# Two halves can run in parallel: hevc-conformance.sh '^[A-M]' & hevc-conformance.sh '^[^A-M]'
. "$(dirname "${BASH_SOURCE[0]}")/env.sh"
tools="$(dirname "${BASH_SOURCE[0]}")"
t="${HEVC_CACHE:-$(mktemp -d)}"; mkdir -p "$t"
pass=0; total=0; failed=()
frames() { grep -vc '^#' "$1" 2>/dev/null || true; }
while read -r name; do
  [[ $name =~ ${1:-.} ]] || continue
  total=$((total+1)); ext=bit; [[ $name == Main_422_10_* ]] && ext=bin
  f=$("$tools/fate-get.sh" "hevc-conformance/$name.$ext") || { failed+=("$name(download)"); continue; }
  if [ ! -s "$t/$name.ref" ]; then
    "$FFREF" -v error -nostdin -copyts -threads 1 -bitexact -i "$f" -fps_mode passthrough -enc_time_base demux -bitexact -f framecrc -y "$t/$name.ref" 2>/dev/null
  fi
  timeout 120 dotnet "$SHARPFF_DLL" -copyts ${DECODER_OPTS:-} -bitexact -i "$f" -fps_mode passthrough -enc_time_base demux -bitexact -f framecrc -y "$t/$name.$$.net" 2>"$t/$name.$$.err"
  if [ "$(frames "$t/$name.ref")" -eq 0 ]; then failed+=("$name(empty reference)"); echo "EMPTY REFERENCE $name"
  elif cmp -s "$t/$name.ref" "$t/$name.$$.net"; then pass=$((pass+1)); rm -f "$t/$name.$$.net" "$t/$name.$$.err"
  else
    failed+=("$name")
    echo "DIFF $name: frames $(frames "$t/$name.ref") / $(frames "$t/$name.$$.net"), $(diff <(grep -v '^#' "$t/$name.ref") <(grep -v '^#' "$t/$name.$$.net") | grep -c '^<') lines differ; $(head -c 200 "$t/$name.$$.err" | tr '\n' ' ')"
  fi
done < <(sed -n '/^HEVC_SAMPLES_[A-Z0-9_]* *=/,/^\s*$/p' "$tools/../../tests/fate/hevc.mak" | grep -oE '^ +[A-Za-z][A-Za-z0-9_]+')
[ "$total" -gt 0 ] || { echo "no stream matches"; exit 1; }
echo "$pass of $total pass"; [ ${#failed[@]} -eq 0 ] || { printf '%s\n' "failed: ${failed[*]}"; exit 1; }
