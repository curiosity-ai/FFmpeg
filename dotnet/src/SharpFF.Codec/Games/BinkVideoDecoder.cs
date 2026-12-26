// Port of libavcodec/bink.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>
/// Bink video: blocks of 8x8 or enlarged to 16x16 pixels with one of ten ways to code them. Version b changes the last picture in place, all
/// others refer to it.
/// </summary>
internal sealed class BinkVideoDecoder : GameVideoDecoder
{
    private const uint AlphaFlag = 0x00100000;

    /// <summary>The types of blocks.</summary>
    private const int Skip = 0, Scaled = 1, Motion = 2, Runs = 3, Residue = 4, Intra = 5, Filled = 6, Inter = 7, Pattern = 8, Raw = 9;
    /// <summary>The types of blocks in version b.</summary>
    private const int OldSkip = 0, OldRuns = 1, OldIntra = 2, OldResidue = 3, OldInter = 4, OldFilled = 5, OldPattern = 6, OldMotion = 7, OldRaw = 8;

    /// <summary>The last letter of the codec tag.</summary>
    private readonly int _version;
    private readonly bool _hasAlpha, _swapPlanes;
    private readonly BinkBundles _bundles;
    private int _pictures;

    /// <summary>One block.</summary>
    private readonly int[] _coefficients = new int[64];
    private readonly short[] _residue = new short[64];
    private readonly byte[] _pixels = new byte[64];

    /// <summary>The quantisers of version b.</summary>
    private static readonly int[] s_oldIntra = CreateOldQuantizers(BinkTables.OldIntraSeed), s_oldInter = CreateOldQuantizers(BinkTables.OldInterSeed);

    public BinkVideoDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        _version = (int)(Par.CodecTag >> 24);
        if (Par.ExtraData.Length < 4) throw SharpFFException.InvalidData("Extradata missing or too short");
        _hasAlpha = (BinaryPrimitives.ReadUInt32LittleEndian(Par.ExtraData) & AlphaFlag) != 0;
        _swapPlanes = _version >= 'h';
        if (!ImageUtil.SizeOk(Par.Width, Par.Height)) throw SharpFFException.InvalidData("invalid dimensions");
        Par.PixelFormat = _hasAlpha ? PixelFormat.Yuva420p : PixelFormat.Yuv420p;
        Par.ColorRange = _version == 'k' ? ColorRange.Jpeg : ColorRange.Mpeg;
        _bundles = new((Par.Width + 7 >> 3) * (Par.Height + 7 >> 3), _version);
    }

    /// <summary>binkb_calc_quant.</summary>
    private static int[] CreateOldQuantizers(ReadOnlySpan<byte> seed)
    {
        var t = new int[16 * 64];
        for (int quality = 0; quality < 16; quality++)
            for (int i = 0; i < 64; i++)
            {
                int position = BinkTables.Scan[i];
                t[64 * quality + i] = (int)(seed[position] * (long)BinkTables.OldScale[position] * BinkTables.OldNumerators[quality] / (BinkTables.OldDenominators[quality] * (1L << 18)));
            }
        return t;
    }

    protected override void ResetState()
    {
        base.ResetState();
        _pictures = 0;
    }

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        bool changesInPlace = _version <= 'b';
        if (changesInPlace)
        {
            Reget();
            f.Ref(Kept);
            ImageUtil.SetProps(f, Par);
        }
        else Allocate(f);
        var r = new BitReaderLE(pkt.PaddedData, pkt.Size);
        if (_hasAlpha)
        {
            if (_version >= 'i') r.Skip(32);
            DecodePlane(ref r, f, 3);
        }
        if (_version >= 'i') r.Skip(32);
        _pictures++;
        for (int i = 0; i < 3 && (i == 0 || r.BitsLeft > 0); i++)
        {
            int plane = i > 0 && _swapPlanes ? 3 - i : i;
            if (changesInPlace) DecodeOldPlane(ref r, f, plane);
            else DecodePlane(ref r, f, plane);
        }
        if (!changesInPlace) Keep(f);
        return true;
    }

    private static SharpFFException Damaged(string what = "damaged Bink data") => SharpFFException.InvalidData(what);

    /// <summary>The next plane begins at a multiple of 32 bits.</summary>
    private static void Align(ref BitReaderLE r)
    {
        if ((r.Position & 31) != 0) r.Skip(32 - (r.Position & 31));
    }

    private (int Width, int Height) SizeInBlocks(bool isChroma) => isChroma ? (Par.Width + 15 >> 4, Par.Height + 15 >> 4) : (Par.Width + 7 >> 3, Par.Height + 7 >> 3);

    /// <summary>bink_decode_plane.</summary>
    private void DecodePlane(ref BitReaderLE r, Frame f, int plane)
    {
        bool isChroma = plane is 1 or 2;
        int width = isChroma ? Par.Width >> 1 : Par.Width, height = isChroma ? Par.Height >> 1 : Par.Height, stride = f.Stride(plane);
        var dst = f.Data(plane);
        if (_version == 'k' && r.ReadBit())
        {
            byte color = (byte)r.Read(8);
            for (int y = 0; y < height; y++) dst.Slice(y * stride, width).Fill(color);
            Align(ref r);
            return;
        }
        var (blocksX, blocksY) = SizeInBlocks(isChroma);
        _bundles.Start(ref r, Math.Max(width, 8), blocksX);
        // Without a last picture the blocks refer to this one.
        bool hasLast = Kept.HasBuffers;
        ReadOnlySpan<byte> last = hasLast ? Kept.Data(plane) : dst;
        int lastReference = (blocksX - 1 + (hasLast ? stride : 0) * (blocksY - 1)) * 8;
        for (int y = 0; y < blocksY; y++)
        {
            _bundles.Unpack(ref r);
            DecodeLine(ref r, dst, last, stride, y, blocksX, lastReference);
        }
        Align(ref r);
    }

    private void DecodeLine(ref BitReaderLE r, Span<byte> dst, ReadOnlySpan<byte> last, int stride, int line, int width, int lastReference)
    {
        var bundles = _bundles;
        for (int x = 0, o = 8 * line * stride; x < width; x++, o += 8)
        {
            int skipped = bundles.SkipZeros(BinkBundles.BlockTypes, width - x);
            if (skipped > 0)
            {
                CopyBlocks(last[o..], dst[o..], stride, skipped);
                x += skipped;
                o += 8 * skipped;
                if (x >= width) return;
            }
            var block = dst[o..];
            int type = bundles.Next(BinkBundles.BlockTypes);
            switch (type)
            {
                case Scaled:
                    // On odd lines it stands for the lower half of what has been decoded.
                    if (((line | x) & 1) == 0) DecodeScaled(ref r, block, stride);
                    x++;
                    o += 8;
                    break;
                case Motion:
                    CopyReference(last, block, stride, o, lastReference);
                    break;
                case Runs:
                    ReadRuns(ref r, _pixels);
                    Store(_pixels, block, stride);
                    break;
                case Residue:
                    CopyReference(last, block, stride, o, lastReference);
                    AddResidue(ref r, block, stride, (int)r.Read(7));
                    break;
                case Intra:
                    Transform(ref r, block, stride, bundles.NextDc(BinkBundles.IntraDc), BinkTables.IntraQuant, -1, false);
                    break;
                case Filled:
                    BinkDsp.Fill(block, stride, bundles.Next(BinkBundles.Colors));
                    break;
                case Inter:
                    CopyReference(last, block, stride, o, lastReference);
                    Transform(ref r, block, stride, bundles.NextDc(BinkBundles.InterDc), BinkTables.InterQuant, -1, true);
                    break;
                case Pattern:
                    PaintPattern(bundles.Next(BinkBundles.Colors, 2), bundles.Next(BinkBundles.Pattern, 8), block, stride);
                    break;
                case Raw:
                    Store(bundles.Next(BinkBundles.Colors, 64), block, stride);
                    break;
                default: throw Damaged($"Unknown block type {type}");
            }
        }
    }

    /// <summary>A block of 8x8 pixels that becomes 16x16 pixels.</summary>
    private void DecodeScaled(ref BitReaderLE r, Span<byte> dst, int stride)
    {
        int type = _bundles.Next(BinkBundles.LargeBlockTypes);
        ReadOnlySpan<byte> pixels = _pixels;
        switch (type)
        {
            case Runs:
                if (r.BitsLeft < 4) throw Damaged();
                ReadRuns(ref r, _pixels);
                break;
            case Intra:
                Transform(ref r, _pixels, 8, _bundles.NextDc(BinkBundles.IntraDc), BinkTables.IntraQuant, -1, false);
                break;
            case Filled:
                BinkDsp.Fill(dst, stride, _bundles.Next(BinkBundles.Colors), 16);
                return;
            case Pattern:
                PaintPattern(_bundles.Next(BinkBundles.Colors, 2), _bundles.Next(BinkBundles.Pattern, 8), _pixels, 8);
                break;
            case Raw:
                pixels = _bundles.Next(BinkBundles.Colors, 64);
                break;
            default: throw Damaged($"Incorrect 16x16 block type {type}");
        }
        BinkDsp.Double(pixels, dst, stride);
    }

    private static void CopyBlocks(ReadOnlySpan<byte> src, Span<byte> dst, int stride, int count)
    {
        if (count == 1) BinkDsp.Copy(src, dst, stride);
        else
            for (int o = 0; o <= 7 * stride; o += stride) src.Slice(o, 8 * count).CopyTo(dst.Slice(o, 8 * count));
    }

    /// <summary>bink_put_pixels.</summary>
    private void CopyReference(ReadOnlySpan<byte> last, Span<byte> dst, int stride, int offset, int lastReference)
    {
        int x = (sbyte)_bundles.Next(BinkBundles.MotionX), y = (sbyte)_bundles.Next(BinkBundles.MotionY), from = offset + x + y * stride;
        if (from < 0 || from > lastReference) throw Damaged($"Copy out of bounds @{x}, {y}");
        BinkDsp.Copy(last[from..], dst, stride);
    }

    private static void Store(ReadOnlySpan<byte> pixels, Span<byte> dst, int stride)
    {
        pixels = pixels[..64];
        for (int i = 0; i < 64; i += 8) BinaryPrimitives.WriteUInt64LittleEndian(dst[((i >> 3) * stride)..], BinaryPrimitives.ReadUInt64LittleEndian(pixels[i..]));
    }

    /// <summary>A block of two colours.</summary>
    private static void PaintPattern(ReadOnlySpan<byte> colors, ReadOnlySpan<byte> pattern, Span<byte> dst, int stride)
    {
        Vector128<byte> clear = Vector128.Create(colors[0]), set = Vector128.Create(colors[1]);
        for (int y = 0; y < 8; y += 2)
        {
            var pixels = Vector128.ConditionalSelect(PixelMasks.FromLowest(BinaryPrimitives.ReadUInt16LittleEndian(pattern.Slice(y, 2))), set, clear).AsUInt64();
            BinaryPrimitives.WriteUInt64LittleEndian(dst[(y * stride)..], pixels.ToScalar());
            BinaryPrimitives.WriteUInt64LittleEndian(dst[((y + 1) * stride)..], pixels.GetElement(1));
        }
    }

    /// <summary>Runs of one colour or pixels in one of 16 orders.</summary>
    private void ReadRuns(ref BitReaderLE r, Span<byte> pixels)
    {
        pixels = pixels[..64];
        var order = BinkTables.Patterns.Slice(64 * (int)r.Read(4), 64);
        do
        {
            int run = _bundles.Next(BinkBundles.Run) + 1;
            if (run > order.Length) throw Damaged("Run went out of bounds");
            PlaceRun(pixels, order[..run], r.ReadBit(), BinkBundles.Colors);
            order = order[run..];
        }
        while (order.Length > 1);
        if (order.Length == 1) pixels[order[0] & 63] = _bundles.Next(BinkBundles.Colors);
    }

    private void PlaceRun(Span<byte> pixels, ReadOnlySpan<byte> positions, bool isConstant, int colorKind)
    {
        if (isConstant)
        {
            byte color = _bundles.Next(colorKind);
            foreach (byte position in positions) pixels[position & 63] = color;
            return;
        }
        var colors = _bundles.Next(colorKind, positions.Length);
        for (int i = 0; i < positions.Length; i++) pixels[positions[i] & 63] = colors[i];
    }

    private void AddResidue(ref BitReaderLE r, Span<byte> dst, int stride, int most)
    {
        _residue.AsSpan().Clear();
        BinkCoefficients.ReadResidue(ref r, _residue, most);
        BinkDsp.Add(dst, stride, _residue);
    }

    private void Transform(ref BitReaderLE r, Span<byte> dst, int stride, int dc, ReadOnlySpan<int> quantizers, int quality, bool add)
    {
        var block = _coefficients.AsSpan();
        block.Clear();
        block[0] = dc;
        int count = BinkCoefficients.Read(ref r, block, quantizers, quality);
        if (count < 0) throw Damaged("damaged coefficients");
        if (count > 0) BinkDsp.Transform(block, dst, stride, add);
        else if (add) BinkDsp.Add(dst, stride, BinkDsp.TransformConstant(block[0]));
        else BinkDsp.Fill(dst, stride, BinkDsp.TransformConstant(block[0]));
    }

    /// <summary>binkb_decode_plane.</summary>
    private void DecodeOldPlane(ref BitReaderLE r, Frame f, int plane)
    {
        const int KeyBias = -15;
        var (width, height) = SizeInBlocks(plane > 0);
        int stride = f.Stride(plane), bias = _pictures == 1 ? KeyBias : 0;
        var picture = f.Data(plane);
        _bundles.StartOld();
        for (int y = 0; y < height; y++)
        {
            _bundles.UnpackOld(ref r);
            for (int x = 0; x < width; x++) DecodeOldBlock(ref r, picture, stride, 8 * (y * stride + x), ((height - 1) * stride + width - 1) * 8, bias);
        }
        Align(ref r);
    }

    private void DecodeOldBlock(ref BitReaderLE r, Span<byte> picture, int stride, int offset, int lastReference, int bias)
    {
        var bundles = _bundles;
        var dst = picture[offset..];
        int type = bundles.Next(BinkBundles.OldBlockTypes);
        switch (type)
        {
            case OldSkip: break;
            case OldRuns:
                PaintOldRuns(ref r, dst, stride);
                break;
            case OldIntra:
                Transform(ref r, dst, stride, bundles.NextDc(BinkBundles.OldIntraDc), s_oldIntra, bundles.Next(BinkBundles.OldIntraQuant), false);
                break;
            case OldResidue:
                CopyOldReference(picture, dst, stride, offset, lastReference, bias);
                AddResidue(ref r, dst, stride, bundles.Next(BinkBundles.OldResidueCount));
                break;
            case OldInter:
                CopyOldReference(picture, dst, stride, offset, lastReference, bias);
                Transform(ref r, dst, stride, bundles.NextDc(BinkBundles.OldInterDc), s_oldInter, bundles.Next(BinkBundles.OldInterQuant), true);
                break;
            case OldFilled:
                BinkDsp.Fill(dst, stride, bundles.Next(BinkBundles.OldColors));
                break;
            case OldPattern:
                PaintPattern(bundles.Next(BinkBundles.OldColors, 2), bundles.Next(BinkBundles.OldPattern, 8), dst, stride);
                break;
            case OldMotion:
                CopyOldReference(picture, dst, stride, offset, lastReference, bias);
                break;
            case OldRaw:
                Store(bundles.Next(BinkBundles.OldColors, 64), dst, stride);
                break;
            default: throw Damaged($"Unknown block type {type}");
        }
    }

    /// <summary>A copy in the same picture. One from outside of it does nothing.</summary>
    private void CopyOldReference(ReadOnlySpan<byte> picture, Span<byte> dst, int stride, int offset, int lastReference, int bias)
    {
        int x = (sbyte)_bundles.Next(BinkBundles.OldMotionX), y = (sbyte)_bundles.Next(BinkBundles.OldMotionY) + bias, from = offset + x + y * stride;
        if (from < 0 || from > lastReference) return;
        var src = picture[from..];
        for (int i = 0; i < 64; i += 8) src.Slice((i >> 3) * stride, 8).CopyTo(_pixels.AsSpan(i));
        Store(_pixels, dst, stride);
    }

    /// <summary>As <see cref="ReadRuns"/>, but the lengths are among the bits. What damaged data has painted remains, so begin with the pixels that are there.</summary>
    private void PaintOldRuns(ref BitReaderLE r, Span<byte> dst, int stride)
    {
        for (int i = 0; i < 64; i += 8) dst.Slice((i >> 3) * stride, 8).CopyTo(_pixels.AsSpan(i));
        var order = BinkTables.Patterns.Slice(64 * (int)r.Read(4), 64);
        bool damaged = false;
        do
        {
            bool isConstant = r.ReadBit();
            int run = (int)r.Read(BinkTables.OldRunBits[64 - order.Length]) + 1;
            if (damaged = run > order.Length) break;
            PlaceRun(_pixels, order[..run], isConstant, BinkBundles.OldColors);
            order = order[run..];
        }
        while (order.Length > 1);
        if (!damaged && order.Length == 1) _pixels[order[0] & 63] = _bundles.Next(BinkBundles.OldColors);
        Store(_pixels, dst, stride);
        if (damaged) throw Damaged("Run went out of bounds");
    }
}
