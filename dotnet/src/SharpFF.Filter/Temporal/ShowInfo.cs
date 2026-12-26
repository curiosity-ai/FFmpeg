// Port of libavfilter/vf_showinfo.c (LGPL-2.1-or-later). Side data whose layout the port does not have is shown with its size only.
using System.Buffers.Binary;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class ShowInfoFilter : VideoFilter
{
    private static readonly string?[] s_transfer = ["reserved", "bt709", null, "reserved", "bt470m", "bt470bg", "smpte170m", "smpte240m", "linear", "log100", "log316", "iec61966-2-4", "bt1361e", "iec61966-2-1", "bt2020-10", "bt2020-12", "smpte2084", "smpte428", "arib-std-b67"];
    private static readonly string?[] s_space = ["gbr", "bt709", null, "reserved", "fcc", "bt470bg", "smpte170m", "smpte240m", "ycgco", "bt2020nc", "bt2020c", "smpte2085", "chroma-derived-nc", "chroma-derived-c", "ictcp", "ipt-c2", "ycgco-re", "ycgco-ro"];
    private static readonly string?[] s_primaries = ["reserved", "bt709", null, "reserved", "bt470m", "bt470bg", "smpte170m", "smpte240m", "film", "bt2020", "smpte428", "smpte431", "smpte432"];
    private static readonly string[] s_location = ["unspecified", "left", "center", "topleft", "top", "bottomleft", "bottom"];
    private static readonly string[] s_sideData = ["AVPanScan", "ATSC A53 Part 4 Closed Captions", "Stereo 3D", "AVMatrixEncoding", "Metadata relevant to a downmix procedure", "AVReplayGain", "3x3 displaymatrix",
        "Active format description", "Motion vectors", "Skip samples", "Audio service type", "Mastering display metadata", "GOP timecode", "Spherical Mapping", "Content light level metadata", "ICC profile",
        "SMPTE 12-1 timecode", "HDR Dynamic Metadata SMPTE2094-40 (HDR10+)", "Regions Of Interest", "Video encoding parameters", "H.26[45] User Data Unregistered SEI message", "Film grain parameters",
        "Bounding boxes for object detection and classification", "Dolby Vision RPU Data", "Dolby Vision Metadata", "HDR Dynamic Metadata CUVA 005.1 2021 (Vivid)", "Ambient viewing environment", "Encoding video hint",
        "LCEVC NAL data", "View ID", "3D Reference Displays Information", "EXIF metadata", "HDR Dynamic Metadata SMPTE2094-50", "IAMF Mix Gain Parameter Data", "IAMF Demixing Info Parameter Data",
        "IAMF Recon Gain Info Parameter Data", "RAW camera color parameters", "Downmix Matrix", "Gain map parameters"];

    protected internal override void ConfigureInput(Link l) => Info($"config in time_base: {l.TimeBase}, frame_rate: {l.FrameRate}");
    // the C code prints the output before it is set
    protected internal override void ConfigureOutput(Link o) => Info("config out time_base: 0/0, frame_rate: 0/0");

    private static string? Of(string?[] t, int v) => (uint)v < (uint)t.Length ? t[v] : null;

    protected override void OnFrame(int pad, Frame f)
    {
        if (!WantInfo) { Send(0, f); return; }
        var d = In.Desc;
        var tb = In.TimeBase;
        var s = new StringBuilder();
        s.Append(Inv($"n:{In.FrameCount,4} pts:{PtsString(f.Pts),7} pts_time:{TimeString(f.Pts, tb),-7} duration:{f.Duration,7} duration_time:{TimeString(f.Duration, tb),-7} fmt:{d.Name} cl:{Of(s_location, f.ChromaLocation)} "));
        char inter = (f.Flags & FrameFlags.Interlaced) == 0 ? 'P' : (f.Flags & FrameFlags.TopFieldFirst) != 0 ? 'T' : 'B';
        s.Append(Inv($"sar:{f.SampleAspectRatio} s:{f.Width}x{f.Height} i:{inter} iskey:{(f.IsKey ? 1 : 0)} type:{TypeChar(f.PictureType)} "));
        if (Options.B("checksum")) Checksums(f, d, s);
        Info(s.ToString());
        foreach (var x in f.SideData ?? []) if ((uint)x.Type < (uint)s_sideData.Length) Lines($"  side data - {s_sideData[x.Type]}: {Describe(x)}\n");
        string range = f.ColorRange switch { ColorRange.Mpeg => "tv", ColorRange.Jpeg => "pc", _ => "unknown" };
        Info($"color_range:{range} color_space:{Of(s_space, f.ColorSpace) ?? "unknown"} color_primaries:{Of(s_primaries, f.ColorPrimaries) ?? "unknown"} color_trc:{Of(s_transfer, f.ColorTransfer) ?? "unknown"}");
        if (d.Has(PixFmtFlags.Alpha)) Info($"alpha_mode:{f.AlphaMode switch { 1 => "premultiplied", 2 => "straight", _ => "unspecified" }}");
        Send(0, f);
    }

    private void Checksums(Frame f, PixFmtDescriptor d, StringBuilder s)
    {
        uint all = 0;
        string sums = "", mean = "", dev = "";
        int depth = d.Comp[0].Depth;
        for (int p = 0; p < (d.Has(PixFmtFlags.Palette) ? 1 : f.PlaneCount); p++)
        {
            int h = p is 1 or 2 ? MathUtil.CeilRShift(f.Height, d.Log2ChromaH) : f.Height, n = d.LineSize(p, f.Width);
            uint a = 0;
            long sum = 0, squares = 0, count = (long)(n >> (depth > 8 ? 1 : 0)) * h;
            for (int y = 0; y < h; y++)
            {
                var r = f.Row(p, y, n);
                a = Adler32.Update(a, r);
                all = Adler32.Update(all, r);
                if (depth <= 8) foreach (byte b in r) { sum += b; squares += b * b; }
                else
                    for (int i = 0; i + 1 < n; i += 2)
                    {
                        uint v = d.Has(PixFmtFlags.BigEndian) ? BinaryPrimitives.ReadUInt16BigEndian(r[i..]) : BinaryPrimitives.ReadUInt16LittleEndian(r[i..]);
                        sum += v;
                        squares += v * v;
                    }
            }
            string sep = p > 0 ? " " : "";
            sums += sep + a.ToString("X8");
            mean += Inv($"{sep}{(sum + count / 2) / count}");
            dev += sep + CFloat(Math.Sqrt((squares - sum * (double)sum / count) / count), 1).PadLeft(3);
        }
        s.Append($"checksum:{all:X8} plane_checksum:[{sums}] mean:[{mean}] stdev:[{dev}]");
    }

    /// <summary>ff_filter_log_lines, for lines that are not too long.</summary>
    private void Lines(string s)
    {
        foreach (var line in s[..^1].Split('\n')) Info(line);
    }

    private static string NameOf(string[] names, int i) => (uint)i < (uint)names.Length ? names[i] : "unknown";

    private string Describe(SideData x)
    {
        byte[] d = x.Data;
        double Q(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o)) / (double)BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o + 4));
        int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o));
        string F(int o, int n) => CFloat(Q(o), n);
        return x.Type switch
        {
            2 => Stereo(d),
            12 when d.Length >= 8 => GopTimecode((uint)I(0)),
            18 when d.Length >= 28 => Regions(d),
            19 when d.Length >= 64 => EncoderParameters(d),
            20 when d.Length >= 16 => UserData(d),
            29 when d.Length >= 4 => $"view id: {I(0)}\n",
            DisplayMatrix.FrameSideDataType when d.Length >= 36 => $"rotation of {CFloat(DisplayMatrix.RawRotation(d), 2)} degrees",
            7 when d.Length >= 1 => $"value of {d[0]}",
            11 when d.Length >= 88 => $"has_primaries:{I(80)} has_luminance:{I(84)} r({F(0, 4)},{F(8, 4)}) g({F(16, 4)},{F(24, 4)}) b({F(32, 4)} {F(40, 4)}) wp({F(48, 4)}, {F(56, 4)}) min_luminance={F(64, 6)}, max_luminance={F(72, 6)}",
            14 when d.Length >= 8 => $"MaxCLL={I(0)}, MaxFALL={I(4)}",
            26 when d.Length >= 24 => $"ambient_illuminance={F(0, 6)}, ambient_light_x={F(8, 6)}, ambient_light_y={F(16, 6)}",
            _ => $"({d.Length} bytes)",
        };
    }

    private static readonly string[] s_stereoTypes = ["2D", "side by side", "top and bottom", "frame alternate", "checkerboard", "side by side (quincunx subsampling)", "interleaved lines", "interleaved columns", "unspecified"];
    private static readonly string[] s_stereoViews = ["packed", "left", "right", "unspecified"], s_eyes = ["none", "left", "right"];

    private static string Stereo(byte[] data)
    {
        // some decoders only give the beginning, which has the type
        byte[] d = data.Length >= 36 ? data : [.. data, .. new byte[36 - data.Length]];
        int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o));
        var s = new StringBuilder("type - ").Append(NameOf(s_stereoTypes, I(0)));
        if ((I(4) & 1) != 0) s.Append(" (inverted)");
        s.Append($", view - {NameOf(s_stereoViews, I(8))}, primary_eye - {NameOf(s_eyes, I(12))}");
        if (I(16) != 0) s.Append(Inv($", baseline: {(uint)I(16)}"));
        if (I(20) != 0 && I(24) != 0) s.Append(", horizontal_disparity_adjustment: ").Append(CFloat(I(20) / (double)I(24), 4));
        if (I(28) != 0 && I(32) != 0) s.Append(", horizontal_field_of_view: ").Append(CFloat(I(28) / (double)I(32), 3));
        return s.ToString();
    }

    /// <summary>av_timecode_make_mpeg_tc_string.</summary>
    private static string GopTimecode(uint t) => Inv($"{t >> 19 & 31:00}:{t >> 13 & 63:00}:{t >> 6 & 63:00}{((t & 1 << 24) != 0 ? ';' : ':')}{t & 63:00}");

    private static string Regions(ReadOnlySpan<byte> d)
    {
        int size = BinaryPrimitives.ReadInt32LittleEndian(d);
        var s = new StringBuilder();
        Span<int> v = stackalloc int[7];
        for (int i = 0; size >= 28 && d.Length >= size; i++, d = d[size..])
        {
            for (int k = 0; k < 7; k++) v[k] = BinaryPrimitives.ReadInt32LittleEndian(d[(4 * k)..]);
            s.Append(Inv($"index: {i}, region: ({v[3]}, {v[1]}) -> ({v[4]}, {v[2]}), qp offset: {v[5]}/{v[6]}.\n"));
        }
        return s.ToString();
    }

    private static string EncoderParameters(ReadOnlySpan<byte> d)
    {
        var s = new StringBuilder(Inv($"type {BinaryPrimitives.ReadInt32LittleEndian(d[24..])}; "));
        int qp = BinaryPrimitives.ReadInt32LittleEndian(d[28..]);
        if (qp != 0) s.Append(Inv($"qp={qp}; "));
        for (int i = 0; i < 8; i++)
        {
            int delta = BinaryPrimitives.ReadInt32LittleEndian(d[(32 + 4 * i)..]);
            if (delta != 0) s.Append(Inv($"delta_qp[{i >> 1}][{i & 1}]={delta}; "));
        }
        uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(d);
        if (blocks != 0) s.Append(Inv($"{blocks} blocks; "));
        return s.ToString();
    }

    private string UserData(byte[] d)
    {
        bool ascii = Options.B("udu_sei_as_ascii");
        var s = new StringBuilder("UUID=").Append(new Guid(d.AsSpan(0, 16), true).ToString("D")).Append("\nUser Data=");
        foreach (byte c in d.AsSpan(16))
            if (ascii && c is >= 32 and < 127) s.Append((char)c);
            else s.Append(ascii ? "\\x" : "").Append(c.ToString("x2"));
        return s.Append('\n').ToString();
    }
}
