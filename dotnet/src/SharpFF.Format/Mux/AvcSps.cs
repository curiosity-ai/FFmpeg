// Port of ff_avc_decode_sps of libavformat/avc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>H264SPS of libavformat: what muxers need of an H.264 sequence parameter set.</summary>
internal sealed class AvcSps
{
    public int ProfileIdc, LevelIdc, ConstraintSetFlags, ChromaFormatIdc = 1, BitDepthLuma = 8, BitDepthChroma = 8;
    public int Primaries, Transfer, Matrix;
    public bool FrameMbsOnly, VideoSignalType, FullRange, ColourDescription;
    public Rational Sar = new(1, 1);

    /// <param name="d">The NAL unit after its type byte.</param>
    public static AvcSps Parse(ReadOnlySpan<byte> d)
    {
        var rbsp = new byte[d.Length + 8];
        int n = 0;
        for (int i = 0; i < d.Length; i++)
        {
            if (i >= 2 && i < d.Length - 1 && d[i] == 3 && d[i - 1] == 0 && d[i - 2] == 0) continue;
            rbsp[n++] = d[i];
        }
        var br = new BitReader(rbsp.AsSpan(0, n));
        var s = new AvcSps { ProfileIdc = (int)br.Read(8) };
        for (int i = 0; i < 6; i++) s.ConstraintSetFlags |= (int)br.Read(1) << i;
        br.Skip(2);
        s.LevelIdc = (int)br.Read(8);
        Ue(ref br);
        if (s.ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134)
        {
            s.ChromaFormatIdc = Ue(ref br);
            if (s.ChromaFormatIdc == 3) br.Skip(1);
            s.BitDepthLuma = Ue(ref br) + 8;
            s.BitDepthChroma = Ue(ref br) + 8;
            br.Skip(1);
            if (br.ReadBit())
                for (int i = 0; i < (s.ChromaFormatIdc != 3 ? 8 : 12); i++)
                {
                    if (!br.ReadBit()) continue;
                    int last = 8, next = 8;
                    for (int j = 0; j < (i < 6 ? 16 : 64); j++)
                    {
                        if (next != 0) next = last + Se(ref br) & 0xff;
                        if (next != 0) last = next;
                    }
                }
        }
        Ue(ref br);
        int poc = Ue(ref br);
        if (poc == 0) Ue(ref br);
        else if (poc == 1)
        {
            br.Skip(1);
            Ue(ref br);
            Ue(ref br);
            for (int c = Ue(ref br); c > 0 && br.BitsLeft > 0; c--) Ue(ref br);
        }
        Ue(ref br);
        br.Skip(1);
        Ue(ref br);
        Ue(ref br);
        s.FrameMbsOnly = br.ReadBit();
        if (!s.FrameMbsOnly) br.Skip(1);
        br.Skip(1);
        if (br.ReadBit()) for (int i = 0; i < 4; i++) Ue(ref br);
        if (!br.ReadBit()) return s;
        if (br.ReadBit())
        {
            int idc = (int)br.Read(8);
            if (idc == 0xff) s.Sar = new((int)br.Read(16), (int)br.Read(16));
            else if (2 * idc < SarTable.Length) s.Sar = new(SarTable[2 * idc], SarTable[2 * idc + 1]);
            if (s.Sar.Den == 0) s.Sar = new(1, 1);
        }
        if (br.ReadBit()) br.Skip(1);
        if (!(s.VideoSignalType = br.ReadBit())) return s;
        br.Skip(3);
        s.FullRange = br.ReadBit();
        if (!(s.ColourDescription = br.ReadBit())) return s;
        (s.Primaries, s.Transfer, s.Matrix) = ((int)br.Read(8), (int)br.Read(8), (int)br.Read(8));
        return s;
    }

    private static ReadOnlySpan<byte> SarTable => [0, 1, 1, 1, 12, 11, 10, 11, 16, 11, 40, 33, 24, 11, 20, 11, 32, 11, 80, 33, 18, 11, 15, 11, 64, 33, 160, 99, 4, 3, 3, 2, 2, 1];

    private static int Ue(ref BitReader b)
    {
        int z = 0;
        while (z < 32 && !b.ReadBit()) z++;
        return z is 0 or 32 ? 0 : (int)((1u << z) - 1 + b.Read(z));
    }

    private static int Se(ref BitReader b)
    {
        int v = Ue(ref b);
        return (v & 1) != 0 ? (int)((uint)v + 1 >> 1) : -(v >> 1);
    }
}
