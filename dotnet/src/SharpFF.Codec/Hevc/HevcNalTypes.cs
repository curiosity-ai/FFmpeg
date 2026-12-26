// Port of the unit and slice types of libavcodec/hevc/hevc.h (LGPL-2.1-or-later).
namespace SharpFF.Codec.Hevc;

internal static class NalUnit
{
    public const int TrailN = 0, TrailR = 1, TsaN = 2, StsaN = 4, RadlN = 6, RadlR = 7, RaslN = 8, RaslR = 9;
    public const int BlaWLp = 16, BlaWRadl = 17, BlaNLp = 18, IdrWRadl = 19, IdrNLp = 20, Cra = 21, RsvIrap23 = 23;
    public const int Vps = 32, Sps = 33, Pps = 34, Aud = 35, Eos = 36, Eob = 37, Fd = 38, SeiPrefix = 39, SeiSuffix = 40;

    public static bool IsIrap(int t) => t is >= BlaWLp and <= RsvIrap23;
    public static bool IsIdr(int t) => t is IdrWRadl or IdrNLp;
    public static bool IsBla(int t) => t is >= BlaWLp and <= BlaNLp;
    /// <summary>The slice types the decoder handles; reserved ones are skipped.</summary>
    public static bool IsSlice(int t) => t is <= RaslR or (>= BlaWLp and <= Cra);

    /// <summary>is_prev_tid0_pic (8.3.1).</summary>
    public static bool IsPrevTid0(int t, int temporalId) =>
        temporalId == 0 && t is not (TrailN or TsaN or StsaN or RadlN or RadlR or RaslN or RaslR);
}

internal static class SliceType
{
    public const int B = 0, P = 1, I = 2;
}
