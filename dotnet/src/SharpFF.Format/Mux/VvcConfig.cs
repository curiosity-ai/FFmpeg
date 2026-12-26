// Port of libavformat/vvc.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Codec.H264;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>VVCDecoderConfigurationRecord made from Annex B parameter sets.</summary>
internal sealed class VvcConfig
{
    private const int Opi = 12, Dci = 13, Vps = 14, Sps = 15, Pps = 16, SeiPrefix = 23, SeiSuffix = 24, MaxSublayers = 7;
    private static ReadOnlySpan<byte> ArrayTypes => [Opi, Vps, Sps, Pps, SeiPrefix, SeiSuffix];

    /// <summary>VVCPTLRecord.</summary>
    private struct Ptl
    {
        public int ConstraintBytes, Profile, Tier, Level, FrameOnly, MultiLayer, SubProfileCount;
        public byte[] Constraints, SublayerPresent, SublayerLevel;
        public uint[] SubProfiles;

        public static Ptl Create() => new() { Constraints = new byte[9], SublayerPresent = new byte[8], SublayerLevel = new byte[8], SubProfiles = new uint[256] };
    }

    private readonly List<byte[]>[] _arrays = [[], [], [], [], [], []];
    private readonly bool _complete;
    private Ptl _ptl = Ptl.Create();
    private int _sublayers, _chroma, _depth8, _width, _height;
    private bool _hasPtl;

    private VvcConfig(bool complete)
    {
        _complete = complete;
        _ptl.FrameOnly = _ptl.MultiLayer = 1;
    }

    /// <summary>ff_isom_write_vvcc. Nothing is written when it throws.</summary>
    /// <param name="io">Output.</param>
    /// <param name="d">Annex B parameter sets or a vvcC record.</param>
    /// <param name="complete">array_completeness: all parameter sets are in the record (sample entry vvc1).</param>
    public static void Write(IOWriter io, ReadOnlySpan<byte> d, bool complete)
    {
        if (d.Length < 6) throw Bad();
        if ((d[0] & 0xF8) == 0xF8)
        {
            io.Write(d);
            return;
        }
        if (!NalUnits.HasStartCode(d)) throw Bad();
        var c = new VvcConfig(complete);
        var units = new List<Range>();
        NalUnits.Split(d, units);
        foreach (var r in units)
        {
            var u = d[r];
            if (u.Length < 2) continue;
            int i = ArrayTypes.IndexOf((byte)(u[1] >> 3));
            if (i >= 0) c.Add(u, i);
        }
        c.Write(io);
    }

    private static SharpFFException Bad() => SharpFFException.InvalidData("invalid VVC extradata");

    /// <summary>vvcc_add_nal_unit.</summary>
    private void Add(ReadOnlySpan<byte> u, int index)
    {
        _arrays[index].Add(u.ToArray());
        if (ArrayTypes[index] is not (Vps or Sps)) return;
        var rbsp = new byte[u.Length + 8];
        int n = 0, zeros = 0;
        for (int i = 0; i < u.Length; i++)
        {
            if (i >= 2 && zeros >= 2 && u[i] == 3)
            {
                zeros = 0;
                continue;
            }
            zeros = u[i] == 0 && i >= 2 ? zeros + 1 : 0;
            rbsp[n++] = u[i];
        }
        var gb = new H264Bits(rbsp, 2, (n - 2) * 8);
        if (ArrayTypes[index] == Vps) ParseVps(ref gb);
        else ParseSps(ref gb);
    }

    private static void Align(ref H264Bits gb) => gb.Skip(-gb.Pos & 7);

    /// <summary>vvcc_parse_ptl.</summary>
    private void ParsePtl(ref H264Bits gb, bool profileTier, int maxSublayers1)
    {
        var p = Ptl.Create();
        if (profileTier) (p.Profile, p.Tier) = (gb.Get(7), gb.Get(1));
        p.Level = gb.Get(8);
        (p.FrameOnly, p.MultiLayer) = (gb.Get(1), gb.Get(1));
        if (profileTier)
        {
            if (gb.Get(1) != 0)
            {
                p.ConstraintBytes = 9;
                for (int i = 0; i < 8; i++) p.Constraints[i] = (byte)gb.Get(8);
                p.Constraints[8] = (byte)gb.Get(7);
                gb.Skip(gb.Get(8));
            }
            Align(ref gb);
        }
        for (int i = maxSublayers1 - 1; i >= 0; i--) p.SublayerPresent[i] = (byte)gb.Get(1);
        Align(ref gb);
        for (int i = maxSublayers1 - 1; i >= 0; i--)
            if (p.SublayerPresent[i] != 0) p.SublayerLevel[i] = (byte)gb.Get(8);
        if (profileTier)
        {
            p.SubProfileCount = gb.Get(8);
            for (int i = 0; i < p.SubProfileCount; i++) p.SubProfiles[i] = gb.GetLong(32);
        }
        Update(p);
    }

    /// <summary>vvcc_update_ptl.</summary>
    private void Update(in Ptl p)
    {
        _ptl.Level = _ptl.Tier < p.Tier ? p.Level : Math.Max(_ptl.Level, p.Level);
        (_ptl.Tier, _ptl.Profile) = (Math.Max(_ptl.Tier, p.Tier), Math.Max(_ptl.Profile, p.Profile));
        _ptl.FrameOnly &= p.FrameOnly;
        _ptl.MultiLayer &= p.MultiLayer;
        _ptl.ConstraintBytes = Math.Max(p.ConstraintBytes, 1);
        p.Constraints.CopyTo(_ptl.Constraints, 0);
        int last = _sublayers - 2;
        for (int i = last; i >= 0; i--)
        {
            _ptl.SublayerPresent[i] = p.SublayerPresent[i];
            _ptl.SublayerLevel[i] = p.SublayerPresent[i] != 0 ? p.SublayerLevel[i] : i == last ? (byte)_ptl.Level : _ptl.SublayerLevel[i + 1];
        }
        _ptl.SubProfileCount = Math.Max(_ptl.SubProfileCount, p.SubProfileCount);
        Array.Copy(p.SubProfiles, _ptl.SubProfiles, _ptl.SubProfileCount);
    }

    private void ParseVps(ref H264Bits gb)
    {
        gb.Skip(4);
        int layers1 = gb.Get(6), sublayers1 = gb.Get(3);
        if (sublayers1 >= MaxSublayers) throw Bad();
        _sublayers = Math.Max(_sublayers, sublayers1 + 1);
        bool sameTid = layers1 == 0 || sublayers1 == 0 || gb.Get(1) != 0, independent = layers1 == 0 || gb.Get(1) != 0;
        for (int i = 0; i <= layers1; i++)
        {
            gb.Skip(6);
            if (i == 0 || independent || gb.Get(1) != 0) continue;
            bool maxTid = gb.Get(1) != 0;
            for (int j = 0; j < i; j++)
                if (gb.Get(1) != 0 && maxTid) gb.Skip(3);
        }
        int ptls = 1;
        if (layers1 > 0)
        {
            if (!(independent && gb.Get(1) != 0) && (independent ? 2 : gb.Get(2)) == 2)
            {
                int sets = gb.Get(8) + 1;
                for (int i = 0; i < sets; i++) gb.Skip(layers1 + 1);
            }
            ptls = gb.Get(8) + 1;
        }
        Span<bool> present = stackalloc bool[256];
        Span<byte> maxTids = stackalloc byte[256];
        for (int i = 0; i < ptls; i++)
        {
            present[i] = i == 0 || gb.Get(1) != 0;
            maxTids[i] = (byte)(sameTid ? sublayers1 : gb.Get(3));
            if (maxTids[i] > sublayers1) throw Bad();
        }
        Align(ref gb);
        for (int i = 0; i < ptls; i++) ParsePtl(ref gb, present[i], maxTids[i]);
        _hasPtl = true;
    }

    private void ParseSps(ref H264Bits gb)
    {
        gb.Skip(8);
        int sublayers1 = gb.Get(3);
        if (sublayers1 >= MaxSublayers) throw Bad();
        _sublayers = Math.Max(_sublayers, sublayers1 + 1);
        _chroma = gb.Get(2);
        int ctbLog2 = gb.Get(2) + 5;
        if (gb.Get(1) != 0)
        {
            _hasPtl = true;
            ParsePtl(ref gb, true, sublayers1);
        }
        gb.Skip(1);
        if (gb.Get(1) != 0) gb.Skip(1);
        uint width = gb.UeLong();
        _width = Math.Max(_width, (ushort)width);
        uint height = gb.UeLong();
        _height = Math.Max(_height, (ushort)height);
        if (gb.Get(1) != 0)
            for (int i = 0; i < 4; i++) gb.UeLong();
        if (gb.Get(1) != 0)
        {
            uint subpics1 = gb.UeLong(), ctb = 1u << ctbLog2;
            int wlen = Bits(width, ctbLog2), hlen = Bits(height, ctbLog2);
            bool independent = false, same = false;
            if (subpics1 > 0) (independent, same) = (gb.Get(1) != 0, gb.Get(1) != 0);
            for (uint i = 0; subpics1 > 0 && i <= subpics1 && gb.Left > 0; i++)
            {
                if (!same || i == 0)
                {
                    if (i > 0 && width > ctb) gb.Skip(wlen);
                    if (i > 0 && height > ctb) gb.Skip(hlen);
                    if (i < subpics1 && width > ctb) gb.Skip(wlen);
                    if (i < subpics1 && height > ctb) gb.Skip(hlen);
                }
                if (!independent) gb.Skip(2);
            }
            int idBits = (int)Math.Min(gb.UeLong() + 1, 32);
            if (gb.Get(1) != 0 && gb.Get(1) != 0)
                for (uint i = 0; i <= subpics1 && gb.Left > 0; i++) gb.Skip(idBits);
        }
        _depth8 = (byte)gb.UeLong();

        // AV_CEIL_RSHIFT of an unsigned size is far too large, so that C skips up to 31 bits here and reads a wrong bit depth
        static int Bits(uint size, int log2) => BitOperations.Log2((0u - (0u - size >> log2)) - 1 << 1);
    }

    /// <summary>vvcc_write.</summary>
    private void Write(IOWriter io)
    {
        int sps = _arrays[2].Count, pps = _arrays[3].Count;
        if (_arrays[1].Count > 16 || sps is 0 or > 16 || pps is 0 or > 64) throw Bad();
        io.WriteByte((byte)(3 << 1 | (_hasPtl ? 1 : 0) | 0xF8));
        if (_hasPtl)
        {
            io.WriteU16BE((ushort)(_sublayers << 4 | 1 << 2 | _chroma));
            io.Write([(byte)(_depth8 << 5 | 0x1F), (byte)_ptl.ConstraintBytes, (byte)(_ptl.Profile << 1 | _ptl.Tier), (byte)_ptl.Level]);
            Span<byte> buf = stackalloc byte[16];
            var bits = new BitWriter(buf);
            bits.Write(1, (uint)_ptl.FrameOnly);
            bits.Write(1, (uint)_ptl.MultiLayer);
            for (int i = 0; i < _ptl.ConstraintBytes - 1; i++) bits.Write(8, _ptl.Constraints[i]);
            bits.Write(6, _ptl.Constraints[_ptl.ConstraintBytes - 1] & 0x3Fu);
            bits.Flush();
            io.Write(buf[..bits.BytesWritten]);
            if (_sublayers > 1)
            {
                int flags = 0;
                for (int i = _sublayers - 2; i >= 0; i--) flags = flags << 1 | _ptl.SublayerPresent[i];
                io.WriteByte((byte)flags);
            }
            for (int i = _sublayers - 2; i >= 0; i--)
                if (_ptl.SublayerPresent[i] != 0) io.WriteByte(_ptl.SublayerLevel[i]);
            io.WriteByte((byte)_ptl.SubProfileCount);
            for (int i = 0; i < _ptl.SubProfileCount; i++) io.WriteU32BE(_ptl.SubProfiles[i]);
            io.WriteU16BE((ushort)_width);
            io.WriteU16BE((ushort)_height);
            io.WriteU16BE(0); // avg_frame_rate
        }
        io.WriteByte((byte)_arrays.Count(a => a.Count > 0));
        for (int i = 0; i < _arrays.Length; i++)
        {
            int type = ArrayTypes[i];
            if (_arrays[i].Count == 0) continue;
            io.WriteByte((byte)((_complete && type is (Vps or Sps or Pps) ? 0x80 : 0) | type));
            if (type is not (Dci or Opi)) io.WriteU16BE((ushort)_arrays[i].Count);
            foreach (byte[] u in _arrays[i])
            {
                io.WriteU16BE((ushort)u.Length);
                io.Write(u.AsSpan(0, (ushort)u.Length));
            }
        }
    }
}
