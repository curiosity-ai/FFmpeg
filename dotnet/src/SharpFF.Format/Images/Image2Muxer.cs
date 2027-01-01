// Port of libavformat/img2enc.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format.Images;

internal sealed class Image2Muxer(bool pipe) : Muxer
{
    public override bool NoDimensions => true;
    private bool _split, _update, _framePts, _atomic, _strftime;
    private string? _muxer;
    private long _number, _start;
    private long? _creationTime;
    private bool On(string name) => Options.GetBool(name, 0) != 0;

    public override void WriteHeader()
    {
        var par = Streams[0].Par;
        _muxer = par.CodecId switch { CodecId.Gif => "gif", CodecId.Fits => "fits", CodecId.Av1 => "avif", _ => null };
        if (par.CodecId == CodecId.Rawvideo && Streams.Count == 1 && par.PixelFormat != PixelFormat.None && Url.EndsWith(".y", StringComparison.OrdinalIgnoreCase))
        {
            var d = PixelFormats.Get(par.PixelFormat);
            _split = d.NbComponents >= 3 && d.PlaneCount == d.NbComponents;
        }
        (_update, _framePts, _atomic, _strftime) = (On("update"), On("frame_pts"), On("atomic_writing"), On("strftime"));
        _number = _start = Options.GetInt("start_number", 1, 0, int.MaxValue);
        if (!pipe && Options.TryGetValue("protocol_opts", out var po)) _protocolOptions = OptionText.Dictionary(po);
        if (!On("update_filemtime")) return;
        _creationTime = pipe || !UrlProtocols.IsFile(Url) ? null : FormatUtil.CreationTime(Metadata);
        if (_creationTime is null) Log.Warn("No valid creation_time metadata found, update_filemtime will be ignored");
    }

    /// <summary>write_muxed_file: a complete file for each packet.</summary>
    private void WriteMuxed(IOWriter io, Packet pkt)
    {
        var from = Streams[pkt.StreamIndex];
        var m = FormatRegistry.FindMuxer(_muxer!)!.Create();
        (m.IO, m.Url, m.Options) = (io, Url, []); // no options reach it
        m.AddStream(from.Par.Clone(), from.TimeBase);
        m.CheckStreams();
        m.WriteHeader();
        using var p = new Packet();
        p.Ref(pkt);
        p.StreamIndex = 0; // C forgets to rescale the timestamps
        m.WritePacket(p);
        m.WriteTrailer();
    }

    public override void WritePacket(Packet pkt)
    {
        if (pipe)
        {
            if (_muxer is not null) WriteMuxed(IO, pkt); else IO.Write(pkt.Data);
            return;
        }
        string? name = Url;
        if (!_update && _strftime) name = Strftime(Url, DateTime.Now);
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
        _fileTime = null;
        if (_creationTime is { } created)
        {
            Int128 t = created + (pkt.Pts == FFConst.NoPts ? (Int128)0 : MathUtil.RescaleQ(pkt.Pts, Streams[pkt.StreamIndex].TimeBase, new(1, 1000000)));
            if (t >= -DateTime.UnixEpoch.Ticks / 10 && t <= (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / 10) _fileTime = DateTime.UnixEpoch.AddTicks((long)t * 10);
            else Log.Warn("Integer overflow computing file mtime, skipping");
        }
        if (_split)
        {
            var par = Streams[0].Par;
            var d = PixelFormats.Get(par.PixelFormat);
            int bytes = d.Comp[0].Depth >= 9 ? 2 : 1, y = checked(par.Width * par.Height * bytes);
            int c = MathUtil.CeilRShift(par.Width, d.Log2ChromaW) * MathUtil.CeilRShift(par.Height, d.Log2ChromaH) * bytes;
            if (par.Width <= 0 || par.Height <= 0 || (long)y + 2L * c + (d.NbComponents > 3 ? y : 0) > data.Length) throw SharpFFException.InvalidArgument("raw frame too small");
            WriteFile(name, data[..y]);
            WriteFile(name[..^1] + 'U', data.Slice(y, c));
            WriteFile(name[..^1] + 'V', data.Slice(y + c, c));
            if (d.NbComponents > 3) WriteFile(name[..^1] + 'A', data.Slice(y + 2 * c, y));
        }
        else if (_muxer is not null)
        {
            string tmp = _atomic ? name + ".tmp" : name;
            using (var io = Open(tmp)) WriteMuxed(io, pkt);
            Finish(tmp, name);
        }
        else WriteFile(name, data);
        _number++;
    }

    private void WriteFile(string name, ReadOnlySpan<byte> data)
    {
        string tmp = _atomic ? name + ".tmp" : name;
        if (_protocolOptions is null && UrlProtocols.IsFile(tmp))
            using (var f = File.OpenHandle(UrlProtocols.Path(tmp), FileMode.Create, FileAccess.Write, preallocationSize: 0)) RandomAccess.Write(f, data, 0);
        else
            using (var io = Open(tmp)) io.Write(data);
        Finish(tmp, name);
    }

    private IOWriter Open(string name)
    {
        if (_protocolOptions is null) return CreateUrl(name);
        var options = new UrlOptions(_protocolOptions);
        var io = IOWriter.Create(name, ProtocolLists.Of(Options), options);
        if (options.Rest().Keys.All(static k => k.StartsWith("protocol_", StringComparison.Ordinal))) return io;
        io.Dispose();
        throw SharpFFException.InvalidArgument("Could not recognize some protocol options");
    }

    private void Finish(string temporary, string name)
    {
        if (_atomic) File.Move(UrlProtocols.Path(temporary), UrlProtocols.Path(name), true);
        if (_fileTime is { } time) File.SetLastWriteTimeUtc(UrlProtocols.Path(name), time);
    }

    /// <summary>-protocol_opts.</summary>
    private CodecOptions? _protocolOptions;

    private DateTime? _fileTime;

    internal static string Strftime(string pattern, DateTime t)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '%' || i + 1 == pattern.Length) { sb.Append(pattern[i]); continue; }
            char c = pattern[++i];
            if (c is 'E' or 'O' && i + 1 < pattern.Length) c = pattern[++i]; // alternative forms, which the C locale does not have
            if (c is 'n' or 't' or '%') { sb.Append(c == 'n' ? '\n' : c == 't' ? '\t' : '%'); continue; }
            if (c == 's') { sb.Append(new DateTimeOffset(t).ToUnixTimeSeconds()); continue; }
            if (c == 'P') { sb.Append(t.Hour < 12 ? "am" : "pm"); continue; }
            int weekday = (int)t.DayOfWeek, day = t.DayOfYear;
            string? text = c switch
            {
                'a' => "ddd", 'A' => "dddd", 'b' or 'h' => "MMM", 'B' => "MMMM", 'd' => "dd", 'D' or 'x' => "MM/dd/yy", 'F' => "yyyy-MM-dd", 'H' => "HH", 'I' => "hh", 'm' => "MM", 'M' => "mm",
                'p' => "tt", 'r' => "hh:mm:ss tt", 'R' => "HH:mm", 'S' => "ss", 'T' or 'X' => "HH:mm:ss", 'y' => "yy", 'Y' => "yyyy", _ => null,
            };
            if (text is not null) { sb.Append(t.ToString(text.Length == 1 ? "%" + text : text, CultureInfo.InvariantCulture)); continue; }
            sb.Append(c switch
            {
                'c' => t.ToString("ddd MMM ", CultureInfo.InvariantCulture) + $"{t.Day,2}" + t.ToString(" HH:mm:ss yyyy", CultureInfo.InvariantCulture),
                'C' => $"{t.Year / 100:00}", 'e' => $"{t.Day,2}", 'k' => $"{t.Hour,2}", 'l' => $"{(t.Hour + 11) % 12 + 1,2}", 'j' => $"{day:000}", 'w' => $"{weekday}", 'u' => $"{(weekday + 6) % 7 + 1}",
                'U' => $"{(day + 6 - weekday) / 7:00}", 'W' => $"{(day + 6 - (weekday + 6) % 7) / 7:00}",
                'V' => $"{ISOWeek.GetWeekOfYear(t):00}", 'G' => $"{ISOWeek.GetYear(t)}", 'g' => $"{ISOWeek.GetYear(t) % 100:00}",
                'z' => t.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", ""), 'Z' => TimeZoneInfo.Local.BaseUtcOffset == TimeSpan.Zero ? "UTC" : TimeZoneInfo.Local.StandardName,
                _ => "%" + c,
            });
        }
        return sb.ToString();
    }
}
