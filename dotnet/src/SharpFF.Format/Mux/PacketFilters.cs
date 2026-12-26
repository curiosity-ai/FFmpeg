// Port of the bitstream filters that muxers insert: libavcodec/bsf/aac_adtstoasc.c and vp9_superframe.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>AVBitStreamFilter. Filters with more than one output packet per input packet deliver the others from <see cref="Next"/>.</summary>
public abstract class PacketFilter : IDisposable
{
    /// <summary>Changes the packet in place; false when it was kept or dropped and nothing comes out yet.</summary>
    public abstract bool Filter(Packet pkt);
    /// <summary>Another output packet of the last input packet.</summary>
    public virtual bool Next(Packet pkt) => false;
    /// <summary>A packet that was held back, after the last input packet.</summary>
    public virtual bool Flush(Packet pkt) => false;
    /// <summary>Stream parameters after the filter, if it changes them.</summary>
    public virtual CodecParameters? OutputParameters => null;
    /// <summary>Time base after the filter, if it changes it.</summary>
    public virtual Rational? OutputTimeBase => null;
    public virtual void Dispose() { }
}

/// <summary>Removes the ADTS headers and makes the AudioSpecificConfig from the first one.</summary>
internal sealed class AdtsToAscFilter(CodecParameters par) : PacketFilter
{
    private readonly bool _hasExtraData = par.ExtraData.Length > 0;
    private bool _first = true;

    public override bool Filter(Packet pkt)
    {
        if (_hasExtraData && pkt.Size >= 2 && BinaryPrimitives.ReadUInt16BigEndian(pkt.Data) >> 4 != 0xfff) return true;
        if (pkt.Size < AdtsHeader.Size) throw SharpFFException.InvalidData("Input packet too small");
        if (!AdtsHeader.TryParse(pkt.Data, out var h)) throw SharpFFException.InvalidData("Error parsing ADTS frame header!");
        if (h.HasCrc && h.FrameCount > 1) throw SharpFFException.NotSupported("Multiple RDBs per frame with CRC");
        int skip = AdtsHeader.Size + (h.HasCrc ? 2 : 0);
        if (pkt.Size <= skip) throw SharpFFException.InvalidData("Input packet too small");
        pkt.TrimStart(skip);
        if (!_first) return true;
        _first = false;
        byte[] pce = [];
        if (h.ChannelConfig == 0)
        {
            pce = CopyPce(pkt.Data, out int used);
            pkt.TrimStart(used);
        }
        int asc = (int)h.ObjectType << 11 | h.SamplingIndex << 7 | h.ChannelConfig << 3;
        pkt.SetSideData(PacketSideDataType.NewExtradata, [(byte)(asc >> 8), (byte)asc, .. pce]);
        return true;
    }

    /// <summary>ff_copy_pce_data.</summary>
    internal static byte[] CopyPce(ReadOnlySpan<byte> d, out int used)
    {
        var br = new BitReader(d);
        if (br.Read(3) != 5) throw SharpFFException.NotSupported("PCE-based channel configuration without PCE as first syntax element");
        var o = new byte[320];
        int n = 0;
        Copy(ref br, o, ref n, 10);
        int five = Copy(ref br, o, ref n, 4) + Copy(ref br, o, ref n, 4) + Copy(ref br, o, ref n, 4);
        int four = Copy(ref br, o, ref n, 2) + Copy(ref br, o, ref n, 3);
        five += Copy(ref br, o, ref n, 4);
        if (Copy(ref br, o, ref n, 1) != 0) Copy(ref br, o, ref n, 4);
        if (Copy(ref br, o, ref n, 1) != 0) Copy(ref br, o, ref n, 4);
        if (Copy(ref br, o, ref n, 1) != 0) Copy(ref br, o, ref n, 3);
        for (int i = 0; i < five; i++) Copy(ref br, o, ref n, 5);
        for (int i = 0; i < four; i++) Copy(ref br, o, ref n, 4);
        n = (n + 7) & ~7;
        br.Skip(-br.Position & 7);
        for (int c = Copy(ref br, o, ref n, 8); c > 0; c--) Copy(ref br, o, ref n, 8);
        used = br.Position / 8;
        if (used > d.Length) throw SharpFFException.InvalidData("Input packet too small");
        return o[..(n / 8)];

        static int Copy(ref BitReader br, byte[] o, ref int n, int bits)
        {
            uint v = br.Read(bits);
            for (int i = bits - 1; i >= 0; i--, n++) o[n >> 3] |= (byte)((v >> i & 1) << (7 - (n & 7)));
            return (int)v;
        }
    }
}

/// <summary>Merges invisible VP9 frames with the next visible one into a superframe.</summary>
internal sealed class Vp9SuperframeFilter : PacketFilter
{
    private readonly List<Packet> _cache = [];

    public override bool Filter(Packet pkt)
    {
        if (pkt.Size == 0) return _cache.Count == 0 ? true : throw SharpFFException.InvalidData("empty VP9 packet");
        ReadOnlySpan<byte> d = pkt.Data;
        int marker = d[^1];
        bool super = false;
        if ((marker & 0xe0) == 0xc0)
        {
            int index = 2 + (1 + (marker & 7)) * (1 + (marker >> 3 & 3));
            super = d.Length >= index && d[^index] == marker;
        }
        var br = new BitReader(d);
        br.Skip(2);
        if (br.Read(2) == 3) br.Skip(1);
        bool invisible = !br.ReadBit();
        if (invisible)
        {
            br.Skip(1);
            invisible = !br.ReadBit();
        }
        if (super && _cache.Count > 0) throw SharpFFException.NotSupported("Mixing of superframe syntax and naked VP9 frames not supported");
        if ((!invisible || super) && _cache.Count == 0) return true;
        if (_cache.Count + 1 >= 8) throw SharpFFException.InvalidData("Too many invisible frames");
        var p = new Packet();
        p.MoveFrom(pkt);
        _cache.Add(p);
        if (invisible) return false;

        int max = 0, sum = 0;
        foreach (var c in _cache) (max, sum) = (Math.Max(max, c.Size), sum + c.Size);
        int mag = MathUtil.Log2((uint)max) >> 3, n = 0;
        var o = pkt.Alloc(sum + 2 + (mag + 1) * _cache.Count);
        byte mark = (byte)(0xC0 + (mag << 3) + _cache.Count - 1);
        foreach (var c in _cache)
        {
            c.Data.CopyTo(o[n..]);
            n += c.Size;
        }
        o[n++] = mark;
        foreach (var c in _cache) for (int i = 0; i <= mag; i++) o[n++] = (byte)(c.Size >> (8 * i));
        o[n] = mark;
        pkt.CopyProps(_cache[^1]);
        foreach (var c in _cache) c.Dispose();
        _cache.Clear();
        return true;
    }
}
