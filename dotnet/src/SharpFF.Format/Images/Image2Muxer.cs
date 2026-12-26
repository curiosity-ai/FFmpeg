// Port of libavformat/img2enc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Images;

internal sealed class Image2Muxer(bool pipe) : Muxer
{
    public override bool NoDimensions => true;
    private bool _split, _gif, _update, _framePts, _atomic, _strftime;
    private long _number, _start;
    private bool On(string name) => Options.TryGetValue(name, out var v) && v is not ("0" or "false" or "no" or "n" or "off" or "disable");

    public override void WriteHeader()
    {
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("image2 supports exactly one video stream");
        var par = Streams[0].Par;
        _gif = par.CodecId == CodecId.Gif;
        if (par.CodecId == CodecId.Rawvideo && par.PixelFormat != PixelFormat.None && Url.EndsWith(".y", StringComparison.OrdinalIgnoreCase))
        {
            var d = PixelFormats.Get(par.PixelFormat);
            _split = d.NbComponents >= 3 && d.PlaneCount == d.NbComponents;
        }
        (_update, _framePts, _atomic, _strftime) = (On("update"), On("frame_pts"), On("atomic_writing"), On("strftime"));
        _number = _start = Options.GetInt("start_number", 1);
    }

    private void WriteGif(IOWriter io, Packet pkt)
    {
        var m = new GifMuxer { IO = io, Url = Url, Options = Options };
        m.AddStream(Streams[0].Par, Streams[0].TimeBase);
        m.WriteHeader();
        using var p = new Packet();
        p.Ref(pkt);
        p.StreamIndex = 0;
        p.RescaleTs(Streams[0].TimeBase, m.Streams[0].TimeBase);
        m.WritePacket(p);
        m.WriteTrailer();
    }

    public override void WritePacket(Packet pkt)
    {
        if (pipe)
        {
            if (_gif) WriteGif(IO, pkt); else IO.Write(pkt.Data);
            return;
        }
        string? name = Url;
        if (_strftime) name = Strftime(Url, DateTime.Now);
        else if (!_update)
        {
            name = Image2Demuxer.FrameFileName(Url, _framePts ? pkt.Pts : _number, true);
            if (name is null)
            {
                if (_framePts) throw SharpFFException.InvalidArgument("Cannot write filename by pts of the frames.");
                if (_number != _start)
                    throw SharpFFException.InvalidArgument("Cannot write more than one file with the same name. Are you missing the -update option or a sequence pattern?");
                Log.Warn($"The specified filename '{Url}' does not contain an image sequence pattern or a pattern is invalid.");
                name = Url;
            }
        }
        ReadOnlySpan<byte> data = pkt.Data;
        if (_split)
        {
            var par = Streams[0].Par;
            var d = PixelFormats.Get(par.PixelFormat);
            int bytes = d.Comp[0].Depth >= 9 ? 2 : 1, y = checked(par.Width * par.Height * bytes);
            int c = MathUtil.CeilRShift(par.Width, d.Log2ChromaW) * MathUtil.CeilRShift(par.Height, d.Log2ChromaH) * bytes;
            if ((long)y + 2L * c + (d.NbComponents > 3 ? y : 0) > data.Length) throw SharpFFException.InvalidArgument("raw frame too small");
            WriteFile(name, data[..y]);
            WriteFile(name[..^1] + 'U', data.Slice(y, c));
            WriteFile(name[..^1] + 'V', data.Slice(y + c, c));
            if (d.NbComponents > 3) WriteFile(name[..^1] + 'A', data.Slice(y + 2 * c, y));
        }
        else if (_gif)
        {
            string tmp = _atomic ? name + ".tmp" : name;
            using (var io = IOWriter.CreateFile(tmp)) WriteGif(io, pkt);
            if (_atomic) File.Move(tmp, name, true);
        }
        else WriteFile(name, data);
        _number++;
    }

    private void WriteFile(string name, ReadOnlySpan<byte> data)
    {
        string tmp = _atomic ? name + ".tmp" : name;
        using (var f = File.OpenHandle(tmp, FileMode.Create, FileAccess.Write, preallocationSize: 0)) RandomAccess.Write(f, data, 0);
        if (_atomic) File.Move(tmp, name, true);
    }

    internal static string Strftime(string pattern, DateTime t, bool keepUnknown = false)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '%' || i + 1 == pattern.Length) { sb.Append(pattern[i]); continue; }
            sb.Append(pattern[++i] switch
            {
                'Y' => t.ToString("yyyy"), 'm' => t.ToString("MM"), 'd' => t.ToString("dd"), 'H' => t.ToString("HH"), 'M' => t.ToString("mm"),
                'S' => t.ToString("ss"), 'y' => t.ToString("yy"), 'j' => t.DayOfYear.ToString("000"), 'F' => t.ToString("yyyy-MM-dd"),
                'T' => t.ToString("HH:mm:ss"), 's' => new DateTimeOffset(t).ToUnixTimeSeconds().ToString(), '%' => "%",
                var c when keepUnknown => "%" + c,
                var c => throw SharpFFException.NotSupported($"strftime %{c}"),
            });
        }
        return sb.ToString();
    }
}
