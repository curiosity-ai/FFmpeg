// Port of libavfilter/vf_spp.c, vf_fspp.c, vf_fsppdsp.c, vf_pp7.c, vf_pp7dsp.h, vf_qp.c, qp_table.c and x86/vf_fspp.asm
// (vf_spp.c, vf_fspp.c, vf_pp7.c: GPL-2.0-or-later; the others LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.MpegEncode;
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Quantisers of the macroblocks of a frame, from AV_FRAME_DATA_VIDEO_ENC_PARAMS side data.</summary>
internal sealed class QpTable
{
    public const int SideDataType = 19;
    public sbyte[] Data = [];
    public int Stride;
    public bool Mpeg2, Valid;

    /// <summary>ff_qp_table_extract.</summary>
    public void Extract(Frame f)
    {
        Valid = false;
        if (f.SideData?.Find(static s => s.Type == SideDataType)?.Data is not { } d) return;
        int mbs = ((f.Width + 15) >> 4) * ((f.Height + 15) >> 4), blocks = BinaryPrimitives.ReadInt32LittleEndian(d), type = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(24)), qp = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(28));
        if (type is not (1 or 2) || blocks != 0 && blocks != mbs) throw FFmpegException.NotSupported("this kind of encoding parameters");
        if (Data.Length < mbs) Data = new sbyte[mbs];
        for (int i = 0; i < mbs; i++) Data[i] = (sbyte)(qp + (blocks == 0 ? 0 : Delta(d, i)));
        (Stride, Mpeg2, Valid) = ((f.Width + 15) >> 4, type == 2, true);
    }

    public static int Delta(byte[] d, int block)
    {
        long at = BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(8)) + block * BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(16));
        return BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan((int)at + 16));
    }

    public static byte[] Create(int blocks, int qp)
    {
        var d = new byte[64 + 20 * blocks];
        BinaryPrimitives.WriteInt32LittleEndian(d, blocks);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(8), 64);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(16), 20);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(24), 2);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(28), qp);
        return d;
    }

    public int Get(int x, int y)
    {
        int q = Data[x + y * Stride];
        return Mpeg2 ? q >> 1 : q;
    }
}

public sealed class QpFilter : VideoFilter
{
    private Expr? _expr;
    private string _text = "";
    private bool _perBlock;
    private readonly sbyte[] _lut = new sbyte[257];
    private readonly double[] _vars = new double[6];
    private int _w, _h;

    protected internal override void ConfigureOutput(Link o)
    {
        (_w, _h) = ((In.Width + 15) >> 4, (In.Height + 15) >> 4);
        if (Options.Str("qp") is not { Length: > 0 } s) return;
        _text = s;
        _expr = Expr.Parse(s, ["known", "qp", "x", "y", "w", "h"]);
        for (int i = -129; i < 128; i++)
        {
            double v = Eval(i != -129, i, double.NaN, double.NaN);
            if (double.IsNaN(v))
            {
                if (!s.AsSpan().ContainsAny('x', 'y')) throw Invalid($"qp: '{_text}' is not a number");
                _perBlock = true;
            }
            _lut[i + 129] = (sbyte)ToInt64(v);
        }
    }

    private static long ToInt64(double v) => float.IsNaN((float)v) || Math.Abs(v) >= 9.2e18 ? long.MinValue : (long)MathF.Round((float)v);

    private double Eval(bool known, double qp, double x, double y)
    {
        (_vars[0], _vars[1], _vars[2], _vars[3], _vars[4], _vars[5]) = (known ? 1 : 0, qp, x, y, _w, _h);
        return _expr!.Eval(_vars);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_expr is null || !Enabled)
        {
            Send(0, f);
            return;
        }
        int n = _w * _h, global = 0;
        byte[]? raw = f.SideData?.Find(static s => s.Type == QpTable.SideDataType)?.Data, old = raw;
        if (old is not null)
        {
            int blocks = BinaryPrimitives.ReadInt32LittleEndian(old);
            if (BinaryPrimitives.ReadInt32LittleEndian(old.AsSpan(24)) == 2 && (blocks == n || blocks == 0)) global = (sbyte)BinaryPrimitives.ReadInt32LittleEndian(old.AsSpan(28));
            else old = null;
            if (blocks == 0) old = null;
        }
        var d = QpTable.Create(_perBlock || raw is not null ? n : 0, _perBlock || raw is not null ? 0 : _lut[0]);
        if (_perBlock || raw is not null)
            for (int i = 0; i < n; i++)
            {
                int q = global + (old is null ? 0 : QpTable.Delta(old, i));
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(64 + 20 * i + 16), _perBlock ? (int)ToInt64(Eval(raw is not null, raw is null ? double.NaN : q, i % _w, i / _w)) : _lut[129 + (sbyte)q]);
            }
        // the reference appends a second entry, but readers find the first one
        (f.SideData ??= []).Add(new SideData(QpTable.SideDataType, d));
        Send(0, f);
    }
}

/// <summary>Base of the postprocessing filters that need a quantiser: an option, or side data of the frame.</summary>
public abstract class QuantizerFilter : VideoFilter
{
    private QpTable _table = new(), _nonB = new();
    private protected QpTable Table = null!;
    protected int Qp;
    /// <summary>The plane with eight mirrored samples around it.</summary>
    protected byte[] Src = [];
    protected int Stride;

    protected internal override void ConfigureOutput(Link o)
    {
        Qp = Options.I("qp");
        Stride = (In.Width + 32 + 15) & ~15;
        Src = new byte[Stride * ((In.Height + 32) & ~15) * (Depth > 8 ? 2 : 1) + 64];
    }

    protected abstract bool Active { get; }
    protected virtual bool SkipB => false;
    protected abstract void Plane(Frame o, int p, int w, int h);

    protected override void OnFrame(int pad, Frame f)
    {
        bool valid = Qp != 0;
        if (Qp == 0 && (!SkipB || f.PictureType != PictureType.B))
        {
            _table.Extract(f);
            if (SkipB) (_table, _nonB) = (_nonB, _table);
        }
        Table = SkipB ? _nonB : _table;
        valid |= Table.Valid;
        if (Active && Enabled && valid)
        {
            MakeWritable(f);
            for (int p = 0; p < Math.Min(In.Desc.PlaneCount, 3); p++)
            {
                int w = PlaneW(p), h = PlaneH(p), size = Depth > 8 ? 2 : 1;
                LoadPlane(f, p, w, h, size);
                Plane(f, p, w, h);
            }
        }
        Send(0, f);
    }

    private void LoadPlane(Frame f, int p, int w, int h, int size)
    {
        int ls = Stride * size;
        for (int y = 0; y < h; y++)
        {
            var d = Src.AsSpan((y + 8) * ls, (w + 16) * size);
            f.Row(p, y, w * size).CopyTo(d[(8 * size)..]);
            for (int x = 0; x < 8; x++)
                for (int b = 0; b < size; b++)
                {
                    d[(7 - x) * size + b] = d[(8 + x) * size + b];
                    d[(8 + w + x) * size + b] = d[(7 + w - x) * size + b];
                }
        }
        for (int y = 0; y < 8; y++)
        {
            Src.AsSpan((y + 8) * ls, ls).CopyTo(Src.AsSpan((7 - y) * ls));
            Src.AsSpan((h - y + 7) * ls, ls).CopyTo(Src.AsSpan((h + 8 + y) * ls));
        }
    }

    protected (int H, int V) Shifts(int p) => p == 0 ? (4, 4) : (4 - In.Desc.Log2ChromaW, 4 - In.Desc.Log2ChromaH);

    protected static ReadOnlySpan<byte> Dither =>
    [
        0, 48, 12, 60, 3, 51, 15, 63, 32, 16, 44, 28, 35, 19, 47, 31, 8, 56, 4, 52, 11, 59, 7, 55, 40, 24, 36, 20, 43, 27, 39, 23,
        2, 50, 14, 62, 1, 49, 13, 61, 34, 18, 46, 30, 33, 17, 45, 29, 10, 58, 6, 54, 9, 57, 5, 53, 42, 26, 38, 22, 41, 25, 37, 21,
    ];

    protected static Vector128<short> S(ReadOnlySpan<short> s, int i) => Vector128.Create(s.Slice(i, 8));
}

public sealed class SppFilter : QuantizerFilter
{
    /// <summary>Block offsets as x and y nibbles; the 1 &lt;&lt; quality entries for a quality begin at 1 &lt;&lt; quality.</summary>
    private static ReadOnlySpan<byte> Offsets =>
    [
        0x00, 0x00, 0x00, 0x44, 0x00, 0x22, 0x64, 0x46, 0x00, 0x51, 0x22, 0x73, 0x44, 0x15, 0x66, 0x37, 0x00, 0x40, 0x11, 0x51, 0x32, 0x72, 0x23, 0x63, 0x04, 0x44, 0x15, 0x55, 0x36, 0x76, 0x27, 0x67,
        0x00, 0x02, 0x04, 0x06, 0x11, 0x13, 0x15, 0x17, 0x20, 0x22, 0x24, 0x26, 0x31, 0x33, 0x35, 0x37, 0x40, 0x42, 0x44, 0x46, 0x51, 0x53, 0x55, 0x57, 0x60, 0x62, 0x64, 0x66, 0x71, 0x73, 0x75, 0x77,
        0x00, 0x44, 0x04, 0x40, 0x22, 0x66, 0x26, 0x62, 0x02, 0x46, 0x06, 0x42, 0x20, 0x64, 0x24, 0x60, 0x11, 0x55, 0x15, 0x51, 0x33, 0x77, 0x37, 0x73, 0x13, 0x57, 0x17, 0x53, 0x31, 0x75, 0x35, 0x71,
        0x01, 0x45, 0x05, 0x41, 0x23, 0x67, 0x27, 0x63, 0x03, 0x47, 0x07, 0x43, 0x21, 0x65, 0x25, 0x61, 0x10, 0x54, 0x14, 0x50, 0x32, 0x76, 0x36, 0x72, 0x12, 0x56, 0x16, 0x52, 0x30, 0x74, 0x34, 0x70,
    ];

    private short[] _temp = [];
    private readonly short[] _block = new short[64];

    protected override bool Active => Options.I("quality") != 0;
    protected override bool SkipB => !Options.B("use_bframe_qp");

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        _temp = new short[Src.Length];
    }

    protected override void Plane(Frame o, int p, int w, int h)
    {
        int log2 = Options.I("quality"), count = 1 << log2, size = Depth > 8 ? 2 : 1;
        var offsets = Offsets.Slice(count, count);
        bool soft = Options.I("mode") == 1;
        var (sh, sv) = Shifts(p);
        var t = _temp.AsSpan();
        ReadOnlySpan<byte> src = Src;
        _temp.AsSpan(0, 8 * Stride).Clear();
        for (int y = 0; y < h + 8; y += 8)
        {
            t.Slice((8 + y) * Stride, 8 * Stride).Clear();
            for (int x = 0; x < w + 8; x += 8)
            {
                int qp = Qp != 0 ? Qp : Math.Max(1, Table.Get(Math.Min(x, w - 1) >> sh, Math.Min(y, h - 1) >> sv));
                foreach (byte at in offsets)
                {
                    int i = x + (at >> 4) + (y + (at & 7)) * Stride;
                    if (size == 1) Block8(src[i..], t[i..], qp, soft);
                    else Block10(src[(2 * i)..], t[i..], qp, soft);
                }
            }
            if (y == 0) continue;
            for (int k = 0; k < Math.Min(8, h + 8 - y); k++) Store(o.Row(p, y - 8 + k, w * size), t.Slice((y + k) * Stride + 8, w), k, 6 - log2);
        }
    }

    private void Store(Span<byte> d, ReadOnlySpan<short> s, int y, int scale)
    {
        var dither = Dither.Slice(y * 8, 8);
        if (Depth == 8)
        {
            var v = Vector128.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dither), 0).AsByte()).AsInt16() >>> scale;
            var dd = Vector256.Create(v, v);
            int x = 0;
            for (; x <= d.Length - 16; x += 16)
            {
                var r = (Vector256.Create(s.Slice(x, 16)) + dd) >> (6 - scale);
                r = Vector256.Min(Vector256.Max(r, Vector256<short>.Zero), Vector256.Create((short)255));
                Vector128.Narrow(r.GetLower(), r.GetUpper()).AsByte().CopyTo(d[x..]);
            }
            for (; x < d.Length; x++) d[x] = (byte)Math.Clamp((s[x] + (dither[x & 7] >> scale)) >> (6 - scale), 0, 255);
            return;
        }
        int max = (1 << Depth) - 1;
        for (int x = 0; x < s.Length; x++)
        {
            // the reference writes 65535 for values above the maximum
            int v = ((s[x] << scale) + (dither[x & 7] >> 1)) >> 5;
            U16.Put(d, x, v < 0 ? 0 : v > max ? 65535 : v);
        }
    }

    /// <summary>Quantises and dequantises coefficients: small ones become zero.</summary>
    private static void Quantize(Span<short> b, int qp, bool soft)
    {
        int dc = (b[0] + 4) >> 3;
        short t = (short)(qp * 16 - 1);
        Vector256<short> vt = Vector256.Create(t), one = Vector256<short>.One;
        for (int i = 0; i < 64; i += 16)
        {
            var v = Vector256.Create((ReadOnlySpan<short>)b.Slice(i, 16));
            var keep = Vector256.GreaterThan(v, vt) | Vector256.LessThan(v, -vt);
            if (soft) v -= (vt ^ (v >> 15)) - (v >> 15);
            (((v >> 3) + ((v >> 2) & one)) & keep).CopyTo(b[i..]);
        }
        b[0] = (short)dc;
    }

    private void Accumulate(Span<short> t)
    {
        ReadOnlySpan<short> b = _block;
        for (int k = 0; k < 8; k++)
        {
            var r = t.Slice(k * Stride, 8);
            (Vector128.Create((ReadOnlySpan<short>)r) + S(b, k * 8)).CopyTo(r);
        }
    }

    private void Block8(ReadOnlySpan<byte> s, Span<short> t, int qp, bool soft)
    {
        for (int k = 0; k < 8; k++) Vector128.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(s[(k * Stride)..]), 0).AsByte()).AsInt16().CopyTo(_block.AsSpan(k * 8));
        FdctSse2.Transform(_block);
        Quantize(_block, qp, soft);
        SimpleIdct.Transform(_block);
        Accumulate(t);
    }

    private void Block10(ReadOnlySpan<byte> s, Span<short> t, int qp, bool soft)
    {
        for (int k = 0; k < 8; k++) Vector128.Create(s.Slice(2 * k * Stride, 16)).AsInt16().CopyTo(_block.AsSpan(k * 8));
        Fdct.Int10(_block);
        Quantize(_block, qp, soft);
        Idct10(_block);
        Accumulate(t);
    }

    /// <summary>ff_simple_idct_int16_10bit.</summary>
    private static void Idct10(Span<short> b)
    {
        Span<Vector256<int>> v = stackalloc Vector256<int>[8];
        for (int i = 0; i < 8; i++) v[i] = Vector256.WidenLower(Vector128.Create((ReadOnlySpan<short>)b.Slice(i * 8, 8)).ToVector256());
        Transpose(v);
        Pass(v, 12);
        Transpose(v);
        for (int i = 0; i < 8; i++) v[i] = v[i] << 16 >> 16;
        Pass(v, 19);
        for (int i = 0; i < 8; i++) Vector256.Narrow(v[i], v[i]).GetLower().CopyTo(b[(i * 8)..]);

        static void Pass(Span<Vector256<int>> v, int shift)
        {
            const int W1 = 22725, W2 = 21407, W3 = 19265, W4 = 16384, W5 = 12873, W6 = 8867, W7 = 4520;
            Vector256<int> r = v[0] * W4 + Vector256.Create(1 << (shift - 1)), q = v[4] * W4;
            Vector256<int> a0 = r + v[2] * W2 + q + v[6] * W6, a1 = r + v[2] * W6 - q - v[6] * W2, a2 = r - v[2] * W6 - q + v[6] * W2, a3 = r - v[2] * W2 + q - v[6] * W6;
            Vector256<int> b0 = v[1] * W1 + v[3] * W3 + v[5] * W5 + v[7] * W7, b1 = v[1] * W3 - v[3] * W7 - v[5] * W1 - v[7] * W5;
            Vector256<int> b2 = v[1] * W5 - v[3] * W1 + v[5] * W7 + v[7] * W3, b3 = v[1] * W7 - v[3] * W5 + v[5] * W3 - v[7] * W1;
            (v[0], v[1], v[2], v[3]) = ((a0 + b0) >> shift, (a1 + b1) >> shift, (a2 + b2) >> shift, (a3 + b3) >> shift);
            (v[7], v[6], v[5], v[4]) = ((a0 - b0) >> shift, (a1 - b1) >> shift, (a2 - b2) >> shift, (a3 - b3) >> shift);
        }

        static void Transpose(Span<Vector256<int>> v)
        {
            Span<int> t = stackalloc int[64];
            for (int i = 0; i < 8; i++) v[i].CopyTo(t[(i * 8)..]);
            for (int i = 0; i < 8; i++) v[i] = Vector256.Create(t[i], t[8 + i], t[16 + i], t[24 + i], t[32 + i], t[40 + i], t[48 + i], t[56 + i]);
        }
    }
}

public sealed class FastSppFilter : QuantizerFilter
{
    private static ReadOnlySpan<short> Custom =>
    [
        71, 296, 295, 237, 71, 40, 38, 19, 245, 193, 185, 121, 102, 73, 53, 27, 158, 129, 141, 107, 97, 73, 50, 26, 102, 116, 109, 98, 82, 66, 45, 23,
        71, 94, 95, 81, 70, 56, 38, 20, 56, 77, 74, 66, 56, 44, 30, 15, 38, 53, 50, 45, 38, 30, 21, 11, 20, 27, 26, 23, 20, 15, 11, 5,
    ];

    /// <summary>The place of the coefficients in a line, c g a e f d b h.</summary>
    private static ReadOnlySpan<byte> Order => [2, 6, 0, 4, 5, 3, 1, 7];

    private readonly short[] _base = new short[64], _scaled = new short[64];
    private short[] _temp = [], _block = [], _out = [];
    private int _lastQ;

    protected override bool Active => true;
    protected override bool SkipB => !Options.B("use_bframe_qp");

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        _temp = new short[Stride * 24 + 64];
        _block = new short[8 * (In.Width + 64)];
        _out = new short[8 * (In.Width + 64)];
        double bias = (1 << 4) + Options.I("strength");
        for (int i = 0; i < 64; i++) _base[i] = (short)(int)(Custom[(i & ~7) + Order[i & 7]] * (bias / 71.0) + 0.5);
    }

    private void SetQ(int q)
    {
        if (q == _lastQ) return;
        _lastQ = q;
        for (int i = 0; i < 64; i++) _scaled[i] = (short)(q * _base[i]);
    }

    protected override void Plane(Frame o, int p, int w, int h)
    {
        int log2 = Options.I("quality"), step = 6 - log2, y, scale = 5 - log2, tail = 0;
        while (tail < w + 8 - 88) tail += 88;
        var (sh, sv) = Shifts(p);
        if (Qp != 0) SetQ(Qp);
        // two halves of eight lines; the spare lines after them hold the wrapped lower part of the blocks
        _temp.AsSpan().Clear();
        for (y = step; y < h + 8; y += step)
        {
            int y1 = y - 8 + step, odd = y & 1, n = ((w + 6 + odd + 7) & ~7) + 8, qy = Math.Clamp(y - 4, 0, h - 1) >> sv;
            // one column per input position from x = -6 - odd on
            RowFdct(Src.AsSpan(y * Stride + 2 - odd), n);
            _out.AsSpan().Clear();
            for (int x = 0; x + 8 <= n; x += 2)
            {
                if (Qp == 0 && (x & 7) == 0 && x < tail) // the reference keeps the last quantiser for the rest of the line
                    SetQ(Table.Get(Math.Min(Math.Max(x - 2, 0), w - 1) >> sh, qy));
                ColumnFidct(_block.AsSpan(x * 8, 64), _out.AsSpan(x * 8, 64), _scaled);
            }
            RowIdct(y & 15, 2 - odd, n - 8);
            if ((y1 & 7) == 0 && y1 != 0) StoreSlice(o, p, w, y1 - 8, 8, (y1 & 8) != 0, scale);
        }
        if ((y & 7) != 0) StoreSlice(o, p, w, (y - 8) & ~7, y & 7, (y & 8) != 0, scale);
    }

    private void StoreSlice(Frame o, int p, int w, int y0, int rows, bool second, int scale)
    {
        for (int y = 0; y < rows; y++)
        {
            var dither = Dither.Slice(y * 8, 8);
            var s = _temp.AsSpan(8 + (y + (second ? 8 : 0)) * Stride, w);
            var other = _temp.AsSpan(8 + (y + (second ? 0 : 16)) * Stride, w);
            if (y0 + y < PlaneH(p))
            {
                var d = o.Row(p, y0 + y, w);
                int x = 0;
                var v = Vector128.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dither), 0).AsByte()).AsInt16() >>> scale;
                var dd = Vector256.Create(v, v);
                for (; x <= w - 16; x += 16)
                {
                    var r = Vector256.Create((ReadOnlySpan<short>)s.Slice(x, 16));
                    if (!second) r += Vector256.Create((ReadOnlySpan<short>)other.Slice(x, 16));
                    r = Vector256.Min(Vector256.Max((r + dd) >> (6 - scale), Vector256<short>.Zero), Vector256.Create((short)255));
                    Vector128.Narrow(r.GetLower(), r.GetUpper()).AsByte().CopyTo(d[x..]);
                }
                for (; x < w; x++) d[x] = (byte)Math.Clamp((short)(s[x] + (second ? 0 : other[x]) + (dither[x & 7] >> scale)) >> (6 - scale), 0, 255);
            }
            if (second) s.Clear();
            other.Clear();
        }
    }

    private static Vector128<short> Mul(Vector128<short> v, short c)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyHigh(v, Vector128.Create(c));
        var (l, h) = Vector128.Widen(v);
        return Vector128.Narrow(l * c >> 16, h * c >> 16);
    }

    private static Vector128<short> Keep(Vector128<short> v, Vector128<short> t) => v & (Vector128.GreaterThanOrEqual(v, t) | Vector128.LessThan(v, -t));

    /// <summary>ff_row_fdct: vertical transforms of eight lines; eight coefficients per input column.</summary>
    private void RowFdct(ReadOnlySpan<byte> s, int n)
    {
        for (int x = 0; x < n; x += 8)
        {
            Vector128<short> p0 = L(s, x, 0), p1 = L(s, x, 1), p2 = L(s, x, 2), p3 = L(s, x, 3), p4 = L(s, x, 4), p5 = L(s, x, 5), p6 = L(s, x, 6), p7 = L(s, x, 7);
            Vector128<short> t0 = p0 + p7, t7 = p0 - p7, t1 = p1 + p6, t6 = p1 - p6, t2 = p2 + p5, t5 = p2 - p5, t3 = p3 + p4, t4 = p3 - p4;
            Vector128<short> t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2, z1 = Mul((t12 + t13) << 2, 11585);
            var (o2, o3, o0, o1) = (t10 + t11, t10 - t11, t13 + z1, t13 - z1);
            (t10, t11, t12) = (t4 + t5, t5 + t6, t6 + t7);
            Vector128<short> z5 = Mul((t10 - t12) << 2, 6270), z2 = Mul(t10 << 2, 8867) + z5, z4 = Mul(t12 << 2, 21407) + z5, z3 = Mul(t11 << 2, 11585), z11 = t7 + z3, z13 = t7 - z3;
            Transpose(o0, o1, o2, o3, z13 + z2, z13 - z2, z11 + z4, z11 - z4, _block.AsSpan(x * 8, 64));
        }

        Vector128<short> L(ReadOnlySpan<byte> s, int x, int k) => Vector128.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(s[(k * Stride + x)..]), 0).AsByte()).AsInt16();
    }

    private static void ColumnFidct(ReadOnlySpan<short> d, Span<short> o, ReadOnlySpan<short> t)
    {
        Vector128<short> t0 = S(d, 0) + S(d, 56), t7 = S(d, 0) - S(d, 56), t1 = S(d, 8) + S(d, 48), t6 = S(d, 8) - S(d, 48);
        Vector128<short> t2 = S(d, 16) + S(d, 40), t5 = S(d, 16) - S(d, 40), t3 = S(d, 24) + S(d, 32), t4 = S(d, 24) - S(d, 32);
        Vector128<short> t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2, z1 = Mul((t12 + t13) << 2, 11585);
        t0 = Keep(t10 + t11, S(t, 0)) + Vector128.Create((short)2);
        t1 = Keep(t13 + z1, S(t, 16));
        t2 = Keep(t10 - t11, S(t, 32));
        t3 = Keep(t13 - z1, S(t, 48));
        (t10, t11, t13) = ((t0 + t2) >> 2, (t0 - t2) >> 2, (t1 + t3) >> 2);
        t12 = Mul(t1 - t3, 23170) - t13;
        (t0, t3, t1, t2) = (t10 + t13, t10 - t13, t11 + t12, t11 - t12);
        (t10, t11, t12) = (t4 + t5, t5 + t6, t6 + t7);
        Vector128<short> z5 = Mul((t10 - t12) << 2, 6270), z2 = Mul(t10 << 2, 8867) + z5, z4 = Mul(t12 << 2, 21407) + z5, z3 = Mul(t11 << 2, 11585), z11 = t7 + z3, z13 = t7 - z3;
        t4 = Keep(z11 + z4, S(t, 8));
        t5 = Keep(z13 - z2, S(t, 24));
        t6 = Keep(z13 + z2, S(t, 40));
        t7 = Keep(z11 - z4, S(t, 56));
        z13 = t6 + t5;
        Vector128<short> z10 = (t6 - t5) << 1, z12 = (t4 - t7) << 1;
        z11 = t4 + t7;
        t7 = (z11 + z13) >> 2;
        t11 = Mul(z11 - z13, 23170);
        z5 = Mul(z10 + z12, 15137);
        t10 = Mul(z12, 8867) - z5;
        t12 = Mul(z10, -21406) + z5;
        t6 = t12 - t7;
        t5 = t11 - t6;
        t4 = t10 + t5;
        A(o, 0, t0 + t7);
        A(o, 8, t1 + t6);
        A(o, 16, t2 + t5);
        A(o, 24, t3 - t4);
        A(o, 32, t3 + t4);
        A(o, 40, t2 - t5);
        A(o, 48, t1 - t6);
        A(o, 56, t0 - t7);

        static void A(Span<short> o, int i, Vector128<short> v) => (S(o, i) + v).CopyTo(o[i..]);
    }

    /// <summary>ff_row_idct: vertical inverse transforms, added to the lines from line on.</summary>
    private void RowIdct(int line, int left, int n)
    {
        var w = _wide;
        for (int x = 0; x < n; x += 8)
        {
            Transpose(S(_out, x * 8), S(_out, x * 8 + 8), S(_out, x * 8 + 16), S(_out, x * 8 + 24), S(_out, x * 8 + 32), S(_out, x * 8 + 40), S(_out, x * 8 + 48), S(_out, x * 8 + 56), w);
            Vector128<short> w0 = S(w, 0), w1 = S(w, 8), w2 = S(w, 16), w3 = S(w, 24), w4 = S(w, 32), w5 = S(w, 40), w6 = S(w, 48), w7 = S(w, 56);
            Vector128<short> t10 = w2 + w3, t11 = w2 - w3, t13 = w0 + w1, t12 = (Mul(w0 - w1, 23170) << 2) - t13;
            Vector128<short> t0 = t10 + t13, t3 = t10 - t13, t1 = t11 + t12, t2 = t11 - t12;
            Vector128<short> z13 = w4 + w5, z10 = w4 - w5, z11 = w6 + w7, z12 = w6 - w7, t7 = z11 + z13;
            t11 = Mul(z11 - z13, 11585);
            var z5 = Mul(z10 + z12, 15137);
            t10 = Mul(z12, 8867) - z5;
            t12 = Mul(z10, -21406) + z5;
            Vector128<short> t6 = (t12 << 3) - t7, t5 = (t11 << 3) - t6, t4 = (t10 << 3) + t5, four = Vector128.Create((short)4);
            A(x, 0, (t0 + t7 + four) >> 3);
            A(x, 1, (t1 + t6 + four) >> 3);
            A(x, 2, (t2 + t5 + four) >> 3);
            A(x, 3, (t3 - t4 + four) >> 3);
            A(x, 4, (t3 + t4 + four) >> 3);
            A(x, 5, (t2 - t5 + four) >> 3);
            A(x, 6, (t1 - t6 + four) >> 3);
            A(x, 7, (t0 - t7 + four) >> 3);
        }

        void A(int x, int k, Vector128<short> v)
        {
            var d = _temp.AsSpan((line + k) * Stride + left + x, 8);
            (S(d, 0) + v).CopyTo(d);
        }
    }

    private readonly short[] _wide = new short[64];

    private static void Transpose(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, Vector128<short> e, Vector128<short> f, Vector128<short> g, Vector128<short> h, Span<short> o)
    {
        var (a0, a1) = Zip(a, e);
        var (b0, b1) = Zip(b, f);
        var (c0, c1) = Zip(c, g);
        var (d0, d1) = Zip(d, h);
        (a, b) = Zip(a0, c0);
        (c, d) = Zip(b0, d0);
        (e, f) = Zip(a1, c1);
        (g, h) = Zip(b1, d1);
        (a0, a1) = Zip(a, c);
        (b0, b1) = Zip(b, d);
        (c0, c1) = Zip(e, g);
        (d0, d1) = Zip(f, h);
        a0.CopyTo(o);
        a1.CopyTo(o[8..]);
        b0.CopyTo(o[16..]);
        b1.CopyTo(o[24..]);
        c0.CopyTo(o[32..]);
        c1.CopyTo(o[40..]);
        d0.CopyTo(o[48..]);
        d1.CopyTo(o[56..]);

        static (Vector128<short>, Vector128<short>) Zip(Vector128<short> x, Vector128<short> y) => Sse2.IsSupported ? (Sse2.UnpackLow(x, y), Sse2.UnpackHigh(x, y))
            : (Vector128.Create(x[0], y[0], x[1], y[1], x[2], y[2], x[3], y[3]), Vector128.Create(x[4], y[4], x[5], y[5], x[6], y[6], x[7], y[7]));
    }
}

public sealed class Pp7Filter : QuantizerFilter
{
    private static readonly int[] s_factor = MakeFactors();
    private static readonly int[] s_limit = MakeLimits();
    /// <summary>The four vertical coefficients of every column.</summary>
    private readonly int[][] _v = [[], [], [], []];

    protected override bool Active => true;

    private static int[] MakeFactors()
    {
        ReadOnlySpan<int> n = [4, 5, 4, 10];
        var f = new int[16];
        for (int i = 0; i < 16; i++) f[i] = (1 << 16) / (n[i >> 2] * n[i & 3]);
        return f;
    }

    private static int[] MakeLimits()
    {
        var t = new int[99 * 16];
        for (int q = 0; q < 99; q++)
            for (int i = 0; i < 16; i++) t[q * 16 + i] = (int)(((i & 1) != 0 ? 3.16227766017 : 2) * ((i & 4) != 0 ? 3.16227766017 : 2) * Math.Max(1, q) * 4 - 1);
        return t;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        base.ConfigureOutput(o);
        for (int i = 0; i < 4; i++) _v[i] = new int[In.Width + 32];
    }

    protected override void Plane(Frame o, int p, int w, int h)
    {
        int mode = Options.I("mode");
        var (sh, sv) = Shifts(p);
        for (int y = 0; y < h; y++)
        {
            Columns(Src.AsSpan((y + 5) * Stride + 5), w + 6);
            var d = o.Row(p, y, w);
            var dither = Vector256.WidenLower(Vector128.WidenLower(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(Dither[((y & 7) * 8)..]), 0).AsByte()).ToVector256()).AsInt32();
            for (int x = 0; x < w; x += 8)
            {
                int qp = Qp != 0 ? Qp : Math.Clamp(Table.Get(x >> sh, y >> sv), 0, 98); // the C code reads outside of its table
                var v = mode == 0 ? Eight<Hard>(x, qp) : mode == 1 ? Eight<Soft>(x, qp) : Eight<Medium>(x, qp);
                v = Vector256.Min(Vector256.Max((v + dither) >> 6, Vector256<int>.Zero), Vector256.Create(255));
                if (x + 8 <= w) U8.Store8(d, x, v);
                else for (int i = x; i < w; i++) d[i] = (byte)v[i - x];
            }
        }
    }

    private static (Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>) Dct(Vector256<int> a, Vector256<int> b, Vector256<int> c, Vector256<int> d, Vector256<int> e, Vector256<int> f, Vector256<int> g)
    {
        Vector256<int> s0 = a + g, s1 = b + f, s2 = c + e, s = d + d, s3 = s - s0;
        s0 += s;
        s = s2 + s1;
        s2 -= s1;
        return (s0 + s, s3 + s3 + s2, s0 - s, s3 - s2 - s2);
    }

    private void Columns(ReadOnlySpan<byte> s, int n)
    {
        int ls = Stride;
        for (int x = 0; x < n; x += 8)
        {
            var (a, b, c, d) = Dct(U8.Load8(s, x), U8.Load8(s, x + ls), U8.Load8(s, x + 2 * ls), U8.Load8(s, x + 3 * ls), U8.Load8(s, x + 4 * ls), U8.Load8(s, x + 5 * ls), U8.Load8(s, x + 6 * ls));
            a.CopyTo(_v[0], x);
            b.CopyTo(_v[1], x);
            c.CopyTo(_v[2], x);
            d.CopyTo(_v[3], x);
        }
    }

    private interface IShrink { static abstract Vector256<int> Do(Vector256<int> v, Vector256<int> t); }

    private readonly struct Hard : IShrink
    {
        public static Vector256<int> Do(Vector256<int> v, Vector256<int> t) => v & Vector256.GreaterThan(Vector256.Abs(v), t);
    }

    private readonly struct Soft : IShrink
    {
        public static Vector256<int> Do(Vector256<int> v, Vector256<int> t)
        {
            var sign = v >> 31;
            return (v - ((t ^ sign) - sign)) & Vector256.GreaterThan(Vector256.Abs(v), t);
        }
    }

    private readonly struct Medium : IShrink
    {
        public static Vector256<int> Do(Vector256<int> v, Vector256<int> t)
        {
            Vector256<int> sign = v >> 31, a = Vector256.Abs(v), r = v - ((t ^ sign) - sign);
            return Vector256.ConditionalSelect(Vector256.GreaterThan(a, t + t), v, (r + r) & Vector256.GreaterThan(a, t));
        }
    }

    private Vector256<int> Eight<T>(int x, int qp) where T : struct, IShrink
    {
        ReadOnlySpan<int> f = s_factor, t = s_limit.AsSpan(qp * 16, 16);
        var sum = Vector256.Create(1 << 11);
        for (int i = 0; i < 4; i++)
        {
            // the coefficients of the horizontal transform are 4 apart in the tables
            ReadOnlySpan<int> r = _v[i].AsSpan(x, 14);
            var (a, b, c, d) = Dct(L(r, 0), L(r, 1), L(r, 2), L(r, 3), L(r, 4), L(r, 5), L(r, 6));
            sum += (i == 0 ? a : T.Do(a, Vector256.Create(t[i]))) * f[i];
            sum += T.Do(b, Vector256.Create(t[4 + i])) * f[4 + i];
            sum += T.Do(c, Vector256.Create(t[8 + i])) * f[8 + i];
            sum += T.Do(d, Vector256.Create(t[12 + i])) * f[12 + i];
        }
        return sum >> 12;

        static Vector256<int> L(ReadOnlySpan<int> s, int i) => Vector256.Create(s.Slice(i, 8));
    }
}
