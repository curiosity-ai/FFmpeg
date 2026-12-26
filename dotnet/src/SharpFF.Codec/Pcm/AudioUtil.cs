// Port of the audio helpers of libavcodec/utils.c (av_get_bits_per_sample, get_audio_frame_duration) (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

public static class AudioUtil
{
    private static ReadOnlySpan<byte> ImaBlockSizes => [4, 12, 4, 20];
    private static ReadOnlySpan<byte> ImaBlockSamples => [16, 32, 8, 32];

    /// <summary>av_get_exact_bits_per_sample: 0 when the codec has no constant exact sample size.</summary>
    public static int ExactBitsPerSample(CodecId id)
    {
        switch (id)
        {
            case CodecId.Dfpwm: return 1;
            case CodecId._8svx_exp or CodecId._8svx_fib or CodecId.Adpcm_argo or CodecId.Adpcm_ct or CodecId.Adpcm_ima_alp or CodecId.Adpcm_ima_amv
                or CodecId.Adpcm_ima_apc or CodecId.Adpcm_ima_apm or CodecId.Adpcm_ima_ea_sead or CodecId.Adpcm_ima_magix or CodecId.Adpcm_ima_oki
                or CodecId.Adpcm_ima_ws or CodecId.Adpcm_ima_ssi or CodecId.Adpcm_g722 or CodecId.Adpcm_yamaha or CodecId.Adpcm_aica or CodecId.Adpcm_rhetorex:
                return 4;
            case CodecId.Dsd_lsbf or CodecId.Dsd_msbf or CodecId.Dsd_lsbf_planar or CodecId.Dsd_msbf_planar or CodecId.Pcm_alaw or CodecId.Pcm_mulaw
                or CodecId.Pcm_vidc or CodecId.Pcm_s8 or CodecId.Pcm_s8_planar or CodecId.Pcm_sga or CodecId.Pcm_u8 or CodecId.Sdx2_dpcm
                or CodecId.Cbd2_dpcm or CodecId.Derf_dpcm or CodecId.Wady_dpcm or CodecId.Adpcm_circus:
                return 8;
            case CodecId.Pcm_s16be or CodecId.Pcm_s16be_planar or CodecId.Pcm_s16le or CodecId.Pcm_s16le_planar or CodecId.Pcm_u16be or CodecId.Pcm_u16le:
                return 16;
            case CodecId.Pcm_s24daud or CodecId.Pcm_s24be or CodecId.Pcm_s24le or CodecId.Pcm_s24le_planar or CodecId.Pcm_u24be or CodecId.Pcm_u24le:
                return 24;
            case CodecId.Pcm_s32be or CodecId.Pcm_s32le or CodecId.Pcm_s32le_planar or CodecId.Pcm_u32be or CodecId.Pcm_u32le or CodecId.Pcm_f32be
                or CodecId.Pcm_f32le or CodecId.Pcm_f24le or CodecId.Pcm_f16le:
                return 32;
            case CodecId.Pcm_f64be or CodecId.Pcm_f64le or CodecId.Pcm_s64be or CodecId.Pcm_s64le: return 64;
            default: return 0;
        }
    }

    /// <summary>av_get_bits_per_sample.</summary>
    public static int BitsPerSample(CodecId id) => id switch
    {
        CodecId.Adpcm_citrix or CodecId.Adpcm_sbpro_2 or CodecId.G728 => 2,
        CodecId.Adpcm_sbpro_3 => 3,
        CodecId.Adpcm_sbpro_4 or CodecId.Adpcm_ima_wav or CodecId.Adpcm_ima_xbox or CodecId.Adpcm_ima_qt or CodecId.Adpcm_swf or CodecId.Adpcm_ms => 4,
        _ => ExactBitsPerSample(id),
    };

    /// <summary>ff_get_pcm_codec_id. Bit n-1 of <paramref name="sflags"/> set = n-byte samples are signed.</summary>
    public static CodecId PcmCodecId(int bps, bool flt, bool be, int sflags)
    {
        if (bps is <= 0 or > 64) return CodecId.None;
        if (flt)
            return bps switch
            {
                32 => be ? CodecId.Pcm_f32be : CodecId.Pcm_f32le,
                64 => be ? CodecId.Pcm_f64be : CodecId.Pcm_f64le,
                _ => CodecId.None,
            };
        bps = (bps + 7) >> 3;
        if ((sflags & (1 << (bps - 1))) != 0)
            return bps switch
            {
                1 => CodecId.Pcm_s8,
                2 => be ? CodecId.Pcm_s16be : CodecId.Pcm_s16le,
                3 => be ? CodecId.Pcm_s24be : CodecId.Pcm_s24le,
                4 => be ? CodecId.Pcm_s32be : CodecId.Pcm_s32le,
                8 => be ? CodecId.Pcm_s64be : CodecId.Pcm_s64le,
                _ => CodecId.None,
            };
        return bps switch
        {
            1 => CodecId.Pcm_u8,
            2 => be ? CodecId.Pcm_u16be : CodecId.Pcm_u16le,
            3 => be ? CodecId.Pcm_u24be : CodecId.Pcm_u24le,
            4 => be ? CodecId.Pcm_u32be : CodecId.Pcm_u32le,
            _ => CodecId.None,
        };
    }

    /// <summary>av_get_audio_frame_duration2: samples in a packet of the given size, 0 if unknown.</summary>
    public static int FrameDuration(CodecParameters par, int frameBytes)
    {
        int d = FrameDuration(par.CodecId, par.SampleRate, par.ChannelLayout.Channels, par.BlockAlign, par.CodecTag, par.BitsPerCodedSample,
            par.BitRate, par.ExtraData.Length > 0, par.FrameSize, frameBytes);
        return Math.Max(0, d);
    }

    private static int Blocks(int blocks, int samples) => blocks <= int.MaxValue / samples ? blocks * samples : 0;

    private static int FrameDuration(CodecId id, int sr, int ch, int ba, uint tag, int bitsPerCodedSample, long bitrate, bool extradata, int frameSize, int bytes)
    {
        int bps = ExactBitsPerSample(id);
        int framecount = ba > 0 && bytes / ba > 0 ? bytes / ba : 1;

        // codecs with an exact constant bits per sample
        if (bps > 0 && ch > 0 && bytes > 0 && ch < 32768 && bps < 32768) return (int)(bytes * 8L / (bps * ch));
        bps = bitsPerCodedSample;

        // codecs with a fixed packet duration
        switch (id)
        {
            case CodecId.G729 or CodecId.Acelp_kelvin:
                long block = (10 + (id == CodecId.Acelp_kelvin ? 1 : 0)) * (long)ch;
                if (block > 0 && bytes > 0 && bytes % block == 0) return Blocks((int)(bytes / block), 80);
                break;
            case CodecId.Gsm: return Blocks(Math.Max(1, bytes / 33), 160);
            case CodecId.Gsm_ms: return Blocks(ba > 0 ? framecount : Math.Max(1, bytes / 65), 320);
            case CodecId.Adpcm_adx: return 32;
            case CodecId.Adpcm_ima_qt:
                if (bytes <= 0) return 64;
                return ch > 0 && bytes % (34L * ch) == 0 ? Blocks((int)(bytes / (34L * ch)), 64) : 0;
            case CodecId.Adpcm_ea_xas: return 128;
            case CodecId.Amr_nb or CodecId.Evrc or CodecId.Qcelp or CodecId.Ra_288: return 160;
            case CodecId.Amr_wb: return 320;
            case CodecId.Mp1: return 384;
            case CodecId.Atrac1: return 512;
            case CodecId.Atrac9 or CodecId.Atrac3: return framecount > int.MaxValue / 1024 ? 0 : 1024 * framecount;
            case CodecId.Atrac3p: return 2048;
            case CodecId.Mp2 or CodecId.Musepack7: return 1152;
            case CodecId.Ac3: return 1536;
            case CodecId.Ftr: return 1024;
        }

        if (sr > 0)
        {
            // calc from sample rate
            if (id == CodecId.Tta) return (int)(256L * sr / 245);
            if (id == CodecId.Dst) return (int)(588L * sr / 44100);
            if (id == CodecId.Binkaudio_dct) return sr / 22050 > 22 ? 0 : 480 << (sr / 22050);
            if (id == CodecId.Mp3) return sr <= 24000 ? 576 : 1152;
        }

        if (ba > 0)
        {
            // calc from block_align
            if (id == CodecId.Sipr)
                switch (ba) { case 20: return 160; case 19: return 144; case 29: return 288; case 37: return 480; }
            else if (id == CodecId.Ilbc)
                switch (ba) { case 38: return bytes % ba != 0 ? 0 : Blocks(framecount, 160); case 50: return bytes % ba != 0 ? 0 : Blocks(framecount, 240); }
        }

        if (bytes > 0)
        {
            // calc from frame_bytes only
            long d = id switch
            {
                CodecId.Truespeech => 240L * (bytes / 32),
                CodecId.Nellymoser => 256L * (bytes / 64),
                CodecId.Ra_144 => 160L * (bytes / 20),
                CodecId.Aptx => 4L * (bytes / 4),
                CodecId.Aptx_hd => 4L * (bytes / 6),
                _ => long.MinValue,
            };
            if (d > long.MinValue) return (int)d == d && d > 0 ? (int)d : 0;

            if (bps > 0 && id is (CodecId.Adpcm_g726 or CodecId.Adpcm_g726le)) return bytes * 8 / bps;

            if (ch > 0 && ch < int.MaxValue / 16)
            {
                // calc from frame_bytes and channels
                switch (id)
                {
                    case CodecId.Fastaudio: return bytes / (40 * ch) * 256;
                    case CodecId.Adpcm_ima_moflex: return (bytes - 4 * ch) / (128 * ch) * 256;
                    case CodecId.Adpcm_afc: return bytes / (9 * ch) * 16;
                    case CodecId.Adpcm_n64: return Blocks(bytes / (9 * ch), 16);
                    case CodecId.Adpcm_psx or CodecId.Adpcm_dtk: return Blocks(bytes / (16 * ch), 28);
                    case CodecId.Adpcm_psxc: return Blocks((bytes - 1) / ch, 2);
                    case CodecId.Adpcm_4xm or CodecId.Adpcm_ima_acorn or CodecId.Adpcm_ima_dat4 or CodecId.Adpcm_ima_iss or CodecId.Adpcm_ima_pda:
                        return (bytes - 4 * ch) * 2 / ch;
                    case CodecId.Adpcm_ima_smjpeg: return (bytes - 4) * 2 / ch;
                    case CodecId.Adpcm_ima_amv: return (bytes - 8) * 2;
                    case CodecId.Adpcm_thp or CodecId.Adpcm_thp_le:
                        if (extradata) return (int)(bytes * 14L / (8 * ch));
                        break;
                    case CodecId.Adpcm_xa: return bytes / 128 * 224 / ch;
                    case CodecId.Interplay_dpcm: return (bytes - 6 - ch) / ch;
                    case CodecId.Roq_dpcm: return (bytes - 8) / ch;
                    case CodecId.Xan_dpcm: return (bytes - 2 * ch) / ch;
                    case CodecId.Mace3: return 3 * bytes / ch;
                    case CodecId.Mace6: return 6 * bytes / ch;
                    case CodecId.Pcm_lxf: return 2 * (bytes / (5 * ch));
                    case CodecId.Iac or CodecId.Imc: return 4 * bytes / ch;
                }

                if (tag != 0 && id == CodecId.Sol_dpcm) return tag == 3 ? bytes / ch : bytes * 2 / ch;

                if (ba > 0)
                {
                    // calc from frame_bytes, channels, and block_align
                    int blocks = bytes / ba, rem = bytes % ba;
                    long tmp = 0;
                    switch (id)
                    {
                        case CodecId.Adpcm_ima_xbox:
                            if (bps != 4) return 0;
                            tmp = blocks * ((ba - 4 * ch) / (bps * ch) * 8);
                            break;
                        case CodecId.Adpcm_ima_wav:
                            if (bps is < 2 or > 5 || ba < 4L * ch) return 0;
                            long groupSize = (long)ImaBlockSizes[bps - 2] * ch;
                            int groupSamples = ImaBlockSamples[bps - 2];
                            tmp = blocks * (1 + (ba - 4L * ch) / groupSize * groupSamples);
                            if (rem >= 4L * ch) tmp += 1 + (rem - 4L * ch) / groupSize * groupSamples;
                            break;
                        case CodecId.Adpcm_ima_dk3: tmp = blocks * ((ba - 16L) * 2 / 3 * 4 / ch); break;
                        case CodecId.Adpcm_ima_dk4: tmp = blocks * (1 + (ba - 4L * ch) * 2 / ch); break;
                        case CodecId.Adpcm_ima_rad: tmp = blocks * ((ba - 4L * ch) * 2 / ch); break;
                        case CodecId.Adpcm_ms:
                            if (ba < 7 * ch) return 0;
                            tmp = blocks * (2 + (ba - 7L * ch) * 2L / ch);
                            if (rem >= 7L * ch) tmp += 2 + (rem - 7L * ch) * 2 / ch;
                            break;
                        case CodecId.Adpcm_mtaf: tmp = blocks * (ba - 16L) * 2 / ch; break;
                        case CodecId.Adpcm_xmd: tmp = blocks * 32; break;
                        case CodecId.Adpcm_citrix:
                            if (bps != 2 || ch > 2 || ba < 4 * ch || (ch == 2 && ba % 8 != 0)) return 0;
                            tmp = blocks * (1L + (ba / ch - 4) * 4L);
                            break;
                    }
                    if (tmp != 0) return tmp != (int)tmp ? 0 : (int)tmp;
                }

                if (bps > 0)
                {
                    // calc from frame_bytes, channels, and bits_per_coded_sample
                    switch (id)
                    {
                        case CodecId.Pcm_dvd: return bps < 4 || bytes < 3 ? 0 : 2 * ((bytes - 3) / (bps * 2 / 8 * ch));
                        case CodecId.Pcm_bluray: return bps < 4 || bytes < 4 ? 0 : (bytes - 4) / (MathUtil.Align(ch, 2) * bps / 8);
                        case CodecId.S302m: return 2 * (bytes / ((bps + 4) / 4)) / ch;
                        case CodecId.Pcm_pamf: return bps is not (16 or 20 or 24) ? 0 : bytes / (MathUtil.Align(ch, 2) * (bps == 16 ? 2 : 3));
                    }
                }
            }
        }

        if (frameSize > 1 && bytes != 0) return frameSize;

        // WMA: assume CBR
        if (bitrate > 0 && bytes > 0 && sr > 0 && ba > 1 && id is (CodecId.Wmav1 or CodecId.Wmav2))
            return (int)(bytes * 8L * sr / bitrate);
        return 0;
    }

    /// <summary>-b:a with the usual k and M suffixes; AVCodecContext.bit_rate defaults to 128000.</summary>
    public static long BitRateOption(CodecOptions o, long def = 128000)
    {
        if (!o.TryGetValue("b", out var s) || s.Length == 0) return def;
        double mul = s[^1] switch { 'k' or 'K' => 1e3, 'M' => 1e6, _ => 1 };
        return double.TryParse(mul > 1 ? s[..^1] : s, System.Globalization.CultureInfo.InvariantCulture, out double v) ? (long)(v * mul) : def;
    }
}
