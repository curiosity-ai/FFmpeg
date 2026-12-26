// Port of libavcodec/evc_ps.c, evc_parse.c and evc.h (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.Evc;

/// <summary>NAL unit types (table 4), one less than the coded value.</summary>
public static class EvcNal
{
    public const int NonIdr = 0, Idr = 1, Sps = 24, Pps = 25, Aps = 26, Filler = 27, Sei = 28, HeaderSize = 2, LengthSize = 4;

    /// <summary>evc_get_nalu_type; negative on errors.</summary>
    public static int Type(ReadOnlySpan<byte> d) => d.Length < HeaderSize || (d[0] & 0x80) != 0 ? -1 : (d[0] >> 1 & 63) - 1;
}

internal sealed class EvcSps
{
    public int Profile, Level, ChromaFormat, Width, Height, BitDepthLuma, BitDepthChroma, Log2MaxPocLsb, Log2SubGop, MaxDecPicBuffering;
    public bool Mmvd, Alf, Pocs, Cropping, Timing;
    public uint CropLeft, CropRight, CropTop, CropBottom, UnitsInTick, TimeScale;
}

internal sealed class EvcPps
{
    public int SpsId, TileIdLength;
    public bool SingleTile, ArbitrarySlice;
}

/// <summary>Reads NAL units and follows the picture order count.</summary>
public sealed class EvcUnits
{
    private const int MaxSps = 16, MaxPps = 64;

    private readonly EvcSps?[] _sps = new EvcSps?[MaxSps];
    private readonly EvcPps?[] _pps = new EvcPps?[MaxPps];
    private int _poc, _previousPoc, _docOffset, _pocLsb;

    internal EvcSps? Sps { get; private set; }
    /// <summary>0 = B, 1 = P, 2 = I.</summary>
    internal int SliceType { get; private set; }

    private static SharpFFException Bad(string what) => SharpFFException.InvalidData($"EVC: invalid {what}");

    /// <summary>ff_evc_ps_free: the picture order count stays.</summary>
    public void Clear()
    {
        Array.Clear(_sps);
        Array.Clear(_pps);
    }

    /// <summary>parse_nal_unit. Returns the unit type; after a slice, Sps and SliceType describe it.</summary>
    public int Read(ReadOnlySpan<byte> unit)
    {
        var br = new BitReader(unit);
        if (br.ReadBit()) throw Bad("NAL unit header");
        int type = (int)br.Read(6) - 1;
        if (type < 0) throw Bad("NAL unit type");
        int tid = (int)br.Read(3);
        br.Skip(6);
        switch (type)
        {
            case EvcNal.Sps: ReadSps(ref br); break;
            case EvcNal.Pps: ReadPps(ref br); break;
            case EvcNal.Idr or EvcNal.NonIdr:
                ReadSlice(ref br, type);
                DerivePoc(type, tid);
                break;
        }
        return type;
    }

    /// <summary>end_of_access_unit_found: the slice just read ends an access unit.</summary>
    public bool EndsAccessUnit(int type) => type == EvcNal.Idr || type == EvcNal.NonIdr && (Sps!.Profile == 0 || _poc != _previousPoc);

    private static void Hrd(ref BitReader br)
    {
        uint count = br.ReadUe();
        if (count >= 32) throw Bad("HRD parameters");
        br.Skip(8);
        for (int i = 0; i <= count; i++)
        {
            br.ReadUe();
            br.ReadUe();
            br.Skip(1);
        }
        br.Skip(20);
    }

    private static void Vui(ref BitReader br, EvcSps s)
    {
        if (br.ReadBit() && br.Read(8) == 255) br.Skip(32);
        if (br.ReadBit()) br.Skip(1);
        if (br.ReadBit())
        {
            br.Skip(4);
            if (br.ReadBit()) br.Skip(24);
        }
        if (br.ReadBit())
        {
            br.ReadUe();
            br.ReadUe();
        }
        br.Skip(2);
        s.Timing = br.ReadBit();
        if (s.Timing)
        {
            s.UnitsInTick = br.Read(32);
            s.TimeScale = br.Read(32);
            br.Skip(1);
        }
        bool nal = br.ReadBit();
        if (nal) Hrd(ref br);
        bool vcl = br.ReadBit();
        if (vcl) Hrd(ref br);
        // Nothing that follows is used, and nothing can fail
    }

    private static void ReferenceList(ref BitReader br, EvcSps s)
    {
        uint count = br.ReadUe();
        if (count > s.MaxDecPicBuffering) throw Bad("reference picture list");
        for (int i = 0; i < count; i++)
            if (br.ReadUe() != 0) br.Skip(1);
    }

    private void ReadSps(ref BitReader br)
    {
        uint id = br.ReadUe();
        if (id >= MaxSps) throw Bad("SPS id");
        var s = new EvcSps { Profile = (int)br.Read(8), Level = (int)br.Read(8) };
        br.Skip(64); // toolset_idc
        s.ChromaFormat = (int)br.ReadUe();
        if ((uint)s.ChromaFormat > 3) throw Bad("chroma format");
        (s.Width, s.Height) = ((int)br.ReadUe(), (int)br.ReadUe());
        (s.BitDepthLuma, s.BitDepthChroma) = ((int)br.ReadUe() + 8, (int)br.ReadUe() + 8);
        if (br.ReadBit()) // btt
            for (int i = 0; i < 5; i++) br.ReadUe();
        if (br.ReadBit()) // suco
            for (int i = 0; i < 2; i++) br.ReadUe();
        if (br.ReadBit()) // admvp: affine, amvr, dmvr, mmvd, hmvp
        {
            br.Skip(3);
            s.Mmvd = br.ReadBit();
            br.Skip(1);
        }
        if (br.ReadBit() && br.ReadBit()) br.ReadUe(); // eipd, ibc
        if (br.ReadBit()) br.Skip(1); // cm_init, adcc
        if (br.ReadBit()) br.Skip(1); // iqt, ats
        br.Skip(1); // addb
        s.Alf = br.ReadBit();
        br.Skip(1); // htdf
        bool rpl = br.ReadBit();
        s.Pocs = br.ReadBit();
        br.Skip(2); // dquant, dra
        if (s.Pocs)
        {
            uint n = br.ReadUe();
            if (n > 12) throw Bad("picture order count length");
            s.Log2MaxPocLsb = (int)n + 4;
        }
        if (!s.Pocs || !rpl)
        {
            uint n = br.ReadUe();
            if (n > 5) throw Bad("sub GOP length");
            s.Log2SubGop = (int)n;
            if (n == 0) br.ReadUe();
        }
        if (!rpl) br.ReadUe();
        else
        {
            uint n = br.ReadUe();
            if (n > 15) throw Bad("picture buffer size");
            s.MaxDecPicBuffering = (int)n;
            br.Skip(1);
            bool same = br.ReadBit();
            for (int list = 0; list < (same ? 1 : 2); list++)
            {
                uint count = br.ReadUe();
                if (count >= 64) throw Bad("number of reference picture lists");
                for (int i = 0; i < count; i++) ReferenceList(ref br, s);
            }
        }
        s.Cropping = br.ReadBit();
        if (s.Cropping) (s.CropLeft, s.CropRight, s.CropTop, s.CropBottom) = (br.ReadUe(), br.ReadUe(), br.ReadUe(), br.ReadUe());
        if (s.ChromaFormat != 0 && br.ReadBit())
        {
            bool same = br.ReadBit();
            br.Skip(1);
            for (int i = 0; i < (same ? 1 : 2); i++)
            {
                uint points = br.ReadUe();
                if (points >= 58) throw Bad("chroma QP table");
                for (int j = 0; j <= points; j++)
                {
                    br.Skip(6);
                    br.ReadSe();
                }
            }
        }
        if (br.ReadBit()) Vui(ref br, s);
        _sps[id] = s;
    }

    private void ReadPps(ref BitReader br)
    {
        uint id = br.ReadUe();
        if (id >= MaxPps) throw Bad("PPS id");
        uint sps = br.ReadUe();
        if (sps >= MaxSps) throw Bad("SPS id");
        var p = new EvcPps { SpsId = (int)sps };
        br.ReadUe();
        br.ReadUe();
        br.ReadUe();
        br.Skip(1);
        p.SingleTile = br.ReadBit();
        int columns = 1, rows = 1;
        if (!p.SingleTile)
        {
            uint c = br.ReadUe(), r = br.ReadUe();
            if (c >= 20 || r >= 22) throw Bad("number of tiles");
            (columns, rows) = ((int)c + 1, (int)r + 1);
            if (!br.ReadBit())
                for (int i = 0; i < columns + rows - 2; i++) br.ReadUe();
            br.Skip(1);
            br.ReadUe();
        }
        uint length = br.ReadUe();
        if (length > 15) throw Bad("tile id length");
        p.TileIdLength = (int)length + 1;
        if (br.ReadBit())
            for (int i = 0; i < rows * columns; i++) br.Skip(p.TileIdLength);
        if (br.ReadBit()) br.Skip(5); // DRA
        p.ArbitrarySlice = br.ReadBit();
        _pps[id] = p;
    }

    /// <summary>ff_evc_parse_slice_header.</summary>
    private void ReadSlice(ref BitReader br, int type)
    {
        uint id = br.ReadUe();
        if (id >= MaxPps || _pps[id] is not { } pps || _sps[pps.SpsId] is not { } sps) throw Bad("parameter set of a slice");
        bool single = true;
        if (!pps.SingleTile)
        {
            single = br.ReadBit();
            br.Skip(pps.TileIdLength);
        }
        if (!single)
        {
            if (!(pps.ArbitrarySlice && br.ReadBit())) br.Skip(pps.TileIdLength);
            else
            {
                uint tiles = br.ReadUe();
                if (tiles > 22 * 20 - 2) throw Bad("number of tiles");
                for (int i = 0; i <= tiles; i++) br.ReadUe();
            }
        }
        int sliceType = (int)br.ReadUe();
        if (type == EvcNal.Idr) br.Skip(1);
        if (sps.Mmvd && sliceType is 0 or 1) br.Skip(1);
        if (sps.Alf)
        {
            int chroma = 0;
            bool alf = br.ReadBit();
            if (alf)
            {
                br.Skip(6);
                chroma = (int)br.Read(2);
                if (sps.ChromaFormat is 1 or 2 && chroma > 0) br.Skip(5);
            }
            if (sps.ChromaFormat == 3)
            {
                // The flags come from the value before the next element, as in C
                if (!alf) br.Skip(2);
                if ((chroma & 1) != 0) br.Skip(6);
                if ((chroma & 2) != 0) br.Skip(6);
            }
        }
        _pocLsb = type != EvcNal.Idr && sps.Pocs ? (int)br.Read(sps.Log2MaxPocLsb) : 0;
        (Sps, SliceType) = (sps, sliceType);
    }

    private static int Log2(int v) => BitOperations.Log2((uint)v | 1);

    /// <summary>ff_evc_derive_poc.</summary>
    private void DerivePoc(int type, int tid)
    {
        var sps = Sps!;
        if (sps.Pocs)
        {
            int msb = 0;
            _previousPoc = _poc;
            if (type != EvcNal.Idr)
            {
                int max = 1 << sps.Log2MaxPocLsb, lsb = _poc & max - 1;
                msb = _poc - lsb;
                if (_pocLsb < lsb && lsb - _pocLsb >= max / 2) msb += max;
                else if (_pocLsb > lsb && _pocLsb - lsb > max / 2) msb -= max;
            }
            _poc = msb + _pocLsb;
            return;
        }
        if (type == EvcNal.Idr)
        {
            (_poc, _docOffset) = (0, -1);
            return;
        }
        int length = 1 << sps.Log2SubGop;
        if (tid > (length > 1 ? 1 + Log2(length - 1) : 0)) throw Bad("temporal id");
        if (tid == 0)
        {
            _previousPoc = _poc = _previousPoc + length;
            _docOffset = 0;
            return;
        }
        _docOffset = (_docOffset + 1) % length;
        int expected = _docOffset == 0 ? 0 : 1 + Log2(_docOffset);
        if (_docOffset == 0) _previousPoc += length;
        while (tid != expected)
        {
            _docOffset = (_docOffset + 1) % length;
            expected = _docOffset == 0 ? 0 : 1 + Log2(_docOffset);
        }
        _poc = _previousPoc + (int)(length * ((2.0 * _docOffset + 1) / (1 << tid) - 2));
    }
}
