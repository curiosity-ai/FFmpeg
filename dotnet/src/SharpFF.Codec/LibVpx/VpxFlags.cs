// Port of the per picture flags of libvpx vpx/vp8cx.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
namespace SharpFF.Codec.LibVpx;

/// <summary>VP8_EFLAG_: what a picture may reference and replace.</summary>
internal static class VpxFlags
{
    public const int ForceKeyFrame = 1, NoRefLast = 1 << 16, NoRefGolden = 1 << 17, NoUpdateLast = 1 << 18, ForceGolden = 1 << 19, NoUpdateEntropy = 1 << 20, NoRefAltRef = 1 << 21,
        NoUpdateGolden = 1 << 22, NoUpdateAltRef = 1 << 23, ForceAltRef = 1 << 24;
}
