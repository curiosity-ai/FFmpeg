// Port of kvazaar src/encoder_state-bitstream.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.Kvazaar;

/// <summary>Writes parameter sets, SEI messages and slice headers, and joins the streams of slices, tiles and rows.</summary>
internal static class Headers
{
    private const int SeiUserData = 5, SeiPictureHash = 132;

    private static ReadOnlySpan<byte> EncoderUuid => [0x32, 0xfe, 0x46, 0x6c, 0x98, 0x41, 0x42, 0x69, 0xae, 0x35, 0x6a, 0x91, 0x54, 0x9e, 0xf3, 0xf1];

    public static bool HasParameterSets(Config cfg, int frame) => cfg.VpsPeriod > 0 && frame % cfg.VpsPeriod == 0 || cfg.VpsPeriod >= 0 && frame == 0;

    public static void WriteParameterSets(BitStream b, EncoderControl control)
    {
        b.StartNal(NalType.Vps, 0, true);
        WriteVps(b, control);
        b.StartNal(NalType.Sps, 0, true);
        WriteSps(b, control);
        b.StartNal(NalType.Pps, 0, true);
        WritePps(b, control);
    }

    private static void WriteProfileTierLevel(BitStream b, Config cfg)
    {
        b.Put(0, 2); // general_profile_space
        b.Put(cfg.HighTier);
        b.Put(1, 5); // Main profile
        b.Put(3u << 29, 32); // compatible with Main and Main 10
        b.Put(true); // progressive source
        b.Put(0, 3); // interlaced source, non-packed constraint, frame only constraint
        b.Put(0, 32);
        b.Put(0, 12);
        b.Put((uint)(byte)(cfg.Level * 3), 8);
        b.Put(0, 2 + 7 * 2); // no sub-layer profile and level
    }

    private static void WriteBufferSizes(BitStream b, Config cfg)
    {
        int buffer = 1;
        for (int i = 0; i < cfg.GopLength; i++) buffer = Math.Max(buffer, cfg.Gop[i].RefNeg.Length + cfg.Gop[i].RefPos.Length + 1);
        if (cfg.GopLength == 0) buffer = cfg.RefFrames + 1;
        int reorder = cfg.LowDelay ? 0 : Math.Max(cfg.GopLength - 1, 0);
        b.PutUe((uint)Math.Max(buffer - 1, reorder));
        b.PutUe((uint)reorder);
        b.PutUe(0); // latency increase
    }

    private static void WriteVps(BitStream b, EncoderControl control)
    {
        b.Put(0, 4);
        b.Put(3, 2);
        b.Put(0, 6);
        b.Put(1, 3); // vps_max_sub_layers_minus1
        b.Put(false);
        b.Put(0xffff, 16);
        WriteProfileTierLevel(b, control.Config);
        b.Put(false);
        WriteBufferSizes(b, control.Config);
        b.Put(0, 6);
        b.PutUe(0);
        b.Put(false); // timing info
        b.Put(false); // extension
        b.TrailingBits();
    }

    private static void WriteSps(BitStream b, EncoderControl control)
    {
        Config cfg = control.Config;
        b.Put(0, 4);
        b.Put(1, 3); // sps_max_sub_layers_minus1
        b.Put(false);
        WriteProfileTierLevel(b, cfg);
        b.PutUe(0);
        b.PutUe(1); // 4:2:0
        b.PutUe((uint)control.Width);
        b.PutUe((uint)control.Height);
        bool window = control.Width != cfg.Width || control.Height != cfg.Height;
        b.Put(window);
        if (window)
        {
            b.PutUe(0);
            b.PutUe((uint)(control.Width - cfg.Width >> 1));
            b.PutUe(0);
            b.PutUe((uint)(control.Height - cfg.Height >> 1));
        }
        b.PutUe(0); // bit depths minus 8
        b.PutUe(0);
        b.PutUe((uint)(control.PocLsbBits - 4));
        b.Put(false);
        WriteBufferSizes(b, cfg);
        b.PutUe(0); // coding blocks from 8x8 ...
        b.PutUe(3); // ... to 64x64
        b.PutUe(0); // transform blocks from 4x4 ...
        b.PutUe(3); // ... to 32x32
        b.PutUe(EncoderControl.TrDepthInter);
        b.PutUe((uint)cfg.TrDepthIntra);
        b.Put(control.ScalingLists.Enabled);
        if (control.ScalingLists.Enabled) b.Put(false); // default lists
        b.Put(cfg.Amp);
        b.Put(cfg.Sao != SaoModes.None);
        b.Put(false); // PCM
        b.PutUe(0); // short-term reference picture sets
        b.Put(false); // long-term references
        b.Put(cfg.Tmvp);
        b.Put(false); // strong intra smoothing
        b.Put(true);
        WriteVui(b, cfg);
        bool extension = cfg.ImplicitRdpcm && cfg.Lossless;
        b.Put(extension);
        if (extension)
        {
            b.Put(0b1000_0000, 8); // range extension
            b.Put(0b0010_00000, 9); // implicit_rdpcm_enabled_flag
        }
        b.TrailingBits();
    }

    private static void WriteVui(BitStream b, Config cfg)
    {
        bool aspect = cfg.SarWidth > 0 && cfg.SarHeight > 0;
        b.Put(aspect);
        if (aspect)
        {
            uint index = (cfg.SarWidth, cfg.SarHeight) switch
            {
                (1, 1) => 1, (12, 11) => 2, (10, 11) => 3, (16, 11) => 4, (40, 33) => 5, (24, 11) => 6, (20, 11) => 7, (32, 11) => 8, (80, 33) => 9,
                (18, 11) => 10, (15, 11) => 11, (64, 33) => 12, (160, 99) => 13, (4, 3) => 14, (3, 2) => 15, (2, 1) => 16, _ => 255,
            };
            b.Put(index, 8);
            if (index == 255)
            {
                b.Put((ushort)cfg.SarWidth, 16);
                b.Put((ushort)cfg.SarHeight, 16);
            }
        }
        b.Put(cfg.Overscan > 0);
        if (cfg.Overscan > 0) b.Put((uint)(cfg.Overscan - 1), 1);
        bool colors = cfg.ColorPrimaries != 2 || cfg.Transfer != 2 || cfg.ColorMatrix != 2, signal = cfg.VideoFormat != 5 || cfg.FullRange != 0 || colors;
        b.Put(signal);
        if (signal)
        {
            b.Put((uint)cfg.VideoFormat, 3);
            b.Put(cfg.FullRange != 0);
            b.Put(colors);
            if (colors)
            {
                b.Put((byte)cfg.ColorPrimaries, 8);
                b.Put((byte)cfg.Transfer, 8);
                b.Put((byte)cfg.ColorMatrix, 8);
            }
        }
        b.Put(cfg.ChromaLocation > 0);
        if (cfg.ChromaLocation > 0)
        {
            b.PutUe((uint)cfg.ChromaLocation);
            b.PutUe((uint)cfg.ChromaLocation);
        }
        b.Put(0, 4); // neutral chroma, fields, field info, default display window
        b.Put(cfg.FrameRateNum != 0);
        if (cfg.FrameRateNum != 0)
        {
            b.Put((uint)cfg.FrameRateDen, 32);
            b.Put((uint)cfg.FrameRateNum, 32);
            b.Put(0, 2);
        }
        b.Put(false); // bitstream restriction
    }

    private static bool HasTiles(Config cfg) => cfg.TileColumns > 1 || cfg.TileRows > 1;

    /// <summary>With a slice per tile the QP goes to the slice header and the parameter set stays the same for all QPs.</summary>
    private static bool QpInSliceHeader(Config cfg) => (cfg.Slices & SliceModes.Tiles) != 0 && HasTiles(cfg);

    private static void WritePps(BitStream b, EncoderControl control)
    {
        Config cfg = control.Config;
        b.PutUe(0);
        b.PutUe(0);
        b.Put(control.DependentSlices);
        b.Put(0, 4);
        b.Put(cfg.SignHiding);
        b.Put(false);
        b.PutUe(0); // default numbers of references
        b.PutUe(0);
        b.PutSe(QpInSliceHeader(cfg) || cfg.SetQpInCu ? 0 : cfg.Qp - 26);
        b.Put(false);
        b.Put(cfg.TransformSkip);
        bool deltas = cfg.TargetBitrate > 0 || cfg.ErpAqp || cfg.RoiFile != null || cfg.SetQpInCu || cfg.Vaq != 0;
        b.Put(deltas);
        if (deltas) b.PutUe(0); // one QP per CTU
        b.PutSe(0); // chroma QP offsets
        b.PutSe(0);
        b.Put(0, 3); // slice chroma QP offsets, weighted prediction
        b.Put(cfg.Lossless);
        b.Put(HasTiles(cfg));
        b.Put(cfg.Wpp);
        if (HasTiles(cfg))
        {
            b.PutUe((uint)(cfg.TileColumns - 1));
            b.PutUe((uint)(cfg.TileRows - 1));
            bool uniform = cfg.TileColumnSplit == null && cfg.TileRowSplit == null;
            b.Put(uniform);
            if (!uniform)
            {
                for (int i = 0; i < cfg.TileColumns - 1; i++) b.PutUe((uint)(control.ColumnBoundaries[i + 1] - control.ColumnBoundaries[i] - 1));
                for (int i = 0; i < cfg.TileRows - 1; i++) b.PutUe((uint)(control.RowBoundaries[i + 1] - control.RowBoundaries[i] - 1));
            }
            b.Put(false); // loop filter across tiles
        }
        b.Put(false); // loop filter across slices
        b.Put(0b10, 2); // deblocking control without override
        b.Put(!cfg.Deblock);
        if (cfg.Deblock)
        {
            b.PutSe(cfg.DeblockBeta);
            b.PutSe(cfg.DeblockTc);
        }
        b.Put(0, 2); // scaling lists, list modification
        b.PutUe(0);
        b.Put(0, 2);
        b.TrailingBits();
    }

    private static void WriteSeiHeader(BitStream b, int type, int size)
    {
        b.Put((uint)type, 8);
        for (; size >= 255; size -= 255) b.Put(255, 8);
        b.Put((uint)size, 8);
    }

    private static void WriteVersion(BitStream b, Config cfg)
    {
        byte[] text = Encoding.ASCII.GetBytes("Kvazaar HEVC Encoder v. 2.3.2 - Copyleft 2012-2015 - http://ultravideo.cs.tut.fi/ - options:" +
            $" {cfg.Width}x{cfg.Height} deblock={(cfg.Deblock ? 1 : 0)}:{cfg.DeblockBeta}:{cfg.DeblockTc} sao={(int)cfg.Sao} intra_period={cfg.IntraPeriod} qp={cfg.Qp} ref={cfg.RefFrames}\0");
        WriteSeiHeader(b, SeiUserData, 16 + text.Length);
        foreach (byte v in EncoderUuid) b.Put(v, 8);
        foreach (byte v in text) b.Put(v, 8);
    }

    /// <summary>Writes the frame from the streams of its parts.</summary>
    public static void WriteFrame(EncoderControl control, FrameState f, StateNode main)
    {
        Config cfg = control.Config;
        BitStream b = f.Stream;
        f.FirstNal = true;
        if (cfg.AccessUnitDelimiters)
        {
            f.FirstNal = false;
            b.StartNal(NalType.AccessUnitDelimiter, 0, true);
            b.Put(f.SliceType == SliceType.I ? 0u : f.SliceType == SliceType.P ? 1u : 2u, 3);
            b.TrailingBits();
        }
        if (HasParameterSets(cfg, f.Num))
        {
            f.FirstNal = false;
            WriteParameterSets(b, control);
        }
        if (f.Num == 0 && cfg.AddEncoderInfo)
        {
            b.StartNal(NalType.PrefixSei, 0, f.FirstNal);
            f.FirstNal = false;
            WriteVersion(b, cfg);
            b.TrailingBits();
        }
        WriteChildren(control, f, main, b);
        if (cfg.Hash != PictureHash.None) WriteHash(b, cfg.Hash, f.Rec!);
    }

    private static void WriteChildren(EncoderControl control, FrameState f, StateNode node, BitStream b)
    {
        for (int i = 0; i < node.Children.Count; i++)
        {
            StateNode child = node.Children[i];
            if (child.Type == NodeType.Slice) WriteSliceHeader(b, control, f, child, true);
            else if (child.Type == NodeType.Row && (control.Config.Slices & SliceModes.Wpp) != 0 && i != 0) WriteSliceHeader(b, control, f, child, false);
            if (!child.IsLeaf) WriteChildren(control, f, child, child.Stream);
            b.Move(child.Stream);
        }
    }

    private static void WriteSliceHeader(BitStream b, EncoderControl control, FrameState f, StateNode s, bool independent)
    {
        Config cfg = control.Config;
        b.StartNal(f.NalType, 0, f.FirstNal);
        f.FirstNal = false;
        bool rows = (cfg.Slices & SliceModes.Wpp) != 0, first = s.Slice.StartRs == 0 && (!rows || s.Row == 0);
        b.Put(first);
        if (f.NalType is >= NalType.BlaWLp and <= (NalType)23) b.Put(false);
        b.PutUe(0);
        if (!first)
        {
            if (control.DependentSlices) b.Put(!independent);
            b.Put((uint)(s.Slice.StartRs + (rows ? s.Row * s.Tile.WidthInLcu : 0)), Tables.CeilLog2(control.LcuCount));
        }
        if (independent) WriteIndependentHeader(b, control, f);
        if (HasTiles(cfg) || cfg.Wpp)
        {
            int count = 0, longest = 0;
            if (s.IsLeaf) count = 1;
            else FindEntryPoints(s, ref count, ref longest);
            b.PutUe((uint)(count - 1));
            if (count > 1)
            {
                int bits = Tables.Log2(longest) + 1, written = 0;
                b.PutUe((uint)(bits - 1));
                WriteEntryPoints(b, s, count, bits, ref written);
            }
        }
        b.TrailingBits();
    }

    private static void FindEntryPoints(StateNode s, ref int count, ref int longest)
    {
        foreach (StateNode child in s.Children)
        {
            if (!child.IsLeaf)
            {
                FindEntryPoints(child, ref count, ref longest);
                continue;
            }
            count++;
            longest = Math.Max(longest, (int)(child.Stream.Bits / 8));
        }
    }

    private static void WriteEntryPoints(BitStream b, StateNode s, int count, int bits, ref int written)
    {
        foreach (StateNode child in s.Children)
        {
            if (!child.IsLeaf) WriteEntryPoints(b, child, count, bits, ref written);
            else if (++written < count) b.Put((uint)(child.Stream.Bits / 8 - 1), bits);
        }
    }

    private static void WriteIndependentHeader(BitStream b, EncoderControl control, FrameState f)
    {
        Config cfg = control.Config;
        int negative = 0, positive = 0;
        if (cfg.GopLength != 0)
        {
            for (int i = 0; i < f.Refs.Count; i++)
            {
                if (f.Refs[i].Poc < f.Poc) negative++;
                else positive++;
            }
        }
        else negative = f.Refs.Count;

        b.PutUe((uint)f.SliceType);
        if (f.NalType is not (NalType.IdrWRadl or NalType.IdrNLp))
        {
            b.Put((uint)(f.Poc & (1 << control.PocLsbBits) - 1), control.PocLsbBits);
            b.Put(false);
            b.PutUe((uint)negative);
            b.PutUe((uint)positive);
            WriteReferences(b, cfg, f, negative, -1);
            WriteReferences(b, cfg, f, positive, 1);
            if (cfg.Tmvp) b.Put(negative != 0);
        }
        if (cfg.Sao != SaoModes.None) b.Put(3, 2);
        if (f.SliceType != SliceType.I)
        {
            b.Put(true);
            b.PutUe((uint)Math.Max(0, f.RefCounts[0] - 1));
            if (f.SliceType == SliceType.B)
            {
                b.PutUe((uint)Math.Max(0, f.RefCounts[1] - 1));
                b.Put(false);
            }
            if (cfg.Tmvp && negative > 0)
            {
                if (f.SliceType == SliceType.B) b.Put(true);
                if (negative > 1) b.PutUe(0);
            }
            b.PutUe((uint)(5 - cfg.MaxMerge));
        }
        b.PutSe(cfg.SetQpInCu ? 0 : f.Qp - (QpInSliceHeader(cfg) ? 26 : cfg.Qp));
    }

    private static void WriteReferences(BitStream b, Config cfg, FrameState f, int count, int sign)
    {
        int last = 0, skipped = 0;
        for (int i = 0; i < count; i++)
        {
            int delta = 0;
            if (cfg.GopLength != 0)
            {
                GopPicture gop = cfg.Gop[f.GopOffset];
                int[] refs = sign < 0 ? gop.RefNeg : gop.RefPos;
                while (true)
                {
                    delta = i + skipped < refs.Length ? refs[i + skipped] : throw new SharpFFException(ErrorCode.Bug, "A reference picture is missing.");
                    if (Contains(f.Refs, f.Poc + sign * delta)) break;
                    skipped++;
                }
            }
            b.PutUe(cfg.GopLength != 0 ? (uint)(delta - last - 1) : 0);
            last = delta;
            b.Put(!f.IsIrap);
        }
    }

    private static bool Contains(ReferenceList refs, int poc)
    {
        for (int i = 0; i < refs.Count; i++)
        {
            if (refs[i].Poc == poc) return true;
        }
        return false;
    }

    private static void WriteHash(BitStream b, PictureHash hash, Picture rec)
    {
        b.StartNal(NalType.SuffixSei, 0, false);
        Span<byte> digest = stackalloc byte[16];
        WriteSeiHeader(b, SeiPictureHash, 1 + 3 * (hash == PictureHash.Md5 ? 16 : 4));
        b.Put(hash == PictureHash.Md5 ? 0u : 2u, 8);
        for (int plane = 0; plane < 3; plane++)
        {
            int stride = rec.PlaneStride(plane), height = rec.PlaneHeight(plane);
            if (hash == PictureHash.Checksum) b.Put(Checksum(rec.Plane(plane), stride, height), 32);
            else
            {
                // The planes have no padding between the rows.
                MD5.HashData(rec.Plane(plane).AsSpan(0, stride * height), digest);
                foreach (byte v in digest) b.Put(v, 8);
            }
        }
        b.TrailingBits();
    }

    private static uint Checksum(byte[] pixels, int width, int height)
    {
        var ramp = Vector256.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);
        var sum = Vector256<uint>.Zero;
        uint total = 0;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> row = pixels.AsSpan(y * width, width);
            byte rowMask = (byte)(y ^ y >> 8);
            int x = 0;
            var rowSum = Vector256<ushort>.Zero;
            for (; x + 32 <= width; x += 32)
            {
                Vector256<byte> v = Vector256.Create(row.Slice(x, 32)) ^ Vector256.Create((byte)(x ^ x >> 8)) ^ ramp ^ Vector256.Create(rowMask);
                rowSum += Vector256.WidenLower(v) + Vector256.WidenUpper(v);
                // 128 additions of two bytes fit into 16 bits.
                if ((x & 127 * 32) != 127 * 32) continue;
                sum += Vector256.WidenLower(rowSum) + Vector256.WidenUpper(rowSum);
                rowSum = Vector256<ushort>.Zero;
            }
            sum += Vector256.WidenLower(rowSum) + Vector256.WidenUpper(rowSum);
            for (; x < width; x++) total += (uint)(row[x] ^ (byte)(x ^ x >> 8) ^ rowMask);
        }
        return total + Vector256.Sum(sum);
    }
}
