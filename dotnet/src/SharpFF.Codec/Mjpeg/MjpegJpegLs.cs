// Port of the JPEG-LS parts of libavcodec/mjpegdec.c and of libavcodec/mxpegdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

/// <summary>The parts that only JPEG-LS and MxPEG have.</summary>
internal sealed partial class MjpegDecoder
{
    private bool _ls;
    private int _forcePal8, _paletteIndex;
    private readonly JpegLsLineDecoder _lines = new();
    /// <summary>The coding parameters of an LSE segment, 0 for the default.</summary>
    private int _lsMaxValue, _lsT1, _lsT2, _lsT3, _lsReset;
    /// <summary>The colour transform of HP, from an APP8 segment.</summary>
    private int _lsTransform;
    /// <summary>How many lines the scans of the packet had, to limit the work.</summary>
    private int _lsDecodedLines;

    /// <summary>ff_jpegls_decode_lse; true when the packet has to be decoded again for a palette.</summary>
    private bool DecodeLse()
    {
        var r = new ByteReader(Rest);
        try { return DecodeLse(ref r); }
        finally { _pos += r.Position; }
    }

    private bool DecodeLse(ref ByteReader r)
    {
        int length = r.BE16(), id = r.U8();
        switch (id)
        {
            case 1:
                if (length < 13) throw SharpFFException.InvalidData("JPEG-LS: damaged LSE segment");
                (_lsMaxValue, _lsT1, _lsT2, _lsT3, _lsReset) = (r.BE16(), r.BE16(), r.BE16(), r.BE16(), r.BE16());
                return false;
            case 2: _paletteIndex = 0; break;
            case 3: break;
            case 4: throw SharpFFException.NotSupported("JPEG-LS: oversize image");
            default: throw SharpFFException.InvalidData($"JPEG-LS: invalid id {id}");
        }
        r.Skip(1); // the table id
        int size = r.U8();
        if (length < 5) throw SharpFFException.InvalidData("JPEG-LS: damaged LSE segment");
        if (size is < 1 or > 4) throw SharpFFException.NotSupported($"JPEG-LS: palette entries of {size} bytes");
        int last = _lsMaxValue == 0 ? 255 : 5 + size * (_lsMaxValue + 1) < 65535 ? _lsMaxValue : 65530 / size - 1;
        if (last >= 256) throw SharpFFException.NotSupported("JPEG-LS: >8bit palette");
        last = Math.Min(last, (length - 5) / size + _paletteIndex);
        if (_paletteIndex > last) throw SharpFFException.InvalidData("JPEG-LS: damaged palette");
        if (!_gotPicture || Par.PixelFormat is not (PixelFormat.Gray or PixelFormat.Pal8) || _pic!.PixelFormat is not (PixelFormat.Gray or PixelFormat.Pal8)) return false;

        int shift = 0;
        if (Par.BitsPerRawSample is > 0 and < 8)
        {
            last = Math.Min(last, (1 << Par.BitsPerRawSample) - 1);
            shift = 8 - Par.BitsPerRawSample;
        }
        _forcePal8++;
        if (_pic.PixelFormat == PixelFormat.Gray)
        {
            if (_forcePal8 > 1) throw SharpFFException.InvalidData("JPEG-LS: palette of a gray picture");
            return true;
        }
        var palette = _pic.Row(1, 0);
        for (; _paletteIndex <= last; _paletteIndex++)
        {
            uint color = 0;
            for (int i = 0; i < size; i++) color = color << 8 | r.U8();
            if (size < 4) color |= 0xFF000000;
            BinaryPrimitives.WriteUInt32LittleEndian(palette[(4 * (byte)(_paletteIndex << shift))..], color);
        }
        return false;
    }

    /// <summary>ff_jpegls_decode_picture: one component, or all of them line by line.</summary>
    private void LsScan()
    {
        const int MaxComponents = 4;
        if (_lsDecodedLines > _height * 2L * MaxComponents) throw SharpFFException.InvalidData("JPEG-LS: too many scans");
        var lines = _lines;
        (lines.Near, lines.Bits) = (_ss, Math.Max(_bits, 2));
        (lines.MaxValue, lines.T1, lines.T2, lines.T3, lines.ResetCount) = (_lsMaxValue, _lsT1, _lsT2, _lsT3, _lsReset);
        lines.SetDefaults();
        if (!lines.ParametersAreValid) throw SharpFFException.InvalidData("JPEG-LS: invalid parameters");
        int shift = _al + (_bits <= 8 ? 8 : 16) - _bits;
        if (shift >= 16 || _se == 0 && _curScan > _components) throw SharpFFException.InvalidData("JPEG-LS: invalid scan");
        if (_se > 1) throw SharpFFException.NotSupported("JPEG-LS: sample interleaved images");

        int stride = _components > 1 ? 3 : 1, width = _width * stride;
        int first = _se == 0 ? Math.Clamp(_curScan - 1, 0, stride - 1) : 0, last = _se == 0 ? first : stride - 1;
        bool complete = DecodeLines(first, last, width, stride, out int count);
        _lsDecodedLines += count;
        if (_lsTransform != 0 && _components == 3 && _bits <= 8)
            for (int y = 0; y < count; y++) UndoColorTransform(_pic!.Row(0, y, width)[first..], _lsTransform);
        if (shift != 0)
            for (int y = 0; y < count; y++) ShiftLine(y, first, width, _se == 0 ? stride : 1, shift);
        if (!complete) throw SharpFFException.InvalidData("JPEG-LS: damaged data");
    }

    /// <summary>False if the data is damaged after some lines.</summary>
    private bool DecodeLines(int firstComponent, int lastComponent, int width, int stride, out int y)
    {
        int bytes = width * (_bits <= 8 ? 1 : 2), beforeRestart = 0;
        ReadOnlySpan<byte> zero = _lsZero.Length >= bytes ? _lsZero : _lsZero = new byte[bytes], above = zero;
        Span<int> aboveLeft = stackalloc int[3];
        aboveLeft.Clear();
        if (_se == 1) _pic!.Row(0, 0, bytes).Clear();
        for (y = 0; y < _height; y++)
        {
            if (beforeRestart == 0)
            {
                UnescapeLs();
                _lines.Reset();
                aboveLeft.Clear();
                above = zero;
                beforeRestart = _restartInterval != 0 ? _restartInterval : -1;
            }
            beforeRestart--;
            var line = _pic!.Row(0, y, bytes);
            for (int c = firstComponent; c <= lastComponent; c++)
            {
                if (!_lines.DecodeLine(above[c..], line[c..], aboveLeft[c], width, stride, c)) return false;
                aboveLeft[c] = _bits <= 8 ? above[c] : BinaryPrimitives.ReadUInt16LittleEndian(above);
            }
            above = line;
        }
        return true;
    }

    private byte[] _lsZero = [];

    /// <summary>ff_mjpeg_unescape_sos: removes the stuffed bits; a byte behind 0xFF has only seven. Restart markers are consumed.</summary>
    private void UnescapeLs()
    {
        var src = Rest;
        if (_lines.Data.Length < src.Length + JpegLsLineDecoder.Padding + 8) _lines.Data = new byte[src.Length + src.Length / 8 + JpegLsLineDecoder.Padding + 8];
        Span<byte> dst = _lines.Data;
        int bits = 0, from = 0, p = 0;
        dst[0] = 0;
        while (true)
        {
            int i = src[p..].IndexOf((byte)0xFF);
            if (i < 0 || p + i + 1 == src.Length)
            {
                p = src.Length;
                AppendBits(dst, ref bits, src[from..]);
                break;
            }
            p += i + 1;
            AppendBits(dst, ref bits, src[from..p]);
            int x = src[p++];
            while (x == 0xFF && p < src.Length) x = src[p++];
            from = p;
            if ((x & 0x80) == 0)
            {
                AppendBits(dst, ref bits, [(byte)(x << 1)]);
                bits--;
                continue;
            }
            bits -= 8; // the 0xFF belongs to a marker
            dst[bits >> 3] &= (byte)(0xFF00 >> (bits & 7));
            if (x is < 0xD0 or > 0xD7) p -= 2;
            break;
        }
        int size = bits + 7 >> 3;
        dst.Slice(size, JpegLsLineDecoder.Padding).Clear();
        _lines.DataBits = 8 * size;
        _pos += p;
    }

    /// <summary>The bits after the end in the last byte are 0 before and afterwards.</summary>
    private static void AppendBits(Span<byte> dst, ref int bits, ReadOnlySpan<byte> src)
    {
        dst = dst[(bits >> 3)..];
        int shift = bits & 7;
        bits += 8 * src.Length;
        if (shift == 0)
        {
            src.CopyTo(dst);
            dst[src.Length] = 0;
            return;
        }
        ulong before = (ulong)dst[0] << 56;
        for (; src.Length >= 8; src = src[8..], dst = dst[8..])
        {
            ulong v = BinaryPrimitives.ReadUInt64BigEndian(src);
            BinaryPrimitives.WriteUInt64BigEndian(dst, before | v >> shift);
            before = v << 64 - shift;
        }
        dst[0] = (byte)(before >> 56);
        for (int i = 0; i < src.Length; i++)
        {
            dst[i] |= (byte)(src[i] >> shift);
            dst[i + 1] = (byte)(src[i] << 8 - shift);
        }
    }

    /// <summary>The colour transforms of HP.</summary>
    private static void UndoColorTransform(Span<byte> line, int transform)
    {
        for (; line.Length > 2; line = line[3..])
        {
            int a = line[0], b = line[1], c = line[2];
            switch (transform)
            {
                case 1:
                    line[0] = (byte)(a + b + 128);
                    line[2] = (byte)(c + b + 128);
                    break;
                case 2:
                    line[0] = (byte)(a + b + 128);
                    line[2] = (byte)(c + (line[0] + b >> 1) + 128);
                    break;
                case 3:
                    int g = a - (c + b >> 2) + 64;
                    (line[0], line[1], line[2]) = ((byte)(c + g + 128), (byte)g, (byte)(b + g + 128));
                    break;
                case 4:
                    line[0] = (byte)Math.Clamp(a - (359 * (c - 128) + 490 >> 8), 0, 255);
                    line[1] = (byte)Math.Clamp(a - (88 * (b - 128) - 183 * (c - 128) + 30 >> 8), 0, 255);
                    line[2] = (byte)Math.Clamp(a + (454 * (b - 128) + 574 >> 8), 0, 255);
                    break;
            }
        }
    }

    /// <summary>The point transform, and samples of fewer bits than the format has.</summary>
    private void ShiftLine(int y, int first, int width, int stride, int shift)
    {
        if (_bits <= 8)
        {
            var line = _pic!.Row(0, y, width);
            for (int x = first; x < line.Length; x += stride) line[x] <<= shift;
            return;
        }
        for (var line = _pic!.Row(0, y, 2 * width); line.Length >= 2; line = line[2..])
            BinaryPrimitives.WriteUInt16LittleEndian(line, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(line) << shift));
    }

    private PixelFormat LsFormat(int nb)
    {
        _ = ChooseFormat(nb); // the check of the sampling factors
        Array.Clear(_upscaleH);
        Array.Clear(_upscaleV);
        if (nb == 3) return PixelFormat.Rgb24;
        if (nb != 1) throw SharpFFException.NotSupported($"Unsupported number of components {nb}");
        if (_bits > 8) return PixelFormat.Gray16le;
        return _paletteIndex != 0 || _forcePal8 != 0 ? PixelFormat.Pal8 : PixelFormat.Gray;
    }

    // ---------------------------------------------------------------- MxPEG

    private Frame? _mxReference;
    private byte[] _mxMask = [], _mxComplete = [];
    private int _mxWidth, _mxHeight, _mxSof;
    private bool _mxPeg, _mxHasMask, _mxUseMask, _mxHasFrame;

    /// <summary>mxpeg_decode_frame; true when there is a picture to show.</summary>
    private bool DecodeMxPeg()
    {
        bool decoded = false;
        _gotPicture = _mxHasMask = false;
        _mxSof = _mxSof != 0 ? 1 : 0;
        _pos = 0;
        while (_pos < _packet.Length)
        {
            int code = FindMarker(_packet.Span, ref _pos);
            if (code < 0 || code == 0xD9 || code == 0xD8 && _gotPicture) break;
            var rest = Rest;
            int len = rest.Length < 2 ? 0 : Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(rest), rest.Length);
            switch (code)
            {
                case >= 0xE0 and <= 0xEF: _pos += len; break;
                case 0xDB: DecodeDqt(); break;
                case 0xC4: DecodeDht(); break;
                case 0xFE:
                    if (len > 14 && len == BinaryPrimitives.ReadUInt16BigEndian(rest) && Is(rest[2..], "MXM"u8)) DecodeMxm(rest[2..len]);
                    _pos += len;
                    break;
                case 0xC0:
                    if (_mxSof > 1) throw SharpFFException.InvalidData("Multiple SOF in a frame");
                    int had = _mxSof;
                    _mxSof = 0;
                    DecodeSof();
                    if (_interlaced) throw SharpFFException.InvalidData("Interlaced mode not supported in MxPEG");
                    _mxSof = had + 1;
                    break;
                case 0xDA:
                    if (_mxSof == 0) { Log.Warn("Can not process SOS without SOF data, skipping"); break; }
                    if (!_gotPicture)
                    {
                        if (_firstPicture || !_mxHasMask) { Log.Warn("First picture has no SOF or non-key frame has no MXM, skipping"); break; }
                        StartPicture();
                        _pic!.PictureType = PictureType.P;
                        _pic.Flags &= ~FrameFlags.Key;
                    }
                    else ImageUtil.SetIntra(_pic!);
                    if (_mxHasMask)
                    {
                        if ((_width + 15) >> 4 != _mxWidth || (_height + 15) >> 4 != _mxHeight) { Log.Error("Picture dimensions stored in SOF and MXM mismatch"); break; }
                        if (_mxReference is { PlaneCount: > 0 } r && (r.Width != _pic!.Width || r.Height != _pic.Height || r.PixelFormat != _pic.PixelFormat)) { Log.Error("Reference mismatching"); break; }
                    }
                    _mxUseMask = _mxHasMask;
                    try { DecodeSos(); }
                    catch (SharpFFException e) when (!Explode) { Log.Error(e.Message); }
                    decoded = true;
                    break;
            }
        }
        if (!_gotPicture || !decoded) return false;
        (_mxReference ??= new()).Unref();
        _mxReference.Ref(_pic!);
        if (_mxHasFrame) return true;
        _mxHasFrame = !_mxHasMask;
        return _mxHasFrame;
    }

    private void DecodeMxm(ReadOnlySpan<byte> d)
    {
        (_mxWidth, _mxHeight) = (BinaryPrimitives.ReadUInt16LittleEndian(d[4..]), BinaryPrimitives.ReadUInt16LittleEndian(d[6..]));
        long size = (uint)(_mxWidth * _mxHeight + 7) >> 3;
        if (size > d.Length - 12) throw SharpFFException.InvalidData("MXM bitmask is not complete");
        if (_mxMask.Length != size) (_mxMask, _mxComplete) = (new byte[size], new byte[size]);
        d.Slice(12, (int)size).CopyTo(_mxMask);
        _mxHasMask = true;
        if (_mxHasFrame) return;
        int all = 0xFF;
        for (int i = 0; i < _mxMask.Length; i++) all &= _mxComplete[i] |= _mxMask[i];
        _mxHasFrame = all == 0xFF;
    }

    private static void CopyBlock(Span<byte> dst, ReadOnlySpan<byte> src, int stride)
    {
        for (int y = 0; y < 8; y++) src.Slice(y * stride, 8).CopyTo(dst[(y * stride)..]);
    }
}
