// Port of libavformat/yuv4mpegdec.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Core;

public sealed class Yuv4MpegDemuxer : Demuxer
{
    // C uses prefix matching in this order. Chroma location: 1 left, 2 center, 3 topleft.
    private static readonly (string Name, PixelFormat Fmt, int Loc)[] s_formats =
    [
        ("420jpeg", PixelFormat.Yuv420p, 2), ("420mpeg2", PixelFormat.Yuv420p, 1), ("420paldv", PixelFormat.Yuv420p, 3),
        ("420p16", PixelFormat.Yuv420p16le, 0), ("422p16", PixelFormat.Yuv422p16le, 0), ("444p16", PixelFormat.Yuv444p16le, 0),
        ("420p14", PixelFormat.Yuv420p14le, 0), ("422p14", PixelFormat.Yuv422p14le, 0), ("444p14", PixelFormat.Yuv444p14le, 0),
        ("420p12", PixelFormat.Yuv420p12le, 0), ("422p12", PixelFormat.Yuv422p12le, 0), ("444p12", PixelFormat.Yuv444p12le, 0),
        ("420p10", PixelFormat.Yuv420p10le, 0), ("422p10", PixelFormat.Yuv422p10le, 0), ("444p10", PixelFormat.Yuv444p10le, 0),
        ("420p9", PixelFormat.Yuv420p9le, 0), ("422p9", PixelFormat.Yuv422p9le, 0), ("444p9", PixelFormat.Yuv444p9le, 0),
        ("420", PixelFormat.Yuv420p, 2), ("411", PixelFormat.Yuv411p, 0), ("422", PixelFormat.Yuv422p, 0),
        ("444alpha", PixelFormat.Yuva444p, 0), ("444", PixelFormat.Yuv444p, 0), ("mono16", PixelFormat.Gray16le, 0),
        ("mono12", PixelFormat.Gray12le, 0), ("mono10", PixelFormat.Gray10le, 0), ("mono9", PixelFormat.Gray9le, 0), ("mono", PixelFormat.Gray, 0),
    ];
    private int _packetSize;
    private long _dataOffset;

    public static int Probe(ReadOnlySpan<byte> d) => d.StartsWith("YUV4MPEG2"u8) ? 100 : 0;

    private string ReadLine(int max)
    {
        var sb = new StringBuilder();
        while (sb.Length <= max)
        {
            byte c = IO.ReadByte();
            if (IO.Eof) return "";
            if (c == '\n') return sb.ToString();
            sb.Append((char)c);
        }
        throw SharpFFException.InvalidArgument("Header too large.");
    }

    public override void ReadHeader()
    {
        var tokens = ReadLine(127).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens[0] != "YUV4MPEG2") throw SharpFFException.InvalidArgument("Invalid magic number for yuv4mpeg.");
        var st = NewStream();
        var par = st.Par;
        var (rate, aspect) = (new Rational(0, 0), new Rational(0, 0));
        PixelFormat fmt = PixelFormat.None, alt = PixelFormat.None;
        foreach (var t in tokens.AsSpan(1))
        {
            var v = t.AsSpan(1);
            switch (t[0])
            {
                case 'W': par.Width = int.Parse(v, CultureInfo.InvariantCulture); break;
                case 'H': par.Height = int.Parse(v, CultureInfo.InvariantCulture); break;
                case 'C':
                    fmt = Match(t[1..], par);
                    if (fmt == PixelFormat.None) throw SharpFFException.InvalidData("YUV4MPEG stream contains an unknown pixel format.");
                    break;
                case 'I':
                    par.FieldOrder = t.Length < 2 ? throw SharpFFException.InvalidArgument("YUV4MPEG has invalid header.") : t[1] switch
                    {
                        '?' => FieldOrder.Unknown, 'p' => FieldOrder.Progressive, 't' => FieldOrder.TT, 'b' => FieldOrder.BB,
                        'm' => throw SharpFFException.NotSupported("YUV4MPEG stream contains mixed interlaced and non-interlaced frames."),
                        _ => throw SharpFFException.InvalidArgument("YUV4MPEG has invalid header."),
                    };
                    break;
                case 'F': rate = ParseRatio(v); break;
                case 'A': aspect = ParseRatio(v); break;
                case 'X':
                    if (t.StartsWith("XYSCSS=")) alt = MatchAlt(t[7..]);
                    else if (t.StartsWith("XCOLORRANGE=")) par.ColorRange = t[12..] switch { "FULL" => ColorRange.Jpeg, "LIMITED" => ColorRange.Mpeg, _ => par.ColorRange };
                    break;
            }
        }
        if (par.Width <= 0 || par.Height <= 0) throw SharpFFException.InvalidData("YUV4MPEG has invalid header.");
        if (fmt == PixelFormat.None) fmt = alt == PixelFormat.None ? PixelFormat.Yuv420p : alt;
        if (rate.Num <= 0 || rate.Den <= 0) rate = new(25, 1);
        if (aspect is { Num: 0, Den: 0 }) aspect = new(0, 1);
        rate = Rational.Reduce(rate.Num, rate.Den);
        st.SetTimeBase(rate.Den, rate.Num);
        st.AvgFrameRate = st.RealFrameRate = par.FrameRate = rate;
        (par.CodecType, par.CodecId, par.PixelFormat) = (MediaType.Video, CodecId.Rawvideo, fmt);
        st.SampleAspectRatio = par.SampleAspectRatio = aspect;
        _packetSize = PixelFormats.GetBufferSize(fmt, par.Width, par.Height);
        _dataOffset = IO.Position;
        st.StartTime = StartTime = 0;
        if (IO.Length > 0) st.Duration = (IO.Length - _dataOffset) / (6 + _packetSize);
    }

    private static Rational ParseRatio(ReadOnlySpan<char> v)
    {
        int c = v.IndexOf(':');
        return c > 0 && int.TryParse(v[..c], out int n) && int.TryParse(v[(c + 1)..], out int d) ? new(n, d) : new(0, 0);
    }

    private static PixelFormat Match(string name, CodecParameters par)
    {
        foreach (var (n, f, loc) in s_formats)
            if (name.StartsWith(n, StringComparison.Ordinal))
            {
                if (loc != 0) par.ChromaLocation = loc;
                return f;
            }
        return PixelFormat.None;
    }

    private static PixelFormat MatchAlt(string s)
    {
        foreach (var (n, f, _) in s_formats)
            if (n[0] == '4' && s.StartsWith(n.ToUpperInvariant(), StringComparison.Ordinal)) return f;
        return PixelFormat.None;
    }

    public override bool ReadPacket(Packet pkt)
    {
        long pos = IO.Position;
        // a line of at most 80 characters that starts with FRAME
        bool magic = true;
        for (int n = 0; ; n++)
        {
            byte c = IO.ReadByte();
            if (IO.Eof) return false;
            if (c == '\n')
            {
                magic &= n >= 5;
                break;
            }
            if (n < 5) magic &= c == "FRAME"u8[n];
            if (n == 80) throw SharpFFException.InvalidData("Header too large.");
        }
        if (!magic) throw SharpFFException.InvalidData("missing FRAME header");
        if (!IO.ReadPacket(pkt, _packetSize) || pkt.Size != _packetSize) return false;
        pkt.StreamIndex = 0;
        pkt.Pts = pkt.Dts = (pos - _dataOffset) / (_packetSize + 6);
        pkt.Duration = 1;
        pkt.Position = pos;
        pkt.Flags = PacketFlags.Key;
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        IO.Seek(_dataOffset + Math.Max(ts, 0) * (_packetSize + 6));
        return true;
    }
}
