// Port of libavformat/hevc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>HEVCDecoderConfigurationRecord: built from Annex B parameter sets, or rewritten from an existing record.</summary>
internal sealed class HevcConfig
{
    private const int Vps = 32, Sps = 33, Pps = 34, SeiPrefix = 39, SeiSuffix = 40, MaxSegmentation = 4096;
    private static ReadOnlySpan<byte> ArrayTypes => [Vps, Sps, Pps, SeiPrefix, SeiSuffix];

    private sealed class Unit
    {
        public int Layer, Id, MaxSubLayers;
        public byte[] Data = [];
    }

    private readonly List<Unit>[] _arrays = [[], [], [], [], []];
    private readonly int[] _types = new int[5];
    private readonly bool _complete, _lhvc;
    private bool _isRecord, _tier, _nested;
    private int _space, _profile, _level, _segmentation = MaxSegmentation + 1, _parallelism, _chroma, _luma8, _chroma8, _layers, _lengthSize = 3, _alphaLayer;
    private uint _compatibility = uint.MaxValue;
    private ulong _constraints = 0xffffffffffff;

    private HevcConfig(bool complete, bool lhvc) => (_complete, _lhvc) = (complete, lhvc);

    /// <summary>ff_isom_write_hvcc / ff_isom_write_lhvc. Nothing is written when it throws.</summary>
    /// <param name="io">Output.</param>
    /// <param name="d">Annex B parameter sets or an hvcC record.</param>
    /// <param name="complete">array_completeness: all parameter sets are in the record (sample entry hvc1).</param>
    /// <param name="lhvc">Write the lhvC record of the additional layers.</param>
    public static void Write(IOWriter io, ReadOnlySpan<byte> d, bool complete, bool lhvc = false)
    {
        var c = new HevcConfig(complete, lhvc);
        c.Parse(d);
        c.Write(io);
    }

    /// <summary>ff_hevc_get_profile_tier_level.</summary>
    public static (int Space, bool Tier, int Profile, int Level, uint Compatibility, ulong Constraints) ProfileTierLevel(ReadOnlySpan<byte> d)
    {
        var c = new HevcConfig(false, false);
        c.Parse(d);
        return (c._space, c._tier, c._profile, c._level, c._compatibility, c._constraints);
    }

    private static SharpFFException Bad() => SharpFFException.InvalidData("invalid HEVC extradata");

    /// <summary>parse_configuration_record.</summary>
    private void Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length < 6) throw Bad();
        if (d.Length >= 23 && (d[0] == 1 || d[0] == 0 && (d[1] != 0 || d[2] > 1)))
        {
            _isRecord = true;
            (_space, _tier, _profile) = (d[1] >> 6, (d[1] & 0x20) != 0, d[1] & 31);
            _compatibility = BinaryPrimitives.ReadUInt32BigEndian(d[2..]);
            _constraints = BinaryPrimitives.ReadUInt64BigEndian(d[6..]) >> 16;
            _level = d[12];
            _segmentation = (d[13] & 15) << 8 | d[14];
            (_parallelism, _chroma, _luma8, _chroma8) = (d[15] & 3, d[16] & 3, d[17] & 7, d[18] & 7);
            (_layers, _nested, _lengthSize) = (d[21] >> 3 & 7, (d[21] & 4) != 0, d[21] & 3);
            int p = 23;
            for (int i = 0; i < d[22]; i++)
            {
                if (p + 3 > d.Length) return; // the bit reader of C returns zeros from here on
                int type = d[p] & 63, n = d[p + 1] << 8 | d[p + 2];
                p += 3;
                for (; n > 0; n--)
                {
                    int len = p + 2 <= d.Length ? d[p] << 8 | d[p + 1] : 0;
                    p = Math.Min(p + 2, d.Length);
                    if (len > d.Length - p) throw Bad();
                    Add(d.Slice(p, len), type);
                    p += len;
                }
            }
            return;
        }
        while (d.Length > 4 && BinaryPrimitives.ReadUInt32BigEndian(d) == 0) d = d[1..];
        if (!NalUnits.HasStartCode(d)) throw Bad();
        var units = new List<Range>();
        NalUnits.Split(d, units);
        foreach (var r in units)
            if (d[r] is { Length: > 0 } u) Add(u, u[0] >> 1 & 63);
    }

    /// <summary>hvcc_parse_nal_unit and hvcc_add_nal_unit.</summary>
    private void Add(ReadOnlySpan<byte> nal, int type)
    {
        int index = ArrayTypes.IndexOf((byte)type);
        if (index < 0) return;
        if (nal.IsEmpty) throw Bad();
        // ff_nal_unit_extract_rbsp
        var rbsp = new byte[nal.Length];
        int n = 0, i = 0;
        while (i < 2 && i < nal.Length) rbsp[n++] = nal[i++];
        while (i < nal.Length)
        {
            if (i + 2 < nal.Length && nal[i] == 0 && nal[i + 1] == 0 && nal[i + 2] == 3)
            {
                n += 2;
                i += 3;
            }
            else rbsp[n++] = nal[i++];
        }
        var b = new BitReader(rbsp.AsSpan(0, n));
        b.Skip(1);
        int nalType = (int)b.Read(6), layer = (int)b.Read(6);
        b.Skip(3);
        if (!_lhvc && layer > 0 && layer != _alphaLayer) return;
        var a = _arrays[index];
        if (a.Count >= 65535) throw Bad();
        if (a.Count == 0) _types[index] = nalType;
        var u = new Unit { Layer = layer, Data = nal.ToArray() };
        a.Add(u);
        if (_isRecord) return;
        switch (nalType)
        {
            case Vps: ParseVps(ref b, u); break;
            case Sps: ParseSps(ref b, u); break;
            case Pps: ParsePps(ref b, u); break;
        }
    }

    private static void SkipUe(ref BitReader b, int n)
    {
        while (n-- > 0) b.ReadUe();
    }

    private static void SkipLong(ref BitReader b, long n) => b.Skip((int)Math.Min(n, Math.Max(b.BitsLeft, 0) + 1));

    /// <summary>hvcc_parse_ptl and hvcc_update_ptl.</summary>
    private void ParsePtl(ref BitReader b, bool profile, int maxSubLayers)
    {
        if (profile)
        {
            _space = (int)b.Read(2);
            bool tier = b.ReadBit();
            int idc = (int)b.Read(5);
            uint compatibility = b.Read(32);
            ulong constraints = b.ReadLong(48);
            int level = (int)b.Read(8);
            _level = !_tier && tier ? level : Math.Max(_level, level);
            _tier |= tier;
            _profile = Math.Max(_profile, idc);
            _compatibility &= compatibility;
            _constraints &= constraints;
        }
        else b.Skip(8);
        uint present = maxSubLayers > 0 ? b.Read(2 * maxSubLayers) : 0;
        if (maxSubLayers > 0) b.Skip(2 * (8 - maxSubLayers));
        for (int i = maxSubLayers - 1; i >= 0; i--)
        {
            if ((present >> (2 * i + 1) & 1) != 0) b.Skip(88);
            if ((present >> (2 * i) & 1) != 0) b.Skip(8);
        }
    }

    private static bool SkipHrd(ref BitReader b, bool common, int maxSubLayers)
    {
        bool sub = false, nal = false, vcl = false;
        if (common)
        {
            nal = b.ReadBit();
            vcl = b.ReadBit();
            if (nal || vcl)
            {
                if (sub = b.ReadBit()) b.Skip(19);
                b.Skip(8);
                if (sub) b.Skip(4);
                b.Skip(15);
            }
        }
        for (int i = 0; i <= maxSubLayers; i++)
        {
            uint count = 0;
            bool low = false, within = !b.ReadBit() && b.ReadBit();
            if (within) b.ReadUe();
            else low = b.ReadBit();
            if (!low && (count = b.ReadUe()) > 31) return false;
            for (int k = (nal ? 1 : 0) + (vcl ? 1 : 0); k > 0; k--)
                for (int j = 0; j <= count; j++)
                {
                    SkipUe(ref b, sub ? 4 : 2);
                    b.Skip(1);
                }
        }
        return true;
    }

    private void ParseVps(ref BitReader b, Unit u)
    {
        u.Id = (int)b.Read(4);
        bool baseInternal = b.ReadBit();
        b.Skip(1);
        int maxLayers = (int)b.Read(6), sub = u.MaxSubLayers = (int)b.Read(3);
        _layers = Math.Max(_layers, sub + 1);
        b.Skip(17);
        ParsePtl(ref b, true, sub);
        for (int i = b.ReadBit() ? 0 : sub; i <= sub; i++) SkipUe(ref b, 3);
        int maxLayerId = (int)b.Read(6);
        SkipLong(ref b, (maxLayerId + 1L) * b.ReadUe());
        if (b.ReadBit())
        {
            b.Skip(64);
            if (b.ReadBit()) b.ReadUe();
            uint n = b.ReadUe();
            for (uint i = 0; i < n && b.BitsLeft > 0; i++)
            {
                b.ReadUe();
                SkipHrd(ref b, i == 0 || b.ReadBit(), sub);
            }
        }
        if (!b.ReadBit()) return;
        b.AlignToByte();
        ParseVpsExtension(ref b, sub, maxLayers, baseInternal);
    }

    /// <summary>hvcc_parse_vps_extension: finds the layer that holds alpha.</summary>
    private void ParseVpsExtension(ref BitReader b, int sub, int maxLayers, bool baseInternal)
    {
        int types = 0, last = Math.Min(62, maxLayers);
        Span<int> mask = stackalloc int[16], length = stackalloc int[16], ids = stackalloc int[64], offset = stackalloc int[17];
        length.Clear();
        offset.Clear();
        if (maxLayers > 0 && baseInternal) ParsePtl(ref b, false, sub);
        bool splitting = b.ReadBit();
        for (int i = 0; i < 16; i++) if (b.ReadBit()) mask[types++] = i;
        for (int j = 0; j < types - (splitting ? 1 : 0); j++) length[j] = (int)b.Read(3) + 1;
        bool present = b.ReadBit();
        for (int i = 1; i <= last; i++)
        {
            ids[i] = present ? (int)b.Read(6) : i;
            if (!splitting)
                for (int j = 0; j < types; j++)
                    if (b.Read(length[j]) == 1 && mask[j] == 3) _alphaLayer = ids[i];
        }
        if (!splitting) return;
        for (int j = 1; j < types; j++) offset[j] = offset[j - 1] + length[j - 1];
        offset[types] = 6;
        if (types > 0 && offset[types - 1] >= 6) return;
        for (int i = 1; i <= last; i++)
            for (int j = 0; j < types; j++)
                if ((ids[i] & ((1 << offset[j + 1]) - 1)) >> offset[j] == 1 && mask[j] == 3) _alphaLayer = ids[i];
    }

    private void ParseSps(ref BitReader b, Unit u)
    {
        int vpsId = (int)b.Read(4), sub = (int)b.Read(3);
        bool multi = u.Layer != 0 && sub == 7;
        if (multi) sub = (_arrays[0].Find(v => v.Id == vpsId) ?? throw Bad()).MaxSubLayers;
        _layers = Math.Max(_layers, sub + 1);
        if (!multi)
        {
            _nested = b.ReadBit();
            ParsePtl(ref b, true, sub);
        }
        u.Id = (byte)b.ReadUe();
        if (multi)
        {
            if (b.ReadBit()) b.Skip(8);
        }
        else
        {
            _chroma = (byte)b.ReadUe();
            if (_chroma == 3) b.Skip(1);
            SkipUe(ref b, 2);
            if (b.ReadBit()) SkipUe(ref b, 4);
            _luma8 = (byte)b.ReadUe();
            _chroma8 = (byte)b.ReadUe();
        }
        uint pocBits = Math.Min(unchecked(b.ReadUe() + 4), 16);
        if (!multi) for (int i = b.ReadBit() ? 0 : sub; i <= sub; i++) SkipUe(ref b, 3);
        SkipUe(ref b, 6);
        if (b.ReadBit())
        {
            if (multi && b.ReadBit()) b.Skip(6);
            else if (b.ReadBit()) SkipScalingLists(ref b);
        }
        b.Skip(2);
        if (b.ReadBit())
        {
            b.Skip(8);
            SkipUe(ref b, 2);
            b.Skip(1);
        }
        uint sets = b.ReadUe();
        if (sets > 64) throw Bad();
        uint deltas = 0;
        for (int i = 0; i < sets; i++) deltas = ParseRps(ref b, i, deltas);
        if (b.ReadBit())
        {
            uint n = b.ReadUe();
            if (n > 32) throw Bad();
            b.Skip((int)(n * (pocBits + 1)));
        }
        b.Skip(2);
        if (b.ReadBit()) ParseVui(ref b, sub);
    }

    private static void SkipScalingLists(ref BitReader b)
    {
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < (i == 3 ? 2 : 6); j++)
                if (!b.ReadBit()) b.ReadUe();
                else SkipUe(ref b, Math.Min(64, 1 << (4 + (i << 1))) + (i > 1 ? 1 : 0));
    }

    /// <summary>parse_rps; takes and returns the number of delta POCs of the previous and of this set.</summary>
    private static uint ParseRps(ref BitReader b, int index, uint previous)
    {
        uint n = 0;
        if (index != 0 && b.ReadBit())
        {
            b.Skip(1);
            b.ReadUe();
            for (uint i = 0; i <= previous; i++) if (b.ReadBit() || b.ReadBit()) n++;
            return n;
        }
        uint negative = b.ReadUe(), positive = b.ReadUe();
        if (((ulong)positive + negative) * 2 > (ulong)Math.Max(b.BitsLeft, 0)) throw Bad();
        for (n = negative + positive; n > 0; n--)
        {
            b.ReadUe();
            b.Skip(1);
        }
        return negative + positive;
    }

    private void ParseVui(ref BitReader b, int sub)
    {
        if (b.ReadBit() && b.Read(8) == 255) b.Skip(32);
        if (b.ReadBit()) b.Skip(1);
        if (b.ReadBit())
        {
            b.Skip(4);
            if (b.ReadBit()) b.Skip(24);
        }
        if (b.ReadBit()) SkipUe(ref b, 2);
        b.Skip(3);
        if (b.ReadBit()) SkipUe(ref b, 4);
        if (b.ReadBit())
        {
            b.Skip(64);
            if (b.ReadBit()) b.ReadUe();
            if (b.ReadBit()) SkipHrd(ref b, true, sub);
        }
        if (!b.ReadBit()) return;
        b.Skip(3);
        _segmentation = (int)Math.Min((uint)_segmentation, b.ReadUe());
    }

    private void ParsePps(ref BitReader b, Unit u)
    {
        u.Id = (byte)b.ReadUe();
        b.ReadUe();
        b.Skip(7);
        SkipUe(ref b, 3);
        b.Skip(2);
        if (b.ReadBit()) b.ReadUe();
        SkipUe(ref b, 2);
        b.Skip(4);
        bool tiles = b.ReadBit(), sync = b.ReadBit();
        _parallelism = sync ? tiles ? 0 : 3 : tiles ? 2 : 1;
    }

    /// <summary>hvcc_write.</summary>
    private void Write(IOWriter io)
    {
        if (_segmentation > MaxSegmentation) _segmentation = 0;
        if (_segmentation == 0) _parallelism = 0;
        Span<int> count = stackalloc int[5];
        int arrays = 0;
        for (int i = 0; i < 5; i++)
        {
            count[i] = _lhvc ? _arrays[i].FindAll(static u => u.Layer != 0).Count : _arrays[i].Count;
            if (count[i] > 0) arrays++;
        }
        if (_complete && (!_lhvc && count[0] is 0 or > 16 || count[1] is 0 or > 16 || count[2] is 0 or > 64)) throw Bad();
        io.WriteByte(1);
        if (!_lhvc)
        {
            io.WriteByte((byte)(_space << 6 | (_tier ? 32 : 0) | _profile));
            io.WriteU32BE(_compatibility);
            io.WriteU32BE((uint)(_constraints >> 16));
            io.WriteU16BE((ushort)_constraints);
            io.WriteByte((byte)_level);
        }
        io.WriteU16BE((ushort)(_segmentation | 0xf000));
        io.WriteByte((byte)(_parallelism | 0xfc));
        if (!_lhvc)
        {
            io.WriteByte((byte)(_chroma | 0xfc));
            io.WriteByte((byte)(_luma8 | 0xf8));
            io.WriteByte((byte)(_chroma8 | 0xf8));
            io.WriteU16BE(0);
        }
        io.WriteByte((byte)((_lhvc ? 0xc0 : 0) | _layers << 3 | (_nested ? 4 : 0) | _lengthSize));
        io.WriteByte((byte)arrays);
        for (int i = 0; i < 5; i++)
        {
            if (count[i] == 0) continue;
            io.WriteByte((byte)((_complete && _types[i] is Vps or Sps or Pps ? 0x80 : 0) | _types[i] & 63));
            io.WriteU16BE((ushort)count[i]);
            foreach (var u in _arrays[i])
            {
                if (_lhvc && u.Layer == 0) continue;
                io.WriteU16BE((ushort)u.Data.Length);
                io.Write(u.Data.AsSpan(0, (ushort)u.Data.Length));
            }
        }
    }
}
