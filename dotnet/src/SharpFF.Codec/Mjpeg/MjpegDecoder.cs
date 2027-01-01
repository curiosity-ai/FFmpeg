// Port of libavcodec/mjpegdec.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Runtime.CompilerServices;
using System.Buffers;
using System.Buffers.Binary;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

/// <summary>
/// Baseline, extended (8, 10 and 12 bits), progressive and lossless Huffman JPEG; one or two fields per picture.
/// Scan decoding is in MjpegScan.cs, lossless scans in MjpegLossless.cs.
/// JPEG-LS and MxPEG are in MjpegJpegLs.cs. Not supported: gain map side data.
/// </summary>
internal sealed partial class MjpegDecoder : Decoder
{
    private const int Max = 4;
    private readonly JpegHuffman[] _dc = [new(), new(), new(), new()], _ac = [new(), new(), new(), new()];
    private readonly ushort[][] _quant = [new ushort[64], new ushort[64], new ushort[64], new ushort[64]];
    private readonly byte[] _scan = new byte[64]; // zigzag to block position in the layout of the IDCT in use

    private Frame? _pic;
    private bool _gotPicture, _firstPicture = true;
    private int _origHeight, _codedHeight;
    private bool _lossless, _progressive, _rgb, _rct, _pegasusRct, _interlaced, _bottomField, _interlacePolarity, _flipped, _ituRange;
    /// <summary>The pictures are parts of a DNG image: Bayer samples in one component or two interleaved ones.</summary>
    internal bool Bayer;
    private int _multiscope, _adobeTransform = -1;
    private int _width, _height, _bits, _hMax, _vMax, _restartInterval, _curScan;
    private int _components, _seqScans;
    private readonly byte[] _id = new byte[Max];
    private readonly int[] _h = new int[Max], _v = new int[Max], _quantIndex = new int[Max], _upscaleH = new int[Max], _upscaleV = new int[Max];
    private readonly int[] _stride = new int[Max];
    /// <summary>JPEG component to frame plane.</summary>
    private readonly int[] _plane = [0, 1, 2, 3];
    /// <summary>Components with at least one decoded scan.</summary>
    private int _seen;
    private byte[]?[] _icc = [];
    private int _iccRead;
    private byte[]? _gainMap;

    // the packet and the position of the marker parser in it
    private ReadOnlyMemory<byte> _packet;
    private int _pos;

    private readonly IdctKind _idct;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutIdct(Span<short> block, Span<byte> dst, int stride)
    {
        if (_idct == IdctKind.Simple) SimpleIdct.PutTransposed(block, dst, stride);
        else DecoderIdct.Put(_idct, block, dst, stride);
    }

    protected override bool HandlesSkipFrame => true;

    public MjpegDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _idct = DecoderIdct.Select(options);
        SetScan();
        DefaultTables();
        if (par.CodecId == CodecId.Mjpeg && options.GetBool("extern_huff", 0) != 0 && Par.ExtraData.Length > 0)
        {
            _packet = Par.ExtraData;
            try { DecodeDht(); }
            catch (SharpFFException)
            {
                Log.Error("error using external huffman table, switching back to internal");
                DefaultTables();
            }
            (_packet, _pos) = (default, 0);
        }
        _origHeight = _codedHeight = Par.Height;
        Par.ChromaLocation = 2; // AVCHROMA_LOC_CENTER
        Par.ColorSpace = 5; // AVCOL_SPC_BT470BG
        if (Par.FieldOrder == FieldOrder.BB) _interlacePolarity = true;
        else if (Par.FieldOrder == FieldOrder.Unknown && Par.CodecTag == Tag("MJPG"u8)) _interlacePolarity = true;
        InitVariant();
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length > 8 && BinaryPrimitives.ReadUInt32LittleEndian(x) == 0x2C && BinaryPrimitives.ReadUInt32LittleEndian(x[4..]) == 0x18) ParseAvid(x);
    }

    private void DefaultTables()
    {
        _dc[0].Build(JpegTables.BitsDcLuma, JpegTables.ValDc, false);
        _dc[1].Build(JpegTables.BitsDcChroma, JpegTables.ValDc, false);
        _ac[0].Build(JpegTables.BitsAcLuma, JpegTables.ValAcLuma, true);
        _ac[1].Build(JpegTables.BitsAcChroma, JpegTables.ValAcChroma, true);
    }

    private static uint Tag(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32LittleEndian(s);

    private void SetScan()
    {
        if (HighDepth) JpegTables.ZigZag.CopyTo(_scan); else DecoderIdct.PermuteScan(_idct, JpegTables.ZigZag, _scan);
    }

    private bool HighDepth => Par.BitsPerRawSample > 8;

    private void ParseAvid(ReadOnlySpan<byte> b)
    {
        if (b.Length > 12 && b[12] is 1 or 2) _interlacePolarity = b[12] == 1; // 1: NTSC, 2: PAL
    }

    protected override void ResetState()
    {
        _gotPicture = false;
        _curScan = 0;
    }

    protected override void Dispose(bool disposing)
    {
        _pic?.Dispose();
        _mxReference?.Dispose();
        ReturnBuffers();
        base.Dispose(disposing);
    }

    // ---------------------------------------------------------------- marker segments

    private ReadOnlySpan<byte> Rest => _packet.Span[_pos..];

    /// <summary>mjpeg_parse_len: the payload of the segment at the current position, which moves behind it.</summary>
    private ReadOnlySpan<byte> Segment(string name)
    {
        var d = Rest;
        int len = d.Length < 2 ? 0 : BinaryPrimitives.ReadUInt16BigEndian(d);
        if (len < 2 || d.Length < len) throw SharpFFException.InvalidData($"{name}: invalid len {len}");
        _pos += len;
        return d[2..len];
    }

    private void DecodeDqt()
    {
        var d = Segment("dqt");
        while (d.Length >= 65)
        {
            int pr = d[0] >> 4, index = d[0] & 15, n = 1 + 64 * (1 + pr);
            if (pr > 1 || d.Length < n || index >= 4) throw SharpFFException.InvalidData("invalid dqt");
            var q = _quant[index];
            for (int i = 0; i < 64; i++) q[i] = pr != 0 ? BinaryPrimitives.ReadUInt16BigEndian(d[(1 + 2 * i)..]) : d[1 + i];
            if (Explode && q.AsSpan(0, 64).Contains((ushort)0)) throw SharpFFException.InvalidData("dqt: 0 quant value");
            d = d[n..];
        }
    }

    private void DecodeDht()
    {
        var d = Segment("dht");
        while (d.Length > 0)
        {
            int cls = d[0] >> 4, index = d[0] & 15, n = 0;
            if (d.Length < 17 || cls >= 2 || index >= 4) throw SharpFFException.InvalidData("invalid dht");
            for (int i = 1; i <= 16; i++) n += d[i];
            if (d.Length - 17 < n || n > 256) throw SharpFFException.InvalidData("invalid dht");
            (cls == 0 ? _dc : _ac)[index].Build(d.Slice(1, 16), d.Slice(17, n), cls > 0);
            d = d[(17 + n)..];
        }
    }

    private static bool Is(ReadOnlySpan<byte> d, ReadOnlySpan<byte> id) => d.StartsWith(id);

    private List<Images.Exif.Entry>? _exif;

    private void DecodeApp(int code)
    {
        var d = Segment("app");
        if (d.Length < 4) return;
        if (Is(d, "JFIF"u8))
        {
            if (d.Length < 12) return;
            int num = BinaryPrimitives.ReadUInt16BigEndian(d[8..]), den = BinaryPrimitives.ReadUInt16BigEndian(d[10..]);
            Par.SampleAspectRatio = num == 0 || den == 0 ? new(0, 1) : new(num, den);
        }
        else if (Is(d, "Adobe"u8) && d.Length >= 12 && !Is(d, "Adobe_CM"u8)) _adobeTransform = d[11];
        else if (Is(d, "LJIF"u8) && d.Length >= 13)
        {
            var (rgb, rct) = (_rgb, _pegasusRct);
            switch (d[12])
            {
                case 1: (rgb, rct) = (true, false); break;
                case 2: (rgb, rct) = (true, true); break;
                default: Log.Error($"unknown colorspace {d[12]}"); break;
            }
            if (Bayer) return;
            if (_gotPicture && (rgb != _rgb || rct != _pegasusRct)) Log.Warn("Mismatching LJIF tag");
            else (_rgb, _pegasusRct) = (rgb, rct);
        }
        else if (Is(d, "mrfx"u8) && d.Length > 4) _lsTransform = d[4];
        else if (code == 0xE1 && Is(d, "Exif"u8) && d.Length > 6)
        {
            if (_exif is not null) Log.Warn("multiple EXIF");
            else if (Images.Exif.Parse(d[6..]) is not { } exif) Log.Warn("unable to parse EXIF buffer");
            else if (exif.Count > 0) _exif = exif;
        }
        else if (code == 0xE2 && Is(d, "ICC_PROFILE"u8) && d.Length >= 14) AddIcc(d[12], d[13], d[14..]);
        else if (code == 0xE2 && d.StartsWith(GainMapParams.Identifier) && d.Length > GainMapParams.Identifier.Length + 4)
        {   // the base picture has the version only
            if (_gainMap is not null) Log.Warn("Multiple ISO 21496 gain map headers");
            else if (GainMapParams.FromIso(d[GainMapParams.Identifier.Length..]) is { } gain) _gainMap = gain.ToSideData();
            else Log.Warn("Failed to parse ISO 21496 gain map header");
        }
    }

    private void AddIcc(int seq, int count, ReadOnlySpan<byte> data)
    {
        if (seq == 0 || count == 0) { Log.Warn("Invalid ICC marker in APP2"); return; }
        if (_icc.Length == 0) _icc = new byte[count][];
        else if (count != _icc.Length) { Log.Warn("Mismatch in coded number of ICC markers between markers"); return; }
        if (seq > count) { Log.Warn($"Mismatching sequence number and nummarkers in APP2 ({seq} > {count})"); return; }
        if (_icc[seq - 1] is not null) { Log.Warn($"Duplicate ICC sequence number {seq}"); return; }
        _icc[seq - 1] = data.ToArray();
        _iccRead++;
    }

    private void DecodeCom()
    {
        var d = Segment("com");
        if (d.Length == 0) return;
        if (Is(d, "AVID"u8)) { ParseAvid(d); return; }
        int end = d.IndexOf((byte)0);
        var s = end >= 0 ? d[..end] : d[^1] == '\n' ? d[..^1] : d;
        if (s.SequenceEqual("CS=ITU601"u8)) _ituRange = true;
        else if (Is(s, "Intel(R) JPEG Library, version 1"u8) && Par.CodecTag != 0 || Is(s, "Metasoft MJPEG Codec"u8)) _flipped = true;
        else if (s.SequenceEqual("MULTISCOPE II"u8))
        {
            Par.SampleAspectRatio = new(1, 2);
            _multiscope = 2;
        }
    }

    /// <summary>ff_mjpeg_find_marker: position behind the next marker; -1 at the end.</summary>
    private static int FindMarker(ReadOnlySpan<byte> d, ref int pos)
    {
        while (pos < d.Length)
        {
            int i = d[pos..].IndexOf((byte)0xFF);
            if (i < 0) break;
            pos += i + 1;
            while (pos < d.Length)
            {
                int v = d[pos++];
                if (v == 0xFF) continue;
                if (v is >= 0xC0 and <= 0xFE) return v;
                break;
            }
        }
        pos = d.Length;
        return -1;
    }

    // ---------------------------------------------------------------- picture setup

    private bool IdIsRgb => _id[0] == 'R' && _id[1] == 'G' && _id[2] == 'B';

    private void DecodeSof()
    {
        _curScan = 0;
        Array.Clear(_upscaleH);
        Array.Clear(_upscaleV);
        var d = Segment("sof");
        if (d.Length < 6) throw SharpFFException.InvalidData("sof too short");
        int bits = d[0];
        if (bits is > 16 or < 1) throw SharpFFException.InvalidData($"bits {bits} is invalid");
        if (Par.BitsPerRawSample != bits)
        {
            Par.BitsPerRawSample = bits;
            SetScan();
        }
        if (_pegasusRct) bits = 9;
        else if (bits == 9) _rct = true;
        int height = BinaryPrimitives.ReadUInt16BigEndian(d[1..]), width = BinaryPrimitives.ReadUInt16BigEndian(d[3..]);
        if (_interlaced && _width == width && _height == height + 1) height = _height; // HACK for odd_height.mov
        if (!ImageUtil.SizeOk(width, height)) throw SharpFFException.InvalidData($"Picture size {width}x{height} is invalid");
        long blocks = (width + 7) / 8 * (long)((height + 7) / 8);
        if (!_progressive && !_ls && blocks > _packet.Length * 4L) throw SharpFFException.InvalidData("JPEG data too short for the picture size");
        // C decodes an empty huge progressive picture as well; its coefficient buffer would take gigabytes
        if (_progressive && blocks > 1 << 18 && blocks > _packet.Length * 8L) throw SharpFFException.InvalidData("JPEG data too short for the picture size");
        int nb = d[5];
        if (nb is 0 or > Max) throw SharpFFException.InvalidData($"invalid number of components {nb}");
        if (_interlaced && _bottomField == !_interlacePolarity && nb != _components) throw SharpFFException.InvalidData("nb_components changing in interlaced picture");
        if (_ls && bits > 8 && nb != 1) throw SharpFFException.NotSupported("JPEG-LS that is not <= 8 bits/component or 16-bit gray");
        d = d[6..];
        if (d.Length != 3 * nb) throw SharpFFException.InvalidData($"decode_sof0: error, len({d.Length}) mismatch {nb} components");
        (_components, _seqScans, _hMax, _vMax) = (nb, 0, 1, 1);
        Span<int> h = stackalloc int[Max], v = stackalloc int[Max];
        h.Clear();
        v.Clear();
        for (int i = 0; i < nb; i++)
        {
            _id[i] = d[3 * i];
            h[i] = d[3 * i + 1] >> 4;
            v[i] = d[3 * i + 1] & 15;
            _hMax = Math.Max(_hMax, h[i]);
            _vMax = Math.Max(_vMax, v[i]);
            _quantIndex[i] = d[3 * i + 2];
            if (_quantIndex[i] >= 4) throw SharpFFException.InvalidData("quant_index is invalid");
            if (h[i] == 0 || v[i] == 0) throw SharpFFException.InvalidData($"Invalid sampling factor in component {i} {h[i]}:{v[i]}");
        }
        if (nb == 4 && _id.AsSpan().SequenceEqual("CMYK"u8)) _adobeTransform = 0;
        if (_ls && (_hMax > 1 || _vMax > 1)) throw SharpFFException.NotSupported("Subsampling in JPEG-LS");

        if (width != _width || height != _height || bits != _bits || !h.SequenceEqual(_h) || !v.SequenceEqual(_v))
        {
            (_width, _height, _bits) = (width, height, bits);
            h.CopyTo(_h);
            v.CopyTo(_v);
            _interlaced = _gotPicture = false;
            if (_firstPicture && (_multiscope != 2 || PacketTimeBase.Den >= 25L * PacketTimeBase.Num) && _origHeight != 0 && _height < _origHeight * 3L / 4)
            {
                _interlaced = true;
                _bottomField = _interlacePolarity;
                height *= 2;
            }
            (Par.Width, Par.Height, _codedHeight) = (width, height, height);
            if (IsAvrn && _origHeight < height) Par.Height = _origHeight;
            if (Bayer && nb == 2) Par.Width *= 2; // the header holds the width of a component
            _firstPicture = false;
        }
        if (Bayer && _progressive) throw SharpFFException.InvalidData("progressively coded bayer picture");
        if (_smvFrames > 0 && (Par.Height = _codedHeight / _smvFrames) <= 0) throw SharpFFException.InvalidData("no lines for a SMV frame");

        if (_gotPicture && _interlaced && _bottomField == !_interlacePolarity)
        {
            if (_progressive) throw SharpFFException.NotSupported("progressively coded interlaced picture");
        }
        else
        {
            Par.PixelFormat = _ls ? LsFormat(nb) : ChooseFormat(nb);
            StartPicture();
        }
        if (_rgb && !_lossless) throw SharpFFException.NotSupported("Unsupported coding and pixel format combination");
        if (!_lossless && _bits > 8 && _bits is not (10 or 12)) throw SharpFFException.NotSupported($"{_bits} bit DCT coded JPEG");
        if (_progressive) AllocCoefficients(width, height);
    }

    private bool IsAvrn => Par.CodecTag == Tag("AVRn"u8) || Par.CodecTag == Tag("AVDJ"u8);

    private PixelFormat ChooseFormat(int nb)
    {
        if (_vMax == 1 && _hMax == 1 && _lossless && nb is 3 or 4) _rgb = true;
        else if (!_lossless) _rgb = false;
        uint id = 0;
        for (int i = 0; i < 4; i++) id = id << 8 | (uint)(_h[i] << 4 | _v[i]);
        if ((id & 0xD0D0D0D0) == 0) id -= (id & 0xF0F0F0F0) >> 1;
        if ((id & 0x0D0D0D0D) == 0) id -= (id & 0x0F0F0F0F) >> 1;
        for (int i = 0; i < 8; i++)
        {
            int j = 6 + (i & 1) - (i & 6);
            uint a = id >> (4 * i) & 15, b = id >> (4 * j) & 15;
            if (a == 1 && b != 2 && i is < 2 or > 5) b = id >> (8 + 4 * (i & 1)) & 15;
            if (a == 1 && b != 2 && i is < 2 or > 5) b = id >> (16 + 4 * (i & 1)) & 15;
            if (a == 1 && b == 2) ((i & 1) != 0 ? _upscaleH : _upscaleV)[j / 2] = 1;
        }

        if (Bayer && id is not (0x11110000 or 0x11000000)) id = 0; // not supported
        bool low = _bits <= 8;
        PixelFormat Yuv(PixelFormat limited, PixelFormat full)
        {
            Par.ColorRange = _ituRange ? ColorRange.Mpeg : ColorRange.Jpeg;
            return _ituRange ? limited : full;
        }
        PixelFormat? format = null;
        switch (id)
        {
            case 0x11110000 when Bayer && _lossless: // C also takes DCT coded ones, which it then decodes as 8 bit samples
                format = PixelFormat.Gray16le;
                break;
            case 0x11111100:
                format = _rgb ? _bits <= 9 ? PixelFormat.Bgr24 : PixelFormat.Bgr48le
                    : _adobeTransform == 0 || IdIsRgb ? low ? PixelFormat.Gbrp : PixelFormat.Gbrp16le
                    : low ? Yuv(PixelFormat.Yuv444p, PixelFormat.Yuvj444p) : Yuv(PixelFormat.Yuv444p16le, PixelFormat.Yuv444p16le);
                break;
            case 0x11111111:
                format = _rgb ? _bits <= 9 ? PixelFormat.Abgr : PixelFormat.Rgba64le
                    : _adobeTransform == 0 && low ? PixelFormat.Gbrap
                    : low ? Yuv(PixelFormat.Yuva444p, PixelFormat.Yuva444p) : Yuv(PixelFormat.Yuva444p16le, PixelFormat.Yuva444p16le);
                break;
            case 0x11412100 when low && IdIsRgb:
                format = PixelFormat.Gbrp;
                (_upscaleH[0], _upscaleH[1], _upscaleH[2]) = (4, 0, 1);
                break;
            case 0x22111122 or 0x22111111:
                if (_adobeTransform is 0 or 2 && low)
                {
                    format = _adobeTransform == 0 ? PixelFormat.Gbrap : Yuv(PixelFormat.Yuva444p, PixelFormat.Yuva444p);
                    _upscaleH[1] = _upscaleH[2] = _upscaleV[1] = _upscaleV[2] = 1;
                }
                else format = low ? Yuv(PixelFormat.Yuva420p, PixelFormat.Yuva420p) : Yuv(PixelFormat.Yuva420p16le, PixelFormat.Yuva420p16le);
                break;
            case 0x12121100 or 0x22122100 or 0x21211100 or 0x21112100 or 0x22211200 or 0x22221100 or 0x22112200 or 0x11222200 when low:
                format = _adobeTransform == 0 || IdIsRgb ? PixelFormat.Gbrp : Yuv(PixelFormat.Yuv444p, PixelFormat.Yuvj444p);
                break;
            case 0x11000000 or 0x13000000 or 0x14000000 or 0x31000000 or 0x33000000 or 0x34000000 or 0x41000000 or 0x43000000 or 0x44000000:
                format = low ? PixelFormat.Gray : PixelFormat.Gray16le;
                break;
            case 0x12111100 or 0x14121200 or 0x14111100 or 0x22211100 or 0x22112100 when low:
                if (IdIsRgb)
                {
                    format = PixelFormat.Gbrp;
                    _upscaleV[1] = _upscaleV[2] = 1;
                }
                else
                {
                    if (id == 0x14111100) _upscaleV[1] = _upscaleV[2] = 1;
                    format = Yuv(PixelFormat.Yuv440p, PixelFormat.Yuvj440p);
                }
                break;
            case 0x21111100:
                if (IdIsRgb)
                {
                    if (!low) break;
                    format = PixelFormat.Gbrp;
                    _upscaleH[1] = _upscaleH[2] = 1;
                }
                else format = low ? Yuv(PixelFormat.Yuv422p, PixelFormat.Yuvj422p) : Yuv(PixelFormat.Yuv422p16le, PixelFormat.Yuv422p16le);
                break;
            case 0x11311100 when low && IdIsRgb:
                format = PixelFormat.Gbrp;
                _upscaleH[0] = _upscaleH[2] = 2;
                break;
            case 0x31111100 when low:
                format = Yuv(PixelFormat.Yuv444p, PixelFormat.Yuvj444p);
                _upscaleH[1] = _upscaleH[2] = 2;
                break;
            case 0x22121100 or 0x22111200 or 0x41211100 when low:
                format = Yuv(PixelFormat.Yuv422p, PixelFormat.Yuvj422p);
                break;
            case 0x22111100 or 0x23111100 or 0x42111100 or 0x24111100:
                if (!low && id != 0x22111100) break;
                format = low ? Yuv(PixelFormat.Yuv420p, PixelFormat.Yuvj420p) : Yuv(PixelFormat.Yuv420p16le, PixelFormat.Yuv420p16le);
                if (id == 0x42111100) _upscaleH[1] = _upscaleH[2] = 1;
                else if (id == 0x24111100) _upscaleV[1] = _upscaleV[2] = 1;
                else if (id == 0x23111100) _upscaleV[1] = _upscaleV[2] = 2;
                break;
            case 0x41111100 when low:
                format = Yuv(PixelFormat.Yuv411p, PixelFormat.Yuvj411p);
                break;
        }
        if (format is { } f) return f;
        Array.Clear(_upscaleH);
        Array.Clear(_upscaleV);
        throw SharpFFException.NotSupported($"Pixel format 0x{id:x} bits:{_bits}");
    }

    private void StartPicture()
    {
        _pic ??= NewFrame();
        // whole blocks (and macroblocks of both fields) are written
        int w = Par.Width, h = Math.Max(Par.Height, _codedHeight);
        ImageUtil.SetDimensions(Par, w, Par.Height);
        _pic.AllocVideo(Par.PixelFormat, MathUtil.Align(w, 32), MathUtil.Align(h, 32), pool: Pictures);
        (_pic.Width, _pic.Height) = (w, h);
        ImageUtil.SetProps(_pic, Par);
        ImageUtil.SetIntra(_pic);
        // C also sets the interlaced flags, but on a frame that ff_get_buffer resets afterwards.
        bool swap = Par.PixelFormat is PixelFormat.Gbrp; // C exchanges the plane pointers of the finished picture
        (_plane[0], _plane[1], _plane[2]) = swap ? (2, 0, 1) : (0, 1, 2);
        for (int i = 0; i < _pic.PlaneCount; i++)
        {
            _stride[i] = _pic.Stride(i) << (_interlaced ? 1 : 0);
            if (_interlaced || _lossless) _pic.Data(i).Clear();
        }
        _seen = 0;
        _gotPicture = true;
    }

    // ---------------------------------------------------------------- frame

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0 || SkipFrame == CodecOptions.DiscardAll) return;
        _packet = Prepare(pkt);
        _adobeTransform = -1;
        _exif = null;
        if (_icc.Length != 0) (_icc, _iccRead) = ([], 0);
        try
        {
            if (!(_mxPeg ? DecodeMxPeg() : _mjpegB ? DecodeFields() : DecodePacket())) return;
        }
        catch
        {
            _gotPicture = false;
            throw;
        }
        finally { _packet = default; }
        var f = _pic!;
        _pic = null;
        Finish(f);
        SetTiming(f, pkt);
        Images.Exif.Attach(f, _exif);
        if (_smvFrames > 0) OutputParts(f); else Output(f);
    }

    /// <summary>ff_mjpeg_decode_frame_from_buf up to the_end; true when a picture is complete.</summary>
    private bool DecodePacket()
    {
        _pos = _forcePal8 = _lsDecodedLines = 0;
        while (_pos < _packet.Length)
        {
            int code = FindMarker(_packet.Span, ref _pos);
            if (code < 0) break;
            switch (code)
            {
                case >= 0xE0 and <= 0xEF:
                    int start = _pos;
                    try { DecodeApp(code); }
                    catch (SharpFFException e) { Log.Error($"unable to decode APP fields: {e.Message}"); _pos = Math.Min(start + 2, _packet.Length); }
                    break;
                case 0xFE: DecodeCom(); break;
                case 0xDB: DecodeDqt(); break;
                case 0xD8: _restartInterval = 0; break;
                case 0xC4: DecodeDht(); break;
                case 0xC0 or 0xC1 or 0xC2 or 0xC3:
                    (_lossless, _progressive, _ls) = (code == 0xC3, code == 0xC2, false);
                    Par.Profile = code;
                    DecodeSof();
                    break;
                case 0xF7:
                    (_lossless, _progressive, _ls) = (true, false, true);
                    Par.Profile = code;
                    DecodeSof();
                    break;
                case 0xF8:
                    if (DecodeLse()) _pos = 0;
                    break;
                case 0xD9:
                    if (EndOfImage()) return true;
                    break;
                case 0xDA:
                    _curScan++;
                    try { DecodeSos(); }
                    catch (SharpFFException e) when (!Explode) { Log.Error(e.Message); }
                    break;
                case 0xDD:
                    var d = Rest;
                    if (d.Length < 4 || BinaryPrimitives.ReadUInt16BigEndian(d) != 4) throw SharpFFException.InvalidData("invalid DRI");
                    _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
                    _pos += 4;
                    break;
                case 0xC5 or 0xC6 or 0xC7 or 0xC8 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF:
                    Log.Error($"mjpeg: unsupported coding type ({code:x})");
                    break;
            }
        }
        if (_gotPicture && _curScan != 0)
        {
            Log.Warn("EOI missing, emulating");
            if (EndOfImage()) return true;
        }
        throw SharpFFException.InvalidData("No JPEG data found in image");
    }

    private bool EndOfImage()
    {
        if (_progressive && _curScan != 0 && _gotPicture) IdctProgressive();
        int scans = _curScan;
        _curScan = 0;
        if (!_gotPicture)
        {
            Log.Warn("Found EOI before any SOF, ignoring");
            return false;
        }
        if (_interlaced)
        {
            _bottomField = !_bottomField;
            if (_bottomField == !_interlacePolarity) return false; // wait for the second field
        }
        _gotPicture = false;
        return scans != 0;
    }

    private void Finish(Frame f)
    {
        for (int c = 0; !_lossless && !_progressive && c < _components; c++)
            if ((_seen >> c & 1) == 0) f.Data(_plane[c]).Clear(); // never decoded; C shows a fresh or reused buffer
        if (_lossless) f.Flags |= FrameFlags.Lossless;
        var desc = PixelFormats.Get(f.PixelFormat);
        for (int p = 0; !_rgb && !Bayer && p < _components; p++)
        {
            int w = p is 1 or 2 ? MathUtil.CeilRShift(_width, desc.Log2ChromaW) : _width, h = p is 1 or 2 ? MathUtil.CeilRShift(_height, desc.Log2ChromaH) : _height;
            var data = f.Data(_plane[p]);
            if (_upscaleH[p] == 0) continue; // only with 8-bit samples
            int rows = _upscaleV[p] == 1 ? (h + 1) >> 1 : h;
            for (int y = 0; y < rows; y++) UpscaleH(data.Slice(y * _stride[_plane[p]], w), _upscaleH[p]);
        }
        for (int p = 0; !_rgb && !Bayer && p < _components; p++)
        {
            int v = _upscaleV[p], stride = _stride[_plane[p]];
            if (v == 0) continue;
            int w = p is 1 or 2 ? MathUtil.CeilRShift(_width, desc.Log2ChromaW) : _width, h = p is 1 or 2 ? MathUtil.CeilRShift(_height, desc.Log2ChromaH) : _height;
            var data = f.Data(_plane[p]);
            for (int i = h - 1; i > 0; i--)
            {
                int a = i * v / (v + 1), b = (i + 1) * v / (v + 1);
                var dst = data.Slice(i * stride, w);
                var s1 = data.Slice(a * stride, w);
                if (v != 2 && (a == b || i == h - 1)) s1.CopyTo(dst);
                else
                {
                    var s2 = data.Slice(b * stride, w);
                    for (int x = 0; x < dst.Length; x++) dst[x] = (byte)(s1[x] + s2[x] >> 1);
                }
            }
        }
        if (_flipped && !_rgb) Flip(f);
        if (IsAvrn && _codedHeight > _origHeight)
        {
            for (int p = 0; p < f.PlaneCount; p++)
            {
                int bytes = desc.LineSize(p, f.Width), crop = (_codedHeight - Par.Height) >> (p is 1 or 2 ? desc.Log2ChromaH : 0);
                for (int y = 0; y < desc.PlaneHeight(p, Par.Height); y++) f.Row(p, y + crop, bytes).CopyTo(f.Row(p, y, bytes));
            }
            f.Height = Par.Height;
        }
        if (_adobeTransform == 0 && f.PixelFormat == PixelFormat.Gbrap) CmykToGbr(f);
        else if (_adobeTransform == 2 && f.PixelFormat == PixelFormat.Yuva444p) YcckToYuv(f);
        if (_gainMap is { } map)
        {
            (f.SideData ??= []).Add(new SideData(GainMapParams.FrameSideDataType, map));
            _gainMap = null;
        }
        if (_icc.Length != 0 && _icc.Length == _iccRead)
        {
            var all = new byte[_icc.Sum(static x => x!.Length)];
            int at = 0;
            foreach (var part in _icc) { part!.CopyTo(all, at); at += part.Length; }
            (f.SideData ??= []).Add(new SideData(15, all));
        }
    }

    private static void Flip(Frame f)
    {
        var desc = PixelFormats.Get(f.PixelFormat);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int h = desc.PlaneHeight(p, f.Height), n = desc.LineSize(p, f.Width);
            var tmp = ArrayPool<byte>.Shared.Rent(n);
            for (int y = 0; y < h / 2; y++)
            {
                Span<byte> a = f.Row(p, y, n), b = f.Row(p, h - 1 - y, n);
                a.CopyTo(tmp);
                b.CopyTo(a);
                tmp.AsSpan(0, n).CopyTo(b);
            }
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    /// <summary>In-place horizontal interpolation of the first w/(n+1) samples to the whole line.</summary>
    private static void UpscaleH(Span<byte> s, int mode)
    {
        int w = s.Length;
        if (mode == 1)
        {
            s[w - 1] = s[(w - 1) / 2];
            for (int i = w - 2; i > 0; i--) s[i] = (byte)(s[i / 2] + s[(i + 1) / 2] >> 1);
        }
        else if (mode == 2)
        {
            s[w - 1] = s[(w - 1) / 3];
            if (w > 1) s[w - 2] = s[w - 1];
            for (int i = w - 3; i > 0; i--) s[i] = (byte)((s[i / 3] + s[(i + 1) / 3] + s[(i + 2) / 3] + 1) / 3);
        }
        else
        {
            s[w - 1] = s[(w - 1) >> 2];
            if (w > 1) s[w - 2] = (byte)(s[(w - 1) >> 2] * 3 + s[(w - 2) >> 2] >> 2);
            if (w > 2) s[w - 3] = (byte)(s[(w - 1) >> 2] + s[(w - 2) >> 2] >> 1);
            for (int i = w - 4; i > 0; i--) s[i] = (byte)(s[(i + 3) >> 2] + s[(i + 2) >> 2] + s[(i + 1) >> 2] + s[i >> 2] >> 2);
        }
    }

    private static void CmykToGbr(Frame f)
    {
        for (int y = 0; y < f.Height; y++)
        {
            Span<byte> a = f.Row(0, y, f.Width), b = f.Row(1, y, f.Width), c = f.Row(2, y, f.Width), d = f.Row(3, y, f.Width);
            for (int x = 0; x < d.Length; x++)
            {
                int k = d[x], r = a[x] * k, g = b[x] * k, bl = c[x] * k;
                a[x] = (byte)(g * 257 >> 16);
                b[x] = (byte)(bl * 257 >> 16);
                c[x] = (byte)(r * 257 >> 16);
            }
            d.Fill(255);
        }
    }

    private static void YcckToYuv(Frame f)
    {
        for (int y = 0; y < f.Height; y++)
        {
            Span<byte> a = f.Row(0, y, f.Width), b = f.Row(1, y, f.Width), c = f.Row(2, y, f.Width), d = f.Row(3, y, f.Width);
            for (int x = 0; x < d.Length; x++)
            {
                int k = d[x], r = (255 - a[x]) * k, g = (128 - b[x]) * k, bl = (128 - c[x]) * k;
                a[x] = (byte)(r * 257 >> 16);
                b[x] = (byte)((g * 257 >> 16) + 128);
                c[x] = (byte)((bl * 257 >> 16) + 128);
            }
            d.Fill(255);
        }
    }
}
