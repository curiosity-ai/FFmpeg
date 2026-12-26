// Port of libavfilter/f_graphmonitor.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>graphmonitor and agraphmonitor: draws the state of all filters and links.</summary>
public sealed class GraphMonitorFilter : ActivateFilter
{
    private const uint White = 0xffffff, Yellow = 0x00ffff, Red = 0x0000ff, Green = 0x00ff00, Blue = 0xff0000, Gray = 0x808080;
    private const int Compact = 1, NoZero = 2, NoEof = 4, NoDisabled = 8;
    private int _mode, _flags, _w, _h, _item, _x, _y;
    private uint _bg;
    private bool _eof, _last;
    private long _pts = FFConst.NoPts, _next = FFConst.NoPts;
    private readonly List<long> _times = [];
    private Frame _o = null!;

    public GraphMonitorFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [MediaType.Video]);

    protected internal override void Init()
    {
        (_w, _h) = ParseUtils.VideoSize(Options.Str("size"));
        OnOptionsChanged();
    }

    protected override void OnOptionsChanged() => (_mode, _flags, _bg) = (Options.I("mode"), Options.I("flags"), (uint)(byte)(255 * Options.F("opacity")) << 24);

    protected internal override void QueryFormats() => Out.Out.Formats = ValueSet<int>.Of((int)PixelFormat.Rgba);

    protected internal override void ConfigureOutput(Link o)
    {
        var rate = ParseUtils.VideoRate(Options.Str("rate"));
        (o.Width, o.Height, o.Sar, o.FrameRate, o.TimeBase) = (_w, _h, new(1, 1), rate, rate.Invert());
    }

    private void Text(int x, ReadOnlySpan<char> s, uint color)
    {
        if (_y + 8 >= _h || x + s.Length * 8 >= _w) return;
        var bit = Vector256.Create(0x80, 0x40, 0x20, 0x10, 8, 4, 2, 1);
        var (alpha, ink) = (Vector256.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255), Vector256.Create(color));
        var d = _o.Data(0)[(_y * _o.Stride(0) + x * 4)..];
        for (int cy = 0; cy < 8; cy++, d = d[_o.Stride(0)..])
        {
            var row = d[..(s.Length * 32)];
            var font = VgaFont.Cga[cy..];
            foreach (char c in s)
            {
                int bits = font[(c & 127) * 8];
                if (bits != 0)
                {
                    var p = Vector256.Create<byte>(row);
                    var set = Vector256.Equals(Vector256.Create(bits) & bit, bit).AsByte();
                    Vector256.ConditionalSelect(set, p & alpha | ink.AsByte(), p).CopyTo(row);
                }
                row = row[32..];
            }
        }
    }

    private void Item(ReadOnlySpan<char> s, uint color = White)
    {
        Text(_x, s, color);
        _x += s.Length * 8;
    }

    private readonly char[] _text = new char[256];
    /// <summary>A buffer for <c>TryWrite</c>, so that drawing leaves no garbage.</summary>
    private Span<char> Buffer => _text;
    private void Written(int n, uint color = White) => Item(_text.AsSpan(0, n), color);
    private static CultureInfo Culture => CultureInfo.InvariantCulture;

    private static (int Frames, int Samples) QueuedOn(Link l) => l.Dst switch
    {
        ActivateFilter a => a.Queued(l.DstPad),
        BufferSink { Discards: false } s => s.Waiting,
        SyncFilter s => (l.Waiting.Count + s.Waiting(l.DstPad).Count, l.Waiting.Sum(static f => f.SampleCount) + s.Waiting(l.DstPad).Sum(static f => f.SampleCount)),
        _ => (l.Waiting.Count, l.Waiting.Sum(static f => f.SampleCount)),
    };

    private void Number(int flag, string name, long v)
    {
        if ((_flags & flag) != 0 && ((_mode & NoZero) == 0 || v != 0))
        {
            Buffer.TryWrite(Culture, $" | {name}: {v}", out int n);
            Written(n);
        }
    }

    private void Items(Filter f, Link l)
    {
        var (frames, samples) = QueuedOn(l);
        bool video = l.Type == MediaType.Video;
        while (_times.Count <= _item) _times.Add(0);
        long now = l.CurrentTime, delta = unchecked(now - _times[_item]);
        int n;
        if ((_flags & 64) != 0)
        {
            Buffer.TryWrite(Culture, $" | format: {(video ? PixelFormats.GetName(l.PixelFormat) : l.SampleFormat.Name)}", out n);
            Written(n);
        }
        if ((_flags & 128) != 0)
        {
            if (video) Buffer.TryWrite(Culture, $" | size: {l.Width}x{l.Height}", out n);
            else Buffer.TryWrite(Culture, $" | channels: {l.Layout.Channels}", out n);
            Written(n);
        }
        if ((_flags & 256) != 0)
        {
            if (video) Buffer.TryWrite(Culture, $" | fps: {l.FrameRate.Num}/{l.FrameRate.Den}", out n);
            else Buffer.TryWrite(Culture, $" | samplerate: {l.SampleRate}", out n);
            Written(n);
        }
        if ((_flags & 32) != 0)
        {
            Buffer.TryWrite(Culture, $" | tb: {l.TimeBase.Num}/{l.TimeBase.Den}", out n);
            Written(n);
        }
        if ((_flags & 1) != 0 && ((_mode & NoZero) == 0 || frames != 0))
        {
            Item(" | queue: ");
            frames.TryFormat(Buffer, out n, provider: Culture);
            Written(n, frames >= 50 ? Red : frames >= 10 ? Yellow : frames > 0 ? Green : White);
        }
        Number(2, "in", l.FramesIn);
        Number(4, "out", l.FramesIn - frames);
        Number(1 << 14, "delta", frames);
        Number(1 << 10, "sin", l.SamplesIn);
        Number(1 << 11, "sout", l.SamplesIn - samples);
        Number(1 << 15, "sdelta", samples);
        void Time(int flag, string name, long v, bool time)
        {
            if ((_flags & flag) != 0 && ((_mode & NoZero) == 0 || v != 0)) Item($" | {name}: {(time ? CFormat.Time(v, Rational.TimeBaseQ) : CFormat.Timestamp(v))}");
        }
        Time(8, "pts", now, false);
        Time(1 << 12, "pts_delta", delta, false);
        Time(16, "time", now, true);
        Time(1 << 13, "time_delta", delta, true);
        if ((_flags & 512) != 0 && Done(l)) Item(" | eof", Blue);
        if ((_flags & 65536) != 0 && f.IsDisabled) Item(" | off", Gray);
        _times[_item++] = now;
    }

    private static bool Done(Link l) => l.Eof || l.Closed;

    private void Links(Filter f, Link?[] links, bool input)
    {
        for (int j = 0; j < links.Length; j++)
        {
            var l = links[j]!;
            if ((_mode & Compact) != 0 && QueuedOn(l).Frames == 0 || (_mode & NoEof) != 0 && Done(l)) continue;
            _x = 10;
            int n;
            if (input) Buffer.TryWrite(Culture, $"in{j}: ", out n);
            else Buffer.TryWrite(Culture, $"out{j}: ", out n);
            Written(n);
            Item(input ? l.Src.Instance : l.Dst.Instance);
            _x += 10;
            Items(f, l);
            _y += 10;
        }
    }

    private void Draw()
    {
        _o = NewVideo(Out);
        var first = _o.Row(0, 0, 4 * _w);
        for (int x = 0; x < first.Length; x += 4) BinaryPrimitives.WriteUInt32LittleEndian(first[x..], _bg);
        for (int y = 1; y < _h; y++) first.CopyTo(_o.Row(0, y, 4 * _w));
        _item = _y = 0;
        foreach (var f in Graph.Filters)
        {
            if ((_mode & Compact) != 0 && !Array.Exists(f.Inputs, static l => QueuedOn(l!).Frames > 0) && !Array.Exists(f.Outputs, static l => QueuedOn(l!).Frames > 0)) continue;
            if ((_mode & NoEof) != 0 && Array.TrueForAll(f.Inputs, static l => Done(l!)) && Array.TrueForAll(f.Outputs, static l => Done(l!))) continue;
            if ((_mode & NoDisabled) != 0 && f.IsDisabled) continue;
            Text(0, f.Instance, White);
            Text(f.Instance.Length * 8 + 10, f.Name, White);
            _y += 10;
            Links(f, f.Inputs, true);
            _y += 2;
            Links(f, f.Outputs, false);
            _y += 5;
        }
        (_o.Pts, _o.Duration) = (_pts, 1);
        _pts++;
        _last = _asked = false;
        Send(0, _o);
    }

    protected override bool Activate()
    {
        bool any = false;
        if (!_eof && TakeFrame(0) is { } f)
        {
            any = true;
            if (f.Pts != FFConst.NoPts)
            {
                _next = Rescale(f.Pts, In.TimeBase, Out.TimeBase);
                if (_pts == FFConst.NoPts) _pts = _next;
            }
            Graph.Recycle(f);
        }
        else if (_eof) _next = unchecked(_pts + 1);
        if (_eof && !_last)
        {
            SendEof(0, _next);
            return false;
        }
        if (_eof || _pts < _next && _asked)
        {
            Draw();
            return true;
        }
        if (Ended(0)) return _eof = _last = true;
        if (_asked && !any) _forwarded |= In is { Eof: false, Closed: false } && In.Src.Request();
        return any;
    }

    private bool _forwarded;
    /// <summary>ff_outlink_frame_wanted.</summary>
    private bool _asked;

    /// <summary>As in C, the request only marks the filter; the next step draws, or asks its input.</summary>
    protected internal override bool Request()
    {
        if (AllOutputsDone) return false;
        long before = _pts;
        (_asked, _forwarded) = (true, false);
        Graph.SetReady(this, 100);
        Graph.RunReady();
        return _forwarded || _pts != before;
    }
}
