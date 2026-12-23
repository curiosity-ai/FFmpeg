// Helpers shared by the speech codecs, from libavcodec/lpc_functions.h and libavcodec/encode.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Speech;

internal static class SpeechCommon
{
    /// <summary>compute_lpc_coefs with lpc_stride = 0 and normalize = 1; err is read when start is not 0. False on failure (only with fail).</summary>
    public static bool LpcCoefs(ReadOnlySpan<float> autoc, int start, int order, Span<float> lpc, bool fail, ref float err)
    {
        float e = err;
        if (start == 0)
        {
            e = autoc[0];
            autoc = autoc[1..];
        }
        if (fail && (autoc[order - 1] == 0 || e <= 0)) return false;
        for (int i = start; i < order; i++)
        {
            float r = -autoc[i];
            for (int j = 0; j < i; j++) r -= lpc[j] * autoc[i - j - 1];
            if (e != 0) r /= e;
            e *= 1f - r * r;
            lpc[i] = r;
            for (int j = 0; j < (i + 1) >> 1; j++)
            {
                float f = lpc[j], b = lpc[i - 1 - j];
                lpc[j] = f + r * b;
                lpc[i - 1 - j] = b + r * f;
            }
            if (fail && e < 0) return false;
        }
        err = e;
        return true;
    }

    /// <summary>do_hybrid_window of g728_template.c.</summary>
    public static void HybridWindow(int order, int n, int nonRec, Span<float> o, ReadOnlySpan<float> hist, Span<float> rec, ReadOnlySpan<float> window, float atten)
    {
        Span<float> b1 = stackalloc float[51], b2 = stackalloc float[51], work = stackalloc float[128];
        int len = order + n + nonRec;
        FloatDsp.Mul(work[..len], window[..len], hist[..len]);
        Convolve(b1, work, order, n, order);
        Convolve(b2, work, order + n, nonRec, order);
        for (int i = 0; i <= order; i++)
        {
            rec[i] = rec[i] * atten + b1[i];
            o[i] = rec[i] + b2[i];
        }
        o[0] = (float)(o[0] * (257.0 / 256.0));
    }

    private static void Convolve(Span<float> tgt, ReadOnlySpan<float> buf, int src, int len, int n)
    {
        for (; n >= 0; n--) tgt[n] = Celp.Dot(buf.Slice(src, len), buf.Slice(src - n, len), len);
    }

    /// <summary>encode_set_packet_props for an encoder without delay whose short last frame was padded to frameSize samples.</summary>
    public static void SetPacketProps(Packet pkt, Frame f, int frameSize, int sampleRate, Rational timeBase)
    {
        (pkt.Pts, pkt.Dts) = (f.Pts, f.Pts);
        pkt.Flags |= PacketFlags.Key;
        pkt.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, sampleRate), timeBase);
        if (f.SampleCount >= frameSize) return;
        var sd = new byte[10];
        BinaryPrimitives.WriteInt32LittleEndian(sd.AsSpan(4), frameSize - f.SampleCount);
        pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
    }
}
