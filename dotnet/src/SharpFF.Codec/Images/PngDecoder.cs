// Port of libavcodec/pngdec.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

internal sealed class PngDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    private const int Ihdr = 1, Plte = 2, Idat = 1, AllImage = 2;
    private const int DisposeBackground = 1, DisposePrevious = 2, BlendOver = 1;
    private const int MaxInflatedChunk = 16 << 20;
    /// <summary>AVFrameSideDataType.</summary>
    internal const int Stereo3d = 2, MasteringDisplay = 11, ContentLight = 14;

    private readonly bool _apng = par.CodecId == CodecId.Apng;
    private readonly ZLibDecoder _inflate = new();
    private readonly Frame _picture = new(), _lastPicture = new();
    private readonly uint[] _palette = new uint[256];
    private readonly byte[] _transparent = new byte[6];
    private Dictionary<string, string> _metadata = [];
    private byte[]? _iccp;
    private string _iccpName = "";
    /// <summary>Not for the first picture: C reads it twice, the first time without its ICC profile to find the parameters of the stream.</summary>
    private bool _colorsSet;
    private bool _haveChrm, _haveSrgb, _haveCicp, _hasTrns, _streamEnd, _subframePacked;
    private readonly uint[] _chrm = new uint[8];
    private int _gamma, _cicpPrimaries, _cicpTrc, _cicpRange, _significantBits;
    private readonly int _maxDamage = options.DiscardDamaged;
    private readonly bool _strict = options.Strict > 0;
    /// <summary>As in C, the light level and the mastering display stay for the pictures that follow.</summary>
    private SideData? _stereo, _light, _mastering;
    private int _hdrState, _picState, _width, _height, _curW, _curH, _xOff, _yOff, _dispose, _blend;
    private int _bitDepth, _colorType, _interlace, _filterType, _channels, _bitsPerPixel, _bpp;
    private int _pass, _y, _rowSize, _passRowSize, _crowSize, _filled;
    private byte[]? _exif;
    private List<Exif.Entry>? _tags;
    private byte[] _buffer = [], _lastRow = [], _tmpRow = [];

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _inflate.Dispose(); _picture.Dispose(); _lastPicture.Dispose(); }
        base.Dispose(disposing);
    }

    protected override void ResetState()
    {
        _picture.Unref();
        _lastPicture.Unref();
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        var f = NewFrame();
        bool ok = false;
        _exif = null;
        try
        {
            if (_apng) DecodeApng(pkt, f); else DecodePng(pkt, f);
            ok = true;
        }
        finally { if (!ok) Recycle(f); }
        SetTiming(f, pkt);
        if (_exif is not null) Exif.Attach(f, _tags, _exif);
        if (_stereo is not null) (f.SideData ??= []).Add(_stereo);
        Output(f);
    }

    private void ClearMetadata()
    {
        _iccp = null;
        _stereo = null;
        _haveChrm = _haveSrgb = _haveCicp = false;
        if (_metadata.Count > 0) _metadata = [];
    }

    private void DecodePng(Packet pkt, Frame p)
    {
        ClearMetadata();
        var gb = new ByteReader(pkt.Data);
        ulong sig = gb.BE64();
        if (sig is not (PngDsp.Signature or PngDsp.MngSignature)) throw SharpFFException.InvalidData($"Invalid PNG signature 0x{sig:X8}");
        _y = _hdrState = _picState = 0;
        _hasTrns = false;
        ResetInflate();
        DecodeCommon(ref gb, p, pkt.IsKey);
        if (_metadata.Count > 0) (p.Metadata, _metadata) = (_metadata, []);
        _lastPicture.MoveFrom(_picture);
    }

    private void DecodeApng(Packet pkt, Frame p)
    {
        ClearMetadata();
        if ((_hdrState & Ihdr) == 0)
        {
            if (Par.ExtraData.Length == 0) throw SharpFFException.InvalidData("APNG without extradata");
            ResetInflate();
            var ex = new ByteReader(Par.ExtraData);
            DecodeCommon(ref ex, null, pkt.IsKey);
        }
        ResetInflate();
        _y = _picState = 0;
        var gb = new ByteReader(pkt.Data);
        DecodeCommon(ref gb, p, pkt.IsKey);
        if ((_picState & AllImage) == 0) Log.Warn("Frame did not contain a complete image");
        if ((_picState & (AllImage | Idat)) == 0) throw SharpFFException.InvalidData("no image data");
        if (_metadata.Count > 0) (p.Metadata, _metadata) = (_metadata, []);
        if (_dispose != DisposePrevious) _lastPicture.MoveFrom(_picture);
        _picture.Unref();
    }

    private void ResetInflate()
    {
        _inflate.Reset();
        _streamEnd = false;
        _filled = 0;
    }

    private void DecodeCommon(ref ByteReader gb, Frame? p, bool key)
    {
        bool decodeNext = false;
        while (true)
        {
            int left = gb.Left;
            if (left <= 0)
            {
                if (_apng)
                {
                    if ((_picState & Idat) == 0) return;
                    break;
                }
                if ((_picState & AllImage) != 0 && !_strict) break;
                throw SharpFFException.InvalidData("PNG: 0 bytes left");
            }
            uint length = gb.BE32();
            if (length > 0x7fffffff || length + 8 > (uint)gb.Left) throw SharpFFException.InvalidData("chunk too big");
            if ((Detect & (ErrorDetection.CrcCheck | ErrorDetection.IgnoreErrors)) != 0)
            {
                var chunk = gb.Rest;
                if ((Crc.Crc32IeeeLe.Update(uint.MaxValue, chunk[..((int)length + 4)]) ^ uint.MaxValue) != System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk[((int)length + 4)..]))
                {
                    Log.Error("CRC mismatch in chunk");
                    if (Explode) throw SharpFFException.InvalidData("CRC mismatch in chunk");
                    gb.Skip((int)length + 8);
                    continue;
                }
            }
            uint tag = gb.BE32();
            var c = new ByteReader(gb.Rest[..(int)length]);
            gb.Skip((int)length + 4);
            switch (tag)
            {
                case 0x49484452: ReadIhdr(ref c); break; // IHDR
                case 0x70485973: ReadPhys(ref c); break; // pHYs
                case 0x6663544C: // fcTL
                    if (!_apng) continue;
                    ReadFctl(ref c);
                    decodeNext = true;
                    break;
                case 0x66644154: // fdAT
                    if (!_apng) continue;
                    if (!decodeNext || c.Left < 4) throw SharpFFException.InvalidData("unexpected fdAT");
                    c.BE32();
                    ReadIdat(ref c, p);
                    break;
                case 0x49444154: // IDAT
                    if (_apng && !decodeNext) continue;
                    ReadIdat(ref c, p);
                    break;
                case 0x504C5445: ReadPlte(ref c); break; // PLTE
                case 0x74524E53: ReadTrns(ref c); break; // tRNS
                case 0x74455874: ReadText(ref c, false); break; // tEXt
                case 0x7A545874: ReadText(ref c, true); break; // zTXt
                case 0x63494350: // cICP
                    _cicpPrimaries = c.U8();
                    _cicpTrc = c.U8();
                    if (c.U8() != 0) Log.Warn("nonzero cICP matrix");
                    _cicpRange = c.U8();
                    _haveCicp = true;
                    break;
                case 0x73524742: _haveSrgb = true; break; // sRGB
                case 0x69434350: ReadIccp(ref c); break; // iCCP
                case 0x6348524D: // cHRM
                    _haveChrm = true;
                    foreach (ref uint v in _chrm.AsSpan()) v = c.BE32();
                    break;
                case 0x73424954: ReadSbit(ref c); break; // sBIT
                case 0x67414D41: // gAMA
                    _gamma = (int)c.BE32();
                    _metadata["gamma"] = $"{_gamma}/100000";
                    break;
                case 0x73544552: // sTER
                    int mode = c.U8();
                    if (mode > 1) { Log.Warn($"Unknown value in sTER chunk ({mode})"); break; }
                    var stereo = new byte[36]; // AVStereo3D: side by side, inverted for mode 0
                    (stereo[0], stereo[4]) = (1, (byte)(1 - mode));
                    _stereo = new(Stereo3d, stereo);
                    break;
                case 0x634C4C69 or 0x634C4C49: // cLLi, cLLI
                    if (c.Left != 8) { Log.Warn($"Invalid cLLI chunk size: {c.Left}"); break; }
                    var light = new byte[8];
                    BinaryPrimitives.WriteUInt32LittleEndian(light, c.BE32() / 10000);
                    BinaryPrimitives.WriteUInt32LittleEndian(light.AsSpan(4), c.BE32() / 10000);
                    _light = new(ContentLight, light);
                    break;
                case 0x6D444376 or 0x6D444356: // mDCv, mDCV
                    if (c.Left != 24) { Log.Warn($"Invalid mDCV chunk size: {c.Left}"); break; }
                    _mastering = ReadMastering(ref c);
                    break;
                case 0x65584966: // eXIf
                    if ((_hdrState & Ihdr) == 0) throw SharpFFException.InvalidData("eXIf before IHDR");
                    _exif = c.Rest.ToArray();
                    break;
                case 0x49454E44: // IEND
                    if ((_picState & AllImage) == 0) Log.Error("IEND without all image");
                    if ((_picState & (AllImage | Idat)) == 0) throw SharpFFException.InvalidData("no image data");
                    goto exit;
            }
        }
    exit:
        if (p is null) throw SharpFFException.InvalidData("image data in APNG extradata");
        int missing = _interlace != 0 ? 100 - 100 * _pass / (PngDsp.Passes - 1) : (int)(100 - 100L * _y / _curH);
        if (missing > _maxDamage) throw SharpFFException.InvalidData("too much of the picture is missing");
        if (!p.HasBuffers) throw SharpFFException.InvalidData("no picture");
        if (_exif is not null && (_tags = Exif.Parse(_exif)) is null) throw SharpFFException.InvalidData("unable to attach EXIF buffer");
        Finish(p, key);
    }

    private void Finish(Frame p, bool key)
    {
        if (_interlace == 0 && _y < _curH)
            for (int y = _y; y < _curH; y++) SubRow(p, y, _rowSize).Clear();
        if (_bitsPerPixel <= 4)
        {
            if (_subframePacked)
                for (int y = 0; y < _curH; y++)
                {
                    var row = p.Row(0, y + _yOff, _xOff + _curW);
                    Unpack(row[.._curW], _curW);
                    if (_xOff != 0) row[.._curW].CopyTo(row[_xOff..]);
                }
            else if (_bitsPerPixel > 1 || _colorType == 3)
                for (int y = 0; y < _height; y++) Unpack(p.Row(0, y, _width), _width);
        }
        if (_colorType == 3 && _apng)
            for (int y = 0; y < _height; y++)
            {
                var row = p.Row(0, y, _width * 4);
                for (int x = _width - 1; x >= 0; x--)
                {
                    uint v = _palette[row[x]];
                    BinaryPrimitives.WriteUInt32LittleEndian(row[(4 * x)..], v & 0xFF00FF00 | v >> 16 & 0xFF | (v & 0xFF) << 16);
                }
            }
        if (_hasTrns && _colorType != 3) ApplyTransparency(p);

        if (_lastPicture.HasBuffers && !key && Par.CodecTag != 0x474E504D && _lastPicture.Width == p.Width && _lastPicture.Height == p.Height && _lastPicture.PixelFormat == p.PixelFormat)
        {
            if (!_apng)
            {
                int ls = (int)Math.Min(PixelFormats.Get(p.PixelFormat).LineSize(_width, 0), (long)_width * _bpp);
                for (int y = 0; y < _height; y++)
                {
                    var row = p.Row(0, y, ls);
                    PngDsp.AddBytes(row, row, _lastPicture.Row(0, y, ls));
                }
            }
            else ApngPFrame(p);
        }
        if (_dispose == DisposeBackground)
        {
            p.CopyDataTo(_picture);
            int bpp = _colorType == 3 ? 4 : _bpp;
            for (int y = 0; y < _curH; y++) _picture.Row(0, y + _yOff, (_xOff + _curW) * bpp)[(_xOff * bpp)..].Clear();
        }
    }

    private void ReadIhdr(ref ByteReader c)
    {
        if (c.Left != 13) throw SharpFFException.InvalidData("invalid IHDR size");
        if ((_picState & Idat) != 0) throw SharpFFException.InvalidData("IHDR after IDAT");
        if ((_hdrState & Ihdr) != 0) throw SharpFFException.InvalidData("Multiple IHDR");
        _width = _curW = (int)c.BE32();
        _height = _curH = (int)c.BE32();
        bool ok = ImageUtil.SizeOk(_width, _height);
        int depth = c.U8();
        if (ok)
        {
            _bitDepth = depth;
            if (depth is 1 or 2 or 4 or 8 or 16)
            {
                _colorType = c.U8();
                ok = c.U8() == 0;
            }
            else ok = false;
            if (!ok) _bitDepth = 8;
        }
        if (!ok)
        {
            _curW = _curH = _width = _height = 0;
            throw SharpFFException.InvalidData("invalid IHDR");
        }
        _filterType = c.U8();
        _interlace = c.U8();
        _hdrState |= Ihdr;
    }

    private void ReadPhys(ref ByteReader c)
    {
        if ((_picState & Idat) != 0) throw SharpFFException.InvalidData("pHYs after IDAT");
        int n = (int)c.BE32(), d = (int)c.BE32();
        Par.SampleAspectRatio = n < 0 || d < 0 ? new(0, 1) : new(n, d);
    }

    private void ReadPlte(ref ByteReader c)
    {
        int len = c.Left;
        if (len % 3 != 0 || len > 768) return;
        for (int i = 0; i < 256; i++) _palette[i] = 0xFF000000u | (i < len / 3 ? c.BE24() : 0);
        _hdrState |= Plte;
    }

    private void ReadTrns(ref ByteReader c)
    {
        int len = c.Left;
        if ((_hdrState & Ihdr) == 0 || (_picState & Idat) != 0) { Log.Error("tRNS misplaced"); return; }
        if (_colorType == 3)
        {
            if (len > 256 || (_hdrState & Plte) == 0) return;
            for (int i = 0; i < len; i++) _palette[i] = _palette[i] & 0xFFFFFF | (uint)c.U8() << 24;
        }
        else if (_colorType is 0 or 2)
        {
            if (len != (_colorType == 0 ? 2 : 6) || _bitDepth == 1) return;
            for (int i = 0; i < len / 2; i++)
            {
                int v = c.BE16() & (1 << _bitDepth) - 1;
                if (_bitDepth > 8) BinaryPrimitives.WriteUInt16BigEndian(_transparent.AsSpan(2 * i), (ushort)v);
                else _transparent[i] = (byte)v;
            }
        }
        else return;
        _hasTrns = true;
    }

    /// <summary>AVMasteringDisplayMetadata: red, green, blue, white point, minimum, maximum and the two flags.</summary>
    private static SideData ReadMastering(ref ByteReader c)
    {
        var m = new byte[88];
        void Put(int i, uint v, uint den)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(8 * i), v);
            BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(8 * i + 4), den);
        }
        for (int i = 0; i < 8; i++) Put(i, (uint)c.BE16(), 50000);
        Put(9, c.BE32(), 10000);
        Put(8, c.BE32(), 10000);
        Put(10, 1, 1);
        return new(MasteringDisplay, m);
    }

    private void ReadSbit(ref ByteReader c)
    {
        if ((_hdrState & Ihdr) == 0) throw SharpFFException.InvalidData("sBIT before IHDR");
        if ((_picState & Idat) != 0) return;
        int ch = (_colorType & 1) != 0 ? 3 : PngDsp.Channels(_colorType), bits = 0;
        if (c.Left < ch) return;
        for (int i = 0; i < ch; i++) bits = Math.Max(bits, c.U8());
        if (bits > 0 && bits <= ((_colorType & 1) != 0 ? 8 : _bitDepth)) _significantBits = bits;
    }

    /// <summary>decode_zbuf.</summary>
    private static byte[] InflateAll(ReadOnlySpan<byte> src)
    {
        using var z = new ZLibDecoder();
        var buf = new byte[Math.Max(256, Math.Min((long)src.Length * 4, 1 << 20))];
        int n = 0;
        while (true)
        {
            var st = z.Decompress(src, buf.AsSpan(n), out int used, out int written);
            n += written;
            src = src[used..];
            if (st == OperationStatus.Done) return buf[..n];
            if (st == OperationStatus.InvalidData || st == OperationStatus.NeedMoreData || (written == 0 && used == 0 && n < buf.Length))
                throw SharpFFException.InvalidData("broken compressed chunk");
            if (n >= MaxInflatedChunk) throw SharpFFException.InvalidData("compressed chunk too large");
            if (n == buf.Length) Array.Resize(ref buf, Math.Min(buf.Length * 2, MaxInflatedChunk));
        }
    }

    /// <summary>decode_text_to_exif: ImageMagick stores EXIF data as "\nexif\n(length)\n(hexadecimal digits)".</summary>
    private static byte[]? TextToExif(ReadOnlySpan<byte> t)
    {
        int p = t.IndexOf((byte)'\n') + 1, digit;
        if (p == 0 || !t[p..].StartsWith("exif"u8)) return null;
        p += 4;
        while (p < t.Length && t[p] is <= 32 or >= 127) p++;
        long size = 0;
        for (; p < t.Length && char.IsAsciiDigit((char)t[p]) && size < int.MaxValue; p++) size = size * 10 + t[p] - '0';
        while (p < t.Length && t[p] is <= 32 or >= 127) p++;
        if (p >= t.Length || size < 10 || t.Length - p < 2 * size) return null;
        p += 12; // "Exif\0\0"
        var d = new byte[size - 6];
        for (int i = 0; i < 2 * d.Length; i++)
        {
            do digit = p < t.Length ? t[p] switch { >= (byte)'0' and <= (byte)'9' and var c => c - '0', >= (byte)'a' and <= (byte)'f' and var c => c - 'a' + 10, _ => -1 } : 0;
            while (p++ < t.Length && digit < 0);
            if (p > t.Length + 1) return null;
            d[i >> 1] |= (byte)(digit << ((~i & 1) << 2));
        }
        return d;
    }

    private void ReadText(ref ByteReader c, bool compressed)
    {
        var d = c.Rest;
        int z = d.IndexOf((byte)0);
        try
        {
            if (z < 0) throw SharpFFException.InvalidData("no keyword");
            var text = d[(z + 1)..];
            if (compressed)
            {
                if (text.Length == 0 || text[0] != 0) throw SharpFFException.InvalidData("bad method");
                text = InflateAll(text[1..]);
            }
            int end = text.IndexOf((byte)0);
            text = end < 0 ? text : text[..end];
            if (d[..z].SequenceEqual("Raw profile type exif"u8) && (_exif = TextToExif(text)) is not null) return;
            _metadata[Encoding.Latin1.GetString(d[..z])] = Encoding.Latin1.GetString(text);
        }
        catch (SharpFFException) { Log.Warn(compressed ? "Broken zTXt chunk" : "Broken tEXt chunk"); }
    }

    private void ReadIccp(ref ByteReader c)
    {
        var name = c.Rest;
        int n = 1;
        while (c.U8() != 0 && n < 81) n++;
        if (n > 80) throw SharpFFException.InvalidData("iCCP with invalid name!");
        if (c.U8() != 0) throw SharpFFException.InvalidData("iCCP with invalid compression!");
        _iccpName = Encoding.Latin1.GetString(name[..(n - 1)]);
        _iccp = InflateAll(c.Rest);
    }

    private void ReadFctl(ref ByteReader c)
    {
        if (c.Left != 26 || (_hdrState & Ihdr) == 0 || (_picState & Idat) != 0) throw SharpFFException.InvalidData("invalid fcTL");
        uint seq = c.BE32();
        int w = (int)c.BE32(), h = (int)c.BE32(), x = (int)c.BE32(), y = (int)c.BE32();
        c.Skip(4);
        int dispose = c.U8(), blend = c.U8();
        if ((seq == 0 && (w != _width || h != _height || x != 0 || y != 0)) || w <= 0 || h <= 0 || x < 0 || y < 0 || w > _width - x || h > _height - y)
            throw SharpFFException.InvalidData("invalid fcTL rectangle");
        if (blend > BlendOver) throw SharpFFException.InvalidData($"Invalid blend_op {blend}");
        if ((seq == 0 || !_lastPicture.HasBuffers) && dispose == DisposePrevious) dispose = DisposeBackground;
        if (blend == BlendOver && !_hasTrns && Par.PixelFormat is PixelFormat.Rgb24 or PixelFormat.Rgb48be or PixelFormat.Gray or PixelFormat.Gray16be or PixelFormat.Monob)
            blend = 0;
        (_curW, _curH, _xOff, _yOff, _dispose, _blend) = (w, h, x, y, dispose, blend);
    }

    private void SetColor(Frame f)
    {
        if (_haveCicp)
        {
            if (_cicpPrimaries < 23) Par.ColorPrimaries = _cicpPrimaries; else Log.Warn("unrecognized cICP primaries");
            if (_cicpTrc < 19) Par.ColorTransfer = _cicpTrc; else Log.Warn("unrecognized cICP transfer");
            if (_cicpRange == 0) Par.ColorRange = ColorRange.Mpeg;
            else if (_cicpRange != 1) Par.ColorRange = ColorRange.Unspecified;
        }
        else if (_iccp is not null && _colorsSet) { }
        else if (_haveSrgb) (Par.ColorPrimaries, Par.ColorTransfer) = (1, 13);
        else if (_haveChrm)
        {
            int prim = PrimariesFromChrm(_chrm);
            if (prim != 2) Par.ColorPrimaries = prim; else Log.Warn("unknown cHRM primaries");
        }
        if (_iccp is not null)
        {
            if (!_haveCicp) (f.SideData ??= []).Add(new(15, _iccp) { Name = _iccpName }); // AV_FRAME_DATA_ICC_PROFILE
            _metadata.Remove("gamma");
        }
        if (_haveSrgb || _haveCicp) _metadata.Remove("gamma");
        else if (_gamma != 0 && (_iccp is null || !_colorsSet))
            Par.ColorTransfer = _gamma switch
            {
                > 45355 and < 45555 => 4,
                > 35614 and < 35814 => 5,
                > 38362 and < 38562 => 17,
                > 99900 and < 100100 => 8,
                _ => Par.ColorTransfer,
            };
        Par.ColorSpace = 0;
        if (!_haveCicp || _cicpRange == 1) Par.ColorRange = ColorRange.Jpeg;
        _colorsSet = true;
        if (!_hasTrns && _significantBits > 0) Par.BitsPerRawSample = _significantBits;
        ImageUtil.SetProps(f, Par);
        if (_light is not null) (f.SideData ??= []).Add(_light);
        if (_mastering is not null) (f.SideData ??= []).Add(_mastering);
        if (_colorType is 4 or 6) f.AlphaMode = Par.AlphaMode = 2; // straight
    }

    /// <summary>av_csp_primaries_id_from_desc on 1/100000 units: {id, wp, r, g, b}.</summary>
    private static int PrimariesFromChrm(ReadOnlySpan<uint> v)
    {
        var t = ChrmTable;
        for (int k = 0; k < t.Length; k += 9)
        {
            double delta = 0;
            for (int i = 0; i < 8; i++) delta += Math.Abs((int)v[i] - (t[k] == 10 && i < 2 ? 100000 / 3.0 : t[k + 1 + i]));
            if (delta < 100) return t[k];
        }
        return 2;
    }

    /// <summary>White point and primaries for the cHRM chunk; empty when unknown.</summary>
    public static ReadOnlySpan<int> Chromaticities(int primaries)
    {
        if (primaries == 7) primaries = 6;
        var t = ChrmTable;
        for (int k = 0; k < t.Length; k += 9) if (t[k] == primaries) return t.Slice(k + 1, 8);
        return default;
    }

    private static ReadOnlySpan<int> ChrmTable =>
        [
            1, 31270, 32900, 64000, 33000, 30000, 60000, 15000, 6000,
            4, 31000, 31600, 67000, 33000, 21000, 71000, 14000, 8000,
            5, 31270, 32900, 64000, 33000, 29000, 60000, 15000, 6000,
            6, 31270, 32900, 63000, 34000, 31000, 59500, 15500, 7000,
            8, 31000, 31600, 68100, 31900, 24300, 69200, 14500, 4900,
            9, 31270, 32900, 70800, 29200, 17000, 79700, 13100, 4600,
            10, 33333, 33333, 100000, 0, 0, 100000, 0, 0,
            11, 31400, 35100, 68000, 32000, 26500, 69000, 15000, 6000,
            12, 31270, 32900, 68000, 32000, 26500, 69000, 15000, 6000,
            22, 31270, 32900, 63000, 34000, 29500, 60500, 15500, 7700,
        ];

    private void ReadIdat(ref ByteReader c, Frame? p)
    {
        if (p is null) throw SharpFFException.InvalidData("IDAT in extradata");
        if ((_hdrState & Ihdr) == 0) throw SharpFFException.InvalidData("IDAT without IHDR");
        if ((_picState & Idat) == 0) StartPicture(p);
        _picState |= Idat;
        Inflate(c.Rest, p);
    }

    private void StartPicture(Frame p)
    {
        ImageUtil.SetDimensions(Par, _width, _height);
        _channels = PngDsp.Channels(_colorType);
        _bitsPerPixel = _bitDepth * _channels;
        _bpp = (_bitsPerPixel + 7) >> 3;
        _rowSize = checked((int)(((long)_curW * _bitsPerPixel + 7) >> 3));
        _subframePacked = _apng && _bitsPerPixel <= 4;
        var fmt = (_colorType, _bitDepth) switch
        {
            (2, 2 or 4 or 8) => PixelFormat.Rgb24,
            (6, 2 or 4 or 8) => PixelFormat.Rgba,
            (0, 2 or 4 or 8) => PixelFormat.Gray,
            (0, 16) => PixelFormat.Gray16be,
            (2, 16) => PixelFormat.Rgb48be,
            (6, 16) => PixelFormat.Rgba64be,
            (3, <= 8) => _apng ? PixelFormat.Rgba : PixelFormat.Pal8,
            (_, 1) when _channels == 1 && !_apng => PixelFormat.Monob,
            (4, 8) => PixelFormat.Ya8,
            (4, 16) => PixelFormat.Ya16be,
            _ => throw SharpFFException.NotSupported($"Bit depth {_bitDepth} color type {_colorType}"),
        };
        if (_hasTrns && _colorType != 3)
        {
            fmt = fmt switch
            {
                PixelFormat.Rgb24 => PixelFormat.Rgba,
                PixelFormat.Rgb48be => PixelFormat.Rgba64be,
                PixelFormat.Gray => PixelFormat.Ya8,
                PixelFormat.Gray16be => PixelFormat.Ya16be,
                _ => throw SharpFFException.InvalidData($"bit depth {_bitDepth} and color type {_colorType} with TRNS"),
            };
            _bpp += _bitDepth > 8 ? 2 : 1;
        }
        Par.PixelFormat = fmt;
        _picture.Unref();
        if (_dispose == DisposePrevious) ImageUtil.GetBuffer(p, Par, Pictures);
        else
        {
            ImageUtil.GetBuffer(_picture, Par, Pictures);
            if (_dispose == DisposeBackground) ImageUtil.GetBuffer(p, Par, Pictures); else p.Ref(_picture);
        }
        ImageUtil.SetIntra(p);
        if (_interlace != 0) p.Flags |= FrameFlags.Interlaced;
        SetColor(p);
        if (_interlace == 0) _crowSize = _rowSize + 1;
        else
        {
            _pass = 0;
            _passRowSize = PngDsp.PassRowSize(0, _bitsPerPixel, _curW);
            _crowSize = _passRowSize + 1;
            p.Data(0).Clear();
        }
        if (fmt == PixelFormat.Pal8) ImageUtil.WritePalette(_palette, p.Row(1, 0, 1024));
        if (_lastRow.Length < _rowSize + 16) (_lastRow, _tmpRow) = (new byte[_rowSize + 16], new byte[_rowSize + 16]);
        else _lastRow.AsSpan().Clear();
        int want = Math.Max(_rowSize + 1, 32768);
        if (_buffer.Length < want) _buffer = new byte[want];
        _filled = 0;
    }

    private Span<byte> SubRow(Frame p, int y, int bytes)
    {
        int x = _subframePacked ? 0 : _xOff * ((_bitsPerPixel + 7) >> 3);
        return p.Row(0, y + _yOff, x + bytes)[x..];
    }

    private void Inflate(ReadOnlySpan<byte> src, Frame p)
    {
        while (src.Length > 0 && !_streamEnd)
        {
            var st = _inflate.Decompress(src, _buffer.AsSpan(_filled), out int used, out int written);
            src = src[used..];
            _filled += written;
            int pos = 0;
            while (_filled - pos >= _crowSize)
            {
                if ((_picState & AllImage) != 0) { pos = _filled; break; }
                int n = _crowSize;
                var crow = _buffer.AsSpan(pos, n);
                if (_interlace == 0) HandleRow(p, crow); else HandleInterlacedRow(p, crow);
                pos += n;
            }
            if (pos != 0)
            {
                _buffer.AsSpan(pos, _filled - pos).CopyTo(_buffer);
                _filled -= pos;
            }
            if (st == OperationStatus.InvalidData) throw SharpFFException.InvalidData("PNG: inflate returned an error"); // after the complete rows before it
            if (st == OperationStatus.Done) _streamEnd = true;
            else if (used == 0 && written == 0) break;
        }
    }

    private void HandleRow(Frame p, ReadOnlySpan<byte> crow)
    {
        int bpp = (_bitsPerPixel + 7) >> 3;
        var row = SubRow(p, _y, _rowSize);
        ReadOnlySpan<byte> last = _y == 0 ? _lastRow.AsSpan(0, _rowSize) : SubRow(p, _y - 1, _rowSize);
        PngDsp.FilterRow(row, crow[0], crow[1..], last, bpp);
        if (_filterType == 64 && _y > 0) Deloco(SubRow(p, _y - 1, _rowSize));
        if (++_y != _curH) return;
        _picState |= AllImage;
        if (_filterType == 64) Deloco(row);
    }

    private void Deloco(Span<byte> d)
    {
        int step = _colorType == 6 ? 4 : 3;
        if (_bitDepth == 16)
        {
            // C adds in native (little-endian) order on the big-endian samples
            int n = d.Length / 2;
            for (int i = 0; i < n - 2; i += step)
            {
                ushort g = BinaryPrimitives.ReadUInt16LittleEndian(d[(2 * i + 2)..]);
                var r = d.Slice(2 * i, 2);
                BinaryPrimitives.WriteUInt16LittleEndian(r, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(r) + g));
                r = d.Slice(2 * i + 4, 2);
                BinaryPrimitives.WriteUInt16LittleEndian(r, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(r) + g));
            }
            return;
        }
        for (int i = 0; i < d.Length - 2; i += step)
        {
            byte g = d[i + 1];
            d[i] += g;
            d[i + 2] += g;
        }
    }

    private void HandleInterlacedRow(Frame p, ReadOnlySpan<byte> crow)
    {
        bool got = false;
        while (true)
        {
            if ((PngDsp.PassYMask[_pass] << (_y & 7) & 0x80) != 0)
            {
                if (got) return;
                PngDsp.FilterRow(_tmpRow.AsSpan(0, _passRowSize), crow[0], crow[1..], _lastRow.AsSpan(0, _passRowSize), (_bitsPerPixel + 7) >> 3);
                (_lastRow, _tmpRow) = (_tmpRow, _lastRow);
                got = true;
            }
            if ((PngDsp.PassDspYMask[_pass] << (_y & 7) & 0x80) != 0) PutInterlaced(SubRow(p, _y, _rowSize), _lastRow);
            if (++_y != _curH) continue;
            _lastRow.AsSpan(0, _rowSize).Clear();
            do
            {
                if (_pass == PngDsp.Passes - 1) { _picState |= AllImage; return; }
                _pass++;
                _y = 0;
                _passRowSize = PngDsp.PassRowSize(_pass, _bitsPerPixel, _curW);
                _crowSize = _passRowSize + 1;
            } while (_passRowSize == 0);
        }
    }

    private void PutInterlaced(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        int mask = PngDsp.PassMask[_pass], dspMask = PngDsp.PassDspMask[_pass], bits = _bitsPerPixel, w = _curW;
        if (bits < 8)
        {
            int perByte = 8 / bits, vmask = (1 << bits) - 1, sx = 0;
            for (int x = 0; x < w; x++)
            {
                int j = x & 7;
                if ((dspMask << j & 0x80) != 0)
                {
                    int v = src[sx / perByte] >> (8 - bits - bits * (sx % perByte)) & vmask, sh = 8 - bits - bits * (x % perByte);
                    ref byte d = ref dst[x / perByte];
                    d = (byte)(d & ~(vmask << sh) | v << sh);
                }
                if ((mask << j & 0x80) != 0) sx++;
            }
            return;
        }
        int bpp = bits >> 3;
        if (mask == 0xff) { src[..(w * bpp)].CopyTo(dst); return; }
        for (int x = 0, s = 0, d = 0; x < w; x++, d += bpp)
        {
            int j = x & 7;
            if ((dspMask << j & 0x80) != 0) src.Slice(s, bpp).CopyTo(dst.Slice(d, bpp));
            if ((mask << j & 0x80) != 0) s += bpp;
        }
    }

    /// <summary>unpack_small_row.</summary>
    private void Unpack(Span<byte> d, int width)
    {
        bool pal = _colorType == 3;
        switch (_bitsPerPixel)
        {
            case 1 when pal:
                for (int x = width - 1; x >= 0; x--) d[x] = (byte)(d[x >> 3] >> (7 - (x & 7)) & 1);
                break;
            case 2:
                int m2 = pal ? 1 : 0x55;
                for (int x = width - 1; x >= 0; x--) d[x] = (byte)((d[x >> 2] >> (6 - 2 * (x & 3)) & 3) * m2);
                break;
            case 4:
                int m4 = pal ? 1 : 0x11;
                for (int x = width - 1; x >= 0; x--) d[x] = (byte)((d[x >> 1] >> (4 - 4 * (x & 1)) & 15) * m4);
                break;
        }
    }

    private void ApplyTransparency(Frame p)
    {
        int byteDepth = _bitDepth > 8 ? 2 : 1, raw = _bpp - byteDepth;
        ReadOnlySpan<byte> t = _transparent.AsSpan(0, raw);
        for (int y = 0; y < _height; y++)
        {
            var row = p.Row(0, y, _width * _bpp);
            if (raw == 1)
            {
                for (int x = _width - 1; x >= 0; x--)
                {
                    byte v = row[x];
                    row[2 * x + 1] = (byte)(v == t[0] ? 0 : 255);
                    row[2 * x] = v;
                }
            }
            else if (raw == 3)
            {
                uint tc = (uint)(t[0] | t[1] << 8 | t[2] << 16);
                for (int x = _width - 1; x >= 0; x--)
                {
                    var s = row.Slice(3 * x, 3);
                    uint v = (uint)(s[0] | s[1] << 8 | s[2] << 16);
                    BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(4 * x, 4), v == tc ? v : v | 0xFF000000);
                }
            }
            else
                for (int x = _width - 1; x >= 0; x--)
                {
                    var px = row.Slice(_bpp * x, _bpp);
                    row.Slice(raw * x, raw).CopyTo(px);
                    px[raw..].Fill((byte)(px[..raw].SequenceEqual(t) ? 0 : 255));
                }
        }
    }

    private void ApngPFrame(Frame p)
    {
        int bpp = _colorType == 3 ? 4 : _bpp;
        if (_blend == BlendOver && p.PixelFormat is not (PixelFormat.Rgba or PixelFormat.Ya8))
            throw SharpFFException.NotSupported($"Blending with pixel format {PixelFormats.Get(p.PixelFormat).Name}");
        int w = p.Width * bpp, x0 = _xOff * bpp, x1 = x0 + _curW * bpp;
        for (int y = 0; y < p.Height; y++)
        {
            var d = p.Row(0, y, w);
            ReadOnlySpan<byte> s = _lastPicture.Row(0, y, w);
            if (y < _yOff || y >= _yOff + _curH) { s.CopyTo(d); continue; }
            s[..x0].CopyTo(d);
            s[x1..].CopyTo(d[x1..]);
            if (_blend == BlendOver) Blend(d[x0..x1], s[x0..x1], bpp);
        }
    }

    private static int Div255(int x) => ((x + 128) * 257) >> 16;

    private static void Blend(Span<byte> fg, ReadOnlySpan<byte> bg, int bpp)
    {
        for (int i = 0; i <= fg.Length - bpp; i += bpp)
        {
            var f = fg.Slice(i, bpp);
            int fa = f[^1];
            if (fa == 255) continue;
            var b = bg.Slice(i, bpp);
            if (fa == 0) { b.CopyTo(f); continue; }
            int ba = b[^1], oa = (byte)(fa + Div255((255 - fa) * ba));
            for (int k = 0; k < bpp - 1; k++)
                f[k] = (byte)(oa == 0 ? 0 : ba == 255 ? Div255(fa * f[k] + (255 - fa) * b[k]) : (255 * fa * f[k] + (255 - fa) * ba * b[k]) / (255 * oa));
            f[^1] = (byte)oa;
        }
    }
}
