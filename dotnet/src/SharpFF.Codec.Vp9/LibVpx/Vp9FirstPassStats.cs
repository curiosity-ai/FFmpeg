// Port of FIRSTPASS_STATS of libvpx vp9/encoder/vp9_firstpass_stats.h (BSD-3-Clause; Copyright (c) 2023 The WebM project authors).
using System.Buffers.Binary;

namespace SharpFF.Codec.LibVpx;

/// <summary>FIRSTPASS_STATS: what the first pass found out about a frame, in the layout of the statistics file.</summary>
internal struct Vp9FirstPassStats
{
    public const int Size = 27 * 8;

    public double Frame, Weight, IntraError, CodedError, SrCodedError, FrameNoiseEnergy, PcntInter, PcntMotion, PcntSecondRef, PcntNeutral, PcntIntraLow, PcntIntraHigh, IntraSkipPct,
        IntraSmoothPct, InactiveZoneRows, InactiveZoneCols, MvR, MvRAbs, MvC, MvCAbs, MvRv, MvCv, MvInOutCount, Duration, Count, NewMvCount;
    public long SpatialLayerId;

    /// <summary>accumulate_stats, and subtract_stats with a <paramref name="sign"/> of -1.</summary>
    public void Add(in Vp9FirstPassStats o, double sign)
    {
        Frame += sign * o.Frame;
        Weight += sign * o.Weight;
        IntraError += sign * o.IntraError;
        CodedError += sign * o.CodedError;
        SrCodedError += sign * o.SrCodedError;
        FrameNoiseEnergy += sign * o.FrameNoiseEnergy;
        PcntInter += sign * o.PcntInter;
        PcntMotion += sign * o.PcntMotion;
        PcntSecondRef += sign * o.PcntSecondRef;
        PcntNeutral += sign * o.PcntNeutral;
        PcntIntraLow += sign * o.PcntIntraLow;
        PcntIntraHigh += sign * o.PcntIntraHigh;
        IntraSkipPct += sign * o.IntraSkipPct;
        IntraSmoothPct += sign * o.IntraSmoothPct;
        InactiveZoneRows += sign * o.InactiveZoneRows;
        InactiveZoneCols += sign * o.InactiveZoneCols;
        MvR += sign * o.MvR;
        MvRAbs += sign * o.MvRAbs;
        MvC += sign * o.MvC;
        MvCAbs += sign * o.MvCAbs;
        MvRv += sign * o.MvRv;
        MvCv += sign * o.MvCv;
        MvInOutCount += sign * o.MvInOutCount;
        Duration += sign * o.Duration;
        Count += sign * o.Count;
        NewMvCount += sign * o.NewMvCount;
        if (sign > 0) SpatialLayerId = o.SpatialLayerId;
    }

    public readonly void Write(Span<byte> d)
    {
        ReadOnlySpan<double> v = [Frame, Weight, IntraError, CodedError, SrCodedError, FrameNoiseEnergy, PcntInter, PcntMotion, PcntSecondRef, PcntNeutral, PcntIntraLow, PcntIntraHigh,
            IntraSkipPct, IntraSmoothPct, InactiveZoneRows, InactiveZoneCols, MvR, MvRAbs, MvC, MvCAbs, MvRv, MvCv, MvInOutCount, Duration, Count, NewMvCount];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteDoubleLittleEndian(d[(8 * i)..], v[i]);
        BinaryPrimitives.WriteInt64LittleEndian(d[(8 * v.Length)..], SpatialLayerId);
    }

    public static Vp9FirstPassStats Read(ReadOnlySpan<byte> s)
    {
        Span<double> v = stackalloc double[26];
        for (int i = 0; i < v.Length; i++) v[i] = BinaryPrimitives.ReadDoubleLittleEndian(s[(8 * i)..]);
        return new()
        {
            Frame = v[0], Weight = v[1], IntraError = v[2], CodedError = v[3], SrCodedError = v[4], FrameNoiseEnergy = v[5], PcntInter = v[6], PcntMotion = v[7], PcntSecondRef = v[8],
            PcntNeutral = v[9], PcntIntraLow = v[10], PcntIntraHigh = v[11], IntraSkipPct = v[12], IntraSmoothPct = v[13], InactiveZoneRows = v[14], InactiveZoneCols = v[15], MvR = v[16],
            MvRAbs = v[17], MvC = v[18], MvCAbs = v[19], MvRv = v[20], MvCv = v[21], MvInOutCount = v[22], Duration = v[23], Count = v[24], NewMvCount = v[25],
            SpatialLayerId = BinaryPrimitives.ReadInt64LittleEndian(s[(8 * 26)..]),
        };
    }
}
