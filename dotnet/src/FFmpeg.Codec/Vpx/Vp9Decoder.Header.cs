// Port of the header parsing of libavcodec/vp9.c (LGPL-2.1-or-later).
using FFmpeg.Codec.Images;
using FFmpeg.Util;

namespace FFmpeg.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    private static ReadOnlySpan<byte> InvMapTable =>
    [
          7,  20,  33,  46,  59,  72,  85,  98, 111, 124, 137, 150, 163, 176,
        189, 202, 215, 228, 241, 254,   1,   2,   3,   4,   5,   6,   8,   9,
         10,  11,  12,  13,  14,  15,  16,  17,  18,  19,  21,  22,  23,  24,
         25,  26,  27,  28,  29,  30,  31,  32,  34,  35,  36,  37,  38,  39,
         40,  41,  42,  43,  44,  45,  47,  48,  49,  50,  51,  52,  53,  54,
         55,  56,  57,  58,  60,  61,  62,  63,  64,  65,  66,  67,  68,  69,
         70,  71,  73,  74,  75,  76,  77,  78,  79,  80,  81,  82,  83,  84,
         86,  87,  88,  89,  90,  91,  92,  93,  94,  95,  96,  97,  99, 100,
        101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 112, 113, 114, 115,
        116, 117, 118, 119, 120, 121, 122, 123, 125, 126, 127, 128, 129, 130,
        131, 132, 133, 134, 135, 136, 138, 139, 140, 141, 142, 143, 144, 145,
        146, 147, 148, 149, 151, 152, 153, 154, 155, 156, 157, 158, 159, 160,
        161, 162, 164, 165, 166, 167, 168, 169, 170, 171, 172, 173, 174, 175,
        177, 178, 179, 180, 181, 182, 183, 184, 185, 186, 187, 188, 190, 191,
        192, 193, 194, 195, 196, 197, 198, 199, 200, 201, 203, 204, 205, 206,
        207, 208, 209, 210, 211, 212, 213, 214, 216, 217, 218, 219, 220, 221,
        222, 223, 224, 225, 226, 227, 229, 230, 231, 232, 233, 234, 235, 236,
        237, 238, 239, 240, 242, 243, 244, 245, 246, 247, 248, 249, 250, 251,
        252, 253, 253,
    ];

    /// <summary>AVColorSpace of each color_space value; 7 is RGB.</summary>
    private static ReadOnlySpan<byte> ColorSpaces => [2, 5, 1, 6, 7, 9, 3, 0];

    private readonly int[] _scaleX = new int[3], _scaleY = new int[3], _stepX = new int[3], _stepY = new int[3];

    private static int SignedInv(ref BitReader b, int n)
    {
        int v = (int)b.Read(n);
        return b.ReadBit() ? -v : v;
    }

    private static int InvRecenter(int v, int m) => v > 2 * m ? v : (v & 1) != 0 ? m - (v + 1 >> 1) : m + (v >> 1);

    /// <summary>update_prob: a differential probability update.</summary>
    private static byte UpdateProb(ref VpxRac c, int p)
    {
        int d;
        if (c.Bit() == 0) d = c.UInt(4);
        else if (c.Bit() == 0) d = c.UInt(4) + 16;
        else if (c.Bit() == 0) d = c.UInt(5) + 32;
        else
        {
            d = c.UInt(7);
            if (d >= 65) d = (d << 1) - 65 + c.Bit();
            d += 64;
        }
        return (byte)(p <= 128 ? 1 + InvRecenter(InvMapTable[d], p - 1) : 255 - InvRecenter(InvMapTable[d], 255 - p));
    }

    private static void UpdateProbs(ref VpxRac c, Span<byte> p)
    {
        for (int i = 0; i < p.Length; i++)
            if (c.GetBranchy(252)) p[i] = UpdateProb(ref c, p[i]);
    }

    /// <summary>Motion vector probabilities are sent directly.</summary>
    private static void ReplaceProbs(ref VpxRac c, Span<byte> p)
    {
        for (int i = 0; i < p.Length; i++)
            if (c.GetBranchy(252)) p[i] = (byte)(c.UInt(7) << 1 | 1);
    }

    private static void ReadColorSpace(ref BitReader b, Header h)
    {
        int bits = h.Profile <= 1 ? 0 : 1 + (int)b.Read(1);
        h.Bpp = 8 + 2 * bits;
        h.ColorSpace = ColorSpaces[(int)b.Read(3)];
        if (h.ColorSpace == 0)
        {
            h.SsH = h.SsV = 0;
            h.ColorRange = 2;
            h.Format = bits == 0 ? PixelFormat.Gbrp : bits == 1 ? PixelFormat.Gbrp10le : PixelFormat.Gbrp12le;
            if ((h.Profile & 1) == 0) throw FFmpegException.InvalidData($"RGB not supported in profile {h.Profile}");
            if (b.ReadBit()) throw FFmpegException.InvalidData("Reserved bit set in RGB");
            return;
        }
        h.ColorRange = b.ReadBit() ? 2 : 1;
        if ((h.Profile & 1) != 0)
        {
            h.SsH = (int)b.Read(1);
            h.SsV = (int)b.Read(1);
            if ((h.SsH & h.SsV) != 0) throw FFmpegException.InvalidData($"YUV 4:2:0 not supported in profile {h.Profile}");
            if (b.ReadBit()) throw FFmpegException.InvalidData($"Profile {h.Profile} color details reserved bit set");
        }
        else h.SsH = h.SsV = 1;
        h.Format = (bits, h.SsH, h.SsV) switch
        {
            (0, 0, 0) => PixelFormat.Yuv444p, (0, 1, 0) => PixelFormat.Yuv422p, (0, 0, 1) => PixelFormat.Yuv440p, (0, _, _) => PixelFormat.Yuv420p,
            (1, 0, 0) => PixelFormat.Yuv444p10le, (1, 1, 0) => PixelFormat.Yuv422p10le, (1, 0, 1) => PixelFormat.Yuv440p10le, (1, _, _) => PixelFormat.Yuv420p10le,
            (_, 0, 0) => PixelFormat.Yuv444p12le, (_, 1, 0) => PixelFormat.Yuv422p12le, (_, 0, 1) => PixelFormat.Yuv440p12le, _ => PixelFormat.Yuv420p12le,
        };
    }

    private static void SyncAndCheck(ref BitReader b)
    {
        if (b.Read(24) != SyncCode) throw FFmpegException.InvalidData("Invalid sync code");
    }

    /// <summary>
    /// decode_frame_header. Returns the size of both headers, or sets <paramref name="show"/> to the reference to show. Headers that
    /// libavcodec's bitstream reader (cbs_vp9) refuses leave the state unchanged.
    /// </summary>
    private int ReadHeader(ReadOnlySpan<byte> data, int size, out int show)
    {
        show = -1;
        _saved.CopyFrom(_h);
        var h = _h;
        var b = new BitReader(data, size);
        if (b.Read(2) != 2) throw FFmpegException.InvalidData("Invalid frame marker");
        int profile = (int)b.Read(1);
        profile |= (int)b.Read(1) << 1;
        if (profile == 3 && b.ReadBit()) throw FFmpegException.InvalidData("Profile 4 is not yet supported");
        h.Profile = profile;
        if (b.ReadBit())
        {
            show = (int)b.Read(3);
            CheckHeaderEnd(ref b);
            return 0;
        }
        bool lastInvisible = h.Invisible;
        h.LastKeyframe = h.Keyframe;
        h.Keyframe = !b.ReadBit();
        h.Invisible = !b.ReadBit();
        h.ErrorRes = b.ReadBit();
        h.UseLastFrameMvs = !h.ErrorRes && !lastInvisible;
        int w, hgt;
        if (h.Keyframe)
        {
            SyncAndCheck(ref b);
            ReadColorSpace(ref b, h);
            h.RefreshRefMask = 0xff;
            w = (int)b.Read(16) + 1;
            hgt = (int)b.Read(16) + 1;
            if (b.ReadBit()) b.Skip(32);
        }
        else
        {
            h.IntraOnly = h.Invisible && b.ReadBit();
            h.ResetCtx = h.ErrorRes ? 0 : (int)b.Read(2);
            if (h.IntraOnly)
            {
                SyncAndCheck(ref b);
                if (profile >= 1) ReadColorSpace(ref b, h);
                else (h.SsH, h.SsV, h.Bpp, h.Format, h.ColorSpace, h.ColorRange) = (1, 1, 8, PixelFormat.Yuv420p, 5, 1);
                h.RefreshRefMask = (int)b.Read(8);
                w = (int)b.Read(16) + 1;
                hgt = (int)b.Read(16) + 1;
                if (b.ReadBit()) b.Skip(32);
            }
            else
            {
                h.RefreshRefMask = (int)b.Read(8);
                for (int i = 0; i < 3; i++)
                {
                    h.RefIdx[i] = (int)b.Read(3);
                    h.SignBias[i] = b.ReadBit() && !h.ErrorRes;
                }
                for (int i = 0; i < 3; i++)
                    if (_refs[h.RefIdx[i]] is null) throw FFmpegException.InvalidData("Not all references are available");
                int found = 0;
                while (found < 3 && !b.ReadBit()) found++;
                if (found < 3)
                {
                    var rf = _refs[h.RefIdx[found]]!.Frame;
                    (w, hgt) = (rf.Width, rf.Height);
                }
                else
                {
                    w = (int)b.Read(16) + 1;
                    hgt = (int)b.Read(16) + 1;
                }
                h.UseLastFrameMvs &= _cur is not null && _cur.Frame.Width == w && _cur.Frame.Height == hgt;
                if (b.ReadBit()) b.Skip(32);
                h.HighPrecisionMvs = b.ReadBit();
                h.FilterMode = b.ReadBit() ? FilterSwitchable : (int)b.Read(2);
                h.AllowCompInter = h.SignBias[0] != h.SignBias[1] || h.SignBias[0] != h.SignBias[2];
                if (h.AllowCompInter)
                    (h.FixCompRef, h.VarCompRef0, h.VarCompRef1) = h.SignBias[0] == h.SignBias[1] ? (2, 0, 1) : h.SignBias[0] == h.SignBias[2] ? (1, 0, 2) : (0, 1, 2);
            }
        }
        h.RefreshCtx = !h.ErrorRes && b.ReadBit();
        h.ParallelMode = h.ErrorRes || b.ReadBit();
        int ctx = h.FrameCtxId = (int)b.Read(2);
        bool intra = h.Keyframe || h.IntraOnly;
        if (intra) h.FrameCtxId = 0; // libvpx ignores this field in key frames

        ReadFilterAndQuantizer(ref b, h, intra);

        UpdateSize(w, hgt);
        h.Log2TileCols = 0;
        while (_sbCols > 64 << h.Log2TileCols) h.Log2TileCols++;
        int max = 0;
        while (_sbCols >> max >= 4) max++;
        max = Math.Max(0, max - 1);
        while (max > h.Log2TileCols && b.ReadBit()) h.Log2TileCols++;
        h.Log2TileRows = b.ReadBit() ? 1 + (int)b.Read(1) : 0;

        if (!intra) CheckReferences(h);

        if (h.Keyframe || h.ErrorRes || h.IntraOnly && h.ResetCtx == 3)
            for (int i = 0; i < 4; i++) ResetContext(i);
        else if (h.IntraOnly && h.ResetCtx == 2) ResetContext(ctx);

        int size2 = (int)b.Read(16);
        CheckHeaderEnd(ref b);
        int pos = b.Position + 7 >> 3;
        if (size2 > size - pos) throw FFmpegException.InvalidData("Invalid compressed header size");
        _racBuffer.Reset(size, 1 + (1 << h.Log2TileCols + h.Log2TileRows));
        var c = _racBuffer.Add(data, pos, size2);
        if (c.GetBranchy(128)) throw FFmpegException.InvalidData("Marker bit was set");
        _counts.AsSpan(intra ? Vp9Tables.CCoef : 0).Clear();
        ReadCompressedHeader(ref c, h, ctx, intra);
        return pos + size2;
    }

    /// <summary>The header must be complete and padded with zero bits.</summary>
    private void CheckHeaderEnd(ref BitReader b)
    {
        int pad = -b.Position & 7;
        if (b.BitsLeft >= 0 && b.Read(pad) == 0) return;
        (_h, _saved) = (_saved, _h);
        throw FFmpegException.InvalidData("Failed to read frame header");
    }

    private void ReadFilterAndQuantizer(ref BitReader b, Header h, bool intra)
    {
        if (intra || h.ErrorRes)
        {
            (h.LfRef[0], h.LfRef[1], h.LfRef[2], h.LfRef[3], h.LfMode[0], h.LfMode[1]) = (1, 0, -1, -1, 0, 0);
            Array.Clear(h.Seg);
        }
        h.FilterLevel = (int)b.Read(6);
        h.Sharpness = (int)b.Read(3);
        if (h.LfDeltaEnabled = b.ReadBit())
            if (b.ReadBit())
            {
                for (int i = 0; i < 4; i++)
                    if (b.ReadBit()) h.LfRef[i] = SignedInv(ref b, 6);
                for (int i = 0; i < 2; i++)
                    if (b.ReadBit()) h.LfMode[i] = SignedInv(ref b, 6);
            }

        h.YacQi = (int)b.Read(8);
        h.YdcDelta = b.ReadBit() ? SignedInv(ref b, 4) : 0;
        h.UvdcDelta = b.ReadBit() ? SignedInv(ref b, 4) : 0;
        h.UvacDelta = b.ReadBit() ? SignedInv(ref b, 4) : 0;
        h.Lossless = (h.YacQi | h.YdcDelta | h.UvdcDelta | h.UvacDelta) == 0;

        if (h.SegEnabled = b.ReadBit())
        {
            if (h.SegUpdateMap = b.ReadBit())
            {
                for (int i = 0; i < 7; i++) h.SegProb[i] = b.ReadBit() ? (byte)b.Read(8) : (byte)255;
                if (h.SegTemporal = b.ReadBit())
                    for (int i = 0; i < 3; i++) h.SegPredProb[i] = b.ReadBit() ? (byte)b.Read(8) : (byte)255;
            }
            if (b.ReadBit())
            {
                h.SegAbsolute = b.ReadBit();
                foreach (ref var s in h.Seg.AsSpan())
                {
                    if (s.QEnabled = b.ReadBit()) s.QVal = SignedInv(ref b, 8);
                    if (s.LfEnabled = b.ReadBit()) s.LfVal = SignedInv(ref b, 6);
                    if (s.RefEnabled = b.ReadBit()) s.RefVal = (int)b.Read(2);
                    s.SkipEnabled = b.ReadBit();
                }
            }
        }
        else h.SegTemporal = h.SegUpdateMap = false;

        var dc = Vp9Tables.DcQlookup.Slice((h.Bpp - 8) * 128, 256);
        var ac = Vp9Tables.AcQlookup.Slice((h.Bpp - 8) * 128, 256);
        int sh = h.FilterLevel >= 32 ? 1 : 0;
        for (int i = 0; i < (h.SegEnabled ? 8 : 1); i++)
        {
            ref var s = ref h.Seg[i];
            int q = h.YacQi;
            if (h.SegEnabled && s.QEnabled) q = Math.Clamp(h.SegAbsolute ? s.QVal : q + s.QVal, 0, 255);
            s.YDc = dc[Math.Clamp(q + h.YdcDelta, 0, 255)];
            s.YAc = ac[q];
            s.UvDc = dc[Math.Clamp(q + h.UvdcDelta, 0, 255)];
            s.UvAc = ac[Math.Clamp(q + h.UvacDelta, 0, 255)];

            int lvl = h.FilterLevel;
            if (h.SegEnabled && s.LfEnabled) lvl = Math.Clamp(h.SegAbsolute ? s.LfVal : lvl + s.LfVal, 0, 63);
            for (int j = 0; j < 4; j++)
                for (int k = 0; k < 2; k++)
                    h.LfLevel[i * 8 + j * 2 + k] = (byte)(!h.LfDeltaEnabled ? lvl
                        : Math.Clamp(lvl + (h.LfRef[j] + (j == 0 ? 0 : h.LfMode[k])) * (1 << sh), 0, 63));
        }
    }

    private void CheckReferences(Header h)
    {
        bool valid = false;
        for (int i = 0; i < 3; i++)
        {
            var r = _refs[h.RefIdx[i]]!.Frame;
            if (r.PixelFormat != h.Format) throw FFmpegException.InvalidData($"Ref pixfmt ({r.PixelFormat}) did not match current frame ({h.Format})");
            int w = r.Width, hgt = r.Height;
            _scaleX[i] = _scaleY[i] = 0;
            if (w != _w || hgt != _h2)
            {
                if (_w * 2 < w || _h2 * 2 < hgt || _w > 16 * w || _h2 > 16 * hgt)
                {
                    _scaleX[i] = _scaleY[i] = InvalidScale;
                    continue;
                }
                _scaleX[i] = (ushort)((w << 14) / _w);
                _scaleY[i] = (ushort)((hgt << 14) / _h2);
                _stepX[i] = (byte)(16 * _scaleX[i] >> 14);
                _stepY[i] = (byte)(16 * _scaleY[i] >> 14);
            }
            valid = true;
        }
        if (!valid) throw FFmpegException.InvalidData("No valid reference frame is found, bitstream not supported");
    }

    private void ResetContext(int i)
    {
        Vp9Tables.DefaultProbs.CopyTo(_ctxProb[i]);
        Vp9Tables.DefaultCoefProbs.CopyTo(_ctxCoef[i]);
    }

    /// <summary>update_size and the output parameters.</summary>
    private void UpdateSize(int w, int hgt)
    {
        if (Par.Width != w || Par.Height != hgt || _w != w || _h2 != hgt) ImageUtil.SetDimensions(Par, w, hgt);
        Par.PixelFormat = _h.Format;
        Par.Profile = _h.Profile;
        Par.ColorSpace = _h.ColorSpace;
        Par.ColorRange = (ColorRange)_h.ColorRange;
        (_w, _h2) = (w, hgt);
        SetSharpness();
        int cols = w + 7 >> 3, rows = hgt + 7 >> 3, sb = w + 63 >> 6;
        (_cols, _rows, _sbRows) = (cols, rows, hgt + 63 >> 6);
        _size = _h.Bpp > 8 ? 2 : 1;
        if (sb == _sbCols) return;
        _sbCols = sb;
        _abovePartition = new byte[sb * 8];
        _aboveSkip = new byte[sb * 8];
        _aboveTxfm = new byte[sb * 8];
        _aboveSegPred = new byte[sb * 8];
        _aboveIntra = new byte[sb * 8];
        _aboveComp = new byte[sb * 8];
        _aboveRef = new byte[sb * 8];
        _aboveFilter = new byte[sb * 8];
        _aboveMode = new byte[sb * 16];
        _aboveYNnz = new byte[sb * 16];
        _aboveUvNnz[0] = new byte[sb * 16];
        _aboveUvNnz[1] = new byte[sb * 16];
        _aboveMv = new int[sb * 32];
        AllocReconstruction();
    }

    private void SetSharpness()
    {
        if (_h.Sharpness != _lastSharpness) _lf.SetSharpness(_lastSharpness = _h.Sharpness);
    }

    /// <summary>Row buffers of the second pass.</summary>
    private void AllocReconstruction()
    {
        for (int p = 0; p < 3; p++) _intraPred[p] = new byte[_sbCols * 128 + 64];
        _lfLevel = new byte[_sbCols * 64];
        _lfMask = new byte[_sbCols * 128];
    }

    private void ReadCompressedHeader(ref VpxRac c, Header h, int ctx, bool intra)
    {
        _ctxProb[ctx].CopyTo(_prob, 0);
        var p = _prob.AsSpan();
        if (h.Lossless) h.TxfmMode = 0;
        else
        {
            h.TxfmMode = c.UInt(2);
            if (h.TxfmMode == 3) h.TxfmMode += c.Bit();
            if (h.TxfmMode == TxSwitchable)
            {
                UpdateProbs(ref c, p.Slice(Vp9Tables.Tx8p, 2));
                UpdateProbs(ref c, p.Slice(Vp9Tables.Tx16p, 4));
                UpdateProbs(ref c, p.Slice(Vp9Tables.Tx32p, 6));
            }
        }

        var coef = _ctxCoef[ctx];
        for (int i = 0; i < 4; i++)
        {
            bool update = c.Bit() != 0;
            for (int j = 0; j < 144; j++)
            {
                if (j % 36 is >= 3 and < 6) continue; // DC only has three contexts
                var dst = _coefProb.AsSpan((i * 144 + j) * 11, 11);
                coef.AsSpan((i * 144 + j) * 3, 3).CopyTo(dst);
                if (update) UpdateProbs(ref c, dst[..3]);
                Vp9Tables.ModelPareto8.Slice(dst[2] * 8, 8).CopyTo(dst[3..]);
            }
            if (h.TxfmMode == i) break;
        }

        UpdateProbs(ref c, p.Slice(Vp9Tables.Skip, 3));
        if (intra) return;
        UpdateProbs(ref c, p.Slice(Vp9Tables.MvMode, 21));
        if (h.FilterMode == FilterSwitchable) UpdateProbs(ref c, p.Slice(Vp9Tables.Filter, 8));
        UpdateProbs(ref c, p.Slice(Vp9Tables.Intra, 4));
        h.CompPredMode = PredSingleRef;
        if (h.AllowCompInter)
        {
            h.CompPredMode = c.Bit();
            if (h.CompPredMode != 0) h.CompPredMode += c.Bit();
            if (h.CompPredMode == PredSwitchable) UpdateProbs(ref c, p.Slice(Vp9Tables.Comp, 5));
        }
        if (h.CompPredMode != PredCompRef) UpdateProbs(ref c, p.Slice(Vp9Tables.SingleRef, 10));
        if (h.CompPredMode != PredSingleRef) UpdateProbs(ref c, p.Slice(Vp9Tables.CompRef, 5));
        UpdateProbs(ref c, p.Slice(Vp9Tables.YMode, 36));
        for (int i = 3; i >= 0; i--) UpdateProbs(ref c, p.Slice(Vp9Tables.Partition + i * 12, 12));

        ReplaceProbs(ref c, p.Slice(Vp9Tables.MvJoint, 3));
        for (int i = 0; i < 2; i++)
        {
            var m = p[(i * Vp9Tables.MvCompSize)..];
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvSign, 1));
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvClasses, 10));
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvClass0, 1));
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvBits, 10));
        }
        for (int i = 0; i < 2; i++)
        {
            var m = p[(i * Vp9Tables.MvCompSize)..];
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvClass0Fp, 6));
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvFp, 3));
        }
        if (!h.HighPrecisionMvs) return;
        for (int i = 0; i < 2; i++)
        {
            var m = p[(i * Vp9Tables.MvCompSize)..];
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvClass0Hp, 1));
            ReplaceProbs(ref c, m.Slice(Vp9Tables.MvHp, 1));
        }
    }
}
