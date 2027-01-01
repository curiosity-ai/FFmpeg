// Port of libavcodec/tiff.c (LGPL-2.1-or-later), without LZMA. DNG and Bayer images are in TiffDng.cs, GeoTIFF keys in TiffGeo.cs.
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

internal sealed partial class TiffDecoder(CodecParameters par, CodecOptions o) : ImageDecoder(par, o)
{
    private const int WhiteIsZero = 0, BlackIsZero = 1, Separated = 5, YCbCr = 6, LinearRaw = 34892, Cfa = 32803;
    private const int Raw = 1, Lzw = 5, Jpeg = 6, NewJpeg = 7, AdobeDeflate = 8, PackBits = 0x8005, Deflate = 0x80B2, Lzma = 0x886D;
    private static ReadOnlySpan<byte> TypeSizes => [0, 1, 100, 2, 4, 8, 1, 1, 2, 4, 8, 4, 8, 4];

    /// <summary>GetByteContext: reads beyond the end give 0 and seeks are clamped.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data, bool le)
    {
        private readonly ReadOnlySpan<byte> _d = data;
        public readonly ReadOnlySpan<byte> Data => _d;
        private readonly bool _le = le;
        public int Pos;
        public readonly int Left => _d.Length - Pos;
        public void Seek(uint pos) => Pos = (int)Math.Min(pos, (uint)_d.Length);

        private ReadOnlySpan<byte> Take(int n)
        {
            if (Left < n) { Pos = _d.Length; return default; }
            Pos += n;
            return _d.Slice(Pos - n, n);
        }

        public uint U8() => Take(1) is { Length: 1 } s ? s[0] : 0u;
        public uint U16() => Take(2) is { Length: 2 } s ? _le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s) : 0u;
        public uint U32() => Take(4) is { Length: 4 } s ? _le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s) : 0u;
        public double Double() => Take(8) is { Length: 8 } s ? _le ? BinaryPrimitives.ReadDoubleLittleEndian(s) : BinaryPrimitives.ReadDoubleBigEndian(s) : 0;
        public uint Get(uint type) => type switch { 1 => U8(), 3 => U16(), 4 => U32(), _ => uint.MaxValue };
    }

    private readonly bool _getThumbnail = o.GetBool("thumbnail", 0) != 0, _getSub = o.GetBool("subimage", 0) != 0;
    private readonly uint _getPage = (uint)o.GetInt("page", 0, 0, 65535);
    private bool _le, _planar, _thumbnail, _tiled, _paletteSet, _isJpeg;
    private int _width, _height, _bpp, _bppCount, _photometric, _compression, _fillOrder, _faxOptions, _predictor;
    private int _strips, _rps, _tileW, _tileH;
    private uint _stripSizesPos, _stripSize, _stripPos, _stripOffset, _offsetType, _sizeType, _lastTag, _subIfd, _page;
    private uint _tileCounts, _tileOffsets;
    private readonly uint[] _res = new uint[4], _palette = new uint[256];
    private readonly int[] _sub = [1, 1];
    private byte[] _line = [], _strip = [], _five = [], _inverted = [];
    private readonly LzwDecoder _lzw = new();
    private readonly FaxDecoder _fax = new();

    protected override bool DecodeImage(Packet pkt, Frame f)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        _tags = null;
        _iccs = null;
        _dng = _useMatrix = false;
        if (d.Length < 8 || d[0] != d[1] || d[0] != 'I' && d[0] != 'M') throw SharpFFException.InvalidData("Invalid TIFF header");
        _le = d[0] == 'I';
        var gb = new Reader(d, _le) { Pos = 2 };
        if (gb.U16() != 42) throw SharpFFException.InvalidData("Invalid TIFF header");
        uint off = gb.U32(), lastOff = 0;
        CheckIfd(off, d.Length);
        while (true)
        {
            ReadIfd(ref gb, off);
            if (_getThumbnail && !_thumbnail) { Log.Write(LogLevel.Info, "No embedded thumbnail present"); return false; }
            bool retrySub = _subIfd != 0 && (_getSub || !_getThumbnail && _thumbnail), retryPage = _getPage != 0 && _page + 1 < _getPage;
            if (!retrySub && !retryPage) break;
            off = retryPage ? gb.U32() : _subIfd;
            if (off == 0) throw SharpFFException.InvalidData("Requested entry not found");
            if (off <= lastOff) throw SharpFFException.InvalidData("non increasing IFD offset");
            lastOff = off;
            CheckIfd(off, d.Length);
            _subIfd = 0;
        }

        AddGeoTags();
        if (_dng) PrepareDng();
        if (!_tiled && _stripPos == 0 && _stripOffset == 0) throw SharpFFException.InvalidData("Image data is missing");
        bool strips = _stripPos != 0 || _strips != 0 || _stripOffset != 0 || _rps != 0 || _offsetType != 0 || _sizeType != 0 || _stripSize != 0 || _stripSizesPos != 0;
        if ((_tiled || _tileCounts != 0 || _tileOffsets != 0 || _tileW != 0 || _tileH != 0) && strips && !(_tiled && _dng))
            throw SharpFFException.InvalidData("Tiled TIFF is not allowed to strip");
        InitImage(f);
        if (_dng && _tiled)
        {
            if (strips) PrepareStrips(d);
            DecodeTiles(d, f);
        }
        else
        {
            if (!strips) throw SharpFFException.NotSupported("tiled TIFF"); // C outputs an unset picture
            if (_compression == Jpeg || _compression == NewJpeg && !_dng) throw SharpFFException.NotSupported("JPEG in TIFF"); // same here
            DecodeStrips(d, f);
            ScaleWhite(f);
        }
        if (_iccs is not null) (f.SideData ??= []).AddRange(_iccs);
        f.Metadata = _tags;
        if (!(_dng && _tiled)) Exif.Attach(f, Exif.Parse(d));
        return true;
    }

    private static void CheckIfd(uint off, int size)
    {
        if (off >= uint.MaxValue - 14 || (uint)size < off + 14) throw SharpFFException.InvalidData("IFD offset is greater than image size");
    }

    // ---------------------------------------------------------------- tags

    private void ReadIfd(ref Reader gb, uint off)
    {
        _thumbnail = _tiled = _isJpeg = false;
        _geo = [];
        ResetDng();
        (_bpp, _bppCount, _photometric, _compression, _fillOrder, _page, _lastTag) = (1, 1, -1, Raw, 0, 0, 0);
        _stripSizesPos = _stripPos = 0;
        gb.Seek(off);
        int entries = (int)gb.U16();
        if (gb.Left < entries * 12) throw SharpFFException.InvalidData("TIFF directory is truncated");
        for (int i = 0; i < entries; i++) ReadTag(ref gb);
    }

    private static int Positive(uint v) => v <= int.MaxValue ? (int)v : throw SharpFFException.InvalidData("TIFF value out of range");

    private void ReadTag(ref Reader gb)
    {
        uint tag = gb.U16(), type = gb.U16(), count = gb.U32();
        int next = gb.Pos + 4;
        if (type == 0 || type >= TypeSizes.Length) { gb.Seek((uint)next); return; }
        if (count > 4 || TypeSizes[(int)type] * count > 4 && type != 2) gb.Seek(gb.U32());
        if (tag <= _lastTag) throw SharpFFException.InvalidData("TIFF tags are not sorted");
        if (tag != 0x117) _lastTag = tag;
        uint off = (uint)gb.Pos, value = 0, den = 1;
        if (count == 1)
            switch (type)
            {
                case 1 or 3 or 4: value = gb.Get(type); break;
                case 5:
                    value = gb.U32();
                    den = gb.U32();
                    if (den == 0) den = 1;
                    break;
                case 2: break;
                default: value = uint.MaxValue; break;
            }
        ApplyTag(ref gb, tag, type, count, off, value, den);
        if ((uint)_bpp > 128)
        {
            _bpp = 0;
            throw SharpFFException.InvalidData("This format is not supported (bits per pixel)");
        }
        gb.Seek((uint)next);
    }

    private void ApplyTag(ref Reader gb, uint tag, uint type, uint count, uint off, uint value, uint den)
    {
        switch (tag)
        {
            case 0xFE: _thumbnail = value != 0; break;
            case 0x100: _width = Positive(value); break;
            case 0x101: _height = Positive(value); break;
            case 0x102:
                if (count is > 5 or 0) throw SharpFFException.InvalidData("This format is not supported (components)");
                _bppCount = (int)count;
                if (count == 1) _bpp = (int)value;
                else if (type is 1 or 3 or 4)
                {
                    if (gb.Left < TypeSizes[(int)type] * count) throw SharpFFException.InvalidData("TIFF tag is truncated");
                    _bpp = 0;
                    for (uint i = 0; i < count; i++) _bpp += (int)gb.Get(type);
                }
                else _bpp = -1;
                break;
            case 0x115:
                if (count != 1 || value is > 5 or 0) throw SharpFFException.InvalidData("Invalid samples per pixel");
                if (_bppCount == 1) _bpp *= (int)value;
                _bppCount = (int)value;
                break;
            case 0x103:
                _compression = (int)value;
                _predictor = 0;
                if (value is Jpeg or NewJpeg) _isJpeg = true;
                if (value is 3 or 4) _faxOptions = 0;
                if (value is not (>= 1 and <= 8 or PackBits or Deflate or Lzma)) throw SharpFFException.InvalidData($"Unknown compression method {value}");
                break;
            case 0x116:
                if (value == 0 || type == 4 && value == uint.MaxValue) value = (uint)_height;
                _rps = (int)Math.Min(value, (uint)_height);
                break;
            case 0x111:
                if (count == 1) { _stripPos = 0; _stripOffset = (uint)Positive(value); }
                else _stripPos = off;
                _strips = (int)count;
                if (_strips == _bppCount) _rps = _height;
                _offsetType = type;
                break;
            case 0x117:
                if (count == 1) { _stripSizesPos = 0; _stripSize = (uint)Positive(value); }
                else _stripSizesPos = off;
                _strips = (int)count;
                _sizeType = type;
                break;
            case 0x11A or 0x11B: SetAspect(tag == 0x11B ? 2 : 0, value, den); break;
            case 0x144: _tileOffsets = off; _tiled = true; break;
            case 0x145: _tileCounts = off; break;
            case 0x143: _tileH = Positive(value); break;
            case 0x142: _tileW = Positive(value); break;
            case 0x13D: _predictor = Positive(value); break;
            case 0x14A:
                if (count == 1) _subIfd = value; else if (count > 1) _subIfd = gb.U32();
                break;
            case 0x123 or 0xC618: ReadLut(ref gb, type, count); break;
            case 0xC61A: ReadBlackLevel(ref gb, type, count, value, den); break;
            case 0xC61D: _whiteLevel = value; break;
            case 0x828D:
                if (count != 2 || gb.Get(type) != 2 && gb.Get(type) != 2) throw SharpFFException.InvalidData("CFA Pattern dimensions are not 2x2");
                break;
            case 0x828E:
                (_bayer, _pattern) = (true, 0);
                for (int i = 0; i < 4; i++) _pattern |= (gb.Get(type) & 255) << 8 * i;
                break;
            case 0xC612 when count == 4: _dng = true; break;
            case 0xC627 when type == 5:
                for (int i = 0; i < 3; i++) _analogBalance[i] = Unsigned(ref gb);
                break;
            case 0xC629 when type == 5: ReadAsShotWhite(ref gb); break;
            case 0xC621 or 0xC622:
                ReadMatrix(ref gb, _colorMatrix);
                _useMatrix = true;
                break;
            case 0xC623 or 0xC624: ReadMatrix(ref gb, _calibration); break;
            case 0xC763 or 0xC764 or 0xC772 or 0xC789 or 0xC7A1: _dng = true; break;
            case 0x830E: AddTag(ref gb, "ModelPixelScaleTag", type, count); break;
            case 0x8480: AddTag(ref gb, "ModelTransformationTag", type, count); break;
            case 0x8482: AddTag(ref gb, "ModelTiepointTag", type, count); break;
            case 0x87AF: ReadGeoDirectory(ref gb, type, count); break;
            case 0x87B0 or 0x87B1: ReadGeoValues(ref gb, (int)tag, count); break;
            case 0x8773:
                if ((uint)(gb.Data.Length - off) < count) throw SharpFFException.InvalidData("ICC profile outside of the file");
                (_iccs ??= []).Add(new SideData(15, gb.Data.Slice((int)off, (int)count).ToArray()));
                break;
            case 0x106:
                if (value is not (<= 3 or Separated or YCbCr or Cfa or LinearRaw)) throw SharpFFException.InvalidData($"PhotometricInterpretation {value}");
                _photometric = (int)value;
                break;
            case 0x10A: _fillOrder = value == 2 ? 1 : 0; break;
            case 0x140: ReadPalette(ref gb, type, count); break;
            case 0x11C: _planar = value == 2; break;
            case 0x212:
                if (count != 2) throw SharpFFException.InvalidData("subsample count invalid");
                for (int i = 0; i < 2; i++)
                {
                    _sub[i] = (int)gb.Get(type);
                    if (_sub[i] <= 0) { _sub[i] = 1; throw SharpFFException.InvalidData("subsampling is invalid"); }
                }
                break;
            case 0x124 when _compression == FaxDecoder.G3: _faxOptions = Positive(value); break;
            case 0x125 when _compression == FaxDecoder.G4: _faxOptions = Positive(value); break;
            case 0x129:
                var again = gb;
                if (AddTag(ref gb, "page_number", type, count, " / ")) _page = again.U16();
                break;
            case 0x10D: AddTag(ref gb, "document_name", type, count); break;
            case 0x10E: AddTag(ref gb, "description", type, count); break;
            case 0x10F: AddTag(ref gb, "make", type, count); break;
            case 0x110: AddTag(ref gb, "model", type, count); break;
            case 0x11D: AddTag(ref gb, "page_name", type, count); break;
            case 0x131: AddTag(ref gb, "software", type, count); break;
            case 0x132: AddTag(ref gb, "date", type, count); break;
            case 0x13B: AddTag(ref gb, "artist", type, count); break;
            case 0x13C: AddTag(ref gb, "computer", type, count); break;
            case 0x8298: AddTag(ref gb, "copyright", type, count); break;
            default:
                if (Explode && !KnownTags.Contains((ushort)tag)) throw SharpFFException.InvalidData($"Unknown or unsupported tag {tag}/0x{tag:X}");
                break;
        }
    }

    private Dictionary<string, string>? _tags;
    private List<SideData>? _iccs;

    /// <summary>add_metadata; false for an invalid tag, which C ignores after a message.</summary>
    private bool AddTag(ref Reader gb, string name, uint type, uint count, string? separator = null)
    {
        if (type is not (2 or 3 or 12) || count > int.MaxValue / 8 || type != 2 && count == 0 || (uint)gb.Left < count * (type == 2 ? 1 : TypeSizes[(int)type]))
        {
            Log.Error($"Invalid metadata tag {name}");
            return false;
        }
        var sb = new System.Text.StringBuilder();
        if (type == 2)
        {
            sb.Append(Text(gb.Data.Slice(gb.Pos, (int)count)));
            gb.Pos += (int)count;
        }
        else
        {
            int columns = type == 12 ? 4 : 8;
            for (uint i = 0; i < count; i++)
            {
                sb.Append(separator is not null ? i > 0 ? separator : "" : i % columns != 0 ? ", " : count > columns ? "\n" : "");
                if (type == 12) sb.Append(Exif.ShortReal(gb.Double()));
                else sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"{gb.U16(),5}");
            }
        }
        (_tags ??= [])[name] = sb.ToString();
        return true;
    }

    /// <summary>The tags with a case in tiff_decode_tag.</summary>
    private static ReadOnlySpan<ushort> KnownTags =>
    [
        0xfe, 0x100, 0x101, 0x102, 0x103, 0x106, 0x10a, 0x10d, 0x10e, 0x10f, 0x110, 0x111, 0x115, 0x116, 0x117, 0x11a, 0x11b, 0x11c, 0x11d, 0x123,
        0x124, 0x125, 0x129, 0x131, 0x132, 0x13b, 0x13c, 0x13d, 0x140, 0x142, 0x143, 0x144, 0x145, 0x14a, 0x212, 0x828d, 0x828e, 0x8298, 0x830e,
        0x8480, 0x8482, 0x8773, 0x87af, 0x87b0, 0x87b1, 0xc612, 0xc618, 0xc61a, 0xc61d, 0xc621, 0xc622, 0xc623, 0xc624, 0xc627, 0xc628, 0xc629,
        0xc763, 0xc764, 0xc772, 0xc789, 0xc7a1,
    ];

    private void ReadPalette(ref Reader gb, uint type, uint count)
    {
        uint n = count / 3, size = TypeSizes[(int)type];
        if (n > 256 || (uint)gb.Left < n * size * 3) throw SharpFFException.InvalidData("invalid TIFF palette");
        int shift = (int)(size - 1) << 3;
        if (shift > 31) throw SharpFFException.InvalidData("TIFF palette shift is out of range");
        Reader r = gb, g = gb, b = gb;
        g.Pos += (int)(n * size);
        b.Pos += (int)(n * size * 2);
        for (uint i = 0; i < n; i++)
            _palette[i] = 0xFF000000 | r.Get(type) >> shift << 16 | g.Get(type) >> shift << 8 | b.Get(type) >> shift;
        _paletteSet = true;
    }

    /// <summary>set_sar.</summary>
    private void SetAspect(int at, uint num, uint den)
    {
        (_res[at], _res[at + 1]) = (num, den);
        if (_res[0] == 0 || _res[1] == 0 || _res[2] == 0 || _res[3] == 0) return;
        ulong n = _res[2] * (ulong)_res[1], d = _res[0] * (ulong)_res[3];
        if (n > long.MaxValue || d > long.MaxValue) { n >>= 1; d >>= 1; }
        var sar = Rational.Reduce((long)n, (long)d);
        Par.SampleAspectRatio = sar.Den == 0 ? new Rational(0, 1) : sar;
    }

    // ---------------------------------------------------------------- picture

    private void InitImage(Frame f)
    {
        if (_bpp > 128 || _bppCount >= 10) throw SharpFFException.InvalidData("Unsupported image parameters");
        bool gray = false, le = _le;
        PixelFormat Pick(PixelFormat l, PixelFormat b) => le ? l : b;
        int key = (_planar ? 10000 : 0) + _bpp * 10 + _bppCount;
        Par.PixelFormat = _bayer ? BayerFormat() : key switch
        {
            11 when !_paletteSet => PixelFormat.Monob,
            11 or 21 or 41 => PixelFormat.Pal8,
            81 => _paletteSet ? PixelFormat.Pal8 : PixelFormat.Gray,
            121 => PixelFormat.Gray12le,
            243 when _photometric == YCbCr => (_sub[0], _sub[1]) switch
            {
                (1, 1) => PixelFormat.Yuv444p, (2, 1) => PixelFormat.Yuv422p, (4, 1) => PixelFormat.Yuv411p,
                (1, 2) => PixelFormat.Yuv440p, (2, 2) => PixelFormat.Yuv420p, (4, 4) => PixelFormat.Yuv410p,
                _ => throw SharpFFException.NotSupported("Unsupported YCbCr subsampling"),
            },
            243 => PixelFormat.Rgb24,
            161 => Pick(PixelFormat.Gray16le, PixelFormat.Gray16be),
            162 => PixelFormat.Ya8,
            322 => Pick(PixelFormat.Ya16le, PixelFormat.Ya16be),
            324 => _photometric == Separated ? PixelFormat.Rgb0 : PixelFormat.Rgba,
            405 when _photometric == Separated => PixelFormat.Rgba,
            483 => Pick(PixelFormat.Rgb48le, PixelFormat.Rgb48be),
            644 => Pick(PixelFormat.Rgba64le, PixelFormat.Rgba64be),
            10243 => PixelFormat.Gbrp,
            10324 => PixelFormat.Gbrap,
            10483 => Pick(PixelFormat.Gbrp16le, PixelFormat.Gbrp16be),
            10644 => Pick(PixelFormat.Gbrap16le, PixelFormat.Gbrap16be),
            963 => Pick(PixelFormat.Rgbf32le, PixelFormat.Rgbf32be),
            1284 => Pick(PixelFormat.Rgbaf32le, PixelFormat.Rgbaf32be),
            10963 => Pick(PixelFormat.Gbrpf32le, PixelFormat.Gbrpf32be),
            11284 => Pick(PixelFormat.Gbrapf32le, PixelFormat.Gbrapf32be),
            _ => throw SharpFFException.InvalidData($"This format is not supported (bpp={_bpp}, bppcount={_bppCount})"),
        };
        gray = Par.PixelFormat == PixelFormat.Pal8 && !_paletteSet;
        if (_photometric == YCbCr && !IsYuv) throw SharpFFException.InvalidData("Unsupported YCbCr variant");
        ImageUtil.SetDimensions(Par, _width, _height);
        ImageUtil.GetBuffer(f, Par, Pictures);
        if (_photometric is LinearRaw or Cfa) f.ColorTransfer = 8;
        else if (_photometric == BlackIsZero) f.ColorTransfer = 4;
        if (Par.PixelFormat != PixelFormat.Pal8) return;
        Span<uint> pal = stackalloc uint[256];
        pal.Clear();
        if (gray)
            for (int i = 0; i < 1 << _bpp; i++) pal[i] = 0xFF000000 | (uint)(i * 255 / ((1 << _bpp) - 1) * 0x010101);
        else _palette.CopyTo(pal);
        ImageUtil.WritePalette(pal, f.Row(1, 0, 1024));
    }

    private bool IsYuv => _photometric == YCbCr && Par.PixelFormat is PixelFormat.Yuv444p or PixelFormat.Yuv422p or PixelFormat.Yuv411p or PixelFormat.Yuv440p or PixelFormat.Yuv420p or PixelFormat.Yuv410p;

    private void PrepareStrips(ReadOnlySpan<byte> d)
    {
        if (_strips == 1 && _stripSize == 0) _stripSize = (uint)d.Length - _stripOffset;
        if (_stripSizesPos >= (uint)d.Length || _stripPos >= (uint)d.Length) throw SharpFFException.InvalidData("invalid TIFF strip table");
        if (_rps <= 0 || _rps % _sub[1] != 0) throw SharpFFException.InvalidData($"rps {_rps} invalid");
    }

    private void DecodeStrips(ReadOnlySpan<byte> d, Frame f)
    {
        PrepareStrips(d);
        if (_predictor == 2 && _photometric == YCbCr) throw SharpFFException.NotSupported("predictor == 2 with YUV");
        var sizes = new Reader(d, _le) { Pos = (int)_stripSizesPos };
        var offsets = new Reader(d, _le) { Pos = (int)_stripPos };
        int width = (int)(((long)_width * _bpp + 7) >> 3), planes = 1;
        if (_planar) { width /= _bppCount; planes = _bppCount; }
        bool five = _photometric == Separated && _bpp == 40;
        for (int plane = 0; plane < planes; plane++)
        {
            int target = planes < 3 || plane == 3 ? plane : (plane + 2) % 3; // stored R, G, B; the planes are G, B, R
            if (five)
            {
                if (_five.Length < width * _height) _five = new byte[width * _height];
                _five.AsSpan(0, width * _height).Clear();
            }
            uint remaining = (uint)d.Length;
            int y = 0;
            for (; y < _height; y += _rps)
            {
                uint size = _stripSizesPos != 0 ? sizes.Get(_sizeType) : _stripSize, off = _stripPos != 0 ? offsets.Get(_offsetType) : _stripOffset;
                if (off > (uint)d.Length || size > (uint)d.Length - off || size > remaining) throw SharpFFException.InvalidData("Invalid strip size/offset");
                remaining -= size;
                if (Unpack(f, target, d.Slice((int)off, (int)size), y, Math.Min(_rps, _height - y), width)) continue;
                if (Explode) throw SharpFFException.InvalidData("damaged TIFF strip");
                Log.Error("damaged TIFF strip"); // the rest of the plane stays as it is
                break;
            }
            int decoded = Math.Min(y, _height);
            for (int i = 0; i < _height; i++)
            {
                var row = five ? _five.AsSpan(i * width, width) : IsYuv ? default : f.Row(target, i, Par.PixelFormat switch { PixelFormat.Pal8 => _width, PixelFormat.Gray12le => _width * 2, _ => width });
                if (i < decoded)
                {
                    if (_predictor == 2) Undiff(row);
                    else if (_predictor == 3 && Par.PixelFormat is PixelFormat.Rgbf32le or PixelFormat.Rgbaf32le or PixelFormat.Rgbf32be or PixelFormat.Rgbaf32be) UndiffFloat(row);
                }
                if (_photometric == WhiteIsZero)
                {
                    int c = Par.PixelFormat == PixelFormat.Pal8 ? (1 << _bpp) - 1 : 255;
                    foreach (ref byte v in row) v = (byte)(c - v);
                }
                else if (_photometric == Separated) FromCmyk(row, f.Row(target, i, Par.PixelFormat == PixelFormat.Rgba ? _width * 4 : width));
            }
        }
    }

    private static Span<byte> Buffer(ref byte[] buf, int size)
    {
        if (buf.Length < size) buf = new byte[size];
        return buf.AsSpan(0, size);
    }

    private static void Reverse(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int v = src[i];
            v = (v & 0x55) << 1 | v >> 1 & 0x55;
            v = (v & 0x33) << 2 | v >> 2 & 0x33;
            dst[i] = (byte)(v << 4 | v >> 4);
        }
    }

    /// <summary>tiff_unpack_strip; false for damaged data.</summary>
    private bool Unpack(Frame f, int plane, ReadOnlySpan<byte> src, int y, int lines, int width)
    {
        if (src.IsEmpty) return false;
        bool yuv = IsYuv, gray12 = Par.PixelFormat == PixelFormat.Gray12le;
        int step = yuv ? _sub[1] : 1, rows = (lines + step - 1) / step;
        if (yuv) width = ((_width - 1) / _sub[0] + 1) * (_sub[0] * _sub[1] + 2);
        if (_fillOrder != 0 && _compression is not (Raw or PackBits))
        {
            var inv = Buffer(ref _inverted, src.Length);
            Reverse(src, inv);
            src = inv;
        }
        if (_dng && _compression == NewJpeg)
        {
            if (_strips > 1 || !_bayer) return false;
            try { DecodeJpeg(f, src[..(int)Math.Min(_stripSize, (uint)src.Length)], 0, 0, _width, _height); }
            catch (SharpFFException e) { Log.Error(e.Message); return false; }
            return true;
        }
        if (_dng && _compression is not (Lzw or AdobeDeflate or Deflate or FaxDecoder.Rle or FaxDecoder.G3 or FaxDecoder.G4) && (yuv || gray12)) return false;
        int have;
        ReadOnlySpan<byte> data;
        bool complete;
        switch (_compression)
        {
            case Raw:
                have = Math.Min(rows, width == 0 ? 0 : src.Length / width);
                complete = have == rows;
                for (int i = 0; i < have; i++)
                {
                    var s = src.Slice(i * width, width);
                    if (_fillOrder != 0)
                    {
                        var r = Buffer(ref _line, width);
                        Reverse(s, r);
                        if (yuv || gray12) Emit(f, plane, y + i * step, r);
                        else r.CopyTo(Target(f, plane, y + i, width)); // neither palette expansion nor unpacking in C
                    }
                    else if (_bayer && _bpp is 10 or 12 or 14) UnpackBayer(s, f.Row(0, y + i, 2 * _width));
                    else Emit(f, plane, y + i * step, s);
                    if (_dng) BlitRaw(Target(f, plane, y + i, _bayer && _bpp > 8 ? 2 * _width : width), y + i, width);
                }
                return complete;
            case Lzw:
                var dst = Buffer(ref _strip, checked(width * rows));
                int got = _lzw.Decode(src, 8, true, dst), rest = got % width;
                have = got / width;
                data = dst;
                complete = have == rows;
                // C decodes into the picture, where the start of a line stays
                if (rest != 0 && !yuv && !gray12) dst.Slice(have * width, rest).CopyTo(Target(f, plane, y + have, width));
                break;
            case AdobeDeflate or Deflate:
                dst = Buffer(ref _strip, checked(width * rows));
                if (!Inflate(src, dst)) return false;
                data = dst;
                have = rows;
                complete = true;
                break;
            case FaxDecoder.Rle or FaxDecoder.G3 or FaxDecoder.G4:
                if (yuv || gray12) return false;
                return UnpackFax(f, plane, src, y, lines);
            case PackBits:
                return UnpackBits(f, plane, src, y, rows, step, width);
            default:
                throw SharpFFException.NotSupported($"TIFF compression {_compression}");
        }
        for (int i = 0; i < have; i++) Emit(f, plane, y + i * step, data.Slice(i * width, width));
        return complete;
    }

    private Span<byte> Target(Frame f, int plane, int y, int n) => _bpp == 40 ? _five.AsSpan(y * n, n) : f.Row(plane, y, n);

    /// <summary>horizontal_fill, unpack_yuv and unpack_gray.</summary>
    private void Emit(Frame f, int plane, int y, ReadOnlySpan<byte> src)
    {
        if (IsYuv)
        {
            int sw = _sub[0], sh = _sub[1], w = (_width - 1) / sw + 1;
            var u = f.Row(1, y / sh, w);
            var v = f.Row(2, y / sh, w);
            int unit = sw * sh + 2;
            for (int j = 0; j < sh; j++)
            {
                if (y + j >= _height) break;
                var row = f.Row(0, y + j, _width);
                // C stores clamped samples one after another, so the last one of a column or row wins
                for (int i = 0, x = 0; i < w; i++)
                    for (int k = 0; k < sw; k++, x++)
                        row[Math.Min(x, _width - 1)] = src[i * unit + LastRow(y, j, sh) * sw + k];
            }
            for (int i = 0; i < w; i++) (u[i], v[i]) = (src[i * unit + unit - 2], src[i * unit + unit - 1]);
            return;
        }
        if (Par.PixelFormat == PixelFormat.Gray12le)
        {
            var row = f.Row(0, y, _width * 2);
            for (int x = 0; x < _width; x++)
            {
                int at = x * 3 / 2, v = (x & 1) == 0 ? src[at] << 4 | src[at + 1] >> 4 : (src[at] & 15) << 8 | src[at + 1];
                BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(2 * x, 2), (ushort)v);
            }
            return;
        }
        if (_bpp < 8 && Par.PixelFormat == PixelFormat.Pal8) Expand(src, f.Row(plane, y, _width));
        else src.CopyTo(Target(f, plane, y, src.Length));
    }

    private int LastRow(int y, int j, int sh) => y + j == _height - 1 ? sh - 1 : j;

    private void Expand(ReadOnlySpan<byte> src, Span<byte> row)
    {
        int bits = _bpp, per = 8 / bits, mask = (1 << bits) - 1;
        for (int x = 0, i = 0; x < row.Length; i++)
        {
            int v = src[i];
            for (int s = 8 - bits, end = Math.Min(x + per, row.Length); x < end; x++, s -= bits) row[x] = (byte)(v >> s & mask);
        }
    }

    private static bool Inflate(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        using var z = new ZLibDecoder();
        while (!dst.IsEmpty)
        {
            var st = z.Decompress(src, dst, out int used, out int written);
            src = src[used..];
            dst = dst[written..];
            if (st == OperationStatus.InvalidData || st != OperationStatus.DestinationTooSmall && !dst.IsEmpty) return false;
            if (used == 0 && written == 0) return dst.IsEmpty;
        }
        return true;
    }

    private bool UnpackFax(Frame f, int plane, ReadOnlySpan<byte> src, int y, int lines)
    {
        int stride = (_width + 7) >> 3;
        var dst = Buffer(ref _strip, checked(stride * lines));
        dst.Clear();
        bool ok = _fax.Decode(src, dst, stride, _width, lines, _compression, _faxOptions);
        for (int i = 0; i < lines; i++)
        {
            var s = dst.Slice(i * stride, stride);
            if (Par.PixelFormat == PixelFormat.Pal8 && _bpp == 1) Expand(s, f.Row(plane, y + i, _width));
            else s.CopyTo(f.Row(plane, y + i, stride));
        }
        return ok;
    }

    private bool UnpackBits(Frame f, int plane, ReadOnlySpan<byte> src, int y, int rows, int step, int width)
    {
        var line = Buffer(ref _line, width);
        int pos = 0;
        for (int i = 0; i < rows; i++)
        {
            for (int n = 0; n < width;)
            {
                if (src.Length - pos < 2) return false;
                int code = src[pos++];
                if (_fillOrder != 0) { Span<byte> r = [0]; Reverse([(byte)code], r); code = r[0]; }
                if (code < 128)
                {
                    code++;
                    if (n + code > width || src.Length - pos < code) return false;
                    src.Slice(pos, code).CopyTo(line[n..]);
                    pos += code;
                    n += code;
                }
                else if (code != 128)
                {
                    code = 257 - code;
                    if (n + code > width) return false;
                    line.Slice(n, code).Fill(src[pos++]);
                    n += code;
                }
            }
            if (_fillOrder != 0 && Par.PixelFormat != PixelFormat.Pal8) Reverse(line, line);
            Emit(f, plane, y + i * step, line);
            if (_fillOrder != 0 && Par.PixelFormat == PixelFormat.Pal8)
            {
                var row = f.Row(plane, y + i, Math.Min(width, _width)); // C reverses the expanded pixels
                Reverse(row, row);
            }
        }
        return true;
    }

    // ---------------------------------------------------------------- predictors and colours

    private void Undiff(Span<byte> row)
    {
        int step = _bpp >> 3;
        if (_planar) step = Math.Max(step / _bppCount, 1);
        if (step == 0) return;
        bool wide = Par.PixelFormat is PixelFormat.Rgb48le or PixelFormat.Rgba64le or PixelFormat.Gray16le or PixelFormat.Ya16le or PixelFormat.Gbrp16le or PixelFormat.Gbrap16le
            or PixelFormat.Rgb48be or PixelFormat.Rgba64be or PixelFormat.Gray16be or PixelFormat.Ya16be or PixelFormat.Gbrp16be or PixelFormat.Gbrap16be;
        int size = Math.Min(_width * step, row.Length);
        row = row[..size];
        if (!wide)
        {
            if (step == 3)
            {
                byte a = 0, b = 0, c = 0;
                for (int i = 0; i + 2 < row.Length; i += 3)
                {
                    var p = row.Slice(i, 3);
                    p[2] = c += p[2];
                    p[1] = b += p[1];
                    p[0] = a += p[0];
                }
            }
            else for (int i = step; i < row.Length; i++) row[i] += row[i - step];
            return;
        }
        if (_le)
            for (int i = step; i + 1 < row.Length; i += 2)
                BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(i, 2), (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i, 2)) + BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i - step, 2))));
        else
            for (int i = step; i + 1 < row.Length; i += 2)
                BinaryPrimitives.WriteUInt16BigEndian(row.Slice(i, 2), (ushort)(BinaryPrimitives.ReadUInt16BigEndian(row.Slice(i, 2)) + BinaryPrimitives.ReadUInt16BigEndian(row.Slice(i - step, 2))));
    }

    /// <summary>Floating point predictor of TIFF Technical Note 3: bytes of equal significance are grouped and differenced.</summary>
    private void UndiffFloat(Span<byte> row)
    {
        int channels = _bppCount, group = _width * channels;
        var tmp = Buffer(ref _line, row.Length);
        row[..channels].CopyTo(tmp);
        for (int i = channels; i < row.Length; i++) tmp[i] = (byte)(row[i] + tmp[i - channels]);
        ReadOnlySpan<byte> a = tmp.Slice(0, group), b = tmp.Slice(group, group), c = tmp.Slice(2 * group, group), d = tmp.Slice(3 * group, group);
        if (_le)
            for (int i = 0; i < a.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(row.Slice(4 * i, 4), a[i] << 24 | b[i] << 16 | c[i] << 8 | d[i]);
        else
            for (int i = 0; i < a.Length; i++) BinaryPrimitives.WriteInt32BigEndian(row.Slice(4 * i, 4), a[i] << 24 | b[i] << 16 | c[i] << 8 | d[i]);
    }

    private void FromCmyk(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (Par.PixelFormat is PixelFormat.Rgb0 or PixelFormat.Rgba)
        {
            bool alpha = Par.PixelFormat == PixelFormat.Rgba;
            int step = alpha ? 5 : 4;
            if (alpha && _bpp != 40) return;
            for (int x = 0; x < _width; x++)
            {
                var s = src.Slice(step * x, step);
                int k = 255 - s[3], r = (255 - s[0]) * k, g = (255 - s[1]) * k, b = (255 - s[2]) * k, a = alpha ? s[4] : 255;
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(4 * x, 4), r * 257 >> 16 | g * 257 >> 16 << 8 | b * 257 >> 16 << 16 | a << 24);
            }
        }
        else if (Par.PixelFormat == PixelFormat.Rgba64be)
        {
            for (int x = 0; x < _width; x++)
            {
                var p = dst.Slice(8 * x, 8);
                ulong k = 65535u - BinaryPrimitives.ReadUInt16BigEndian(p[6..]);
                for (int c = 0; c < 6; c += 2)
                    BinaryPrimitives.WriteUInt16BigEndian(p[c..], (ushort)((65535u - BinaryPrimitives.ReadUInt16BigEndian(p[c..])) * k * 65537 >> 32));
                BinaryPrimitives.WriteUInt16BigEndian(p[6..], 65535);
            }
        }
    }
}
