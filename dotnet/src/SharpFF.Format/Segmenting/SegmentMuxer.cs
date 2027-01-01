// Port of libavformat/segment.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format.Images;
using SharpFF.Format.Mov;
using SharpFF.Format.Mux;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

internal sealed class SegmentMuxer : Muxer
{
    private enum ListType { Undefined = -1, Flat, Csv, M3u8, Ext, Ffconcat }
    private struct Entry
    {
        public int Index;
        public double Start, End;
        public long StartPts, LastDuration;
        public string FileName;
    }

    private static readonly Rational s_us = Rational.TimeBaseQ;
    private MuxerInfo _format = null!;
    private CodecOptions _formatOptions = [];
    private ChildMuxer? _child;
    private int _index, _wrap, _wraps, _count, _listFlags, _listSize, _frameCount, _segmentFrames, _reference = -1;
    private long _clockOffset, _clockWrap, _lastClock, _time, _minDuration, _delta, _initialOffset, _firstPts = FFConst.NoPts;
    private bool _useClock, _cut, _strftime, _incrementTc, _individual, _writeHeader, _reset, _breakAnywhere, _writeEmpty, _null, _rename;
    private string? _list, _prefix, _headerFile;
    private ListType _listType;
    private IOWriter? _listIo;
    private long[]? _times;
    private int[]? _frames;
    private Entry _cur;
    private readonly List<Entry> _entries = [];

    public override bool TsNegative => false;

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done) => _child!.Mux.CheckBitstream(_child.Mux.Streams[st.Index], pkt, out done);

    private void ReadOptions()
    {
        var o = Options;
        _formatOptions = OptionText.Dictionary(o.Text("segment_format_options"));
        (_list, _prefix, _headerFile) = (o.Text("segment_list"), o.Text("segment_list_entry_prefix"), o.Text("segment_header_filename"));
        _listFlags = o.Flags("segment_list_flags", 1, ("cache", 1), ("live", 2));
        _listSize = o.Int("segment_list_size", 0, 0);
        _listType = (ListType)o.Enum("segment_list_type", -1, ("flat", 0), ("csv", 1), ("ext", 3), ("ffconcat", 4), ("m3u8", 2), ("hls", 2));
        (_useClock, _clockOffset, _clockWrap) = (o.Bool("segment_atclocktime"), o.Duration("segment_clocktime_offset", 0, 0, 86400000000), o.Duration("segment_clocktime_wrap_duration", long.MaxValue));
        (_time, _delta, _minDuration) = (o.Duration("segment_time", 2000000, long.MinValue), o.Duration("segment_time_delta", 0), o.Duration("min_seg_duration", 0));
        (_wrap, _index, _wraps) = (o.Int("segment_wrap", 0, 0), o.Int("segment_start_number", 0, 0), o.Int("segment_wrap_number", 0, 0));
        (_strftime, _incrementTc, _breakAnywhere) = (o.Bool("strftime"), o.Bool("increment_tc"), o.Bool("break_non_keyframes"));
        (_individual, _writeHeader) = (o.Bool("individual_header_trailer", true), o.Bool("write_header_trailer", true));
        (_reset, _initialOffset, _writeEmpty) = (o.Bool("reset_timestamps"), o.Duration("initial_offset", 0, -long.MaxValue), o.Bool("write_empty_segments"));
    }

    private void Init()
    {
        ReadOptions();
        if (!_writeHeader) _individual = false;
        if (_headerFile is not null) (_writeHeader, _individual) = (true, false);
        string? times = Options.Text("segment_times"), frames = Options.Text("segment_frames");
        if ((_time != 2000000 ? 1 : 0) + (times is null ? 0 : 1) + (frames is null ? 0 : 1) > 1)
            throw SharpFFException.InvalidArgument("segment_time, segment_times, and segment_frames options are mutually exclusive, select just one of them");
        if (times is not null || frames is not null) _minDuration = 0;
        if (times is not null)
        {
            _times = [.. times.Split(',').Select(ParseUtils.Duration)];
            for (int i = 1; i < _times.Length; i++) if (_times[i - 1] > _times[i]) throw SharpFFException.InvalidArgument($"Specified time {_times[i]} is smaller than the last time {_times[i - 1]}");
        }
        else if (frames is not null)
        {
            _frames = [.. frames.Split(',').Select(static s => int.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out int f) && f is > 0 and < int.MaxValue ? f
                : throw SharpFFException.InvalidArgument($"Invalid frame number '{s}'"))];
            for (int i = 1; i < _frames.Length; i++) if (_frames[i - 1] > _frames[i]) throw SharpFFException.InvalidArgument($"Specified frame {_frames[i]} is smaller than the last frame {_frames[i - 1]}");
        }
        else
        {
            if (_useClock)
            {
                if (_time <= 0) throw SharpFFException.InvalidArgument("Invalid negative segment_time with segment_atclocktime option set");
                _clockOffset = _time - _clockOffset % _time;
            }
            if (_minDuration > _time) throw SharpFFException.InvalidArgument("min_seg_duration cannot be greater than segment_time");
        }
        if (_list is not null)
        {
            if (_listType == ListType.Undefined)
                _listType = OptionText.HasExtension(_list, "csv") ? ListType.Csv : OptionText.HasExtension(_list, "ext") ? ListType.Ext : OptionText.HasExtension(_list, "m3u8") ? ListType.M3u8
                    : OptionText.HasExtension(_list, "ffcat,ffconcat") ? ListType.Ffconcat : ListType.Flat;
            if (_listSize == 0 && _listType != ListType.M3u8) OpenList();
            else _rename = UrlProtocols.IsFile(_list);
        }
        SelectReference();
        _format = ChildMuxer.Guess(Options.Text("segment_format"), Url);
        if (_format.NoFile) throw SharpFFException.InvalidArgument($"format {_format.Name} not supported.");
        foreach (var s in Streams) s.Par = s.Par.Clone(); // an encoder changes its extradata at the end, which must not reach the header of the last segment
        CreateChild();
        SetFileName();
        var oc = _child!;
        if (_writeHeader)
        {
            string url = oc.Mux.Url;
            if (_headerFile is not null) oc.Mux.Url = _headerFile;
            oc.OpenFile(_individual);
            oc.Mux.Url = url;
        }
        else
        {
            oc.SetOutput(new(Stream.Null));
            oc.Mux.IO.DisableSeek();
            _null = true;
        }
    }

    private void SelectReference()
    {
        string spec = Options.GetValueOrDefault("reference_stream", "auto");
        if (spec == "auto")
        {
            foreach (var type in (ReadOnlySpan<MediaType>)[MediaType.Video, MediaType.Audio, MediaType.Subtitle, MediaType.Data, MediaType.Attachment])
                if ((_reference = Streams.FindIndex(s => s.Par.CodecType == type && (s.Disposition & Disposition.AttachedPic) == 0)) >= 0) break;
        }
        else
        {
            var match = StreamSpecifier.Parse(spec);
            _reference = Streams.FindIndex(s => match.Matches(Streams, s));
        }
        if (_reference < 0) throw SharpFFException.InvalidArgument($"Could not select stream matching identifier '{spec}'");
    }

    /// <summary>segment_mux_init.</summary>
    private void CreateChild()
    {
        _child?.Dispose();
        _child = new(this, _format, "", _formatOptions) { Filters = false };
        _child.CloneAll(this);
        _child.DropForeignTags();
        _child.ClonePrograms(this);
    }

    private void SetFileName()
    {
        if (_wrap != 0) _index %= _wrap;
        string name = _strftime ? Image2Muxer.Strftime(Url, DateTime.Now)
            : Image2Demuxer.FrameFileName(Url, _index, false) ?? throw SharpFFException.InvalidArgument($"Invalid segment filename template '{Url}'");
        _child!.Mux.Url = name;
        _cur.FileName = _prefix + OptionText.BaseName(name);
    }

    public override void WriteHeader()
    {
        Init();
        var oc = _child!;
        oc.WriteHeader();
        oc.CheckOptions(_formatOptions);
        for (int i = 0; i < Streams.Count; i++) Streams[i].SetTimeBase(oc.Mux.Streams[i].TimeBase.Num, oc.Mux.Streams[i].TimeBase.Den);
        if (_writeHeader && _headerFile is null) return;
        oc.Flush();
        oc.OpenFile(_individual);
        _null = false;
    }

    private void Start(bool header)
    {
        if (header) CreateChild();
        _index++;
        if (_wrap != 0 && _index % _wrap == 0) _wraps++;
        SetFileName();
        var oc = _child!;
        oc.OpenFile(_individual);
        if (header) oc.WriteHeader();
        if (!_formatOptions.TryGetValue("mpegts_flags", out var f) || f.StartsWith('+') || !header) oc.Mux.ResendHeaders();
        _segmentFrames = 0;
    }

    private void OpenList()
    {
        _listIo?.Dispose();
        _listIo = IOWriter.CreateFile(_rename ? _list + ".tmp" : _list!);
        if (_listType == ListType.M3u8 && _entries.Count > 0)
        {
            double max = 0;
            foreach (var e in _entries) max = Math.Max(max, e.End - e.Start);
            _listIo.WriteUtf8($"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:{_entries[0].Index}\n#EXT-X-ALLOW-CACHE:{((_listFlags & 1) != 0 ? "YES" : "NO")}\n#EXT-X-TARGETDURATION:{(long)Math.Ceiling(max)}\n");
        }
        else if (_listType == ListType.Ffconcat) _listIo.WriteUtf8("ffconcat version 1.0\n");
    }

    private static string F(double v) => v.ToString("F6", CultureInfo.InvariantCulture);
    private static string Csv(string s) => s.AsSpan().ContainsAny("\",\n\r") ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    private void PrintEntry(in Entry e) => _listIo!.WriteUtf8(_listType switch
    {
        ListType.Flat => e.FileName + "\n",
        ListType.Csv or ListType.Ext => $"{Csv(e.FileName)},{F(e.Start)},{F(e.End)}\n",
        ListType.M3u8 => $"#EXTINF:{F(e.End - e.Start)},\n{e.FileName}\n",
        _ => $"file {OptionText.EscapeBlanks(e.FileName)}\n",
    });

    private void End(bool trailer, bool last)
    {
        var oc = _child!;
        if (!oc.IsOpen) throw SharpFFException.InvalidArgument("no segment is open");
        try
        {
            if ((!trailer || oc.Mux is not Ogg.OggMuxer) && !oc.Flush() && !trailer) oc.Flush(); // Ogg marks its last page in the trailer
            if (trailer) oc.WriteTrailer();
            if (_list is not null)
            {
                if (_listSize != 0 || _listType == ListType.M3u8)
                {
                    _entries.Add(_cur);
                    if (_listSize != 0 && _count >= _listSize) _entries.RemoveAt(0);
                    OpenList();
                    foreach (var e in _entries) PrintEntry(e);
                    if (_listType == ListType.M3u8 && last) _listIo!.WriteUtf8("#EXT-X-ENDLIST\n");
                    _listIo!.Dispose();
                    _listIo = null;
                    if (_rename) File.Move(_list + ".tmp", _list, true);
                }
                else
                {
                    PrintEntry(_cur);
                    _listIo!.Flush();
                }
            }
            _count++;
            if (!_incrementTc) return;
            if (Streams.Find(static s => s.Par.CodecType == MediaType.Video) is { } first) Advance(Metadata, first.AvgFrameRate);
            foreach (var s in Streams) if (s.Par.CodecType == MediaType.Video) Advance(s.Metadata, s.AvgFrameRate);
        }
        finally { oc.Close(); }
    }

    private void Advance(Dictionary<string, string> d, Rational rate)
    {
        if (Meta.Get(d, "timecode") is not { } text) return;
        try
        {
            var tc = SmpteTimecode.Create(rate, text);
            if (MovDemuxer.Timecode(rate, tc.Start + (int)((_cur.End - _cur.Start) * rate.ToDouble()), tc.Drop, false, false) is { } next) d["timecode"] = next;
        }
        catch (SharpFFException) { }
    }

    public override void WritePacket(Packet pkt)
    {
        if (!_child!.IsOpen || !_child.HeaderWritten) throw SharpFFException.InvalidArgument("no segment is open");
        var st = Streams[pkt.StreamIndex];
        if (st.Par.ExtraData.Length == 0 && pkt.SideData?.Find(static s => s.Type == PacketSideDataType.NewExtradata) is { Data.Length: > 0 } extra) st.Par.ExtraData = extra.Data[..];
        bool reference = pkt.StreamIndex == _reference;
        double tb = st.TimeBase.ToDouble();
        while (true)
        {
            long end = long.MaxValue, pts = 0;
            int startFrame = int.MaxValue;
            if (_times is not null) end = _count < _times.Length ? _times[_count] : long.MaxValue;
            else if (_frames is not null) startFrame = _count < _frames.Length ? _frames[_count] : int.MaxValue;
            else if (_useClock)
            {
                long wrapped = (DateTime.Now.TimeOfDay.Ticks / 10 + _clockOffset) % _time;
                if (wrapped < _lastClock && wrapped < _clockWrap) _cut = true;
                _lastClock = wrapped;
            }
            else end = _time * (_count + 1);
            if (pkt.Pts != FFConst.NoPts) pts = MathUtil.RescaleQ(pkt.Pts, st.TimeBase, s_us);
            if (_firstPts == FFConst.NoPts && reference && pkt.Pts != FFConst.NoPts) _firstPts = pts;
            if (_firstPts != FFConst.NoPts) end += long.MaxValue - end >= _firstPts ? _firstPts : long.MaxValue - end;
            if (!reference || !pkt.IsKey && !_breakAnywhere || _segmentFrames == 0 && !_writeEmpty ||
                !(_cut || _frameCount >= startFrame || pkt.Pts != FFConst.NoPts && pts - _cur.StartPts >= _minDuration && MathUtil.CompareTs(pkt.Pts, st.TimeBase, end - _delta, s_us) >= 0)) break;
            if (_cur.LastDuration == 0) _cur.End = pkt.Pts * tb;
            End(_individual, false);
            Start(_individual);
            _cut = false;
            _cur.Index = _index + _wrap * _wraps;
            _cur.End = _cur.Start = pkt.Pts * tb;
            _cur.StartPts = MathUtil.RescaleQ(pkt.Pts, st.TimeBase, s_us);
            if (!(_times is not null || _frames is null && !_useClock && _writeEmpty)) break;
        }
        if (reference)
        {
            if (pkt.Pts != FFConst.NoPts) _cur.End = Math.Max(_cur.End, (pkt.Pts + pkt.Duration) * tb);
            _cur.LastDuration = pkt.Duration;
        }
        long offset = MathUtil.RescaleQ(_initialOffset - (_reset ? _cur.StartPts : 0), s_us, st.TimeBase);
        if (pkt.Pts != FFConst.NoPts) pkt.Pts += offset;
        if (pkt.Dts != FFConst.NoPts) pkt.Dts += offset;
        try { _child!.Writer.WriteChained(pkt.StreamIndex, pkt, st.TimeBase, _initialOffset != 0 || _reset || _child.Mux.Interleaver is not null); }
        finally
        {
            if (reference)
            {
                _frameCount++;
                _segmentFrames++;
            }
        }
    }

    public override void WriteTrailer()
    {
        if (_writeHeader)
        {
            End(true, true);
            return;
        }
        End(false, true);
        _child!.SetOutput(new(Stream.Null));
        _child.Mux.IO.DisableSeek();
        _null = true;
        _child.WriteTrailer();
    }

    public override void Dispose()
    {
        _listIo?.Dispose();
        if (_null) _child?.Mux.IO?.Dispose();
        _child?.Dispose();
        base.Dispose();
    }
}
