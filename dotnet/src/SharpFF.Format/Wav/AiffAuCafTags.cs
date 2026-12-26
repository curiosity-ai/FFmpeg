// Port of the codec tag tables of libavformat/aiff.c, au.c and caf.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

internal static class AudioFileTags
{
    private static CodecTag T(CodecId id, string tag) => new(id, Bytes.Tag(tag));

    public static readonly CodecTag[] Aiff =
    [
        T(CodecId.Pcm_s16be, "NONE"), T(CodecId.Pcm_s8, "NONE"), T(CodecId.Pcm_u8, "raw "), T(CodecId.Pcm_s24be, "NONE"), T(CodecId.Pcm_s32be, "NONE"),
        T(CodecId.Pcm_f32be, "fl32"), T(CodecId.Pcm_f64be, "fl64"), T(CodecId.Pcm_alaw, "alaw"), T(CodecId.Pcm_mulaw, "ulaw"), T(CodecId.Pcm_s24be, "in24"),
        T(CodecId.Pcm_s32be, "in32"), T(CodecId.Mace3, "MAC3"), T(CodecId.Mace6, "MAC6"), T(CodecId.Gsm, "GSM "), T(CodecId.Adpcm_g722, "G722"),
        T(CodecId.Adpcm_g726le, "G726"), T(CodecId.G728, "G728"), T(CodecId.Pcm_s16be, "twos"), T(CodecId.Pcm_s16le, "sowt"), T(CodecId.Adpcm_ima_qt, "ima4"),
        T(CodecId.Qdmc, "QDMC"), T(CodecId.Qdm2, "QDM2"), T(CodecId.Qcelp, "Qclp"), T(CodecId.Cbd2_dpcm, "CBD2"), T(CodecId.Sdx2_dpcm, "SDX2"),
        T(CodecId.Adpcm_ima_ws, "ADP4"), T(CodecId.Adpcm_n64, "VAPC"),
    ];

    /// <summary>"7262" read as a big-endian number: the private tag for 2 bit G.726.</summary>
    public const uint AuG726Bits2 = 0x37323632;

    public static readonly CodecTag[] Au =
    [
        new(CodecId.Pcm_mulaw, 1), new(CodecId.Pcm_s8, 2), new(CodecId.Pcm_s16be, 3), new(CodecId.Pcm_s24be, 4), new(CodecId.Pcm_s32be, 5), new(CodecId.Pcm_f32be, 6),
        new(CodecId.Pcm_f64be, 7), new(CodecId.Adpcm_g726le, 23), new(CodecId.Adpcm_g722, 24), new(CodecId.Adpcm_g726le, 25), new(CodecId.Adpcm_g726le, 26),
        new(CodecId.Pcm_alaw, 27), new(CodecId.Adpcm_g726le, AuG726Bits2),
    ];

    private static CodecTag Ms(CodecId id, uint twocc) => new(id, 'm' | 's' << 8 | twocc << 24);

    public static readonly CodecTag[] Caf =
    [
        T(CodecId.Aac, "aac "), T(CodecId.Aac, "aacl"), T(CodecId.Ac3, "ac-3"), T(CodecId.Adpcm_ima_qt, "ima4"), Ms(CodecId.Adpcm_ima_wav, 17), Ms(CodecId.Adpcm_ms, 2),
        T(CodecId.Alac, "alac"), T(CodecId.Amr_nb, "samr"), T(CodecId.Amr_wb, "sawb"), T(CodecId.Gsm, "agsm"), Ms(CodecId.Gsm_ms, '1'), T(CodecId.Ilbc, "ilbc"),
        T(CodecId.Flac, "flac"), T(CodecId.Mace3, "MAC3"), T(CodecId.Mace6, "MAC6"), T(CodecId.Mp1, ".mp1"), T(CodecId.Mp2, ".mp2"), T(CodecId.Mp3, ".mp3"),
        Ms(CodecId.Mp3, 'U'), T(CodecId.Opus, "opus"), T(CodecId.Pcm_alaw, "alaw"), T(CodecId.Pcm_mulaw, "ulaw"), T(CodecId.Qcelp, "Qclp"), T(CodecId.Qdm2, "QDM2"),
        T(CodecId.Qdmc, "QDMC"), T(CodecId.Pcm_s8, "lpcm"), T(CodecId.Pcm_s16le, "lpcm"), T(CodecId.Pcm_s16be, "lpcm"), T(CodecId.Pcm_s24le, "lpcm"),
        T(CodecId.Pcm_s24be, "lpcm"), T(CodecId.Pcm_s32le, "lpcm"), T(CodecId.Pcm_s32be, "lpcm"), T(CodecId.Pcm_f32le, "lpcm"), T(CodecId.Pcm_f32be, "lpcm"),
        T(CodecId.Pcm_f64le, "lpcm"), T(CodecId.Pcm_f64be, "lpcm"),
    ];

    /// <summary>Text of an optional header chunk of <paramref name="size"/> bytes, bounded by the file size.</summary>
    public static byte[] ReadChunk(IOReader io, long size)
    {
        long left = io.Length >= 0 ? io.Length - io.Position : 1 << 24;
        var b = io.ReadBytes((int)Math.Clamp(size, 0, Math.Clamp(left, 0, 1 << 28)));
        io.Skip(size - b.Length);
        return b;
    }

    /// <summary>ff_mov_write_chan: a CoreAudio layout tag, or a bitmap of channels.</summary>
    public static void WriteChannels(IOWriter io, ulong mask)
    {
        uint tag = mask switch
        {
            0x4 => 100 << 16 | 1, 0x3 => 101 << 16 | 2, 0x103 => 131 << 16 | 3, 0x33 or 0x603 => 132 << 16 | 4, 0x7 => 113 << 16 | 3, 0x107 => 115 << 16 | 4,
            0x37 or 0x607 => 117 << 16 | 5, 0x3F or 0x60F => 121 << 16 | 6, 0x63F => 128 << 16 | 8, 0x6CF => 126 << 16 | 8, 0x6000003F => 130 << 16 | 8,
            0xB => 133 << 16 | 3, 0x10B => 134 << 16 | 4, 0x3B or 0x60B => 135 << 16 | 4, 0xF => 136 << 16 | 4, 0x10F => 137 << 16 | 5,
            _ => 0,
        };
        io.WriteU32BE(tag != 0 ? tag : 1 << 16);
        io.WriteU32BE(tag != 0 ? 0 : (uint)mask);
        io.WriteU32BE(0);
    }
}
