// Port of libavcodec/ffv1enc.c and ffv1enc_template.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>FFV1 encoder, versions 0, 1, 3 and 4. Two-pass statistics (-pass 1/2) are not supported.</summary>
public sealed class Ffv1Encoder : Encoder
{
    private sealed class Slice : Ffv1Slice
    {
        public RacEncoder C;
        public int ByteCount;
        public readonly int[][] Rows = [[], [], [], []];    // source samples of one line, entry 0 is always 0
        public Residuals Line = new(0);
        public ulong[][] Units = [];                        // float32: value << 32 | position
        public int[][] Bitmap = [];
        public Ffv1FloatRemap? Remapper;
        public long[] Stat = [];
    }

    private readonly Ffv1Context _f = new();
    private readonly Slice[] _slices;
    private readonly PixFmtDescriptor _desc;
    private readonly bool _packed, _packedAlpha, _swapped;
    private readonly int _contextModel, _remapMode, _gop, _threads;
    private readonly byte[] _buf;
    private Frame _frame = null!;
    private int _pictureNumber;

    internal static readonly PixelFormat[] Formats = [.. new[]
    {
        "yuv420p", "yuva420p", "yuva422p", "yuv444p", "yuva444p", "yuv440p", "yuv422p", "yuv411p", "yuv410p", "bgr0", "bgra",
        "yuv420p16", "yuv422p16", "yuv444p16", "yuv444p9", "yuv422p9", "yuv420p9", "yuv420p10", "yuv422p10", "yuv444p10",
        "yuv420p12", "yuv422p12", "yuv444p12", "yuva444p16", "yuva422p16", "yuva420p16", "yuva444p12", "yuva422p12",
        "yuva444p10", "yuva422p10", "yuva420p10", "yuva444p9", "yuva422p9", "yuva420p9", "gray16", "gray", "gbrp9", "gbrp10",
        "gbrp12", "gbrp14", "gbrap14", "gbrap10", "gbrap12", "ya8", "gray10", "gray12", "gray14", "gbrp16", "rgb48", "gbrap16",
        "rgba64", "gray9", "yuv420p14", "yuv422p14", "yuv444p14", "yuv440p10", "yuv440p12", "yaf16", "grayf16", "gbrpf16", "gbrpf32",
        "bayer_rggb16",
    }.Select(PixelFormats.FromName)];

    public Ffv1Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        var f = _f;
        Par.CodecId = CodecId.Ffv1;
        if (Par.BitRate == 0) Par.BitRate = 200000;      // the AVCodecContext default ends up in container headers
        (f.Width, f.Height, f.PixFmt) = (Par.Width, Par.Height, Par.PixelFormat);
        _desc = PixelFormats.Get(f.PixFmt);
        _threads = o.Threads;
        _gop = o.GetInt("g", 12);
        _contextModel = Range(o.GetInt("context", 0), 0, 2, "context");
        int coder = Named(o, "coder", 0, ("rice", 0), ("range_def", -2), ("range_tab", 2), ("ac", 1));
        f.Ac = Range(coder, -2, 2, "coder") switch { 1 => Ffv1Context.AcRangeCustomTab, -2 => Ffv1Context.AcRangeDefaultTab, var v => v };
        if (f.Ac < 0) throw SharpFFException.InvalidArgument("ffv1: invalid coder type");
        int qtable = Range(Named(o, "qtable", -1, ("default", -1), ("8bit", 0), ("greater8bit", 1)), -1, 2, "qtable");
        _remapMode = Range(Named(o, "remap_mode", -1, ("auto", -1), ("off", 0), ("dualrle", 1), ("flipdualrle", 2)), -1, 2, "remap_mode");
        int optimizer = Range(o.GetInt("remap_optimizer", 3), 0, 5, "remap_optimizer");
        f.Ec = Range(o.GetInt("slicecrc", -1), -1, 2, "slicecrc");
        int slices = o.GetInt("slices", 0), level = o.GetInt("level", -99);

        SetupPlaneInfo();
        if (_remapMode < 0) _remapMode = f.Flt ? 2 : 0;
        if (_remapMode == 0 && f.BitsPerRawSample == 32) throw SharpFFException.InvalidArgument("32bit requires remap");
        if (_remapMode == 2 && !(f.BitsPerRawSample is 16 or 32 && f.Flt)) throw SharpFFException.InvalidArgument("remap 2 is for float16/32/64 only");
        if (f.Bayer && ((f.Width | f.Height) & 1) != 0) throw SharpFFException.InvalidArgument("bayer requires even dimensions");
        if (f.BitsPerRawSample > (f.Version > 3 ? 16 : 8) && _remapMode == 0 && f.Ac == Ffv1Context.AcGolombRice)
            f.Ac = Ffv1Context.AcRangeCustomTab;
        _packed = _desc.PlaneCount == 1;
        _packedAlpha = _packed && f.Transparency;
        _swapped = !_packed && !f.Use32Bit && !f.Transparency;      // the C code reads the planes of GBR formats as b, g, r here

        SetupVersion(slices, level);
        SetupQuantTables((qtable == -1 && f.BitsPerRawSample <= 8) || qtable == 1);
        if (f.Version > 1)
        {
            DetermineSlices(slices);
            if (f.Ac == Ffv1Context.AcGolombRice && f.BitsPerRawSample == 32 &&
                (f.Width + f.NumHSlices - 1) / f.NumHSlices * (long)((f.Height + f.NumVSlices - 1) / f.NumVSlices) > 1 << 18)
                throw SharpFFException.InvalidArgument("Slices larger than 262144 pixels are not supported with 32bit floats and the Golomb-Rice coder");
            WriteExtraData();
        }

        f.SliceCount = f.MaxSliceCount = f.NumHSlices * f.NumVSlices;
        _slices = new Slice[f.SliceCount];
        int planes = 1 + (f.ChromaPlanes ? 2 : 0) + (f.Transparency ? 1 : 0);
        for (int i = 0; i < _slices.Length; i++)
        {
            var s = _slices[i] = new();
            f.InitSlice(s, i);
            s.Remap = _remapMode;
            for (int p = 0; p < f.PlaneCount; p++)
            {
                (s.Planes[p].QuantTableIndex, s.Planes[p].ContextCount) = (_contextModel, f.Quant[_contextModel].ContextCount);
                s.Planes[p].Ensure(f.Ac == Ffv1Context.AcGolombRice);
            }
            for (int p = 0; p < 4; p++) s.Rows[p] = new int[s.Width + 1];
            s.Line = new(s.Width);
            s.Stat = new long[15];
            if (_remapMode == 0) continue;
            if (f.BitsPerRawSample == 32)
            {
                (s.Units, s.Bitmap) = (new ulong[planes][], new int[planes][]);
                for (int p = 0; p < planes; p++) (s.Units[p], s.Bitmap[p]) = (new ulong[s.Width * s.Height], new int[s.Width * s.Height]);
                s.Remapper = new(optimizer);
            }
            else
                for (int p = 0; p < planes; p++) s.FltMap[p] = new int[65536];
        }
        _buf = new byte[(int)Math.Min(BufferSize(), int.MaxValue - 64 - 32)];
    }

    private static int Range(int v, int min, int max, string name) =>
        v >= min && v <= max ? v : throw SharpFFException.OutOfRange($"Value {v} for parameter '{name}' out of range [{min} - {max}]");

    private static int Named(CodecOptions o, string name, int def, params ReadOnlySpan<(string Name, int Value)> names)
    {
        if (o.TryGetValue(name, out var s))
            foreach (var (n, v) in names)
                if (n == s) return v;
        return o.GetInt(name, def);
    }

    // ------------------------------------------------------------------ setup

    /// <summary>ff_ffv1_encode_setup_plane_info.</summary>
    private void SetupPlaneInfo()
    {
        var f = _f;
        var d = _desc;
        int depth = d.Comp[0].Depth, set = Par.BitsPerRawSample;
        f.Transparency = d.Has(PixFmtFlags.Alpha);
        f.Flt = d.Has(PixFmtFlags.Float);
        f.ChromaPlanes = d.NbComponents >= 3;
        f.ChromaHShift = d.Log2ChromaW;
        f.ChromaVShift = d.Log2ChromaH;
        f.BitsPerRawSample = depth > 8 && set != 0 ? set : depth;
        if (f.PixFmt == PixelFormats.FromName("bayer_rggb16"))
        {
            (f.Colorspace, f.Bayer, f.Use32Bit, f.BitsPerRawSample, f.Version) = (2, true, true, 16, 4);
            f.ChromaPlanes = true;
        }
        else if (d.Has(PixFmtFlags.Rgb))
        {
            f.Colorspace = 1;
            if (depth > 8)
            {
                f.Version = 1;
                if (d.PlaneCount == 1) f.BitsPerRawSample = 16;
                if (f.BitsPerRawSample >= 16) f.Use32Bit = true;
                else if (f.BitsPerRawSample <= 8) throw SharpFFException.InvalidData("bits_per_raw_sample invalid");
            }
        }
        else if (depth > 8)
        {
            if (f.BitsPerRawSample <= 8) throw SharpFFException.InvalidData("bits_per_raw_sample invalid");
            f.PackedAtLsb = depth < 16;
            f.Version = 1;
        }
        if (f.Flt || _remapMode > 0) f.Version = Math.Max(f.Version, 4);
    }

    /// <summary>The version negotiation of ff_ffv1_encode_init.</summary>
    private void SetupVersion(int slices, int level)
    {
        var f = _f;
        if (slices > 1) f.Version = Math.Max(f.Version, 2);
        if (slices == 0 && level < 0 && f.Width * f.Height > 720 * 576) f.Version = Math.Max(f.Version, 2);
        if (level <= 0 && f.Version == 2) f.Version = 3;
        if (level is >= 0 and <= 4)
        {
            if (level < f.Version) throw SharpFFException.InvalidArgument($"Version {f.Version} needed for requested features but {level} requested");
            f.Version = level;
        }
        else if (f.Version < 3) f.Version = 3;
        if (f.Ec < 0) f.Ec = f.Version >= 4 ? 2 : f.Version >= 3 ? 1 : 0;
        if (f.Ec == 1) f.Version = Math.Max(f.Version, 3);
        if (f.Ec == 2)
        {
            f.Version = Math.Max(f.Version, 4);
            f.CrcRef = 0x7a8c4079;
        }
        if (f.Ac == Ffv1Context.AcRangeCustomTab) Ver2State.CopyTo(f.StateTransition);
        else
            for (int i = 1; i < 256; i++) f.StateTransition[i] = (byte)RacTables.Default.One(i);
        f.Tables = f.Ac == Ffv1Context.AcRangeCustomTab ? RacTables.FromStateTransition(f.StateTransition) : RacTables.Default;
        f.PlaneCount = f.Bayer ? 3 : (f.Transparency ? 3 : 2) - (!f.ChromaPlanes && f.Version > 3 ? 1 : 0);
        f.MicroVersion = f.Version switch { 3 => 4, 4 => 10, _ => 0 };
        f.CombinedVersion = (f.Version << 16) + f.MicroVersion;
    }

    private void SetupQuantTables(bool low)
    {
        // |difference| thresholds at which each level starts
        byte[] wide = low ? [1, 2, 5, 12, 35] : [5, 13, 27, 56];
        byte[] narrow = low ? [1, 4] : [11, 50];
        var f = _f;
        int n = 2 * wide.Length + 1;
        f.Quant[0] = Make(n * n * n, wide, wide, wide);
        f.Quant[1] = Make(n * n * 125, wide, wide, narrow, narrow, narrow);
        f.QuantTableCount = 2;
        if (_contextModel == 2) f.Quant[f.QuantTableCount++] = Make(25, narrow, narrow);

        static QuantTableSet Make(int count, params ReadOnlySpan<byte[]> tables)
        {
            var set = new QuantTableSet { ContextCount = (count + 1) / 2 };
            int scale = 1;
            for (int t = 0; t < tables.Length; t++)
            {
                byte[] th = tables[t];
                for (int i = 0; i < 256; i++)
                {
                    int a = i < 128 ? i : Math.Min(256 - i, 127), level = 0;
                    while (level < th.Length && a >= th[level]) level++;
                    set.Q[t * 256 + i] = (short)(scale * (i < 128 ? level : -level));
                }
                scale *= 2 * th.Length + 1;
            }
            return set;
        }
    }

    private static bool NeedNewSlices(int width, int slices, int shift)
    {
        int mpw = 1 << shift, i = (int)(width * (long)(slices - 1) / slices);
        return width % mpw != 0 && (width - i) % mpw == 0;
    }

    /// <summary>ff_ffv1_encode_determine_slices.</summary>
    private void DetermineSlices(int slices)
    {
        var f = _f;
        int planes = 1 + (f.ChromaPlanes ? 2 : 0) + (f.Bayer ? 1 : 0) + (f.Transparency ? 1 : 0);
        int maxH = MathUtil.CeilRShift(f.Width, f.Bayer ? 1 : f.ChromaHShift), maxV = MathUtil.CeilRShift(f.Height, f.Bayer ? 1 : f.ChromaVShift);
        int v = Math.Min(f.Width > 352 || f.Height > 288 || slices == 0 ? 2 : 1, maxV);
        for (; v <= 32; v++)
            for (int h = v; h <= 2 * v; h++)
            {
                int maxw = (f.Width + h - 1) / h, maxh = (f.Height + v - 1) / v;
                if (h > maxH || v > maxV || maxw * maxh * (long)(f.BitsPerRawSample + 1) * planes > 8 << 24) continue;
                if (f.Version < 4 && (NeedNewSlices(f.Width, h, f.ChromaHShift) || NeedNewSlices(f.Height, v, f.ChromaVShift))) continue;
                (f.NumHSlices, f.NumVSlices) = (h, v);
                if (slices == h * v && slices <= Ffv1Context.MaxSlices) return;
                if (maxw * maxh <= 360 * 288 && slices == 0) return;
            }
        throw SharpFFException.NotSupported($"Unsupported number {slices} of slices requested, please specify a supported number with -slices (ex:4,6,9,12,16, ...)");
    }

    /// <summary>ff_ffv1_write_extradata.</summary>
    private void WriteExtraData()
    {
        var f = _f;
        var t = RacTables.Default;
        var buf = new byte[10000];
        var c = new RacEncoder();
        c.Init(0, buf.Length);
        Span<byte> state = stackalloc byte[Ffv1Context.ContextSize];
        state.Fill(128);
        c.PutSymbol(state, f.Version, false, buf, t);
        if (f.Version > 2) c.PutSymbol(state, f.MicroVersion, false, buf, t);
        c.PutSymbol(state, f.Ac, false, buf, t);
        if (f.Ac == Ffv1Context.AcRangeCustomTab)
            for (int i = 1; i < 256; i++) c.PutSymbol(state, f.StateTransition[i] - t.One(i), true, buf, t);
        c.PutSymbol(state, f.Colorspace, false, buf, t);
        c.PutSymbol(state, f.BitsPerRawSample, false, buf, t);
        c.Put(ref state[0], f.ChromaPlanes, buf, in t.T);
        c.PutSymbol(state, f.ChromaHShift, false, buf, t);
        c.PutSymbol(state, f.ChromaVShift, false, buf, t);
        c.Put(ref state[0], f.Transparency, buf, in t.T);
        if (f.Colorspace == 2) c.PutSymbol(state, 0, false, buf, t);
        c.PutSymbol(state, f.NumHSlices - 1, false, buf, t);
        c.PutSymbol(state, f.NumVSlices - 1, false, buf, t);
        c.PutSymbol(state, f.QuantTableCount, false, buf, t);
        for (int i = 0; i < f.QuantTableCount; i++) WriteQuantTables(ref c, buf, f.Quant[i]);
        for (int i = 0; i < f.QuantTableCount; i++) c.Put(ref state[0], false, buf, in t.T);
        if (f.Version > 2)
        {
            c.PutSymbol(state, f.Ec, false, buf, t);
            f.Intra = _gop < 2;
            c.PutSymbol(state, f.Intra ? 1 : 0, false, buf, t);
            if (f.CombinedVersion >= 0x40004) c.PutSymbol(state, f.Flt ? 1 : 0, false, buf, t);
        }
        int size = c.Terminate(false, buf, t);
        WriteCrc(buf, 0, size);
        Par.ExtraData = buf.AsSpan(0, size + 4).ToArray();
    }

    private void WriteCrc(byte[] buf, int start, int size)
    {
        uint v = Crc.Crc32Ieee.Update(_f.CrcRef, buf.AsSpan(start, size)) ^ (_f.CrcRef != 0 ? 0x8CD88196 : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(start + size), v);
    }

    private static void WriteQuantTables(ref RacEncoder c, Span<byte> buf, QuantTableSet set)
    {
        Span<byte> state = stackalloc byte[Ffv1Context.ContextSize];
        for (int t = 0; t < 5; t++)
        {
            state.Fill(128);
            int last = 0, i;
            for (i = 1; i < 128; i++)
                if (set.Q[t * 256 + i] != set.Q[t * 256 + i - 1])
                {
                    c.PutSymbol(state, i - last - 1, false, buf, RacTables.Default);
                    last = i;
                }
            c.PutSymbol(state, i - last - 1, false, buf, RacTables.Default);
        }
    }

    /// <summary>ff_ffv1_encode_buffer_size.</summary>
    private long BufferSize()
    {
        var f = _f;
        long w = f.Width + f.NumHSlices, h = f.Height + f.NumVSlices, size = w * h * (f.Transparency ? 2 : 1);
        if (f.ChromaPlanes) size += -((-w) >> f.ChromaHShift) * -((-h) >> f.ChromaVShift) * 2;
        size += f.SliceCount * 800;
        if (f.Version > 3)
        {
            size *= f.BitsPerRawSample + 1;
            if (_remapMode != 0) size += f.SliceCount * 70000L * (1 + (f.ChromaPlanes ? 2 : 0) + (f.Bayer ? 1 : 0) + (f.Transparency ? 1 : 0));
        }
        else
        {
            size += f.SliceCount * 2L * (f.Width + f.Height);
            size *= 8 * (2 * f.BitsPerRawSample + 5);
        }
        return (size >> 3) + 16384;
    }

    // ------------------------------------------------------------------ frame level

    protected override void Encode(Frame frame)
    {
        var f = _f;
        var buf = _buf;
        _frame = frame;
        var def = RacTables.Default;
        var c = new RacEncoder();
        c.Init(0, buf.Length);
        byte key = 128;
        f.KeyFrame = _gop == 0 || _pictureNumber % _gop == 0;
        c.Put(ref key, f.KeyFrame, buf, in def.T);
        if (f.KeyFrame) WriteHeader(ref c, buf);

        int n = f.SliceCount, len = buf.Length / n;
        _slices[0].C = c;
        _slices[0].C.End = len;
        for (int i = 1; i < n; i++) _slices[i].C.Init((int)(buf.Length * (long)i / n), len);
        if (_threads > 1 && n > 1)
        {
            try { Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = _threads }, i => EncodeSlice(_slices[i])); }
            catch (AggregateException e) when (e.InnerException is SharpFFException inner) { throw inner; }
        }
        else
            for (int i = 0; i < n; i++) EncodeSlice(_slices[i]);

        int pos = 0;
        for (int i = 0; i < n; i++)
        {
            var sc = _slices[i];
            int bytes = sc.ByteCount;
            if (i > 0 || f.Version > 2)
            {
                if (pos != sc.C.Start) buf.AsSpan(sc.C.Start, bytes).CopyTo(buf.AsSpan(pos));
                buf[pos + bytes] = (byte)(bytes >> 16);
                buf[pos + bytes + 1] = (byte)(bytes >> 8);
                buf[pos + bytes + 2] = (byte)bytes;
                bytes += 3;
            }
            if (f.Ec != 0)
            {
                buf[pos + bytes++] = 0;
                WriteCrc(buf, pos, bytes);
                bytes += 4;
            }
            pos += bytes;
        }
        _frame = null!;
        _pictureNumber++;
        var pkt = NewPacket();
        buf.AsSpan(0, pos).CopyTo(pkt.Alloc(pos));
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Flags) = (frame.Pts, frame.Pts, frame.Duration, f.KeyFrame ? PacketFlags.Key : 0);
        Output(pkt);
    }

    private void WriteHeader(ref RacEncoder c, Span<byte> buf)
    {
        var f = _f;
        var t = RacTables.Default;
        Span<byte> state = stackalloc byte[Ffv1Context.ContextSize];
        state.Fill(128);
        if (f.Version < 2)
        {
            c.PutSymbol(state, f.Version, false, buf, t);
            c.PutSymbol(state, f.Ac, false, buf, t);
            if (f.Ac == Ffv1Context.AcRangeCustomTab)
                for (int i = 1; i < 256; i++) c.PutSymbol(state, f.StateTransition[i] - t.One(i), true, buf, t);
            c.PutSymbol(state, f.Colorspace, false, buf, t);
            if (f.Version > 0) c.PutSymbol(state, f.BitsPerRawSample, false, buf, t);
            c.Put(ref state[0], f.ChromaPlanes, buf, in t.T);
            c.PutSymbol(state, f.ChromaHShift, false, buf, t);
            c.PutSymbol(state, f.ChromaVShift, false, buf, t);
            c.Put(ref state[0], f.Transparency, buf, in t.T);
            WriteQuantTables(ref c, buf, f.Quant[_contextModel]);
        }
        else if (f.Version < 3)
        {
            c.PutSymbol(state, f.SliceCount, false, buf, t);
            foreach (var s in _slices)
            {
                c.PutSymbol(state, (s.X + 1) * f.NumHSlices / f.Width, false, buf, t);
                c.PutSymbol(state, (s.Y + 1) * f.NumVSlices / f.Height, false, buf, t);
                c.PutSymbol(state, (s.Width + 1) * f.NumHSlices / f.Width - 1, false, buf, t);
                c.PutSymbol(state, (s.Height + 1) * f.NumVSlices / f.Height - 1, false, buf, t);
                for (int j = 0; j < f.PlaneCount; j++) c.PutSymbol(state, _contextModel, false, buf, t);
            }
        }
    }

    private void WriteSliceHeader(Slice sc, Span<byte> buf)
    {
        var f = _f;
        var t = f.Tables;
        ref var c = ref sc.C;
        Span<byte> state = stackalloc byte[Ffv1Context.ContextSize];
        state.Fill(128);
        c.PutSymbol(state, sc.Sx, false, buf, t);
        c.PutSymbol(state, sc.Sy, false, buf, t);
        c.PutSymbol(state, 0, false, buf, t);
        c.PutSymbol(state, 0, false, buf, t);
        for (int j = 0; j < f.PlaneCount; j++) c.PutSymbol(state, _contextModel, false, buf, t);
        int structure = (_frame.Flags & FrameFlags.Interlaced) == 0 ? 3 : (_frame.Flags & FrameFlags.TopFieldFirst) != 0 ? 1 : 2;
        c.PutSymbol(state, structure, false, buf, t);
        c.PutSymbol(state, _frame.SampleAspectRatio.Num, false, buf, t);
        c.PutSymbol(state, _frame.SampleAspectRatio.Den, false, buf, t);
        if (f.Version <= 3) return;
        c.Put(ref state[0], sc.CodingMode == 1, buf, in t.T);
        if (sc.CodingMode == 1) f.ClearSliceState(sc);
        c.PutSymbol(state, sc.CodingMode, false, buf, t);
        if (sc.CodingMode != 1 && f.Colorspace != 0)
        {
            c.PutSymbol(state, sc.RctBy, false, buf, t);
            c.PutSymbol(state, sc.RctRy, false, buf, t);
        }
        c.PutSymbol(state, sc.Remap, false, buf, t);
    }

    private void EncodeSlice(Slice sc)
    {
        var f = _f;
        Span<byte> buf = _buf;
        var saved = sc.C;
        bool ac = f.Ac != Ffv1Context.AcGolombRice;
        (sc.CodingMode, sc.RctBy, sc.RctRy) = (0, 1, 1);
        if (f.Version > 3 && f.Colorspace != 0) ChooseRct(sc);
        for (; ; )
        {
            if (f.KeyFrame) f.ClearSliceState(sc);
            if (f.Version > 2) WriteSliceHeader(sc, buf);
            if (sc.Remap != 0) EncodeRemap(sc, buf);
            BitWriter bw = default;
            if (!ac)
            {
                sc.ByteCount = f.Version > 2 || (sc.X | sc.Y) == 0 ? sc.C.Terminate(f.Version > 2, buf, f.Tables) : 0;
                bw = new(buf[(sc.C.Start + sc.ByteCount)..sc.C.End]);
            }
            bool ok = f.Colorspace == 0 ? EncodePlanes(sc, ref bw, buf, ac) : EncodeRgb(sc, ref bw, buf, ac);
            if (ac) sc.ByteCount = sc.C.Terminate(true, buf, f.Tables);
            else
            {
                bw.Flush();
                sc.ByteCount += bw.BytesWritten;
            }
            if (ok) return;
            if (f.Version < 4 || sc.CodingMode != 0) throw SharpFFException.InvalidData("Buffer too small");
            ac = true;      // code the slice as PCM
            sc.CodingMode = 1;
            sc.C = saved;
        }
    }

    // ------------------------------------------------------------------ planes

    private const int Pad = 3;

    private bool EncodePlanes(Slice sc, ref BitWriter bw, Span<byte> buf, bool ac)
    {
        var f = _f;
        if (!f.ChromaPlanes && f.Transparency)      // ya8, yaf16
            return EncodePlane(sc, ref bw, buf, 0, 0, 0, 0, ac) & EncodePlane(sc, ref bw, buf, 0, 1, 1, 1, ac);
        bool ok = EncodePlane(sc, ref bw, buf, 0, 0, 0, 0, ac);
        if (f.ChromaPlanes) ok &= EncodePlane(sc, ref bw, buf, 1, 0, 1, 1, ac) & EncodePlane(sc, ref bw, buf, 2, 0, 1, 2, ac);
        if (f.Transparency) ok &= EncodePlane(sc, ref bw, buf, 3, 0, 2, 3, ac);
        return ok;
    }

    private void SliceRect(Slice sc, int plane, out int x, out int y, out int w, out int h)
    {
        (x, y, w, h) = (sc.X, sc.Y, sc.Width, sc.Height);
        if (plane is not (1 or 2)) return;
        int hs = _f.ChromaHShift, vs = _f.ChromaVShift;
        (x, y, w, h) = (x >> hs, y >> vs, MathUtil.CeilRShift(w, hs), MathUtil.CeilRShift(h, vs));
    }

    /// <summary>Loads one component row of a YUV/gray slice. comp selects the interleaved alpha of ya formats.</summary>
    private void LoadRow(int plane, int comp, int x, int y, int w, Span<int> dst)
    {
        var f = _f;
        int step = _desc.Comp[0].Step, size = f.BitsPerRawSample <= 8 ? 1 : 2;
        var src = _frame.Row(plane, y, (x + w) * step)[(x * step + comp * size)..];
        dst = dst[..w];
        if (size == 1) PixelIO.LoadBytes(src, dst, step);
        else PixelIO.LoadU16(src, dst, step / 2, f.PackedAtLsb ? 0 : 16 - f.BitsPerRawSample);
    }

    private bool EncodePlane(Slice sc, ref BitWriter bw, Span<byte> buf, int plane, int comp, int ctxPlane, int remapIndex, bool ac)
    {
        var f = _f;
        SliceRect(sc, plane, out int x, out int y, out int w, out int h);
        sc.RunIndex = 0;
        int bits = f.BitsPerRawSample <= 8 ? 8 : f.BitsPerRawSample, line = w + 6;
        sc.Samples.AsSpan(0, 3 * line).Clear();
        int cur = Pad, last = cur + line, last2 = last + line;
        for (int i = 0; i < h; i++)
        {
            var row = sc.Samples.AsSpan(cur, w);
            LoadRow(plane, comp, x, y + i, w, row);
            if (sc.Remap != 0) Map(sc.FltMap[remapIndex], row);
            if (bits == 16)
                foreach (ref int v in row) v = (short)v;
            if (!EncodeLine(sc, ref bw, buf, w, cur, last, last2, ctxPlane, bits, ac)) return false;
            (cur, last, last2) = (last2, cur, last);
        }
        return true;
    }

    private static void Map(int[]? map, Span<int> row)
    {
        foreach (ref int v in row) v = map![(ushort)v];
    }

    /// <summary>Loads one row of a GBR/RGB/Bayer slice into sc.Rows[0..3][1..] in the order g, b, r, a (bayer: gm, gd, b, r before the RCT).</summary>
    private void LoadRgbRow(Slice sc, int y)
    {
        int x = sc.X, w = sc.Width;
        Span<int> g = sc.Rows[0].AsSpan(1, w), b = sc.Rows[1].AsSpan(1, w), r = sc.Rows[2].AsSpan(1, w), a = sc.Rows[3].AsSpan(1, w);
        y += sc.Y;
        if (_packed)
        {
            int step = _desc.Comp[0].Step;
            var src = _frame.Row(0, y, (x + w) * step)[(x * step)..];
            if (step == 4) PixelIO.SplitBgra(src, g, b, r, a);
            else
            {
                PixelIO.LoadU16(src, r, step / 2, 0);
                PixelIO.LoadU16(src[2..], g, step / 2, 0);
                PixelIO.LoadU16(src[4..], b, step / 2, 0);
                if (_packedAlpha) PixelIO.LoadU16(src[6..], a, step / 2, 0);
            }
            return;
        }
        int gp = _swapped ? 1 : 0, bp = _swapped ? 0 : 1;
        x *= _desc.Comp[0].Step;    // the RCT of 32 bit floats is chosen from 16 bit halves, as in C
        PixelIO.LoadU16(_frame.Row(gp, y, x + w * 2)[x..], g, 1, 0);
        PixelIO.LoadU16(_frame.Row(bp, y, x + w * 2)[x..], b, 1, 0);
        PixelIO.LoadU16(_frame.Row(2, y, x + w * 2)[x..], r, 1, 0);
        if (_f.Transparency) PixelIO.LoadU16(_frame.Row(3, y, x + w * 2)[x..], a, 1, 0);
    }

    /// <summary>Loads two mosaic rows into Rows as r, gr, gb, b.</summary>
    private void LoadBayerRows(Slice sc, int y)
    {
        int x = sc.X * 2, w = sc.Width >> 1;
        var l1 = _frame.Row(0, sc.Y + y, x + w * 4)[x..];
        var l2 = _frame.Row(0, sc.Y + y + 1, x + w * 4)[x..];
        PixelIO.LoadU16(l1, sc.Rows[0].AsSpan(1, w), 2, 0);
        PixelIO.LoadU16(l1[2..], sc.Rows[1].AsSpan(1, w), 2, 0);
        PixelIO.LoadU16(l2, sc.Rows[2].AsSpan(1, w), 2, 0);
        PixelIO.LoadU16(l2[2..], sc.Rows[3].AsSpan(1, w), 2, 0);
    }

    private static ReadOnlySpan<byte> BayerContext => [0, 2, 1, 1];

    /// <summary>encode_rgb_frame, encode_float32_rgb_frame and encode_bayer_frame.</summary>
    private bool EncodeRgb(Slice sc, ref BitWriter bw, Span<byte> buf, bool ac)
    {
        var f = _f;
        int w = f.Bayer ? sc.Width >> 1 : sc.Width, h = f.Bayer ? sc.Height >> 1 : sc.Height;
        int planes = f.Bayer ? 4 : 3 + (f.Transparency ? 1 : 0), line = w + 6;
        Span<int> bits = stackalloc int[4], mask = stackalloc int[4];
        f.ComputeBitsPerPlane(sc, bits, out int offset, mask);
        sc.RunIndex = 0;
        var s = sc.Samples;
        s.AsSpan(0, 12 * line).Clear();
        int cur = Pad, last = cur + line, last2 = last + line, planeStep = 3 * line;
        bool rct = sc.CodingMode != 1, wrap = !f.Use32Bit;
        for (int y = 0; y < h; y++)
        {
            Span<int> g = s.AsSpan(cur, w), b = s.AsSpan(cur + planeStep, w), r = s.AsSpan(cur + 2 * planeStep, w), a = s.AsSpan(cur + 3 * planeStep, w);
            if (f.Bayer)
            {
                LoadBayerRows(sc, 2 * y);
                int[] sr = sc.Rows[0], sgr = sc.Rows[1], sgb = sc.Rows[2], sb = sc.Rows[3];
                if (rct) PixelIO.BayerRct(sr.AsSpan(1, w), sgr.AsSpan(1, w), sgb.AsSpan(1, w), sb.AsSpan(1, w), offset, sc.RctBy, sc.RctRy, g, b, r, a);
                else
                {
                    sgr.AsSpan(1, w).CopyTo(g);
                    sgb.AsSpan(1, w).CopyTo(b);
                    sb.AsSpan(1, w).CopyTo(r);
                    sr.AsSpan(1, w).CopyTo(a);
                }
            }
            else
            {
                var rows = sc.Rows;
                if (f.BitsPerRawSample == 32)
                    for (int p = 0; p < planes; p++) sc.Bitmap[p].AsSpan(y * w, w).CopyTo(rows[p].AsSpan(1));
                else
                {
                    LoadRgbRow(sc, y);
                    if (sc.Remap != 0)
                        for (int p = 0; p < planes; p++) Map(sc.FltMap[p], rows[p].AsSpan(1, w));
                }
                int by = rct ? sc.RctBy : 0, ry = rct ? sc.RctRy : 0;
                PixelIO.ForwardRct(rows[0].AsSpan(1, w), rows[1].AsSpan(1, w), rows[2].AsSpan(1, w), rct, rct ? offset : 0, by, ry, wrap, g, b, r);
                if (planes == 4)
                {
                    rows[3].AsSpan(1, w).CopyTo(a);
                    if (wrap)
                        foreach (ref int v in a) v = (short)v;
                }
            }
            for (int p = 0; p < planes; p++)
            {
                int o = p * planeStep;
                if (!EncodeLine(sc, ref bw, buf, w, cur + o, last + o, last2 + o, f.Bayer ? BayerContext[p] : (p + 1) / 2, bits[p], ac)) return false;
            }
            (cur, last, last2) = (last2, cur, last);
        }
        return true;
    }

    // ------------------------------------------------------------------ lines

    private bool EncodeLine(Slice sc, ref BitWriter bw, Span<byte> buf, int w, int cur, int last, int last2, int plane, int bits, bool ac)
    {
        var f = _f;
        var s = sc.Samples;
        s[cur - 1] = s[last];
        s[last + w] = s[last + w - 1];
        if (bits == 0) return true;
        ref readonly var t = ref f.Tables.T;
        if (sc.CodingMode == 1)
        {
            if (sc.C.End - sc.C.Pos < (w * bits + 7L) >> 3) return false;
            var c = sc.C;
            foreach (int v in s.AsSpan(cur, w))
                for (int i = bits - 1; i >= 0; i--)
                {
                    byte state = 128;
                    c.Put(ref state, ((v >> i) & 1) != 0, buf, in t);
                }
            sc.C = c;
            return true;
        }
        var p = sc.Planes[plane];
        var q = f.Quant[p.QuantTableIndex];
        var line = s.AsSpan(cur - 1, w + 1);
        var prev = s.AsSpan(last - 1, w + 2);
        var prev2 = s.AsSpan(last2, w);
        if (ac)
        {
            if (sc.C.End - sc.C.Pos < w * 35) return false;
            if (q.FiveInputs) LineRange<True>(ref sc.C, buf, in t, in q.Q, p.State, Predict(line, prev, prev2, sc.Line, true), bits);
            else LineRange<False>(ref sc.C, buf, in t, in q.Q, p.State, Predict(line, prev, prev2, sc.Line, false), bits);
            return true;
        }
        if (sc.C.End - sc.C.Start - sc.ByteCount - (bw.Position >> 3) < w * 4) return false;
        if (q.FiveInputs) LineRice<True>(sc, ref bw, in q.Q, p.Vlc!, Predict(line, prev, prev2, sc.Line, true), bits);
        else LineRice<False>(sc, ref bw, in q.Q, p.Vlc!, Predict(line, prev, prev2, sc.Line, false), bits);
        return true;
    }

    /// <summary>What the samples of a line are coded from.</summary>
    private sealed class Residuals(int width)
    {
        /// <summary>Difference to the prediction.</summary>
        public readonly int[] Difference = new int[width];
        /// <summary>Indices into the quantization tables: the low bytes of L - LT, LT - T, T - RT and LL - L.</summary>
        public readonly uint[] Index = new uint[width];
        /// <summary>TT - T, for contexts of five inputs.</summary>
        public readonly int[] Top = new int[width];
        public int Width;
    }

    /// <summary>
    /// Predicts a whole line at once: the encoder knows all samples beforehand. line starts one sample to the left of the line, prev one to
    /// the left of the line above.
    /// </summary>
    private static Residuals Predict(ReadOnlySpan<int> line, ReadOnlySpan<int> prev, ReadOnlySpan<int> prev2, Residuals to, bool five)
    {
        int w = to.Width = line.Length - 1, x = 0;
        Span<int> diff = to.Difference.AsSpan(0, w), topDiff = to.Top.AsSpan(0, w);
        Span<uint> index = to.Index.AsSpan(0, w);
        prev = prev[..(w + 2)];
        prev2 = prev2[..w];
        var low = Vector256.Create(255);
        for (; x + 8 <= w; x += 8)
        {
            Vector256<int> l = Vector256.Create(line.Slice(x, 8)), v = Vector256.Create(line.Slice(x + 1, 8));
            Vector256<int> lt = Vector256.Create(prev.Slice(x, 8)), t = Vector256.Create(prev.Slice(x + 1, 8)), rt = Vector256.Create(prev.Slice(x + 2, 8));
            var median = Vector256.Max(Vector256.Min(l, t), Vector256.Min(Vector256.Max(l, t), l + t - lt));
            (v - median).CopyTo(diff.Slice(x, 8));
            (l - lt & low | (lt - t & low) << 8 | (t - rt & low) << 16).AsUInt32().CopyTo(index.Slice(x, 8));
        }
        for (; x < w; x++)
        {
            int l = line[x], lt = prev[x], t = prev[x + 1], rt = prev[x + 2];
            diff[x] = line[x + 1] - Ffv1Context.Median(l, t, lt);
            index[x] = (uint)(l - lt & 255 | (lt - t & 255) << 8 | (t - rt & 255) << 16);
        }
        if (!five) return to;
        for (x = 0; x < w; x++)
        {
            int ll = x > 0 ? line[x - 1] : 0;
            index[x] |= (uint)(ll - line[x]) << 24;
            topDiff[x] = prev2[x] - prev[x + 1];
        }
        return to;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Context<TFive>(ref readonly QuantTables q, uint index, int top) where TFive : struct, IFlag
    {
        int c = q[(int)(index & 255)] + q[(int)(index >> 8 & 255) + 256] + q[(int)(index >> 16 & 255) + 512];
        if (TFive.Value) c += q[(int)(index >> 24) + 768] + q[(top & 255) + 1024];
        return c;
    }

    private static void LineRange<TFive>(ref RacEncoder rc, Span<byte> buf, ref readonly RacTransitions t, ref readonly QuantTables q,
        byte[]? states, Residuals line, int bits) where TFive : struct, IFlag
    {
        var c = rc;
        var st = states.AsSpan();
        int shift = 32 - bits;
        ReadOnlySpan<uint> index = line.Index.AsSpan(0, line.Width);
        ReadOnlySpan<int> difference = line.Difference.AsSpan(0, index.Length), top = line.Top.AsSpan(0, index.Length);
        for (int x = 0; x < index.Length; x++)
        {
            int ctx = Context<TFive>(in q, index[x], TFive.Value ? top[x] : 0), sign = ctx >> 31;
            c.PutSymbolInline(st.Slice(((ctx ^ sign) - sign) * 32, 32), (difference[x] ^ sign) - sign << shift >> shift, true, buf, in t);
        }
        rc = c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutVlcSymbol(ref BitWriter bw, ref VlcState s, int v, int bits)
    {
        int shift = 32 - bits;
        v = (v - s.Bias) << shift >> shift;
        int k = s.GolombK();
        int code = v ^ ((2 * s.Drift + s.Count) >> 31);
        uint u = (uint)(code << 1 ^ code >> 31);
        int e = (int)(u >> k);
        if (e < 12) bw.Write(e + k + 1, (1u << k) + (u & ((1u << k) - 1)));
        else bw.Write(12 + bits, u - 11);
        s.Update(v);
    }

    private static void LineRice<TFive>(Slice sc, ref BitWriter bwRef, ref readonly QuantTables q, VlcState[] vlc, Residuals line, int bits) where TFive : struct, IFlag
    {
        var bw = bwRef;
        var log2Run = Ffv1Context.Log2Run;
        int shift = 32 - bits, runIndex = sc.RunIndex, runCount = 0;
        bool run = false;
        ReadOnlySpan<uint> index = line.Index.AsSpan(0, line.Width);
        ReadOnlySpan<int> difference = line.Difference.AsSpan(0, index.Length), top = line.Top.AsSpan(0, index.Length);
        for (int x = 0; x < index.Length; x++)
        {
            int ctx = Context<TFive>(in q, index[x], TFive.Value ? top[x] : 0), sign = ctx >> 31;
            ctx = (ctx ^ sign) - sign;
            int diff = (difference[x] ^ sign) - sign << shift >> shift;
            run |= ctx == 0;
            if (run)
            {
                if (diff == 0)
                {
                    runCount++;
                    continue;
                }
                while (runCount >= 1 << log2Run[runIndex])
                {
                    runCount -= 1 << log2Run[runIndex++];
                    bw.Write(1, 1);
                }
                bw.Write(1 + log2Run[runIndex], (uint)runCount);
                if (runIndex != 0) runIndex--;
                runCount = 0;
                run = false;
                if (diff > 0) diff--;
            }
            PutVlcSymbol(ref bw, ref vlc[ctx], diff, bits);
        }
        if (run)
        {
            while (runCount >= 1 << log2Run[runIndex])
            {
                runCount -= 1 << log2Run[runIndex++];
                bw.Write(1, 1);
            }
            if (runCount != 0) bw.Write(1, 1);
        }
        sc.RunIndex = runIndex;
        bwRef = bw;
    }

    // ------------------------------------------------------------------ colour transform selection

    private static ReadOnlySpan<byte> RctRy => [0, 1, 2, 0, 2, 4, 0, 0, 3, 3, 1, 1, 2, 0, 1];
    private static ReadOnlySpan<byte> RctBy => [0, 1, 2, 2, 0, 0, 4, 3, 0, 1, 3, 2, 1, 1, 0];

    /// <summary>choose_rct_params and choose_rct_params_bayer: horizontal deltas are stored as int16 for the next row, as in C.</summary>
    private void ChooseRct(Slice sc)
    {
        int w = _f.Bayer ? sc.Width >> 1 : sc.Width, h = _f.Bayer ? sc.Height >> 1 : sc.Height;
        var f = _f;
        var stat = sc.Stat;
        Array.Clear(stat);
        Span<int> pg = sc.Samples.AsSpan(0, w), pb = sc.Samples.AsSpan(w, w), pr = sc.Samples.AsSpan(2 * w, w);
        for (int y = 0; y < h; y++)
        {
            Span<int> g = sc.Rows[0].AsSpan(0, w + 1), b = sc.Rows[1].AsSpan(0, w + 1), r = sc.Rows[2].AsSpan(0, w + 1);
            if (f.Bayer)
            {
                LoadBayerRows(sc, 2 * y);
                r = sc.Rows[0].AsSpan(0, w + 1);
                g = sc.Rows[2].AsSpan(0, w + 1);
                b = sc.Rows[3].AsSpan(0, w + 1);
                var gr = sc.Rows[1].AsSpan(0, w + 1);
                for (int x = 1; x < g.Length; x++) g[x] += (gr[x] - g[x]) >> 1;
            }
            else LoadRgbRow(sc, y);
            RctStatRow(g, b, r, pg, pb, pr, y != 0, stat);
        }
        int best = 0;
        for (int i = 1; i < 15; i++)
            if (stat[i] < stat[best]) best = i;
        (sc.RctBy, sc.RctRy) = (RctBy[best], RctRy[best]);
    }

    [InlineArray(15)] private struct Sums { private Vector256<int> _e0; }

    private static void RctStatRow(ReadOnlySpan<int> g, ReadOnlySpan<int> b, ReadOnlySpan<int> r, Span<int> pg, Span<int> pb, Span<int> pr, bool count, long[] stat)
    {
        int n = pg.Length, x = 0;
        b = b[..g.Length]; r = r[..g.Length]; pb = pb[..n]; pr = pr[..n];
        // column 0 only stores its deltas
        int first = -1;
        if (count) (first, pg[0], pb[0], pr[0]) = (0, (short)g[1], (short)b[1], (short)r[1]);
        x = first + 1;
        for (; x + 8 <= n;)
        {
            var sums = new Sums();
            int stop = Math.Min(n - 7, x + 8 * 1024);
            for (; x < stop; x += 8)
            {
                var ag = Vector256.Create(g.Slice(x + 1, 8)) - Vector256.Create(g.Slice(x, 8));
                var ab = Vector256.Create(b.Slice(x + 1, 8)) - Vector256.Create(b.Slice(x, 8));
                var ar = Vector256.Create(r.Slice(x + 1, 8)) - Vector256.Create(r.Slice(x, 8));
                if (count)
                {
                    var bg = ag - Vector256.Create(pg.Slice(x, 8));
                    var bb = ab - Vector256.Create(pb.Slice(x, 8)) - bg;
                    var br = ar - Vector256.Create(pr.Slice(x, 8)) - bg;
                    Vector256<int> b2 = bb + bb, b3 = b2 + bb, r2 = br + br, r3 = r2 + br;
                    // same order as RctRy/RctBy
                    Add(ref sums[0], bg);
                    Add(ref sums[1], bg + ((br + bb) >> 2));
                    Add(ref sums[2], bg + ((r2 + b2) >> 2));
                    Add(ref sums[3], bg + (b2 >> 2));
                    Add(ref sums[4], bg + (r2 >> 2));
                    Add(ref sums[5], bg + br);
                    Add(ref sums[6], bg + bb);
                    Add(ref sums[7], bg + (b3 >> 2));
                    Add(ref sums[8], bg + (r3 >> 2));
                    Add(ref sums[9], bg + ((r3 + bb) >> 2));
                    Add(ref sums[10], bg + ((br + b3) >> 2));
                    Add(ref sums[11], bg + ((br + b2) >> 2));
                    Add(ref sums[12], bg + ((r2 + bb) >> 2));
                    Add(ref sums[13], bg + (bb >> 2));
                    Add(ref sums[14], bg + (br >> 2));
                }
                (ag << 16 >> 16).CopyTo(pg[x..]);
                (ab << 16 >> 16).CopyTo(pb[x..]);
                (ar << 16 >> 16).CopyTo(pr[x..]);
            }
            for (int i = 0; count && i < 15; i++)
                stat[i] += Vector256.Sum(Vector256.WidenLower(sums[i]) + Vector256.WidenUpper(sums[i]));
        }
        for (; x < n; x++)
        {
            int ag = g[x + 1] - g[x], ab = b[x + 1] - b[x], ar = r[x + 1] - r[x];
            if (count)
            {
                int bg = ag - pg[x], bb = ab - pb[x] - bg, br = ar - pr[x] - bg;
                for (int i = 0; i < 15; i++) stat[i] += Math.Abs(bg + ((br * RctRy[i] + bb * RctBy[i]) >> 2));
            }
            (pg[x], pb[x], pr[x]) = ((short)ag, (short)ab, (short)ar);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Add(ref Vector256<int> sum, Vector256<int> v) => sum += Vector256.Abs(v);
    }

    // ------------------------------------------------------------------ remapping

    private void EncodeRemap(Slice sc, Span<byte> buf)
    {
        var f = _f;
        int planes = 1 + (f.ChromaPlanes ? 2 : 0) + (f.Transparency ? 1 : 0), w = sc.Width, h = sc.Height;
        if (f.BitsPerRawSample == 32)
        {
            LoadFloat32(sc, planes);
            for (int p = 0; p < planes; p++) sc.RemapCount[p] = sc.Remapper!.Encode(ref sc.C, buf, f.Tables, sc.Units[p], sc.Bitmap[p]);
            return;
        }
        for (int p = 0; p < planes; p++) Array.Clear(sc.FltMap[p]!);
        if (f.Colorspace == 0)
        {
            bool ya = !f.ChromaPlanes && f.Transparency;
            for (int p = 0; p < planes; p++)
            {
                int plane = ya ? 0 : f.ChromaPlanes || p == 0 ? p : 3;
                SliceRect(sc, plane, out int px, out int py, out int pw, out int ph);
                var row = sc.Rows[0].AsSpan(1, pw);
                for (int y = 0; y < ph; y++)
                {
                    LoadRow(plane, ya ? p : 0, px, py + y, pw, row);
                    Mark(sc.FltMap[p]!, row);
                }
            }
        }
        else
            for (int y = 0; y < h; y++)
            {
                LoadRgbRow(sc, y);
                for (int p = 0; p < planes; p++) Mark(sc.FltMap[p]!, sc.Rows[p].AsSpan(1, w));
            }
        HistogramRemap(sc, buf, planes);

        static void Mark(int[] map, ReadOnlySpan<int> row)
        {
            foreach (int v in row) map[(ushort)v] = 1;
        }
    }

    /// <summary>encode_histogram_remap.</summary>
    private void HistogramRemap(Slice sc, Span<byte> buf, int planes)
    {
        ref readonly var t = ref _f.Tables.T;
        int len = 1 << _f.BitsPerRawSample, flip = sc.Remap == 2 ? 0x7FFF : 0;
        var c = sc.C;
        Span<byte> state = stackalloc byte[64];
        for (int p = 0; p < planes; p++)
        {
            var map = sc.FltMap[p]!;
            int j = 0, lu = 0, run = 0;
            state.Fill(128);
            c.PutSymbolInline(state, 0, false, buf, in t);
            state.Fill(128);
            for (int i = 0; i < len; i++)
            {
                int ri = i ^ ((i & 0x8000) != 0 ? 0 : flip), u = map[ri];
                map[ri] = j;
                j += u;
                if (lu == u) run++;
                else
                {
                    c.PutSymbolInline(state.Slice(lu * 32, 32), run, false, buf, in t);
                    if (run == 0) lu = u;
                    run = 0;
                }
            }
            if (run != 0) c.PutSymbolInline(state.Slice(lu * 32, 32), run, false, buf, in t);
            sc.RemapCount[p] = j;
        }
        sc.C = c;
    }

    private void LoadFloat32(Slice sc, int planes)
    {
        int w = sc.Width;
        for (int p = 0; p < planes; p++)
        {
            var units = sc.Units[p];
            uint flip = sc.Remap == 2 && p < 3 ? 0x7FFFFFFFu : 0;
            for (int y = 0, i = 0; y < sc.Height; y++)
            {
                var row = _frame.Row(p, sc.Y + y, (sc.X + w) * 4)[(sc.X * 4)..];
                for (int x = 0; x < w; x++, i++)
                {
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 4)..]);
                    if ((v & 0x80000000) == 0) v ^= flip;
                    units[i] = (ulong)v << 32 | (uint)i;
                }
            }
            Array.Sort(units);
        }
    }

    private static ReadOnlySpan<byte> Ver2State =>
    [
        0, 10, 10, 10, 10, 16, 16, 16, 28, 16, 16, 29, 42, 49, 20, 49, 59, 25, 26, 26, 27, 31, 33, 33,
        33, 34, 34, 37, 67, 38, 39, 39, 40, 40, 41, 79, 43, 44, 45, 45, 48, 48, 64, 50, 51, 52, 88, 52,
        53, 74, 55, 57, 58, 58, 74, 60, 101, 61, 62, 84, 66, 66, 68, 69, 87, 82, 71, 97, 73, 73, 82, 75,
        111, 77, 94, 78, 87, 81, 83, 97, 85, 83, 94, 86, 99, 89, 90, 99, 111, 92, 93, 134, 95, 98, 105, 98,
        105, 110, 102, 108, 102, 118, 103, 106, 106, 113, 109, 112, 114, 112, 116, 125, 115, 116, 117, 117, 126, 119, 125, 121,
        121, 123, 145, 124, 126, 131, 127, 129, 165, 130, 132, 138, 133, 135, 145, 136, 137, 139, 146, 141, 143, 142, 144, 148,
        147, 155, 151, 149, 151, 150, 152, 157, 153, 154, 156, 168, 158, 162, 161, 160, 172, 163, 169, 164, 166, 184, 167, 170,
        177, 174, 171, 173, 182, 176, 180, 178, 175, 189, 179, 181, 186, 183, 192, 185, 200, 187, 191, 188, 190, 197, 193, 196,
        197, 194, 195, 196, 198, 202, 199, 201, 210, 203, 207, 204, 205, 206, 208, 214, 209, 211, 221, 212, 213, 215, 224, 216,
        217, 218, 219, 220, 222, 228, 223, 225, 226, 224, 227, 229, 240, 230, 231, 232, 233, 234, 235, 236, 238, 239, 237, 242,
        241, 243, 242, 244, 245, 246, 247, 248, 249, 250, 251, 252, 252, 253, 254, 255,
    ];
}
