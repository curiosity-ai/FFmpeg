// Port of libavformat/adtsenc.c (header part) and libavcodec/mpeg4audio_copy_pce.h (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

/// <summary>Writes ADTS headers for raw AAC frames described by an AudioSpecificConfig.</summary>
internal sealed class AdtsHeader
{
    public const int Size = 7;
    private const int MaxFrameBytes = (1 << 14) - 1;

    private readonly uint _objectType, _rateIndex, _channels;
    private byte[] _pce = [];

    public AdtsHeader(byte[] config)
    {
        var gb = new BitReader(config);
        int type = ObjectType(ref gb);
        _rateIndex = SampleRate(ref gb);
        _channels = gb.Read(4);
        if (_channels > 14) throw SharpFFException.InvalidData("Invalid chan_config");
        if (type == 5 || type == 29 && !((gb.Peek(3) & 3) != 0 && (gb.Peek(9) & 0x3F) == 0))
        {
            SampleRate(ref gb);
            type = ObjectType(ref gb);
        }
        _objectType = (uint)type - 1;
        if (_objectType > 3) throw SharpFFException.InvalidData($"MPEG-4 AOT {type} is not allowed in ADTS");
        if (_rateIndex == 15) throw SharpFFException.InvalidData("Escape sample rate index illegal in ADTS");
        if (_channels > 7) throw SharpFFException.InvalidData("channelConfiguration > 7 is not supported in ADTS");
        if (gb.ReadBit()) throw SharpFFException.InvalidData("960/120 MDCT window is not allowed in ADTS");
        if (gb.ReadBit()) throw SharpFFException.InvalidData("Scalable configurations are not allowed in ADTS");
        if (gb.ReadBit()) throw SharpFFException.InvalidData("Extension flag is not allowed in ADTS");
        if (_channels == 0) _pce = CopyPce(ref gb);

        static int ObjectType(ref BitReader gb) => gb.Read(5) is var t && t == 31 ? 32 + (int)gb.Read(6) : (int)t;
        static uint SampleRate(ref BitReader gb)
        {
            uint index = gb.Read(4);
            if (index == 15) gb.Read(24);
            return index;
        }
    }

    /// <summary>ff_copy_pce_data after an ID_PCE tag.</summary>
    private static byte[] CopyPce(ref BitReader gb)
    {
        var data = new byte[512];
        var pb = new BitWriter(data);
        pb.Write(3, 5);
        Copy(ref pb, ref gb, 10);
        uint five = Copy(ref pb, ref gb, 4) + Copy(ref pb, ref gb, 4) + Copy(ref pb, ref gb, 4);
        uint four = Copy(ref pb, ref gb, 2) + Copy(ref pb, ref gb, 3);
        five += Copy(ref pb, ref gb, 4);
        if (Copy(ref pb, ref gb, 1) != 0) Copy(ref pb, ref gb, 4);
        if (Copy(ref pb, ref gb, 1) != 0) Copy(ref pb, ref gb, 4);
        if (Copy(ref pb, ref gb, 1) != 0) Copy(ref pb, ref gb, 3);
        int bits = (int)(five * 5 + four * 4);
        for (; bits > 16; bits -= 16) Copy(ref pb, ref gb, 16);
        if (bits > 0) Copy(ref pb, ref gb, bits);
        pb.AlignToByte();
        gb.AlignToByte();
        for (uint n = Copy(ref pb, ref gb, 8); n > 0; n--) Copy(ref pb, ref gb, 8);
        int size = (pb.Position + 7) / 8;
        pb.Flush();
        return data[..size];

        static uint Copy(ref BitWriter pb, ref BitReader gb, int n)
        {
            uint v = gb.Read(n);
            pb.Write(n, v);
            return v;
        }
    }

    /// <summary>Writes the header (and the program config element, once) for a frame; returns its size. dst needs MaxSize bytes.</summary>
    public int Write(Span<byte> dst, int frameSize)
    {
        int full = Size + frameSize + _pce.Length;
        if (full > MaxFrameBytes) throw SharpFFException.InvalidData($"frame size too large: {full} (max {MaxFrameBytes})");
        var pb = new BitWriter(dst[..Size]);
        pb.Write(16, 0xFFF1);
        pb.Write(2, _objectType);
        pb.Write(4, _rateIndex);
        pb.Write(1, 0);
        pb.Write(3, _channels);
        pb.Write(4, 0);
        pb.Write(13, (uint)full);
        pb.Write(11, 0x7FF);
        pb.Write(2, 0);
        pb.Flush();
        _pce.CopyTo(dst[Size..]);
        int n = Size + _pce.Length;
        _pce = [];
        return n;
    }

    public int MaxSize => Size + _pce.Length;
}
