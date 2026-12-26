// Port of libavcodec/asv.c and asvdec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>ASUS V1 and V2 decoder.</summary>
public sealed class AsvDecoder : Decoder
{
    private static ReadOnlySpan<byte> ScanTable =>
    [
        0x00, 0x08, 0x01, 0x09, 0x10, 0x18, 0x11, 0x19, 0x02, 0x0A, 0x03, 0x0B, 0x12, 0x1A, 0x13, 0x1B,
        0x04, 0x0C, 0x05, 0x0D, 0x20, 0x28, 0x21, 0x29, 0x06, 0x0E, 0x07, 0x0F, 0x14, 0x1C, 0x15, 0x1D,
        0x22, 0x2A, 0x23, 0x2B, 0x30, 0x38, 0x31, 0x39, 0x16, 0x1E, 0x17, 0x1F, 0x24, 0x2C, 0x25, 0x2D,
        0x32, 0x3A, 0x33, 0x3B, 0x26, 0x2E, 0x27, 0x2F, 0x34, 0x3C, 0x35, 0x3D, 0x36, 0x3E, 0x37, 0x3F,
    ];

    // code, length pairs
    private static ReadOnlySpan<byte> CcpTab =>
    [
        0x2, 2, 0x7, 5, 0xB, 5, 0x3, 5, 0xD, 5, 0x5, 5, 0x9, 5, 0x1, 5, 0xE, 5, 0x6, 5, 0xA, 5, 0x2, 5, 0xC, 5, 0x4, 5, 0x8, 5, 0x3, 2, 0xF, 5,
    ];

    private static ReadOnlySpan<byte> LevelTab => [3, 4, 3, 3, 3, 2, 0, 3, 2, 2, 2, 3, 2, 4];
    private static ReadOnlySpan<byte> DcCcpTab => [0x2, 2, 0xB, 4, 0xF, 4, 0x3, 4, 0x5, 3, 0x7, 4, 0x1, 3, 0x0, 2];

    private static ReadOnlySpan<byte> AcCcpTab =>
        [0x00, 2, 0x37, 6, 0x05, 4, 0x17, 6, 0x02, 3, 0x27, 6, 0x0F, 6, 0x07, 6, 0x06, 3, 0x2F, 6, 0x01, 4, 0x1F, 5, 0x09, 4, 0x0D, 4, 0x0B, 4, 0x03, 4];

    private static readonly short[] s_ccp = Build(CcpTab, 5, false), s_level = Build(LevelTab, 4, false),
        s_dcCcp = Build(DcCcpTab, 4, true), s_acCcp = Build(AcCcpTab, 6, true), s_level2 = BuildLevel2();

    private readonly bool _v2;
    private readonly byte[] _scan = new byte[64], _mb = new byte[384];
    private readonly int[] _matrix = new int[64];
    private readonly short[] _block = new short[64];
    private byte[] _bits = [];

    /// <summary>symbol &lt;&lt; 8 | length by the next bits; symbol -1 for invalid codes.</summary>
    private static short[] Build(ReadOnlySpan<byte> tab, int bits, bool le)
    {
        var t = new short[1 << bits];
        Array.Fill(t, (short)-256);
        for (int s = 0; s < tab.Length / 2; s++) Add(t, bits, tab[2 * s], tab[2 * s + 1], s, le);
        return t;
    }

    private static void Add(short[] t, int bits, int code, int len, int symbol, bool le)
    {
        for (int k = 0; k < 1 << bits - len; k++) t[le ? code | k << len : code << bits - len | k] = (short)(symbol << 8 | len);
    }

    private static short[] BuildLevel2()
    {
        var t = new short[1024];
        Array.Fill(t, (short)-256);
        ReadOnlySpan<int> code =
        [
            0x3F0, 0x3D0, 0x3B0, 0x390, 0x370, 0x350, 0x330, 0x310, 0x2F0, 0x2D0, 0x2B0, 0x290, 0x270, 0x250, 0x230, 0x210,
            0x0F8, 0x0E8, 0x0D8, 0x0C8, 0x0B8, 0x0A8, 0x098, 0x088, 0x03C, 0x034, 0x02C, 0x024, 0x00E, 0x00A, 0x003, 0x000, 0x001,
            0x002, 0x006, 0x004, 0x00C, 0x014, 0x01C, 0x008, 0x018, 0x028, 0x038, 0x048, 0x058, 0x068, 0x078,
            0x010, 0x030, 0x050, 0x070, 0x090, 0x0B0, 0x0D0, 0x0F0, 0x110, 0x130, 0x150, 0x170, 0x190, 0x1B0, 0x1D0, 0x1F0,
        ];
        for (int s = 0; s < code.Length; s++)
        {
            int m = Math.Abs(s - 31), len = m == 0 ? 5 : m == 1 ? 2 : m <= 3 ? 4 : m <= 7 ? 6 : m <= 15 ? 8 : 10;
            Add(t, 10, code[s], len, s, true);
        }
        return t;
    }

    public AsvDecoder(CodecId id, CodecParameters par, CodecOptions o) : base(par, o)
    {
        _v2 = id == CodecId.Asv2;
        if (Par.Width <= 0 || Par.Height <= 0 || (long)Par.Width * Par.Height > int.MaxValue / 8) throw SharpFFException.InvalidData("asv: invalid picture size");
        Par.PixelFormat = PixelFormat.Yuv420p;
        int q = Par.ExtraData is { Length: > 0 } ex ? ex[0] : 0;
        if (q == 0)
        {
            Log.Error("illegal qscale 0");
            q = _v2 ? 10 : 6;
        }
        SimpleIdct.TransposeScan(ScanTable, _scan);
        for (int i = 0; i < 64; i++) _matrix[i] = 64 * (_v2 ? 2 : 1) * Mpeg12Data.DefaultIntraMatrix[ScanTable[i]] / q;
    }

    protected override void Decode(Packet pkt)
    {
        var data = pkt.Data;
        int w = Par.Width, h = Par.Height, mbw = (w + 15) / 16, mbh = (h + 15) / 16, mbw2 = w / 16, mbh2 = h / 16;
        if (data.Length * 8L < mbh * mbw * 13L) throw SharpFFException.InvalidData("asv: packet too small");
        BitReader be = default;
        BitReaderLE le = default;
        if (_v2) le = new(pkt.PaddedData, data.Length);
        else
        {
            if (_bits.Length < data.Length + 64) _bits = new byte[data.Length + data.Length / 4 + 64];
            LosslessDsp.SwapWords(data, _bits);
            _bits.AsSpan(data.Length & ~3, 64).Clear();
            be = new(_bits, data.Length);
        }
        var f = NewFrame();
        try
        {
            f.AllocVideo(PixelFormat.Yuv420p, w, h, pool: Pictures);
            for (int y = 0; y < mbh2; y++)
                for (int x = 0; x < mbw2; x++) Macroblock(ref be, ref le, f, x, y);
            // the partly visible macroblocks follow: the right column, then the bottom row
            if (mbw2 != mbw)
                for (int y = 0; y < mbh2; y++) Macroblock(ref be, ref le, f, mbw2, y);
            if (mbh2 != mbh)
                for (int x = 0; x < mbw; x++) Macroblock(ref be, ref le, f, x, mbh2);
        }
        catch
        {
            Recycle(f);
            throw;
        }
        f.PictureType = PictureType.I;
        f.IsKey = true;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    private void Macroblock(ref BitReader be, ref BitReaderLE le, Frame f, int mbx, int mby)
    {
        bool whole = 16 * mbx + 16 <= f.Width && 16 * mby + 16 <= f.Height;
        for (int i = 0; i < 6; i++)
        {
            Array.Clear(_block);
            if (_v2) Block2(ref le); else Block1(ref be);
            int p = i < 4 ? 0 : i - 3, x = p == 0 ? 16 * mbx + (i & 1) * 8 : 8 * mbx, y = p == 0 ? 16 * mby + (i >> 1) * 8 : 8 * mby;
            if (whole)
            {
                int s = f.Stride(p);
                SimpleIdct.PutTransposed(_block, f.Data(p)[(y * s + x)..], s);
                continue;
            }
            SimpleIdct.PutTransposed(_block, _mb, 8);
            int pw = p == 0 ? f.Width : f.Width + 1 >> 1, ph = p == 0 ? f.Height : f.Height + 1 >> 1, n = Math.Min(8, pw - x);
            if (n <= 0) continue;
            for (int j = 0; j < 8 && y + j < ph; j++) _mb.AsSpan(8 * j, n).CopyTo(f.Row(p, y + j, pw)[x..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Get(ref BitReader br, short[] table, int bits)
    {
        int e = table[(int)br.Peek(bits)];
        br.SkipUnchecked((byte)e);
        return e >> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Get(ref BitReaderLE br, short[] table, int bits)
    {
        int e = table[(int)br.Peek(bits)];
        br.SkipUnchecked((byte)e);
        return e >> 8;
    }

    private void Block1(ref BitReader reader)
    {
        var br = reader;
        var b = _block;
        b[0] = (short)(8 * br.Read(8));
        for (int i = 0; i < 11; i++)
        {
            int ccp = Get(ref br, s_ccp, 5);
            if (ccp == 0) continue;
            if (ccp == 16) break;
            if (ccp < 0 || i >= 10) throw SharpFFException.InvalidData("coded coeff pattern damaged");
            for (int k = 0, m = 8; k < 4; k++, m >>= 1)
                if ((ccp & m) != 0)
                {
                    int l = Get(ref br, s_level, 4);
                    l = l == 3 ? (sbyte)br.Read(8) : l - 3;
                    b[_scan[4 * i + k]] = (short)(l * _matrix[4 * i + k] >> 4);
                }
        }
        reader = br;
    }

    private void Block2(ref BitReaderLE reader)
    {
        var br = reader;
        var b = _block;
        int count = (int)br.Read(4);
        b[0] = (short)(8 * br.Read(8));
        int ccp = Get(ref br, s_dcCcp, 4) & 7;
        for (int i = 0; i <= count; i++)
        {
            if (i > 0) ccp = Get(ref br, s_acCcp, 6);
            if (ccp == 0) continue;
            for (int k = 0, m = 8; k < 4; k++, m >>= 1)
                if ((ccp & m) != 0)
                {
                    int l = Get(ref br, s_level2, 10);
                    l = l == 31 ? (sbyte)br.Read(8) : l - 31;
                    b[_scan[4 * i + k]] = (short)(l * _matrix[4 * i + k] >> 4);
                }
        }
        reader = br;
    }
}
