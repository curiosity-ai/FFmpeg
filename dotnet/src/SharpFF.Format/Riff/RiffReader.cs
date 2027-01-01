// Port of libavformat/riffdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Riff;

/// <summary>Readers for the structures shared by WAV, AVI, ASF, Matroska and QuickTime.</summary>
public static class RiffReader
{
    /// <summary>Last 12 bytes of KSDATAFORMAT_SUBTYPE_xxx GUIDs that embed a wFormatTag.</summary>
    private static ReadOnlySpan<byte> MediaSubtypeBase => [0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];
    private static ReadOnlySpan<byte> AmbisonicBase => [0x21, 0x07, 0xD3, 0x11, 0x86, 0x44, 0xC8, 0xC1, 0xCA, 0x00, 0x00, 0x00];
    private static ReadOnlySpan<byte> BrokenBase => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA];

    /// <summary>ff_get_wav_header on a memory block (e.g. Matroska CodecPrivate).</summary>
    public static void ReadWavHeader(byte[] data, CodecParameters par)
    {
        using var io = new IOReader(new MemoryStream(data), Math.Max(data.Length, 16));
        ReadWavHeader(io, par, data.Length);
    }

    /// <summary>
    /// ff_get_wav_header: parses WAVEFORMAT / PCMWAVEFORMAT / WAVEFORMATEX / WAVEFORMATEXTENSIBLE of <paramref name="size"/> bytes,
    /// setting codec id and tag, layout, rate, block align, bit rate, bits per sample and extradata.
    /// </summary>
    public static void ReadWavHeader(IOReader io, CodecParameters par, long size, bool bigEndian = false)
    {
        if (size < 14) throw SharpFFException.InvalidData("wav header size < 14");
        if (size > int.MaxValue) throw SharpFFException.InvalidData("invalid wav header size");
        par.ChannelLayout = default;
        par.CodecType = MediaType.Audio;
        int U16() => bigEndian ? io.ReadU16BE() : io.ReadU16LE();
        uint U32() => bigEndian ? io.ReadU32BE() : io.ReadU32LE();

        int id = U16(), channels = 0;
        long bitrate = 0;
        if (bigEndian || id != 0x0165)
        {
            channels = U16();
            par.SampleRate = (int)U32();
            bitrate = U32() * 8L;
            par.BlockAlign = U16();
        }
        par.BitsPerCodedSample = size == 14 ? 8 : U16(); // 14: plain WAVEFORMAT
        if (id == 0xFFFE) par.CodecTag = 0;
        else
        {
            par.CodecTag = (uint)id;
            par.CodecId = RiffTags.GetWavId((uint)id, par.BitsPerCodedSample);
        }
        if (size >= 18 && id != 0x0165)
        {   // WAVEFORMATEX
            int cbSize = U16();
            size -= 18;
            cbSize = (int)Math.Min(size, cbSize);
            if (cbSize >= 22 && id == 0xFFFE)
            {
                ReadExtensible(io, par, bigEndian);
                cbSize -= 22;
                size -= 22;
            }
            else if (cbSize >= 12 && id == 0x1610)
            {   // HEAACWAVEFORMAT
                if (bigEndian) throw SharpFFException.NotSupported("HEAACWAVEFORMAT support for RIFX files");
                if (io.ReadU16LE() == 3) par.CodecId = CodecId.Aac_latm;
                io.Skip(2);
                int structType = io.ReadU16LE();
                if (structType != 0) throw SharpFFException.NotSupported($"HEAACWAVEINFO wStructType \"{structType}\"");
                io.Skip(6);
                cbSize -= 12;
                size -= 12;
            }
            if (cbSize > 0)
            {
                par.ExtraData = ReadExtraData(io, cbSize);
                size -= cbSize;
            }
            if (size > 0) io.Skip(size); // garbage at the end of the chunk
        }
        else if (id == 0x0165 && size >= 32)
        {
            size -= 4;
            var ex = par.ExtraData = ReadExtraData(io, (int)size);
            int streams = BinaryPrimitives.ReadUInt16LittleEndian(ex.AsSpan(4));
            par.SampleRate = BinaryPrimitives.ReadInt32LittleEndian(ex.AsSpan(12));
            channels = 0;
            bitrate = 0;
            if (size < 8 + streams * 20) throw SharpFFException.InvalidData("invalid XMA1 header");
            for (int i = 0; i < streams; i++) channels += ex[8 + i * 20 + 17];
        }
        par.BitRate = bitrate;
        if (par.SampleRate <= 0) throw SharpFFException.InvalidData($"Invalid sample rate: {par.SampleRate}");
        if (par.CodecId == CodecId.Aac_latm)
        {   // channels and sample_rate are those prior to applying SBR and/or PS
            channels = 0;
            par.SampleRate = 0;
        }
        if (par.CodecId == CodecId.Adpcm_g726 && par.SampleRate != 0) par.BitsPerCodedSample = (int)(par.BitRate / par.SampleRate);
        if (par.CodecId == CodecId.Adpcm_rhetorex && par.BitsPerCodedSample == 3) par.SampleRate = (int)(par.SampleRate * 3L / 4);
        // ignore the WAVEFORMATEXTENSIBLE layout if different from the channel count
        if (channels != par.ChannelLayout.Channels) par.ChannelLayout = ChannelLayout.Unspecified(channels);

        long expected = ComputeBitRate(par);
        if (expected != 0 && par.BitRate / 8 != expected / 8)
        {
            Log.Warn($"nAvgBytesPerSec {par.BitRate / 8} inconsistent with other fields (expected {expected / 8}), overriding.");
            par.BitRate = expected;
        }
        if (bigEndian)
            par.CodecId = par.CodecId switch
            {
                CodecId.Pcm_s16le => CodecId.Pcm_s16be, CodecId.Pcm_s24le => CodecId.Pcm_s24be, CodecId.Pcm_s32le => CodecId.Pcm_s32be,
                CodecId.Pcm_s64le => CodecId.Pcm_s64be, CodecId.Pcm_f32le => CodecId.Pcm_f32be, CodecId.Pcm_f64le => CodecId.Pcm_f64be, var c => c,
            };
    }

    /// <summary>ff_get_extradata: a short read is an error.</summary>
    public static byte[] ReadExtraData(IOReader io, int size)
    {
        var b = io.ReadBytes(size);
        return b.Length == size ? b : throw SharpFFException.InvalidData("truncated extradata");
    }

    private static void ReadExtensible(IOReader io, CodecParameters par, bool be)
    {
        int bps = be ? io.ReadU16BE() : io.ReadU16LE();
        if (bps != 0) par.BitsPerCodedSample = bps;
        uint mask = be ? io.ReadU32BE() : io.ReadU32LE();
        par.ChannelLayout = mask != 0 ? ChannelLayout.FromMask(mask) : default;
        Span<byte> guid = stackalloc byte[16];
        if (io.ReadExact(guid) != 16) guid.Clear();
        var tail = guid[4..];
        if (tail.SequenceEqual(AmbisonicBase) || tail.SequenceEqual(BrokenBase) || tail.SequenceEqual(MediaSubtypeBase))
        {
            par.CodecTag = be ? BinaryPrimitives.ReadUInt16BigEndian(guid) : BinaryPrimitives.ReadUInt32LittleEndian(guid);
            par.CodecId = RiffTags.GetWavId(par.CodecTag, par.BitsPerCodedSample);
        }
        else if ((par.CodecId = RiffTags.GetId(guid)) == CodecId.None) Log.Warn($"unknown subformat:{Convert.ToHexStringLower(guid)}");
    }

    private static long ComputeBitRate(CodecParameters par)
    {
        int ch = par.ChannelLayout.Channels;
        if (par.SampleRate <= 0 || par.BlockAlign <= 0 || ch <= 0) return 0;
        switch (par.CodecId)
        {
            case CodecId.Pcm_s8 or CodecId.Pcm_u8 or CodecId.Pcm_s16le or CodecId.Pcm_s16be or CodecId.Pcm_u16le or CodecId.Pcm_u16be or CodecId.Pcm_s24le
                or CodecId.Pcm_s24be or CodecId.Pcm_s32le or CodecId.Pcm_s32be or CodecId.Pcm_s64le or CodecId.Pcm_f32le or CodecId.Pcm_f64le
                or CodecId.Pcm_alaw or CodecId.Pcm_mulaw:
                int ba = (par.BitsPerCodedSample + 7) / 8 * ch;
                return par.BlockAlign != ba ? 0 : (long)par.SampleRate * ba * 8;
            case CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav:
                int fs = AudioUtil.FrameDuration(par, par.BlockAlign);
                return fs <= 0 ? 0 : 8L * par.SampleRate * par.BlockAlign / fs;
            default: return 0;
        }
    }

    /// <summary>ff_get_bmp_header: reads the 40 byte BITMAPINFOHEADER (no extradata). Returns biCompression, the raw codec tag.</summary>
    public static uint ReadBmpHeader(IOReader io, CodecParameters par, out uint size)
    {
        size = io.ReadU32LE();
        par.Width = (int)io.ReadU32LE();
        par.Height = (int)io.ReadU32LE();
        io.ReadU16LE(); // planes
        par.BitsPerCodedSample = io.ReadU16LE();
        uint tag = io.ReadU32LE();
        io.Skip(20); // image size, x/y pels per meter, colours used/important
        return tag;
    }

    /// <summary>
    /// ff_read_riff_info: reads the sub-chunks of a LIST INFO chunk under their native FourCC keys; call
    /// <see cref="RiffTags.ToGeneric"/> with <see cref="RiffTags.InfoConv"/> afterwards. False when the list is broken.
    /// </summary>
    public static bool ReadInfo(IOReader io, Dictionary<string, string> metadata, long size)
    {
        long end = io.Position + size, cur;
        while ((cur = io.Position) <= end - 8)
        {
            uint code = io.ReadU32LE();
            long len = io.ReadU32LE();
            if (io.Eof)
            {
                if (code == 0 && len == 0) return false;
                Log.Warn("INFO subchunk truncated");
                return false;
            }
            if (len > end || end - len < cur || len == uint.MaxValue)
            {
                io.Skip(-9);
                code = io.ReadU32LE();
                len = io.ReadU32LE();
                if (len > end || end - len < cur || len == uint.MaxValue)
                {
                    Log.Warn("too big INFO subchunk");
                    return false;
                }
            }
            len += len & 1;
            if (code == 0)
            {
                if (len != 0) io.Skip(len);
                else if (io.Eof) return false;
                continue;
            }
            long avail = io.Length >= 0 ? Math.Max(0, io.Length - io.Position) : 1 << 20;
            var value = new byte[Math.Min(len, avail)];
            int got = io.ReadExact(value);
            if (got != len) Log.Warn("premature end of file while reading INFO tag");
            Meta.Set(metadata, TagString(code), CString(value.AsSpan(0, got)));
        }
        return true;
    }

    internal static string TagString(uint t) => CString([(byte)t, (byte)(t >> 8), (byte)(t >> 16), (byte)(t >> 24)]);
    /// <summary>UTF-8 text up to the first NUL.</summary>
    internal static string CString(ReadOnlySpan<byte> b)
    {
        int z = b.IndexOf((byte)0);
        return Utf8Text.Decode(z < 0 ? b : b[..z]);
    }
}
