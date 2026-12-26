// Helpers shared by the speech codecs, from libavcodec/lpc_functions.h and libavcodec/encode.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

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
            ReadOnlySpan<float> known = lpc[..i], past = autoc[..i];
            for (int j = 0; (uint)j < (uint)known.Length && past.Length > 0; j++, past = past[..^1]) r -= known[j] * past[^1];
            if (e != 0) r /= e;
            e *= 1f - r * r;
            lpc[i] = r;
            Reflect(lpc[..i], r);
            if (fail && e < 0) return false;
        }
        err = e;
        return true;
    }

    /// <summary>Adds r times the reversed filter to it, from both ends at once.</summary>
    private static void Reflect(Span<float> lpc, float r)
    {
        for (; lpc.Length >= 8; lpc = lpc[4..^4])
        {
            Span<float> last = lpc[^4..];
            Vector128<float> f = Vector128.Create((ReadOnlySpan<float>)lpc), b = Vector128.Create((ReadOnlySpan<float>)last);
            (f + Vector128.Shuffle(b, Vector128.Create(3, 2, 1, 0)) * r).CopyTo(lpc);
            (b + Vector128.Shuffle(f, Vector128.Create(3, 2, 1, 0)) * r).CopyTo(last);
        }
        for (; lpc.Length > 0; lpc = lpc[1..^1])
        {
            float f = lpc[0], b = lpc[^1];
            lpc[0] = f + r * b;
            lpc[^1] = b + r * f;
            if (lpc.Length == 1) break;
        }
    }

    /// <summary>do_hybrid_window of g728_template.c.</summary>
    public static void HybridWindow(int order, int n, int nonRec, Span<float> o, ReadOnlySpan<float> hist, Span<float> rec, ReadOnlySpan<float> window, float atten)
    {
        Span<float> b1 = stackalloc float[51], b2 = stackalloc float[51], work = stackalloc float[128];
        int len = order + n + nonRec;
        FloatDsp.Mul(work[..len], window[..len], hist[..len]);
        Correlate(b1, work, order, n, order);
        Correlate(b2, work, order + n, nonRec, order);
        for (int i = 0; i <= order; i++)
        {
            rec[i] = rec[i] * atten + b1[i];
            o[i] = rec[i] + b2[i];
        }
        o[0] = (float)(o[0] * (257.0 / 256.0));
    }

    /// <summary>convolve: the correlation of len samples from src on with those n and fewer samples before. Eight lags at a time, each sum in the order of the C code.</summary>
    private static void Correlate(Span<float> tgt, ReadOnlySpan<float> buf, int src, int len, int n)
    {
        var x = buf.Slice(src, len);
        for (; n >= 7; n -= 8)
        {
            var past = buf.Slice(src - n, len + 7);
            var sum = Vector256<float>.Zero;
            for (int i = 0; i < x.Length; i++) sum += Vector256.Create(past.Slice(i, 8)) * x[i];
            Vector256.Shuffle(sum, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0)).CopyTo(tgt[(n - 7)..]);
        }
        for (; n >= 0; n--) tgt[n] = Celp.Dot(x, buf.Slice(src - n, len), len);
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
