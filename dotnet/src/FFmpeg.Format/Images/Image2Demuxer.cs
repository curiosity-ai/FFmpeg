// Port of libavformat/img2dec.c (LGPL-2.1-or-later).
using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Images;

/// <summary>image2 (files, sequences, globs), and image2pipe / &lt;codec&gt;_pipe when <paramref name="pipe"/> is set.</summary>
internal sealed class Image2Demuxer(bool pipe, CodecId codec = CodecId.None) : Demuxer
{
    private enum Pattern { Sequence, Glob, None, Default = -1 }
    private Pattern _pattern = Pattern.Default;
    private bool _loop, _splitPlanes, _hasIo, _consumed;
    private long _first = 1, _last = 1, _number, _pts;
    private int _frameSize;
    private string[] _glob = [];

    public override DemuxerFlags Flags => pipe && codec is not (CodecId.None or CodecId.Brender_pix or CodecId.Alias_pix) ? DemuxerFlags.GenericIndex | DemuxerFlags.NoHeader : DemuxerFlags.NoHeader;

    /// <summary>ff_bprint_get_frame_filename; null when the pattern is invalid.</summary>
    public static string? FrameFileName(string path, long number, bool multiple)
    {
        var sb = new StringBuilder();
        bool found = false;
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] != '%') { sb.Append(path[i]); continue; }
            int nd = 0;
            for (i++; i < path.Length && char.IsAsciiDigit(path[i]); i++)
            {
                if (nd >= int.MaxValue / 10 - 255) return null;
                nd = nd * 10 + path[i] - '0';
            }
            if (i >= path.Length) return null;
            if (path[i] == '%') { sb.Append('%'); continue; }
            if (path[i] != 'd' || found && !multiple || nd > 4096) return null;
            found = true;
            if (number < 0) sb.Append('-');
            sb.Append(number.ToString(CultureInfo.InvariantCulture).TrimStart('-').PadLeft(nd, '0'));
        }
        return found ? sb.ToString() : null;
    }

    private static bool ParseBool(string? s) => s is "1" or "true" or "yes" or "y" or "on" or "enable";

    public static Rational ParseRate(string s) => s switch
    {
        "ntsc" or "qntsc" or "sntsc" => new(30000, 1001),
        "pal" or "qpal" or "spal" => new(25, 1),
        "film" => new(24, 1),
        "ntsc-film" => new(24000, 1001),
        _ when s.IndexOfAny(['/', ':']) is >= 0 and var k => Rational.Reduce(long.Parse(s.AsSpan(0, k)), long.Parse(s.AsSpan(k + 1)), 1001000),
        _ => Rational.FromDouble(double.Parse(s, CultureInfo.InvariantCulture), 1001000),
    };

    /// <summary>find_image_range.</summary>
    private bool FindRange(int start, int range)
    {
        bool Exists(long n) => File.Exists(FrameFileName(Url, n, false));
        if (FrameFileName(Url, start, false) is null) return false;
        long first = start;
        while (first < (long)start + range && !Exists(first)) first++;
        if (first == (long)start + range) return false;
        long last = first;
        while (true)
        {
            long r = 0;
            while (true)
            {
                long next = r == 0 ? 1 : 2 * r;
                if (!Exists(last + next)) break;
                r = next;
                if (r >= 1 << 30) return false;
            }
            if (r == 0) break;
            last += r;
        }
        (_first, _last) = (first, last);
        return true;
    }

    /// <summary>Wildcards in the last path component, and one level of {a,b} alternatives, like glob() with GLOB_BRACE.</summary>
    private static IEnumerable<string> Glob(string pattern)
    {
        int o = pattern.IndexOf('{'), c = o < 0 ? -1 : pattern.IndexOf('}', o);
        if (c > o && o >= 0) return pattern[(o + 1)..c].Split(',').SelectMany(p => Glob(pattern[..o] + p + pattern[(c + 1)..]));
        string dir = Path.GetDirectoryName(pattern) ?? "", name = Path.GetFileName(pattern);
        if (name.AsSpan().IndexOfAny('*', '?') < 0) return [pattern];
        if (!Directory.Exists(dir.Length == 0 ? "." : dir)) return [];
        return Directory.EnumerateFiles(dir.Length == 0 ? "." : dir).Select(Path.GetFileName)
            .Where(f => FileSystemName.MatchesSimpleExpression(name, f, false) && (f![0] != '.' || name[0] == '.'))
            .Order(StringComparer.Ordinal).Select(f => Path.Combine(dir, f!));
    }

    public override void ReadHeader()
    {
        var st = NewStream();
        var rate = Options.TryGetValue("framerate", out var fr) ? ParseRate(fr) : new Rational(25, 1);
        if (rate.Num <= 0 || rate.Den <= 0) throw FFmpegException.InvalidArgument("invalid framerate");
        _loop = ParseBool(Options.GetValueOrDefault("loop"));
        _frameSize = Options.GetInt("frame_size", 0);
        st.SetTimeBase(rate.Den, rate.Num);
        st.AvgFrameRate = st.RealFrameRate = rate;
        if (pipe) st.NeedParsing = ParseMode.Full;
        if (Options.TryGetValue("video_size", out var vs) && vs.Split('x') is [var ws, var hs] && int.TryParse(ws, out int w) && int.TryParse(hs, out int h))
            (st.Par.Width, st.Par.Height) = (w, h);
        st.Par.CodecType = MediaType.Video;
        _hasIo = IO.Length > 0;
        if (!pipe)
        {
            _pattern = Options.GetValueOrDefault("pattern_type") switch
            {
                null => _hasIo ? Pattern.None : Pattern.Sequence,
                "sequence" => Pattern.Sequence,
                "glob" => Pattern.Glob,
                "none" => Pattern.None,
                var p => throw FFmpegException.InvalidArgument($"Unknown value '{p}' for pattern_type option"),
            };
            if (_pattern == Pattern.Sequence)
            {
                int start = Options.GetInt("start_number", 0), range = Options.GetInt("start_number_range", 5);
                if (!FindRange(start, range))
                {
                    if (!_hasIo && !File.Exists(Url))
                        throw new FFmpegException(ErrorCode.IO, $"Could find no file or sequence with path '{Url}' and index in the range {start}-{(long)start + range - 1}");
                    _pattern = Pattern.None;
                }
            }
            else if (_pattern == Pattern.Glob)
            {
                _glob = [.. Glob(Url)];
                if (_glob.Length == 0) _glob = [Url];
                (_first, _last) = (0, _glob.Length - 1);
            }
            _number = _first;
            st.StartTime = 0;
            st.Duration = _last - _first + 1;
        }
        if (Options.TryGetValue("video_codec", out var vc) && CodecRegistry.FindDecoder(vc) is { } dec) st.Par.CodecId = dec.Id;
        else if (codec != CodecId.None) st.Par.CodecId = codec;
        else
        {
            _splitPlanes = Url.EndsWith(".y", StringComparison.OrdinalIgnoreCase);
            if (_hasIo || pipe)
            {
                var data = IO.Peek(2048);
                foreach (var (_, id, probe) in ImagesFormats.Pipes)
                    if (probe(data, Url) > 0) { st.Par.CodecId = id; break; }
                if (st.Par.CodecId == CodecId.None)
                    foreach (var (_, id, probe) in MoreImageProbes.Pipes)
                        if (probe(data) > 0) { st.Par.CodecId = id; break; }
            }
            if (st.Par.CodecId == CodecId.None) st.Par.CodecId = ImageProbes.Guess(Url);
            if (st.Par.CodecId == CodecId.Ljpeg) st.Par.CodecId = CodecId.Mjpeg;
        }
        if (Options.TryGetValue("pixel_format", out var pf))
        {
            st.Par.PixelFormat = PixelFormats.FromName(pf);
            if (st.Par.PixelFormat == PixelFormat.None) throw FFmpegException.InvalidArgument($"No such pixel format: {pf}.");
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (pipe) return ReadPipe(pkt);
        if (_loop && _number > _last) _number = _first;
        if (_number > _last) return false;
        string name = _pattern switch
        {
            Pattern.None => Url,
            Pattern.Glob => _glob[_number],
            _ => FrameFileName(Url, _number, false) ?? throw FFmpegException.InvalidArgument("invalid pattern"),
        };
        var par = Streams[0].Par;
        if (_hasIo && name == Url && !_loop && !_splitPlanes)
        {
            if (_consumed) return false;
            _consumed = true;
            if (IO.Length > int.MaxValue - 64) throw FFmpegException.InvalidData("file too large");
            if (!IO.ReadPacket(pkt, (int)IO.Length)) return false;
        }
        else
        {
            long total = 0;
            int parts = 0;
            Span<long> sizes = stackalloc long[3];
            string[] names = _splitPlanes ? [name, name[..^1] + 'U', name[..^1] + 'V'] : [name];
            foreach (string n in names)
            {
                if (!File.Exists(n))
                {
                    if (parts > 0) break;
                    throw new FFmpegException(ErrorCode.IO, $"Could not open file : {n}");
                }
                total += sizes[parts++] = FileLength(n);
            }
            if (total > int.MaxValue - 64) throw FFmpegException.InvalidData("file too large");
            if (total == 0) return false;
            if (par.CodecId == CodecId.Rawvideo && par.Width == 0) InferSize(par, sizes[0]);
            var dst = pkt.Alloc((int)total);
            int read = 0;
            for (int i = 0; i < parts; i++)
            {
                using var f = File.OpenHandle(names[i]);
                int n, end = read + (int)sizes[i];
                for (long at = 0; read < end && (n = RandomAccess.Read(f, dst[read..end], at)) > 0; at += n) read += n;
            }
            pkt.Shrink(read);
        }
        if (par.CodecId == CodecId.Rawvideo && par.Width == 0) InferSize(par, pkt.Size);
        pkt.StreamIndex = 0;
        pkt.Flags = PacketFlags.Key; // avio_read: a short read is not marked corrupt
        pkt.Pts = _pts++;
        pkt.Position = -1;
        _number++;
        return true;
    }

    private bool ReadPipe(Packet pkt)
    {
        int size = _frameSize;
        if (size <= 0)
        {
            bool parser = Streams[0].NeedParsing != ParseMode.None && ParserRegistry.Create(Streams[0].Par.CodecId) is not null;
            long whole = IO.Length - IO.Position;
            if (whole > int.MaxValue - 64) throw FFmpegException.InvalidData("file too large");
            _frameSize = size = parser || !IO.CanSeek ? 4096 : (int)Math.Max(whole, 1);
        }
        long pos = IO.Position;
        if (!IO.ReadPacket(pkt, size))
        {
            if (!_loop || pos == 0 || !IO.CanSeek) return false;
            IO.Seek(0);
            pos = 0;
            if (!IO.ReadPacket(pkt, size)) return false;
        }
        pkt.StreamIndex = 0;
        pkt.Flags = PacketFlags.Key; // avio_read: a short read is not marked corrupt
        pkt.Position = pos;
        return true;
    }

    private static void InferSize(CodecParameters par, long size)
    {
        foreach (var (w, h) in (ReadOnlySpan<(int, int)>)[(640, 480), (720, 480), (720, 576), (352, 288), (352, 240), (160, 128), (512, 384), (640, 352), (640, 240)])
            if (w * h == size) { (par.Width, par.Height) = (w, h); return; }
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (pipe || ts < 0 || !_loop && ts > _last - _first) return false;
        _number = ts % (_last - _first + 1) + _first;
        _pts = ts;
        if (_consumed) { IO.Seek(0); _consumed = false; }
        return true;
    }

    /// <summary>The size of the file that a symbolic link points to; FileInfo.Length would be the length of the link.</summary>
    private static long FileLength(string name)
    {
        var f = new FileInfo(name);
        return f.LinkTarget is null ? f.Length : f.ResolveLinkTarget(true) is FileInfo t ? t.Length : 0;
    }
}
