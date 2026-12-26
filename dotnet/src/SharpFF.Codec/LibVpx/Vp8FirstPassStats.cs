// Port of FIRSTPASS_STATS of libvpx vp8/encoder/onyx_int.h and firstpass.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;

namespace SharpFF.Codec.LibVpx;

/// <summary>What the first pass finds out about a picture, or the sum over several of them. The statistics file has these numbers in this order.</summary>
internal struct Vp8FirstPassStats
{
    public const int Size = 18 * 8;

    public double Frame, IntraError, CodedError, SsimWeightedPredErr, PcntInter, PcntMotion, PcntSecondRef, PcntNeutral, MvR, MvRAbs, MvC, MvCAbs, MvRv, MvCv, MvInOutCount, NewMvCount, Duration, Count;

    /// <summary>accumulate_stats, and subtract_stats with a <paramref name="sign"/> of -1.</summary>
    public void Add(in Vp8FirstPassStats o, double sign = 1)
    {
        Frame += sign * o.Frame;
        IntraError += sign * o.IntraError;
        CodedError += sign * o.CodedError;
        SsimWeightedPredErr += sign * o.SsimWeightedPredErr;
        PcntInter += sign * o.PcntInter;
        PcntMotion += sign * o.PcntMotion;
        PcntSecondRef += sign * o.PcntSecondRef;
        PcntNeutral += sign * o.PcntNeutral;
        MvR += sign * o.MvR;
        MvRAbs += sign * o.MvRAbs;
        MvC += sign * o.MvC;
        MvCAbs += sign * o.MvCAbs;
        MvRv += sign * o.MvRv;
        MvCv += sign * o.MvCv;
        MvInOutCount += sign * o.MvInOutCount;
        NewMvCount += sign * o.NewMvCount;
        Duration += sign * o.Duration;
        Count += sign * o.Count;
    }

    public readonly void Write(Stream to)
    {
        ReadOnlySpan<double> v = [Frame, IntraError, CodedError, SsimWeightedPredErr, PcntInter, PcntMotion, PcntSecondRef, PcntNeutral, MvR, MvRAbs, MvC, MvCAbs, MvRv, MvCv, MvInOutCount, NewMvCount, Duration, Count];
        Span<byte> d = stackalloc byte[Size];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteDoubleLittleEndian(d[(8 * i)..], v[i]);
        to.Write(d);
    }

    public static Vp8FirstPassStats Read(ReadOnlySpan<byte> s)
    {
        Span<double> v = stackalloc double[18];
        for (int i = 0; i < v.Length; i++) v[i] = BinaryPrimitives.ReadDoubleLittleEndian(s[(8 * i)..]);
        return new()
        {
            Frame = v[0], IntraError = v[1], CodedError = v[2], SsimWeightedPredErr = v[3], PcntInter = v[4], PcntMotion = v[5], PcntSecondRef = v[6], PcntNeutral = v[7], MvR = v[8],
            MvRAbs = v[9], MvC = v[10], MvCAbs = v[11], MvRv = v[12], MvCv = v[13], MvInOutCount = v[14], NewMvCount = v[15], Duration = v[16], Count = v[17],
        };
    }
}
