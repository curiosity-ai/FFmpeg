// Port of libavcodec/aom_film_grain.c and aom_film_grain_template.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>An AVFilmGrainParams: film grain that can be put on a decoded picture.</summary>
public abstract class GrainModel
{
    /// <summary>Writes the picture with film grain to the output, which has the same size and format.</summary>
    public abstract void Apply(Frame output, Frame input, int seed);

    /// <summary>
    /// av_film_grain_params_select for the H.274 message (or null) and the AOM parameter sets, with the format checks of the decoders;
    /// null: no film grain is applied.
    /// </summary>
    internal static GrainModel? Select(Frame f, FilmGrain? h274, in GrainSource source, ReadOnlySpan<AomFilmGrain?> sets)
    {
        if (h274 is not null && !h274.Supports(f.PixelFormat)) return null;
        GrainModel? best = null;
        int width = 0, height = 0;
        if (h274 is not null && h274.Matches(f, source)) (best, width, height) = (h274, f.Width, f.Height);
        foreach (var s in sets)
            if (s is not null && s.Matches(f) && (best is null || width < s.Width || height < s.Height)) (best, width, height) = (s, s.Width, s.Height);
        return best is AomFilmGrain && !AomFilmGrain.Supports(f.PixelFormat) ? null : best;
    }
}

/// <summary>AVFilmGrainAOMParams: one parameter set of an AFGS1 message (AOMedia Film Grain Synthesis 1).</summary>
public sealed class AomFilmGrain : GrainModel
{
    private const int GrainWidth = 82, GrainHeight = 73, SubGrainWidth = 44, SubGrainHeight = 38, Block = 32, MaxScaling = 4096, LutSize = (GrainHeight + 1) * GrainWidth;

    public int Width, Height, SubX, SubY, BitDepth, Range, Primaries = 2, Transfer = 2, Matrix = 2;
    private bool _lumaOnly, _chromaFromLuma, _overlap, _limitRange;
    private ushort _seed;
    private int _scalingShift, _arLag, _arShift, _grainShift;
    private Points _y = new(14);
    private readonly Points[] _uv = [new(10), new(10)];
    private readonly sbyte[] _arY = new sbyte[24];
    private readonly sbyte[][] _arUv = [new sbyte[25], new sbyte[25]];
    private readonly int[] _uvMult = new int[2], _uvMultLuma = new int[2], _uvOffset = new int[2];

    /// <summary>A piecewise linear scaling function.</summary>
    private struct Points(int max)
    {
        public int Count;
        public readonly byte[] Value = new byte[max], Scaling = new byte[max];
    }

    private AomFilmGrain() { }

    // ------------------------------------------------------------------ message

    /// <summary>get_bits: zeros after the end, where the position stops.</summary>
    private ref struct Bits(ReadOnlySpan<byte> d)
    {
        private readonly ReadOnlySpan<byte> _d = d;
        public int Position { get; private set; }

        public int Get(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                int at = Position + i;
                v = v << 1 | ((uint)(at >> 3) < (uint)_d.Length ? _d[at >> 3] >> (7 - (at & 7)) & 1 : 0);
            }
            Skip(n);
            return v;
        }

        public bool Flag() => Get(1) != 0;
        public void Skip(int n) => Position = Math.Min(8 * _d.Length + 8, Position + n);
    }

    /// <summary>ff_aom_parse_film_grain_sets. The sets are cleared; false on invalid data.</summary>
    internal static bool Parse(ReadOnlySpan<byte> payload, AomFilmGrain?[] sets, out bool enable)
    {
        Array.Clear(sets);
        var gb = new Bits(payload);
        enable = gb.Flag();
        if (!enable) return true;
        gb.Skip(4);
        int count = gb.Get(3) + 1;
        AomFilmGrain? reference = null;
        for (int n = 0; n < count; n++)
        {
            int start = gb.Position, size = gb.Flag() ? gb.Get(2) : gb.Get(8), index = gb.Get(3);
            if (sets[index] is not null) return Fail(sets, out enable);
            if (!gb.Flag()) continue;
            var g = new AomFilmGrain { _seed = (ushort)gb.Get(16) };
            if (!gb.Flag()) continue; // update_grain
            if (!g.Parse(ref gb, reference)) return Fail(sets, out enable);
            if (n == 0) reference = g; // only the first set, and only if it was transmitted completely
            int used = gb.Position - start;
            if (used > 8 * size) return Fail(sets, out enable);
            gb.Skip(8 * size - used);
            sets[index] = g;
        }
        return true;

        static bool Fail(AomFilmGrain?[] sets, out bool enable)
        {
            Array.Clear(sets);
            enable = false;
            return false;
        }
    }

    private bool Parse(ref Bits gb, AomFilmGrain? reference)
    {
        int log2 = gb.Get(4);
        (Width, Height) = (gb.Get(12) << log2, gb.Get(12) << log2);
        _lumaOnly = gb.Flag();
        if (!_lumaOnly) (SubX, SubY) = (gb.Get(1), gb.Get(1));
        if (gb.Flag())
        {
            BitDepth = gb.Get(3) + 8;
            if (gb.Flag())
            {
                (Primaries, Transfer, Matrix) = (gb.Get(8), gb.Get(8), gb.Get(8));
                Range = gb.Flag() ? 2 : 1;
                if (Primaries is >= 23 or 0 or 3 || Transfer is >= 19 or 0 or 3 || Matrix is >= 18 or 3) return false;
            }
        }
        bool predict = gb.Flag();
        if (predict && reference is null) return false;
        if (predict && gb.Flag()) Predict(ref gb, ref _y, reference!._y);
        else
        {
            _y.Count = gb.Get(4);
            if (_y.Count > 14 || _y.Count > 0 && !ReadPoints(ref gb, ref _y, gb.Get(3) + 1, gb.Get(2) + 5, 0)) return false;
        }
        bool[] predictUv = [false, false];
        if (!_lumaOnly)
        {
            _chromaFromLuma = gb.Flag();
            for (int c = 0; c < 2 && !_chromaFromLuma; c++)
            {
                predictUv[c] = predict && gb.Flag();
                if (predictUv[c])
                {
                    (_uvMult[c], _uvMultLuma[c], _uvOffset[c]) = (reference!._uvMult[c], reference._uvMultLuma[c], reference._uvOffset[c]);
                    Predict(ref gb, ref _uv[c], reference._uv[c]);
                }
                else
                {
                    _uv[c].Count = gb.Get(4);
                    if (_uv[c].Count > 10 || !ReadPoints(ref gb, ref _uv[c], gb.Get(3) + 1, gb.Get(2) + 5, gb.Get(8))) return false;
                }
            }
        }
        (_scalingShift, _arLag) = (gb.Get(2) + 8, gb.Get(2));
        int coefficients = 2 * _arLag * (_arLag + 1);
        if (_y.Count > 0) ReadCoefficients(ref gb, _arY.AsSpan(0, coefficients));
        for (int c = 0; c < 2; c++)
            if (_chromaFromLuma || _uv[c].Count > 0) ReadCoefficients(ref gb, _arUv[c].AsSpan(0, coefficients + (_y.Count > 0 ? 1 : 0)));
        (_arShift, _grainShift) = (gb.Get(2) + 6, gb.Get(2));
        for (int c = 0; c < 2; c++)
            if (_uv[c].Count > 0 && !predictUv[c]) (_uvMult[c], _uvMultLuma[c], _uvOffset[c]) = (gb.Get(8) - 128, gb.Get(8) - 128, gb.Get(9) - 256);
        (_overlap, _limitRange) = (gb.Flag(), gb.Flag());
        return true;
    }

    private static void Predict(ref Bits gb, ref Points p, in Points reference)
    {
        int scale = gb.Get(9) - 256, offset = gb.Get(9) - 256, bits = gb.Get(3);
        if (bits == 0) return;
        p.Count = reference.Count;
        Span<int> residual = stackalloc int[14];
        for (int i = 0; i < p.Count; i++) residual[i] = gb.Get(bits);
        int granularity = gb.Get(3);
        for (int i = 0; i < p.Count; i++)
        {
            p.Value[i] = reference.Value[i];
            p.Scaling[i] = (byte)Math.Clamp((reference.Scaling[i] * scale + 8 >> 4) + offset + (residual[i] - (1 << bits - 1)) * granularity, 0, 255);
        }
    }

    private static bool ReadPoints(ref Bits gb, ref Points p, int bitsStep, int bitsScaling, int offset)
    {
        int value = 0;
        for (int i = 0; i < p.Count; i++)
        {
            value += gb.Get(bitsStep);
            if (value > 255 || i > 0 && value == p.Value[i - 1]) return false;
            (p.Value[i], p.Scaling[i]) = ((byte)value, (byte)(gb.Get(bitsScaling) + offset));
        }
        return true;
    }

    private static void ReadCoefficients(ref Bits gb, Span<sbyte> c)
    {
        int bits = gb.Get(2) + 5;
        for (int i = 0; i < c.Length; i++) c[i] = (sbyte)(gb.Get(bits) - (1 << bits - 1));
    }

    /// <summary>The conditions of av_film_grain_params_select.</summary>
    internal bool Matches(Frame f)
    {
        var d = PixelFormats.Get(f.PixelFormat);
        static bool Ok(int a, int b, int unspecified) => a == unspecified || b == unspecified || a == b;
        return Width <= f.Width && Height <= f.Height && Ok(BitDepth, d.Comp[0].Depth, 0) && Ok(Range, (int)f.ColorRange, 0) &&
            Ok(Primaries, f.ColorPrimaries, 2) && Ok(Transfer, f.ColorTransfer, 2) && Ok(Matrix, f.ColorSpace, 2) && SubX == d.Log2ChromaW && SubY == d.Log2ChromaH;
    }

    /// <summary>The formats that the AV1 specification defines film grain for.</summary>
    internal static bool Supports(PixelFormat f) => f is
        PixelFormat.Gray or PixelFormat.Yuv420p or PixelFormat.Yuv422p or PixelFormat.Yuv444p or PixelFormat.Yuvj420p or PixelFormat.Yuvj422p or PixelFormat.Yuvj444p or
        PixelFormat.Gray9le or PixelFormat.Yuv420p9le or PixelFormat.Yuv422p9le or PixelFormat.Yuv444p9le or
        PixelFormat.Gray10le or PixelFormat.Yuv420p10le or PixelFormat.Yuv422p10le or PixelFormat.Yuv444p10le or
        PixelFormat.Gray12le or PixelFormat.Yuv420p12le or PixelFormat.Yuv422p12le or PixelFormat.Yuv444p12le;

    /// <summary>AVFilmGrainParams as in memory of the C library.</summary>
    public SideData ToSideData()
    {
        var d = new byte[10848];
        void Int(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(at), v);
        void Interleave(int at, in Points p)
        {
            for (int i = 0; i < p.Count; i++) (d[at + 2 * i], d[at + 2 * i + 1]) = (p.Value[i], p.Scaling[i]);
        }
        Int(0, 1);
        Int(8, _seed);
        Int(16, Width);
        Int(20, Height);
        Int(24, SubX);
        Int(28, SubY);
        Int(32, Range);
        Int(36, Primaries);
        Int(40, Transfer);
        Int(44, Matrix);
        Int(48, BitDepth);
        Int(52, _lumaOnly ? 0 : BitDepth);
        Int(56, _y.Count);
        Interleave(60, _y);
        Int(88, _chromaFromLuma ? 1 : 0);
        for (int i = 0; i < _arY.Length; i++) d[148 + i] = (byte)_arY[i];
        for (int c = 0; c < 2; c++)
        {
            Int(92 + 4 * c, _uv[c].Count);
            Interleave(100 + 20 * c, _uv[c]);
            for (int i = 0; i < 25; i++) d[172 + 25 * c + i] = (byte)_arUv[c][i];
            Int(232 + 4 * c, _uvMult[c]);
            Int(240 + 4 * c, _uvMultLuma[c]);
            Int(248 + 4 * c, _uvOffset[c]);
        }
        Int(140, _scalingShift);
        Int(144, _arLag);
        Int(224, _arShift);
        Int(228, _grainShift);
        Int(256, _overlap ? 1 : 0);
        Int(260, _limitRange ? 1 : 0);
        return new(FilmGrain.SideDataType, d);
    }

    // ------------------------------------------------------------------ synthesis

    private interface IPixel
    {
        static abstract int Size { get; }
        static abstract int Get(ReadOnlySpan<byte> row, int x);
        static abstract void Set(Span<byte> row, int x, int v);
    }

    private readonly struct Pixel8 : IPixel
    {
        public static int Size => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(ReadOnlySpan<byte> row, int x) => row[x];
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(Span<byte> row, int x, int v) => row[x] = (byte)v;
    }

    private readonly struct Pixel16 : IPixel
    {
        public static int Size => 2;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(ReadOnlySpan<byte> row, int x) => BinaryPrimitives.ReadUInt16LittleEndian(row[(2 * x)..]);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(Span<byte> row, int x, int v) => BinaryPrimitives.WriteUInt16LittleEndian(row[(2 * x)..], (ushort)v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Random(int bits, ref uint state)
    {
        uint r = state, bit = (r ^ r >> 1 ^ r >> 3 ^ r >> 12) & 1;
        state = r >> 1 | bit << 15;
        return (int)(state >> 16 - bits) & (1 << bits) - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round2(int x, int shift) => x + (1 << shift >> 1) >> shift;

    /// <summary>ff_aom_apply_film_grain; the format has been checked.</summary>
    public override void Apply(Frame output, Frame input, int seed)
    {
        var d = PixelFormats.Get(output.PixelFormat);
        int depth = d.Comp[0].Depth;
        for (int p = 0; p < output.PlaneCount; p++)
        {
            if ((p == 0 ? _y : _uv[p - 1]).Count > 0) continue;
            int line = d.LineSize(p, output.Width), rows = d.PlaneHeight(p, output.Height);
            for (int y = 0; y < rows; y++) input.Row(p, y, line).CopyTo(output.Row(p, y, line));
        }

        short[] lut = ArrayPool<short>.Shared.Rent(3 * LutSize), grain = ArrayPool<short>.Shared.Rent(2 * output.Width);
        byte[] scaling = ArrayPool<byte>.Shared.Rent(3 * MaxScaling);
        byte[] offsets = ArrayPool<byte>.Shared.Rent(2 * (output.Width / 16 + 1));
        GenerateLuma(lut.AsSpan(0, LutSize), depth);
        for (int c = 0; c < 2; c++)
            if (_uv[c].Count > 0 || _chromaFromLuma) GenerateChroma(lut.AsSpan(LutSize * (c + 1), LutSize), lut.AsSpan(0, LutSize), c, depth, d.Log2ChromaW, d.Log2ChromaH);
        if (_y.Count > 0 || _chromaFromLuma) GenerateScaling(_y, scaling.AsSpan(0, 1 << depth), depth);
        for (int c = 0; c < 2; c++)
            if (_uv[c].Count > 0) GenerateScaling(_uv[c], scaling.AsSpan(MaxScaling * (c + 1), 1 << depth), depth);

        for (int p = 0; p < output.PlaneCount; p++)
        {
            if (p == 0 ? _y.Count == 0 : _uv[p - 1].Count == 0 && !_chromaFromLuma) continue;
            var l = lut.AsSpan(p * LutSize, LutSize);
            var s = scaling.AsSpan((_chromaFromLuma ? 0 : p) * MaxScaling, 1 << depth);
            int sx = p > 0 ? d.Log2ChromaW : 0, sy = p > 0 ? d.Log2ChromaH : 0;
            if (depth == 8) ApplyPlane<Pixel8>(output, input, p, l, s, grain, offsets, 8, sx, sy);
            else ApplyPlane<Pixel16>(output, input, p, l, s, grain, offsets, depth, sx, sy);
        }
        ArrayPool<short>.Shared.Return(lut);
        ArrayPool<short>.Shared.Return(grain);
        ArrayPool<byte>.Shared.Return(scaling);
        ArrayPool<byte>.Shared.Return(offsets);
    }

    private void Noise(Span<short> buf, uint seed, int width, int height, int depth)
    {
        int shift = 12 - depth + _grainShift;
        ReadOnlySpan<short> gaussian = AomFilmGrainTables.Gaussian;
        for (int y = 0; y < height; y++)
            foreach (ref short v in buf.Slice(y * GrainWidth, width)) v = (short)Round2(gaussian[Random(11, ref seed)], shift);
    }

    /// <summary>generate_grain_y_c.</summary>
    private void GenerateLuma(Span<short> buf, int depth)
    {
        Noise(buf, _seed, GrainWidth, GrainHeight, depth);
        int lag = _arLag, max = (128 << depth - 8) - 1;
        for (int y = 3; y < GrainHeight; y++)
            for (int x = 3; x < GrainWidth - 3; x++)
            {
                int sum = Regression(buf, _arY, y * GrainWidth + x, lag);
                ref short v = ref buf[y * GrainWidth + x];
                v = (short)Math.Clamp(v + Round2(sum, _arShift), -max - 1, max);
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Regression(ReadOnlySpan<short> buf, ReadOnlySpan<sbyte> coefficients, int at, int lag)
    {
        int sum = 0, c = 0;
        for (int dy = -lag; dy <= 0; dy++)
        {
            var row = buf.Slice(at + dy * GrainWidth - lag, dy == 0 ? lag : 2 * lag + 1);
            for (int i = 0; i < row.Length; i++) sum += coefficients[c++] * row[i];
        }
        return sum;
    }

    /// <summary>generate_grain_uv_c.</summary>
    private void GenerateChroma(Span<short> buf, ReadOnlySpan<short> luma, int uv, int depth, int subX, int subY)
    {
        int width = subX != 0 ? SubGrainWidth : GrainWidth, height = subY != 0 ? SubGrainHeight : GrainHeight;
        Noise(buf, _seed ^ (uv != 0 ? 0x49d8u : 0xb524u), width, height, depth);
        int lag = _arLag, max = (128 << depth - 8) - 1, lumaCoefficient = _y.Count > 0 ? _arUv[uv][2 * lag * (lag + 1)] : 0;
        for (int y = 3; y < height; y++)
            for (int x = 3; x < width - 3; x++)
            {
                int sum = Regression(buf, _arUv[uv], y * GrainWidth + x, lag);
                if (lumaCoefficient != 0)
                {
                    int at = ((y - 3 << subY) + 3) * GrainWidth + (x - 3 << subX) + 3, l = 0;
                    for (int i = 0; i <= subY; i++)
                        for (int j = 0; j <= subX; j++) l += luma[at + i * GrainWidth + j];
                    sum += Round2(l, subX + subY) * lumaCoefficient;
                }
                ref short v = ref buf[y * GrainWidth + x];
                v = (short)Math.Clamp(v + Round2(sum, _arShift), -max - 1, max);
            }
    }

    /// <summary>generate_scaling: the scaling function for each sample value.</summary>
    private static void GenerateScaling(in Points p, Span<byte> scaling, int depth)
    {
        int n = p.Count, shift = depth - 8, pad = 1 << shift;
        if (n == 0)
        {
            scaling.Clear();
            return;
        }
        scaling[..(p.Value[0] << shift)].Fill(p.Scaling[0]);
        for (int i = 0; i < n - 1; i++)
        {
            int bx = p.Value[i], by = p.Scaling[i], dx = p.Value[i + 1] - bx, delta = (p.Scaling[i + 1] - by) * ((0x10000 + (dx >> 1)) / dx);
            for (int x = 0, d = 0x8000; x < dx; x++, d += delta) scaling[bx + x << shift] = (byte)(by + (d >> 16));
        }
        scaling[(p.Value[n - 1] << shift)..].Fill(p.Scaling[n - 1]);
        if (shift == 0) return;
        for (int x = p.Value[0] << shift; x < p.Value[n - 1] << shift; x += pad)
        {
            int range = scaling[x + pad] - scaling[x];
            for (int k = 1, r = pad >> 1; k < pad; k++)
            {
                r += range;
                scaling[x + k] = (byte)(scaling[x] + (r >> shift));
            }
        }
    }

    /// <summary>fgy_32x32xn_c and fguv_32x32xn_c for all rows of a plane.</summary>
    private void ApplyPlane<T>(Frame output, Frame input, int plane, ReadOnlySpan<short> lut, ReadOnlySpan<byte> scaling, short[] grain, byte[] offsets, int depth, int sx, int sy) where T : struct, IPixel
    {
        int width = output.Width + sx >> sx, height = output.Height + sy >> sy, blockHeight = Block >> sy, blocks = (width - 1 >> 5 - sx) + 1;
        int extra = depth - 8, max = (128 << extra) - 1;
        int low = _limitRange ? 16 << extra : 0, high = _limitRange ? (plane == 0 || output.ColorSpace == 0 ? 235 : 240) << extra : (1 << depth) - 1;
        Span<short> line = grain.AsSpan(0, width), above = grain.AsSpan(width, width);
        for (int row = 0; row * blockHeight < height; row++)
        {
            // the previous row is needed for the overlap
            offsets.AsSpan(0, blocks).CopyTo(offsets.AsSpan(blocks));
            uint seed = (uint)(_seed ^ (row * 37 + 178 & 0xFF) << 8 ^ (row * 173 + 105 & 0xFF));
            for (int i = 0; i < blocks; i++) offsets[i] = (byte)Random(8, ref seed);
            int rows = Math.Min(blockHeight, height - row * blockHeight), overlap = _overlap && row > 0 ? 2 >> sy : 0;
            for (int y = 0; y < rows; y++)
            {
                GrainLine(line, lut, offsets.AsSpan(0, blocks), y, sx, sy, max);
                if (y < overlap)
                {
                    GrainLine(above, lut, offsets.AsSpan(blocks, blocks), y + blockHeight, sx, sy, max);
                    var (old, cur) = Weights(sy, y);
                    for (int x = 0; x < line.Length; x++) line[x] = (short)Math.Clamp(Round2(above[x] * old + line[x] * cur, 5), -max - 1, max);
                }
                int at = row * blockHeight + y, bytes = width * T.Size;
                var src = input.Row(plane, at, bytes);
                var dst = output.Row(plane, at, bytes);
                if (plane == 0) AddLuma<T>(dst, src, line, scaling, low, high);
                else AddChroma<T>(dst, src, input.Row(0, at << sy, input.Width * T.Size), line, scaling, plane - 1, low, high, depth, sx);
            }
        }
    }

    private static (int Old, int Current) Weights(int sub, int at) => sub != 0 ? (23, 22) : at == 0 ? (27, 17) : (17, 27);

    /// <summary>One line of film grain: a piece of the pattern per block, at the place given by its random number (sample_lut).</summary>
    private void GrainLine(Span<short> line, ReadOnlySpan<short> lut, ReadOnlySpan<byte> offsets, int y, int sx, int sy, int max)
    {
        int size = Block >> sx, previous = 0;
        for (int b = 0; b < offsets.Length; b++)
        {
            int random = offsets[b], at = (3 + (2 >> sy) * (3 + (random & 15)) + y) * GrainWidth + 3 + (2 >> sx) * (3 + (random >> 4));
            var o = line.Slice(b * size, Math.Min(size, line.Length - b * size));
            lut.Slice(at, o.Length).CopyTo(o);
            if (_overlap && b > 0)
                for (int x = 0; x < Math.Min(2 >> sx, o.Length); x++)
                {
                    var (old, cur) = Weights(sx, x);
                    o[x] = (short)Math.Clamp(Round2(lut[previous + size + x] * old + o[x] * cur, 5), -max - 1, max);
                }
            previous = at;
        }
    }

    private void AddLuma<T>(Span<byte> dst, ReadOnlySpan<byte> src, ReadOnlySpan<short> grain, ReadOnlySpan<byte> scaling, int low, int high) where T : struct, IPixel
    {
        int shift = _scalingShift;
        for (int x = 0; x < grain.Length; x++)
        {
            int v = T.Get(src, x);
            T.Set(dst, x, Math.Clamp(v + Round2(scaling[v & scaling.Length - 1] * grain[x], shift), low, high));
        }
    }

    private void AddChroma<T>(Span<byte> dst, ReadOnlySpan<byte> src, ReadOnlySpan<byte> luma, ReadOnlySpan<short> grain, ReadOnlySpan<byte> scaling, int uv, int low, int high, int depth, int sx)
        where T : struct, IPixel
    {
        int shift = _scalingShift, multLuma = _uvMultLuma[uv], mult = _uvMult[uv], offset = _uvOffset[uv] * (1 << depth - 8), max = (1 << depth) - 1, last = luma.Length / T.Size - 1;
        for (int x = 0; x < grain.Length; x++)
        {
            int v = T.Get(src, x), val = T.Get(luma, x << sx);
            if (sx != 0) val = val + T.Get(luma, Math.Min(2 * x + 1, last)) + 1 >> 1;
            if (!_chromaFromLuma) val = Math.Clamp((val * multLuma + v * mult >> 6) + offset, 0, max);
            T.Set(dst, x, Math.Clamp(v + Round2(scaling[val & scaling.Length - 1] * grain[x], shift), low, high));
        }
    }
}
