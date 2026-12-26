// Port of libavutil/hdr_dynamic_metadata.c and libavcodec/dynamic_hdr_vivid.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.HdrMetadata;

/// <summary>Fields of a C structure in a byte array, which is how side data is stored.</summary>
public readonly ref struct StructBytes(Span<byte> data)
{
    private readonly Span<byte> _d = data;
    public byte this[int offset] { get => _d[offset]; set => _d[offset] = value; }
    public int I32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(_d[offset..]);
    public void I32(int offset, int v) => BinaryPrimitives.WriteInt32LittleEndian(_d[offset..], v);
    public ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(_d[offset..]);
    public void U16(int offset, uint v) => BinaryPrimitives.WriteUInt16LittleEndian(_d[offset..], (ushort)v);
    public long I64(int offset) => BinaryPrimitives.ReadInt64LittleEndian(_d[offset..]);
    public void I64(int offset, long v) => BinaryPrimitives.WriteInt64LittleEndian(_d[offset..], v);
    public Rational Q(int offset) => new(I32(offset), I32(offset + 4));
    public void Q(int offset, uint num, int den) { I32(offset, (int)num); I32(offset + 4, den); }
    public StructBytes From(int offset) => new(_d[offset..]);
}

/// <summary>AVDynamicHDRPlus (SMPTE 2094-40). Offsets of the fields, and the conversion from and to ITU-T T.35 payloads.</summary>
public static class HdrPlus
{
    public const int Size = 11304, MaxPayload = 907, WindowSize = 428;
    /// <summary>AVDynamicHDRPlus.</summary>
    public const int Version = 1, Windows = 2, Params = 4, TargetLuminance = 1288, TargetFlag = 1296, TargetPeak = 1300, MasterFlag = 6300, MasterPeak = 6304;
    /// <summary>AVHDRPlusColorTransformParams.</summary>
    public const int EllipseX = 32, EllipseY = 34, Rotation = 36, SemiMajorInternal = 38, SemiMajorExternal = 40, SemiMinorExternal = 42, Overlap = 44,
        MaxScl = 48, AverageMaxRgb = 72, PercentileCount = 80, Percentiles = 84, BrightPixels = 264, ToneMapping = 272, KneeX = 276, KneeY = 284,
        AnchorCount = 292, Anchors = 296, SaturationFlag = 416, SaturationWeight = 420;

    private static void Need(in BitReader b, int bits)
    {
        if (b.BitsLeft < bits) throw SharpFFException.InvalidData("HDR10+ metadata too short");
    }

    /// <summary>av_dynamic_hdr_plus_from_t35.</summary>
    public static byte[] Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length > MaxPayload)
        {
            if (d[MaxPayload..].ContainsAnyExcept((byte)0)) throw SharpFFException.InvalidData("HDR10+ metadata too long");
            d = d[..MaxPayload];
        }
        var data = new byte[Size];
        var s = new StructBytes(data);
        var b = new BitReader(d);
        Need(b, 10);
        s[Version] = (byte)b.Read(8);
        int windows = s[Windows] = (byte)b.Read(2);
        if (windows == 0) throw SharpFFException.InvalidData("HDR10+ metadata without windows");
        Need(b, 153 * (windows - 1));
        for (int w = 1; w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            for (int i = 0; i < 4; i++) p.Q(8 * i, b.Read(16), 1);
            p.U16(EllipseX, b.Read(16));
            p.U16(EllipseY, b.Read(16));
            p[Rotation] = (byte)b.Read(8);
            p.U16(SemiMajorInternal, b.Read(16));
            p.U16(SemiMajorExternal, b.Read(16));
            p.U16(SemiMinorExternal, b.Read(16));
            p.I32(Overlap, (int)b.Read(1));
        }
        Need(b, 28);
        s.Q(TargetLuminance, b.Read(27), 1);
        ReadPeaks(ref b, s, TargetFlag, TargetPeak);
        for (int w = 0; w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            Need(b, 72);
            for (int i = 0; i < 4; i++) p.Q(MaxScl + 8 * i, b.Read(17), 100000);
            int count = p[PercentileCount] = (byte)b.Read(4);
            Need(b, count * 24);
            for (int i = 0; i < count; i++)
            {
                p[Percentiles + 12 * i] = (byte)b.Read(7);
                p.Q(Percentiles + 12 * i + 4, b.Read(17), 100000);
            }
            Need(b, 10);
            p.Q(BrightPixels, b.Read(10), 1000);
        }
        Need(b, 1);
        ReadPeaks(ref b, s, MasterFlag, MasterPeak);
        for (int w = 0; w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            Need(b, 1);
            if ((p[ToneMapping] = (byte)b.Read(1)) != 0)
            {
                Need(b, 28);
                p.Q(KneeX, b.Read(12), 4095);
                p.Q(KneeY, b.Read(12), 4095);
                int count = p[AnchorCount] = (byte)b.Read(4);
                Need(b, count * 10);
                for (int i = 0; i < count; i++) p.Q(Anchors + 8 * i, b.Read(10), 1023);
            }
            Need(b, 1);
            if ((p[SaturationFlag] = (byte)b.Read(1)) == 0) continue;
            Need(b, 6);
            p.Q(SaturationWeight, b.Read(6), 8);
        }
        return data;
    }

    private static void ReadPeaks(ref BitReader b, StructBytes s, int flag, int table)
    {
        if ((s[flag] = (byte)b.Read(1)) == 0) return;
        Need(b, 10);
        int rows = (int)b.Read(5), cols = (int)b.Read(5);
        if (rows is < 2 or > 25 || cols is < 2 or > 25) throw SharpFFException.InvalidData("HDR10+ peak luminance table of invalid size");
        (s[flag + 1], s[flag + 2]) = ((byte)rows, (byte)cols);
        Need(b, rows * cols * 4);
        for (int i = 0; i < rows; i++)
            for (int j = 0; j < cols; j++) s.Q(table + 8 * (25 * i + j), b.Read(4), 15);
    }

    /// <summary>av_dynamic_hdr_plus_to_t35; returns the size, at most <see cref="MaxPayload"/>.</summary>
    public static int Write(byte[] data, Span<byte> output)
    {
        if (data.Length < Size) throw SharpFFException.InvalidArgument("HDR10+ metadata too short");
        var s = new StructBytes(data);
        int windows = s[Windows];
        bool ok = windows <= 3;
        for (int w = 0; ok && w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            ok = p[PercentileCount] <= 15 && (p[ToneMapping] == 0 || p[AnchorCount] <= 15);
        }
        if (!ok || s[TargetFlag] != 0 && (s[TargetFlag + 1] > 25 || s[TargetFlag + 2] > 25) || s[MasterFlag] != 0 && (s[MasterFlag + 1] > 25 || s[MasterFlag + 2] > 25))
            throw SharpFFException.InvalidArgument("invalid HDR10+ metadata");
        var b = new BitWriter(output);
        b.Write(8, 1);
        b.Write(2, (uint)windows);
        for (int w = 1; w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            for (int i = 0; i < 4; i++) b.Write(16, Fixed(p.Q(8 * i), 1) & 0xFFFF);
            b.Write(16, p.U16(EllipseX));
            b.Write(16, p.U16(EllipseY));
            b.Write(8, p[Rotation]);
            b.Write(16, p.U16(SemiMajorInternal));
            b.Write(16, p.U16(SemiMajorExternal));
            b.Write(16, p.U16(SemiMinorExternal));
            b.Write(1, (uint)p.I32(Overlap) & 1);
        }
        b.Write(27, Fixed(s.Q(TargetLuminance), 1) & 0x7FFFFFF);
        WritePeaks(ref b, s, TargetFlag, TargetPeak);
        for (int w = 0; w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            for (int i = 0; i < 4; i++) b.Write(17, Fixed(p.Q(MaxScl + 8 * i), 100000) & 0x1FFFF);
            b.Write(4, p[PercentileCount]);
            for (int i = 0; i < p[PercentileCount]; i++)
            {
                b.Write(7, p[Percentiles + 12 * i] & 127u);
                b.Write(17, Fixed(p.Q(Percentiles + 12 * i + 4), 100000) & 0x1FFFF);
            }
            b.Write(10, Fixed(p.Q(BrightPixels), 1000) & 1023);
        }
        WritePeaks(ref b, s, MasterFlag, MasterPeak);
        for (int w = 0; w < windows; w++)
        {
            var p = s.From(Params + w * WindowSize);
            b.WriteBit(p[ToneMapping] != 0);
            if (p[ToneMapping] != 0)
            {
                b.Write(12, Fixed(p.Q(KneeX), 4095) & 4095);
                b.Write(12, Fixed(p.Q(KneeY), 4095) & 4095);
                b.Write(4, p[AnchorCount]);
                for (int i = 0; i < p[AnchorCount]; i++) b.Write(10, Fixed(p.Q(Anchors + 8 * i), 1023) & 1023);
            }
            b.WriteBit(p[SaturationFlag] != 0);
            if (p[SaturationFlag] != 0) b.Write(6, Fixed(p.Q(SaturationWeight), 8) & 63);
        }
        b.Flush();
        return b.BytesWritten;
    }

    private static void WritePeaks(ref BitWriter b, StructBytes s, int flag, int table)
    {
        b.WriteBit(s[flag] != 0);
        if (s[flag] == 0) return;
        b.Write(5, s[flag + 1]);
        b.Write(5, s[flag + 2]);
        for (int i = 0; i < s[flag + 1]; i++)
            for (int j = 0; j < s[flag + 2]; j++) b.Write(4, Fixed(s.Q(table + 8 * (25 * i + j)), 15) & 15);
    }

    private static uint Fixed(Rational q, int den) => q.Den != 0 ? (uint)((long)q.Num * den / q.Den) : throw SharpFFException.InvalidArgument("invalid number in the HDR10+ metadata");
}

/// <summary>AVDynamicHDRSmpte2094App5 (SMPTE 2094-50).</summary>
public static class HdrApp5
{
    public const int Size = 890;
    public const int Version = 0, MinVersion = 1, CustomWhite = 2, Adaptive = 3, White = 4, Headroom = 6, UseWhite = 8, Images = 9, SpaceFlag = 10, CommonMix = 11,
        CommonCurve = 12, Chromaticities = 14, Headrooms = 30, MixType = 38, HasCoefficient = 42, Coefficients = 66, PointCount = 114, Pchip = 118,
        X = 122, Y = 378, Theta = 634;

    private static uint Get(ref BitReader b, int bits) => b.BitsLeft >= bits ? b.Read(bits) : throw SharpFFException.InvalidData("SMPTE 2094-50 metadata too short");
    private static void Zero(ref BitReader b, int bits)
    {
        if (Get(ref b, bits) != 0) throw SharpFFException.InvalidData("reserved bits set in SMPTE 2094-50 metadata");
    }

    /// <summary>av_dynamic_hdr_smpte2094_app5_from_t35.</summary>
    public static byte[] Parse(ReadOnlySpan<byte> d)
    {
        var data = new byte[Size];
        var s = new StructBytes(data);
        var b = new BitReader(d);
        s[Version] = (byte)Get(ref b, 3);
        s[MinVersion] = (byte)Get(ref b, 3);
        Zero(ref b, 2);
        s[CustomWhite] = (byte)Get(ref b, 1);
        s[Adaptive] = (byte)Get(ref b, 1);
        Zero(ref b, 6);
        if (s[CustomWhite] != 0) s.U16(White, Get(ref b, 16));
        if (s[Adaptive] == 0) return data;
        s.U16(Headroom, Get(ref b, 16));
        if ((s[UseWhite] = (byte)Get(ref b, 1)) != 0)
        {
            Zero(ref b, 7);
            return data;
        }
        int images = s[Images] = (byte)Get(ref b, 3);
        if (images > 4) throw SharpFFException.InvalidData("too many images in SMPTE 2094-50 metadata");
        s[SpaceFlag] = (byte)Get(ref b, 2);
        s[CommonMix] = (byte)Get(ref b, 1);
        s[CommonCurve] = (byte)Get(ref b, 1);
        if (s[SpaceFlag] == 3) for (int r = 0; r < 8; r++) s.U16(Chromaticities + 2 * r, Get(ref b, 16));
        for (int a = 0; a < images; a++)
        {
            s.U16(Headrooms + 2 * a, Get(ref b, 16));
            if (a == 0 || s[CommonMix] == 0)
            {
                if ((s[MixType + a] = (byte)Get(ref b, 2)) != 3) Zero(ref b, 6);
                else
                {
                    for (int k = 0; k < 6; k++) s[HasCoefficient + 6 * a + k] = (byte)Get(ref b, 1);
                    for (int k = 0; k < 6; k++) if (s[HasCoefficient + 6 * a + k] != 0) s.U16(Coefficients + 12 * a + 2 * k, Get(ref b, 16));
                }
            }
            else if ((s[MixType + a] = s[MixType]) == 3)
            {
                data.AsSpan(HasCoefficient, 6).CopyTo(data.AsSpan(HasCoefficient + 6 * a));
                data.AsSpan(Coefficients, 12).CopyTo(data.AsSpan(Coefficients + 12 * a));
            }
            if (a == 0 || s[CommonCurve] == 0)
            {
                s[PointCount + a] = (byte)Get(ref b, 5);
                s[Pchip + a] = (byte)Get(ref b, 1);
                Zero(ref b, 2);
                Points(ref b, s, X, a);
            }
            else
            {
                (s[PointCount + a], s[Pchip + a]) = (s[PointCount], s[Pchip]);
                data.AsSpan(X, 2 * s[PointCount] + 2).CopyTo(data.AsSpan(X + 64 * a));
            }
            Points(ref b, s, Y, a);
            if (s[Pchip + a] == 0) Points(ref b, s, Theta, a);
        }
        return data;
    }

    private static void Points(ref BitReader b, StructBytes s, int table, int a)
    {
        for (int c = 0; c <= s[PointCount + a]; c++) s.U16(table + 64 * a + 2 * c, Get(ref b, 16));
    }

    private static void Points(ref BitWriter b, StructBytes s, int table, int a)
    {
        for (int c = 0; c <= s[PointCount + a]; c++) b.Write(16, s.U16(table + 64 * a + 2 * c));
    }

    /// <summary>av_dynamic_hdr_smpte2094_app5_to_t35; returns the size, at most <see cref="Size"/>.</summary>
    public static int Write(byte[] data, Span<byte> output)
    {
        if (data.Length < Size) throw SharpFFException.InvalidArgument("SMPTE 2094-50 metadata too short");
        var s = new StructBytes(data);
        if (s[Version] >= 8 || s[MinVersion] >= 3 || s[Images] > 4 || data.AsSpan(PointCount, 4).ContainsAnyExceptInRange((byte)0, (byte)31)) throw SharpFFException.InvalidData("invalid SMPTE 2094-50 metadata");
        var b = new BitWriter(output);
        b.Write(3, s[Version]);
        b.Write(3, s[MinVersion]);
        b.Write(2, 0);
        b.WriteBit(s[CustomWhite] != 0);
        b.WriteBit(s[Adaptive] != 0);
        b.Write(6, 0);
        if (s[CustomWhite] != 0) b.Write(16, s.U16(White));
        if (s[Adaptive] != 0)
        {
            b.Write(16, s.U16(Headroom));
            b.WriteBit(s[UseWhite] != 0);
            if (s[UseWhite] != 0) b.Write(7, 0);
            else WriteImages(ref b, s);
        }
        b.Flush();
        return b.BytesWritten;
    }

    private static void WriteImages(ref BitWriter b, StructBytes s)
    {
        b.Write(3, s[Images]);
        b.Write(2, s[SpaceFlag] & 3u);
        b.WriteBit(s[CommonMix] != 0);
        b.WriteBit(s[CommonCurve] != 0);
        if (s[SpaceFlag] == 3) for (int r = 0; r < 8; r++) b.Write(16, s.U16(Chromaticities + 2 * r));
        for (int a = 0; a < s[Images]; a++)
        {
            b.Write(16, s.U16(Headrooms + 2 * a));
            if (a == 0 || s[CommonMix] == 0)
            {
                b.Write(2, s[MixType + a] & 3u);
                if (s[MixType + a] != 3) b.Write(6, 0);
                else
                {
                    for (int k = 0; k < 6; k++) b.WriteBit(s[HasCoefficient + 6 * a + k] != 0);
                    for (int k = 0; k < 6; k++) if (s[HasCoefficient + 6 * a + k] != 0) b.Write(16, s.U16(Coefficients + 12 * a + 2 * k));
                }
            }
            if (a == 0 || s[CommonCurve] == 0)
            {
                b.Write(5, s[PointCount + a]);
                b.WriteBit(s[Pchip + a] != 0);
                b.Write(2, 0);
                Points(ref b, s, X, a);
            }
            Points(ref b, s, Y, a);
            if (s[Pchip + a] == 0) Points(ref b, s, Theta, a);
        }
    }
}

/// <summary>AVDynamicHDRVivid (T/UWA 005.1).</summary>
public static class HdrVivid
{
    public const int Size = 1372, WindowSize = 456, CurveSize = 172, SplineSize = 44;
    public const int StartCode = 0, Windows = 1, Params = 4;
    /// <summary>AVHDRVividColorTransformParams, which starts with four rational numbers.</summary>
    public const int ToneMapping = 32, CurveCount = 36, Curves = 40, SaturationFlag = 384, SaturationCount = 388, SaturationGain = 392;
    /// <summary>AVHDRVividColorToneMappingParams.</summary>
    public const int TargetLuminance = 0, BaseFlag = 8, BaseParams = 12, K1 = 52, DeltaMode = 64, Delta = 68, SplineFlag = 76, SplineCount = 80, Splines = 84;

    private static void Need(in BitReader b, int bits)
    {
        if (b.BitsLeft < bits) throw SharpFFException.InvalidData("HDR Vivid metadata too short");
    }

    /// <summary>ff_parse_itu_t_t35_to_dynamic_hdr_vivid.</summary>
    public static byte[] Parse(ReadOnlySpan<byte> d)
    {
        var data = new byte[Size];
        var s = new StructBytes(data);
        var b = new BitReader(d);
        Need(b, 8);
        s[StartCode] = (byte)b.Read(8);
        if (s[StartCode] is 0 or > 7) return data;
        s[Windows] = 1;
        var p = s.From(Params);
        Need(b, 48);
        for (int i = 0; i < 4; i++) p.Q(8 * i, b.Read(12), 4095);
        Need(b, 2);
        p.I32(ToneMapping, (int)b.Read(1));
        if (p.I32(ToneMapping) != 0)
        {
            Need(b, 1);
            int curves = (int)b.Read(1) + 1;
            p.I32(CurveCount, curves);
            for (int i = 0; i < curves; i++) Curve(ref b, p.From(Curves + i * CurveSize));
        }
        Need(b, 1);
        p.I32(SaturationFlag, (int)b.Read(1));
        if (p.I32(SaturationFlag) == 0) return data;
        Need(b, 3);
        int gains = (int)b.Read(3);
        p.I32(SaturationCount, gains);
        Need(b, gains * 8);
        for (int i = 0; i < gains; i++) p.Q(SaturationGain + 8 * i, b.Read(8), 128);
        return data;
    }

    private static void Curve(ref BitReader b, StructBytes t)
    {
        Need(b, 13);
        t.Q(TargetLuminance, b.Read(12), 4095);
        t.I32(BaseFlag, (int)b.Read(1));
        if (t.I32(BaseFlag) != 0)
        {
            Need(b, 64);
            ReadOnlySpan<short> bits = [14, 6, 10, 10, 6], den = [16383, 10, 1023, 1023, 10];
            for (int i = 0; i < 5; i++) t.Q(BaseParams + 8 * i, b.Read(bits[i]), den[i]);
            t.I32(K1, (int)b.Read(2));
            t.I32(K1 + 4, (int)b.Read(2));
            t.I32(K1 + 8, (int)b.Read(4));
            t.I32(DeltaMode, (int)b.Read(3));
            t.Q(Delta, b.Read(7), 127);
        }
        Need(b, 1);
        t.I32(SplineFlag, (int)b.Read(1));
        if (t.I32(SplineFlag) == 0) return;
        Need(b, 1);
        int splines = (int)b.Read(1) + 1;
        t.I32(SplineCount, splines);
        for (int j = 0; j < splines; j++)
        {
            var q = t.From(Splines + j * SplineSize);
            Need(b, 42);
            int mode = (int)b.Read(2);
            q.I32(0, mode);
            if (mode is 0 or 2)
            {
                Need(b, 48);
                q.Q(4, b.Read(8), 255);
            }
            q.Q(12, b.Read(12), 4095);
            q.Q(20, b.Read(10), 1023);
            q.Q(28, b.Read(10), 1023);
            q.Q(36, b.Read(8), 255);
        }
    }
}
