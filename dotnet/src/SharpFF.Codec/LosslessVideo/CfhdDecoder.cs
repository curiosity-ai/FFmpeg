// Port of libavcodec/cfhd.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>GoPro CineForm HD decoder: 2D and 3D (two frame) wavelets, 4:2:2, RGB(A) and Bayer.</summary>
public sealed class CfhdDecoder : Decoder
{
    private const int Levels = 3, Levels3D = 6, SubBands = 10, SubBands3D = 17, NoTransform = int.MinValue;

    private const int SampleType = 1, SampleIndexTable = 2, BitstreamMarker = 4, TransformType = 10, ChannelCount = 12, SubbandCount = 14, FrameType = 19,
        ImageWidth = 20, ImageHeight = 21, FrameIndex = 23, LowpassWidth = 27, LowpassHeight = 28, HighpassWidth = 41, HighpassHeight = 42,
        SubbandNumber = 48, BandWidth = 49, BandHeight = 50, SubbandBand = 51, BandEncoding = 52, Quantization = 53, BandHeader = 55, ChannelNumber = 62,
        SampleFlags = 68, Precision = 70, InputFormat = 71, BandCodingFlags = 72, PeakLevel = 74, PeakOffsetLow = 75, PeakOffsetHigh = 76,
        BandSecondPass = 82, EncodedFormat = 84, DisplayHeight = 85, CoefficientSegment = 0x0f0f;

    private struct Band
    {
        public int Stride, AWidth, Width, AHeight, Height;
        public bool ReadOk;
    }

    private sealed class Plane
    {
        public int Width, Height;
        public short[] Buf = [], Tmp = [];
        /// <summary>Offsets of the subbands in Buf and of the intermediate images in Tmp; the regions overlap on purpose, as in C.</summary>
        public readonly int[] Sub = new int[SubBands3D], Lh = new int[10];
        public readonly Band[,] Bands = new Band[Levels3D, 4];
    }

    /// <summary>Run/level codebook: level &lt;&lt; 16 | run &lt;&lt; 5 | length by the next 12 bits, longer codes by search.</summary>
    private sealed class Codebook
    {
        public readonly int[] Table = new int[4096];
        private readonly uint[] _start;
        private readonly int[] _entry;

        public Codebook(ReadOnlySpan<ushort> src)
        {
            var start = new List<uint>();
            var entry = new List<int>();
            uint code = 0;
            for (int i = 0; i < src.Length; i += 3)
            {
                int run = src[i], level = src[i + 1], len = src[i + 2];
                bool sign = level != 0 && run != 0;
                if (sign) len++;
                for (int s = 0; s < (sign ? 2 : 1); s++)
                {
                    int e = (s == 0 ? level : -level) << 16 | run << 5 | len;
                    if (len <= 12) Table.AsSpan((int)(code >> 20), 1 << 12 - len).Fill(e);
                    else
                    {
                        start.Add(code);
                        entry.Add(e);
                    }
                    code += 1U << 32 - len;
                }
            }
            (_start, _entry) = ([.. start], [.. entry]);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Long(uint w)
        {
            int i = Array.BinarySearch(_start, w);
            return _entry[i >= 0 ? i : ~i - 1];
        }
    }

    private static readonly Codebook s_book9 = new(CfhdTables.Codebook9), s_book18 = new(CfhdTables.Codebook18);
    private static readonly int[][] s_lut = BuildLut();

    private readonly Plane[] _plane = [new(), new(), new(), new()];
    private short[] _row = [], _clipped = [];
    private int _planes, _frameType, _frameIndex, _sampleType, _transform, _codedWidth, _codedHeight, _croppedHeight, _bpc, _bandEncoding,
        _channel, _quant, _codebook, _subband, _level, _subbandActual;
    private bool _progressive, _difference;
    private PixelFormat _codedFormat, _allocFormat;
    private int _allocWidth, _allocHeight, _allocTransform = NoTransform, _setWidth, _setHeight;
    /// <summary>Clipping limit; like the DSP functions of C it is chosen with the buffers and outlives the precision of the frame.</summary>
    private int _max = 1023;
    private int _peakLevel, _peakOffset, _peakPos;

    private static int[][] BuildLut()
    {
        int[] a = new int[256], b = new int[256];
        for (int i = 0; i < 64; i++)
        {
            int v = i;
            if (v >= 40)
            {
                if (v >= 54) v = (v - 54 << 2) + 54;
                v = (v - 40 << 2) + 40;
            }
            a[i] = v;
        }
        for (int i = 0; i < 256; i++) b[i] = i + (int)(768L * i * i * i / (256 * 256 * 256));
        return [a, b];
    }

    public CfhdDecoder(CodecParameters par, CodecOptions o) : base(par, o) => (_setWidth, _setHeight) = (Par.Width, Par.Height);

    private static SharpFFException Bad(string s) => SharpFFException.InvalidData("cfhd: " + s);

    private void ResetPlane() => _subband = _level = _subbandActual = 0;

    private void ResetFrame()
    {
        _codedWidth = _codedHeight = _croppedHeight = _channel = _codebook = _frameType = _sampleType = 0;
        _codedFormat = PixelFormat.Yuv422p10le;
        _bpc = 10;
        _quant = 1;
        _difference = false;
        if (_transform != 2) _transform = -1;
        _planes = 3;
        ResetPlane();
        _peakLevel = _peakOffset = _peakPos = 0;
    }

    private static int CountPlanes(PixelFormat f) => f is PixelFormat.Bayer_rggb16le or PixelFormat.Gbrap12le ? 4 : 3;

    private void FreeBuffers()
    {
        foreach (var p in _plane)
        {
            p.Buf = p.Tmp = [];
            for (int j = 0; j < Levels3D; j++)
                for (int k = 0; k < 4; k++) (p.Bands[j, k].AWidth, p.Bands[j, k].AHeight, p.Bands[j, k].ReadOk) = (0, 0, false);
        }
        _allocWidth = _allocHeight = 0;
        _allocTransform = NoTransform;
    }

    public override (int Width, int Height) CodedSize => (_setWidth, _setHeight);

    private void SetDimensions(int w, int h)
    {
        if (w <= 0 || h <= 0 || (w + 128L) * (h + 128L) > int.MaxValue / 8) throw Bad("invalid picture size");
        (Par.Width, Par.Height, _setWidth, _setHeight) = (w, h, w, h);
    }

    private void AllocBuffers()
    {
        SetDimensions(_codedWidth, _codedHeight);
        Par.PixelFormat = _codedFormat;
        bool bayer = _codedFormat == PixelFormat.Bayer_rggb16le;
        int shift = bayer || _codedFormat == PixelFormat.Yuv422p10le ? 1 : 0, planes = CountPlanes(_codedFormat);
        for (int i = 0; i < planes; i++)
        {
            var p = _plane[i];
            int width = i > 0 || bayer ? _codedWidth >> shift : _codedWidth, height = bayer ? _codedHeight >> 1 : _codedHeight;
            int w8 = MathUtil.Align(width / 8, 8) + 64, h8 = MathUtil.Align(height, 8) / 8, w4 = w8 * 2, h4 = h8 * 2, w2 = w4 * 2, h2 = h4 * 2;
            if (w8 * 8L * (height + 128L) > int.MaxValue / 8) throw Bad("invalid picture size");
            (p.Width, p.Height) = (width, height);
            bool two = _transform == 0;
            int size = 8 * h8 * w8 * 8 * (two ? 1 : 2);
            (p.Buf, p.Tmp) = (new short[size], new short[size]);
            int a = w8 * h8, b = w4 * h4, c = w2 * h2, frame2 = 4 * c;
            ReadOnlySpan<int> sub = two
                ? [0, 2 * a, a, 3 * a, 2 * b, b, 3 * b, 2 * c, c, 3 * c, 0, 0, 0, 0, 0, 0, 0]
                : [0, 2 * a, a, 3 * a, 2 * b, b, 3 * b, frame2, frame2 + 2 * b, frame2 + b, frame2 + 3 * b, frame2 + 2 * c, frame2 + c, frame2 + 3 * c, 2 * c, c, 3 * c];
            sub.CopyTo(p.Sub);
            for (int j = 0; j < (two ? Levels : Levels3D); j++)
            {
                int t = two ? j : j < 1 ? 0 : j < 3 ? 1 : 2;
                for (int k = 0; k < 4; k++) (p.Bands[j, k].AWidth, p.Bands[j, k].AHeight) = (w8 << t, h8 << t);
            }
            ReadOnlySpan<int> lh = [0, 2 * a, 0, 0, 2 * b, 0, 0, 2 * c, frame2, frame2 + 2 * c];
            lh.CopyTo(p.Lh);
        }
        _max = (1 << _bpc) - 1;
        (_allocTransform, _allocHeight, _allocWidth, _allocFormat) = (_transform, _codedHeight, _codedWidth, _codedFormat);
    }

    protected override void Decode(Packet pkt)
    {
        Frame? f = null;
        try
        {
            ParseTags(pkt, ref f);
            var fmt = Par.PixelFormat;
            _planes = CountPlanes(fmt);
            if (fmt == PixelFormat.Bayer_rggb16le) _progressive = true;
            if (_allocWidth == 0 || _allocHeight == 0 || _allocTransform == NoTransform) throw Bad("Invalid dimensions");
            if (f is null) throw Bad("No end of header tag found");
            for (int p = 0; p < _planes; p++)
                for (int level = 0; level < (_transform == 0 ? Levels : Levels3D); level++)
                {
                    if (_transform == 2 && level is 2 or 5) continue;
                    for (int o = level == 0 ? 0 : 1; o < 4; o++)
                        if (!_plane[p].Bands[level, o].ReadOk) throw Bad("subband missing");
                }
            for (int p = 0; p < _planes; p++)
            {
                if (_transform == 0 && _sampleType != 1) Reconstruct2D(f, p);
                else if (_transform == 2 && (_frameIndex == 1 || _sampleType != 1)) Reconstruct3D(f, p);
            }
            if (_transform == 2 && _sampleType == 1)
                for (int p = 0; p < _planes; p++)
                {
                    var b = _plane[p].Bands[4, 1];
                    if (b.Height > b.AHeight || b.Width > b.AWidth || b.Width < 3 || b.Height < 3 || b.Width * 2 > _plane[p].Width) throw Bad("Invalid plane dimensions");
                    Write(f, p, 8, 9, b);
                }
            if (fmt == PixelFormat.Bayer_rggb16le) ProcessBayer(f);
        }
        catch (Exception e)
        {
            if (f is not null) Recycle(f);
            // bands whose sizes contradict each other run out of their buffers
            if (e is ArgumentOutOfRangeException or IndexOutOfRangeException) throw Bad("subband sizes do not match");
            throw;
        }
        (f.PictureType, f.IsKey) = (PictureType.None, false); // C sets neither
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    // ------------------------------------------------------------------ bitstream

    private void ParseTags(Packet pkt, ref Frame? f)
    {
        var d = pkt.Data;
        int pos = 0;
        ResetFrame();
        while (d.Length - pos >= 4)
        {
            int tag = BinaryPrimitives.ReadInt16BigEndian(d[pos..]), abs = Math.Abs(tag), abs8 = Math.Abs(tag >> 8);
            int data = BinaryPrimitives.ReadUInt16BigEndian(d[(pos + 2)..]);
            pos += 4;
            ref var band = ref _plane[_channel].Bands[_level, _subband];
            if (abs8 is >= 0x60 and <= 0x6f) { }
            else if (abs is >= 0x4000 and <= 0x40ff)
            {
                if (abs == 0x4001) _peakLevel = 0;
                pos += data * 4;
            }
            else switch (tag)
            {
                case SampleFlags: _progressive = (data & 1) != 0; break;
                case FrameType: _frameType = data; break;
                case ImageWidth: _codedWidth = data; break;
                case ImageHeight: _codedHeight = data; break;
                case ChannelCount:
                    if (data > 4) throw SharpFFException.NotSupported($"Channel Count of {data} is unsupported");
                    break;
                case SubbandCount:
                    if (data is not (SubBands or SubBands3D)) throw SharpFFException.NotSupported($"Subband Count of {data} is unsupported");
                    break;
                case ChannelNumber:
                    if (data >= _planes) throw Bad("Invalid channel number");
                    _channel = data;
                    ResetPlane();
                    break;
                case SubbandNumber:
                    if (_subband != 0 && data == 1 && _transform is 0 or 2) _level++; // hack
                    if (data > 3) throw Bad("Invalid subband number");
                    _subband = data;
                    if (_transform == 0 && _level >= Levels || _level >= Levels3D) throw Bad("Invalid level");
                    break;
                case SubbandBand:
                    if (_transform == 0 && data >= SubBands || _transform == 2 && data >= SubBands3D && data != 255) throw Bad("Invalid subband number actual");
                    if (_transform is 0 or 2) _subbandActual = data;
                    break;
                case Quantization: _quant = data; break;
                case BandEncoding:
                    if (data is 0 or > 5) throw Bad("Invalid band encoding");
                    _bandEncoding = data;
                    break;
                case LowpassWidth: _plane[_channel].Bands[0, 0].Width = _plane[_channel].Bands[0, 0].Stride = data; break;
                case LowpassHeight: _plane[_channel].Bands[0, 0].Height = data; break;
                case SampleType: _sampleType = data; break;
                case TransformType:
                    if (data > 2) throw Bad("Invalid transform type");
                    if (data == 1) throw SharpFFException.NotSupported("unsupported transform type");
                    if (_transform == -1) _transform = data;
                    break;
                case FrameIndex: _frameIndex = data; break;
                case SampleIndexTable:
                    if (data > (d.Length - pos) / 4) throw Bad($"too many values ({data})");
                    pos += 4 * data;
                    break;
                case HighpassWidth or BandWidth:
                    if (data < 3) throw Bad("Invalid highpass width");
                    (band.Width, band.Stride) = (data, MathUtil.Align(data, 8));
                    break;
                case HighpassHeight or BandHeight:
                    if (data < 3) throw Bad("Invalid highpass height");
                    band.Height = data;
                    break;
                case InputFormat:
                    if (_codedFormat is PixelFormat.None or PixelFormat.Yuv422p10le)
                        SetFormat(data switch
                        {
                            >= 100 and <= 105 => PixelFormat.Bayer_rggb16le,
                            >= 122 and <= 128 => PixelFormat.Gbrp12le,
                            30 => PixelFormat.Gbrap12le,
                            _ => PixelFormat.Yuv422p10le,
                        });
                    break;
                case BandCodingFlags:
                    _codebook = data & 0xF;
                    _difference = (data >> 4 & 1) != 0;
                    break;
                case Precision:
                    if (data is not (10 or 12)) throw Bad("Invalid bits per channel");
                    Par.BitsPerRawSample = _bpc = data;
                    break;
                case EncodedFormat:
                    SetFormat(data switch
                    {
                        1 => PixelFormat.Yuv422p10le,
                        2 => PixelFormat.Bayer_rggb16le,
                        3 => PixelFormat.Gbrp12le,
                        4 => PixelFormat.Gbrap12le,
                        _ => throw SharpFFException.NotSupported($"Sample format of {data}"),
                    });
                    break;
                case -DisplayHeight: _croppedHeight = data; break;
                case -PeakOffsetLow or -PeakOffsetHigh:
                    _peakOffset = tag == -PeakOffsetLow ? _peakOffset & ~0xFFFF | data : _peakOffset & 0xFFFF | data << 16;
                    _peakPos = pos;
                    _peakLevel = 0;
                    break;
                case -PeakLevel when _peakOffset != 0:
                    _peakLevel = data;
                    if (_peakOffset < 4L - _peakPos || _peakOffset > 4L + (d.Length - _peakPos)) throw Bad("invalid peak table offset");
                    _peakPos += _peakOffset - 4;
                    break;
            }
            if (_channel >= _planes) throw Bad("Invalid channel number");
            if (f is not null && (_codedWidth != 0 || _codedHeight != 0 || _codedFormat != PixelFormat.None)) throw Bad("Header tag after end of header");

            bool coefficients = tag == BitstreamMarker && data == CoefficientSegment;
            if (coefficients && _codedFormat != PixelFormat.None)
            {
                StartFrame(ref f);
            }
            else if (tag == FrameIndex && data == 1 && _sampleType == 1 && _frameType == 2)
            {
                if (_setWidth != _allocWidth || _setHeight != _allocHeight || Par.PixelFormat != _allocFormat) throw Bad("Frame parameters do not match the allocated buffers");
                NewPicture(ref f);
            }
            if (_subbandActual == 255) continue;
            bool bandData = tag is BandHeader or BandSecondPass;
            if ((coefficients || bandData || _peakLevel != 0) && _transform != _allocTransform) throw SharpFFException.NotSupported("cfhd: transform type changed");
            if (coefficients)
            {
                if (_allocWidth == 0 || _allocHeight == 0 || f is null) throw Bad("No end of header tag found");
                pos = ReadLowpass(d, pos);
            }
            if (bandData)
            {
                if (_allocWidth == 0 || _allocHeight == 0 || f is null) throw Bad("No end of header tag found");
                pos = ReadHighpass(pkt, pos, tag == BandSecondPass);
                _codebook = 0;
            }
        }
    }

    private void SetFormat(PixelFormat fmt)
    {
        _codedFormat = fmt;
        _planes = CountPlanes(fmt);
    }

    private void StartFrame(ref Frame? f)
    {
        int factor = _codedFormat == PixelFormat.Bayer_rggb16le ? 2 : 1;
        ref readonly var low = ref _plane[_channel].Bands[0, 0];
        _codedWidth *= factor;
        _codedHeight *= factor;
        if (_codedWidth == 0) _codedWidth = _allocWidth != 0 ? _allocWidth : low.Width * factor * 8;
        if (_codedHeight == 0) _codedHeight = _allocHeight != 0 ? _allocHeight : low.Height * factor * 8;
        if (_allocWidth != _codedWidth || _allocHeight != _codedHeight || _allocFormat != _codedFormat || _transform != _allocTransform)
        {
            FreeBuffers();
            try { AllocBuffers(); }
            catch
            {
                FreeBuffers();
                throw;
            }
        }
        SetDimensions(_codedWidth, _codedHeight);
        Par.PixelFormat = _codedFormat;
        if (_croppedHeight != 0)
        {
            int height = _croppedHeight << (factor - 1);
            if (Par.Height < height) throw Bad("invalid cropped height");
            Par.Height = height;
        }
        NewPicture(ref f);
    }

    private void NewPicture(ref Frame? f)
    {
        f ??= NewFrame();
        f.AllocVideo(Par.PixelFormat, Par.Width, Par.Height, pool: Pictures);
        _codedWidth = _codedHeight = 0;
        _codedFormat = PixelFormat.None;
    }

    private int ReadLowpass(ReadOnlySpan<byte> d, int pos)
    {
        var p = _plane[_channel];
        ref var b = ref p.Bands[0, 0];
        int w = b.Width, h = b.Height;
        if (w < 3 || w > b.AWidth) throw Bad("Invalid lowpass width");
        if (h < 3 || h > b.AHeight) throw Bad("Invalid lowpass height");
        if (w * h * 2 > d.Length - pos) throw Bad("Too many lowpass coefficients");
        var dst = p.Buf.AsSpan(p.Sub[_subbandActual]);
        int n = w * h;
        var src = d.Slice(pos, 2 * n);
        for (int i = 0; i < n; i++) dst[i] = BinaryPrimitives.ReadInt16BigEndian(src[(2 * i)..]);
        pos += 2 * n;
        pos += pos & 3;
        // C means to repeat the last line of an odd height, but counts from the end of the band
        if ((h & 1) != 0 && dst.Length >= (2 * h + 1) * w) dst.Slice((2 * h - 1) * w, w).CopyTo(dst[(2 * h * w)..]);
        b.ReadOk = true;
        return pos;
    }

    private int ReadHighpass(Packet pkt, int pos, bool secondPass)
    {
        var p = _plane[_channel];
        ref var b = ref p.Bands[_level, _subband];
        int w = b.Width, h = b.Height, stride = b.Stride;
        if (h > b.AHeight || w > b.AWidth || b.AHeight * b.AWidth < h * (long)stride) throw Bad("Too many highpass coefficients");
        int left = pkt.Data.Length - pos;
        if (left <= 0) throw Bad("subband data missing");
        var br = new BitReader(pkt.PaddedData[pos..], left);
        if (_codebook == 0 && _transform == 2 && _subbandActual == 7) _codebook = 1;
        var dst = p.Buf.AsSpan(p.Sub[_subbandActual], h * stride);
        int count = ReadCoefficients(ref br, dst, _codebook == 0 ? s_book9 : s_book18, _bandEncoding != 5 && _codebook < 2 ? s_lut[_codebook] : null,
            _bandEncoding == 5 ? 1 : _quant, secondPass, (short)_quant);
        if (_peakLevel != 0)
        {
            var d = pkt.Data;
            foreach (ref short v in dst[..count])
                if (Math.Abs((int)v) > _peakLevel)
                {
                    bool ok = d.Length - _peakPos >= 2;
                    v = ok ? BinaryPrimitives.ReadInt16LittleEndian(d[_peakPos..]) : (short)0;
                    _peakPos = ok ? _peakPos + 2 : d.Length;
                }
        }
        if (_difference)
        {
            // rows are w apart here, not one stride
            var all = p.Buf.AsSpan(p.Sub[_subbandActual]);
            for (int y = 0; y < h; y++)
                for (int x = 1; x < w; x++) all[y * w + x] += all[y * w + x - 1];
        }
        int bytes = MathUtil.Align(br.Position + 7 >> 3, 4);
        if (bytes > left) throw Bad("Bitstream overread error");
        b.ReadOk = true;
        return pos + bytes;
    }

    private static int ReadCoefficients(ref BitReader reader, Span<short> dst, Codebook book, int[]? lut, int quant, bool secondPass, short q)
    {
        var br = reader;
        ReadOnlySpan<int> table = book.Table.AsSpan(0, 4096);
        int n = 0;
        while (true)
        {
            uint w = br.Peek(32);
            int e = table[(int)(w >> 20)];
            if (e == 0) e = book.Long(w);
            br.SkipUnchecked(e & 31);
            int level = e >> 16, run = e >> 5 & 0x7FF;
            if (run == 0) break; // escape
            if (run > dst.Length - n) throw Bad("Escape codeword not found, probably corrupt data");
            if (level != 0) level = lut is null ? level * quant : (level < 0 ? -lut[-level] : lut[level]) * quant;
            if (secondPass)
                foreach (ref short c in dst.Slice(n, run)) c = (short)(((int)(ushort)c | level * 256) * q);
            else if (run == 1) dst[n] = (short)level;
            else dst.Slice(n, run).Fill((short)level);
            n += run;
        }
        reader = br;
        return n;
    }

    // ------------------------------------------------------------------ reconstruction

    private static void Check(in Band b, in Band w, bool last, int planeWidth)
    {
        if (b.Height > b.AHeight || b.Width > b.AWidth || w.Stride == 0 || w.Width > w.AWidth || b.Width < 3 || b.Height < 3 || last && b.Width * 2 > planeWidth)
            throw Bad("Invalid plane dimensions");
    }

    /// <summary>One 2D synthesis step: subbands ll (in src at the given stride), lh, hl, hh to dst, through the two halves of Tmp.</summary>
    private static void Synthesize(Plane p, Span<short> dst, ReadOnlySpan<short> ll, int llStride, int lh, int hl, int hh, int t0, int t1, in Band b, int highStride)
    {
        int o = b.AWidth;
        ReadOnlySpan<short> buf = p.Buf;
        Span<short> tmp = p.Tmp;
        CfhdDsp.Vert(tmp[p.Lh[t0]..], o, ll, llStride, buf[p.Sub[hl]..], highStride, b.Width, b.Height);
        CfhdDsp.Vert(tmp[p.Lh[t1]..], o, buf[p.Sub[lh]..], highStride, buf[p.Sub[hh]..], highStride, b.Width, b.Height);
        CfhdDsp.Horiz(dst, o, tmp[p.Lh[t0]..], o, tmp[p.Lh[t1]..], o, b.Width, 2 * b.Height);
    }

    private void Reconstruct2D(Frame f, int plane)
    {
        var p = _plane[plane];
        var b = p.Bands[0, 0];
        Check(b, p.Bands[0, 1], false, 0);
        Synthesize(p, p.Buf, p.Buf, b.Width, 1, 2, 3, 0, 1, b, p.Bands[0, 1].Stride);
        if (_bpc == 12) CfhdDsp.TimesFour(p.Buf, 2 * b.AWidth, 2 * b.Width, 2 * b.Height);

        b = p.Bands[1, 1];
        Check(b, b, false, 0);
        Synthesize(p, p.Buf, p.Buf, b.AWidth, 4, 5, 6, 3, 4, b, b.Stride);
        CfhdDsp.TimesFour(p.Buf, 2 * b.AWidth, 2 * b.Width, 2 * b.Height);

        b = p.Bands[2, 1];
        Check(b, b, true, p.Width);
        LastLevel(p, p.Buf, 7, 8, 9, 6, 7, b);
        Write(f, plane, 6, 7, b);
    }

    /// <summary>The first half of the last level: vertical for progressive pictures, horizontal for interlaced ones.</summary>
    private void LastLevel(Plane p, ReadOnlySpan<short> ll, int lh, int hl, int hh, int t0, int t1, in Band b)
    {
        int o = b.AWidth;
        Span<short> tmp = p.Tmp;
        ReadOnlySpan<short> x = p.Buf.AsSpan(p.Sub[lh]), y = p.Buf.AsSpan(p.Sub[hl]), z = p.Buf.AsSpan(p.Sub[hh]);
        if (_progressive)
        {
            CfhdDsp.Vert(tmp[p.Lh[t0]..], o, ll, o, y, b.Stride, b.Width, b.Height);
            CfhdDsp.Vert(tmp[p.Lh[t1]..], o, x, b.Stride, z, b.Stride, b.Width, b.Height);
        }
        else
        {
            CfhdDsp.Horiz(tmp[p.Lh[t0]..], o, ll, o, x, b.Stride, b.Width, b.Height);
            CfhdDsp.Horiz(tmp[p.Lh[t1]..], o, y, b.Stride, z, b.Stride, b.Width, b.Height);
        }
    }

    private void Reconstruct3D(Frame f, int plane)
    {
        var p = _plane[plane];
        var b = p.Bands[0, 0];
        Check(b, p.Bands[0, 1], false, 0);
        var t7 = p.Tmp.AsSpan(p.Lh[7]);
        var t9 = p.Tmp.AsSpan(p.Lh[9]);
        Synthesize(p, t7, p.Buf, b.Width, 1, 2, 3, 0, 1, b, p.Bands[0, 1].Stride);
        if (_bpc == 12) CfhdDsp.TimesFour(t7, 2 * b.AWidth, 2 * b.Width, 2 * b.Height);

        b = p.Bands[1, 1];
        Check(b, b, false, 0);
        Synthesize(p, t7, t7, b.AWidth, 4, 5, 6, 3, 4, b, b.Stride);
        CfhdDsp.TimesFour(t7, 2 * b.AWidth, 2 * b.Width, 2 * b.Height);
        Synthesize(p, t9, p.Buf.AsSpan(p.Sub[7]), b.Stride, 8, 9, 10, 3, 4, b, b.Stride);

        b = p.Bands[4, 1];
        Check(b, b, true, p.Width);
        for (int y = 0; y < b.Height; y++)
        {   // inverse_temporal_filter
            var low = t7.Slice(y * b.AWidth, b.Width);
            var high = t9.Slice(y * b.AWidth, b.Width);
            for (int x = 0; x < low.Length; x++)
            {
                int l = low[x], h = high[x];
                low[x] = (short)((l - h) / 2);
                high[x] = (short)((l + h) / 2);
            }
        }
        LastLevel(p, t7, 14, 15, 16, 6, 7, b);
        LastLevel(p, t9, 11, 12, 13, 8, 9, b);
        if (_sampleType != 1) Write(f, plane, 6, 7, b);
    }

    /// <summary>The second half of the last level, into the picture. Rows and columns beyond the cropped size are dropped.</summary>
    private void Write(Frame f, int plane, int t0, int t1, in Band b)
    {
        var p = _plane[plane];
        int o = b.AWidth, w = b.Width, n = 2 * w;
        bool bayer = f.PixelFormat == PixelFormat.Bayer_rggb16le;
        int act = bayer ? 0 : plane == 1 ? 2 : plane == 2 ? 1 : plane, rows = _plane[act].Height;
        ReadOnlySpan<short> low = p.Tmp.AsSpan(p.Lh[t0]), high = p.Tmp.AsSpan(p.Lh[t1]);
        if (_row.Length < n) (_row, _clipped) = (new short[n], new short[n]);
        var row = _row.AsSpan(0, n);
        int pw = f.PixelFormat == PixelFormat.Yuv422p10le && act != 0 ? f.Width + 1 >> 1 : f.Width, take = Math.Min(n, pw);
        if (bayer)
        {
            if (b.Height * 2 > _setHeight / 2 || n > _setWidth / 2) throw Bad("Invalid plane dimensions");
            for (int i = 0; i < Math.Min(rows, f.Height / 2); i++)
            {
                CfhdDsp.HorizRowBayer(row, low[(i * o)..], high[(i * o)..], w, (1 << _bpc) - 1);
                var dst = f.Row(0, 2 * i + (plane >> 1), 2 * f.Width);
                for (int x = 0; x < n; x++) BinaryPrimitives.WriteInt16LittleEndian(dst[(4 * x + 2 * (plane & 1))..], row[x]);
            }
            return;
        }
        if (_progressive)
        {
            for (int i = 0; i < Math.Min(rows, f.Height); i++)
            {
                CfhdDsp.HorizRow(row, low[(i * o)..], high[(i * o)..], w, _max);
                // only the 2D path expands alpha
                if (_transform == 0 && act == 3 && f.PixelFormat == PixelFormat.Gbrap12le)
                    foreach (ref short v in row) v = (short)Math.Clamp((v - 256 << 3) * 9400 >> 16, 0, 4095);
                Store(row[..take], f.Row(act, i, 2 * take));
            }
            return;
        }
        f.Flags |= FrameFlags.Interlaced;
        var odd = _clipped.AsSpan(0, n);
        for (int i = 0; i < rows / 2; i++)
        {
            var l = low.Slice(2 * i * o, n);
            var h = high.Slice(2 * i * o, n);
            for (int x = 0; x < n; x++)
            {
                row[x] = (short)Math.Clamp((int)(short)((l[x] - h[x]) / 2), 0, 1023);
                odd[x] = (short)Math.Clamp((int)(short)((l[x] + h[x]) / 2), 0, 1023);
            }
            if (2 * i < f.Height) Store(row[..take], f.Row(act, 2 * i, 2 * take));
            if (2 * i + 1 < f.Height) Store(odd[..take], f.Row(act, 2 * i + 1, 2 * take));
        }
    }

    private static void Store(ReadOnlySpan<short> src, Span<byte> dst)
    {
        int i = 0;
        for (; i + 16 <= src.Length; i += 16) Vector256.Create(src.Slice(i, 16)).AsByte().CopyTo(dst.Slice(2 * i, 32));
        for (; i < src.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(dst[(2 * i)..], src[i]);
    }

    /// <summary>process_bayer: the planes are the green mean and the red, blue and green differences.</summary>
    private void ProcessBayer(Frame f)
    {
        int mid = 1 << _bpc - 1, factor = 1 << 16 - _bpc, w = f.Width;
        for (int y = 0; y < f.Height >> 1; y++)
        {
            Span<byte> a = f.Row(0, 2 * y, 2 * w), b = f.Row(0, 2 * y + 1, 2 * w);
            for (int x = 0; x + 1 < w; x += 2)
            {
                var pa = a.Slice(2 * x, 4);
                var pb = b.Slice(2 * x, 4);
                int g = BinaryPrimitives.ReadUInt16LittleEndian(pa), rg = BinaryPrimitives.ReadUInt16LittleEndian(pa[2..]);
                int bg = BinaryPrimitives.ReadUInt16LittleEndian(pb), gd = BinaryPrimitives.ReadUInt16LittleEndian(pb[2..]) - mid;
                BinaryPrimitives.WriteUInt16LittleEndian(pa, Clip(((rg - mid) * 2 + g) * factor));
                BinaryPrimitives.WriteUInt16LittleEndian(pa[2..], Clip((g + gd) * factor));
                BinaryPrimitives.WriteUInt16LittleEndian(pb, Clip((g - gd) * factor));
                BinaryPrimitives.WriteUInt16LittleEndian(pb[2..], Clip(((bg - mid) * 2 + g) * factor));
            }
        }

        static ushort Clip(int v) => (ushort)Math.Clamp(v, 0, 65535);
    }
}
