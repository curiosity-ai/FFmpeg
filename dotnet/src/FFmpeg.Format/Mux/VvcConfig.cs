// Port of libavformat/vvc.c (LGPL-2.1-or-later).
using System.Numerics;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Mux;

/// <summary>VvcDecoderConfigurationRecord made of Annex B parameter sets.</summary>
internal sealed class VvcConfig
{
    private const int Opi = 12, Dci = 13, Vps = 14, Sps = 15, Pps = 16, SeiPrefix = 23, SeiSuffix = 24, MaxSubLayers = 7;
    private static ReadOnlySpan<byte> ArrayTypes => [Opi, Vps, Sps, Pps, SeiPrefix, SeiSuffix];

    private sealed class Ptl
    {
        public byte Profile, Level;
        public bool Tier, FrameOnly, Multilayer;
        public int ConstraintBytes, SubProfiles;
        public readonly byte[] Constraints = new byte[9], SubLevel = new byte[MaxSubLayers - 1];
        public readonly bool[] SubLevelPresent = new bool[MaxSubLayers - 1];
        public readonly uint[] SubProfile = new uint[256];
    }

    private readonly List<byte[]>[] _arrays = [[], [], [], [], [], []];
    private readonly Ptl _ptl = new() { FrameOnly = true, Multilayer = true };
    private bool _ptlPresent;
    private int _subLayers, _chroma;
    private byte _depth;
    private ushort _width, _height;

    /// <summary>ff_isom_write_vvcc. Nothing is written when it throws.</summary>
    /// <param name="io">Output.</param>
    /// <param name="d">Annex B parameter sets or a record.</param>
    /// <param name="complete">array_completeness: all parameter sets are in the record (sample entry vvc1).</param>
    public static void Write(IOWriter io, ReadOnlySpan<byte> d, bool complete)
    {
        if (d.Length < 6) throw FFmpegException.InvalidData("VVC extradata too short");
        if ((d[0] & 0xf8) == 0xf8)
        {
            io.Write(d);
            return;
        }
        if (!NalUnits.HasStartCode(d)) throw FFmpegException.InvalidData("invalid VVC extradata");
        var units = new List<Range>();
        NalUnits.Split(d, units);
        var c = new VvcConfig();
        for (int i = 0; i < units.Count; i++)
        {
            var nal = d[units[i]];
            if (nal.Length == 0 && i == units.Count - 1) break;
            int type = nal.Length > 1 ? nal[1] >> 3 : 0, index = ArrayTypes.IndexOf((byte)type);
            if (index >= 0) c.Add(nal, type, index);
        }
        c.Write(io, complete);
    }

    /// <summary>vvcc_add_nal_unit.</summary>
    private void Add(ReadOnlySpan<byte> nal, int type, int index)
    {
        _arrays[index].Add(nal.ToArray());
        if (type is not (Vps or Sps)) return;
        // ff_nal_unit_extract_rbsp
        var rbsp = new byte[nal.Length];
        int n = 0;
        for (int i = 0; i < nal.Length; i++)
        {
            if (i >= 4 && nal[i] == 3 && nal[i - 1] == 0 && nal[i - 2] == 0) continue;
            rbsp[n++] = nal[i];
        }
        var b = new BitReader(rbsp.AsSpan(0, n));
        b.Skip(16);
        if (type == Vps) ParseVps(ref b);
        else ParseSps(ref b);
    }

    /// <summary>vvcc_parse_ptl and vvcc_update_ptl.</summary>
    private void ParsePtl(ref BitReader b, bool full, int maxSubLayersMinus1)
    {
        var p = new Ptl();
        if (full) (p.Profile, p.Tier) = ((byte)b.Read(7), b.ReadBit());
        (p.Level, p.FrameOnly, p.Multilayer) = ((byte)b.Read(8), b.ReadBit(), b.ReadBit());
        if (full)
        {
            if (b.ReadBit())
            {
                for (int j = 0; j < 8; j++) p.Constraints[j] = (byte)b.Read(8);
                p.Constraints[8] = (byte)b.Read(7);
                p.ConstraintBytes = 9;
                b.Skip((int)b.Read(8));
            }
            b.AlignToByte();
        }
        for (int i = maxSubLayersMinus1 - 1; i >= 0; i--) p.SubLevelPresent[i] = b.ReadBit();
        b.AlignToByte();
        for (int i = maxSubLayersMinus1 - 1; i >= 0; i--) if (p.SubLevelPresent[i]) p.SubLevel[i] = (byte)b.Read(8);
        if (full)
        {
            p.SubProfiles = (int)b.Read(8);
            for (int i = 0; i < p.SubProfiles; i++) p.SubProfile[i] = b.Read(32);
        }

        var t = _ptl;
        t.Level = !t.Tier && p.Tier ? p.Level : Math.Max(t.Level, p.Level);
        t.Tier |= p.Tier;
        t.Profile = Math.Max(t.Profile, p.Profile);
        t.FrameOnly &= p.FrameOnly;
        t.Multilayer &= p.Multilayer;
        if (p.ConstraintBytes != 0)
        {
            t.ConstraintBytes = p.ConstraintBytes;
            p.Constraints.CopyTo(t.Constraints, 0);
        }
        else
        {
            t.ConstraintBytes = 1;
            t.Constraints.AsSpan().Clear();
        }
        // C clears one element less than the sublayers, then merges
        t.SubLevelPresent.AsSpan(0, _subLayers - 1).Clear();
        t.SubLevel.AsSpan(0, _subLayers - 1).Clear();
        for (int i = _subLayers - 2; i >= 0; i--)
        {
            t.SubLevelPresent[i] |= p.SubLevelPresent[i];
            if (t.SubLevelPresent[i]) t.SubLevel[i] = Math.Max(t.SubLevel[i], p.SubLevel[i]);
            else t.SubLevel[i] = i == _subLayers - 2 ? t.Level : t.SubLevel[i + 1];
        }
        t.SubProfiles = Math.Max(t.SubProfiles, p.SubProfiles);
        p.SubProfile.AsSpan(0, t.SubProfiles).CopyTo(t.SubProfile);
    }

    private void ParseVps(ref BitReader b)
    {
        b.Skip(4);
        int layers = (int)b.Read(6) + 1, sub = (int)b.Read(3);
        if (sub >= MaxSubLayers) throw FFmpegException.InvalidData("invalid VVC VPS");
        _subLayers = Math.Max(_subLayers, sub + 1);
        bool defaultTid = layers <= 1 || sub == 0 || b.ReadBit();
        bool independent = layers <= 1 || b.ReadBit();
        for (int i = 0; i < layers; i++)
        {
            b.Skip(6);
            if (i == 0 || independent || b.ReadBit()) continue;
            bool maxTid = b.ReadBit();
            for (int j = 0; j < i; j++) if (b.ReadBit() && maxTid) b.Skip(3);
        }
        int ptls = 1;
        if (layers > 1)
        {
            if (!(independent && b.ReadBit()) && (independent || b.Read(2) == 2)) b.Skip((int)(b.Read(8) + 1) * layers);
            ptls = (int)b.Read(8) + 1;
        }
        Span<bool> present = stackalloc bool[256];
        Span<byte> tid = stackalloc byte[256];
        for (int i = 0; i < ptls; i++)
        {
            present[i] = i == 0 || b.ReadBit();
            tid[i] = (byte)(defaultTid ? sub : (int)b.Read(3));
            if (tid[i] > sub) throw FFmpegException.InvalidData("invalid VVC VPS");
        }
        b.AlignToByte();
        for (int i = 0; i < ptls; i++) ParsePtl(ref b, present[i], tid[i]);
        _ptlPresent = true;
    }

    private void ParseSps(ref BitReader b)
    {
        b.Skip(8);
        int sub = (int)b.Read(3);
        if (sub >= MaxSubLayers) throw FFmpegException.InvalidData("invalid VVC SPS");
        _subLayers = Math.Max(_subLayers, sub + 1);
        _chroma = (int)b.Read(2);
        int ctbLog2 = (int)b.Read(2) + 5;
        if (b.ReadBit())
        {
            _ptlPresent = true;
            ParsePtl(ref b, true, sub);
        }
        b.Skip(1);
        if (b.ReadBit()) b.Skip(1);
        uint width = b.ReadUe(), height = b.ReadUe();
        _width = (ushort)Math.Max(_width, width);
        _height = (ushort)Math.Max(_height, height);
        if (b.ReadBit()) for (int i = 0; i < 4; i++) b.ReadUe();
        if (b.ReadBit()) SkipSubPictures(ref b, width, height, ctbLog2);
        _depth = (byte)b.ReadUe();
    }

    private static void SkipSubPictures(ref BitReader b, uint width, uint height, int ctbLog2)
    {
        uint last = b.ReadUe();
        long ctb = 1L << ctbLog2;
        int wlen = CeilLog2((width + ctb - 1) >> ctbLog2), hlen = CeilLog2((height + ctb - 1) >> ctbLog2);
        bool independent = false, same = false;
        if (last > 0) (independent, same) = (b.ReadBit(), b.ReadBit());
        for (uint i = 0; last > 0 && i <= last && b.BitsLeft > 0; i++)
        {
            if (!same || i == 0)
            {
                if (i > 0 && width > ctb) b.Skip(wlen);
                if (i > 0 && height > ctb) b.Skip(hlen);
                if (i < last && width > ctb) b.Skip(wlen);
                if (i < last && height > ctb) b.Skip(hlen);
            }
            if (!independent) b.Skip(2);
            else if (same) break; // nothing is coded for the others
        }
        long idBits = b.ReadUe() + 1L;
        if (b.ReadBit() && b.ReadBit()) b.Skip((int)Math.Min(idBits * (last + 1L), Math.Max(b.BitsLeft, 0) + 1));

        static int CeilLog2(long x) => x <= 1 ? 0 : 64 - BitOperations.LeadingZeroCount((ulong)(x - 1));
    }

    /// <summary>vvcc_write.</summary>
    private void Write(IOWriter io, bool complete)
    {
        if (_arrays[1].Count > 16 || _arrays[2].Count is 0 or > 16 || _arrays[3].Count is 0 or > 64) throw FFmpegException.InvalidData("invalid number of VVC parameter sets");
        io.WriteByte((byte)(3 << 1 | (_ptlPresent ? 1 : 0) | 0xf8));
        if (_ptlPresent)
        {
            var t = _ptl;
            io.WriteU16BE((ushort)(_subLayers << 4 | 1 << 2 | _chroma));
            io.WriteByte((byte)(_depth << 5 | 0x1f));
            io.WriteByte((byte)t.ConstraintBytes);
            io.WriteByte((byte)(t.Profile << 1 | (t.Tier ? 1 : 0)));
            io.WriteByte(t.Level);
            int bits = (t.FrameOnly ? 2 : 0) | (t.Multilayer ? 1 : 0); // the two flags, then the constraints without their two top bits
            for (int i = 0; i < t.ConstraintBytes - 1; i++)
            {
                io.WriteByte((byte)(bits << 6 | t.Constraints[i] >> 2));
                bits = t.Constraints[i] & 3;
            }
            io.WriteByte((byte)(bits << 6 | t.Constraints[t.ConstraintBytes - 1] & 0x3f));
            if (_subLayers > 1)
            {
                int flags = 0;
                for (int i = _subLayers - 2; i >= 0; i--) flags = flags << 1 | (t.SubLevelPresent[i] ? 1 : 0);
                io.WriteByte((byte)flags);
            }
            for (int i = _subLayers - 2; i >= 0; i--) if (t.SubLevelPresent[i]) io.WriteByte(t.SubLevel[i]);
            io.WriteByte((byte)t.SubProfiles);
            for (int i = 0; i < t.SubProfiles; i++) io.WriteU32BE(t.SubProfile[i]);
            io.WriteU16BE(_width);
            io.WriteU16BE(_height);
            io.WriteU16BE(0);
        }
        io.WriteByte((byte)_arrays.Count(static a => a.Count > 0));
        for (int i = 0; i < _arrays.Length; i++)
        {
            if (_arrays[i].Count == 0) continue;
            int type = ArrayTypes[i];
            io.WriteByte((byte)(complete && type is (Vps or Sps or Pps) ? 0x80 | type : type));
            if (type != Opi) io.WriteU16BE((ushort)_arrays[i].Count);
            foreach (var u in _arrays[i])
            {
                io.WriteU16BE((ushort)u.Length);
                io.Write(u.AsSpan(0, (ushort)u.Length));
            }
        }
    }
}
