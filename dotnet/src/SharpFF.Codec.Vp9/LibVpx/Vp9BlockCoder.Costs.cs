// Port of cost_coeffs of libvpx vp9/encoder/vp9_rdopt.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

internal sealed partial class Vp9BlockCoder
{
    /// <summary>The token of every coefficient of a block, by position.</summary>
    private readonly byte[] _tokens = new byte[1024];

    /// <summary>
    /// cost_coeffs with Avx2: the tokens, their classes and the bits behind them come from vectors for the whole block, so that just the choice of the contexts follows the
    /// scan. <paramref name="q"/> holds all coefficients that are not zero, <paramref name="eob"/> is at least 1 and <paramref name="band4"/> the size of the fifth band.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int CostOfTokens(ReadOnlySpan<int> costs, ReadOnlySpan<int> q, ReadOnlySpan<ulong> steps, int eob, int pt, int band4)
    {
        byte[] tokens = _tokens, classes = _tokenCache;
        int cost = Classify(q, tokens, classes, true);
        ReadOnlySpan<byte> t = tokens.AsSpan(0, 1024), c = classes.AsSpan(0, 1024);
        bool fast = Sf.UseFastCoefCosting;
        // the fast way does not look at the neighbours: the context is 1 behind a zero, and 0 behind others
        int token = t[0], afterZero = token - 1 >> 31 & (fast ? AfterZero + EntropyTokens : AfterZero), i = 1;
        cost += costs[pt * EntropyTokens + token];
        ulong sizes = 2 | 3 << 16 | 4UL << 32 | (ulong)band4 << 48;
        // the last band has no end
        for (costs = costs[TokenCostBand..]; ; costs = costs[TokenCostBand..], sizes >>= 16)
        {
            int end = sizes != 0 ? i + (int)(sizes & 0xFFFF) : steps.Length;
            var here = steps[i..Math.Min(end, eob)];
            var row = costs[..TokenCostBand];
            i = Math.Min(end, eob);
            if (fast)
                foreach (ulong step in here)
                {
                    token = t[(int)step & 1023];
                    cost += row[afterZero + token];
                    afterZero = token - 1 >> 31 & (AfterZero + EntropyTokens);
                }
            else
                foreach (ulong step in here)
                {
                    token = t[(int)step & 1023];
                    int context = 1 + c[(int)(step >> 16) & 1023] + c[(int)(step >> 32) & 1023] >> 1;
                    cost += row[afterZero + context * EntropyTokens + token];
                    afterZero = token - 1 >> 31 & AfterZero;
                }
            if (i < end || sizes == 0) break;
        }
        if (eob >= steps.Length) return cost;
        ulong last = steps[eob];
        return cost + costs[(fast ? 0 : 1 + c[(int)(last >> 16) & 1023] + c[(int)(last >> 32) & 1023] >> 1) * EntropyTokens + EobToken];
    }

    /// <summary>
    /// tokenize_b for a block with coefficients: stores their tokens and counts them. <paramref name="first"/> is the first of the 36 contexts of the kind of block.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TokenizeCoefs(ReadOnlySpan<int> q, ReadOnlySpan<ulong> steps, ReadOnlySpan<byte> band, Span<Token> o, Span<uint> counts, Span<uint> branch, int first, int pt)
    {
        byte[] tokens = _tokens, classes = _tokenCache;
        Classify(q, tokens, classes, false);
        ReadOnlySpan<byte> t = tokens.AsSpan(0, 1024), c = classes.AsSpan(0, 1024);
        band = band[..o.Length];
        steps = steps[..o.Length];
        uint notAfterZero = 1;
        for (int i = 0; i < o.Length; i++)
        {
            ulong step = steps[i];
            int at = (int)step & 1023, v = q[at], sign = v >> 31, token = t[at];
            if (i > 0) pt = 1 + c[(int)(step >> 16) & 1023] + c[(int)(step >> 32) & 1023] >> 1;
            int context = band[i] * 6 + pt;
            branch[context] += notAfterZero;
            counts[context * EntropyTokens + token]++;
            o[i] = new Token(first + context, token, (((v ^ sign) - sign - TokenBase[token]) << 1) - sign);
            notAfterZero = (uint)(-token >>> 31);
        }
    }

    /// <summary>Finds the tokens of coefficients and their classes for the contexts, and returns the costs of the bits behind the tokens.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Classify(ReadOnlySpan<int> q, byte[] tokens, byte[] classes, [ConstantExpected] bool costs)
    {
        // for levels up to 15: token, class, and the two bytes of the cost
        var tokenOf = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7, 7);
        var classOf = Vector128.Create((byte)0, 1, 2, 3, 3, 4, 4, 4, 4, 4, 4, 5, 5, 5, 5, 5);
        var lowOf = Vector128.Create((byte)0, 0, 0, 0, 0, 96, 205, 232, 173, 160, 101, 116, 255, 92, 231, 147);
        var highOf = Vector128.Create((byte)0, 2, 2, 2, 2, 3, 4, 4, 5, 6, 7, 6, 6, 7, 7, 8);
        int more = 0;
        if (q.Length == 16)
        {
            var p = Avx2.PackSignedSaturate(Vector256.Create(q), Vector256.Create(q[8..]));
            p = Vector256.Min(Vector256.Abs(p).AsUInt16(), Vector256.Create((ushort)255)).AsInt16();
            var a = Vector128.Shuffle(Sse2.PackUnsignedSaturate(p.GetLower(), p.GetUpper()).AsInt32(), Vector128.Create(0, 2, 1, 3)).AsByte();
            var m = Vector128.Min(a, Vector128.Create((byte)15));
            Ssse3.Shuffle(classOf, m).CopyTo(classes);
            var bits = Vector128.GreaterThan(a, m).ExtractMostSignificantBits();
            Ssse3.Shuffle(tokenOf, m).CopyTo(tokens);
            if (bits != 0) more = Large(q, bits, tokens);
            if (!costs) return 0;
            var l = Sse2.SumAbsoluteDifferences(Ssse3.Shuffle(lowOf, m), Vector128<byte>.Zero).AsInt32();
            var h = Sse2.SumAbsoluteDifferences(Ssse3.Shuffle(highOf, m), Vector128<byte>.Zero).AsInt32();
            return more + Vector128.Sum(l + (h << 8));
        }
        Vector256<byte> token2 = Vector256.Create(tokenOf, tokenOf), class2 = Vector256.Create(classOf, classOf), low2 = Vector256.Create(lowOf, lowOf), high2 = Vector256.Create(highOf, highOf);
        Vector256<int> low = default, high = default;
        var order = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
        for (int i = 0; i < q.Length; i += 32)
        {
            var s = q.Slice(i, 32);
            Vector256<short> p0 = Avx2.PackSignedSaturate(Vector256.Create(s), Vector256.Create(s.Slice(8))), p1 = Avx2.PackSignedSaturate(Vector256.Create(s.Slice(16)), Vector256.Create(s.Slice(24)));
            // the magnitude of -32768 does not fit
            p0 = Vector256.Min(Vector256.Abs(p0).AsUInt16(), Vector256.Create((ushort)255)).AsInt16();
            p1 = Vector256.Min(Vector256.Abs(p1).AsUInt16(), Vector256.Create((ushort)255)).AsInt16();
            var a = Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(p0, p1).AsInt32(), order).AsByte();
            var m = Vector256.Min(a, Vector256.Create((byte)15));
            Avx2.Shuffle(class2, m).CopyTo(classes.AsSpan(i, 32));
            Avx2.Shuffle(token2, m).CopyTo(tokens.AsSpan(i, 32));
            if (costs)
            {
                low += Avx2.SumAbsoluteDifferences(Avx2.Shuffle(low2, m), Vector256<byte>.Zero).AsInt32();
                high += Avx2.SumAbsoluteDifferences(Avx2.Shuffle(high2, m), Vector256<byte>.Zero).AsInt32();
            }
            var bits = Vector256.GreaterThan(a, m).ExtractMostSignificantBits();
            if (bits != 0) more += Large(s, bits, tokens.AsSpan(i, 32));
        }
        return costs ? more + Vector256.Sum(low + (high << 8)) : 0;
    }

    /// <summary>The levels above 15, which were taken for 15.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Large(ReadOnlySpan<int> q, uint bits, Span<byte> tokens)
    {
        int cost = 0;
        for (; bits != 0; bits &= bits - 1)
        {
            int i = BitOperations.TrailingZeroCount(bits);
            cost += ExtraCost(Math.Abs(q[i]), out int token, HighCost) - CostOfAbs[15];
            tokens[i] = (byte)token;
        }
        return cost;
    }
}
