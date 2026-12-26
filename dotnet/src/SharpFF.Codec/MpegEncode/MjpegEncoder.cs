// Port of libavcodec/mjpegenc.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Mjpeg;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Motion JPEG and AMV.</summary>
internal sealed class MjpegEncoder : MpvEnc
{
    public static readonly PixelFormat[] Formats =
        [PixelFormat.Yuvj420p, PixelFormat.Yuvj422p, PixelFormat.Yuvj444p, PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p];

    /// <summary>sp5x_qscale_five_quant_table: luma and chroma matrix of AMV in zigzag order.</summary>
    private static ReadOnlySpan<byte> AmvMatrix =>
    [
        13, 9, 10, 11, 10, 8, 13, 11, 10, 11, 14, 14, 13, 15, 19, 32,
        21, 19, 18, 18, 19, 39, 28, 30, 23, 32, 46, 41, 49, 48, 46, 41,
        45, 44, 51, 58, 74, 62, 51, 54, 70, 55, 44, 45, 64, 87, 65, 70,
        76, 78, 82, 83, 82, 50, 62, 90, 97, 90, 80, 96, 74, 81, 82, 79,
        14, 14, 14, 19, 17, 19, 38, 21, 21, 38, 79, 53, 45, 53, 79, 79,
        79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79,
        79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79,
        79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79,
    ];
    private static ReadOnlySpan<byte> Order420 => [0, 1, 2, 3, 4, 5];
    private static ReadOnlySpan<byte> Order422 => [0, 1, 4, 5, 2, 3, 6, 7];
    private static ReadOnlySpan<byte> Order444 => [0, 4, 5, 1, 6, 7, 2, 8, 9, 3, 10, 11];

    private readonly JpegEncTable[] _tables = JpegEncTable.Defaults();
    private readonly byte[] _acLength = new byte[64 * 128], _chromaAcLength = new byte[64 * 128];
    private readonly bool _forceDuplicated;
    private readonly int _xmpGainMap = -1;
    private bool _optimal, _xmpWarned;

    // symbols of the picture for optimal tables: bits 0-15 = extra bits, 16-23 = code (run << 4 | size), 24-25 = table
    private uint[] _symbols = [];
    private int _count;
    private readonly int[] _histogram = new int[1024];
    private readonly MjpegHuffmanBuilder _builder = new();

    public MjpegEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        CanSlice = Id == CodecId.Mjpeg;
        if (Id != CodecId.Mjpeg) return;
        _optimal = Reader.Int("huffman", 1, 0, 1, ("default", 0), ("optimal", 1)) == 1;
        _forceDuplicated = Reader.Bool("force_duplicated_matrix");
        _xmpGainMap = Reader.Int("xmp_gain_map", -1, -1, 1, ("auto", -1), ("false", 0), ("true", 1));
        IntraDcPrecision = Reader.Int("intra_dc_precision", 0, 0, 3);
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new MjpegEncoder(par, timeBase, options);

    public override void Init()
    {
        if ((Opt.MpvFlags & MpvFlag.QpRd) != 0) throw Invalid("QP RD is no longer compatible with MJPEG or AMV");
        JpegEnc.CheckFormat(Par, Opt.Strict);
        if (Par.Width > 65500 || Par.Height > 65500) throw Invalid("JPEG does not support resolutions above 65500x65500");
        base.Init();
    }

    protected override void Setup()
    {
        Format = OutFormat.Mjpeg;
        LowDelay = IntraOnly = true;
        (MinQCoeff, MaxQCoeff) = (-1023, 1023);
        BuildLengths();
        IntraAcLength = IntraAcLastLength = _acLength;
        IntraChromaAcLength = IntraChromaAcLastLength = _chromaAcLength;
        var dc = new byte[32];
        dc.AsSpan().Fill((byte)(8 >> IntraDcPrecision));
        Main.YDcScaleTable = Main.CDcScaleTable = dc;
        if (Id != CodecId.Amv) return;
        Main.CDcScaleTable = (byte[])dc.Clone();
        Main.YDcScaleTable.AsSpan().Fill(13);
        Main.CDcScaleTable.AsSpan().Fill(14);
        if ((Par.Height & 15) != 0 && Opt.Strict > -1)
            throw Invalid($"Heights which are not a multiple of 16 might fail with some decoders, use vstrict=-1 / -strict -1 to use {Par.Height} anyway.");
    }

    protected override void Finish()
    {
        if (_slices.Length > 1) _optimal = false;
    }

    /// <summary>init_uni_ac_vlc.</summary>
    private void BuildLengths()
    {
        for (int t = 0; t < 2; t++)
        {
            var (codes, len) = (_tables[2 + t].Codes, t == 0 ? _acLength : _chromaAcLength);
            for (int i = 0; i < 128; i++)
            {
                if (i == 64) continue;
                int bits = BitOperations.Log2((uint)Math.Abs(i - 64)) + 1;
                for (int run = 0; run < 64; run++)
                    len[run * 128 + i] = (byte)((run >> 4) * (codes[0xF0] & 0xFF) + (codes[(run & 15) << 4 | bits] & 0xFF) + bits);
            }
        }
    }

    protected override void SetPictureMatrices()
    {
        var s = Main;
        int q = s.QScale;
        CheckMatrix(Opt.IntraMatrix, (7 + q) / q, 65535);
        CheckMatrix(Opt.ChromaIntraMatrix, (7 + q) / q, 65535);
        if (Id != CodecId.Amv)
        {
            for (int i = 1; i < 64; i++)
            {
                int luma = Opt.IntraMatrix?[i] ?? Mpeg12Data.DefaultIntraMatrix[i], chroma = Opt.ChromaIntraMatrix?[i] ?? luma;
                IntraMatrix[Perm[i]] = MathUtil.ClipUInt8(luma * q >> 3);
                ChromaIntraMatrix[Perm[i]] = MathUtil.ClipUInt8(chroma * q >> 3);
            }
            IntraMatrix[0] = ChromaIntraMatrix[0] = (ushort)(8 >> IntraDcPrecision);
        }
        else
        {
            for (int i = 1; i < 64; i++)
            {
                int j = Perm[JpegTables.ZigZag[i]];
                (IntraMatrix[j], ChromaIntraMatrix[j]) = (AmvMatrix[i], AmvMatrix[64 + i]);
            }
            (IntraMatrix[0], ChromaIntraMatrix[0]) = (13, 14);
        }
        ConvertMatrix(QIntra, QIntra16, IntraMatrix, IntraQuantBias, 8, 8);
        ConvertMatrix(QChroma, QChroma16, ChromaIntraMatrix, IntraQuantBias, 8, 8);
        s.QScale = 8;
    }

    // ---------------------------------------------------------------- headers and tables

    protected override void EncodePictureHeader()
    {
        _count = 0;
        if (!_optimal) WriteHeader(Main);
    }

    private void WriteHeader(MpvContext s)
    {
        Span<byte> luma = stackalloc byte[64], chroma = stackalloc byte[64];
        for (int i = 0; i < 64; i++) (luma[i], chroma[i]) = ((byte)IntraMatrix[IntraScan.Perm[i]], (byte)ChromaIntraMatrix[IntraScan.Perm[i]]);
        byte[]? icc = Id == CodecId.Mjpeg ? JpegEnc.Icc(s.New.SideData) : null;
        byte[]? gain = null, xmp = null;
        if (Id == CodecId.Mjpeg && s.New.SideData?.Find(static x => x.Type == GainMapParams.FrameSideDataType) is { } side && GainMapParams.FromSideData(side.Data) is { } map)
        {
            if (!map.IsValid()) throw Invalid("invalid gain map parameters");
            gain = map.ToIso();
            if (_xmpGainMap != 0 && map.FitsXmp) xmp = System.Text.Encoding.UTF8.GetBytes(map.ToXmp(static v => CFormat.G(v)));
            else if (_xmpGainMap > 0) throw new SharpFFException(ErrorCode.OperationNotSupported, "Gain map metadata is incompatible with Ultra HDR XMP");
            else if (_xmpGainMap < 0 && !_xmpWarned)
            {
                Log.Warn("Gain map metadata is incompatible with Ultra HDR XMP");
                _xmpWarned = true;
            }
        }
        s.EnsureSpace(4096 + (gain?.Length ?? 0) + (xmp?.Length ?? 0) + (icc == null ? 0 : icc.Length + 18 * (icc.Length / 65519 + 1)));
        JpegEnc.PictureHeader(ref s.Pb, Par, new() { Tables = _tables, Luma = luma, Chroma = chroma, Icc = icc, GainMap = gain, GainMapXmp = xmp, Slices = _slices.Length > 1, ForceDuplicatedMatrix = _forceDuplicated });
        s.EscPos = s.Pb.Bytes;
        for (int i = 1; i < _slices.Length; i++) _slices[i].EscPos = 0;
    }

    /// <summary>ff_mjpeg_encode_stuffing.</summary>
    public override void EndSlice(MpvContext s, int lastMbY)
    {
        if (_optimal)
        {
            for (int t = 0; t < 4; t++)
            {
                _builder.Build(_histogram.AsSpan(t << 8, 256), _tables[t].Bits, _tables[t].Values);
                _tables[t].Build();
            }
            BuildLengths(); // for the trellis quantisation of the next picture
            WriteHeader(s);
            _headerBits = s.BitsDiff();
            WriteSymbols(s);
            s.ITexBits = s.BitsDiff();
        }
        s.EnsureSpace(64);
        int n = JpegEnc.EscapeCount(ref s.Pb, s.EscPos);
        s.EnsureSpace(n + 64);
        JpegEnc.Escape(ref s.Pb, s.EscPos, n);
        if (_slices.Length > 1 && lastMbY < s.MbHeight - 1) s.Pb.Put(16, 0xFFD0 + (lastMbY & 7));
        s.EscPos = s.Pb.Bytes;
        s.LastDc.AsSpan().Fill(128 << IntraDcPrecision);
    }

    public override bool IsGobStart(MpvContext s, bool start, int mbX, int mbY) => _slices.Length > 1 && mbX == 0 && mbY != 0;

    protected override void WriteTrailer(MpvContext s) => s.Pb.Put(16, 0xFFD9);

    /// <summary>mjpeg_encode_picture_frame.</summary>
    private void WriteSymbols(MpvContext s)
    {
        long bits = 0;
        for (int i = 0; i < 1024; i++) bits += (long)_histogram[i] * ((_tables[i >> 8].Codes[i & 255] & 0xFF) + (i & 15));
        if (bits > int.MaxValue / 2) throw Invalid("encoded frame too large");
        s.EnsureSpace((int)(bits >> 3) + 64);
        var pb = s.Pb;
        Span<uint> codes = stackalloc uint[1024];
        for (int t = 0; t < 4; t++) _tables[t].Codes.CopyTo(codes[(t << 8)..]);
        foreach (uint v in _symbols.AsSpan(0, _count))
        {
            uint c = codes[(int)(v >> 16) & 1023];
            int extra = (int)(v >> 16) & 15;
            pb.Put((int)(c & 0xFF) + extra, (c >> 8) << extra | v & 0xFFFF);
        }
        s.Pb = pb;
        _count = 0;
        _histogram.AsSpan().Clear();
    }

    // ---------------------------------------------------------------- macroblocks

    /// <summary>record_block.</summary>
    private void RecordBlock(MpvContext s, int n)
    {
        ReadOnlySpan<short> block = s.Block(n);
        int component = n <= 3 ? 0 : (n & 1) + 1, dc = block[0], last = s.BlockLastIndex[n], count = 0;
        Span<uint> symbols = _symbols.AsSpan(_count, 66);
        Span<int> histogram = _histogram.AsSpan(0, 1024);
        uint table = n <= 3 ? 0 : 1u << 24, v = Symbol(dc - s.LastDc[component], 0) | table;
        s.LastDc[component] = dc;
        histogram[(int)(v >> 16) & 1023]++;
        symbols[count++] = v;
        table |= 1u << 25;
        ReadOnlySpan<byte> scan = IntraScan.Perm.AsSpan(0, 64);
        int run = 0;
        for (int i = 1; i <= last && i < scan.Length; i++)
        {
            int val = block[scan[i] & 63];
            if (val == 0)
            {
                run++;
                continue;
            }
            for (; run >= 16; run -= 16)
            {
                histogram[(int)((0xF0u << 16 | table) >> 16) & 1023]++;
                symbols[count++] = 0xF0u << 16 | table;
            }
            v = Symbol(val, run) | table;
            histogram[(int)(v >> 16) & 1023]++;
            symbols[count++] = v;
            run = 0;
        }
        if (last < 63 || run != 0)
        {
            histogram[(int)(table >> 16) & 1023]++;
            symbols[count++] = table;
        }
        _count += count;
    }

    /// <summary>mjpeg_encode_coef.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Symbol(int val, int run)
    {
        int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(val));
        return (uint)((run << 4 | size) << 16 | (val + (val >> 31)) & ((1 << size) - 1));
    }

    private void EncodeBlock(MpvContext s, int n)
    {
        ReadOnlySpan<short> block = s.Block(n);
        var pb = s.Pb;
        int component = n <= 3 ? 0 : (n & 1) + 1, dc = block[0], last = s.BlockLastIndex[n], run = 0;
        JpegEnc.EncodeDc(ref pb, dc - s.LastDc[component], _tables[n < 4 ? 0 : 1].Codes);
        s.LastDc[component] = dc;
        ReadOnlySpan<uint> codes = _tables[n < 4 ? 2 : 3].Codes.AsSpan(0, 256);
        ReadOnlySpan<byte> scan = IntraScan.Perm.AsSpan(0, 64);
        for (int i = 1; i <= last && i < scan.Length; i++)
        {
            int val = block[scan[i] & 63];
            if (val == 0)
            {
                run++;
                continue;
            }
            uint c;
            for (; run >= 16; run -= 16)
            {
                c = codes[0xF0];
                pb.Put((int)(c & 0xFF), c >> 8);
            }
            int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(val));
            c = codes[run << 4 | size];
            pb.Put((int)(c & 0xFF) + size, (c >> 8) << size | (uint)(val + (val >> 31) & (1 << size) - 1));
            run = 0;
        }
        if (last < 63 || run != 0) pb.Put((int)(codes[0] & 0xFF), codes[0] >> 8);
        s.Pb = pb;
    }

    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        int count = s.ChromaFormat == 2 ? 4 : 6;
        var order = (s.ChromaFormat == 1 ? Order420 : s.ChromaFormat == 2 ? Order422 : Order444).Slice((int)(s.SkipDct & 1) * count, count);
        if (s.ChromaFormat == 3 && 16 * s.MbX + 8 >= s.Width) order = order[..3];
        if (_optimal)
        {
            if (_symbols.Length < _count + 6 * 66) Array.Resize(ref _symbols, Math.Max(_symbols.Length * 2, 1 << 16));
            foreach (byte n in order) RecordBlock(s, n);
        }
        else
        {
            foreach (byte n in order) EncodeBlock(s, n);
            s.ITexBits += s.BitsDiff();
        }
    }

    /// <summary>amv_encode_picture: AMV pictures are stored upside down.</summary>
    protected override int SourceRow(int y, int height) => Id == CodecId.Amv ? height - 1 - y : y;
}
