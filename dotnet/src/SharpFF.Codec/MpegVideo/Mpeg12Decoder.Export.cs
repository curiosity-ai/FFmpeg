// Port of the export of motion vectors and quantisers of libavcodec/mpeg12dec.c and mpegvideo_dec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    private void PrepareExport(Picture p)
    {
        int n = _mbStride * _mbHeight;
        if (p.Types.Length != n) (p.Types, p.Qscale, p.Vectors0, p.Vectors1) = (new int[n], new byte[n], new int[4 * n], new int[4 * n]);
        p.Vectors0.AsSpan().Clear();
        p.Vectors1.AsSpan().Clear();
    }

    /// <summary>Two rows of two vectors for the macroblock.</summary>
    private void Record()
    {
        var p = _cur!;
        p.Qscale[_mbX + _mbY * _mbStride] = (byte)_qscale;
        bool one = _mvType == MvType.Mv16x16 || _mvType == MvType.Field && _pictureStructure != PictFrame;
        for (int dir = 0; dir < 2; dir++)
        {
            var d = (dir == 0 ? p.Vectors0 : p.Vectors1).AsSpan();
            for (int i = 0; i < 2; i++)
            {
                int m = dir * 8 + (one ? 0 : 2 * i), at = 2 * _mbX + (2 * _mbY + i) * 2 * _mbStride;
                d[at] = d[at + 1] = _mbIntra || dir == 1 && _pictType != PictureType.B ? 0 : _mv[m] & 0xffff | _mv[m + 1] << 16;
            }
        }
    }

    private void Export(Picture p, Frame f)
    {
        if (_exportVectors) SideDataExport.AddVectors(f, p.Types, _mbWidth, _mbHeight, _mbStride, p.Vectors0, p.Vectors1, 2 * _mbStride, 1, 1, (int)MbType.Forward, (int)MbType.Backward);
        if (_exportQuantisers) SideDataExport.AddQuantisers(f, SideDataExport.Mpeg2, 0, 0, 0, p.Qscale, _mbWidth, _mbHeight, _mbStride);
    }
}
