// Port of libavcodec/dnxhddec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec.Dnxhd;

/// <summary>Avid DNxHD and DNxHR (SMPTE VC-3): 4:2:2 and 4:4:4, 8, 10 and 12 bit, YCbCr and RGB, progressive, interlaced and MBAFF.</summary>
internal sealed class DnxhdDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    public override (int Width, int Height) CodedSize => (MathUtil.Align(Par.Width, 16), MathUtil.Align(Par.Height, 16));

    private readonly IdctKind _idct = DecoderIdct.Select(options); // for 8 bits
    private readonly byte[] _scan = MakeScan(IdctKind.Simple), _scan8 = MakeScan(DecoderIdct.Select(options));
    private readonly short[] _block = new short[64];
    // dequantisation: (level * scale + add) >> shift, for luma and chroma
    private readonly int[] _lumaScale = new int[64], _chromaScale = new int[64], _lumaAdd = new int[64], _chromaAdd = new int[64];
    private readonly int[] _lastDc = new int[3];
    private readonly int[] _rowOffset = new int[512];
    private int _lastQscale = -1;
    private DnxhdCid? _cid;
    private Vlc _dc = null!;
    private int _width, _height, _mbWidth, _mbHeight, _dataOffset, _bitDepth, _curField;
    private int _indexBits, _levelBias, _levelShift, _dcShift;
    private bool _is444, _mbaff, _rgb, _acf, _acfWarned;
    private PixelFormat _format;
    private Rational _sar = par.SampleAspectRatio;

    private static byte[] MakeScan(IdctKind kind)
    {
        var s = new byte[64];
        DecoderIdct.PermuteScan(kind, MpegVideo.Mpeg12Data.ZigZag, s);
        return s;
    }

    private static int Profile(uint cid) => cid switch { 1270 => 5, 1271 => 4, 1272 => 3, 1273 => 2, 1274 => 1, _ => 0 };

    private void DecodeHeader(Frame frame, ReadOnlySpan<byte> buf, bool firstField)
    {
        if (buf.Length < 0x280) throw SharpFFException.InvalidData($"buffer too small ({buf.Length} < 640)");
        ulong prefix = DnxhdTables.Prefix(buf);
        if (!DnxhdTables.IsPrefix(prefix)) throw SharpFFException.InvalidData($"unknown header 0x{prefix:X10}");
        if ((buf[5] & 2) != 0)
        {
            _curField = firstField ? buf[5] & 1 : _curField ^ 1;
            frame.Flags |= FrameFlags.Interlaced;
            if (firstField != (_curField != 0)) frame.Flags |= FrameFlags.TopFieldFirst;
        }
        else _curField = 0;
        _mbaff = (buf[6] >> 5 & 1) != 0;
        if ((buf[7] & 1) != 0) Log.Warn((buf[7] & 2) != 0 ? "RLE block alpha decoding is not implemented" : "DCT block alpha decoding is not implemented");

        _height = BinaryPrimitives.ReadUInt16BigEndian(buf[0x18..]);
        _width = BinaryPrimitives.ReadUInt16BigEndian(buf[0x1a..]);
        int depth = (buf[0x21] >> 5) switch { 1 => 8, 2 => 10, 3 => 12, var d => throw SharpFFException.InvalidData($"Unknown bitdepth indicator ({d})") };
        uint id = BinaryPrimitives.ReadUInt32BigEndian(buf[0x28..]);
        Par.Profile = Profile(id);
        if (_cid is null || id != (uint)_cid.Id)
        {
            var c = DnxhdTables.Get(id) ?? throw SharpFFException.NotSupported($"unsupported cid {id}");
            if (c.BitDepth != 0 && c.BitDepth != depth) throw SharpFFException.InvalidData($"bit depth mismatches {c.BitDepth} {depth}");
            _cid = c;
            _dc = c.Dc(depth); // like C, not changed when only the depth changes
        }
        if (_mbaff && _cid.Id != 1260) Log.Warn("Adaptive MB interlace flag in an unsupported profile.");

        int clv = buf[0x2C] >> 1 & 3;
        frame.ColorSpace = clv switch { 0 => 1, 1 => 9, 2 => 10, _ => 2 };
        if (clv is 1 or 2) frame.ColorPrimaries = 9;
        _rgb = (buf[0x2C] & 1) != 0;
        _is444 = (buf[0x2C] >> 6 & 1) != 0;
        if (_rgb && _cid.Id is not (1256 or 1270)) Log.Warn("RGB color format in an unsupported profile.");
        if (_rgb && !_is444)
        {
            Log.Warn("RGB color format without 4:4:4 sampling, decoding as YCbCr.");
            _rgb = false;
        }
        if (_is444 && depth == 8) throw SharpFFException.InvalidData("4:4:4 8 bits is not implemented");
        (_format, _indexBits, _levelBias, _levelShift, _dcShift) = (_is444, depth) switch
        {
            (true, 10) => (PixelFormat.Yuv444p10le, 6, 32, 6, 0),
            (true, _) => (PixelFormat.Yuv444p12le, 6, 32, 4, 2),
            (false, 12) => (PixelFormat.Yuv422p12le, 6, 8, 4, 2),
            (false, 10) when id == 1271 => (PixelFormat.Yuv422p10le, 6, 32, 6, 0),
            (false, 10) => (PixelFormat.Yuv422p10le, 6, 8, 4, 0),
            _ => (PixelFormat.Yuv422p, 4, 32, 6, 0),
        };
        UpdateBias();
        Par.BitsPerRawSample = _bitDepth = depth;

        // DNx100 allows 1920->1440 and 1280->960 subsampling
        if (_width != _cid.Width && _cid.Width != 0)
        {
            _sar = Rational.Reduce(_width, _cid.Width, 255);
            _width = _cid.Width;
        }
        if (buf.Length < _cid.CodingUnitSize) throw SharpFFException.InvalidData($"incorrect frame size ({buf.Length} < {_cid.CodingUnitSize}).");
        bool interlaced = (frame.Flags & FrameFlags.Interlaced) != 0;
        _mbWidth = (_width + 15) >> 4;
        _mbHeight = BinaryPrimitives.ReadUInt16BigEndian(buf[0x16c..]);
        if ((_height + 15) >> 4 == _mbHeight && interlaced) _height <<= 1;

        // Newer format supports variable mb_scan_index sizes
        if (_mbHeight > 68 && DnxhdTables.IsHrPrefix(prefix)) _dataOffset = 0x170 + (_mbHeight << 2);
        else if (_mbHeight > 68) throw SharpFFException.InvalidData($"mb height too big: {_mbHeight}");
        else _dataOffset = 0x280;
        if (_mbHeight << (interlaced ? 1 : 0) > (_height + 15) >> 4) throw SharpFFException.InvalidData($"mb height too big: {_mbHeight}");
        if (buf.Length < _dataOffset) throw SharpFFException.InvalidData($"buffer too small ({buf.Length} < {_dataOffset}).");
        if (_mbHeight > _rowOffset.Length) throw SharpFFException.InvalidData($"mb_height too big ({_mbHeight} > {_rowOffset.Length}).");
        for (int i = 0; i < _mbHeight; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(buf[(0x170 + (i << 2))..]);
            if ((uint)(buf.Length - _dataOffset) < offset) throw SharpFFException.InvalidData($"invalid mb scan index ({offset} vs {buf.Length - _dataOffset}).");
            _rowOffset[i] = (int)offset;
        }

        _acf = false;
        if (!_rgb) return;
        int first = _dataOffset + _rowOffset[0];
        if (_mbHeight == 0 || buf.Length - first < 2) throw SharpFFException.InvalidData("no macroblocks");
        _acf = (buf[first + 1] >> 4 & 1) != 0; // the first macroblock's ACF selects the output format
        if (!_acf) _format = depth == 10 ? PixelFormat.Gbrp10le : PixelFormat.Gbrp12le;
        frame.ColorSpace = _acf ? 1 : 0;
        if (clv < 3 && Par.ColorRange == ColorRange.Unspecified) frame.ColorRange = ColorRange.Mpeg; // in-band color volumes are video range
    }

    private void UpdateBias()
    {
        Set(_lumaScale, _cid!.LumaWeight, _lumaAdd, _levelBias);
        Set(_chromaScale, _cid.ChromaWeight, _chromaAdd, _levelBias);
        static void Set(int[] scale, byte[] weight, int[] add, int bias)
        {
            for (int i = 0; i < 64; i++) add[i] = (scale[i] >> 1) + (bias < 32 || weight[i] != bias ? bias : 0);
        }
    }

    private void SetQscale(int qscale)
    {
        for (int i = 0; i < 64; i++)
        {
            _lumaScale[i] = qscale * _cid!.LumaWeight[i];
            _chromaScale[i] = qscale * _cid.ChromaWeight[i];
        }
        _lastQscale = qscale;
        UpdateBias();
    }

    /// <summary>dnxhd_decode_dct_block into the cleared _block; returns the scan position of the last coefficient, -1 for damaged data.</summary>
    private int DecodeBlock(ref BitReader reader, int component)
    {
        var gb = reader;
        Span<short> block = _block;
        ReadOnlySpan<int> scale = component != 0 ? _chromaScale : _lumaScale, add = component != 0 ? _chromaAdd : _lumaAdd;
        ReadOnlySpan<int> ac = _cid!.Ac, runs = _cid.Run;
        ReadOnlySpan<byte> scan = _bitDepth == 8 ? _scan8 : _scan;
        block = block[..64];
        scale = scale[..64];
        add = add[..64];
        scan = scan[..64];
        ac = ac[..(1 << DnxhdCid.AcBits)];
        runs = runs[..1024];
        int shift = _levelShift, indexBits = _indexBits, i = 0;

        int len = gb.ReadVlc(_dc);
        if (len < 0) return -1;
        if (len != 0)
        {
            int v = (int)gb.Read(len);
            if (v >> (len - 1) == 0) v -= (1 << len) - 1;
            _lastDc[component] += v * (1 << _dcShift);
        }
        block[0] = (short)_lastDc[component];

        while (true)
        {
            gb.Ensure(48);
            int e = ac[(int)gb.Peek(DnxhdCid.AcBits)];
            gb.SkipUnchecked(e & 63);
            int flags = e >> 8 & 0xff, level = e >> 16;
            if (flags >= DnxhdCid.EndOfBlock)
            {
                if (flags == DnxhdCid.EndOfBlock) break;
                int index = gb.ReadVlc(_cid.LongAc);
                if (index < 0) return -1;
                if (index == _cid.EobIndex) break;
                level = _cid.AcInfo[2 * index];
                flags = _cid.AcInfo[2 * index + 1];
                gb.Ensure(48);
            }
            int sign = -(int)gb.ReadUnchecked(1);
            if ((flags & 1) != 0) level += (int)gb.ReadUnchecked(indexBits) << 7;
            if ((flags & 2) != 0)
            {
                int r = runs[(int)gb.Peek(10)];
                gb.SkipUnchecked(r & 63);
                i += r >> 8;
            }
            if ((uint)++i > 63) return -1;
            level = (level * scale[i] + add[i]) >> shift;
            block[scan[i] & 63] = (short)((level ^ sign) - sign);
        }
        reader = gb;
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutBlock(int last, Span<byte> dst, int stride)
    {
        if (_bitDepth == 8)
        {
            if (_idct == IdctKind.Simple) SimpleIdct.PutTransposed(_block, dst, stride);
            else DecoderIdct.Put(_idct, _block, dst, stride);
        }
        else if (last == 0)
        {
            DnxhdIdct.PutDc(_block[0], dst, stride, _bitDepth);
            return; // the next block overwrites the only coefficient
        }
        else DnxhdIdct.Put(_block, dst, stride, _bitDepth);
        _block.AsSpan().Clear();
    }

    private bool DecodeRow(Frame frame, ReadOnlySpan<byte> data, int row)
    {
        var gb = new BitReader(data[_rowOffset[row]..]);
        _lastDc.AsSpan().Fill(1 << (_bitDepth + 2)); // for levels +2^(bitdepth-1)
        bool interlaced = (frame.Flags & FrameFlags.Interlaced) != 0;
        int sampleShift = _bitDepth >= 10 ? 1 : 0, chromaShift = 3 + sampleShift + (_is444 ? 1 : 0), blocks = _is444 ? 12 : 8;
        // RGB mode: channels 1, 2, 3 are R, G, B, stored in the planes 2, 0, 1
        int p0 = _rgb && !_acf ? 2 : 0, p1 = _rgb && !_acf ? 0 : 1, p2 = _rgb && !_acf ? 1 : 2;
        int l0 = frame.Planes[p0].Stride, l1 = frame.Planes[p1].Stride, l2 = frame.Planes[p2].Stride;
        int s0 = interlaced ? 2 * l0 : l0, s1 = interlaced ? 2 * l1 : l1, s2 = interlaced ? 2 * l2 : l2;
        int start0 = row * 16 * s0, start1 = row * 16 * s1, start2 = row * 16 * s2;
        if (interlaced && _curField != 0) (start0, start1, start2) = (start0 + l0, start1 + l1, start2 + l2);
        Span<byte> d0 = frame.Data(p0)[start0..], d1 = frame.Data(p1)[start1..], d2 = frame.Data(p2)[start2..];

        for (int x = 0; x < _mbWidth; x++)
        {
            bool fieldMb = _mbaff && gb.ReadBit();
            int qscale = (int)gb.Read(_mbaff ? 10 : 11);
            bool acf = gb.ReadBit();
            if (_rgb)
            {
                if (acf != _acf)
                {
                    Log.Error("Mixed ACF macroblocks are not supported.");
                    return false;
                }
            }
            else if (acf && !_acfWarned)
            {
                _acfWarned = true;
                Log.Error("ACF flag set, in violation of frame header.");
            }
            if (qscale != _lastQscale) SetQscale(qscale);

            int m = fieldMb ? 2 : 1;
            for (int n = 0; n < blocks; n++)
            {
                int c = _is444 ? (n >> 1) % 3 : (n & 2) != 0 ? 1 + (n & 1) : 0;
                int last = DecodeBlock(ref gb, c);
                if (last < 0)
                {
                    _block.AsSpan().Clear();
                    return false;
                }
                bool bottom = n >= blocks >> 1, right = (n & 1) != 0 && (_is444 || c == 0);
                var d = c == 0 ? d0 : c == 1 ? d1 : d2;
                (int s, int l) = c == 0 ? (s0, l0) : c == 1 ? (s1, l1) : (s2, l2);
                int at = (x << (c == 0 ? 4 + sampleShift : chromaShift)) + (right ? 8 << sampleShift : 0) + (bottom ? fieldMb ? l : 8 * s : 0);
                PutBlock(last, d[at..], s * m);
            }
        }
        return true;
    }

    protected override void Decode(Packet packet)
    {
        ReadOnlySpan<byte> buf = packet.Data;
        var frame = NewFrame();
        try
        {
            bool firstField = true, ok = true;
            while (true)
            {
                DecodeHeader(frame, buf, firstField);
                if ((Par.Width | Par.Height) != 0 && (_width != Par.Width || _height != Par.Height))
                {
                    Log.Warn($"frame size changed: {Par.Width}x{Par.Height} -> {_width}x{_height}");
                    firstField = true;
                }
                if (Par.PixelFormat != PixelFormat.None && Par.PixelFormat != _format)
                {
                    if (!firstField && _rgb) throw SharpFFException.NotSupported("the fields have different formats");
                    firstField = true;
                }
                if (_width == 0 || _height == 0) throw SharpFFException.InvalidData("invalid picture size");
                (Par.PixelFormat, Par.Width, Par.Height) = (_format, _width, _height);
                if (firstField)
                {
                    // values of the header win over those of the container
                    var (flags, range, primaries, matrix) = (frame.Flags, frame.ColorRange, frame.ColorPrimaries, frame.ColorSpace);
                    frame.AllocVideo(_format, MathUtil.Align(_width, 16), MathUtil.Align(_height, 16), pool: Pictures);
                    (frame.Width, frame.Height, frame.Flags) = (_width, _height, flags);
                    frame.ColorRange = range != ColorRange.Unspecified ? range : Par.ColorRange;
                    frame.ColorPrimaries = primaries != 2 ? primaries : Par.ColorPrimaries;
                    frame.ColorSpace = matrix != 2 ? matrix : Par.ColorSpace;
                    (frame.ColorTransfer, frame.ChromaLocation) = (Par.ColorTransfer, Par.ChromaLocation);
                }
                var data = buf[_dataOffset..];
                for (int row = 0; row < _mbHeight; row++) ok &= DecodeRow(frame, data, row);
                if (!firstField || (frame.Flags & FrameFlags.Interlaced) == 0) break;
                buf = buf[Math.Min(_cid!.CodingUnitSize, buf.Length)..];
                firstField = false;
            }
            if (!ok) throw SharpFFException.InvalidData("lines with errors");
        }
        catch
        {
            Recycle(frame);
            throw;
        }
        frame.IsKey = true;
        frame.PictureType = PictureType.I;
        frame.SampleAspectRatio = Par.SampleAspectRatio = _sar;
        SetTiming(frame, packet);
        Output(frame);
    }
}
