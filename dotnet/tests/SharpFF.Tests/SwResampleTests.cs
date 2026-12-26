using SharpFF.SwResample;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>libswresample against the reference tool. The conversions run through the tool, and once through the API.</summary>
public class SwResampleTests
{
    /// <summary>Output formats with the encoder that takes exactly this format.</summary>
    private static readonly (string Format, string Codec)[] s_formats =
    [
        ("u8", "pcm_u8"), ("s16", "pcm_s16le"), ("s32", "pcm_s32le"), ("flt", "pcm_f32le"), ("dbl", "pcm_f64le"), ("s64", "pcm_s64le"),
        ("u8p", "pcm_s8_planar"), ("s16p", "pcm_s16le_planar"), ("s32p", "pcm_s32le_planar"),
    ];

    /// <summary>Every interleaved input format to every output format.</summary>
    [Theory]
    [InlineData("pcm_u8"), InlineData("pcm_s16le"), InlineData("pcm_s32le"), InlineData("pcm_f32le"), InlineData("pcm_f64le")]
    public void Formats(string codec)
    {
        foreach (int ch in (int[])[1, 2, 6])
            foreach (var (to, encoder) in s_formats)
                AssertSame(PcmTests.Wav(codec, ch), $"-af aresample=osf={to} -c:a {encoder} -f framemd5");
    }

    [Theory]
    [InlineData(8000), InlineData(11025), InlineData(22050), InlineData(48000), InlineData(96000), InlineData(192000), InlineData(44099)]
    public void Rates(int rate)
    {
        foreach (string codec in (string[])["pcm_s16le", "pcm_s32le", "pcm_f32le", "pcm_f64le"])
            foreach (int ch in (int[])[1, 2, 6])
                AssertSame(PcmTests.Wav(codec, ch), $"-ar {rate} -c:a {codec} -f framemd5");
    }

    [Theory]
    [InlineData("mono"), InlineData("stereo"), InlineData("2.1"), InlineData("quad"), InlineData("5.0"), InlineData("5.1"), InlineData("6.1"), InlineData("7.1"), InlineData("7.1.4")]
    public void Layouts(string layout)
    {
        foreach (int ch in (int[])[1, 2, 6])
            foreach (string codec in (string[])["pcm_s16le", "pcm_f32le"])
                AssertSame(PcmTests.Wav(codec, ch), $"-channel_layout {layout} -c:a {codec} -f framemd5");
    }

    [Theory]
    [InlineData("48000:filter_size=16"), InlineData("48000:phase_shift=8:linear_interp=1"), InlineData("48000:exact_rational=0"), InlineData("32000:filter_type=cubic")]
    [InlineData("32000:filter_type=blackman_nuttall:cutoff=0.8"), InlineData("48000:tsf=fltp"), InlineData("48000:tsf=dblp"), InlineData("48000:async=1000"), InlineData("48000:first_pts=500")]
    [InlineData("48000:osf=s16:dither_method=rectangular"), InlineData("44100:osf=s16:dither_method=triangular_hp"), InlineData("44100:osf=s16:dither_method=shibata")]
    public void Options(string options) => AssertSame(PcmTests.Wav("pcm_s32le", 2), $"-af aresample={options} -f framemd5");

    /// <summary>The API in chunks of odd sizes, including empty output and the flush.</summary>
    [Fact]
    public void Api()
    {
        string src = PcmTests.Wav("pcm_s16le", 2);
        byte[] pcm = Ref(src, "-f s16le"), want = Ref(src, "-ar 48000 -ac 1 -c:a pcm_f32le -f f32le");
        using var r = new Resampler(ChannelLayout.Stereo, SampleFormat.S16, 44100, ChannelLayout.Mono, SampleFormat.Flt, 48000, null);
        using var input = new Frame();
        using var output = new Frame();
        var got = new MemoryStream();
        for (int pos = 0, k = 0; pos < pcm.Length; k++)
        {
            int n = Math.Min(1 + k * 37 % 700, (pcm.Length - pos) / 4);
            input.AllocAudio(SampleFormat.S16, ChannelLayout.Stereo, n, 44100);
            pcm.AsSpan(pos, n * 4).CopyTo(input.AudioData(0));
            pos += n * 4;
            r.Convert(input, output);
            Take();
        }
        while (true)
        {
            r.Convert(null, output);
            if (output.SampleCount == 0) break;
            Take();
        }
        Assert.Equal(want, got.ToArray());

        void Take()
        {
            if (output.SampleCount > 0) got.Write(output.AudioData(0));
            output.Unref();
        }
    }
}
