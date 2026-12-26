// Port of lpc_prediction of libavcodec/alac.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>The sign-adaptive FIR predictor of ALAC.</summary>
internal static class AlacPredictor
{
    /// <summary>lpc_order 31. error and output may be the same span.</summary>
    public static void FirstOrder(ReadOnlySpan<int> error, Span<int> output, int bps)
    {
        int ext = 32 - bps, last = error[0];
        output = output[..error.Length];
        output[0] = last;
        for (int i = 1; i < error.Length; i++) output[i] = last = (last + error[i]) << ext >> ext;
    }

    /// <summary>coefs holds 16-bit values and is modified.</summary>
    public static void Predict(ReadOnlySpan<int> error, Span<int> output, int bps, Span<int> coefs, int quant)
    {
        int order = coefs.Length;
        if (order == 0) { error.CopyTo(output); return; }
        if (order == 31) { FirstOrder(error, output, bps); return; }
        int warm = Math.Min(order + 1, error.Length);
        FirstOrder(error[..warm], output, bps);
        if (order == 4) Predict4(error, output, bps, coefs, quant);
        else if (order == 6) Predict6(error, output, bps, coefs, quant);
        else if (order == 8) Predict8(error, output, bps, coefs, quant);
        else PredictAny(error, output, bps, coefs, quant);
    }

    private static void PredictAny(ReadOnlySpan<int> error, Span<int> output, int bps, Span<int> coefs, int quant)
    {
        int order = coefs.Length, ext = 32 - bps, round = 1 << (quant - 1);
        for (int i = order + 1; i < error.Length; i++)
        {
            var h = output.Slice(i - order, order);
            int d = output[i - order - 1], e = error[i], sum = round;
            for (int j = 0; j < h.Length && j < coefs.Length; j++) sum += (h[j] - d) * coefs[j];
            output[i] = ((sum >> quant) + d + e) << ext >> ext;
            for (int j = 0; j < h.Length && j < coefs.Length && e != 0; j++)
                if (!Adapt(ref e, ref coefs[j], d - h[j], quant, j + 1)) break;
        }
    }

    /// <summary>One adaptation step; false when the error has been used up.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Adapt(ref int e, ref int coef, int diff, int quant, int weight)
    {
        int sign = (diff >> 31) - (-diff >> 31); // FFDIFFSIGN(diff, 0)
        if (e > 0)
        {
            coef = (short)(coef - sign);
            return (e -= (diff * sign >> quant) * weight) > 0;
        }
        coef = (short)(coef + sign);
        return (e -= (-(diff * sign) >> quant) * weight) < 0;
    }

    private static void Predict4(ReadOnlySpan<int> error, Span<int> output, int bps, Span<int> coefs, int quant)
    {
        int ext = 32 - bps, round = 1 << (quant - 1);
        int c0 = coefs[0], c1 = coefs[1], c2 = coefs[2], c3 = coefs[3];
        int d = output[0], h0 = output.Length > 1 ? output[1] : 0, h1 = output.Length > 2 ? output[2] : 0, h2 = output.Length > 3 ? output[3] : 0, h3 = output.Length > 4 ? output[4] : 0;
        output = output[..error.Length];
        for (int i = 5; i < error.Length; i++)
        {
            int e = error[i];
            int sum = round + (h0 - d) * c0 + (h1 - d) * c1 + (h2 - d) * c2 + (h3 - d) * c3;
            int v = ((sum >> quant) + d + e) << ext >> ext;
            output[i] = v;
            if (e != 0 && Adapt(ref e, ref c0, d - h0, quant, 1) && Adapt(ref e, ref c1, d - h1, quant, 2) && Adapt(ref e, ref c2, d - h2, quant, 3))
                Adapt(ref e, ref c3, d - h3, quant, 4);
            (d, h0, h1, h2, h3) = (h0, h1, h2, h3, v);
        }
    }

    private static void Predict6(ReadOnlySpan<int> error, Span<int> output, int bps, Span<int> coefs, int quant)
    {
        int ext = 32 - bps, round = 1 << (quant - 1);
        int c0 = coefs[0], c1 = coefs[1], c2 = coefs[2], c3 = coefs[3], c4 = coefs[4], c5 = coefs[5];
        for (int i = 7; i < error.Length; i++)
        {
            var h = output.Slice(i - 7, 8);
            int d = h[0], h0 = h[1], h1 = h[2], h2 = h[3], h3 = h[4], h4 = h[5], h5 = h[6], e = error[i];
            int sum = round + (h0 - d) * c0 + (h1 - d) * c1 + (h2 - d) * c2 + (h3 - d) * c3 + (h4 - d) * c4 + (h5 - d) * c5;
            h[7] = ((sum >> quant) + d + e) << ext >> ext;
            if (e != 0 && Adapt(ref e, ref c0, d - h0, quant, 1) && Adapt(ref e, ref c1, d - h1, quant, 2) && Adapt(ref e, ref c2, d - h2, quant, 3) &&
                Adapt(ref e, ref c3, d - h3, quant, 4) && Adapt(ref e, ref c4, d - h4, quant, 5))
                Adapt(ref e, ref c5, d - h5, quant, 6);
        }
    }

    private static void Predict8(ReadOnlySpan<int> error, Span<int> output, int bps, Span<int> coefs, int quant)
    {
        int ext = 32 - bps, round = 1 << (quant - 1);
        coefs = coefs[..8];
        for (int i = 9; i < error.Length; i++)
        {
            var h = output.Slice(i - 9, 10);
            int d = h[0], e = error[i];
            int sum = round + (h[1] - d) * coefs[0] + (h[2] - d) * coefs[1] + (h[3] - d) * coefs[2] + (h[4] - d) * coefs[3]
                + (h[5] - d) * coefs[4] + (h[6] - d) * coefs[5] + (h[7] - d) * coefs[6] + (h[8] - d) * coefs[7];
            h[9] = ((sum >> quant) + d + e) << ext >> ext;
            if (e != 0 && Adapt(ref e, ref coefs[0], d - h[1], quant, 1) && Adapt(ref e, ref coefs[1], d - h[2], quant, 2) &&
                Adapt(ref e, ref coefs[2], d - h[3], quant, 3) && Adapt(ref e, ref coefs[3], d - h[4], quant, 4) &&
                Adapt(ref e, ref coefs[4], d - h[5], quant, 5) && Adapt(ref e, ref coefs[5], d - h[6], quant, 6) &&
                Adapt(ref e, ref coefs[6], d - h[7], quant, 7))
                Adapt(ref e, ref coefs[7], d - h[8], quant, 8);
        }
    }
}
