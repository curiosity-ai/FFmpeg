using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.GraphCompare;

namespace SharpFF.Tests;

/// <summary>Option values, commands and short inputs of audio filters, against C: the same samples, or an error from both.</summary>
public class AudioFilterReviewTests
{
    /// <summary>Two channels, 0.5 s, 44100 Hz.</summary>
    private const string Source = @"aevalsrc=0.4*sin(440*2*PI*t)+0.1*sin(3100*2*PI*t)*gte(mod(t\,0.2)\,0.1)|0.5*cos(300*2*PI*t)+0.3*sin(50*2*PI*t):d=0.5,";

    private static void Compare(string line) => Same("", line[0] == '!' ? line[1..] : Source + line, PcmOut);

    /// <summary>C refuses the graph and so does the port.</summary>
    private static void Refused(string line)
    {
        string graph = Source + line;
        var (code, _, _) = Reference.ExecTo("/dev/null", Path.Combine(Reference.RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", "-f", "lavfi", "-i", graph, "-f", "null", "-"]);
        Assert.True(code != 0, "C accepts " + line);
        int port;
        try { port = Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(["-v", "quiet", "-f", "lavfi", "-i", graph, "-f", "null", "-"])); }
        catch (SharpFF.Util.SharpFFException) { port = 1; }
        Assert.True(port != 0, "the port accepts " + line);
    }

    [Fact] public void ResampleOptions() => Run("""
        aresample=flags=res
        aresample=swr_flags=-res
        aresample=swr_flags=+res-res
        aresample=swr_flags=3
        aresample=48000:resampler=swr:precision=28:cheby=1
        aresample=48000:uchl=stereo
        aresample=48000:isr=8000:isf=s16:ichl=mono
        aresample=48000:osr=32000
        aresample=osr=32k
        aresample=osf=s16:dither_method=shibata:dither_scale=1/2
        aresample=ochl=mono:rmvol=max
        aresample=48000:filter_size=16.6
        aresample=48000:phase_shift=default
        aresample=48000:linear_interp=OFF:exact_rational=Enabled
        aresample=48000:first_pts=1k
        aformat=f=3:r=24000*2
        !aevalsrc=0.1*random(0)|0.2*random(1)|0.3*random(2):c=3.0:d=0.3,pan=2.1|c0=c0|c1=c1|c2=c2
        !aevalsrc=0.1*random(0)|0.2*random(1)|0.3*random(2):c=3c:d=0.3,aresample=uchl=2.1:ochl=stereo
        !aevalsrc=0.1*random(0)|0.2*random(1)|0.3*random(2):c=2.1:d=0.3,aresample=uchl=3.0:ochl=stereo
        """, Compare);

    [Fact] public void ResampleOptionsRefused() => Run("""
        aresample=swr_flags=foo
        aresample=48000:resampler=soxr
        aresample=48000:precision=10
        aresample=48000:uchl=2.1
        aresample=osf=foo
        aresample=osf=s16:dither_method=72
        aresample=osf=s16:dither_scale=-1
        aresample=48000:tsf=foo
        aresample=ochl=mono:clev=40
        aresample=48000:phase_shift=25
        aresample=48000:linear_interp=2
        aresample=48000:cutoff=1.5
        aresample=48000:filter_type=3
        aresample=48000:kaiser_beta=17
        aresample=48000:min_hard_comp=-1
        aresample=ochl=5.1:matrix_encoding=7
        """, Refused);

    [Fact] public void MixAndFade() => Run("""
        volume=precision=0:volume=0.3
        asendcmd=c='0.2 volume volume foo',volume=0.5
        asendcmd=c='0.2 volume precision 0;0.3 volume volume 0.2',volume=0.5
        afade=t=out:ss=1k:ns=5k:curve=max
        asendcmd=c='0.2 afade nb_samples 20000',afade=d=0.1
        asendcmd=c='0.2 afade ss 12000;0.3 afade type out',afade=d=0.4:st=0.1
        asendcmd=c='0.2 afade t 5;0.3 afade curve foo',afade=d=0.4
        !sine=d=0.3[a];sine=300:d=0.5[b];[a][b]amix=dropout_transition=0
        !sine=d=0.3[a];sine=300:d=0.5[b];sine=200:d=0.4[c];[a][b][c]amix=3:first:0
        !sine=d=0.3[a];sine=300:d=0.5[b];[a][b]amix=normalize=no:weights=
        aecho=0.8:0.9:1k|30: 0.4|0.5x
        atempo=max
        asendcmd=c='0.2 atempo tempo 200',atempo=0.9
        """, Compare);

    [Fact] public void MixAndFadeRefused() => Run("""
        volume=volume=max
        volume=replaygain_preamp=20
        afade=silence=2
        afade=curve=23
        aecho=2:0.9:0.03:0.4
        atempo=0.4
        loudnorm=I=-80
        loudnorm=print_format=3
        """, Refused);

    [Fact] public void BiquadCommands() => Run("""
        aformat=dblp,bass=gain=-0.9086
        aformat=s32,bass=gain=-0.9086:a=tdii
        asendcmd=c='0.2 allpass mix 0.3',allpass
        asendcmd=c='0.2 bass g 10;0.3 bass f 0;0.4 bass f 1000',bass
        asendcmd=c='0.1 bass g 10;0.2 bass f 0;0.3 bass mix 0.2',bass=g=5
        asendcmd=c='0.2 bass w 0;0.3 bass w 1;0.4 bass channels FL',bass=g=3
        asendcmd=c='0.2 lowpass f 1k;0.3 lowpass p 1;0.4 lowpass precision s16',lowpass=b=1000
        asendcmd=c='0.1 highpass t h;0.2 highpass w 100;0.3 highpass n 1',highpass=a=svf:r=s16
        asendcmd=c='0.1 biquad a1 -0.5;0.2 biquad b0 2',biquad=b0=1:a=latt
        lowpass=f=0:b=1000
        """, Compare);

    [Fact] public void BiquadRefused() => Run("""
        equalizer=f=1000000
        equalizer=t=6
        """, Refused);

    [Fact] public void CrusherCommands() => Run("""
        asendcmd=c='0.1 acrusher mix 0.2;0.3 acrusher samples 20',acrusher=lfo=1:lforange=50
        asendcmd=c='0.2 acrusher samples 30',acrusher=samples=5
        """, Compare);

    /// <summary>The text of a layout, parsed and written again; empty when it is refused.</summary>
    [Fact] public void LayoutStrings() => Run("""
        FL@left+FR@right
        FL+FR@x
        FL@+FR
        @a
        FL+
        FL++FR
        FR+FL
        FL@0123456789abcdefXYZ+FR
        2 channels (FL@a+FR)
        3 channels (FL+FR)
        2 channels (FL+FR)x
        ambisonic 1
        ambisonic 0x1
        ambisonic 1+FR+FL
        ambisonic 1+5.1
        ambisonic 1+FL@a+FR
        ambisonic 1+AMBI0
        AMBI0+AMBI1+AMBI2+AMBI3+FL+FR
        AMBI0+AMBI1+AMBI2+AMBI3+FR+FL
        AMBI1+AMBI0
        UNK+UNK+UNK+UNK+UNK+UNK+UNK+UNK+UNK
        UNSD+FL
        USR63
        USR0x10
        010
        0x3f
        6c
        9c
        6 c
        65c
        9C
        9 channels
        """, static line =>
    {
        var (code, output, _) = Reference.ExecAny(Path.Combine(Reference.RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", "-f", "lavfi", "-i", $"anullsrc=cl={line}:d=0.01", "-f", "framecrc", "-"]);
        string expected = code != 0 ? "" : System.Text.Encoding.UTF8.GetString(output).Split('\n').Single(static l => l.StartsWith("#channel_layout_name 0: "))[24..];
        Assert.Equal(expected, SharpFF.Util.ChannelLayout.TryParse(line, out var l) ? l.Describe() : "");
    });

    [Fact] public void LabelledChannels() => Run("""
        asplit[a][b];[a][b]join=channel_layout=FL@a+FL@b:map=0.1-@a|1.0-FL@b
        asplit[a][b];[a][b]join=channel_layout=BL@b+FL@a:map=0.1-@a
        """, Compare);
}
