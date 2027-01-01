// Port of libswscale/alphablend.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

/// <summary>Blends a picture onto a plain or checkered background, which gives one of the same kind without alpha.</summary>
internal sealed class AlphaBlendAway
{
    private readonly FmtInfo _f;
    private readonly int _w, _h, _planes, _depth;
    private readonly int[] _target = new int[2 * 3]; // background by tile and component

    public AlphaBlendAway(FmtInfo f, int w, int h, bool checkered)
    {
        (_f, _w, _h) = (f, w, h);
        _planes = f.IsGray ? 1 : 3;
        _depth = f.Desc.Comp[0].Depth;
        int half = 1 << (_depth - 1);
        for (int p = 0; p < _planes; p++)
        {
            bool chroma = p != 0 && !f.Desc.Has(PixFmtFlags.Rgb);
            _target[p] = chroma ? half : checkered ? half / 2 : 0;
            _target[3 + p] = chroma ? half : checkered ? 3 * half / 2 : 0;
        }
    }

    /// <summary>alphaless_fmt.</summary>
    public static PixelFormat Target(PixelFormat f) => f switch
    {
        Argb or Rgba => Rgb24,
        Abgr or Bgra => Bgr24,
        Ya8 => Gray,
        Yuva420p => Yuv420p,
        Yuva422p => Yuv422p,
        Yuva444p => Yuv444p,
        Gbrap => Gbrp,
        Gbrap10le or Gbrap10be => Gbrp10le,
        Gbrap12le or Gbrap12be => Gbrp12le,
        Gbrap14le or Gbrap14be => Gbrp14le,
        Gbrap16le or Gbrap16be => Gbrp16le,
        Rgba64le or Rgba64be => Rgb48le,
        Bgra64le or Bgra64be => Bgr48le,
        Ya16le or Ya16be => Gray16le,
        Yuva420p9le or Yuva420p9be => Yuv420p9le,
        Yuva422p9le or Yuva422p9be => Yuv422p9le,
        Yuva444p9le or Yuva444p9be => Yuv444p9le,
        Yuva420p10le or Yuva420p10be => Yuv420p10le,
        Yuva422p10le or Yuva422p10be => Yuv422p10le,
        Yuva444p10le or Yuva444p10be => Yuv444p10le,
        Yuva420p16le or Yuva420p16be => Yuv420p16le,
        Yuva422p16le or Yuva422p16be => Yuv422p16le,
        Yuva444p16le or Yuva444p16be => Yuv444p16le,
        _ => None,
    };

    public void Run(Frame src, Frame dst)
    {
        if (_f.Desc.Has(PixFmtFlags.Planar)) Planar(src, dst);
        else Packed(src, dst);
    }

    private uint Blend(uint s, uint a, int target)
    {
        if (_depth == 8) return (257 * (s * a + (uint)target * (255 - a) + 128)) >> 16;
        uint max = (1u << _depth) - 1, u = s * a + (uint)target * (max - a) + (1u << (_depth - 1));
        return (uint)Math.Clamp((int)((u + (u >> _depth)) >> _depth), 0, (int)max);
    }

    private uint Get(ReadOnlySpan<byte> s, int i) => _depth == 8 ? s[i] :
        _f.BE ? BinaryPrimitives.ReadUInt16BigEndian(s[(2 * i)..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]);

    private void Put(Span<byte> d, int i, uint v)
    {
        if (_depth == 8) d[i] = (byte)v;
        else BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * i)..], (ushort)v); // the outputs are little-endian for both kinds of input
    }

    private void Planar(Frame src, Frame dst)
    {
        int bytes = _depth == 8 ? 1 : 2;
        for (int p = 0; p < _planes; p++)
        {
            int sx = p != 0 ? _f.Desc.Log2ChromaW : 0, sy = p != 0 ? _f.Desc.Log2ChromaH : 0;
            int w = MathUtil.CeilRShift(_w, sx), h = MathUtil.CeilRShift(_h, sy);
            for (int y = 0; y < h; y++)
            {
                var s = src.Row(p, y, w * bytes);
                var d = dst.Row(p, y, w * bytes);
                var a = src.Row(_planes, y << sy, _w * bytes);
                bool two = sy != 0 && (y << sy) + 1 < _h;
                var b = two ? src.Row(_planes, (y << sy) + 1, _w * bytes) : default;
                for (int x = 0; x < w; x++)
                {
                    uint alpha;
                    if (sx == 0 && !two) alpha = Get(a, x);
                    else
                    {
                        int next = Math.Min(2 * x + 1, _w - 1);
                        alpha = Get(a, 2 * x) + Get(a, next);
                        alpha = two ? (alpha + 2 + Get(b, 2 * x) + Get(b, next)) >> 2 : alpha >> 1;
                    }
                    Put(d, x, Blend(Get(s, x), alpha, _target[(((x ^ y) >> 5) & 1) * 3 + p]));
                }
            }
        }
    }

    private void Packed(Frame src, Frame dst)
    {
        int bytes = _depth == 8 ? 1 : 2, n = _planes + 1;
        int alphaAt = _f.Desc.Comp[_planes].Offset / bytes, colorAt = alphaAt == 0 ? 1 : 0;
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, _w * n * bytes);
            var d = dst.Row(0, y, _w * _planes * bytes);
            for (int x = 0; x < _w; x++)
            {
                uint a = Get(s, n * x + alphaAt);
                int tile = (((x ^ y) >> 5) & 1) * 3;
                for (int p = 0; p < _planes; p++) Put(d, _planes * x + p, Blend(Get(s, n * x + colorAt + p), a, _target[tile + p]));
            }
        }
    }
}
