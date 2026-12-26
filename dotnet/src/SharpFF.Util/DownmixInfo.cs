// Port of libavutil/downmix_info.h (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Util;

/// <summary>AVDownmixType.</summary>
public enum DownmixType { Unknown, LoRo, LtRt, ProLogic2 }

/// <summary>AVDownmixInfo: linear mix levels carried as frame side data by AC-3 and other decoders.</summary>
public readonly record struct DownmixInfo(DownmixType Preferred, double Center, double CenterLtRt, double Surround, double SurroundLtRt, double Lfe)
{
    /// <summary>AV_FRAME_DATA_DOWNMIX_INFO.</summary>
    public const int SideDataType = 4;

    /// <summary>AV_FRAME_DATA_DOWNMIX_MATRIX.</summary>
    public const int MatrixSideDataType = 37;

    /// <summary>The coefficients [out * inputs + in] of an AVDownmixMatrix; null if the data is invalid.</summary>
    public static double[]? Matrix(ReadOnlySpan<byte> d)
    {
        if (d.Length < 24) return null;
        int n = BinaryPrimitives.ReadInt32LittleEndian(d[8..]);
        long o = BinaryPrimitives.ReadInt64LittleEndian(d[16..]);
        if (n <= 0 || o < 24 || o + 8L * n > d.Length) return null;
        var m = new double[n];
        for (int i = 0; i < n; i++) m[i] = BinaryPrimitives.ReadDoubleLittleEndian(d[((int)o + 8 * i)..]);
        return m;
    }

    public SideData ToSideData()
    {
        var d = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(d, (int)Preferred);
        ReadOnlySpan<double> v = [Center, CenterLtRt, Surround, SurroundLtRt, Lfe];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteDoubleLittleEndian(d.AsSpan(8 + 8 * i), v[i]);
        return new(SideDataType, d);
    }

    public static DownmixInfo? From(List<SideData>? list)
    {
        if (list is null) return null;
        foreach (var s in list)
            if (s.Type == SideDataType && s.Data.Length >= 48)
                return new((DownmixType)BinaryPrimitives.ReadInt32LittleEndian(s.Data), D(s, 0), D(s, 1), D(s, 2), D(s, 3), D(s, 4));
        return null;
        static double D(SideData s, int i) => BinaryPrimitives.ReadDoubleLittleEndian(s.Data.AsSpan(8 + 8 * i));
    }
}
