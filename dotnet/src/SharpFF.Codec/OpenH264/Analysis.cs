// Port of openh264 codec/processing/src/{vaacalc/vaacalcfuncs,backgrounddetection/BackgroundDetection,
// complexityanalysis/ComplexityAnalysis}.cpp, codec/processing/src/scenechangedetection/SceneChangeDetection.h and
// codec/encoder/core/src/wels_preprocess.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.OpenH264;

/// <summary>Looks at the source pictures before coding: scene cuts, unchanged background and how hard the picture is.</summary>
internal sealed class Analysis(Settings settings)
{
    private const int EdgeLimit = 32, Quiet = 128, Sad = 512;
    private const int Left = 1, Right = 2, Up = 4, Down = 8;

    /// <summary>Differences of a macroblock to the one at the same place in the last picture.</summary>
    private struct Unit
    {
        public bool IsBackground;
        public int Sad;
        /// <summary>Absolute sum of the differences.</summary>
        public int Difference;
        /// <summary>Largest difference of a pixel, in all and in the best quarter.</summary>
        public int Max, MinOfMax;
        /// <summary>How unlike the differences of the quarters are.</summary>
        public int Spread;
    }

    private readonly int _mbWidth = settings.MbWidth, _mbHeight = settings.MbHeight;
    private readonly Unit[] _units = new Unit[settings.MbWidth * settings.MbHeight];

    /// <summary>SAD of the 8x8 blocks to the source of the last picture, four for each macroblock.</summary>
    public readonly int[] Sad8x8 = new int[settings.MbWidth * settings.MbHeight * 4];

    /// <summary>1 for macroblocks of the background.</summary>
    public readonly byte[] Background = new byte[settings.MbWidth * settings.MbHeight];

    /// <summary>True when most blocks differ a lot from the last picture.</summary>
    public bool IsSceneChange(Picture current, Picture last)
    {
        const int moving = 320;
        int blocks = _mbWidth * _mbHeight * 4;
        int limit = (int)(0.85f * blocks + 0.5f + 0.000001f);
        int count = 0, left = blocks;
        for (int y = 0; y < _mbHeight * 16; y += 8)
        {
            int o = current.Y + y * current.Stride;
            for (int x = 0; x < _mbWidth; x++, o += 16)
            {
                var sad = Vector128<long>.Zero;
                for (int row = 0, i = o; row < 8; row++, i += current.Stride) sad += Pixels.Psad(Load(current.Data, i), Load(last.Data, i));
                if ((int)sad.ToScalar() > moving) count++;
                if ((int)sad.GetElement(1) > moving) count++;
            }
            // Pictures are normally alike: stop as soon as the limit is out of reach.
            left -= _mbWidth * 2;
            if (count >= limit) return true;
            if (count + left < limit) return false;
        }
        return count >= limit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(byte[] b, int o) => Vector128.Create(new ReadOnlySpan<byte>(b, o, 16));

    /// <summary>Compares a P picture with the last source picture.</summary>
    public void Compare(Picture current, Picture last)
    {
        for (int y = 0, i = 0; y < _mbHeight; y++)
        {
            int o = current.Y + y * 16 * current.Stride;
            for (int x = 0; x < _mbWidth; x++, i++, o += 16) CompareMb(current, last, o, Sad8x8.AsSpan(i * 4, 4), ref _units[i]);
        }
        if (last.IsIntra) Background.AsSpan().Clear();
        else FindBackground(current, last);
    }

    private static void CompareMb(Picture current, Picture last, int o, Span<int> sad, ref Unit unit)
    {
        int stride = current.Stride;
        Span<int> difference = stackalloc int[4];
        Span<int> max = stackalloc int[4];
        for (int half = 0; half < 4; half += 2)
        {
            Vector256<long> sums = default, differences = default;
            Vector256<byte> largest = default;
            for (int row = 0; row < 8; row += 2, o += 2 * stride)
            {
                var a = Vector256.Create(Load(current.Data, o), Load(current.Data, o + stride));
                var b = Vector256.Create(Load(last.Data, o), Load(last.Data, o + stride));
                sums += Pixels.Psad(a, b);
                differences += Pixels.Psad(a, default) - Pixels.Psad(b, default);
                largest = Vector256.Max(largest, Vector256.Max(a, b) - Vector256.Min(a, b));
            }
            var s = sums.GetLower() + sums.GetUpper();
            var d = differences.GetLower() + differences.GetUpper();
            var m = Vector128.Max(largest.GetLower(), largest.GetUpper());
            sad[half] = (int)s.ToScalar();
            sad[half + 1] = (int)s.GetElement(1);
            difference[half] = (int)d.ToScalar();
            difference[half + 1] = (int)d.GetElement(1);
            m = Vector128.Max(m, (m.AsUInt64() >>> 32).AsByte());
            m = Vector128.Max(m, (m.AsUInt64() >>> 16).AsByte());
            m = Vector128.Max(m, (m.AsUInt64() >>> 8).AsByte());
            max[half] = m.ToScalar();
            max[half + 1] = m.GetElement(8);
        }
        unit.Sad = sad[0] + sad[1] + sad[2] + sad[3];
        unit.Difference = Math.Abs(difference[0] + difference[1] + difference[2] + difference[3]);
        unit.Max = Math.Max(Math.Max(max[0], max[1]), Math.Max(max[2], max[3]));
        unit.MinOfMax = Math.Min(Math.Min(max[0], max[1]), Math.Min(max[2], max[3]));
        unit.Spread = Math.Max(Math.Max(difference[0], difference[1]), Math.Max(difference[2], difference[3]))
            - Math.Min(Math.Min(difference[0], difference[1]), Math.Min(difference[2], difference[3]));
        unit.IsBackground = unit.Max <= 63 && (unit.Spread <= unit.Sad >> 3 || unit.Spread <= Quiet) && unit.Sad < 2 * Sad
            && (unit.Sad <= Quiet || (unit.Sad < Sad ? unit.Difference < (unit.Sad * 3) >> 2 : unit.Difference << 1 < unit.Sad));
    }

    /// <summary>Corrects the first guess with the neighbours, in raster order: a changed flag counts for the units after it.</summary>
    private void FindBackground(Picture current, Picture last)
    {
        int w = _mbWidth, h = _mbHeight;
        for (int y = 0, i = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++, i++)
            {
                ref var unit = ref _units[i];
                // At the edges the unit is its own neighbour.
                int left = x > 0 ? i - 1 : i, right = x < w - 1 ? i + 1 : i, up = y > 0 ? i - w : i, down = y < h - 1 ? i + w : i;
                var neighbours = new Neighbours(ref _units[left], ref _units[right], ref _units[up], ref _units[down]);
                if (unit.IsBackground)
                {
                    if (unit.Sad > Quiet) unit.IsBackground = StaysBackground(unit, neighbours, current, last, (y * current.StrideUv + x) * 8);
                }
                else if (unit.Spread <= Quiet && unit.Sad * neighbours.Count <= (3 * neighbours.Sad) >> 1)
                {
                    if (neighbours.Count == 4) unit.IsBackground = true;
                    else if ((~neighbours.Foreground & (Left | Right)) == (Left | Right) || (~neighbours.Foreground & (Up | Down)) == (Up | Down))
                        unit.IsBackground = !IsMoving(unit, neighbours);
                }
                if (y > 1 && x > 0 && x < w - 1 && _units[up].IsBackground && _units[up].Sad > Quiet) CheckUpper(up);
                Background[i] = unit.IsBackground ? (byte)1 : (byte)0;
            }
        }
    }

    /// <summary>What the units around say together.</summary>
    private readonly ref struct Neighbours
    {
        /// <summary>Bits of the neighbours that are not background.</summary>
        public readonly int Foreground;
        /// <summary>Neighbours that are background, and their SAD.</summary>
        public readonly int Count, Sad;
        /// <summary>Largest difference of a pixel in the foreground and the background ones.</summary>
        public readonly int ForegroundMax, BackgroundMax;

        public Neighbours(ref Unit left, ref Unit right, ref Unit up, ref Unit down)
        {
            Add(left, Left, ref Foreground, ref Count, ref Sad, ref ForegroundMax, ref BackgroundMax);
            Add(right, Right, ref Foreground, ref Count, ref Sad, ref ForegroundMax, ref BackgroundMax);
            Add(up, Up, ref Foreground, ref Count, ref Sad, ref ForegroundMax, ref BackgroundMax);
            Add(down, Down, ref Foreground, ref Count, ref Sad, ref ForegroundMax, ref BackgroundMax);
        }

        private static void Add(in Unit unit, int bit, ref int foreground, ref int count, ref int sad, ref int foregroundMax, ref int backgroundMax)
        {
            if (unit.IsBackground)
            {
                count++;
                sad += unit.Sad;
                backgroundMax = Math.Max(backgroundMax, unit.Max);
            }
            else
            {
                foreground |= bit;
                foregroundMax = Math.Max(foregroundMax, unit.Max);
            }
        }
    }

    private static bool StaysBackground(in Unit unit, in Neighbours neighbours, Picture current, Picture last, int chroma) => neighbours.Count switch
    {
        0 or 1 => false,
        2 or 3 => !IsMoving(unit, neighbours) && !HasChromaEdge(neighbours.Foreground, current, last, chroma),
        _ => true,
    };

    /// <summary>Is a moving neighbour reaching into the unit?</summary>
    private static bool IsMoving(in Unit unit, in Neighbours neighbours) => unit.Max > unit.MinOfMax << 1
        && (neighbours.ForegroundMax > unit.MinOfMax << 2
            || (unit.Max > neighbours.BackgroundMax << 1 && unit.Max <= (neighbours.ForegroundMax * 3) >> 1));

    /// <summary>Has the colour changed on an edge to a foreground unit?</summary>
    private static bool HasChromaEdge(int foreground, Picture current, Picture last, int at)
    {
        int stride = current.StrideUv;
        return Plane(current.V + at) || Plane(current.U + at);

        bool Plane(int o) =>
            ((foreground & Left) != 0 && Edge(o, stride) > EdgeLimit)
            || ((foreground & Right) != 0 && Edge(o + 7, stride) > EdgeLimit)
            || ((foreground & Up) != 0 && Edge(o, 1) > EdgeLimit)
            || ((foreground & Down) != 0 && Edge(o + 7 * stride, 1) > EdgeLimit);

        int Edge(int o, int step)
        {
            int sum = 0;
            for (int i = 0; i < 8; i++, o += step) sum += current.Data[o] - last.Data[o];
            return Math.Abs(sum);
        }
    }

    /// <summary>A background unit of the row before that has become lonely is none.</summary>
    private void CheckUpper(int i)
    {
        int count = (_units[i - 1].IsBackground ? 1 : 0) + (_units[i + 1].IsBackground ? 1 : 0)
            + (_units[i - _mbWidth].IsBackground ? 1 : 0) + (_units[i + _mbWidth].IsBackground ? 1 : 0);
        if (count > 1) return;
        _units[i].IsBackground = false;
        Background[i] = 0;
    }

    /// <summary>Measures the complexity of the picture for the rate control.</summary>
    /// <param name="refTypes">Macroblock types of the reference picture.</param>
    public void Measure(RateControl rate, Picture current, bool intra, int[] refTypes)
    {
        int mbs = _mbWidth * _mbHeight;
        switch (settings.RateMode)
        {
            case RateMode.Quality when !intra:
                rate.FrameComplexity = (int)SumSad(0, mbs, refTypes);
                break;
            case RateMode.Bitrate or RateMode.Timestamp:
                rate.GomSad.AsSpan().Clear();
                uint total = 0;
                for (int first = 0, i = 0; first < mbs; first += rate.GomMbs, i++)
                {
                    int end = Math.Min(first + rate.GomMbs, mbs);
                    uint sum = intra ? Variance(current, first, end) : SumSad(first, end, refTypes);
                    rate.GomSad[i] = (int)sum;
                    total += sum;
                }
                rate.FrameComplexity = total;
                break;
        }
    }

    private uint SumSad(int first, int end, int[] refTypes)
    {
        uint sum = 0;
        for (int i = first; i < end; i++)
        {
            if (Background[i] != 0 && (refTypes[i] & MbType.IntraMask) == 0) continue;
            var sad = Sad8x8.AsSpan(i * 4, 4);
            sum += (uint)(sad[0] + sad[1] + sad[2] + sad[3]);
        }
        return sum;
    }

    private uint Variance(Picture current, int first, int end)
    {
        uint sum = 0, squares = 0;
        for (int i = first; i < end; i++)
        {
            int o = current.Y + (i / _mbWidth * current.Stride + i % _mbWidth) * 16;
            var s = Vector128<long>.Zero;
            var q = Vector128<uint>.Zero;
            for (int row = 0; row < 16; row++, o += current.Stride)
            {
                var v = Load(current.Data, o);
                s += Pixels.Psad(v, default);
                var low = Vector128.WidenLower(v);
                var high = Vector128.WidenUpper(v);
                // Squares of bytes fit into 16 bits.
                low *= low;
                high *= high;
                q += Vector128.WidenLower(low) + Vector128.WidenUpper(low) + Vector128.WidenLower(high) + Vector128.WidenUpper(high);
            }
            sum += (uint)Pixels.Sum(s);
            squares += Vector128.Sum(q);
        }
        // The reference divides by the pixels of the first row only, and its products wrap around.
        uint pixels = (uint)(Math.Min((first / _mbWidth + 1) * _mbWidth, end) - first) * 256;
        return squares - sum * sum / pixels;
    }
}
