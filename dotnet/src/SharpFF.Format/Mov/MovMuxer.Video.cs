// Port of the video, subtitle and data sample descriptions of libavformat/movenc.c and of libavformat/vpcc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Raw;
using SharpFF.Format.Matroska;
using SharpFF.Format.Mux;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    // Codec tags

    private uint DvTag(Track t)
    {
        var par = t.Par;
        var rate = par.FrameRate;
        bool coded = rate.Num != 0 && rate.Den != 0;
        if (!coded) rate = t.St!.AvgFrameRate;
        if (rate.Num == 0 || rate.Den == 0) rate = t.St!.TimeBase.Invert();
        long fps = rate.Den > 0 ? MathUtil.Rescale(rate.Num, 1, rate.Den) : 0;
        bool hz50 = fps is 25 or 50, progressive = par.FieldOrder == FieldOrder.Progressive, is422 = par.PixelFormat == PixelFormat.Yuv422p;
        if (par.FieldOrder == FieldOrder.Unknown) progressive = par.CodecTag == Fcc("dvh2") || par.CodecTag == Fcc("dvh3");
        if (par.Width == 720)
        {
            if (par.Height == 480) return Fcc(is422 ? "dv5n" : "dvc ");
            return Fcc(is422 ? "dv5p" : par.PixelFormat == PixelFormat.Yuv420p ? "dvcp" : "dvpp");
        }
        if (par.Height == 720)
        {
            if (!coded && (par.CodecTag == Fcc("dvhq") || par.CodecTag == Fcc("dvhp") || par.CodecTag == Fcc("dvh4"))) return par.CodecTag;
            return Fcc(hz50 ? "dvhq" : "dvhp");
        }
        if (par.Height == 1080)
            return par.Width == 1440 || par.Width != 1280 && hz50 ? Fcc(progressive ? "dvh2" : "dvh5") : Fcc(progressive ? "dvh3" : "dvh6");
        Log.Error("unsupported height for dv codec");
        return 0;
    }

    /// <summary>defined_frame_rate.</summary>
    private static int FrameRate(Track t) => t.St!.AvgFrameRate.Den != 0 ? (int)t.St.AvgFrameRate.ToDouble() : 0;

    private static uint XdcamTag(Track t)
    {
        var par = t.Par;
        uint tag = par.CodecTag != 0 ? par.CodecTag : Fcc("m2v1");
        bool interlaced = par.FieldOrder > FieldOrder.Progressive;
        int rate = FrameRate(t);
        char c = (par.Width, par.Height, interlaced) switch
        {
            (1280, 720, false) => rate switch { 24 => '4', 25 => '5', 30 => '1', 50 => 'a', 60 => '9', _ => '\0' },
            (1440, 1080, false) => rate switch { 24 => '6', 25 => '7', 30 => '8', _ => '\0' },
            (1440, 1080, true) => rate switch { 25 => '3', 30 => '2', _ => '\0' },
            (1920, 1080, false) => rate switch { 24 => 'd', 25 => 'e', 30 => 'f', _ => '\0' },
            (1920, 1080, true) => rate switch { 25 => 'c', 30 => 'b', _ => '\0' },
            _ => '\0',
        };
        if (c == 0) return tag;
        if (par.PixelFormat == PixelFormat.Yuv420p) return Fcc("xdv" + c);
        return par.PixelFormat == PixelFormat.Yuv422p && par.Width != 1440 ? Fcc("xd5" + c) : tag;
    }

    private static uint H264Tag(Track t)
    {
        const int Intra = 1 << 11;
        var par = t.Par;
        uint tag = par.CodecTag != 0 ? par.CodecTag : Fcc("avci");
        if (par.Profile == -99 || (par.Profile & Intra) == 0) return tag;
        bool interlaced = par.FieldOrder > FieldOrder.Progressive;
        int rate = FrameRate(t);
        string? s = null;
        if (par.PixelFormat == PixelFormat.Yuv420p10le)
            s = (par.Width, par.Height, interlaced) switch
            {
                (960, 720, false) => rate switch { 24 or 30 or 60 => "ai5p", 25 or 50 => "ai5q", _ => null },
                (1440, 1080, false) => rate switch { 24 or 30 => "ai53", 25 => "ai52", _ => null },
                (1440, 1080, true) => rate switch { 50 => "ai55", 60 => "ai56", _ => null },
                _ => null,
            };
        else if (par.PixelFormat == PixelFormat.Yuv422p10le)
            s = (par.Width, par.Height, interlaced) switch
            {
                (1280, 720, false) => rate switch { 24 or 30 or 60 => "ai1p", 25 or 50 => "ai1q", _ => null },
                (1920, 1080, false) => rate switch { 24 or 30 => "ai13", 25 => "ai12", _ => null },
                (1920, 1080, true) => rate switch { 25 or 50 => "ai15", 60 => "ai16", _ => null },
                (4096, 2160, _) or (3840, 2160, _) or (2048, 1080, _) => "aivx",
                _ => null,
            };
        return s is null ? tag : Fcc(s);
    }

    private static readonly (PixelFormat Format, string Tag, int Bps)[] s_pixelTags =
    [
        (PixelFormat.Yuyv422, "yuv2", 0), (PixelFormat.Yuyv422, "yuvs", 0), (PixelFormat.Uyvy422, "2vuy", 0), (PixelFormat.Vyu444, "v308", 0),
        (PixelFormat.Uyva, "v408", 0), (PixelFormat.V30xle, "v410", 0), (PixelFormat.Rgb555be, "raw ", 16), (PixelFormat.Rgb555le, "L555", 16),
        (PixelFormat.Rgb565le, "L565", 16), (PixelFormat.Rgb565be, "B565", 16), (PixelFormat.Gray16be, "b16g", 16), (PixelFormat.Rgb24, "raw ", 24),
        (PixelFormat.Bgr24, "24BG", 24), (PixelFormat.Argb, "raw ", 32), (PixelFormat.Bgra, "BGRA", 32), (PixelFormat.Rgba, "RGBA", 32),
        (PixelFormat.Abgr, "ABGR", 32), (PixelFormat.Rgb48be, "b48r", 48),
    ];

    private static uint RawVideoTag(Track t)
    {
        var par = t.Par;
        uint tag = par.CodecTag;
        foreach (var (f, s, bps) in s_pixelTags)
        {
            if (par.PixelFormat != f) continue;
            tag = Fcc(s);
            par.BitsPerCodedSample = bps;
            if (par.CodecTag == tag) break;
        }
        if (tag == Fcc("raw ") && par.PixelFormat != RawPixelTags.FromMovDepth(par.BitsPerCodedSample) && par.PixelFormat is not (PixelFormat.Gray or PixelFormat.None))
            Log.Error($"{PixelFormats.GetName(par.PixelFormat)} rawvideo cannot be written to mov, output file will be unreadable");
        return tag;
    }

    /// <summary>mov_get_codec_tag.</summary>
    private uint QuickTimeTag(Track t)
    {
        var par = t.Par;
        var id = par.CodecId;
        uint tag = par.CodecTag == Fcc("rtp ") ? 0 : par.CodecTag;
        if (tag != 0 && !(_strict >= 0 && (id is CodecId.Dvvideo or CodecId.Rawvideo or CodecId.H263 or CodecId.H264 or CodecId.Dnxhd or CodecId.Mpeg2video
            || Codec.Pcm.AudioUtil.BitsPerSample(id) != 0))) return tag;
        switch (id)
        {
            case CodecId.Dvvideo: return DvTag(t);
            case CodecId.Rawvideo: return RawVideoTag(t);
            case CodecId.Mpeg2video: return XdcamTag(t);
            case CodecId.H264: return H264Tag(t);
            case CodecId.Dnxhd: return Fcc(par.Profile is not (-99 or 0) ? "AVdh" : "AVdn");
        }
        if (par.CodecType == MediaType.Video)
        {
            tag = RiffTags.GetTag(IsomTables.VideoTags, id);
            if (tag == 0 && (tag = RiffTags.GetTag(RiffTags.Video, id)) != 0) Log.Warn("Using MS style video codec tag, the file may be unplayable!");
        }
        else if (par.CodecType == MediaType.Audio)
        {
            tag = RiffTags.GetTag(IsomTables.AudioTags, id);
            if (tag == 0 && RiffTags.GetTag(RiffTags.Audio, id) is not 0 and var ms)
            {
                tag = 'm' | 's' << 8 | (ms >> 8 & 0xff) << 16 | (ms & 0xff) << 24;
                Log.Warn("Using MS style audio codec tag, the file may be unplayable!");
            }
        }
        else if (par.CodecType == MediaType.Subtitle) tag = RiffTags.GetTag(IsomTables.SubtitleTags, id);
        return tag;
    }

    // Boxes

    private static void WriteGlbl(IOWriter pb, Track t)
    {
        pb.WriteU32BE((uint)t.Vos.Length + 8);
        pb.WriteTag("glbl");
        pb.Write(t.Vos);
    }

    /// <summary>vc1_unescape_buffer.</summary>
    private static byte[] Vc1Unescape(ReadOnlySpan<byte> s)
    {
        if (s.Length < 4) return s.ToArray();
        var d = new byte[s.Length];
        int n = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == 3 && i >= 2 && s[i - 1] == 0 && s[i - 2] == 0 && i < s.Length - 1 && s[i + 1] < 4) i++;
            d[n++] = s[i];
        }
        return d[..n];
    }

    /// <summary>find_next_marker (vc1_common.h).</summary>
    private static int Vc1Marker(ReadOnlySpan<byte> d, int pos)
    {
        if (d.Length - pos < 4) return d.Length;
        int i = d[pos..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return i < 0 || pos + i + 4 > d.Length ? d.Length : pos + i;
    }

    private static void WriteDvc1(IOWriter pb, Track t)
    {
        var d = t.Vos;
        bool seq = t.Vc1PacketSeq, entry = t.Vc1PacketEntry, found = false, interlace = false;
        uint level = 0;
        if (t.StartDts == FFConst.NoPts)
        {
            seq = entry = true;
            Log.Warn("moov atom written before any packets, unable to write correct dvc1 atom. Set the delay_moov flag to fix this.");
        }
        for (int start = Vc1Marker(d, 0), next; start < d.Length; start = next)
        {
            next = Vc1Marker(d, start + 4);
            if (next - start - 4 <= 0 || d[start + 3] != 0x0F) continue;
            var b = new BitReader(Vc1Unescape(d.AsSpan(start + 4, next - start - 4)));
            if (b.Read(2) != 3) return;
            found = true;
            level = b.Read(3);
            b.Skip(2 + 3 + 5 + 1 + 2 * 12 + 1);
            interlace = b.ReadBit();
        }
        if (!found) return;
        pb.WriteU32BE((uint)d.Length + 8 + 7);
        pb.WriteTag("dvc1");
        pb.WriteByte((byte)(12 << 4 | level << 1));
        int v = (int)level << 13 | (interlace ? 0 : 1 << 5) | (seq ? 0 : 1 << 4) | (entry ? 0 : 1 << 3) | (t.Vc1Slices ? 0 : 1 << 2);
        pb.WriteU16BE((ushort)v);
        var r = t.St!.AvgFrameRate;
        pb.WriteU32BE(r.Num > 0 && r.Den > 0 ? (uint)(r.Num / r.Den) : 0xffffffff);
        pb.Write(d);
    }

    /// <summary>ff_isom_write_vpcc.</summary>
    private static void WriteVpcC(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "vpcC");
        var par = t.Par;
        int profile = par.Profile, level = par.Level, size = par.Width * par.Height, chroma = -1;
        var desc = PixelFormats.TryGet(par.PixelFormat);
        if (desc is not null)
            chroma = (desc.Log2ChromaW, desc.Log2ChromaH) switch { (1, 1) => par.ChromaLocation == 1 ? 0 : 1, (1, 0) => 2, (0, 0) => 3, _ => -1 };
        if (chroma < 0) Log.Error("Unsupported pixel format");
        else
        {
            if (level == -99)
                level = size <= 0 ? 0 : size <= 36864 ? 10 : size <= 73728 ? 11 : size <= 122880 ? 20 : size <= 245760 ? 21 : size <= 552960 ? 30
                    : size <= 983040 ? 31 : size <= 2228224 ? 40 : size <= 8912896 ? 50 : size <= 35651584 ? 60 : 0;
            int depth = desc!.Comp.Length != 0 ? desc.Comp[0].Depth : 0;
            if (t.Vos.Length != 0 && (profile == -99 || depth == 0)) ParseVp9(t.Vos, ref profile, ref depth);
            if (profile == -99 && depth != 0) profile = chroma < 2 ? depth == 8 ? 0 : 2 : depth == 8 ? 1 : 3;
            if (profile == -99 || depth == 0) Log.Warn("VP9 profile and/or bit depth not set or could not be derived");
            pb.WriteU32BE(1 << 24);
            pb.WriteByte((byte)profile);
            pb.WriteByte((byte)level);
            pb.WriteByte((byte)(depth << 4 | chroma << 1 | (par.ColorRange == ColorRange.Jpeg ? 1 : 0)));
            pb.WriteByte((byte)par.ColorPrimaries);
            pb.WriteByte((byte)par.ColorTransfer);
            pb.WriteByte((byte)par.ColorSpace);
            pb.WriteU16BE(0);
        }
        End(pb, pos);
    }

    private static void ParseVp9(ReadOnlySpan<byte> d, ref int profile, ref int depth)
    {
        var b = new BitReader(d);
        if (b.Read(2) != 2) return;
        profile = b.ReadBit1();
        profile |= b.ReadBit1() << 1;
        if (profile == 3) profile += b.ReadBit1();
        if (b.ReadBit()) return;
        bool key = !b.ReadBit(), invisible = !b.ReadBit();
        b.Skip(1);
        if (key)
        {
            if (b.Read(24) != 0x498342) return;
        }
        else
        {
            if (!(invisible && b.ReadBit()) || b.Read(24) != 0x498342) return;
            if (profile < 1)
            {
                depth = 8;
                return;
            }
        }
        depth = profile <= 1 ? 8 : 10 + b.ReadBit1() * 2;
    }

    private static void WriteAvid(IOWriter pb, Track t)
    {
        var d = t.Vos;
        var par = t.Par;
        if (d.Length <= 0x2C)
        {
            Log.Warn("Could not locate DNxHD bit stream, vos_data too small");
            return;
        }
        // ff_dnxhd_parse_header_prefix
        ulong prefix = (ulong)BinaryPrimitives.ReadUInt32BigEndian(d) << 16 | (ulong)d[4] << 8, offset = prefix >> 16;
        if (prefix is not (0x000002800100 or 0x000002800200) && !((prefix & 0xFFFF0000FFFF) == 0x0300 && offset is >= 0x0280 and <= 0x2170 && (offset & 3) == 0))
        {
            Log.Warn("Could not locate DNxHD bit stream in vos_data");
            return;
        }
        uint cid = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(0x28));
        pb.WriteU32BE(24);
        pb.Write("ACLRACLR0001"u8);
        pb.WriteU32BE(par.ColorRange is ColorRange.Mpeg or ColorRange.Unspecified ? 1u : 2);
        pb.WriteU32BE(0);
        if (t.Tag == Fcc("AVdh"))
        {
            pb.WriteU32BE(32);
            pb.Write("ADHR0001"u8);
            pb.WriteU32BE(cid);
            pb.WriteU32BE((uint)(d[0x2C] >> 5 & 3));
            pb.WriteU32BE((uint)(d[0x21] >> 5 & 3));
            pb.WriteU16BE((ushort)(d[0x2C] & 1));
            pb.WriteU16BE((ushort)(d[0x2C] >> 1 & 3));
            pb.WriteU16BE((ushort)(d[7] & 1));
            pb.WriteU16BE((ushort)(d[7] >> 2 & 1));
            return;
        }
        bool interlaced = (d[5] & 2) != 0;
        pb.WriteU32BE(24);
        pb.Write("APRGAPRG0001"u8);
        pb.WriteU32BE(interlaced ? 2u : 1);
        pb.WriteU32BE(0);
        pb.WriteU32BE(120);
        pb.Write("ARESARES0001"u8);
        pb.WriteU32BE(cid);
        var sar = par.SampleAspectRatio;
        pb.WriteU32BE((uint)(sar.Num > 0 && sar.Den > 0 ? par.Width * sar.Num / sar.Den : par.Width));
        pb.WriteU32BE((uint)(interlaced ? par.Height / 2 : par.Height));
        pb.WriteU32BE(interlaced ? 2u : 1);
        pb.WriteU32BE(0);
        pb.WriteU32BE(interlaced ? 4u : par.Height == 1080 ? 5u : 6);
        Fill(pb, 80);
    }

    private static int I32(ReadOnlySpan<byte> d, int index) => BinaryPrimitives.ReadInt32LittleEndian(d[(index * 4)..]);
    /// <summary>rescale_rational of the AVRational at element index.</summary>
    private static uint Scaled(ReadOnlySpan<byte> d, int index, int b) => I32(d, index + 1) == 0 ? 0 : (uint)MathUtil.Rescale(I32(d, index), b, I32(d, index + 1));

    private static void WriteSt3d(IOWriter pb, ReadOnlySpan<byte> s)
    {
        int type = I32(s, 0);
        if (I32(s, 1) != 0 || type is not (0 or 1 or 2))
        {
            Log.Warn("Unsupported stereo_3d flags or type. st3d not written.");
            return;
        }
        pb.WriteU32BE(13);
        pb.WriteTag("st3d");
        pb.WriteU32BE(0);
        pb.WriteByte((byte)(type switch { 0 => 0, 2 => 1, _ => 2 }));
    }

    /// <param name="pb">Output.</param>
    /// <param name="s">AVSphericalMapping: projection, yaw, pitch, roll, left, top, right, bottom, padding.</param>
    private void WriteSv3d(IOWriter pb, ReadOnlySpan<byte> s)
    {
        int projection = I32(s, 0);
        if (projection is not (0 or 1 or 2))
        {
            Log.Warn($"Unsupported projection {projection}. sv3d not written.");
            return;
        }
        long pos = Begin(pb, "sv3d"), p = Begin(pb, "svhd");
        pb.WriteU32BE(0);
        pb.WriteUtf8("Lavf");
        pb.WriteByte(0);
        End(pb, p);
        p = Begin(pb, "proj");
        pb.WriteU32BE(24);
        pb.WriteTag("prhd");
        pb.WriteU32BE(0);
        for (int i = 1; i <= 3; i++) pb.WriteU32BE((uint)I32(s, i));
        if (projection == 1)
        {
            pb.WriteU32BE(20);
            pb.WriteTag("cbmp");
            pb.WriteU64BE(0);
            pb.WriteU32BE((uint)I32(s, 8));
        }
        else
        {
            pb.WriteU32BE(28);
            pb.WriteTag("equi");
            pb.WriteU32BE(0);
            foreach (int i in (ReadOnlySpan<int>)[5, 7, 4, 6]) pb.WriteU32BE((uint)I32(s, i));
        }
        End(pb, p);
        End(pb, pos);
    }

    /// <param name="pb">Output.</param>
    /// <param name="s">AVStereo3D: type, flags, view, primary_eye, baseline, horizontal_disparity_adjustment, horizontal_field_of_view.</param>
    /// <param name="sph">AVSphericalMapping.</param>
    private static void WriteVexu(IOWriter pb, ReadOnlySpan<byte> s, ReadOnlySpan<byte> sph)
    {
        if (!sph.IsEmpty && I32(sph, 0) is not (0 or 3 or 4 or 5))
        {
            Log.Warn($"Unsupported projection {I32(sph, 0)}. proj not written.");
            sph = default;
        }
        var all = s;
        if (!s.IsEmpty && (I32(s, 0) == 0 || (I32(s, 1) & 1) == 0 && I32(s, 2) == 3 && I32(s, 3) == 0 && I32(s, 4) == 0 && I32(s, 5) == 0))
        {
            Log.Warn("Unsupported stereo 3d metadata. eyes not written.");
            s = default;
        }
        if (!sph.IsEmpty || !s.IsEmpty)
        {
            long pos = Begin(pb, "vexu");
            if (!sph.IsEmpty)
            {
                pb.WriteU32BE(24);
                pb.WriteTag("proj");
                pb.WriteU32BE(16);
                pb.WriteTag("prji");
                pb.WriteU32BE(0);
                pb.WriteTag(I32(sph, 0) switch { 4 => "rect", 0 => "equi", 3 => "hequ", _ => "fish" });
            }
            if (!s.IsEmpty)
            {
                long eyes = Begin(pb, "eyes");
                pb.WriteU32BE(13);
                pb.WriteTag("stri");
                pb.WriteU32BE(0);
                pb.WriteByte((byte)(I32(s, 2) switch { 1 => 1, 2 => 2, 0 => 3, _ => 0 } | (I32(s, 1) & 1) << 3));
                if (I32(s, 3) != 0)
                {
                    pb.WriteU32BE(13);
                    pb.WriteTag("hero");
                    pb.WriteU32BE(0);
                    pb.WriteByte((byte)I32(s, 3));
                }
                if (I32(s, 4) != 0) Nested(pb, "cams", "blin", (uint)I32(s, 4));
                if (I32(s, 5) != 0) Nested(pb, "cmfy", "dadj", Scaled(s, 5, 10000));
                End(pb, eyes);
            }
            End(pb, pos);
        }
        if (all.IsEmpty || I32(all, 7) == 0) return;
        pb.WriteU32BE(12);
        pb.WriteTag("hfov");
        pb.WriteU32BE(Scaled(all, 7, 1000));

        static void Nested(IOWriter pb, string outer, string inner, uint value)
        {
            pb.WriteU32BE(24);
            pb.WriteTag(outer);
            pb.WriteU32BE(16);
            pb.WriteTag(inner);
            pb.WriteU32BE(0);
            pb.WriteU32BE(value);
        }
    }

    private static void WriteClap(IOWriter pb, Track t, uint top, uint bottom, uint left, uint right)
    {
        uint w = (uint)t.Par.Width - left - right, h = (uint)t.Height - top - bottom;
        var x = new Rational((int)((uint)t.Par.Width - w), 2) - new Rational((int)left, 1);
        var y = new Rational((int)((uint)t.Height - h), 2) - new Rational((int)top, 1);
        pb.WriteU32BE(40);
        pb.WriteTag("clap");
        foreach (uint v in (ReadOnlySpan<uint>)[w, 1, h, 1, (uint)-x.Num, (uint)x.Den, (uint)-y.Num, (uint)y.Den]) pb.WriteU32BE(v);
    }

    private static void WriteGama(IOWriter pb, Track t, double gamma)
    {
        // av_csp_approximate_eotf_gamma
        if (gamma <= 0) gamma = t.Par.ColorTransfer switch { 1 or 4 or 6 or 7 or 12 or 13 or 14 or 15 => 2.2, 5 => 2.8, 8 => 1.0, 17 => 2.6, 256 => 2.2, _ => 0 };
        if (gamma <= 1e-6)
        {
            Log.Warn("gamma value unknown, unable to write gama atom");
            return;
        }
        pb.WriteU32BE(12);
        pb.WriteTag("gama");
        pb.WriteU32BE((uint)(long)Math.Round(65536 * gamma, MidpointRounding.ToEven));
    }

    private void WriteColr(IOWriter pb, Track t, bool preferIcc)
    {
        bool mov = t.Mode == Mode.Mov;
        var par = t.Par;
        if (preferIcc)
        {
            if (SideOf(t, PacketSideDataType.IccProfile) is { } icc)
            {
                pb.WriteU32BE((uint)icc.Length + 12);
                pb.WriteTag("colr");
                pb.WriteTag("prof");
                pb.Write(icc);
                return;
            }
            Log.Verbose("no ICC profile found, will write nclx/nclc colour info instead");
        }
        bool avif = t.Mode == Mode.Avif;
        int pri = avif ? par.ColorPrimaries : Code(par.ColorPrimaries, false), trc = avif ? par.ColorTransfer : Code(par.ColorTransfer, false), mat = avif ? par.ColorSpace : Code(par.ColorSpace, !mov);
        if (mov) // ff_mov_csp_translate
        {
            if (pri == 7) pri = 6;
            if (trc is 6 or 14 or 15) trc = 1;
            if (trc is 4 or 5) trc = 2;
            if (mat == 5) mat = 6;
        }
        long pos = Begin(pb, "colr");
        pb.WriteTag(mov ? "nclc" : "nclx");
        pb.WriteU16BE((ushort)pri);
        pb.WriteU16BE((ushort)trc);
        pb.WriteU16BE((ushort)mat);
        if (!mov) pb.WriteByte((byte)(par.ColorRange == ColorRange.Jpeg ? 0x80 : 0));
        End(pb, pos);
        if (mov && par.ColorTransfer is 4 or 5 && !Has(MovFlags.WriteGama)) WriteGama(pb, t, 0);

        static int Code(int c, bool zero) => c is > 0 and < 256 || c == 0 && zero ? c : 2;
    }

    private static void WriteHdr(IOWriter pb, Track t)
    {
        if (SideOf(t, PacketSideDataType.ContentLightLevel) is { Length: >= 8 } cll)
        {
            pb.WriteU32BE(12);
            pb.WriteTag("clli");
            pb.WriteU16BE((ushort)I32(cll, 0));
            pb.WriteU16BE((ushort)I32(cll, 1));
        }
        if (SideOf(t, PacketSideDataType.MasteringDisplayMetadata) is { Length: >= 88 } m && I32(m, 20) != 0 && I32(m, 21) != 0)
        {
            pb.WriteU32BE(32);
            pb.WriteTag("mdcv");
            foreach (int i in (ReadOnlySpan<int>)[4, 6, 8, 10, 0, 2, 12, 14]) pb.WriteU16BE((ushort)Scaled(m, i, 50000));
            pb.WriteU32BE(Scaled(m, 18, 10000));
            pb.WriteU32BE(Scaled(m, 16, 10000));
        }
        if (SideOf(t, PacketSideDataType.AmbientViewingEnvironment) is { Length: >= 24 } a && I32(a, 0) != 0)
        {
            pb.WriteU32BE(16);
            pb.WriteTag("amve");
            pb.WriteU32BE(Scaled(a, 0, 10000));
            pb.WriteU16BE((ushort)Scaled(a, 2, 50000));
            pb.WriteU16BE((ushort)Scaled(a, 4, 50000));
        }
    }

    /// <summary>find_compressor, at most 31 bytes.</summary>
    private static byte[] Compressor(Track t)
    {
        var par = t.Par;
        if (t.Mode is Mode.Mov or Mode.Mp4 or Mode.Avif && Meta.Get(t.St!.Metadata, "encoder") is { } enc)
        {
            var b = Utf8Text.Encode(enc);
            int n = Math.Min(b.Length, 31);
            while (n > 0 && n < b.Length && (b[n] & 0xC0) == 0x80) n--;
            return b[..n];
        }
        if (par.CodecId != CodecId.Mpeg2video || (par.Width, par.Height) is not ((1280, 720) or (1440, 1080) or (1920, 1080))) return [];
        bool i = par.FieldOrder > FieldOrder.Progressive;
        string kind = par.PixelFormat == PixelFormat.Yuv422p ? "HD422" : par.Width == 1440 ? "HD" : "EX";
        return Utf8Text.Encode($"XDCAM {kind} {par.Height}{(i ? 'i' : 'p')}{FrameRate(t) * (i ? 2 : 1)}");
    }

    private void WriteVideo(IOWriter pb, Track t)
    {
        var par = t.Par;
        var id = par.CodecId;
        bool raw = id == CodecId.Rawvideo, mov = t.Mode == Mode.Mov, avid = false;
        bool ycbcr = id == CodecId.V210 || raw && par.PixelFormat is PixelFormat.Uyvy422 or PixelFormat.Yuyv422 or PixelFormat.Vyu444 or PixelFormat.Uyva or PixelFormat.V30xle;
        long pos = pb.Position;
        pb.WriteU32BE(0);
        pb.WriteU32LE(_encrypt ? Fcc("encv") : t.Tag);
        pb.WriteU32BE(0);
        pb.WriteU32BE(1);
        pb.WriteU16BE((ushort)(ycbcr ? 2 : 0));
        pb.WriteU16BE(0);
        if (mov)
        {
            pb.WriteTag("FFMP");
            pb.WriteU32BE(raw || ycbcr ? 0u : 0x200);
            pb.WriteU32BE(raw || ycbcr ? 0x400u : 0x200);
        }
        else Fill(pb, 12);
        pb.WriteU16BE((ushort)par.Width);
        pb.WriteU16BE((ushort)t.Height);
        pb.WriteU32BE(0x00480000);
        pb.WriteU32BE(0x00480000);
        pb.WriteU32BE(0);
        pb.WriteU16BE(1);
        var name = Compressor(t);
        pb.WriteByte((byte)name.Length);
        pb.Write(name);
        Fill(pb, 31 - name.Length);
        if (mov && id != CodecId.V210 && par.BitsPerCodedSample != 0) pb.WriteU16BE((ushort)(par.BitsPerCodedSample | (par.PixelFormat == PixelFormat.Gray ? 0x20 : 0)));
        else pb.WriteU16BE(0x18);
        if (mov && par.PixelFormat == PixelFormat.Pal8)
        {
            pb.WriteU16BE(0);
            pb.WriteU32BE(0);
            pb.WriteU16BE(0x8000);
            if (par.BitsPerCodedSample is < 0 or > 8) throw SharpFFException.InvalidArgument("invalid palette depth");
            int n = 1 << par.BitsPerCodedSample;
            pb.WriteU16BE((ushort)(n - 1));
            for (int i = 0; i < n; i++)
            {
                uint c = t.Palette[i];
                pb.WriteU16BE(0);
                for (int s = 16; s >= 0; s -= 8) pb.WriteU16BE((ushort)((c >> s & 0xff) * 0x101));
            }
        }
        else pb.WriteU16BE(0xffff);

        var vos = t.Vos;
        if (t.Tag == Fcc("mp4v")) WriteEsds(pb, t);
        else switch (id)
        {
            case CodecId.H263:
                pb.WriteU32BE(15);
                pb.Write("d263FFMP"u8);
                pb.WriteU24BE(0x000a00);
                break;
            case CodecId.Avui or CodecId.Svq3:
                pb.Write(vos);
                pb.WriteU32BE(0);
                break;
            case CodecId.Dnxhd:
                WriteAvid(pb, t);
                avid = true;
                break;
            case CodecId.Hevc:
                WriteHevcRecord(pb, t, "hvcC", false);
                if ((t.St!.Disposition & Disposition.Multilayer) != 0) WriteHevcRecord(pb, t, "lhvC", true);
                break;
            case CodecId.Vvc:
            {
                long p = Begin(pb, "vvcC");
                pb.WriteU32BE(0);
                Attempt(() => VvcConfig.Write(pb, vos, t.Tag == Fcc("vvc1")));
                End(pb, p);
                break;
            }
            case CodecId.H264 when !IsAvci(t.Tag):
            {
                long p = Begin(pb, "avcC");
                Attempt(() => NalUnits.WriteAvcC(pb, vos));
                End(pb, p);
                if (t.Mode == Mode.Ipod)
                {
                    pb.WriteU32BE(28);
                    pb.WriteTag("uuid");
                    foreach (uint v in (ReadOnlySpan<uint>)[0x6b6840f2, 0x5f244fc5, 0xba39a51b, 0xcf0323f3, 0]) pb.WriteU32BE(v);
                }
                break;
            }
            case CodecId.Evc:
            {
                long p = Begin(pb, "evcC");
                Attempt(() => MoreVideo.EvcConfig.Write(pb, vos, t.Tag == Fcc("evc1")));
                End(pb, p);
                break;
            }
            case CodecId.Apv:
            {
                long p = Begin(pb, "apvC");
                pb.WriteU32BE(0);
                (t.Apv ?? new()).Write(pb);
                End(pb, p);
                break;
            }
            case CodecId.Lcevc:
            {
                long p = Begin(pb, "lvcC");
                Attempt(() => pb.Write(Codec.Parsers.LcevcConfig.Write(vos)));
                End(pb, p);
                break;
            }
            case CodecId.Avs3:
                throw SharpFFException.NotSupported($"{CodecDescriptors.GetName(id)} in MP4 is not implemented");
            case CodecId.Vp9: WriteVpcC(pb, t); break;
            case CodecId.Av1:
                WriteAv1C(pb, t);
                break;
            case CodecId.Vc1 when vos.Length > 0: WriteDvc1(pb, t); break;
            case CodecId.Vp6f or CodecId.Vp6a: break;
            case CodecId.R10k:
                if (par.CodecTag != Fcc("R10k")) break;
                pb.WriteU32BE(12);
                pb.WriteTag("DpxE");
                pb.WriteU32BE(vos.Length >= 12 && vos.AsSpan(4, 4).SequenceEqual("DpxE"u8) ? vos[11] : 1u);
                break;
            default:
                if (vos.Length > 0) WriteGlbl(pb, t);
                break;
        }

        if (id is not (CodecId.H264 or CodecId.Mpeg4 or CodecId.Dnxhd) && par.FieldOrder is > FieldOrder.Unknown and <= FieldOrder.BT)
        {
            pb.WriteU32BE(10);
            pb.WriteTag("fiel");
            pb.WriteU16BE(par.FieldOrder switch { FieldOrder.Progressive => 0x0100, FieldOrder.TT => 0x0201, FieldOrder.BB => 0x0206, FieldOrder.TB => 0x0209, _ => 0x020e });
        }
        if (Has(MovFlags.WriteGama))
        {
            if (mov) WriteGama(pb, t, Options.GetDouble("mov_gamma", 0));
            else Log.Warn("Not writing 'gama' atom. Format is not MOV.");
        }
        bool mp4 = t.Mode == Mode.Mp4;
        if (mov || mp4 || _mode == Mode.Avif)
        {
            bool color = par.ColorPrimaries != 2 && par.ColorTransfer != 2 && par.ColorSpace != 2;
            if (color || Has(MovFlags.WriteColr) || SideOf(t, PacketSideDataType.IccProfile) is not null) WriteColr(pb, t, Has(MovFlags.PreferIcc) || !color);
            else if (mov && !Has(MovFlags.WriteGama) && par.ColorTransfer is 4 or 5) WriteGama(pb, t, 0);
            if (_mode != Mode.Avif) WriteHdr(pb, t);
        }
        else if (Has(MovFlags.WriteColr)) Log.Warn("Not writing 'colr' atom. Format is not MOV or MP4 or AVIF.");

        byte[]? stereo = SideOf(t, PacketSideDataType.Stereo3d), spherical = SideOf(t, PacketSideDataType.Spherical);
        bool unofficial = _strict <= -1;
        if (mp4)
        {
            if (stereo is not null)
            {
                if (unofficial) WriteSt3d(pb, stereo);
                else Log.Warn("Writing supported 'st3d' metadata requires -strict unofficial.");
            }
            if (spherical is not null)
            {
                if (unofficial) WriteSv3d(pb, spherical);
                else Log.Warn("Writing supported 'sv3d' metadata requires -strict unofficial.");
            }
        }
        if ((mov || mp4 && unofficial) && (stereo is not null || spherical is not null)) WriteVexu(pb, stereo, spherical);
        if (mp4)
        {
            if (SideOf(t, PacketSideDataType.DoviConf) is { } dovi)
            {
                if (unofficial)
                {
                    pb.WriteU32BE(32);
                    pb.WriteTag(dovi[2] > 10 ? "dvwC" : dovi[2] > 7 ? "dvvC" : "dvcC");
                    pb.Write(MatroskaMuxer.DoviRecord(dovi));
                }
                else Log.Warn("Not writing 'dvcC'/'dvvC' box. Requires -strict unofficial.");
            }
            if (SideOf(t, PacketSideDataType.HevcConf) is { } hvce)
            {
                if (unofficial)
                {
                    pb.WriteU32BE((uint)hvce.Length + 8);
                    pb.WriteTag("hvcE");
                    pb.Write(hvce);
                }
                else Log.Warn("Not writing 'hvcE' box. Requires -strict unofficial.");
            }
        }
        if (par.SampleAspectRatio is { Num: not 0, Den: not 0 } sar)
        {
            Rational.Reduce(out var r, sar.Num, sar.Den, int.MaxValue);
            pb.WriteU32BE(16);
            pb.WriteTag("pasp");
            pb.WriteU32BE((uint)r.Num);
            pb.WriteU32BE((uint)r.Den);
        }
        if (SideOf(t, PacketSideDataType.FrameCropping) is { Length: >= 16 } crop)
        {
            uint top = (uint)I32(crop, 0), bottom = (uint)I32(crop, 1), left = (uint)I32(crop, 2), right = (uint)I32(crop, 3);
            if ((ulong)left + right >= (ulong)par.Width || (ulong)top + bottom >= (ulong)t.Height) throw SharpFFException.InvalidArgument("Invalid cropping dimensions in stream side data");
            if ((top | bottom | left | right) != 0) WriteClap(pb, t, top, bottom, left, right);
        }
        else if (ycbcr) WriteClap(pb, t, 0, 0, 0, 0);
        t.Encryption?.WriteSinf(pb, t.Tag, _encryptionKid);
        if (_writeBtrt != 0) WriteBtrt(pb, t);
        if (avid) pb.WriteU32BE(0);
        if (_mode == Mode.Avif)
        {
            WriteCcst(pb);
            if (t != _tracks[0]) WriteAuxType(pb, "auxi");
        }
        End(pb, pos);
    }

    private static bool IsAvci(uint tag)
    {
        foreach (var s in (ReadOnlySpan<string>)["ai5p", "ai5q", "ai52", "ai53", "ai55", "ai56", "ai1p", "ai1q", "ai12", "ai13", "ai15", "ai16", "aivx", "AVin"])
            if (tag == Fcc(s)) return true;
        return false;
    }

    // Other tracks

    private void WriteSubtitle(IOWriter pb, Track t)
    {
        long pos = pb.Position;
        pb.WriteU32BE(0);
        pb.WriteU32LE(t.Tag);
        pb.WriteU32BE(0);
        pb.WriteU32BE(1);
        if (t.Par.CodecId == CodecId.Dvd_subtitle) WriteEsds(pb, t);
        else if (t.Par.CodecId == CodecId.Ttml)
        {
            if (t.Par.CodecTag == Fcc("stpp"))
            {
                pb.Write("http://www.w3.org/ns/ttml\0\0\0"u8);
            }
            else if (t.Par.CodecTag != Fcc("dfxp")) throw SharpFFException.InvalidArgument("Unknown codec tag utilized for TTML stream");
        }
        else pb.Write(t.Vos);
        if (_writeBtrt != 0) WriteBtrt(pb, t);
        End(pb, pos);
    }

    private static void WriteTmcd(IOWriter pb, Track t)
    {
        var r = t.St!.AvgFrameRate;
        if (r.Num == 0 || r.Den == 0) throw SharpFFException.InvalidArgument("avg_frame_rate not set for tmcd track.");
        int frames = (r.Num >= 0 ? r.Num + (r.Den >> 1) : r.Num - (r.Den >> 1)) / r.Den;
        if (frames > 255) throw SharpFFException.InvalidArgument($"fps {frames} is too large");
        long pos = Begin(pb, "tmcd");
        pb.WriteU32BE(0);
        pb.WriteU32BE(1);
        pb.WriteU32BE(0);
        pb.WriteU32BE(t.TimecodeFlags);
        pb.WriteU32BE(t.Timescale);
        pb.WriteU32BE((uint)MathUtil.Rescale(t.Timescale, r.Den, r.Num));
        pb.WriteByte((byte)frames);
        pb.WriteByte(0);
        if (t.Mode != Mode.Mp4 && Meta.Get(t.St.Metadata, "reel_name") is { Length: > 0 } reel)
        {
            var b = Utf8Text.Encode(reel);
            if (b.Length >= 65535) pb.WriteU16BE(0);
            else
            {
                pb.WriteU32BE((uint)b.Length + 12);
                pb.WriteTag("name");
                pb.WriteU16BE((ushort)b.Length);
                pb.WriteU16BE((ushort)t.Language);
                pb.Write(b);
            }
        }
        else pb.WriteU16BE(0);
        End(pb, pos);
    }

    private void WriteStsd(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "stsd");
        pb.WriteU32BE(0);
        pb.WriteU32BE((uint)t.ExtraData.Count);
        int last = t.StsdIndex;
        uint ctag = t.Par.CodecTag;
        for (t.StsdIndex = 0; t.StsdIndex < t.ExtraData.Count; t.StsdIndex++)
        {
            if (t.Par.CodecType == MediaType.Video) WriteVideo(pb, t);
            else if (t.Par.CodecType == MediaType.Audio) WriteAudio(pb, t);
            else if (t.Par.CodecType == MediaType.Subtitle) WriteSubtitle(pb, t);
            else if (ctag == Fcc("tmcd")) WriteTmcd(pb, t);
            else if (ctag == Fcc("gpmd") || t.Tag == Fcc("djmd") || t.Tag == Fcc("dbgi"))
            {
                pb.WriteU32BE(20);
                pb.WriteU32LE(ctag == Fcc("gpmd") ? ctag : t.Tag);
                pb.WriteU32BE(0);
                pb.WriteU32BE(1);
                pb.WriteU32BE(0);
            }
        }
        t.StsdIndex = last;
        long end = pb.Position;
        pb.Seek(pos);
        pb.WriteU32BE((uint)(end - pos));
        pb.Seek(pos + 8);
        pb.WriteByte((byte)t.EntryVersion);
        pb.Seek(end);
    }
}
