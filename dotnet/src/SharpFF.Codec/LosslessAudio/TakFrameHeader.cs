// Port of libavcodec/tak.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>Header of a TAK frame with the stream information that some frames repeat (TAKStreamInfo).</summary>
internal sealed class TakFrameHeader
{
    public const int MonoStereo = 2, MultiChannel = 4;

    public int Codec, DataType, SampleRate, BitsPerSample, FrameSamples, LastFrameSamples;
    /// <summary>The number in the header; the channel mask can have fewer.</summary>
    public int DeclaredChannels;
    public ulong ChannelMask;
    public bool HasInfo;

    public int Samples => LastFrameSamples != 0 ? LastFrameSamples : FrameSamples;
    public int Channels => ChannelMask != 0 ? BitOperations.PopCount(ChannelMask) : DeclaredChannels;

    private static ReadOnlySpan<byte> SpeakerBit => [255, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17];
    private static ReadOnlySpan<ushort> Durations => [3, 4, 6, 8, 4096, 8192, 16384, 512, 1024, 2048];

    /// <summary>ff_tak_decode_frame_header. Null if it is valid, else the error; fields read before that are kept.</summary>
    public string? Read(ref BitReaderLE br)
    {
        if (br.Read(16) != 0xA0FF) return "missing sync id";
        uint flags = br.Read(3);
        HasInfo = (flags & 2) != 0;
        br.Skip(21); // frame number
        LastFrameSamples = 0;
        if ((flags & 1) != 0)
        {
            LastFrameSamples = (int)br.Read(14) + 1;
            br.Skip(2);
        }
        if (HasInfo)
        {
            if (!ReadStreamInfo(ref br)) return "invalid frame size";
            if (br.Read(6) != 0) br.Skip(25);
            br.AlignToByte();
        }
        if ((flags & 4) != 0) return "frame with metadata";
        if (br.BitsLeft < 24) return "header is cut off";
        br.Skip(24);
        return null;
    }

    private bool ReadStreamInfo(ref BitReaderLE br)
    {
        Codec = (int)br.Read(6);
        br.Skip(4);
        int duration = (int)br.Read(4);
        br.Skip(35);
        DataType = (int)br.Read(3);
        SampleRate = (int)br.Read(18) + 6000;
        BitsPerSample = (int)br.Read(5) + 8;
        DeclaredChannels = (int)br.Read(4) + 1;
        ChannelMask = 0;
        if (br.ReadBit())
        {
            br.Skip(5);
            if (br.ReadBit())
                for (int i = 0; i < DeclaredChannels; i++)
                {
                    int speaker = (int)br.Read(6);
                    if (speaker > 0 && speaker < SpeakerBit.Length) ChannelMask |= 1ul << SpeakerBit[speaker];
                }
        }
        if (duration >= Durations.Length) return false;
        int samples = Durations[duration], quarter = SampleRate * 8 >> 5;
        if (duration < 4) samples = SampleRate * samples >> 5;
        if (samples <= 0 || samples > (duration < 4 ? 16384 : quarter)) return false;
        FrameSamples = samples;
        return true;
    }

    /// <summary>ff_tak_check_crc: the last three bytes are the checksum of the others.</summary>
    public static bool CheckCrc(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && Crc.Crc24Ieee.Update(0xCE04B7, data[..^3]) == (uint)(data[^3] << 16 | data[^2] << 8 | data[^1]);
}
