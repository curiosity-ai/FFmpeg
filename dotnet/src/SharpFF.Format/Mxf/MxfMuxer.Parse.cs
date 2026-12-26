// Port of the frame inspectors of libavformat/mxfenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.H264;
using SharpFF.Codec.LosslessVideo;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

internal sealed partial class MxfMuxer
{
    private void ParseProres(CodecParameters par, Track t, ReadOnlySpan<byte> d)
    {
        if (_written) return;
        if (par.Profile is < 0 or > 5) throw Bad($"unsupported prores profile {par.Profile}");
        t.Codec = new UInt128(0x060e2b340401010d, 0x0401020203060100 + ((ulong)par.Profile << 8));
        if (d.Length >= 25 && d.Slice(4, 4).SequenceEqual("icpf"u8))
        {
            int mode = d[20] >> 2 & 3;
            if (d[22] != 0) t.Primaries = d[22];
            if (d[23] != 0 && (d[23] != 1 || par.ColorTransfer is not (6 or 14 or 15))) t.Trc = d[23];
            if (d[24] != 0) t.Space = d[24];
            if (par.FieldOrder != FieldOrder.Progressive && mode is 1 or 2 && par.FieldOrder != FieldOrder.Progressive) (t.Interlaced, t.FieldDominance, t.DisplayF2Offset) = (true, 1, mode == 2 ? -1 : 0);
        }
        t.FrameSize = d.Length;
    }

    private void ParseDnxhd(CodecParameters par, Track t, ReadOnlySpan<byte> d)
    {
        if (_written) return;
        if (d.Length < 0x2d) throw Bad("dnxhd frame too small");
        t.Cid = BinaryPrimitives.ReadInt32BigEndian(d[0x28..]);
        int i = Array.FindIndex(MxfTables.Dnxhd, x => x.Cid == t.Cid);
        if (i < 0) throw Bad($"unsupported dnxhd frame, compression id {t.Cid}");
        (t.Codec, t.Interlaced) = (MxfTables.Dnxhd[i].Codec, MxfTables.Dnxhd[i].Interlaced);
        t.Aspect = t.Cid >= 1270 ? Rational.Reduce(par.Width, par.Height, int.MaxValue) : new(16, 9);
        t.FrameSize = d.Length;
        bool rgb = t.Cid is 1270 or 1256 && (d[0x2c] & 0x41) == 0x41;
        if (rgb) t.DescriptorKey = MxfTables.RgbaDescriptorKey;
        int clv = d[0x2c] >> 1 & 3;
        if (clv >= 3) return;
        if (clv != 0 && par.ColorPrimaries == 2) par.ColorPrimaries = 9;
        if (par.ColorSpace == 2) par.ColorSpace = rgb ? 0 : clv switch { 0 => 1, 1 => 9, _ => 10 };
        if (rgb && par.ColorRange == ColorRange.Unspecified) par.ColorRange = ColorRange.Mpeg;
    }

    private void ParseDv(CodecParameters par, Track t, ReadOnlySpan<byte> d)
    {
        if (_written) return;
        if (d.Length < 120000) throw Bad("DV frame too small");
        int apt = d[4] & 7, pal = d[448 + 3] >> 5 & 1, stype = d[448 + 3] & 0x1f;
        var vsc = d[Offset(0)..];
        for (int i = 1; vsc[0] != 0x61; i++)
        {
            int o = Offset(i);
            if (o > Math.Min(d.Length, 576000) - 5) break;
            if (d[o] == 0x61) vsc = d[o..];
        }
        bool found = vsc[0] == 0x61;
        int disp = vsc[2] & 7;
        t.Aspect = found && (disp == 2 ? apt != 0 || (vsc[3] & 3) != 1 : apt == 0 && disp == 7) ? new(16, 9) : new(4, 3);
        t.Interlaced = stype == 0x14 ? par.FieldOrder != FieldOrder.Progressive : (vsc[3] >> 4 & 1) != 0;
        if (t.Interlaced && found && (vsc[3] & 0x80) != 0 && par.Height is 480 or 576 or 1080 && t.Interlaced && found && (vsc[3] & 0x80) != 0) t.FieldDominance = (vsc[3] & 0x40) != 0 ? 1 : 2;
        int index = stype switch { 0x18 => 8, 0x14 => 6, 0x04 => 4, _ => apt == 0 ? 0 : 2 };
        if (stype == 0x18) t.Interlaced = false;
        (t.Container, t.Codec) = MxfTables.Dv[index + pal];
        t.FrameSize = d.Length;

        static int Offset(int i) => i * 12000 + ((i & 1) != 0 ? 80 * 3 + 8 : 80 * 5 + 53);
    }

    private void ParseH264(CodecParameters par, Track t, ReadOnlySpan<byte> d, ref IndexItem e)
    {
        AvcSps? sps = null;
        int extra = 512;
        var rest = d;
        while (true)
        {
            int start = rest.IndexOf("\0\0\x01"u8);
            if (start < 0 || start + 4 >= rest.Length) break;
            int type = rest[start + 3] & 0x1f;
            rest = rest[(start + 4)..];
            if (type == 7)
            {
                e.Flags |= 0x40;
                if (_written) continue;
                int end = rest.IndexOf("\0\0\x01"u8);
                if (end < 0) end = rest.Length;
                else if (end > 0 && rest[end - 1] == 0) end--;
                sps = AvcSps.Parse(rest[..end]);
                t.Aspect = Rational.Reduce(par.Width * sps.Sar.Num, par.Height * sps.Sar.Den, 1024 * 1024);
                t.Interlaced = !sps.FrameMbsOnly;
                if (sps.VideoSignalType)
                {
                    t.Range = sps.FullRange ? ColorRange.Jpeg : ColorRange.Mpeg;
                    if (sps.ColourDescription) (t.Primaries, t.Trc, t.Space) = (sps.Primaries, sps.Transfer, sps.Matrix);
                }
                rest = rest[end..];
            }
            else if (type == 8)
            {
                if ((e.Flags & 0x40) == 0) continue;
                e.Flags |= 0x80;
                extra = 0;
            }
            else if (type == 5)
            {
                e.Flags |= 4;
                break;
            }
            else if (type == 1)
            {
                var br = new BitReader(rest);
                Ue(ref br);
                int slice = Ue(ref br) % 5;
                if (slice == 0) e.Flags |= 0x26;
                else if (slice == 1) e.Flags |= 0x33;
                break;
            }
        }
        if (_written) return;
        if (sps is null) t.Interlaced = par.FieldOrder != FieldOrder.Progressive;
        int size = d.Length + extra, intra = (sps?.ConstraintSetFlags ?? 0) >> 3 & 1;
        UInt128 codec = 0;
        bool avcIntra = false;
        foreach (var x in MxfTables.H264)
        {
            if (size == x.FrameSize && t.Interlaced == x.Interlaced)
            {
                codec = x.Codec;
                t.Aspect = new(16, 9);
                par.Profile = x.Profile;
                avcIntra = _cbr = true;
                t.FrameSize = d.Length;
                if (t.Interlaced) t.FieldDominance = 1;
                break;
            }
            if (sps is null || x.FrameSize != 0 || x.Profile != sps.ProfileIdc || x.IntraOnly >= 0 && x.IntraOnly != intra) continue;
            codec = x.Codec;
            (par.Profile, par.Level) = (sps.ProfileIdc, sps.LevelIdc);
        }
        if (codec == 0) throw Bad("h264 profile not supported");
        t.Codec = codec;
        if (avcIntra)
        {
            t.DescriptorKey = MxfTables.MpegvideoDescriptorKey;
            return;
        }
        t.SubDescriptor = SetId.AvcSubDescriptor;
        if (!t.Interlaced) return;
        var parser = new H264Parser();
        parser.Configure(new CodecParameters { CodecType = MediaType.Video, CodecId = CodecId.H264 });
        parser.ParseComplete(d);
        if (parser.IsFrame) t.FieldDominance = parser.Par?.FieldOrder switch { FieldOrder.TT or FieldOrder.BT => 1, FieldOrder.BB or FieldOrder.TB => 2, _ => t.FieldDominance };

        static int Ue(ref BitReader b)
        {
            int z = 0;
            while (z < 32 && !b.ReadBit()) z++;
            return z is 0 or 32 ? 0 : (int)((1u << z) - 1 + b.Read(z)) & int.MaxValue;
        }
    }

    private void ParseFfv1(CodecParameters par, Track t, ReadOnlySpan<byte> d)
    {
        t.FrameSize = d.Length;
        if (_written) return;
        (t.Version, t.Micro) = Ffv1Info.ReadVersion(par, d);
        t.Codec = MxfTables.Ffv1Codec[t.Version];
        t.SubDescriptor = SetId.Ffv1SubDescriptor;
        if (par.FieldOrder > FieldOrder.Progressive)
        {
            t.Interlaced = true;
            // C compares the order with a truth value here, so this is always 2
            t.FieldDominance = 2;
        }
        t.Aspect = Rational.Reduce(par.Width * par.SampleAspectRatio.Num, par.Height * par.SampleAspectRatio.Den, int.MaxValue);
        if (PixelFormats.Get(par.PixelFormat).Has(PixFmtFlags.Rgb)) t.DescriptorKey = MxfTables.RgbaDescriptorKey;
    }

    private void ParseJpeg2000(CodecParameters par, Track t, ReadOnlySpan<byte> d)
    {
        if (d.Length < 2 || BinaryPrimitives.ReadUInt16BigEndian(d) != 0xff4f) throw Bad("MXF requires a raw JPEG 2000 codestream starting with SOC");
        if (_written) return;
        if (d.Length < 4 || BinaryPrimitives.ReadUInt16BigEndian(d[2..]) != 0xff51) throw Bad("Mandatory SIZ marker is not found");
        if (d.Length - 4 < 38) throw Bad("The provided JPEG 2000 SIZ marker segment is too short");
        var desc = PixelFormats.Get(par.PixelFormat);
        var j = new J2kInfo { Header = d.Slice(6, 34).ToArray(), Components = BinaryPrimitives.ReadUInt16BigEndian(d[40..]) };
        if (j.Components is 0 or > 4) throw Bad("Invalid number of JPEG 2000 components");
        if (j.Components != desc.NbComponents) throw Bad("Incompatible number of JPEG 2000 components");
        if (d.Length - 42 < 3 * j.Components) throw Bad("The provided JPEG 2000 SIZ marker segment is too short");
        d.Slice(42, 3 * j.Components).CopyTo(j.ComponentSizes);
        t.FrameSize = d.Length;
        (t.J2k, t.SubDescriptor) = (j, SetId.Jpeg2000SubDescriptor);
        if (j.Components != 3) return;
        ReadOnlySpan<byte> codes = "YUV"u8;
        Span<int> depth = stackalloc int[3];
        for (int i = 0; i < 3; i++) depth[i] = (j.ComponentSizes[3 * i] & 0x7f) + 1;
        int min = Math.Min(depth[0], Math.Min(depth[1], depth[2])), max = Math.Max(depth[0], Math.Max(depth[1], depth[2]));
        bool xyz = desc.Has(PixFmtFlags.Xyz);
        if (xyz || desc.Has(PixFmtFlags.Rgb))
        {
            if (max > (xyz ? 12 : 16) || min < 8 && (par.ColorRange == ColorRange.Mpeg || xyz)) throw SharpFFException.NotSupported("JPEG 2000 component depths in MXF");
            t.DescriptorKey = MxfTables.RgbaDescriptorKey;
            j.Depth = max;
            codes = xyz ? [0xD8, 0xD9, 0xDA] : par.PixelFormat is PixelFormat.Bgr24 or PixelFormat.Bgr48be or PixelFormat.Bgr48le ? "BGR"u8 : "RGB"u8;
        }
        else if (min == max && max is >= 8 and <= 16) j.Depth = max;
        for (int i = 0; i < 3; i++) (j.Layout[2 * i], j.Layout[2 * i + 1]) = (codes[i], (byte)depth[i]);
    }

    private static UInt128 Mpeg2Codec(CodecParameters par) => (par.Profile, par.Level) switch
    {
        (4, 8) => MxfTables.Mpeg2Codec[1],
        (4, 4) => MxfTables.Mpeg2Codec[5],
        (4, 6) => MxfTables.Mpeg2Codec[9],
        (0, 5) => MxfTables.Mpeg2Codec[3],
        (0, 2) => MxfTables.Mpeg2Codec[7],
        _ => throw SharpFFException.InvalidData("MPEG-2 profile and level are not supported in MXF"),
    };

    private void ParseMpeg2(CodecParameters par, Track t, ReadOnlySpan<byte> d, ref IndexItem e)
    {
        bool sequenceExtension = false;
        // positions are those of the byte that completes a start code
        for (int i = 0; ;)
        {
            int p = d[i..].IndexOf("\0\0\x01"u8);
            if (p < 0 || (i += p + 3) >= d.Length - 4) break;
            switch (d[i])
            {
                case 0xb5:
                    if (i + 6 < d.Length && (d[i + 1] & 0xf0) == 0x10)
                    {
                        (par.Profile, par.Level, t.LowDelay) = (d[i + 1] & 7, d[i + 2] >> 4, d[i + 6] >> 7);
                        if (!_written) (t.Interlaced, sequenceExtension) = ((d[i + 2] & 8) == 0, true);
                    }
                    else if (i + 4 < d.Length && (d[i + 1] & 0xf0) == 0x20)
                    {
                        if (!_written && (d[i + 1] & 1) != 0) (t.Primaries, t.Trc, t.Space) = (d[i + 2], d[i + 3], d[i + 4]);
                    }
                    else if (i + 5 < d.Length && (d[i + 1] & 0xf0) == 0x80)
                    {
                        if (!_written)
                        {
                            int structure = d[i + 3] & 3;
                            if (!sequenceExtension) t.Interlaced = (d[i + 5] & 0x80) == 0;
                            if (t.Interlaced) t.FieldDominance = structure == 3 ? (d[i + 4] & 0x80) == 0 ? 2 : 1 : structure;
                        }
                        i = d.Length;
                    }
                    break;
                case 0xb8:
                    t.ClosedGop = (d[i + 4] >> 6 & 1) != 0;
                    if (!t.ClosedGop) t.SeqClosedGop = 0;
                    else
                    {
                        if (t.SeqClosedGop == -1) t.SeqClosedGop = 1;
                        if ((e.Flags & 0x40) != 0) e.Flags |= 0x80;
                    }
                    break;
                case 0xb3:
                    e.Flags |= 0x40;
                    t.Aspect = (d[i + 4] >> 4) switch { 2 => new(4, 3), 3 => new(16, 9), 4 => new(221, 100), _ => Rational.Reduce(par.Width, par.Height, 1024 * 1024) };
                    break;
                case 0:
                    e.TemporalRef = (ushort)(d[i + 1] << 2 | d[i + 2] >> 6);
                    switch (d[i + 2] >> 3 & 7)
                    {
                        case 0: throw Bad("invalid MPEG-2 picture type");
                        case 2:
                            e.Flags |= 0x22;
                            t.ClosedGop = false;
                            break;
                        case 3:
                            e.Flags |= t.ClosedGop ? (byte)0x13 : (byte)0x33;
                            t.TemporalReordering = -1;
                            break;
                    }
                    break;
            }
            if (i >= d.Length) break;
        }
        if (IsD10) return;
        t.Codec = Mpeg2Codec(par);
        t.DescriptorKey = MxfTables.MpegvideoDescriptorKey;
    }
}
