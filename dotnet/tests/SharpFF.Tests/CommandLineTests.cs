namespace SharpFF.Tests;

/// <summary>Command lines against the C tool: how options are read, checked and applied; output and exit status.</summary>
public class CommandLineTests
{
    private static void Run(string lines) =>
        CliTests.Run(lines.Replace("MP4E", Reference.Media("cli-engine.mp4", "-f lavfi -i testsrc2=s=128x96:r=25:d=3 -f lavfi -i sine=440:r=44100:d=3 -c:v mpeg4 -bf 2 -g 12 -c:a alac -threads 1 -bitexact")));

    [Fact]
    public void Options() => Run("""
        crc|-i MP4E -skip_frame nokey -bitexact -c copy -f framecrc
        crc|-i MP4E -drc_scale 1 -bitexact -c copy -f framecrc
        crc|-ignore_editlist 1 -i WAV -bitexact -c copy -f framecrc
        crc|-hls_time 1 -i WAV -bitexact -c copy -f framecrc
        crc|-i MP4E -movflags:v faststart -bitexact -c copy -f framecrc
        crc|-i MP4E -vcodec:1 copy -bitexact -c copy -f framecrc
        crc|-b 100 -i MP4E -bitexact -c copy -f framecrc
        crc|--y -i MP4E -bitexact -c copy -f framecrc
        crc|-s 10x10 -i WAV -bitexact -c copy -f framecrc
        crc|-pix_fmt yuv420p -i WAV -bitexact -c copy -f framecrc
        crc|-ar 8000 -i WAV -bitexact -c copy -f framecrc
        crc|-ar 8000 -i MP4E -bitexact -c copy -f framecrc
        crc|-ar x -i MP4E -bitexact -c copy -f framecrc
        crc|-ac 1 -i WAV -bitexact -c copy -f framecrc
        crc|-f s16le -ar 8000 -ac 2 -i WAV -bitexact -c copy -f framecrc
        crc|-f nosuch -i WAV -bitexact -c copy -f framecrc
        crc|-c:v nosuch -i WAV -bitexact -c copy -f framecrc
        crc|-c:v aac -i WAV -bitexact -c copy -f framecrc
        crc|-c:a h264 -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:V -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:v:0x0 -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:#1 -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:i:0x2 -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0x0 -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:u -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:disp:default:a -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:z -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:z? -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:5? -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0 -map -0:a -bitexact -c copy -f framecrc
        crc|-i MP4E -map -0:a -bitexact -c copy -f framecrc
        crc|-i MP4E -map 0:m:language:und -bitexact -c copy -f framecrc
        crc|-i MP4E -c:q copy -f null
        crc|-i MP4E -t abc -bitexact -c copy -f framecrc
        crc|-i MP4E -t 1 -to 2 -bitexact -c copy -f framecrc
        crc|-i MP4E -ss 1 -to 1 -bitexact -c copy -f framecrc
        crc|-to 1 -ss 2 -i MP4E -bitexact -c copy -f framecrc
        crc|-t -1 -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -frames 3.5 -bitexact -c copy -f framecrc
        crc|-i MP4E -frames 3 -bitexact -c copy -f framecrc
        crc|-i MP4E -frames:v 1k -bitexact -c copy -f framecrc
        crc|-i MP4E -streamid 0 -bitexact -c copy -f framecrc
        crc|-i MP4E -vsync 0 -bitexact -c copy -f framecrc
        crc|-i MP4E -fps_mode 1 -f framecrc -bitexact
        crc|-i MP4E -fps_mode CFR -f framecrc -bitexact -c:a copy
        crc|-v nonsense -i MP4E -bitexact -c copy -f framecrc
        crc|-v 17 -i MP4E -bitexact -c copy -f framecrc
        crc|-v repeat+level+error -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -nofoo -bitexact -c copy -f framecrc
        crc|-nostats -nostdin -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -an -bitexact -c copy -f framecrc
        crc|-i MP4E -noan -bitexact -c copy -f framecrc
        crc|-i nosuch -zzz 1 -bitexact -c copy -f framecrc
        crc|-i nosuch -ar x -bitexact -c copy -f framecrc
        crc|-i MP4E -qscale 5 -f framecrc -bitexact -c:a copy
        crc|-i MP4E -vb 100k -f framecrc -bitexact -c:a copy
        crc|-i MP4E -stats_period 0 -bitexact -c copy -f framecrc
        crc|-skip_frame:v nokey -i MP4E -an -f framecrc -bitexact
        crc|-skip_frame:a nokey -i MP4E -an -f framecrc -bitexact
        crc|-i MP4E -y -y -bitexact -c copy -f framecrc
        crc|-n -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -time_base 0 -bitexact -c copy -f framecrc
        crc|-i MP4E -time_base 1/1000 -bitexact -c copy -f framecrc
        crc|-i MP4E -disposition:a x -bitexact -c copy -f framecrc
        crc|-i MP4E -metadata title -bitexact -c copy -f framecrc
        crc|-i MP4E -metadata:q title=1 -bitexact -c copy -f framecrc
        crc|-i MP4E -map_metadata 5 -bitexact -c copy -f framecrc
        crc|-i MP4E -map_chapters 3 -bitexact -c copy -f framecrc
        crc|-i MP4E -tag:v abcd -bitexact -c copy -f framecrc
        crc|-i MP4E -vtag 0x30303030 -bitexact -c copy -f framecrc
        crc|-sseof 1 -i MP4E -bitexact -c copy -f framecrc
        crc|-sseof -1 -i MP4E -bitexact -c copy -f framecrc
        crc|-sseof -100 -i MP4E -bitexact -c copy -f framecrc
        crc|-ss 1 -i MP4E -bitexact -c copy -f framecrc
        crc|-itsscale 2 -i MP4E -bitexact -c copy -f framecrc
        crc|-itsoffset 1 -i MP4E -bitexact -c copy -f framecrc
        crc|-itsoffset -1 -i MP4E -bitexact -c copy -f framecrc
        crc|-itsoffset -1 -copyts -i MP4E -bitexact -c copy -f framecrc
        crc|-drop_changed 1 -reinit_filter 1 -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -program x=1 -bitexact -c copy -f framecrc
        crc|-i MP4E -target foo -bitexact -c copy -f framecrc
        crc|-stream_loop 1 -i MP4E -bitexact -c copy -f framecrc
        crc|-i MP4E -fs 20000 -bitexact -c copy -f framecrc
        """);

    [Fact]
    public void Engine() => Run("""
        crc|-i MP4E -filter_complex [0:v]scale=64:48:flags=bicubic+accurate_rnd+bitexact[x] -map [x] -sws_flags bicubic+accurate_rnd+bitexact -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]hflip[x] -map [y] -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]hflip[x] -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]hflip -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]split[x][y] -map [x] -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]split[x][y] -map [x] -map [y] -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]hflip[x] -map [x] -map [x] -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]hflip[x] -map [x] -c:v copy -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v]hflip[x] -map [x] -vf vflip -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:a]anull;[0:v]null -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -i WAV -filter_complex [0:a][1:a]amix -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [5:v]null -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:s]null -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex nosuch -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0:v:0x0]null -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter_complex [0]null -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-filter_complex testsrc=d=1:s=32x32 -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-filter_complex testsrc=d=1:s=32x32,hflip -t 0.5 -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-i MP4E -vf hflip -af volume=0.5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -filter:a volume=0.5 -ss 1 -t 1 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -ss 1 -to 1.5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-ss 1 -i MP4E -to 1.5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-ss 1.03 -i MP4E -t 0.5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-ss 1.03 -noaccurate_seek -i MP4E -t 0.5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-ss 1 -i MP4E -copyts -t 0.5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-ss 1 -i MP4E -copyts -start_at_zero -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-ss 1 -i MP4E -ss 0.5 -c copy -bitexact -f framecrc
        crc|-i MP4E -ss 0.5 -c copy -bitexact -f framecrc
        crc|-i MP4E -ss 0.5 -copyinkf -c copy -bitexact -f framecrc
        crc|-i MP4E -ss 0.5 -copypriorss 0 -c copy -bitexact -f framecrc
        crc|-i MP4E -ss 0.5 -copypriorss 1 -c copy -bitexact -f framecrc
        crc|-i MP4E -ss 0.5 -copyts -c copy -bitexact -f framecrc
        crc|-itsoffset 0.5 -i MP4E -i MP4E -map 0:v -map 1:a -c copy -bitexact -f framecrc
        crc|-itsoffset -0.5 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -r 10 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -r 50 -t 1 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-r 10 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-r 10 -i MP4E -c copy -bitexact -f framecrc
        crc|-i MP4E -r abc -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -r 10 -fps_mode passthrough -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -fps_mode passthrough -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -fps_mode vfr -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -fps_mode vfr -vf select='mod(n,3)' -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -fps_mode cfr -vf select='mod(n,3)' -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -fpsmax 5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -fpsmax 5 -r 5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -enc_time_base 1/1000 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -enc_time_base demux -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -enc_time_base filter -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -enc_time_base 1:1000 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -enc_time_base 0 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -enc_time_base x -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -i WAV -map 0:v -map 1:a -shortest -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -i WAV -map 0:v -map 1:a -shortest -c copy -bitexact -f framecrc
        crc|-i MP4E -i WAV -map 0:v -map 1:a -shortest -c:v copy -c:a pcm_s16be -bitexact -f framecrc
        crc|-stream_loop 2 -i WAV -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-stream_loop 1 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-stream_loop -1 -i MP4E -t 5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-stream_loop 2 -ss 1 -i MP4E -c copy -bitexact -f framecrc
        crc|-stream_loop 1 -t 1 -i MP4E -c copy -bitexact -f framecrc
        crc|-t 1 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -frames:v 5 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -frames:v 5 -frames:a 3 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -vframes 5 -an -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -ar 8000 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -s 64x48 -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-i MP4E -s abc -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-i MP4E -pix_fmt rgb24 -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-i MP4E -pix_fmt nosuch -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-i MP4E -ac 2 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -ch_layout 5.1 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -ch_layout foo -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -sample_fmt fltp -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -sample_fmt nosuch -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -c:v nosuch -bitexact -f framecrc
        crc|-i MP4E -c:v pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -c:a mpeg4 -bitexact -f framecrc
        crc|-i MP4E -c:v mpeg4 -force_key_frames 0.5,1,2 -an -g 100 -threads 1 -bitexact -f framecrc
        crc|-i MP4E -c:v mpeg4 -force_key_frames expr:gte(t,n_forced*0.3) -an -g 100 -threads 1 -bitexact -f framecrc
        crc|-i MP4E -c:v mpeg4 -force_key_frames source -an -g 100 -threads 1 -bitexact -f framecrc
        crc|-i MP4E -c:v mpeg4 -force_key_frames expr:foo -an -bitexact -f framecrc
        crc|-i MP4E -c:v mpeg4 -force_key_frames 1,x -an -bitexact -f framecrc
        crc|-i MP4E -aspect 16:9 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -aspect 16:9 -c copy -bitexact -f framecrc
        crc|-i MP4E -aspect 1.5 -c copy -bitexact -f framecrc
        crc|-i MP4E -aspect x -c copy -bitexact -f framecrc
        crc|-i MP4E -q:v 3 -c:v mpeg4 -an -threads 1 -bitexact -f framecrc
        crc|-i MP4E -bsf:v nosuch -c copy -bitexact -f framecrc
        crc|-i MP4E -bsf:v dump_extra -c copy -bitexact -f framecrc
        crc|-i MP4E -bsf:a setts=pts=PTS+100 -c copy -bitexact -f framecrc
        crc|-i MP4E -bsf:a setts=foo=1 -c copy -bitexact -f framecrc
        crc|-i MP4E -dn -sn -vn -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -vn -an -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-vn -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-vn -i MP4E -map 0:v -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-discard:v all -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-discard:v all -i MP4E -map 0 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-discard foo -i MP4E -map 0 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -map 0:v -map 0:v -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-f lavfi -i testsrc=d=1:s=32x32 -f lavfi -i sine=d=1 -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-f lavfi -i nosuch -c:v rawvideo -c:a pcm_s16le -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-xerror -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -max_muxing_queue_size 1 -c copy -bitexact -f framecrc
        crc|-display_rotation 90 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-display_hflip -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-display_rotation 90 -noautorotate -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -t 0 -c copy -bitexact -f framecrc
        crc|-i MP4E -t 0 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-t 0 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -ss 100 -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -ss 100 -c copy -bitexact -f framecrc
        crc|-ss 100 -i MP4E -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        crc|-start_time 1 -i MP4E -c copy -bitexact -f framecrc
        crc|-advanced_editlist 0 -i MP4E -c copy -bitexact -f framecrc
        crc|-advanced_editlist 1 -i MP4E -c copy -bitexact -f framecrc
        crc|-i MP4E -c copy -start_number 3 -bitexact -f framecrc
        """);

    /// <summary>best_fit_ts, export_xmp and export_all of the mov demuxer.</summary>
    [Fact]
    public void MovOptions() => Run($"""
        crc|-best_fit_ts 1 -i fate:aac/sbr_edit_end.mp4 -c copy -bitexact -f framecrc
        crc|-best_fit_ts 1 -ss 1 -i fate:aac/sbr_edit_end.mp4 -c copy -bitexact -f framecrc
        crc|-best_fit_ts 1 -i fate:mov/aac-eld-dual-rate.mp4 -c copy -bitexact -f framecrc
        crc|-best_fit_ts 1 -i fate:mov/frag_overlap.mp4 -c copy -bitexact -f framecrc
        crc|-best_fit_ts 1 -i {Reference.Media("cli-bestfit.mp4", "-f lavfi -i sine=440:r=44100:d=2 -c:a aac -bsf:a setts=time_base=1/44100:prescale=1:ts=N*1025:duration=1025 -movie_timescale 44100 -bitexact")} -c copy -bitexact -f framecrc
        crc|-export_xmp 1 -i {Reference.Media("cli-xmp.mov", "-f lavfi -i sine=440:r=44100:d=0.1 -c:a pcm_s16be -metadata xmp=<x/> -metadata title=a -bitexact")} -bitexact -f ffmetadata
        crc|-export_all 1 -i {Reference.Media("cli-xmp.mov", "")} -bitexact -f ffmetadata
        """);

    /// <summary>How libavutil reads numbers, expressions, sizes, channel layouts and colours.</summary>
    [Fact]
    public void Values() => Run("""
        crc|-i MP4E -disposition:a 0x1 -bitexact -c copy -f framecrc
        crc|-i MP4E -disposition:a default+1k -bitexact -c copy -f framecrc
        crc|-i MP4E -frames:v -5 -bitexact -c copy -f framecrc
        crc|-i WAV -ch_layout FR+FL -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -ch_layout 0x604 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -ch_layout 03 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -ch_layout 9c -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -ch_layout FL+FL -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -ch_layout 2C -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -ar 0x1f40 -c:a pcm_s16le -bitexact -f framecrc
        crc|-display_rotation 45.5 -i MP4E -c:v rawvideo -frames:v 2 -noautorotate -an -bitexact -f framecrc
        crc|-display_rotation nan -i MP4E -frames:v 1 -an -c copy -bitexact -f framecrc
        crc|-i MP4E -aspect 0x10:9 -c copy -bitexact -f framecrc
        crc|-i MP4E -r 0x10 -an -c:v rawvideo -bitexact -f framecrc
        crc|-i MP4E -r 30000:1001 -an -c:v rawvideo -bitexact -f framecrc
        crc|-i MP4E -c:v mpeg4 -q:v -1k -an -threads 1 -frames:v 3 -bitexact -f framecrc
        """);

    /// <summary>-xerror stops at the first picture whose errors were concealed.</summary>
    [Fact]
    public void Damaged()
    {
        string m2v = Reference.Media("cli-bad.m2v", "-f lavfi -i testsrc2=s=64x48:d=1 -c:v mpeg2video -threads 1 -bsf:v noise=amount=150 -bitexact");
        string mp4 = Reference.Media("cli-bad.mkv", "-f lavfi -i testsrc2=s=64x48:d=1 -c:v mpeg4 -threads 1 -bsf:v noise=amount=150 -bitexact");
        foreach (string f in (string[])[m2v, mp4])
            Run($"crc|-xerror -threads 1 -idct simple -i {f} -c:v rawvideo -threads 1 -bitexact -f null");
    }

    /// <summary>Parameters that change within a stream: aspect ratio, channels with their downmix levels, -reinit_filter.</summary>
    [Fact]
    public void Changes()
    {
        string pattern = "";
        foreach (int i in (int[])[0, 1, 2])
            pattern = Reference.Media($"cli-sar{i}.pcx", $"-f lavfi -i testsrc2=s=32x32:d=0.04 -vf setsar={(i == 0 ? 0 : i + 1)}/1 -c:v pcx").Replace("sar2", "sar%d");
        foreach (string e in (string[])["pcx", "dpx", "gif", "mpeg2video -g 1", "mpeg4 -g 1", "mjpeg", "exr"])
            Run($"crc|-i {pattern} -c:v {e} -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact -f framecrc");
        string mono = Reference.Media("cli-mono.ac3", "-f lavfi -i sine=440:r=44100:d=0.2 -ac 1 -c:a ac3 -cpuflags 0"), six = Reference.Media("cli-six.ac3", "-f lavfi -i sine=440:r=44100:d=0.2 -ac 6 -c:a ac3 -cpuflags 0");
        string both = Path.Combine(Path.GetDirectoryName(mono)!, "cli-mix.ac3");
        if (!File.Exists(both)) File.WriteAllBytes(both, [.. File.ReadAllBytes(mono), .. File.ReadAllBytes(six), .. File.ReadAllBytes(mono)]);
        Run($"""
            crc|-c:a ac3_fixed -i {both} -c:a pcm_s16le -bitexact -f framecrc
            crc|-c:a ac3_fixed -i {both} -filter_complex asplit[a][b] -map [a] -map [b] -c:a pcm_s16le -bitexact -f framecrc
            crc|-c:a ac3_fixed -i {both} -af aresample=clev=0.1 -ac 2 -c:a pcm_s16le -bitexact -f framecrc
            crc|-reinit_filter 0 -c:a ac3_fixed -i {both} -c:a pcm_s16le -bitexact -f framecrc
            crc|-drop_changed 1 -c:a ac3_fixed -i {both} -c:a pcm_s16le -bitexact -f framecrc
            """);
    }

    /// <summary>Options of libswscale and libswresample go to the filters only when neither a codec nor a container has them.</summary>
    [Fact]
    public void FilterOptions() => Run("""
        crc|-i WAV -cutoff 0.5 -ar 32000 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -async:a 1 -ar 32000 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -async 1 -ar 32000 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4E -srcw 3 -s 100x80 -c:v rawvideo -bitexact -f framecrc
        crc|-i MP4E -an -frames:v 2 -sws_flags area -sws_flags +accurate_rnd+bitexact -s 100x80 -c:v rawvideo -bitexact -f framecrc
        crc|-i MP4E -an -frames:v 2 -sws_flags:v area -s 100x80 -c:v rawvideo -bitexact -f framecrc
        crc|-operating_point 1 -i MP4E -c copy -bitexact -f framecrc
        md5|-i MP4E -an -frames:v 2 -c:v bmp -bitexact -f avi
        md5|-i WAV -c:a flac -bitexact -f avi
        md5|-i MP4E -an -frames:v 2 -c:v ppm -b:v 300k -bitexact -f matroska
        """);

    /// <summary>"out+subcc" of the lavfi input: the closed captions of the frames as a subtitle stream.</summary>
    [Fact]
    public void LavfiCaptions() => Run($"""
        crc|-f lavfi -i movie={Reference.Fate("sub/Closedcaption_rollup.m2v")}[out0+subcc] -map 0:s -c copy -bitexact -f framecrc
        crc|-real_time 1 -f lavfi -i movie={Reference.Fate("sub/Closedcaption_rollup.m2v")}[out0+subcc] -map 0:s -c:s ass -bitexact -f framecrc
        crc|-f lavfi -i movie={Reference.Fate("sub/scte20.ts")}[out+subcc] -c:v rawvideo -bitexact -f framecrc
        crc|-f lavfi -i movie={Reference.Fate("sub/scte20.ts")}:nosuchformat -c:v rawvideo -bitexact -f framecrc
        crc|-f lavfi -i testsrc=s=32x32:d=0.1[out0+foo] -c:v rawvideo -bitexact -f framecrc
        crc|-f lavfi -i testsrc=s=32x32:d=0.1[out00];sine=d=0.1[out1+subcc] -c:v rawvideo -c:a pcm_s16le -bitexact -f framecrc
        """);

    /// <summary>A directory in place of the file of a filter: the exit status depends on how C opens it.</summary>
    [Theory]
    [InlineData("fsync=."), InlineData("fieldhint=."), InlineData("lut1d=."), InlineData("lut3d=."), InlineData("curves=psfile=."), InlineData("selectivecolor=psfile=."), InlineData("sendcmd=f=.")]
    [InlineData("psnr=stats_file=."), InlineData("metadata=print:file=."), InlineData("life=f=.[x];[in][x]overlay"), InlineData("crop=/w=.")]
    public void DirectoryForFilter(string filter) => Run($"crc|-i MP4E -an -vf {filter} -frames:v 2 -c:v rawvideo -bitexact -f framecrc");

    /// <summary>Codec options that are given to a file also reach the decoders that find the parameters of its streams.</summary>
    [Fact]
    public void OptionsForAnalysis() => Run("""
        crc|-flags2 ignorecrop -i fate:h264/h264_intra_first-small.ts -an -c copy -bitexact -f framecrc
        crc|-flags2:v ignorecrop -i fate:h264/h264_intra_first-small.ts -an -c copy -bitexact -f framecrc
        """);

    /// <summary>-readrate, -apad, -abort_on, -enc_time_base, -timestamp.</summary>
    [Fact]
    public void PaceAndPadding() => Run("""
        crc|-readrate 30 -readrate_initial_burst 1 -i WAV -bitexact -f framecrc
        crc|-readrate -1 -i WAV -bitexact -f framecrc
        crc|-readrate 30 -readrate_catchup 20 -i WAV -bitexact -f framecrc
        crc|-i YUV -i WAV -apad pad_dur=5 -shortest -c:v rawvideo -bitexact -f framecrc
        crc|-i YUV -i WAV -filter_complex [1:a]volume=1[x] -map 0:v -map [x] -apad whole_dur=1 -shortest -c:v rawvideo -bitexact -f framecrc
        crc|-i YUV -i WAV -apad x -shortest -c:v rawvideo -bitexact -f framecrc
        crc|-i YUV -i WAV -apad x -c:v rawvideo -bitexact -f framecrc
        crc|-i WAV -ss 50 -abort_on empty_output -bitexact -f framecrc
        crc|-i WAV -ss 50 -abort_on empty_output_stream -bitexact -f framecrc
        crc|-i WAV -abort_on empty_output+empty_output_stream -bitexact -f framecrc
        crc|-i WAV -abort_on foo -bitexact -f framecrc
        crc|-i YUV -c:v rawvideo -enc_time_base -1 -bitexact -f framecrc
        crc|-i YUV -c:v rawvideo -enc_time_base 1/0 -bitexact -f framecrc
        txt|-i WAV -timestamp 2020-01-02T03:04:05Z -bitexact -f ffmetadata
        crc|-i WAV -timestamp foo -bitexact -f framecrc
        crc|-i MP4E -an -c:v mpeg4 -threads 1 -pass 4 -bitexact -f framecrc
        md5|-i MP4E -an -frames:v 2 -c:v vc2 -threads 1 -strict -2 -bitexact -f matroska
        """);
}
