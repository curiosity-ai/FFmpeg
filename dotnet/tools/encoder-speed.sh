#!/usr/bin/env bash
# Speed of every audio and video encoder of the port: port / C, one thread, warmed up (bench-cmd.sh), sorted by ratio.
# Input: raw footage and music that C decoded from FATE samples, in the size, rate and format that the encoder takes (yuv420p and
# s16 where possible), repeated (-stream_loop) until C needs about 0.4 s. Output: -f null. Subtitle encoders take no time.
# usage: [JOBS=1] encoder-speed.sh [encoder name regex] > out.tsv        columns: ratio, C ms, C# ms, v|a, encoder, loops, input
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"; . "$here/env.sh"
w="$here/../artifacts/speed"; mkdir -p "$w"; export here w FFREF FATE BENCH_NO_SYS=1
footage="$FATE/h264-conformance/FRext/PPH422I1_Panasonic_A.264" music="$FATE/lossless-audio/luckynight-partial.tak" dsd="$FATE/dst/dst-64fs44-2ch.dff"; export footage music dsd
"$here/fate-get.sh" h264-conformance/FRext/PPH422I1_Panasonic_A.264 lossless-audio/luckynight-partial.tak dst/dst-64fs44-2ch.dff >/dev/null

# pick LIST WISHES..: the first wish in the list, else the first of the list, else the first wish
pick() { local l=" $1 " k; shift; for k; do if [[ "$l" == *" $k "* ]]; then echo "$k"; return; fi; done; read -r k _ <<<"$l" || true; echo "${k:-$1}"; }
measure() { # v|a, encoder
  local m=$1 e=$2 h in out=() f t n o about
  h=$("$FFREF" -hide_banner -h "encoder=$e" 2>/dev/null)
  has() { sed -n "s/^ *Supported $1: *//p" <<<"$h" | tr -s ' '; }
  if [ "$m" = v ]; then
    local size=704x576 rate=25 fmt
    fmt=$(pick "$(has 'pixel formats')" yuv420p yuvj420p yuv422p yuvj422p yuv444p yuv422p10le rgb24 bgr24 rgb0 bgr0)
    case $e in # sizes, rates and formats that these demand
      h261|h263|h263p|flv|rv10|rv20|svq1|snow|roqvideo|cinepak|a64multi*|smc|msvideo1) size=352x288;;&
      roqvideo) rate=30;; mpeg1video|mpeg2video) out=(-b:v 6M);;
      dvvideo) size=720x576 fmt=yuv420p;; dnxhd) size=1280x720 fmt=yuv422p out=(-b:v 90M);;
      xface) size=48x48;; vbn) fmt=rgba;; avui) size=720x576;; dxv|hap) size=704x576;;
    esac
    f="$w/enc-$size-$fmt.raw"
    [ -s "$f" ] || { "$FFREF" -v error -nostdin -y -i "$footage" -frames:v 12 -vf "scale=${size/x/:}" -pix_fmt "$fmt" -f rawvideo "$f.$$" && mv "$f.$$" "$f"; }
    in=(-f rawvideo -pixel_format "$fmt" -video_size "$size" -framerate "$rate" -i "$f") about="$size $fmt"
  else
    local rate layout fmt
    fmt=$(pick "$(has 'sample formats')" s16 s16p flt fltp s32 s32p u8 u8p); rate=$(pick "$(has 'sample rates')" 48000 44100 22050)
    layout=$(pick "$(has 'channel layouts' | sed 's/([^)]*)//g')" stereo mono)
    case $e in # limits that the encoder does not list
      g723_1|g726*|real_144|comfortnoise) rate=8000 layout=mono;; g722) rate=16000 layout=mono;; nellymoser) rate=44100 layout=mono;;
      adpcm_swf|adpcm_argo|adpcm_ima_apm|adpcm_ima_alp|adpcm_ima_ssi|adpcm_ima_ws) rate=44100;; adpcm_ima_amv) rate=22050 layout=mono;; roq_dpcm) rate=22050;;
      pcm_s24daud) rate=96000 layout=5.1;;
    esac
    [ "$e" = g726 ] || [ "$e" = g726le ] && out=(-b:a 32k)
    if [ "$fmt" = dsd ]; then # no conversion from PCM
      f="$w/enc-dsd.dsf"
      [ -s "$f" ] || "$FFREF" -v error -nostdin -y -request_sample_fmt dsd -i "$dsd" -c:a dsd_lsbf_planar -f dsf "$f"
      in=(-request_sample_fmt dsd -i "$f") about="2822400 stereo dsd"
    else
      local raw=${fmt%p}; case $raw in s16|s32|flt|dbl|s64) raw=${raw/flt/f32}; raw=${raw/dbl/f64}le;; esac
      f="$w/enc-$rate-$layout-$raw.wav"
      [ -s "$f" ] || { "$FFREF" -v error -nostdin -y -i "$music" -t 9 -ar "$rate" -af "aformat=channel_layouts=$layout" -c:a "pcm_$raw" -f wav "$f.$$" && mv "$f.$$" "$f"; }
      in=(-i "$f") about="$rate $layout $fmt"
      out+=(-sample_fmt "$fmt")
    fi
  fi
  out=(-map "0:$m" "-c:$m" "$e" "${out[@]}" -strict -2 -threads 1 -f null -)
  t=$(timeout 60 "$FFREF" -v info -nostdin -benchmark -threads 1 "${in[@]}" "${out[@]}" 2>&1 | sed -n 's/.*bench: utime=\([0-9.]*\)s stime=\([0-9.]*\)s.*/\1 \2/p' | awk '{print $1+$2}') || true
  n=$(awk -v t="${t:-0}" 'BEGIN{n=(t>0?0.4/t:1000); n=int(n)+1; print (n>1000?1000:n)}')
  o=$(N=${N:-3} timeout 200 "$here/bench-cmd.sh" -stream_loop "$((n-1))" "${in[@]}" "${out[@]}" 2>&1 | grep -m1 -E 'ratio=|FAILED') || o=timeout
  if [[ "$o" == ref_ms* ]]; then sed -E "s/ref_ms=([0-9]+) net_ms=([0-9]+) ratio=([0-9.]+).*/\3\t\1\t\2/" <<<"$o" | tr '\n' '\t'; else printf '%s\t\t\t' "${o%%:*}"; fi
  printf '%s\t%s\t%s\t%s\n' "$m" "$e" "$n" "$about"
}
export -f pick measure
"$FFREF" -hide_banner -encoders | awk 'f&&/^ *[VA]/{print $2, tolower(substr($1,1,1))} /---/{f=1}' | sort | join - <(ffnet list encoders | sort -u) |
  awk -v re="${1:-.}" '$1 ~ re {print $2, $1}' | xargs -P"${JOBS:-1}" -L1 bash -c 'measure "$1" "$2"' _ | sort -rn
