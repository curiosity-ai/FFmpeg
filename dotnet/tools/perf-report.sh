#!/bin/bash
# Measures CPU time of the port against the reference for a fixed set of decoders, encoders, scalers, filters and remuxes.
# Everything is warmed up (bench.sh, bench-cmd.sh). Prints a Markdown table and exits 1 if a ratio is above 2.0.
# usage: perf-report.sh [name regex] [> report.md]        media is generated once in artifacts/perf
here="$(cd "$(dirname "$0")" && pwd)"; . "$here/env.sh"
d="$here/../artifacts/perf"; mkdir -p "$d"; want="${1:-.}"; sys=/usr/bin/ffmpeg
S="-f lavfi -i testsrc2=s=1280x720:r=25,noise=alls=6:allf=t"
A="-f lavfi -i aevalsrc=0.3*sin(2*PI*(200+100*sin(t))*t)+0.2*sin(2*PI*1800*t)*gt(sin(9*t)\,0)+0.05*random(0)|0.3*sin(2*PI*330*t)+0.05*random(1):s=48000"
bad=0; first=1
row() { # name, output of a bench script
  local l r; l="$(grep -m1 'ratio=' <<<"$2")"
  if [ -n "$first" ]; then grep -E '^(machine|synthetic|baseline|WARNING)' <<<"$2" | sed 's/$/  /'; echo; echo "| Test | C ms | C# ms | ratio | leftover JIT ms |"; echo "|---|---|---|---|---|"; first=; export BENCH_NO_SYS=1; fi
  if [ -z "$l" ]; then echo "| $1 | failed: $(tail -1 <<<"$2" | tr '|' ' ' | cut -c1-90) | | | |"; bad=1; return; fi
  r="$(grep -oE 'ratio=[0-9.]+' <<<"$l" | cut -d= -f2)"
  awk -v r="$r" 'BEGIN{exit !(r>2.0)}' && { r="**$r**"; bad=1; }
  echo "| $1 | $(grep -oE 'ref_ms=[0-9.]+' <<<"$l" | head -1 | cut -d= -f2) | $(grep -oE 'net_ms=[0-9.]+' <<<"$l" | cut -d= -f2) | $r | $(grep -oE 'jit_ms=[0-9.]+' <<<"$l" | cut -d= -f2) |"
}
media() { local f="$d/$1"; shift; [ -s "$f" ] || "$@" "$f" 2>/dev/null || rm -f "$f"; } # file, command without output
dec() { # name, v|a, file, command creating the file
  [[ "$1" =~ $want ]] || return 0
  local n="$1" t="$2" f="$3"; shift 3; media "$f" "$@"; row "$n decode" "$("$here/bench.sh" "$d/$f" "$t" 3 2>&1)"
}
cmd() { [[ "$1" =~ $want ]] || return 0; local n="$1"; shift; row "$n" "$("$here/bench-cmd.sh" "$@" 2>&1)"; }
R="$FFREF -v error -nostdin -y"; X="$sys -v error -nostdin -y"
media src.y4m $R $S -frames:v 60 -pix_fmt yuv420p; media src10.y4m $R $S -frames:v 30 -pix_fmt yuv422p10le -strict -1
media src.wav $R $A -t 60
media long.mp4 $R -stream_loop 99 -i "$d/h264.mp4" -c copy

dec h264      v h264.mp4   $X $S -frames:v 60 -pix_fmt yuv420p -c:v libx264 -b:v 6M
dec h264-10bit v h264_10.mkv $X $S -frames:v 40 -pix_fmt yuv420p10le -c:v libx264 -b:v 6M
dec hevc      v hevc.mp4   $X $S -frames:v 60 -pix_fmt yuv420p -c:v libx265 -b:v 4M
dec hevc-10bit v hevc10.mkv $X $S -frames:v 40 -pix_fmt yuv420p10le -c:v libx265 -b:v 4M
dec vp8       v vp8.webm   $X $S -frames:v 60 -pix_fmt yuv420p -c:v libvpx -b:v 5M -deadline realtime -cpu-used 5
dec vp9       v vp9.webm   $X $S -frames:v 60 -pix_fmt yuv420p -c:v libvpx-vp9 -b:v 4M -deadline realtime -cpu-used 6
dec theora    v theora.ogv $X $S -frames:v 60 -pix_fmt yuv420p -c:v libtheora -b:v 6M
dec mpeg2     v mpeg2.m2v  $R $S -frames:v 90 -pix_fmt yuv420p -c:v mpeg2video -bf 2 -b:v 12M
dec mpeg4     v mpeg4.mp4  $R $S -frames:v 90 -pix_fmt yuv420p -c:v mpeg4 -bf 2 -q:v 4
dec mjpeg     v mjpeg.avi  $R $S -frames:v 60 -pix_fmt yuvj420p -c:v mjpeg -q:v 3
dec prores    v prores.mov $R $S -frames:v 30 -pix_fmt yuv422p10le -c:v prores
dec dnxhd     v dnxhd.mov  $R $S -frames:v 40 -pix_fmt yuv422p -c:v dnxhd -b:v 90M
dec ffv1      v ffv1.mkv   $R $S -frames:v 30 -pix_fmt yuv420p -c:v ffv1
dec huffyuv   v huffyuv.avi $R $S -frames:v 60 -pix_fmt yuv422p -c:v huffyuv
dec utvideo   v utvideo.avi $R $S -frames:v 60 -pix_fmt yuv420p -c:v utvideo
dec png       v png.mov    $R $S -frames:v 20 -pix_fmt rgb24 -c:v png
dec flac      a flac.flac  $R -stream_loop 9 -i "$d/src.wav" -c:a flac
dec alac      a alac.m4a   $R -stream_loop 9 -i "$d/src.wav" -c:a alac
dec wavpack   a wavpack.wv $R -stream_loop 4 -i "$d/src.wav" -c:a wavpack
dec tta       a tta.tta    $R -stream_loop 4 -i "$d/src.wav" -c:a tta
dec aac       a aac.m4a    $R -stream_loop 4 -i "$d/src.wav" -c:a aac -b:a 192k
dec mp3       a mp3.mp3    $X -stream_loop 9 -i "$d/src.wav" -c:a libmp3lame -b:a 192k
dec ac3       a ac3.ac3    $R -stream_loop 9 -i "$d/src.wav" -c:a ac3 -b:a 384k
dec vorbis    a vorbis.ogg $X -stream_loop 9 -i "$d/src.wav" -c:a libvorbis -b:a 192k
dec opus      a opus.opus  $X -stream_loop 9 -i "$d/src.wav" -c:a libopus -b:a 128k

# From FATE samples (tools/fate-get.sh), repeated for a long enough run
F="$here/../artifacts/fate-suite"
rep() { local n="$1" i="$2"; shift 2; for ((; n > 0; n--)); do cat "$i"; done > "$1"; } # times, input, output
dec vvc       v vvc.vvc    cp "$F/vvc-conformance/SAO_A_3.bit"
dec vc1       v vc1.vc1    rep 8 "$F/vc1/SA10143.vc1"
dec rv40      v rv40.mkv   $R -i "$F/real/spygames-2MB.rmvb" -an -c copy
dec vp6       v vp6.mkv    $R -stream_loop 9 -i "$F/flash-vp6/clip1024.flv" -an -c copy
dec snow      v snow.avi   $R $S -frames:v 20 -pix_fmt yuv420p -c:v snow -q:v 5 -strict -2 -f avi

v="$d/src.y4m" v10="$d/src10.y4m" w="$d/src.wav" o="$d/out"
cmd "ffv1 encode"      -i "$v" -c:v ffv1 -f matroska "$o"
cmd "huffyuv encode"   -i "$v" -pix_fmt yuv422p -c:v huffyuv -f avi "$o"
cmd "utvideo encode"   -i "$v" -c:v utvideo -f avi "$o"
cmd "mjpeg encode"     -i "$v" -pix_fmt yuvj420p -c:v mjpeg -q:v 3 -f avi "$o"
cmd "prores encode"    -i "$v10" -c:v prores -f mov "$o"
cmd "png encode"       -i "$v" -frames:v 10 -pix_fmt rgb24 -c:v png -f mov "$o"
cmd "flac encode"      -i "$w" -c:a flac -f flac "$o"
cmd "alac encode"      -i "$w" -c:a alac -f ipod "$o"
cmd "aac encode"       -i "$w" -c:a aac -b:a 160k -f adts "$o"
cmd "ac3 encode"       -i "$w" -c:a ac3 -b:a 192k -f ac3 "$o"
cmd "eac3 encode"      -i "$w" -c:a eac3 -b:a 192k -f eac3 "$o"
cmd "mpeg4 encode"     -i "$v" -c:v mpeg4 -q:v 4 -f avi "$o"
cmd "mpeg2 encode"     -i "$v" -c:v mpeg2video -bf 2 -b:v 8M -f mpeg2video "$o"
cmd "dnxhd encode"     -i "$v" -pix_fmt yuv422p -c:v dnxhd -b:v 90M -f mov "$o"
cmd "scale down"       -i "$v" -vf scale=640:360 -f rawvideo "$o"
cmd "scale up 1080p"   -i "$v" -vf scale=1920:1080 -f rawvideo "$o"
cmd "scale up 4K"      -i "$v" -frames:v 30 -vf scale=3840:2160 -f rawvideo "$o"
cmd "scale 10 bit"     -i "$v10" -vf scale=640:360 -f rawvideo "$o"
cmd "yuv to rgb24"     -i "$v" -pix_fmt rgb24 -f rawvideo "$o"
cmd "rgb round trip"   -i "$v" -vf format=rgb24,format=yuv420p -f rawvideo "$o"
cmd "filter yadif"     -i "$v" -vf yadif -f rawvideo "$o"
cmd "filter transpose" -i "$v" -vf transpose=1 -f rawvideo "$o"
cmd "filter overlay"   -i "$v" -i "$v" -filter_complex overlay=100:100 -f rawvideo "$o"
cmd "aresample"        -i "$w" -ar 44100 -f wav "$o"
cmd "remux mp4 to mkv" -i "$d/long.mp4" -c copy -f matroska "$o"
rm -f "$o"
exit $bad
