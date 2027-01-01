// Port of libavformat/concatdec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>Plays the files of an ffconcat script one after the other.</summary>
internal sealed class ConcatDemuxer : Demuxer
{
    private const long NoPts = FFConst.NoPts;
    private const string Spaces = " \t\r\n";
    private const int MaxDepth = 16;
    [ThreadStatic] private static int t_depth;

    private sealed class Entry(string url)
    {
        public readonly string Url = url;
        public long Start = NoPts, FileStart, FileIn, Duration = NoPts, UserDuration = NoPts, NextDts = NoPts, In = NoPts, Out = NoPts;
        public readonly Dictionary<string, string> Metadata = [];
        public readonly CodecOptions Options = [];
        public readonly List<Map> Streams = [];
        public byte[]? Packed;
    }

    private sealed class Map
    {
        public int Output = -1;
        public PacketFilter? Filter;
    }

    private readonly List<Entry> _files = [];
    private Entry _cur = null!;
    private Demuxer? _in;
    private bool _safe, _convert, _timeMetadata, _exactId, _seekable, _eof;

    public static int Probe(ReadOnlySpan<byte> d) => d.StartsWith("ffconcat version 1.0"u8) ? 100 : 0;

    // ----- the script -----

    private static string Keyword(string s, ref int p)
    {
        while (p < s.Length && Spaces.Contains(s[p])) p++;
        int start = p;
        while (p < s.Length && !Spaces.Contains(s[p])) p++;
        string k = s[start..p];
        while (p < s.Length && Spaces.Contains(s[p])) p++;
        return k;
    }

    private static bool IsSafe(string f)
    {
        for (int i = 0, start = 0; i < f.Length; i++)
        {
            if (char.IsAsciiLetterOrDigit(f[i]) || f[i] is '_' or '-') continue;
            if (i == start) return false;
            if (f[i] == '/') start = i + 1;
            else if (f[i] != '.') return false;
        }
        return true;
    }

    private string Resolve(string name)
    {
        if (_safe && !IsSafe(name)) throw new SharpFFException(ErrorCode.Failed, $"Unsafe file name '{name}'");
        return UrlProtocols.Find(name) is { } protocol && name.StartsWith(protocol) && name.Length > protocol.Length && name[protocol.Length] is ':' or ',' ? name : RelativeUrl.Resolve(Url, name);
    }

    private static long Number(string s)
    {
        int p = 0;
        bool negative = s.StartsWith('-');
        if (negative || s.StartsWith('+')) p++;
        int radix = 10;
        if (s.AsSpan(p).StartsWith("0x", StringComparison.OrdinalIgnoreCase)) (radix, p) = (16, p + 2);
        else if (p < s.Length && s[p] == '0') radix = 8;
        long v = 0;
        for (; p < s.Length && char.IsAsciiHexDigit(s[p]) && Convert.ToInt32(s[p].ToString(), 16) is var d && d < radix; p++) v = v * radix + d;
        return negative ? -v : v;
    }

    private static byte[] Hex(string s)
    {
        var b = new List<byte>();
        int v = 1;
        foreach (char c in s)
        {
            if (Spaces.Contains(c)) continue;
            if (!char.IsAsciiHexDigit(c)) break;
            v = v << 4 | Convert.ToInt32(c.ToString(), 16);
            if ((v & 0x100) == 0) continue;
            b.Add((byte)v);
            v = 1;
        }
        return [.. b];
    }

    private byte[] ReadAll()
    {
        if (IO.Length >= 0) return IO.ReadBytes((int)Math.Min(IO.Length - IO.Position, int.MaxValue));
        using var all = new MemoryStream();
        for (var b = new byte[4096]; ;)
        {
            int n = IO.ReadExact(b);
            all.Write(b, 0, n);
            if (n < b.Length) return all.ToArray();
        }
    }

    private void ParseScript()
    {
        Entry? file = null;
        MediaStream? st = null;
        foreach (string line in Utf8Text.Decode(ReadAll()).Split('\n', '\r', '\0'))
        {
            int p = 0;
            string word = Keyword(line, ref p);
            if (word.Length == 0 || word[0] == '#') continue;
            string Token() => OptionText.GetToken(line, ref p, Spaces) is { Length: > 0 } t ? t : throw SharpFFException.InvalidData($"String required for keyword '{word}'");
            Entry File() => file ?? throw SharpFFException.InvalidData($"{word} without file");
            MediaStream Stream() => Streams.Count > 0 ? st ?? Streams[^1] : throw SharpFFException.InvalidData($"{word} without stream");
            long Time() => ParseUtils.Duration(Keyword(line, ref p));
            switch (word)
            {
                case "ffconcat":
                    if (Keyword(line, ref p) != "version" || Keyword(line, ref p) != "1.0") throw SharpFFException.InvalidData("invalid version");
                    break;
                case "file": _files.Add(file = new(Resolve(Token()))); break;
                case "duration": File().UserDuration = Time(); break;
                case "inpoint": File().In = Time(); break;
                case "outpoint": File().Out = Time(); break;
                case "file_packet_meta":
                    File();
                    string key = Keyword(line, ref p);
                    Meta.Set(file!.Metadata, key, Token());
                    break;
                case "file_packet_metadata":
                    File();
                    string text = Token();
                    int eq = text.IndexOf('=');
                    if (eq <= 0 || eq + 1 == text.Length) throw SharpFFException.InvalidData("failed to parse metadata string");
                    int at = eq + 1;
                    file!.Metadata[text[..eq]] = OptionText.GetToken(text, ref at, "");
                    break;
                case "option":
                    if (_safe) throw SharpFFException.InvalidData("option not allowed if safe");
                    File();
                    string name = Keyword(line, ref p);
                    file!.Options[name] = Token();
                    break;
                case "stream": st = NewStream(); break;
                case "exact_stream_id": Stream().Id = (int)Number(Keyword(line, ref p)); break;
                case "stream_meta":
                    var target = Stream();
                    string tag = Keyword(line, ref p);
                    Meta.Set(target.Metadata, tag, Token());
                    break;
                case "stream_codec":
                    string codec = Keyword(line, ref p);
                    var d = CodecDescriptors.FromName(codec) ?? throw new SharpFFException(ErrorCode.DecoderNotFound, $"codec '{codec}' not found");
                    (Stream().Par.CodecType, Stream().Par.CodecId) = (d.Type, d.Id);
                    break;
                case "stream_extradata": Stream().Par.ExtraData = Hex(Keyword(line, ref p)); break;
                case "chapter":
                    long id = Number(Keyword(line, ref p)), start = Time(), end = Time();
                    if (NewChapter(id, Rational.TimeBaseQ, start, end, null) is not null) break;
                    Log.Error("invalid chapter");
                    if (file is null) throw SharpFFException.InvalidData("no files");
                    return; // as in C: what follows is not read
                default: throw SharpFFException.InvalidData($"unknown keyword '{word}'");
            }
        }
        if (file is null) throw SharpFFException.InvalidData("no files");
        if (file.In != NoPts && file.Out != NoPts && (file.In > file.Out || (ulong)file.Out - (ulong)file.In > long.MaxValue)) throw SharpFFException.InvalidData("invalid in and out points");
    }

    // ----- the files -----

    private static long BestDuration(Entry f, Demuxer d) =>
        f.UserDuration != NoPts ? f.UserDuration : f.Out != NoPts ? SatSub(f.Out, f.FileIn) : d.Duration > 0 ? SatSub(d.Duration, f.FileIn - f.FileStart) : f.NextDts != NoPts ? f.NextDts - f.FileIn : NoPts;

    private void ProbeFile(int n)
    {
        var f = _files[n];
        _in?.Dispose();
        _in = null;
        if (++t_depth > MaxDepth) { t_depth--; throw SharpFFException.InvalidData("concat scripts are nested too deeply"); }
        var options = ChildMuxer.Copy(f.Options);
        options.TryAdd("scan_all_pmts", "0"); // only the tools turn it on
        try { _in = FormatRegistry.Open(f.Url, null, options, Lists); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SharpFFException) { Log.Error($"Impossible to open '{f.Url}'"); throw; }
        finally { t_depth--; }
        _cur = f;
        f.Start = n == 0 ? 0 : unchecked(_files[n - 1].Start + _files[n - 1].Duration);
        f.FileStart = _in.StartTime == NoPts ? 0 : _in.StartTime;
        f.FileIn = f.In == NoPts ? f.FileStart : f.In;
        f.Duration = BestDuration(f, _in);
    }

    private void OpenFile(int n)
    {
        ProbeFile(n);
        var f = _files[n];
        if (_timeMetadata)
        {
            Meta.Set(f.Metadata, "lavf.concatdec.start_time", f.Start.ToString());
            if (f.Duration != NoPts) Meta.Set(f.Metadata, "lavf.concatdec.duration", f.Duration.ToString());
        }
        f.Packed = f.Metadata.Count > 0 ? Packet.PackDictionary(f.Metadata) : null;
        MatchStreams();
        if (f.In != NoPts && !_in!.SeekFile(-1, long.MinValue, f.In, f.In, SeekFlags.None)) throw new SharpFFException(ErrorCode.IO, $"Cannot seek in '{f.Url}'");
    }

    private static void CopyProperties(MediaStream st, MediaStream source)
    {
        if (st.Par.CodecId != CodecId.None || source.Par.CodecId == CodecId.None)
        {
            if (source.Par.ExtraData.Length > 0)
            {
                if (st.Par.ExtraData.Length <= source.Par.ExtraData.Length) st.Par.ExtraData = source.Par.ExtraData;
                else source.Par.ExtraData.CopyTo(st.Par.ExtraData, 0);
            }
            return;
        }
        st.Par = source.Par.Clone();
        (st.RealFrameRate, st.AvgFrameRate, st.SampleAspectRatio) = (source.RealFrameRate, source.AvgFrameRate, source.SampleAspectRatio);
        st.SetTimeBase(source.TimeBase.Num, source.TimeBase.Den);
        foreach (var (k, v) in source.Metadata) Meta.Set(st.Metadata, k, v);
        ParametersChanged(st);
    }

    private void MatchStreams()
    {
        for (int i = _cur.Streams.Count; i < _in!.Streams.Count; i++)
        {
            var map = new Map();
            var st = _in.Streams[i];
            if (_convert && st.Par.CodecId == CodecId.H264 && st.Par.ExtraData.Length > 0 && !NalUnits.HasStartCode(st.Par.ExtraData))
            {
                map.Filter = new H264ToAnnexBFilter(st.Par);
                if (map.Filter.OutputParameters is { } par) st.Par = par.Clone();
            }
            _cur.Streams.Add(map);
            if (!_exactId)
            {
                CopyProperties(i < Streams.Count ? Streams[i] : NewStream(), st);
                map.Output = i;
            }
            else
                foreach (var o in Streams)
                {
                    if (o.Id != st.Id) continue;
                    CopyProperties(o, st);
                    map.Output = o.Index;
                }
        }
    }

    private void AddChapters()
    {
        long id = 0;
        foreach (var c in Chapters) id = Math.Max(id, SatAdd(c.Id, 1));
        for (int i = 0; i < _files.Count; i++)
        {
            ProbeFile(i);
            var f = _files[i];
            long end = f.Duration != NoPts ? SatAdd(f.Start, f.Duration) : NoPts;
            if (end == long.MaxValue || id == long.MaxValue || end != NoPts && end < f.Start) throw SharpFFException.InvalidData("invalid duration");
            f.UserDuration = f.Duration;
            var c = NewChapter(id++, Rational.TimeBaseQ, f.Start, end, Meta.Get(_in!.Metadata, "title") ?? OptionText.BaseName(f.Url)) ?? throw SharpFFException.InvalidData("invalid chapter");
            foreach (var (k, v) in _in.Metadata) c.Metadata.TryAdd(k, v);
            if (end != NoPts) continue;
            Log.Warn($"Could not determine the duration of '{f.Url}', no chapters will be added for the following files");
            break;
        }
        Chapters.Sort(static (a, b) => MathUtil.CompareTs(a.Start, a.TimeBase, b.Start, b.TimeBase));
    }

    public override void ReadHeader()
    {
        (_safe, _convert, _timeMetadata) = (Options.Bool("safe", true), Options.Bool("auto_convert", true), Options.Bool("segment_time_metadata"));
        ParseScript();
        _exactId = Streams.Count > 0;
        if (Options.Bool("chapter_per_file")) AddChapters();
        long time = 0;
        int i = 0;
        for (; i < _files.Count; i++)
        {
            var f = _files[i];
            if (f.Start == NoPts) f.Start = time; else time = f.Start;
            if (f.UserDuration == NoPts)
            {
                if (f.In == NoPts || f.Out == NoPts || unchecked(f.Out - f.In) != SatSub(f.Out, f.In)) break;
                f.UserDuration = f.Out - f.In;
            }
            f.Duration = f.UserDuration;
            if (unchecked((ulong)time + (ulong)f.UserDuration) > long.MaxValue) throw SharpFFException.InvalidData("invalid duration");
            time += f.UserDuration;
        }
        if (i == _files.Count) (Duration, _seekable) = (time, true);
        OpenFile(0);
    }

    private bool NextFile()
    {
        _cur.Duration = BestDuration(_cur, _in!);
        int n = _files.IndexOf(_cur) + 1;
        if (n >= _files.Count)
        {
            _eof = true;
            return false;
        }
        try { OpenFile(n); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SharpFFException)
        {
            // as in C the output ends here, without an error
            Log.Error($"Error during demuxing: {e.Message}");
            EndedWithError = true;
            return false;
        }
        return true;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_eof || _in is null) return false;
        Map map;
        MediaStream st;
        while (true)
        {
            if (!_in.ReadFrame(pkt))
            {
                if (EndedWithError = _in.EndedWithError) return false;
                if (!NextFile()) return false;
                continue;
            }
            MatchStreams();
            st = _in.Streams[pkt.StreamIndex];
            if (_cur.Out != NoPts && pkt.Dts != NoPts && MathUtil.CompareTs(pkt.Dts, st.TimeBase, _cur.Out, Rational.TimeBaseQ) >= 0)
            {
                pkt.Unref();
                if (!NextFile()) return false;
                continue;
            }
            map = _cur.Streams[pkt.StreamIndex];
            if (map.Output >= 0) break;
            pkt.Unref();
        }
        map.Filter?.Filter(pkt);
        var sti = st.State;
        if (pkt.Dts != NoPts && sti.FirstDts != NoPts && pkt.Dts <= sti.FirstDts) Streams[map.Output].State.SeekDiscard = false;
        long delta = MathUtil.RescaleQ(unchecked(_cur.Start - _cur.FileIn), Rational.TimeBaseQ, st.TimeBase);
        if (pkt.Pts != NoPts) pkt.Pts = unchecked(pkt.Pts + delta);
        if (pkt.Dts != NoPts) pkt.Dts = unchecked(pkt.Dts + delta);
        if (_cur.Packed is { } packed) pkt.SetSideData(PacketSideDataType.StringsMetadata, packed);
        if (_cur.Duration == NoPts && sti.CurDts != NoPts)
        {
            long next = MathUtil.RescaleQ(sti.CurDts, st.TimeBase, Rational.TimeBaseQ);
            if (_cur.NextDts == NoPts || next > _cur.NextDts) _cur.NextDts = next;
        }
        pkt.StreamIndex = map.Output;
        return true;
    }

    // ----- seeking -----

    protected override bool HasSeek2 => true;

    private bool TrySeek(int stream, long min, long ts, long max, SeekFlags flags)
    {
        long t0 = _cur.Start - _cur.FileIn;
        ts -= t0;
        if (min != long.MinValue) min -= t0;
        if (max != long.MaxValue) max -= t0;
        if (stream >= 0)
        {
            if (stream >= _in!.Streams.Count) return false;
            RescaleInterval(Rational.TimeBaseQ, _in.Streams[stream].TimeBase, ref min, ref ts, ref max);
        }
        return _in!.SeekFile(stream, min, ts, max, flags);
    }

    protected override bool Seek2(int stream, long min, long ts, long max, SeekFlags flags)
    {
        if ((flags & (SeekFlags.Byte | SeekFlags.Frame)) != 0) return false;
        if (stream >= Streams.Count) return false;
        if (stream >= 0) RescaleInterval(Streams[stream].TimeBase, Rational.TimeBaseQ, ref min, ref ts, ref max);
        int left = 0, right = _files.Count;
        if (ts <= 0) right = 1;
        else if (!_seekable) return false;
        while (right - left > 1)
        {
            int mid = (left + right) / 2;
            if (ts < _files[mid].Start) right = mid; else left = mid;
        }
        var (savedFile, saved) = (_cur, _in);
        bool ok = false;
        try
        {
            if (_cur != _files[left])
            {
                _in = null;
                OpenFile(left);
            }
            ok = TrySeek(stream, min, ts, max, flags);
            if (!ok && left < _files.Count - 1 && _files[left + 1].Start < max)
            {
                if (_in == saved) _in = null;
                OpenFile(left + 1);
                ok = TrySeek(stream, min, ts, max, flags);
            }
        }
        catch (SharpFFException e) { Log.Error(e.Message); ok = false; }
        if (ok)
        {
            if (_in != saved) saved?.Dispose();
            _eof = false;
            return true;
        }
        if (_in != saved) _in?.Dispose();
        (_cur, _in) = (savedFile, saved);
        return false;
    }

    public override void Dispose()
    {
        _in?.Dispose();
        foreach (var f in _files) foreach (var m in f.Streams) m.Filter?.Dispose();
        base.Dispose();
    }
}
