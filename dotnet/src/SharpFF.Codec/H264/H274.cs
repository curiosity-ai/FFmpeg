// Port of libavcodec/h274.c and the film grain part of h2645_sei.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>The video format of the sequence, used by film grain messages without their own; see AVFilmGrainParams.</summary>
public readonly record struct GrainSource(int DepthLuma, int DepthChroma, int Range = 0, int Primaries = 2, int Transfer = 2, int Matrix = 2);

/// <summary>H2645SEIFilmGrainCharacteristics: a film grain characteristics message.</summary>
public sealed class FilmGrain : GrainModel
{
    /// <summary>AV_FRAME_DATA_FILM_GRAIN_PARAMS.</summary>
    public const int SideDataType = 21;
    private const int MaxValues = 6;

    public int ModelId, BlendingMode, Log2Scale, BitDepthLuma, BitDepthChroma, Primaries, Transfer, Matrix;
    public bool HasColor, FullRange;
    /// <summary>persistence_flag, or a repetition period other than 0 (H.264): the message stays valid for later pictures.</summary>
    public bool Persistent;
    public readonly bool[] Present = new bool[3];
    public readonly int[] Intervals = new int[3], Values = new int[3];
    public readonly byte[][] Lower = [[], [], []], Upper = [[], [], []];
    /// <summary>comp_model_value: six entries per interval.</summary>
    public readonly short[][] Model = [[], [], []];
    private byte[] _payload = [];

    private FilmGrain() { }

    /// <summary>decode_film_grain_characteristics; false on invalid data. A repeated message returns the old object.</summary>
    public static bool Decode(H264Bits gb, ReadOnlySpan<byte> payload, bool h264, ref FilmGrain? grain)
    {
        if (gb.Get1() != 0)
        {
            grain = null;
            return true;
        }
        if (grain is not null && grain._payload.AsSpan().SequenceEqual(payload)) return true;
        grain = null;
        var g = new FilmGrain { _payload = payload.ToArray(), ModelId = gb.Get(2), HasColor = gb.Get1() != 0 };
        if (g.HasColor)
        {
            (g.BitDepthLuma, g.BitDepthChroma, g.FullRange) = (gb.Get(3) + 8, gb.Get(3) + 8, gb.Get1() != 0);
            (g.Primaries, g.Transfer, g.Matrix) = (gb.Get(8), gb.Get(8), gb.Get(8));
        }
        (g.BlendingMode, g.Log2Scale) = (gb.Get(2), gb.Get(4));
        for (int c = 0; c < 3; c++) g.Present[c] = gb.Get1() != 0;
        for (int c = 0; c < 3; c++)
        {
            if (!g.Present[c]) continue;
            int n = g.Intervals[c] = gb.Get(8) + 1, values = g.Values[c] = gb.Get(3) + 1;
            if (values > MaxValues) return false;
            (g.Lower[c], g.Upper[c], g.Model[c]) = (new byte[n], new byte[n], new short[n * MaxValues]);
            for (int i = 0; i < n; i++)
            {
                (g.Lower[c][i], g.Upper[c][i]) = ((byte)gb.Get(8), (byte)gb.Get(8));
                for (int j = 0; j < values; j++) g.Model[c][i * MaxValues + j] = (short)gb.SeLong();
            }
        }
        g.Persistent = h264 ? gb.UeLong() != 0 : gb.Get1() != 0;
        grain = g;
        return true;
    }

    /// <summary>ff_h274_film_grain_params_supported.</summary>
    public bool Supports(PixelFormat format) => ModelId == 0 && format == PixelFormat.Yuv420p;

    /// <summary>av_film_grain_params_select for this message alone.</summary>
    public bool Matches(Frame f, in GrainSource source)
    {
        var s = HasColor ? new(BitDepthLuma, BitDepthChroma, FullRange ? 2 : 1, Primaries, Transfer, Matrix) : source;
        static bool Ok(int a, int b, int unspecified) => a == unspecified || b == unspecified || a == b;
        int depth = PixelFormats.Get(f.PixelFormat).Comp[0].Depth;
        return Ok(s.DepthLuma, depth, 0) && Ok(s.DepthChroma, depth, 0) && Ok(s.Range, (int)f.ColorRange, 0) &&
            Ok(s.Primaries, f.ColorPrimaries, 2) && Ok(s.Transfer, f.ColorTransfer, 2) && Ok(s.Matrix, f.ColorSpace, 2);
    }

    /// <summary>
    /// AVFilmGrainParams as in memory of the C library. The sequence values apply if the message has none of its own;
    /// bit depths of 0 stand for unknown.
    /// </summary>
    public SideData ToSideData(int seed, int width, int height, in GrainSource source)
    {
        var d = new byte[10848];
        void Int(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(at), v);
        Int(0, 2);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(8), seed);
        Int(16, width);
        Int(20, height);
        var (depthLuma, depthChroma, range, primaries, transfer, matrix) = HasColor ? new(BitDepthLuma, BitDepthChroma, FullRange ? 2 : 1, Primaries, Transfer, Matrix) : source;
        Int(32, range);
        Int(36, primaries);
        Int(40, transfer);
        Int(44, matrix);
        Int(48, depthLuma);
        Int(52, depthChroma);
        Int(56, ModelId);
        Int(60, BlendingMode);
        Int(64, Log2Scale);
        for (int c = 0; c < 3; c++)
        {
            Int(68 + 4 * c, Present[c] ? 1 : 0);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(80 + 2 * c), (ushort)Intervals[c]);
            d[86 + c] = (byte)Values[c];
            Lower[c].CopyTo(d, 89 + 256 * c);
            Upper[c].CopyTo(d, 857 + 256 * c);
            for (int i = 0; i < Model[c].Length; i++) BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(1626 + 2 * (c * 256 * MaxValues + i)), Model[c][i]);
        }
        return new(SideDataType, d);
    }

    // ------------------------------------------------------------------ synthesis

    private static readonly short[]?[] s_patterns = new short[]?[13 * 13];

    private static uint Shift(uint state) => state << 1 | (1 ^ state >> 2 ^ state >> 30) & 1;

    /// <summary>init_slice: a 64x64 pattern for the cut-off frequencies h and v, computed on first use.</summary>
    private static short[] Pattern(int h, int v) => Volatile.Read(ref s_patterns[h * 13 + v]) ?? CreatePattern(h, v);

    private static short[] CreatePattern(int h, int v)
    {
        ReadOnlySpan<byte> deblock = [64, 71, 77, 84, 90, 96, 103, 109, 116, 122, 128, 128, 128];
        ReadOnlySpan<sbyte> gauss = H274Tables.Gaussian, r = H274Tables.R64T;
        int lastH = (h + 3 << 2) - 1, lastV = (v + 3 << 2) - 1;
        uint seed = H274Tables.Seeds[h + v * 13];
        var o = new short[64 * 64];
        var tmp = new short[64 * 64];
        for (int l = 0; l <= lastV; l++)
            for (int k = 0; k <= lastH; k += 4)
            {
                for (int i = 0; i < 4; i++) o[l * 64 + k + i] = gauss[(int)(seed & 2047) + i];
                seed = Shift(seed);
            }
        o[0] = 0;
        for (int y = 0; y < 64; y++)
            for (int x = 0; x <= lastV; x++)
            {
                int sum = 0;
                for (int p = 0; p <= lastH; p++) sum += r[y * 64 + p] * o[x * 64 + p];
                tmp[y * 64 + x] = (short)(sum + 128 >> 8);
            }
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                int sum = 0;
                for (int p = 0; p <= lastV; p++) sum += tmp[x * 64 + p] * r[y * 64 + p];
                sum = Math.Clamp(sum + 128 >> 8, -127, 127);
                o[y * 64 + x] = (y & 7) is 0 or 7 ? (short)(sum * deblock[v] >> 7) : (short)sum;
            }
        return Interlocked.CompareExchange(ref s_patterns[h * 13 + v], o, null) ?? o;
    }

    /// <summary>ff_h274_apply_film_grain; both frames are 8 bit 4:2:0 of the same size.</summary>
    public override void Apply(Frame output, Frame input, int seed)
    {
        int stride = output.Width + 7 & ~7;
        short[] grain = ArrayPool<short>.Shared.Rent(stride * 8 + 16);
        Span<byte> edge = stackalloc byte[64];
        for (int c = 0; c < 3; c++)
        {
            int w = c > 0 ? output.Width + 1 >> 1 : output.Width, h = c > 0 ? output.Height + 1 >> 1 : output.Height;
            if (!Present[c])
            {
                for (int y = 0; y < h; y++) input.Row(c, y, w).CopyTo(output.Row(c, y, w));
                continue;
            }
            ReadOnlySpan<uint> seeds = H274Tables.Seeds;
            uint state = seeds[(int)((uint)(seed + 85 * c) & 255)];
            ref var plane = ref input.Planes[c];
            var buf = plane.Buffer!.Span;
            for (int y = 0; y < h; y += 16)
            {
                uint rowState = state;
                for (int yy = 0; yy < 16 && y + yy < h; yy += 8)
                {
                    state = rowState;
                    for (int x = 0; x < w; x += 16)
                    {
                        int dx = (int)((state >> 16) % 52) & 0xFFFC, dy = (int)((state & 0xFFFF) % 56) & 0xFFF8;
                        bool invert = (state & 1) != 0;
                        state = Shift(state);
                        for (int xx = 0; xx < 16 && x + xx < w; xx += 8)
                        {
                            int at = plane.Offset + (y + yy) * plane.Stride + x + xx, step = plane.Stride;
                            scoped ReadOnlySpan<byte> src = buf.Slice(Math.Min(at, buf.Length));
                            if (src.Length < 7 * step + 8)
                            {
                                // blocks can go beyond the last row; there is nothing to read after the end of the buffer
                                edge.Clear();
                                for (int i = 0; i < 8 && i * step < src.Length; i++)
                                {
                                    var row = src[(i * step)..];
                                    row[..Math.Min(8, row.Length)].CopyTo(edge[(8 * i)..]);
                                }
                                src = edge;
                                step = 8;
                            }
                            Generate(grain.AsSpan(x + xx), stride, Average(src, step), c, invert, dy + yy, dx + xx, x + xx > 0 ? grain.AsSpan(x + xx - 2) : default);
                        }
                    }
                    for (int i = 0; i < 8 && y + yy + i < h; i++) Add(output.Row(c, y + yy + i, w), input.Row(c, y + yy + i, w), grain.AsSpan(i * stride, w));
                }
            }
        }
        ArrayPool<short>.Shared.Return(grain);
    }

    /// <summary>avg_8x8_c.</summary>
    private static int Average(ReadOnlySpan<byte> src, int stride)
    {
        var sum = Vector128<ushort>.Zero;
        for (int y = 0; y < 8; y++) sum += Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(src[(y * stride)..])).AsByte());
        return (ushort)Vector128.Sum(sum) >> 6;
    }

    /// <summary>generate: one 8x8 block; previous starts two samples before the block if the edge has to be smoothed.</summary>
    private void Generate(Span<short> o, int stride, int average, int c, bool invert, int y, int x, Span<short> previous)
    {
        int s = -1;
        byte[] lower = Lower[c], upper = Upper[c];
        for (int i = 0; i < lower.Length; i++)
            if (average >= lower[i] && average <= upper[i])
            {
                s = i;
                break;
            }
        if (s < 0)
        {
            for (int i = 0; i < 8; i++) o.Slice(i * stride, 8).Clear();
            return;
        }
        // chroma of 4:2:0: half the scale, twice the frequencies
        int chroma = c > 0 ? 1 : 0;
        ReadOnlySpan<short> model = Model[c].AsSpan(s * MaxValues, MaxValues);
        int scale = (short)(model[0] >> chroma), h = Math.Clamp((short)(model[1] << chroma), (short)2, (short)14) - 2, v = Math.Clamp((short)(model[2] << chroma), (short)2, (short)14) - 2;
        if (invert) scale = (short)-scale;
        int shift = Log2Scale + 6;
        ReadOnlySpan<short> db = Pattern(h, v).AsSpan(y * 64 + x);
        var factor = Vector256.Create((int)scale);
        for (int i = 0; i < 8; i++)
        {
            var g = Vector256.WidenLower(Vector128.Create(db.Slice(i * 64, 8)).ToVector256()) * factor >> shift << 24 >> 24; // int8_t
            Vector128.Narrow(g.GetLower(), g.GetUpper()).CopyTo(o.Slice(i * stride, 8));
        }
        if (previous.IsEmpty) return;
        for (int i = 0; i < 8; i++)
        {
            var p = previous.Slice(i * stride, 4);
            int l1 = p[0], l0 = p[1], r0 = p[2], r1 = p[3];
            p[2] = (short)(l0 + r0 * 2 + r1 >> 2);
            p[1] = (short)(r0 + l0 * 2 + l1 >> 2);
        }
    }

    /// <summary>add_8x8_clip_c.</summary>
    private static void Add(Span<byte> o, ReadOnlySpan<byte> a, ReadOnlySpan<short> b)
    {
        while (o.Length >= 16)
        {
            var v = Vector256.WidenLower(Vector128.Create(a[..16]).ToVector256()).AsInt16() + Vector256.Create(b[..16]);
            v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)255));
            Vector128.Narrow(v.GetLower().AsUInt16(), v.GetUpper().AsUInt16()).CopyTo(o);
            o = o[16..];
            a = a[16..];
            b = b[16..];
        }
        for (int i = 0; i < o.Length; i++) o[i] = (byte)Math.Clamp(a[i] + b[i], 0, 255);
    }
}

/// <summary>H274SEIPictureHash with ff_h274_hash_verify.</summary>
internal sealed class PictureHash : IDisposable
{
    public bool Present;
    private int _type;
    private readonly byte[] _hash = new byte[48];
    private IncrementalHash? _md5;

    /// <summary>A decoded picture hash message; false if it is damaged.</summary>
    public bool Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2 || payload[0] > 2) return false;
        int size = payload[0] switch { 0 => 16, 1 => 2, _ => 4 } * ((payload[1] & 0x80) != 0 ? 1 : 3);
        if (payload.Length < 2 + size) return false;
        (_type, Present) = (payload[0], true);
        _hash.AsSpan().Clear();
        payload.Slice(2, size).CopyTo(_hash);
        return true;
    }

    /// <summary>Checks all planes of the coded size.</summary>
    public bool Verify(Frame f, int width, int height)
    {
        var desc = PixelFormats.Get(f.PixelFormat);
        Span<byte> digest = stackalloc byte[16];
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int w = p > 0 ? width >> desc.Log2ChromaW : width, h = p > 0 ? height >> desc.Log2ChromaH : height, size = desc.Comp[0].Depth > 8 ? 2 : 1;
            bool ok;
            if (_type == 0)
            {
                _md5 ??= IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                for (int y = 0; y < h; y++) _md5.AppendData(f.Row(p, y, w * size));
                _md5.GetHashAndReset(digest);
                ok = digest.SequenceEqual(_hash.AsSpan(16 * p, 16));
            }
            else if (_type == 1)
            {
                uint crc = 0x0F1D;
                for (int y = 0; y < h; y++) crc = Crc.Crc16Ccitt.Update(crc, f.Row(p, y, w * size));
                ok = BinaryPrimitives.ReverseEndianness((ushort)crc) == BinaryPrimitives.ReadUInt16BigEndian(_hash.AsSpan(2 * p));
            }
            else
            {
                uint sum = 0;
                for (int y = 0; y < h; y++)
                {
                    var row = f.Row(p, y, w * size);
                    for (int x = 0; x < row.Length; x++)
                    {
                        int at = size == 2 ? x >> 1 : x;
                        sum += (uint)(row[x] ^ at & 0xFF ^ y & 0xFF ^ at >> 8 ^ y >> 8);
                    }
                }
                ok = sum == BinaryPrimitives.ReadUInt32BigEndian(_hash.AsSpan(4 * p));
            }
            if (!ok) return false;
        }
        return true;
    }

    public void Dispose() => _md5?.Dispose();
}
