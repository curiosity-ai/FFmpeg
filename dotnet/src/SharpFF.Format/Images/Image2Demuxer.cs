// Port of libavformat/img2dec.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format.Images;

/// <summary>image2 (files, sequences, globs), and image2pipe / &lt;codec&gt;_pipe when <paramref name="pipe"/> is set.</summary>
internal sealed class Image2Demuxer(bool pipe, CodecId codec = CodecId.None) : Demuxer
{
    private enum Pattern { Sequence, Glob, None, Default = -1 }
    private Pattern _pattern = Pattern.Default;
    private bool _loop, _splitPlanes, _hasIo, _consumed;
    private long _first = 1, _last = 1, _number, _pts;
    private int _frameSize, _fileTime;
    private bool _exportPath;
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

    /// <summary>find_image_range.</summary>
    private bool FindRange(int start, int range)
    {
        bool Exists(long n) => UrlProtocols.Exists(FrameFileName(Url, n, false)!, Lists);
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

    /// <summary>glob() with GLOB_NOCHECK, GLOB_BRACE and GLOB_NOMAGIC: the matches of each alternative in byte order.</summary>
    private static string[] Glob(string pattern)
    {
        List<string> alternatives = [], found = [];
        Alternatives(pattern, alternatives);
        if (alternatives.Count == 1 && alternatives[0] == pattern && pattern.AsSpan().IndexOfAny('*', '?', '[') < 0) return [pattern];
        foreach (string a in alternatives) Match(a.StartsWith('/') ? "/" : "", a.Split('/', StringSplitOptions.RemoveEmptyEntries), found);
        return found.Count > 0 ? [.. found] : [pattern];
    }

    /// <summary>Replaces {a,b} by each of its parts.</summary>
    private static void Alternatives(string pattern, List<string> to)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\') { i++; continue; }
            if (pattern[i] != '{' || pattern.AsSpan(i).StartsWith("{}")) continue;
            int depth = 0, part = i + 1;
            List<string> parts = [];
            for (int k = i + 1; k < pattern.Length; k++)
            {
                char c = pattern[k];
                if (c == '\\') k++;
                else if (c == '{') depth++;
                else if (depth > 0 && c == '}') depth--;
                else if (depth == 0 && c is ',' or '}')
                {
                    parts.Add(pattern[part..k]);
                    part = k + 1;
                    if (c != '}') continue;
                    foreach (string p in parts) Alternatives(string.Concat(pattern.AsSpan(0, i), p, pattern.AsSpan(k + 1)), to);
                    return;
                }
            }
            break; // not closed: an ordinary character
        }
        to.Add(pattern);
    }

    /// <summary>The existing files whose path components match.</summary>
    private static void Match(string dir, ReadOnlySpan<string> parts, List<string> to)
    {
        if (parts.IsEmpty) return;
        string part = parts[0];
        bool last = parts.Length == 1;
        string[] names;
        if (part.AsSpan().IndexOfAny('*', '?', '[') < 0) names = [part.Replace("\\", "")];
        else
        {
            string where = dir.Length == 0 ? "." : dir;
            if (!Directory.Exists(where)) return;
            try { names = [.. Directory.EnumerateFileSystemEntries(where).Select(static f => Path.GetFileName(f)!).Where(f => (f[0] != '.' || part[0] == '.') && Matches(part, f))]; }
            catch (UnauthorizedAccessException) { return; }
            var keys = Array.ConvertAll(names, Encoding.UTF8.GetBytes);
            Array.Sort(keys, names, Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b)));
        }
        foreach (string name in names)
        {
            string path = dir + name;
            if (!last) Match(path + "/", parts[1..], to);
            else if (File.Exists(path) || Directory.Exists(path)) to.Add(path);
        }
    }

    /// <summary>fnmatch: * ? [a-z] [!a] and \.</summary>
    private static bool Matches(ReadOnlySpan<char> p, ReadOnlySpan<char> s)
    {
        for (; p.Length > 0; p = p[1..])
        {
            if (p[0] == '*')
            {
                for (int i = 0; i <= s.Length; i++) if (Matches(p[1..], s[i..])) return true;
                return false;
            }
            if (s.IsEmpty) return false;
            int end;
            if (p[0] == '[' && (end = p[Math.Min(p.Length, p.Length > 1 && p[1] is '!' or '^' ? 3 : 2)..].IndexOf(']')) >= 0)
            {
                bool not = p[1] is '!' or '^', hit = false;
                int from = not ? 2 : 1;
                end += from + 1;
                for (int i = from; i < end; i++)
                    if (i + 2 < end && p[i + 1] == '-') { hit |= s[0] >= p[i] && s[0] <= p[i + 2]; i += 2; }
                    else hit |= s[0] == p[i];
                if (hit == not) return false;
                p = p[end..];
            }
            else if (p[0] == '\\' && p.Length > 1) { p = p[1..]; if (p[0] != s[0]) return false; }
            else if (p[0] != '?' && p[0] != s[0]) return false;
            s = s[1..];
        }
        return s.IsEmpty;
    }

    public override void ReadHeader()
    {
        var st = NewStream();
        var rate = Options.TryGetValue("framerate", out var fr) ? ParseUtils.VideoRate(fr) : new Rational(25, 1);
        _loop = Options.GetBool("loop", 0) != 0;
        if (pipe) _frameSize = Options.GetInt("frame_size", 0, 0, int.MaxValue);
        else
        {
            _fileTime = Options.GetInt("ts_from_file", 0, 0, 2, "none", "sec", "ns");
            _exportPath = Options.GetBool("export_path_metadata", 0) != 0;
        }
        if (_fileTime != 0) st.SetTimeBase(1, _fileTime == 2 ? 1000000000 : 1);
        else
        {
            st.SetTimeBase(rate.Den, rate.Num);
            st.AvgFrameRate = st.RealFrameRate = rate;
        }
        if (pipe) st.NeedParsing = ParseMode.Full;
        if (Options.TryGetValue("video_size", out var vs) && vs.Length > 0 && ParseUtils.VideoSize(vs) is (not 0, not 0) and var size) (st.Par.Width, st.Par.Height) = size;
        st.Par.CodecType = MediaType.Video;
        _hasIo = IO.Length > 0;
        if (!pipe)
        {
            _pattern = Options.GetValueOrDefault("pattern_type") switch
            {
                null => _hasIo ? Pattern.None : Pattern.Sequence,
                "glob" => Pattern.Glob,
                "sequence" => Pattern.Sequence,
                "none" => Pattern.None,
                _ => Options.GetInt("pattern_type", 4, 0, int.MaxValue) switch
                {
                    1 => Pattern.Glob, 2 => Pattern.Sequence, 3 => Pattern.None, 4 => _hasIo ? Pattern.None : Pattern.Sequence,
                    var p => throw SharpFFException.InvalidArgument($"Unknown value '{p}' for pattern_type option"),
                },
            };
            if (_pattern == Pattern.Sequence)
            {
                int start = Options.GetInt("start_number", 0), range = Options.GetInt("start_number_range", 5, 1, int.MaxValue);
                if (!FindRange(start, range))
                {
                    if (!_hasIo && !UrlProtocols.Exists(Url, Lists))
                        throw new FileNotFoundException($"Could find no file or sequence with path '{Url}' and index in the range {start}-{(long)start + range - 1}");
                    _pattern = Pattern.None;
                }
            }
            else if (_pattern == Pattern.Glob)
            {
                _glob = Glob(Url);
                (_first, _last) = (0, _glob.Length - 1);
            }
            _number = _first;
            if (_fileTime == 0) (st.StartTime, st.Duration) = (0, _last - _first + 1);
        }
        if (Options.TryGetValue("video_codec", out var vc) && CodecRegistry.FindDecoder(vc) is { } dec) st.Par.CodecId = dec.Id;
        else if (codec != CodecId.None) st.Par.CodecId = codec;
        else
        {
            _splitPlanes = Url.EndsWith(".y", StringComparison.OrdinalIgnoreCase);
            if (_hasIo || pipe)
            {
                var data = IO.Peek(2048);
                if (data.IsEmpty) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
                if (MoreImageProbes.AliasPix(data) > 0) st.Par.CodecId = CodecId.Alias_pix;
                else if (MoreImageProbes.BrenderPix(data) > 0) st.Par.CodecId = CodecId.Brender_pix;
                else foreach (var (_, id, probe) in ImagesFormats.Pipes)
                    if (probe(data, Url) > 0) { st.Par.CodecId = id; break; }
                if (st.Par.CodecId == CodecId.None)
                    foreach (var (_, id, probe) in MoreImageProbes.Pipes)
                        if (probe(data) > 0) { st.Par.CodecId = id; break; }
            }
            if (st.Par.CodecId == CodecId.None) st.Par.CodecId = ImageProbes.Guess(Url);
            if (st.Par.CodecId == CodecId.Ljpeg) st.Par.CodecId = CodecId.Mjpeg;
            if (st.Par.CodecId == CodecId.Alias_pix) st.Par.CodecId = CodecId.None; // cannot be distinguished from BRENDER_PIX
        }
        if (Options.TryGetValue("pixel_format", out var pf))
        {
            st.Par.PixelFormat = PixelFormats.FromName(pf);
            if (st.Par.PixelFormat == PixelFormat.None) throw SharpFFException.InvalidArgument($"No such pixel format: {pf}.");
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
            _ => FrameFileName(Url, _number, false) ?? throw SharpFFException.InvalidArgument("invalid pattern"),
        };
        var par = Streams[0].Par;
        if (par.CodecId == CodecId.None && (par.CodecId = Probe(name)) != CodecId.None) ParametersChanged(Streams[0]);
        if (_hasIo && name == Url && !_loop && !_splitPlanes)
        {
            if (_consumed) return false;
            _consumed = true;
            if (IO.Length > int.MaxValue - 64) throw SharpFFException.InvalidData("file too large");
            if (!IO.ReadPacket(pkt, (int)IO.Length)) return false;
        }
        else if (!UrlProtocols.IsFile(name))
        {
            using var s = UrlProtocols.Open(name, false, Lists);
            long size = UrlProtocols.Size(s);
            if (size < 0 || size > int.MaxValue - 64) throw SharpFFException.InvalidArgument($"Could not get the size of {name}");
            if (size == 0) return false;
            pkt.Shrink(s.ReadAtLeast(pkt.Alloc((int)size), (int)size, false));
        }
        else
        {
            Lists.Check("file", null);
            long total = 0;
            int parts = 0;
            string path = UrlProtocols.Path(name);
            Span<long> sizes = stackalloc long[3];
            string[] names = _splitPlanes ? [path, path[..^1] + 'U', path[..^1] + 'V'] : [path];
            foreach (string n in names)
            {
                if (!File.Exists(n))
                {
                    if (parts > 0) break;
                    throw new SharpFFException(ErrorCode.IO, $"Could not open file : {n}");
                }
                total += sizes[parts++] = FileLength(n);
            }
            if (total > int.MaxValue - 64) throw SharpFFException.InvalidData("file too large");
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
        if (_fileTime != 0)
        {
            string path = UrlProtocols.Path(name);
            var time = (File.ResolveLinkTarget(path, true) is { } target ? File.GetLastWriteTimeUtc(target.FullName) : File.GetLastWriteTimeUtc(path)) - DateTime.UnixEpoch;
            pkt.Pts = _fileTime == 2 ? time.Ticks * 100 : (long)Math.Floor((double)time.Ticks / TimeSpan.TicksPerSecond);
            Streams[0].PacketIndex.Add(_number, pkt.Pts, 0, 0, IndexFlags.Keyframe);
        }
        else pkt.Pts = _pts;
        _pts++;
        if (_exportPath)
            pkt.SetSideData(PacketSideDataType.StringsMetadata, Packet.PackDictionary(new() { ["lavf.image2dec.source_path"] = name, ["lavf.image2dec.source_basename"] = Path.GetFileName(name) }));
        pkt.Position = -1;
        _number++;
        return true;
    }

    /// <summary>The image format that fits the file best, for a name that says nothing.</summary>
    private CodecId Probe(string name)
    {
        Span<byte> header = stackalloc byte[2048];
        int n = _hasIo && name == Url && !_loop && !_splitPlanes ? Copy(IO.Peek(2048), header) : ReadStart(name, header);
        header = header[..n];
        var id = CodecId.None;
        int best = 0;
        Consider(CodecId.Alias_pix, MoreImageProbes.AliasPix(header));
        Consider(CodecId.Brender_pix, MoreImageProbes.BrenderPix(header));
        foreach (var (_, i, probe) in ImagesFormats.Pipes) Consider(i, probe(header, name));
        foreach (var (_, i, probe) in MoreImageProbes.Pipes) Consider(i, probe(header));
        return id;

        void Consider(CodecId i, int score)
        {
            if (score > best) (best, id) = (score, i);
            else if (score == best) id = CodecId.None;
        }
        static int Copy(ReadOnlySpan<byte> from, Span<byte> to) { from.CopyTo(to); return from.Length; }
        static int ReadStart(string name, Span<byte> to)
        {
            if (!UrlProtocols.IsFile(name))
            {
                using var s = UrlProtocols.Open(name, false);
                return s.ReadAtLeast(to, to.Length, false);
            }
            name = UrlProtocols.Path(name);
            if (!File.Exists(name)) throw new SharpFFException(ErrorCode.IO, $"Could not open file : {name}");
            using var f = File.OpenHandle(name);
            return RandomAccess.Read(f, to, 0);
        }
    }

    private bool ReadPipe(Packet pkt)
    {
        int size = _frameSize;
        if (size <= 0)
        {
            long whole = IO.Length - IO.Position;
            if (whole > int.MaxValue - 64) throw SharpFFException.InvalidData("file too large");
            size = Streams[0].State.Parser is not null || !IO.CanSeek ? 4096 : (int)Math.Max(whole, 1); // all of it at first and after seeking
        }
        long pos = IO.Position;
        if (!IO.ReadPacket(pkt, size))
        {
            if (!_loop || pos == 0 || !IO.CanSeek) return false;
            IO.Seek(pos = 0);
            if (_frameSize <= 0 && Streams[0].State.Parser is null) size = (int)IO.Length;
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
        if (!pipe && _fileTime != 0)
        {
            int i = Streams[0].PacketIndex.Search(ts, flags);
            if (i >= 0) _number = Streams[0].PacketIndex[i].Pos;
            return i >= 0;
        }
        if (pipe || ts < 0 || !_loop && ts > _last - _first) return false;
        _number = ts % (_last - _first + 1) + _first;
        _pts = ts;
        return true; // an open file (_consumed) is not rewound: as in C there is no second picture
    }

    /// <summary>The size of the file that a symbolic link points to; FileInfo.Length would be the length of the link.</summary>
    private static long FileLength(string name)
    {
        var f = new FileInfo(name);
        return f.LinkTarget is null ? f.Length : f.ResolveLinkTarget(true) is FileInfo t ? t.Length : 0;
    }
}
