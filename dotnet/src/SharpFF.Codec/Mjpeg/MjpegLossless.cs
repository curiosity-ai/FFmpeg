// Port of the lossless scans (ljpeg_decode_rgb_scan, ljpeg_decode_yuv_scan) of libavcodec/mjpegdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

internal sealed partial class MjpegDecoder
{
    private ushort[] _line = [];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Predict(int topleft, int top, int left, int predictor) => predictor switch
    {
        0 => 0,
        1 => left,
        2 => top,
        3 => topleft,
        4 => left + top - topleft,
        5 => left + ((top - topleft) >> 1),
        6 => top + ((left - topleft) >> 1),
        _ => (left + top) >> 1,
    };

    private void LosslessRgbScan()
    {
        int n = _scanComponents, predictor = _ss, pt = _al, mask = ((1 << _bits) - 1) << pt, bias = 1 << (_bits - 1);
        if ((Bayer ? _components > 2 || _rct || _pegasusRct : _components < 3) || _vMax != 1 || _hMax != 1 || (_rct || _pegasusRct) && n != _components) throw SharpFFException.InvalidData("invalid lossless scan");
        if (_bits == 9 && !_rct && !_pegasusRct) throw SharpFFException.NotSupported("9 bit lossless JPEG");
        if (_line.Length < _mbWidth * 4) _line = new ushort[_mbWidth * 4];
        var line = _line.AsSpan(0, _mbWidth * 4);
        for (int i = 0; i < 4; i++) line[i] = (ushort)bias;
        Span<int> left = stackalloc int[4], top = stackalloc int[4], topleft = stackalloc int[4];
        int resyncX = 0, resyncY = 0, stride = _stride[0];
        var pic = _pic!.Data(0);
        _restartCount = -1;
        var bits = default(JpegBits);
        for (int y = 0; y < _mbHeight; y++)
        {
            for (int i = 0; i < 4; i++) top[i] = left[i] = topleft[i] = line[i];
            for (int x = 0; x < _mbWidth; x++)
            {
                if (ShouldRestart())
                {
                    bits = Unescape();
                    (resyncX, resyncY) = (x, y);
                    top.Fill(bias);
                    left.Fill(bias);
                    topleft.Fill(bias);
                }
                if (bits.BitsLeft < 1) throw SharpFFException.InvalidData("bitstream end in rgb_scan");
                int pred = y == resyncY || y == resyncY + 1 && x < resyncX || x == 0 ? 1 : predictor;
                for (int i = 0; i < n; i++)
                {
                    topleft[i] = top[i];
                    top[i] = line[4 * x + i];
                    int p = Predict(topleft[i], top[i], left[i], pred);
                    if (!bits.Dc(_dc[_dcIndex[i]], out int dc)) throw SharpFFException.InvalidData("mjpeg_decode_dc: bad vlc");
                    left[i] = line[4 * x + i] = (ushort)(mask & (p + dc * (1 << pt)));
                }
            }
            var ptr = pic[(stride * y + (_interlaced && _bottomField ? stride >> 1 : 0))..];
            if (_rct || _pegasusRct)
            {
                int step = _components == 4 && _rct ? 4 : 3, o = step - 3, round = _rct ? 0x200 : 0;
                if (_components == 4 && !_rct) { StoreComponents(ptr, line, n); continue; }
                for (int x = 0; x < _mbWidth; x++)
                {
                    var d = ptr.Slice(step * x, step);
                    var s = line.Slice(4 * x, 4);
                    d[o + 1] = (byte)(s[0] - ((s[1] + s[2] - round) >> 2));
                    d[o] = (byte)(s[1] + d[o + 1]);
                    d[o + 2] = (byte)(s[2] + d[o + 1]);
                    if (o != 0) d[0] = (byte)s[3];
                }
            }
            else if (Bayer)
            {
                if (_bits <= 8) throw SharpFFException.NotSupported("lossless Bayer JPEG with 8 bits");
                for (int x = 0, step = n; x < _mbWidth; x++)
                    for (int i = 0; i < n; i++) BinaryPrimitives.WriteUInt16LittleEndian(ptr[(2 * (step * x + i))..], line[4 * x + i]);
            }
            else StoreComponents(ptr, line, n);
        }
    }

    private void StoreComponents(Span<byte> ptr, ReadOnlySpan<ushort> line, int n)
    {
        int step = _components == 4 ? 4 : 3;
        for (int i = 0; i < n; i++)
        {
            int c = _compIndex[i];
            if (_bits <= 8) for (int x = 0; x < _mbWidth; x++) ptr[step * x + step - 1 - c] = (byte)line[4 * x + i];
            else
            {
                if (step == 3) c = 2 - c;
                for (int x = 0; x < _mbWidth; x++) BinaryPrimitives.WriteUInt16LittleEndian(ptr[(2 * (step * x + c))..], line[4 * x + i]);
            }
        }
    }

    private void LosslessYuvScan()
    {
        int predictor = _ss, depth = (_bits + 7) & ~7, pt = _al + depth - _bits, mask = ((1 << _bits) - 1) << pt, bps = depth > 8 ? 2 : 1;
        int resyncX = 0, resyncY = 0;
        _restartCount = -1;
        var bits = default(JpegBits);
        var pic = _pic!;
        for (int mbY = 0; mbY < _mbHeight; mbY++)
            for (int mbX = 0; mbX < _mbWidth; mbX++)
            {
                if (ShouldRestart())
                {
                    bits = Unescape();
                    (resyncX, resyncY) = (mbX, mbY);
                }
                if (bits.BitsLeft < 1) throw SharpFFException.InvalidData("bitstream end in yuv_scan");
                bool toprow = mbY == resyncY || mbY == resyncY + 1 && mbX < resyncX, leftcol = mbX == 0 || mbY == resyncY && mbX == resyncX;
                for (int i = 0; i < _scanComponents; i++)
                {
                    int c = _compIndex[i], h = _hScan[i], v = _vScan[i], plane = _plane[c], stride = _stride[plane];
                    var data = pic.Data(plane);
                    var dc = _dc[_dcIndex[i]];
                    for (int y = 0; y < v; y++)
                        for (int x = 0; x < h; x++)
                        {
                            if (!bits.Dc(dc, out int diff)) throw SharpFFException.InvalidData("mjpeg_decode_dc: bad vlc");
                            int px = h * mbX + x, py = v * mbY + y;
                            if (px >= _width || py >= _height) continue;
                            int at = stride * py + bps * px, pred;
                            if (y == 0 && toprow) pred = x == 0 && leftcol ? 1 << (depth - 1) : Get(data, at - bps, bps);
                            else if (x == 0 && leftcol) pred = Get(data, at - stride, bps);
                            else pred = Predict(Get(data, at - stride - bps, bps), Get(data, at - stride, bps), Get(data, at - bps, bps), predictor);
                            if (_interlaced && _bottomField) at += stride >> 1;
                            int val = (pred & mask) + (diff << pt);
                            if (bps == 1) data[at] = (byte)val; else BinaryPrimitives.WriteUInt16LittleEndian(data[at..], (ushort)val);
                        }
                }
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Get(ReadOnlySpan<byte> d, int at, int bps) => bps == 1 ? d[at] : BinaryPrimitives.ReadUInt16LittleEndian(d[at..]);
}
