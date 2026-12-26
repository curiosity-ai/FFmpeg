// Port of get_ffv1_unsigned_symbol of libavformat/mxfenc.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>The bitstream version, for muxers.</summary>
public static class Ffv1Info
{
    /// <summary>Version and micro version from the extradata, or without it the version from a key frame. A version that does not fit there is an error.</summary>
    public static (int Version, int Micro) ReadVersion(CodecParameters par, ReadOnlySpan<byte> frame)
    {
        Span<byte> state = stackalloc byte[32];
        state.Fill(128);
        bool header = par.HasExtraData;
        ReadOnlySpan<byte> d = header ? par.ExtraData : frame;
        var c = new RacDecoder();
        c.Init(d);
        var t = RacTables.Default;
        if (!header)
        {
            byte key = 128;
            c.GetBit(ref key, d, t);
        }
        int v = c.GetSymbol(state, d, t);
        if (header ? v is < 2 or > 4 : v is < 0 or >= 2) throw SharpFFException.InvalidData($"unsupported FFV1 version {v}");
        return (v, header ? c.GetSymbol(state, d, t) : 0);
    }
}
