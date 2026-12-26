// Port of parts of libavcodec/{cbrt_tablegen.h,cbrt_tablegen_common.c,aacsbr_template.c,decode.c} for the fixed-point AAC decoder (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal partial class AacFixed
{
    private static readonly PS32 ff_cbrt_tab_fixed = CubeRoots();
    private static void ff_cbrt_tableinit_fixed() { }

    /// <summary>i^(4/3) in Q13, by the multiplications of the C code.</summary>
    private static PS32 CubeRoots()
    {
        const int Size = 1 << 13;
        var odd = new double[Size / 2]; // (2 * i + 1)^(4/3)
        Array.Fill(odd, 1);
        for (int idx = 1; idx < odd.Length; idx++)
        {
            if (odd[idx] != 1) continue;
            int i = 2 * idx + 1;
            double root = i * Math.Cbrt(i);
            for (long k = i; k < Size; k *= i)
            {
                for (long j = k >> 1; j < odd.Length; j += k) odd[j] *= root;
                if (idx >= 45) break;
            }
        }
        var t = PS32.New(Size);
        double cbrt2 = 2 * Math.Cbrt(2);
        for (int idx = odd.Length - 1; idx >= 0; idx--)
        {
            double v = odd[idx];
            for (int i = 2 * idx + 1; i < Size; i *= 2, v *= cbrt2) t[i] = (int)(uint)(long)Math.Round(v * 8192, MidpointRounding.ToEven);
        }
        return t;
    }

    /// <summary>Clears the fields before the transform contexts.</summary>
    private static void c2cs_reset_sbr(SpectralBandReplication s)
    {
        var (ana, anaFn, mdct, mdctFn, log) = (s.mdct_ana, s.mdct_ana_fn, s.mdct, s.mdct_fn, s.logctx);
        var dsp = new SBRDSPContext(); dsp.CopyFrom(s.dsp);
        var c = new AACSBRContext(); c.CopyFrom(s.c);
        s.Clear();
        (s.mdct_ana, s.mdct_ana_fn, s.mdct, s.mdct_fn, s.logctx) = (ana, anaFn, mdct, mdctFn, log);
        s.dsp.CopyFrom(dsp);
        s.c.CopyFrom(c);
    }

    /// <summary>"libfaac %d.%d", of which only the number of matches is used.</summary>
    private static new int sscanf(PS8 text, string format, ref int major, ref int minor)
    {
        var s = text.A.AsSpan(text.O);
        s = s[..Math.Max(0, s.IndexOf((byte)0))];
        if (!s.StartsWith("libfaac"u8)) return 0;
        s = s[7..].TrimStart(" \t\n\v\f\r"u8);
        if (!System.Buffers.Text.Utf8Parser.TryParse(s, out major, out int n)) return 0;
        return n < s.Length && s[n] == '.' && System.Buffers.Text.Utf8Parser.TryParse(s[(n + 1)..].TrimStart(" \t\n\v\f\r"u8), out minor, out _) ? 2 : 1;
    }

    private static int c2cs_params_differ(SpectrumParameters a, SpectrumParameters b) =>
        (a.bs_start_freq, a.bs_stop_freq, a.bs_xover_band, a.bs_freq_scale, a.bs_alter_scale, a.bs_noise_bands) ==
        (b.bs_start_freq, b.bs_stop_freq, b.bs_xover_band, b.bs_freq_scale, b.bs_alter_scale, b.bs_noise_bands) ? 0 : 1;

    private SpectralBandReplication? _sbrCopy;
    /// <summary>A copy of the state for ff_aac_sbr_repeat; valid until the next call.</summary>
    private SpectralBandReplication c2cs_copy_sbr(SpectralBandReplication s)
    {
        (_sbrCopy ??= new()).CopyFrom(s);
        return _sbrCopy;
    }

    // The probe of ambiguous_config_changed is another context of this decoder.
    private static new AVCodecContext avcodec_alloc_context3(AVCodec c) => new() { codec = c, codec_id = c.id, codec_type = c.type };
    private int avcodec_open2(AVCodecContext c, AVCodec? codec, AVDictionary? opts)
    {
        c.priv_data = new AACDecContext();
        AVOption.Apply(c.codec.options, c.priv_data, new CodecOptions());
        return ff_aac_decode_init_fixed(c);
    }
    private new void avcodec_flush_buffers(AVCodecContext c) => flush(c);
    private new void avcodec_free_context(ref AVCodecContext c)
    {
        if (c?.priv_data is not null) decode_close(c);
        c = null!;
    }
}
