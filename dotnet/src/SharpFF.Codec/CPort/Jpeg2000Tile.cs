// Port of jpeg2000_decode_tile and tile_codeblocks of libavcodec/jpeg2000dec.c (LGPL-2.1-or-later).
using SharpFF.Codec.Jpeg2000;

namespace SharpFF.Codec.CPort;

/// <summary>From the code blocks of a tile to pixels; the headers and packets are parsed by the translated part.</summary>
internal partial class Jpeg2000Dec
{
    private readonly Jpeg2000T1Context tile_codeblocks_t1 = new();
    private readonly BlockDecoder _blocks = new();
    private readonly ComponentSamples[] _components = [new(), new(), new(), new()];
    private readonly int[] _coefficients = new int[4096];
    private const int MaxPasses = 100; // JPEG2000_MAX_PASSES
    private readonly WaveletLevel[] _levels = new WaveletLevel[33];

    public int jpeg2000_decode_tile(AVCodecContext avctx, object td, int jobnr, int threadnr)
    {
        var s = As<Jpeg2000DecoderContext>(avctx.priv_data);
        var tile = s.tile[jobnr];
        for (int i = 0; i < s.ncomponents; i++)
        {
            var codsty = tile.codsty[i];
            var transform = codsty.transform switch { FF_DWT97 => Transform.Irreversible97, FF_DWT53 => Transform.Reversible53, _ => Transform.Integer97 };
            int ret = DecodeComponent(s, tile.comp[i], codsty, tile.qntsty[i], _components[i], transform);
            if (ret < 0) return ret;
        }
        if (tile.codsty.V.mct != 0 && SameShape(_components[0], _components[1], tile, 1) && SameShape(_components[0], _components[2], tile, 2))
            ComponentSamples.ToRgb(_components[0], _components[1], _components[2]);
        WriteTile(s, tile, As<AVFrame>(td));
        return 0;

        static bool SameShape(ComponentSamples a, ComponentSamples b, Jpeg2000Tile tile, int i)
        {
            for (int k = 0; k < 4; k++) if (tile.comp.V.coord[k] != tile.comp[i].coord[k]) return false;
            return a.Transform == b.Transform;
        }
    }

    private int DecodeComponent(Jpeg2000DecoderContext s, Jpeg2000Component comp, Jpeg2000CodingStyle codsty, Jpeg2000QuantStyle quantsty, ComponentSamples samples, Transform transform)
    {
        samples.Reset(transform, comp.coord[1] - comp.coord[0], comp.coord[3] - comp.coord[2]);
        bool coded = false;
        int subband = 0;
        for (int r = 0; r < codsty.nreslevels2decode; r++)
        {
            var level = comp.reslevel[r];
            for (int b = 0; b < level.nbands; b++, subband++)
            {
                var band = level.band[b];
                int bitPlanes = quantsty.expn[subband] + quantsty.nguardbits - 1; // Rec. ITU-T T.800, Equation E-2
                if (band.coord[0] == band.coord[1] || band.coord[2] == band.coord[3]) continue;
                if (bitPlanes > 31) return AVERROR_PATCHWELCOME;
                int precincts = level.num_precincts_x * level.num_precincts_y;
                for (int p = 0; p < precincts; p++)
                {
                    var precinct = band.prec[p];
                    int count = precinct.nb_codeblocks_width * precinct.nb_codeblocks_height;
                    for (int i = 0; i < count; i++)
                    {
                        var cblk = precinct.cblk[i];
                        int width = cblk.coord[1] - cblk.coord[0], height = cblk.coord[3] - cblk.coord[2];
                        var block = _coefficients.AsSpan(0, width * height);
                        if (!DecodeBlock(s, codsty, cblk, block, width, height, b + (r > 0 ? 1 : 0), comp.roi_shift, bitPlanes)) continue;
                        coded = true;
                        samples.SetBlock(block, cblk.coord[0] - band.coord[0], cblk.coord[2] - band.coord[2], width, height, bitPlanes, band.f_stepsize, band.i_stepsize);
                    }
                }
            }
        }
        if (coded) samples.Synthesize(Levels(comp, codsty.nreslevels2decode - 1));
        return 0;
    }

    /// <summary>ff_jpeg2000_dwt_init.</summary>
    private ReadOnlySpan<WaveletLevel> Levels(Jpeg2000Component comp, int count)
    {
        int x0 = comp.coord[0], x1 = comp.coord[1], y0 = comp.coord[2], y1 = comp.coord[3];
        for (int i = count - 1; i >= 0; i--)
        {
            _levels[i] = new(x1 - x0, y1 - y0, (x0 & 1) != 0, (y0 & 1) != 0);
            (x0, x1, y0, y1) = (x0 + 1 >> 1, x1 + 1 >> 1, y0 + 1 >> 1, y1 + 1 >> 1);
        }
        return _levels.AsSpan(0, count);
    }

    /// <summary>False when the block has no data.</summary>
    private bool DecodeBlock(Jpeg2000DecoderContext s, Jpeg2000CodingStyle codsty, Jpeg2000Cblk cblk, Span<int> block, int width, int height, int band, byte roiShift, int bitPlanes)
    {
        if ((cblk.modes & 64) != 0)
        {
            var t1 = tile_codeblocks_t1;
            t1.stride = (1 << codsty.log2_cblk_width) + 2;
            if (ff_jpeg2000_decode_htj2k(s, codsty, t1, cblk, width, height, bitPlanes, roiShift) == 0) return false;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++) block[y * width + x] = t1.data[y * t1.stride + x];
            return true;
        }
        if (cblk.length == 0 || cblk.nonzerobits == 0) return false;
        block.Clear();
        cblk.data[cblk.length] = cblk.data[cblk.length + 1] = 0xff;
        Span<int> segments = stackalloc int[MaxPasses + 1];
        segments = segments[..Math.Min(cblk.nb_terminations + 1, segments.Length)];
        segments[0] = 0;
        for (int i = 1; i < segments.Length; i++) segments[i] = cblk.data_start[i];
        if (_blocks.Decode(cblk.data.A.AsSpan(cblk.data.O), segments, cblk.npasses, cblk.nonzerobits + 29 - bitPlanes - roiShift, band, (BlockStyle)codsty.cblk_style, block, width, height) && roiShift != 0)
            ComponentSamples.ShiftRegionOfInterest(block, roiShift, bitPlanes);
        return true;
    }

    /// <summary>write_frame_8 and write_frame_16.</summary>
    private void WriteTile(Jpeg2000DecoderContext s, Jpeg2000Tile tile, AVFrame picture)
    {
        var desc = av_pix_fmt_desc_get(picture.format);
        int depth = Math.Max(desc.comp.V.depth + desc.comp.V.shift, 8), bytes = depth > 8 ? 2 : 1;
        bool planar = (desc.flags & (1 << 4)) != 0; // AV_PIX_FMT_FLAG_PLANAR
        for (int i = 0; i < s.ncomponents; i++)
        {
            var comp = tile.comp[i];
            int channel = s.cdef[i] != 0 ? s.cdef[i] - 1 : s.ncomponents - 1, plane = planar ? channel : 0, step = planar ? 1 : desc.nb_components;
            int x = comp.coord[0] - ff_jpeg2000_ceildiv(s.image_offset_x, s.cdx[i]), y = comp.coord[2] - ff_jpeg2000_ceildiv(s.image_offset_y, s.cdy[i]);
            var to = picture.data[plane] + y * picture.linesize[plane] + bytes * (x * step + (planar ? 0 : channel));
            _components[i].Write(to.A.AsSpan(to.O), picture.linesize[plane], step, s.cbps[i], depth);
        }
    }
}
