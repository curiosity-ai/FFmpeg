// Port of libavcodec/flac.c, flacdata.c and flac_parse.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>FLACStreaminfo.</summary>
public struct FlacStreamInfo
{
    public int SampleRate, Channels, Bps, MaxBlockSize, MaxFrameSize;
    public long Samples;
}

/// <summary>FLACFrameInfo.</summary>
public struct FlacFrameInfo
{
    public int SampleRate, Channels, Bps, BlockSize;
    /// <summary>0 independent, 1 left/side, 2 right/side, 3 mid/side.</summary>
    public int ChMode;
    public long FrameOrSampleNum;
    public bool IsVarSize;
}

public static class Flac
{
    public const int StreamInfoSize = 34, MaxChannels = 8, MinBlockSize = 16, MaxBlockSize = 65535, MinFrameSize = 10;
    public const int IndependentMode = 0, LeftSide = 1, RightSide = 2, MidSide = 3;

    public static ReadOnlySpan<int> SampleRates => [0, 88200, 176400, 192000, 8000, 16000, 22050, 24000, 32000, 44100, 48000, 96000, 0, 0, 0, 0];
    public static ReadOnlySpan<int> BlockSizes => [0, 192, 576, 1152, 2304, 4608, 0, 0, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768];
    private static ReadOnlySpan<byte> SampleSizes => [0, 8, 12, 0, 16, 20, 24, 32];
    private static readonly ChannelLayout[] s_layouts =
    [
        ChannelLayout.Mono, ChannelLayout.Stereo, ChannelLayout.FromMask(0x7), ChannelLayout.FromMask(0x33),
        ChannelLayout.FromMask(0x607), ChannelLayout.FromMask(0x60F), ChannelLayout.FromMask(0x70F), ChannelLayout.FromMask(0x63F),
    ];

    /// <summary>ff_flac_set_channel_layout.</summary>
    public static void SetChannelLayout(CodecParameters par, int channels)
    {
        if (channels == par.ChannelLayout.Channels && par.ChannelLayout.Order != ChannelOrder.Unspecified) return;
        par.ChannelLayout = s_layouts[channels - 1];
    }

    /// <summary>
    /// ff_flac_decode_frame_header. <paramref name="data"/> starts at the frame header and must stay readable (padding included);
    /// returns null on success or the reason of failure. headerBytes includes the CRC-8.
    /// </summary>
    public static string? DecodeFrameHeader(ReadOnlySpan<byte> data, out FlacFrameInfo fi, out int headerBytes)
    {
        fi = default;
        headerBytes = 0;
        if (data.Length < 16) return "invalid sync code";
        if ((data[0] << 8 | data[1] & 0xFE) != 0xFFF8) return "invalid sync code";
        fi.IsVarSize = (data[1] & 1) != 0;
        int bsCode = data[2] >> 4, srCode = data[2] & 15, mode = data[3] >> 4;
        if (mode < MaxChannels) (fi.Channels, fi.ChMode) = (mode + 1, IndependentMode);
        else if (mode < MaxChannels + MidSide) (fi.Channels, fi.ChMode) = (2, mode - (MaxChannels - 1));
        else return "invalid channel mode";
        int bpsCode = data[3] >> 1 & 7;
        if (bpsCode == 3) return "invalid sample size code";
        fi.Bps = SampleSizes[bpsCode];
        if ((data[3] & 1) != 0) return "broken stream, invalid padding";

        // GET_UTF8
        int p = 4;
        long val = data[p++];
        long top = (val & 128) >> 1;
        if ((val & 0xC0) == 0x80 || val >= 0xFE) return "sample/frame number invalid";
        while ((val & top) != 0)
        {
            uint tmp = (byte)(data[p++] - 128);
            if (tmp >> 6 != 0) return "sample/frame number invalid";
            val = (val << 6) + tmp;
            top = (uint)(top << 5);
        }
        val &= (uint)((uint)top << 1) - 1;
        fi.FrameOrSampleNum = val;

        if (bsCode == 0) return "reserved blocksize code: 0";
        if (bsCode == 6) fi.BlockSize = data[p++] + 1;
        else if (bsCode == 7) { fi.BlockSize = BinaryPrimitives.ReadUInt16BigEndian(data[p..]) + 1; p += 2; }
        else fi.BlockSize = BlockSizes[bsCode];

        if (srCode < 12) fi.SampleRate = SampleRates[srCode];
        else if (srCode == 12) fi.SampleRate = data[p++] * 1000;
        else if (srCode == 15) return "illegal sample rate code 15";
        else
        {
            fi.SampleRate = BinaryPrimitives.ReadUInt16BigEndian(data[p..]) * (srCode == 14 ? 10 : 1);
            p += 2;
        }
        p++;
        if (Crc.Crc8Atm.Update(0, data[..p]) != 0) return "header crc mismatch";
        headerBytes = p;
        return null;
    }

    /// <summary>ff_flac_is_extradata_valid: returns the 34 byte STREAMINFO or empty.</summary>
    public static ReadOnlySpan<byte> FindStreamInfo(ReadOnlySpan<byte> extra)
    {
        if (extra.Length < StreamInfoSize) return default;
        if (!extra.StartsWith("fLaC"u8)) return extra[..StreamInfoSize];
        return extra.Length < 8 + StreamInfoSize ? default : extra.Slice(8, StreamInfoSize);
    }

    /// <summary>ff_flac_parse_streaminfo; also updates rate, raw bit depth and layout in <paramref name="par"/>.</summary>
    public static FlacStreamInfo ParseStreamInfo(CodecParameters par, ReadOnlySpan<byte> b)
    {
        var s = new FlacStreamInfo { MaxBlockSize = b[2] << 8 | b[3] };
        if (s.MaxBlockSize < MinBlockSize) throw SharpFFException.InvalidData($"invalid max blocksize: {s.MaxBlockSize}");
        s.MaxFrameSize = b[7] << 16 | b[8] << 8 | b[9];
        ulong v = BinaryPrimitives.ReadUInt64BigEndian(b[10..]);
        s.SampleRate = (int)(v >> 44);
        s.Channels = (int)(v >> 41 & 7) + 1;
        s.Bps = (int)(v >> 36 & 31) + 1;
        if (s.Bps < 4) throw SharpFFException.InvalidData($"invalid bps: {s.Bps}");
        s.Samples = (long)(v & 0xFFFFFFFFF);
        par.SampleRate = s.SampleRate;
        par.BitsPerRawSample = s.Bps;
        SetChannelLayout(par, s.Channels);
        return s;
    }
}
