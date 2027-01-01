// Port of the DNG and Bayer part of libavcodec/tiff.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

internal sealed partial class TiffDecoder
{
    private static ReadOnlySpan<float> D65White => [0.950456f, 1f, 1.088754f];
    private static ReadOnlySpan<float> Xyz2Rgb => [0.412453f, 0.357580f, 0.180423f, 0.212671f, 0.715160f, 0.072169f, 0.019334f, 0.119193f, 0.950227f];

    private bool _dng, _bayer, _useMatrix;
    private uint _whiteLevel, _pattern;
    private readonly float[] _analogBalance = new float[3], _asShotWhite = new float[3], _colorMatrix = new float[9], _calibration = new float[9];
    private readonly float[] _premultiply = new float[4], _blackLevel = new float[4], _scale = new float[4];
    private ushort[] _lut = [];
    private Mjpeg.MjpegDecoder? _jpeg;
    private Packet? _jpegPacket;

    protected override void Dispose(bool disposing)
    {
        _jpeg?.Dispose();
        _jpegPacket?.Dispose();
        base.Dispose(disposing);
    }

    private void ResetDng()
    {
        (_bayer, _whiteLevel) = (false, 0);
        _lut = [];
        _blackLevel.AsSpan().Clear();
        _analogBalance.AsSpan().Fill(1);
        _asShotWhite.AsSpan().Fill(1);
        _premultiply.AsSpan().Fill(1);
        for (int i = 0; i < 9; i++) _calibration[i] = i % 4 == 0 ? 1 : 0;
    }

    private static float Unsigned(ref Reader gb)
    {
        uint num = gb.U32(), den = gb.U32();
        return num / (float)(den == 0 ? 1 : den);
    }

    private static float Signed(ref Reader gb)
    {
        int num = (int)gb.U32(), den = (int)gb.U32();
        return num / (float)(den == 0 ? 1 : den);
    }

    private void ReadLut(ref Reader gb, uint type, uint count)
    {
        if (count is < 1 or > 65536) throw SharpFFException.InvalidData("invalid TIFF response curve");
        _lut = new ushort[65536];
        for (int i = 0; i < _lut.Length; i++) _lut[i] = i < count ? (ushort)gb.Get(type) : (ushort)i;
        _whiteLevel = _lut[count - 1];
    }

    private void ReadBlackLevel(ref Reader gb, uint type, uint count, uint value, uint den)
    {
        if (count > 4) throw SharpFFException.InvalidData("DNG black level");
        _blackLevel[0] = value / (float)den;
        for (int i = 0; i < count && count > 1; i++)
            _blackLevel[i] = type switch { 5 => Unsigned(ref gb), 10 => Signed(ref gb), _ => gb.Get(type) };
        for (int i = (int)count; i < 4 && count > 0; i++) _blackLevel[i] = _blackLevel[count - 1];
    }

    private void ReadAsShotWhite(ref Reader gb)
    {
        _asShotWhite[0] = Unsigned(ref gb);
        _asShotWhite[1] = Unsigned(ref gb);
        _asShotWhite[2] = 1f - _asShotWhite[0] - _asShotWhite[1];
        for (int i = 0; i < 3; i++) _asShotWhite[i] /= D65White[i];
    }

    private static void ReadMatrix(ref Reader gb, float[] m)
    {
        for (int i = 0; i < 9; i++) m[i] = Signed(ref gb);
    }

    /// <summary>The colour scaling of decode_frame and camera_xyz_coeff.</summary>
    private void PrepareDng()
    {
        var calibration = _calibration;
        for (int i = 0; i < 9; i++) calibration[i] *= _analogBalance[i / 3];
        if (!_useMatrix)
        {
            for (int i = 0; i < 3; i++) if (calibration[4 * i] != 0) _premultiply[i] /= calibration[4 * i];
        }
        else
        {
            Span<double> xyz = stackalloc double[3];
            for (int c = 0; c < 3; c++)
            {
                double sum = 0;
                for (int i = 0; i < 3; i++)
                {
                    xyz[i] = 0;
                    for (int j = 0; j < 3; j++) xyz[i] += calibration[3 * c + j] * _colorMatrix[3 * j + i] * _asShotWhite[i];
                }
                for (int j = 0; j < 3; j++)
                {
                    double v = 0;
                    for (int k = 0; k < 3; k++) v += xyz[k] * Xyz2Rgb[3 * k + j];
                    sum += v;
                }
                _premultiply[c] = (float)(1 / (sum == 0 ? 1 : sum));
            }
        }
        float min = float.MaxValue;
        for (int c = 0; c < 3; c++) min = float.IsNaN(_premultiply[c]) || min < _premultiply[c] ? min : _premultiply[c];
        for (int c = 0; c < 3; c++) _premultiply[c] /= min;
        if (_bpp % _bppCount != 0 || _bpp / _bppCount is < 8 or > 32) throw SharpFFException.InvalidData("bits per sample of a DNG image");
        if (_whiteLevel == 0) _whiteLevel = (uint)((1L << _bpp / _bppCount) - 1);
        if (_whiteLevel <= _blackLevel[0]) throw SharpFFException.InvalidData($"BlackLevel ({_blackLevel[0]}) must be less than WhiteLevel ({(int)_whiteLevel})");
        if (_planar) throw SharpFFException.NotSupported("planar DNG");
        for (int i = 0; i < 4; i++)
        {
            int c = _bayer ? (int)(_pattern >> 8 * i & 255) : i;
            _scale[i] = (c < 4 ? _premultiply[c] : 0) * 65535f / (_whiteLevel - _blackLevel[i]); // C has checked the pattern by now
        }
    }

    private PixelFormat BayerFormat()
    {
        if (_bppCount != 1 || _planar || _bpp is not (8 or 10 or 12 or 14 or 16)) throw SharpFFException.InvalidData($"This format is not supported (bpp={_bpp}, bppcount={_bppCount})");
        bool low = _bpp == 8;
        return _pattern switch
        {
            0x02010100 => low ? PixelFormat.Bayer_rggb8 : PixelFormat.Bayer_rggb16le,
            0x00010102 => low ? PixelFormat.Bayer_bggr8 : PixelFormat.Bayer_bggr16le,
            0x01000201 => low ? PixelFormat.Bayer_gbrg8 : PixelFormat.Bayer_gbrg16le,
            0x01020001 => low ? PixelFormat.Bayer_grbg8 : PixelFormat.Bayer_grbg16le,
            _ => throw SharpFFException.NotSupported($"Unsupported Bayer pattern: 0x{_pattern:X}"),
        };
    }

    /// <summary>10, 12 and 14 bit samples of horizontal_fill.</summary>
    private void UnpackBayer(ReadOnlySpan<byte> src, Span<byte> row)
    {
        int shift = _dng ? 0 : 16 - _bpp, have = 0, at = 0;
        uint acc = 0;
        for (int i = 0; i + 1 < row.Length; i += 2)
        {
            while (have < _bpp) { acc = acc << 8 | src[at++]; have += 8; }
            have -= _bpp;
            BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(i, 2), (ushort)((acc >> have & (1u << _bpp) - 1) << shift));
        }
    }

    /// <summary>dng_process_color16.</summary>
    private static int Scale(int v, ReadOnlySpan<ushort> lut, float black, float scale)
    {
        if ((uint)v < (uint)lut.Length) v = lut[v];
        return Math.Clamp((int)(long)MathF.Round((v - black) * scale, MidpointRounding.ToEven), 0, 65535);
    }

    /// <summary>One line of dng_blit; <paramref name="line"/> selects the row of the 2x2 pattern.</summary>
    private void Blit(ReadOnlySpan<byte> src, Span<byte> dst, int line, bool wide)
    {
        ReadOnlySpan<ushort> lut = _lut;
        int p = 2 * (line & 1);
        float b0 = _blackLevel[p], b1 = _blackLevel[p + 1], s0 = _scale[p], s1 = _scale[p + 1];
        src = src[..dst.Length];
        if (wide)
            for (int i = 0; i + 1 < src.Length; i += 2)
            {
                int v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(i, 2), (ushort)((i & 2) == 0 ? Scale(v, lut, b0, s0) : Scale(v, lut, b1, s1)));
            }
        else for (int i = 0; i < src.Length; i++) dst[i] = (byte)(((i & 1) == 0 ? Scale(src[i], lut, b0, s0) : Scale(src[i], lut, b1, s1)) >> 8);
    }

    /// <summary>The colour processing of uncompressed strips; <paramref name="width"/> is the number of stored bytes.</summary>
    private void BlitRaw(Span<byte> row, int y, int width)
    {
        bool wide = _bpp / _bppCount > 8;
        int size = wide ? 2 : 1, n = width / size * (8 * size) / _bpp * _bppCount * size;
        row = row[..Math.Min(n, row.Length)];
        Blit(row, row, y, wide);
    }

    /// <summary>dng_decode_jpeg.</summary>
    private void DecodeJpeg(Frame f, ReadOnlySpan<byte> data, int x, int y, int w, int h)
    {
        if (data.IsEmpty) throw SharpFFException.InvalidData("empty JPEG tile");
        _jpeg ??= new Mjpeg.MjpegDecoder(new CodecParameters { CodecId = CodecId.Mjpeg }, []);
        if (_bayer) _jpeg.Bayer = true;
        (_jpegPacket ??= new Packet()).CopyFrom(data);
        _jpeg.Send(_jpegPacket);
        using var pic = new Frame();
        if (!_jpeg.TryReceive(pic))
        {
            Log.Error("JPEG decoding error");
            if (Explode) throw SharpFFException.InvalidData("damaged JPEG tile");
            return;
        }
        bool wide = _bpp > 8;
        int size = wide ? 2 : 1;
        if (pic.Width == w * 2 && pic.Height == h / 2 && pic.PixelFormat == PixelFormat.Gray16le)
        {
            if (!wide) throw SharpFFException.NotSupported("DNGs with bpp <= 8 and 1 component");
            for (int i = 0; i < pic.Height; i++) // a stored row holds two rows of the picture
                for (int k = 0; k < 2; k++) Blit(pic.Row(0, i, 4 * w).Slice(2 * w * k, 2 * w), f.Row(0, y + 2 * i + k, 2 * (x + w))[(2 * x)..], k, true);
        }
        else if (pic.Width >= w && pic.Height >= h && pic.PixelFormat == (wide ? PixelFormat.Gray16le : PixelFormat.Gray))
            for (int i = 0; i < h; i++) Blit(pic.Row(0, i, size * w), f.Row(0, y + i, size * (x + w))[(size * x)..], i, wide);
        else throw SharpFFException.InvalidData("JPEG tile of another size or format");
    }

    /// <summary>dng_decode_tiles.</summary>
    private void DecodeTiles(ReadOnlySpan<byte> d, Frame f)
    {
        if (!_isJpeg) throw SharpFFException.NotSupported("DNG uncompressed tiled images");
        if (!_bayer) throw SharpFFException.NotSupported("DNG JPG-compressed tiled non-bayer-encoded images");
        if (_tileW <= 0 || _tileH <= 0) throw SharpFFException.InvalidData("invalid tile size");
        var gb = new Reader(d, _le);
        int across = (_width - 1) / _tileW + 1;
        for (int y = 0, index = 0; y < _height; y += _tileH)
        {
            for (int i = 0; i < across; i++, index++)
            {
                int x = i * _tileW;
                gb.Seek(_tileOffsets + (uint)index * 4);
                uint off = gb.U32();
                gb.Seek(_tileCounts + (uint)index * 4);
                int size = (int)gb.U32();
                gb.Seek(off);
                if (size < 0 || size > gb.Left) throw SharpFFException.InvalidData("tile outside of the file");
                DecodeJpeg(f, d.Slice(gb.Pos, size), x, y, Math.Min(_tileW, _width - x), Math.Min(_tileH, _height - y));
            }
            if (_tileH > _height - y) break;
        }
    }

    /// <summary>Scaling of 16 bit Bayer samples outside of DNG files by the white level.</summary>
    private void ScaleWhite(Frame f)
    {
        if (!_bayer || _whiteLevel == 0 || _bpp != 16 || _dng) return;
        for (int y = 0; y < _height; y++)
        {
            var row = f.Row(0, y, 2 * _width);
            for (int i = 0; i + 1 < row.Length; i += 2)
            {
                float v = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(i, 2)) / (float)_whiteLevel * 65535;
                BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(i, 2), (ushort)(int)MathF.Min(v, 65535));
            }
        }
    }
}
