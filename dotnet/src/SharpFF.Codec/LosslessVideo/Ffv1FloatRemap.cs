// Port of the float32 remap optimizer of libavcodec/ffv1enc.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.LosslessVideo;

/// <summary>encode_float32_remap: codes the sorted set of values of a plane as runs of multiples.</summary>
internal sealed class Ffv1FloatRemap(int optimizer)
{
    private const int MaxLog2MulCount = 10, MaxLog2Mul = 22, MaxMulCount = 1 << MaxLog2MulCount;

    private readonly int[] _mul = new int[MaxMulCount + 2];
    private readonly int[][] _mulAll = new int[MaxLog2MulCount + 1][];
    private readonly float[] _score = new float[(MaxMulCount + 1) * (MaxLog2Mul + 1)];

    private static ReadOnlySpan<byte> MaxLog2MulCounts => [1, 1, 1, 9, 9, 10];
    private static ReadOnlySpan<byte> Log2MulCountSteps => [1, 1, 1, 9, 9, 1];
    private static ReadOnlySpan<byte> MaxLog2Muls => [1, 8, 8, 9, 22, 22];
    private static ReadOnlySpan<byte> Log2MulSteps => [1, 8, 1, 1, 1, 1];

    /// <summary>Writes the remap of one plane, fills bitmap with the compacted indices and returns their count.</summary>
    public int Encode(ref RacEncoder c, Span<byte> buf, RacTables tables, ReadOnlySpan<ulong> units, Span<int> bitmap)
    {
        int maxLog2MulCount = MaxLog2MulCounts[optimizer], countStep = Log2MulCountSteps[optimizer];
        int maxLog2Mul = MaxLog2Muls[optimizer], mulStep = Log2MulSteps[optimizer];
        bool bruteforce = optimizer >= 3, stair = optimizer == 3, magic = optimizer <= 3;
        int best = 0;
        Span<float> scoreSum = stackalloc float[MaxLog2MulCount + 1];
        scoreSum.Clear();
        for (int lc = 0; lc <= maxLog2MulCount; lc += countStep)
        {
            _score.AsSpan().Clear();
            var mulTab = _mulAll[lc] ??= new int[MaxMulCount + 1];
            int mulCount = 1 << lc, lastMulIndex = -1;
            long lastVal = -1;
            bool stairs = stair && mulCount == 512;
            scoreSum[lc] = magic ? BitConverter.SingleToInt32Bits((float)mulCount * mulCount) : 2 * lc;
            foreach (ulong unit in units)
            {
                long val = (long)(unit >> 32);
                int mulIndex = (int)((val + 1) * mulCount >> 32);
                if (val != lastVal)
                {
                    var score = _score.AsSpan((int)((lastVal + 1) * mulCount >> 32) * (MaxLog2Mul + 1), MaxLog2Mul + 1);
                    for (int si = 0; si <= maxLog2Mul; si += mulStep)
                    {
                        long delta = val - lastVal;
                        int mul = lastVal < 0 ? 1 : stairs && si == maxLog2Mul ? Stair(mulIndex) : (int)((0x10001L << si) >> 16);
                        long cost = Math.Max((delta + mul / 2) / mul, 1);
                        float s = 1;
                        if (mul > 1)
                        {
                            s *= Math.Abs(delta - cost * mul) + 1;
                            if (mulCount > 1) s *= s;
                        }
                        s *= cost;
                        s *= s;
                        if (mulIndex != lastMulIndex) s *= mul;
                        score[si] += magic ? BitConverter.SingleToInt32Bits(s) : MathF.Log2(s);
                    }
                }
                (lastVal, lastMulIndex) = (val, mulIndex);
            }
            for (int i = 0; i < mulCount; i++)
            {
                int bi = 0;
                var score = _score.AsSpan(i * (MaxLog2Mul + 1), MaxLog2Mul + 1);
                for (int si = 0; si <= maxLog2Mul; si += mulStep)
                    if (score[si] < score[bi]) bi = si;
                mulTab[i] = stairs && bi == maxLog2Mul ? -Stair(i) : -(int)((0x10001L << bi) >> 16);
                scoreSum[lc] += score[bi];
            }
            mulTab[mulCount] = 1;
            if (bruteforce)
            {
                var trial = c;
                scoreSum[lc] = Segment(ref trial, buf, tables, units, default, mulCount, mulTab, out _);
            }
            if (scoreSum[lc] < scoreSum[best]) best = lc;
        }
        Segment(ref c, buf, tables, units, bitmap, 1 << best, _mulAll[best], out int count);
        return count;

        static int Stair(int index) => index is >= 0x378 / 8 and <= 23 + 0x378 / 8 ? 0x800080 >> (index - 0x378 / 8) : 1;
    }

    /// <summary>encode_float32_remap_segment; returns the coded size in bits.</summary>
    private int Segment(ref RacEncoder c, Span<byte> buf, RacTables tables, ReadOnlySpan<ulong> units, Span<int> bitmap, int mulCount, int[] mulTab, out int count)
    {
        var rc = c;
        ref readonly var t = ref tables.T;
        var mul = _mul;
        mulTab.AsSpan(0, mulCount + 1).CopyTo(mul);
        Span<byte> state = stackalloc byte[2 * 3 * 32];
        state.Fill(128);
        rc.PutSymbol(state, mulCount, false, buf, tables);
        state.Fill(128);
        int lu = 0, run = 0, compact = -1, mulIndex = -1, startI = 0, startMulIndex = 0;
        long lastVal = -1, startLastVal = 0;
        bool final = false;
        for (int i = 0; i < units.Length + 1; i++)
        {
            int cur = mulIndex < 0 ? 1 : Math.Abs(mul[mulIndex]);
            long val;
            if (i == units.Length)
            {
                if (lastVal == 0xFFFFFFFF && (run == 0 || final)) break;
                val = lastVal + ((1L << 32) - lastVal + cur - 1) / cur * cur;
                val += lu * cur;
            }
            else val = (long)(units[i] >> 32);

            if (lastVal != val)
            {
                long delta = val - lastVal, step = Math.Max(1, (delta + cur / 2) / cur);
                delta -= step * cur;
                if (lu != 0)
                {
                    if (run == 0) (startI, startLastVal, startMulIndex) = (i - 1, lastVal, mulIndex);
                    if (step == 1)
                    {
                        if (final && cur > 1) rc.PutSymbolInline(state.Slice(4 * 32, 32), (int)delta, true, buf, in t);
                        run++;
                    }
                    else
                    {
                        if (final)
                        {
                            if (run == 0) lu ^= 1;
                            i--;    // val was not coded, so step back
                            lastVal += cur;
                        }
                        else
                        {
                            rc.PutSymbol(state.Slice(3 * 32, 32), run, false, buf, tables);
                            (i, lastVal, mulIndex) = (startI, startLastVal, startMulIndex);
                        }
                        final = !final;
                        run = 0;
                        continue;
                    }
                }
                else
                {
                    rc.PutSymbolInline(state[..32], (int)(step - 1), false, buf, in t);
                    if (cur > 1) rc.PutSymbolInline(state.Slice(32, 32), (int)delta, true, buf, in t);
                    if (step == 1) lu ^= 1;
                }
                lastVal = val;
                mulIndex = (int)((lastVal + 1) * mulCount >> 32);
                if (run == 0 || final)
                {
                    if (mul[mulIndex] < 0)
                    {
                        mul[mulIndex] = -mul[mulIndex];
                        rc.PutSymbol(state.Slice(2 * 32, 32), mul[mulIndex], false, buf, tables);
                    }
                    if (i < units.Length) compact++;
                }
            }
            if ((run == 0 || final) && i < units.Length && !bitmap.IsEmpty) bitmap[(int)(uint)units[i]] = compact;
        }
        c = rc;
        count = compact + 1;
        return rc.BitCount;
    }
}
