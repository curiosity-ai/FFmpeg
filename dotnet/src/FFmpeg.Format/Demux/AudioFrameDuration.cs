// Port of av_get_exact_bits_per_sample, av_get_bits_per_sample and av_get_audio_frame_duration2 from libavcodec/utils.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format;

public static class AudioFrameDuration
{
    private static ReadOnlySpan<byte> ImaBlockSizes => [4, 12, 4, 20];
    private static ReadOnlySpan<byte> ImaBlockSamples => [16, 32, 8, 32];

    /// <summary>av_get_exact_bits_per_sample.</summary>
    public static int ExactBitsPerSample(CodecId id) => id switch
    {
        CodecId.Dfpwm => 1,
        CodecId._8svx_exp or CodecId._8svx_fib or CodecId.Adpcm_argo or CodecId.Adpcm_ct or CodecId.Adpcm_ima_alp or CodecId.Adpcm_ima_amv or
            CodecId.Adpcm_ima_apc or CodecId.Adpcm_ima_apm or CodecId.Adpcm_ima_ea_sead or CodecId.Adpcm_ima_magix or CodecId.Adpcm_ima_oki or CodecId.Adpcm_ima_ws or
            CodecId.Adpcm_ima_ssi or CodecId.Adpcm_g722 or CodecId.Adpcm_yamaha or CodecId.Adpcm_aica or CodecId.Adpcm_rhetorex => 4,
        CodecId.Dsd_lsbf or CodecId.Dsd_msbf or CodecId.Dsd_lsbf_planar or CodecId.Dsd_msbf_planar or CodecId.Pcm_alaw or CodecId.Pcm_mulaw or
            CodecId.Pcm_vidc or CodecId.Pcm_s8 or CodecId.Pcm_s8_planar or CodecId.Pcm_sga or CodecId.Pcm_u8 or CodecId.Sdx2_dpcm or
            CodecId.Cbd2_dpcm or CodecId.Derf_dpcm or CodecId.Wady_dpcm or CodecId.Adpcm_circus => 8,
        CodecId.Pcm_s16be or CodecId.Pcm_s16be_planar or CodecId.Pcm_s16le or CodecId.Pcm_s16le_planar or CodecId.Pcm_u16be or CodecId.Pcm_u16le => 16,
        CodecId.Pcm_s24daud or CodecId.Pcm_s24be or CodecId.Pcm_s24le or CodecId.Pcm_s24le_planar or CodecId.Pcm_u24be or CodecId.Pcm_u24le => 24,
        CodecId.Pcm_s32be or CodecId.Pcm_s32le or CodecId.Pcm_s32le_planar or CodecId.Pcm_u32be or CodecId.Pcm_u32le or CodecId.Pcm_f32be or
            CodecId.Pcm_f32le or CodecId.Pcm_f24le or CodecId.Pcm_f16le => 32,
        CodecId.Pcm_f64be or CodecId.Pcm_f64le or CodecId.Pcm_s64be or CodecId.Pcm_s64le => 64,
        _ => 0,
    };

    /// <summary>av_get_bits_per_sample.</summary>
    public static int BitsPerSample(CodecId id) => id switch
    {
        CodecId.Dfpwm => 1,
        CodecId.Adpcm_citrix or CodecId.Adpcm_sbpro_2 or CodecId.G728 => 2,
        CodecId.Adpcm_sbpro_3 => 3,
        CodecId.Adpcm_sbpro_4 or CodecId.Adpcm_ima_wav or CodecId.Adpcm_ima_xbox or CodecId.Adpcm_ima_qt or CodecId.Adpcm_swf or CodecId.Adpcm_ms => 4,
        _ => ExactBitsPerSample(id),
    };

    /// <summary>av_get_audio_frame_duration2: samples in a packet of the given size, 0 if unknown.</summary>
    public static int Get(CodecParameters p, int frameBytes) => Math.Max(0, Compute(p.CodecId, p.SampleRate, p.ChannelLayout.Channels, p.BlockAlign,
        p.CodecTag, p.BitsPerCodedSample, p.BitRate, p.ExtraData.Length > 0, p.FrameSize, frameBytes));

    /// <summary>Duration of whole blocks, or 0 when it does not fit in an int.</summary>
    private static int Blocks(int blocks, int samples) => blocks <= int.MaxValue / samples ? blocks * samples : 0;

    private static int Compute(CodecId id, int sr, int ch, int ba, uint tag, int bits, long bitrate, bool extradata, int frame_size, int frame_bytes)
    {
        int bps = ExactBitsPerSample(id);
        int framecount = (ba > 0 && frame_bytes / ba > 0) ? frame_bytes / ba : 1;

        /* codecs with an exact constant bits per sample */
        if (bps > 0 && ch > 0 && frame_bytes > 0 && ch < 32768 && bps < 32768)
            return (int)(frame_bytes * 8L / (bps * ch));
        bps = bits;

        /* codecs with a fixed packet duration */
        switch (id) {
        case CodecId.G729:
        case CodecId.Acelp_kelvin: {
            /* As in g729dec, only the 8 kbit/s format can group frames. */
            long block = (10 + (id == CodecId.Acelp_kelvin ? 1 : 0)) * (long)ch;
            if (block > 0 && frame_bytes > 0 && frame_bytes % block == 0)
                return Blocks((int)(frame_bytes / block), 2 * 40);
            break;
        }
        case CodecId.Gsm:
            return Blocks(Math.Max(1, frame_bytes / 33), 160);
        case CodecId.Gsm_ms:
            return Blocks(ba > 0 ? framecount : Math.Max(1, frame_bytes / 65),
                                   2 * 160);
        case CodecId.Adpcm_adx:    return   32;
        case CodecId.Adpcm_ima_qt:
            if (frame_bytes <= 0)
                return 64;
            return ch > 0 && frame_bytes % (34L * ch) == 0 ? Blocks((int)(frame_bytes / (34L * ch)), 64) : 0;
        case CodecId.Adpcm_ea_xas: return  128;
        case CodecId.Amr_nb:
        case CodecId.Evrc:
        case CodecId.Qcelp:
        case CodecId.Ra_288:       return  160;
        case CodecId.Amr_wb:       return  320;
        case CodecId.Mp1:          return  384;
        case CodecId.Atrac1:       return  512;
        case CodecId.Atrac9:
        case CodecId.Atrac3:
            if (framecount > int.MaxValue/1024)
                return 0;
            return 1024 * framecount;
        case CodecId.Atrac3p:      return 2048;
        case CodecId.Mp2:
        case CodecId.Musepack7:    return 1152;
        case CodecId.Ac3:          return 1536;
        case CodecId.Ftr:          return 1024;
        }

        if (sr > 0) {
            /* calc from sample rate */
            if (id == CodecId.Tta)
                return (int)(256L * sr / 245);
            else if (id == CodecId.Dst)
                return (int)(588L * sr / 44100);
            else if (id == CodecId.Binkaudio_dct) {
                if (sr / 22050 > 22)
                    return 0;
                return (480 << (sr / 22050));
            }

            if (id == CodecId.Mp3)
                return sr <= 24000 ? 576 : 1152;
        }

        if (ba > 0) {
            /* calc from block_align */
            if (id == CodecId.Sipr) {
                switch (ba) {
                case 20: return 160;
                case 19: return 144;
                case 29: return 288;
                case 37: return 480;
                }
            } else if (id == CodecId.Ilbc) {
                switch (ba) {
                case 38: return frame_bytes % ba != 0 ? 0 : Blocks(framecount, 160);
                case 50: return frame_bytes % ba != 0 ? 0 : Blocks(framecount, 240);
                }
            }
        }

        if (frame_bytes > 0) {
            /* calc from frame_bytes only */
            long d = long.MinValue;
            switch(id) {
            case CodecId.Truespeech : d = 240L * (frame_bytes / 32); break;
            case CodecId.Nellymoser : d = 256L * (frame_bytes / 64); break;
            case CodecId.Ra_144     : d = 160L * (frame_bytes / 20); break;
            case CodecId.Aptx       : d =   4L * (frame_bytes /  4); break;
            case CodecId.Aptx_hd    : d =   4L * (frame_bytes /  6); break;
            }
            if (d > long.MinValue)
                return ((int)d == d && d > 0) ? (int)d : 0;

            if (bps > 0) {
                /* calc from frame_bytes and bits_per_coded_sample */
                if (id == CodecId.Adpcm_g726 || id == CodecId.Adpcm_g726le)
                    return frame_bytes * 8 / bps;
            }

            if (ch > 0 && ch < int.MaxValue/16) {
                /* calc from frame_bytes and channels */
                switch (id) {
                case CodecId.Fastaudio:
                    return frame_bytes / (40 * ch) * 256;
                case CodecId.Adpcm_ima_moflex:
                    return (frame_bytes - 4 * ch) / (128 * ch) * 256;
                case CodecId.Adpcm_afc:
                    return frame_bytes / (9 * ch) * 16;
                case CodecId.Adpcm_n64:
                    frame_bytes /= 9 * ch;
                    if (frame_bytes > int.MaxValue / 16)
                        return 0;
                    return frame_bytes * 16;
                case CodecId.Adpcm_psx:
                case CodecId.Adpcm_dtk:
                    frame_bytes /= 16 * ch;
                    if (frame_bytes > int.MaxValue / 28)
                        return 0;
                    return frame_bytes * 28;
                case CodecId.Adpcm_psxc:
                    frame_bytes = (frame_bytes - 1) / ch;
                    if (frame_bytes > int.MaxValue / 2)
                        return 0;
                    return frame_bytes * 2;
                case CodecId.Adpcm_4xm:
                case CodecId.Adpcm_ima_acorn:
                case CodecId.Adpcm_ima_dat4:
                case CodecId.Adpcm_ima_iss:
                case CodecId.Adpcm_ima_pda:
                    return (frame_bytes - 4 * ch) * 2 / ch;
                case CodecId.Adpcm_ima_smjpeg:
                    return (frame_bytes - 4) * 2 / ch;
                case CodecId.Adpcm_ima_amv:
                    return (frame_bytes - 8) * 2;
                case CodecId.Adpcm_thp:
                case CodecId.Adpcm_thp_le:
                    if (extradata)
                        return (int)(frame_bytes * 14L / (8 * ch));
                    break;
                case CodecId.Adpcm_xa:
                    return (frame_bytes / 128) * 224 / ch;
                case CodecId.Interplay_dpcm:
                    return (frame_bytes - 6 - ch) / ch;
                case CodecId.Roq_dpcm:
                    return (frame_bytes - 8) / ch;
                case CodecId.Xan_dpcm:
                    return (frame_bytes - 2 * ch) / ch;
                case CodecId.Mace3:
                    return 3 * frame_bytes / ch;
                case CodecId.Mace6:
                    return 6 * frame_bytes / ch;
                case CodecId.Pcm_lxf:
                    return 2 * (frame_bytes / (5 * ch));
                case CodecId.Iac:
                case CodecId.Imc:
                    return 4 * frame_bytes / ch;
                }

                if (tag != 0) {
                    /* calc from frame_bytes, channels, and codec_tag */
                    if (id == CodecId.Sol_dpcm) {
                        if (tag == 3)
                            return frame_bytes / ch;
                        else
                            return frame_bytes * 2 / ch;
                    }
                }

                if (ba > 0) {
                    /* calc from frame_bytes, channels, and block_align */
                    int blocks = frame_bytes / ba, rem = frame_bytes % ba;
                    long tmp = 0;
                    switch (id) {
                    case CodecId.Adpcm_ima_xbox:
                        if (bps != 4)
                            return 0;
                        tmp = blocks * ((ba - 4 * ch) / (bps * ch) * 8);
                        break;
                    case CodecId.Adpcm_ima_wav: {
                        long group_size;
                        int group_samples;
                        if (bps < 2 || bps > 5 || ba < 4L * ch)
                            return 0;
                        group_size = (long)ImaBlockSizes[bps - 2] * ch;
                        group_samples = ImaBlockSamples[bps - 2];
                        tmp = blocks * (1 + (ba - 4L * ch) / group_size * group_samples);
                        if (rem >= 4L * ch)
                            tmp += 1 + (rem - 4L * ch) / group_size * group_samples;
                        break;
                    }
                    case CodecId.Adpcm_ima_dk3:
                        tmp = blocks * (((ba - 16L) * 2 / 3 * 4) / ch);
                        break;
                    case CodecId.Adpcm_ima_dk4:
                        tmp = blocks * (1 + (ba - 4L * ch) * 2 / ch);
                        break;
                    case CodecId.Adpcm_ima_rad:
                        tmp = blocks * ((ba - 4L * ch) * 2 / ch);
                        break;
                    case CodecId.Adpcm_ms:
                        if (ba < 7 * ch)
                            return 0;
                        tmp = blocks * (2 + (ba - 7L * ch) * 2L / ch);
                        if (rem >= 7L * ch)
                            tmp += 2 + (rem - 7L * ch) * 2 / ch;
                        break;
                    case CodecId.Adpcm_mtaf:
                        tmp = blocks * (ba - 16L) * 2 / ch;
                        break;
                    case CodecId.Adpcm_xmd:
                        tmp = blocks * 32;
                        break;
                    case CodecId.Adpcm_citrix:
                        if (bps != 2 || ch > 2 || ba < 4 * ch || (ch == 2 && ba % 8 != 0))
                            return 0;
                        tmp = blocks * (1L + (ba / ch - 4) * 4L);
                        break;
                    }
                    if (tmp != 0) {
                        if (tmp != (int)tmp)
                            return 0;
                        return (int)tmp;
                    }
                }

                if (bps > 0) {
                    /* calc from frame_bytes, channels, and bits_per_coded_sample */
                    switch (id) {
                    case CodecId.Pcm_dvd:
                        if(bps<4 || frame_bytes<3)
                            return 0;
                        return 2 * ((frame_bytes - 3) / ((bps * 2 / 8) * ch));
                    case CodecId.Pcm_bluray:
                        if(bps<4 || frame_bytes<4)
                            return 0;
                        return (frame_bytes - 4) / ((MathUtil.Align(ch, 2) * bps) / 8);
                    case CodecId.S302m:
                        return 2 * (frame_bytes / ((bps + 4) / 4)) / ch;
                    case CodecId.Pcm_pamf:
                        if (bps != 16 && bps != 20 && bps != 24)
                            return 0;
                        return frame_bytes / (MathUtil.Align(ch, 2) * (bps == 16 ? 2 : 3));
                    }
                }
            }
        }

        /* Fall back on using frame_size */
        if (frame_size > 1 && frame_bytes != 0)
            return frame_size;

        //For WMA we currently have no other means to calculate duration thus we
        //do it here by assuming CBR, which is true for all known cases.
        if (bitrate > 0 && frame_bytes > 0 && sr > 0 && ba > 1) {
            if (id == CodecId.Wmav1 || id == CodecId.Wmav2)
                return (int)(frame_bytes * 8L * sr / bitrate);
        }

        return 0;
    }
}
