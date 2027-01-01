// Port of libavfilter/af_channelmap.c, af_channelsplit.c, af_amerge.c, af_join.c, af_apad.c, af_asetnsamples.c and af_asetrate.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter;

internal static class Layouts
{
    /// <summary>av_channel_layout_retype(AV_CHANNEL_LAYOUT_RETYPE_FLAG_CANONICAL) of a custom layout.</summary>
    public static ChannelLayout Canonical(ReadOnlySpan<int> ids)
    {
        bool unknown = true, native = true, ambisonic = true;
        ulong mask = 0;
        int previous = -1;
        for (int i = 0; i < ids.Length; i++)
        {
            int id = ids[i];
            unknown &= id == ChannelLayout.ChanUnknown;
            native &= id > previous && id < 63;
            if (native) mask |= 1UL << id;
            ambisonic &= id == ChannelLayout.ChanAmbisonicBase + i;
            previous = id;
        }
        if (unknown) return ChannelLayout.Unspecified(ids.Length);
        if (native) return ChannelLayout.FromMask(mask);
        int order = (int)Math.Sqrt(ids.Length) - 1;
        return ambisonic && (order + 1) * (order + 1) == ids.Length ? ChannelLayout.Ambisonic(order) : ChannelLayout.Custom(ids.ToArray());
    }

    public static ChannelLayout Parse(string s) => ChannelLayout.TryParse(s, out var l) ? l : throw SharpFFException.InvalidArgument($"Error parsing channel layout '{s}'");

    public static readonly SampleFormat[] Planar = [SampleFormat.U8P, SampleFormat.S16P, SampleFormat.S32P, SampleFormat.FltP, SampleFormat.DblP, SampleFormat.S64P];

    /// <summary>A plane of another frame, shared.</summary>
    public static FramePlane Share(Frame f, int plane)
    {
        var p = f.Planes[plane];
        p.Buffer!.AddRef();
        return p;
    }
}

public sealed class ChannelMapFilter : AudioFilter
{
    private struct Entry { public int In, Out, InIndex, OutIndex; }
    private Entry[] _map = [];
    private ChannelLayout _layout;
    private bool _named;

    protected internal override void Init()
    {
        string s = Options.Str("map"), layout = Options.Str("channel_layout");
        if (layout.Length > 0) _layout = Layouts.Parse(layout);
        if (s.Length == 0)
        {
            if (_layout.Channels == 0) throw SharpFFException.InvalidArgument("Output channel layout is not set and cannot be guessed from the maps.");
            _map = new Entry[_layout.Channels];
            for (int i = 0; i < _map.Length; i++) _map[i] = new() { In = -1, Out = _layout.ChannelAt(i), InIndex = i, OutIndex = i };
            return;
        }
        int dash = s.IndexOf('-');
        bool pair = dash >= 0, inNumber = char.IsAsciiDigit(s[0]), outNumber = pair && dash + 1 < s.Length && char.IsAsciiDigit(s[dash + 1]);
        _named = !inNumber;
        var items = s.Split('|');
        if (items[^1].Length == 0) items = items[..^1];
        _map = new Entry[items.Length];
        long mask = 0;
        for (int i = 0; i < items.Length; i++)
        {
            var e = new Entry { In = -1, Out = -1, InIndex = -1, OutIndex = i };
            string a = items[i], b = "";
            if (pair)
            {
                int d = a.IndexOf('-');
                if (d < 0) throw Bad();
                (a, b) = (a[..d], a[(d + 1)..]);
            }
            if (inNumber) e.InIndex = Index(a);
            else e.In = Channel(a);
            if (pair)
            {
                if (outNumber) e.OutIndex = Index(b);
                else
                {
                    e.Out = Channel(b);
                    mask = e.Out < 63 ? mask | 1L << e.Out : -1;
                }
            }
            _map[i] = e;
        }
        if (_layout.Channels == 0) _layout = mask > 0 ? ChannelLayout.FromMask((ulong)mask) : ChannelLayout.Default(_map.Length);
        if (_map.Length != _layout.Channels) throw SharpFFException.InvalidArgument($"Output channel layout {_layout} does not match the number of channels mapped {_map.Length}.");
        var used = new bool[_map.Length];
        foreach (ref var e in _map.AsSpan())
        {
            if (pair && !outNumber) e.OutIndex = _layout.IndexOf(e.Out);
            Check(e.OutIndex, _layout, "out");
            if (used[e.OutIndex]) throw SharpFFException.InvalidArgument($"Mapping assigns channel #{e.OutIndex} twice in output channel layout {_layout}.");
            used[e.OutIndex] = true;
        }
    }

    private static SharpFFException Bad() => SharpFFException.InvalidArgument("Failed to parse channel map");
    private static int Index(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : throw Bad();
    private static int Channel(string s) => ChannelLayout.ChannelFromName(s) is >= 0 and var c ? c : throw Bad();
    private static void Check(int index, ChannelLayout l, string io)
    {
        if ((uint)index >= (uint)l.Channels) throw SharpFFException.InvalidArgument($"{io}put channel not available from {io}put layout '{l}'");
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(Layouts.Planar);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(_layout);
        In.In.Layouts = ValueSet<ChannelLayout>.All;
    }

    protected internal override void ConfigureInput(Link l)
    {
        foreach (ref var e in _map.AsSpan())
        {
            if (_named) e.InIndex = l.Layout.IndexOf(e.In);
            Check(e.InIndex, l.Layout, "in");
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = Graph.NewFrame();
        o.CopyProps(f);
        (o.SampleCount, o.SampleFormat, o.ChannelLayout) = (f.SampleCount, f.SampleFormat, _layout);
        foreach (var e in _map) o.SetPlane(e.OutIndex, Layouts.Share(f, e.InIndex));
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class ChannelSplitFilter : AudioFilter
{
    private ChannelLayout _layout;
    private int[] _map = [];

    protected internal override void Init()
    {
        _layout = Layouts.Parse(Options.Str("channel_layout"));
        string s = Options.Str("channels");
        var l = s == "all" ? _layout : Layouts.Parse(s);
        _map = new int[l.Channels];
        for (int i = 0; i < _map.Length; i++)
        {
            int c = l.ChannelAt(i);
            _map[i] = s == "all" ? i : _layout.IndexOf(c);
            if (_map[i] < 0) throw SharpFFException.InvalidArgument($"Channel name '{ChannelLayout.ChannelName(c)}' not present in channel layout '{_layout}'.");
        }
        OutputTypes = new MediaType[_map.Length];
        Array.Fill(OutputTypes, MediaType.Audio);
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(Layouts.Planar);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(_layout);
        for (int i = 0; i < _map.Length; i++) Outputs[i]!.Out.Layouts = ValueSet<ChannelLayout>.Of(Layouts.Canonical([_layout.ChannelAt(_map[i]) is >= 0 and var c ? c : ChannelLayout.ChanUnknown]));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        for (int i = 0; i < _map.Length; i++)
        {
            if (Outputs[i]!.Closed) continue;
            var o = Graph.NewFrame();
            o.CopyProps(f);
            (o.SampleCount, o.SampleFormat, o.ChannelLayout) = (f.SampleCount, f.SampleFormat, Outputs[i]!.Layout);
            o.SetPlane(0, Layouts.Share(f, _map[i]));
            Send(i, o);
        }
        Graph.Recycle(f);
    }
}

public sealed class AMergeFilter : ActivateAudioFilter
{
    private int _count;
    private int[] _route = [], _channels = [];
    private Frame?[] _in = [];

    protected internal override void Init()
    {
        _count = Options.I("inputs");
        InputTypes = new MediaType[_count];
        Array.Fill(InputTypes, MediaType.Audio);
        (_channels, _in) = (new int[_count], new Frame?[_count]);
    }

    protected internal override bool FormatsReady => Array.TrueForAll(Inputs, static l => l!.Out.Layouts?.Items is { Count: > 0 });

    protected internal override void QueryFormats()
    {
        var ids = new List<int>();
        ulong mask = 0;
        var routes = new int[64];
        for (int i = 0; i < _count; i++)
        {
            var items = Inputs[i]!.Out.Layouts!.Items!;
            var l = items[0];
            if (items.Count > 1) Info($"Using \"{l}\" for input {i + 1}");
            _channels[i] = l.Channels;
            for (int c = 0; c < l.Channels; c++)
            {
                int id = l.ChannelAt(c);
                if (id is >= 0 and < 64)
                {
                    mask |= 1UL << id;
                    routes[id] = ids.Count;
                }
                ids.Add(id == ChannelLayout.ChanNone ? ChannelLayout.ChanUnknown : id);
            }
            Inputs[i]!.In.Layouts = ValueSet<ChannelLayout>.Of(l);
        }
        int n = ids.Count;
        if (n > 64) throw SharpFFException.InvalidArgument("Too many channels (max 64)");
        _route = [.. Enumerable.Range(0, n)];
        ChannelLayout o;
        switch (Options.I("layout_mode"))
        {
            case 0:
                if (System.Numerics.BitOperations.PopCount(mask) != n)
                {
                    Log.Warn($"[{Instance} @ 0x0] Input channel layouts overlap: output layout will be determined by the number of distinct input channels");
                    o = ChannelLayout.Default(n);
                    if (o.Order == ChannelOrder.Unspecified) o = ChannelLayout.FromMask(ulong.MaxValue >> 64 - n);
                    break;
                }
                for (int c = 0, k = 0; c < 64; c++) if ((mask >> c & 1) != 0) _route[routes[c]] = k++;
                o = ChannelLayout.FromMask(mask);
                break;
            case 1:
                o = ChannelLayout.Unspecified(n);
                break;
            default:
                o = Layouts.Canonical([.. ids]);
                break;
        }
        SetSampleFormats(SampleFormat.U8, SampleFormat.S16, SampleFormat.S32, SampleFormat.Flt, SampleFormat.Dbl);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(o);
    }

    protected override bool Activate()
    {
        int n = QueuedSamples(0);
        for (int i = 1; i < _count; i++) n = Math.Min(n, QueuedSamples(i));
        if (n > 0) Merge(n);
        for (int i = 0; i < _count; i++)
        {
            if (QueuedSamples(i) > 0) continue;
            if (Ended(i, out long pts))
            {
                SendEof(0, Rescale(pts, Inputs[i]!.TimeBase, Out.TimeBase));
                return false;
            }
            Want(i);
            break;
        }
        return n > 0;
    }

    private void Merge(int n)
    {
        for (int i = 0; i < _count; i++) _in[i] = TakeSamples(i, n);
        var o = NewAudio(Out, n);
        o.Pts = _in[0]!.Pts;
        o.Duration = MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
        var d = o.AudioData(0);
        int bps = Out.SampleFormat.BytesPerSample, route = 0;
        for (int i = 0; i < _count; i++)
        {
            var s = _in[i]!.AudioData(0);
            for (int c = 0; c < _channels[i]; c++, route++) CopyChannel(s[(c * bps)..], _channels[i], d[(_route[route] * bps)..], _route.Length, n, bps);
            Graph.Recycle(_in[i]!);
            _in[i] = null;
        }
        Send(0, o);
    }

    private static void CopyChannel(ReadOnlySpan<byte> s, int sn, Span<byte> d, int dn, int n, int bps)
    {
        (sn, dn) = (sn * bps, dn * bps);
        for (int i = 0, a = 0, b = 0; i < n; i++, a += sn, b += dn)
            switch (bps)
            {
                case 1: d[b] = s[a]; break;
                case 2: BitConverter.TryWriteBytes(d[b..], BitConverter.ToInt16(s[a..])); break;
                case 4: BitConverter.TryWriteBytes(d[b..], BitConverter.ToInt32(s[a..])); break;
                default: BitConverter.TryWriteBytes(d[b..], BitConverter.ToInt64(s[a..])); break;
            }
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _in) f?.Dispose();
    }
}

public sealed class JoinFilter : ActivateAudioFilter
{
    private struct Entry { public int Input, Index, In, Out; }
    private ChannelLayout _layout;
    private Entry[] _map = [];
    private Frame?[] _in = [];
    private bool _eof;
    private long _eofPts;

    protected internal override void Init()
    {
        int n = Options.I("inputs");
        if (n > 1024) throw SharpFFException.InvalidArgument("join: too many inputs");
        InputTypes = new MediaType[n];
        Array.Fill(InputTypes, MediaType.Audio);
        _in = new Frame?[n];
        _layout = Layouts.Parse(Options.Str("channel_layout"));
        _map = new Entry[_layout.Channels];
        for (int i = 0; i < _map.Length; i++) _map[i] = new() { Input = -1, Index = -1, In = -1, Out = _layout.ChannelAt(i) };
        string s = Options.Str("map");
        if (s.EndsWith('|')) s = s[..^1];
        if (s.Length == 0) return;
        foreach (string item in s.Split('|'))
        {
            int sep = item.IndexOf('-');
            if (sep < 0) throw SharpFFException.InvalidArgument($"Missing separator '-' in channel map '{item}'.");
            string source = item[..sep], name = item[(sep + 1)..];
            int o = ChannelLayout.ChannelFromName(name) is >= 0 and var c ? _layout.IndexOf(c) : -1;
            if (o < 0) throw SharpFFException.InvalidArgument($"Invalid output channel: {name}.");
            ref var e = ref _map[o];
            if (e.Input >= 0) throw SharpFFException.InvalidArgument($"Multiple maps for output channel '{name}'.");
            e.Input = Integer(source, out int used);
            if ((uint)e.Input >= (uint)n) throw SharpFFException.InvalidArgument($"Invalid input stream index: {e.Input}.");
            source = source[Math.Min(used + 1, source.Length)..];
            e.Index = Integer(source, out used);
            if (used == 0)
            {
                e.In = ChannelLayout.ChannelFromName(source);
                if (e.In < 0) throw SharpFFException.InvalidArgument($"Invalid input channel: {source}.");
            }
            else if (e.Index < 0) throw SharpFFException.InvalidArgument($"Invalid input channel index: {e.Index}");
        }
    }

    private static int Integer(string s, out int used) => (int)CScan.Strtol(System.Text.Encoding.UTF8.GetBytes(s), s.StartsWith("0x") ? 16 : 10, out used);

    protected internal override void QueryFormats()
    {
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(_layout);
        foreach (var l in Inputs) l!.In.Layouts = ValueSet<ChannelLayout>.All;
        SetSampleFormats(Layouts.Planar);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var unused = new List<int>[Inputs.Length];
        for (int i = 0; i < unused.Length; i++)
        {
            unused[i] = [];
            var l = Inputs[i]!.Layout;
            for (int c = 0; c < l.Channels && l.ChannelAt(c) >= 0; c++) unused[i].Add(l.ChannelAt(c));
        }
        foreach (ref var e in _map.AsSpan())
        {
            if (e.Input < 0) continue;
            var l = Inputs[e.Input]!.Layout;
            if (e.In >= 0)
            {
                e.Index = l.IndexOf(e.In);
                if (e.Index < 0) throw SharpFFException.InvalidArgument($"Requested channel {ChannelLayout.ChannelName(e.In)} is not present in input stream #{e.Input}.");
            }
            if (e.Index >= l.Channels) throw SharpFFException.InvalidArgument($"Requested channel with index {e.Index} is not present in input stream #{e.Input}.");
            unused[e.Input].Remove(l.ChannelAt(e.Index));
        }
        foreach (ref var e in _map.AsSpan())
            for (int i = 0; i < unused.Length && e.Input < 0; i++) if (unused[i].Remove(e.Out)) (e.Input, e.In) = (i, e.Out);
        foreach (ref var e in _map.AsSpan())
        {
            for (int i = 0; i < unused.Length && e.Input < 0; i++)
                if (unused[i].Count > 0)
                {
                    (e.Input, e.In) = (i, unused[i][0]);
                    unused[i].RemoveAt(0);
                }
            if (e.Input < 0) throw SharpFFException.InvalidArgument($"Could not find input channel for output channel '{ChannelLayout.ChannelName(e.Out)}'.");
            if (e.In >= 0) e.Index = Inputs[e.Input]!.Layout.IndexOf(e.In);
        }
        for (int i = 0; i < unused.Length; i++) if (unused[i].Count == Inputs[i]!.Layout.Channels) Log.Warn($"[{Instance} @ 0x0] No channels are used from input stream {i}.");
    }

    protected override bool Activate()
    {
        if (_in[0] is null)
        {
            _in[0] = TakeFrame(0);
            if (_in[0] is null)
            {
                _eof |= Ended(0);
                if (!_eof) { Want(0); return false; }
            }
        }
        int n = _in[0]?.SampleCount ?? 0;
        for (int i = 1; i < _in.Length && n > 0; i++)
        {
            if (_in[i] is not null) continue;
            _in[i] = TakeSamples(i, n);
            _eof |= Ended(i);
            if (!_eof && _in[i] is null) { Want(i); return false; }
        }
        foreach (var f in _in)
        {
            n = f is null ? 0 : Math.Min(n, f.SampleCount);
            if (n == 0) break;
        }
        if (n == 0)
        {
            for (int i = 0; i < _in.Length; i++) if (_eof && QueuedSamples(i) <= 0 && _in[i] is null) { SendEof(0, _eofPts); break; }
            return false;
        }
        var o = Graph.NewFrame();
        (o.SampleCount, o.SampleFormat, o.ChannelLayout, o.SampleRate) = (n, Out.SampleFormat, _layout, Out.SampleRate);
        for (int i = 0; i < _map.Length; i++) o.SetPlane(i, Layouts.Share(_in[_map[i].Input]!, _map[i].Index));
        o.Duration = MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
        o.Pts = _in[0]!.Pts;
        _eofPts = unchecked(o.Pts + o.Duration);
        for (int i = 0; i < _in.Length; i++)
        {
            Graph.Recycle(_in[i]!);
            _in[i] = null;
        }
        Send(0, o);
        return true;
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _in) f?.Dispose();
    }
}

public sealed class AudioPadFilter : AudioFilter
{
    private long _next = FFConst.NoPts, _pad, _padLeft, _whole, _wholeLeft;
    protected override bool InternalTimeline => true;

    protected internal override void Init()
    {
        (_pad, _whole) = (Options.L("pad_len"), Options.L("whole_len"));
        if (_pad >= 0 && _whole >= 0) throw SharpFFException.InvalidArgument("Both whole and pad length are set, this is not possible");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (Options.L("pad_dur") is >= 0 and var p) _pad = MathUtil.Rescale(p, o.SampleRate, 1000000);
        if (Options.L("whole_dur") is >= 0 and var w) _whole = MathUtil.Rescale(w, o.SampleRate, 1000000);
        (_padLeft, _wholeLeft) = (_pad, _whole);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_whole >= 0) _wholeLeft = Math.Max(_wholeLeft - f.SampleCount, 0);
        _next = unchecked(f.Pts + MathUtil.RescaleQ(f.SampleCount, new(1, In.SampleRate), In.TimeBase));
        Send(0, f);
    }

    private bool _eof;
    protected override void OnEof(int pad, long pts)
    {
        _eof = true;
        if (_pad >= 0 || _whole >= 0) while (!AllOutputsDone) Push();
    }

    /// <summary>Endless padding is produced on demand.</summary>
    protected internal override bool Request()
    {
        if (!_eof) return base.Request();
        if (AllOutputsDone) return false;
        Push();
        return true;
    }

    private void Push()
    {
        int n = Options.I("packet_size");
        if (!Enabled) { SendEof(0, _next); return; } // C neither pads nor ends here
        if (_whole >= 0 && _pad < 0) _pad = _padLeft = _wholeLeft;
        if (_pad >= 0 || _whole >= 0)
        {
            n = (int)Math.Min(n, _padLeft);
            _padLeft -= n;
        }
        if (n == 0) { SendEof(0, _next); return; }
        var f = NewAudio(Out, n);
        for (int p = 0; p < f.PlaneCount; p++) AudioUtil.Silence(f.AudioData(p), f.SampleFormat);
        f.Pts = _next;
        if (_next != FFConst.NoPts) _next += MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
        Send(0, f);
    }
}

public sealed class SetSamplesFilter : ActivateAudioFilter
{
    protected override bool InternalTimeline => true;

    protected override bool Activate()
    {
        int n = Enabled ? Options.I("nb_out_samples") : 0;
        var f = n == 0 ? TakeFrame(0) : TakeSamples(0, n);
        if (f is null) return ForwardStatus();
        if (Options.B("pad") && Enabled && f.SampleCount < n)
        {
            var o = NewAudio(Out, n);
            o.CopyProps(f);
            for (int p = 0; p < f.PlaneCount; p++)
            {
                var (s, d) = (f.AudioData(p).Length, o.AudioData(p).Length);
                f.AudioData(p).CopyTo(o.AudioData(p));
                AudioUtil.Silence(o.AudioData(p)[s..d], o.SampleFormat);
            }
            Graph.Recycle(f);
            f = o;
        }
        Send(0, f);
        return true;
    }
}

public sealed class SetRateFilter : AudioFilter
{
    private bool _rescale;
    protected internal override bool MetadataOnly => true;

    protected internal override void QueryFormats()
    {
        In.In.SampleRates = ValueSet<int>.All;
        Out.Out.SampleRates = ValueSet<int>.Of(Options.I("sample_rate"));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        _rescale = !(In.TimeBase.Num == 1 && In.TimeBase.Den == In.SampleRate);
        o.TimeBase = _rescale ? In.TimeBase : new(1, o.SampleRate);
        if (_rescale && In.TimeBase.ToDouble() > 1.0 / Math.Max(In.SampleRate, o.SampleRate)) Warn("Time base is inaccurate");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        f.SampleRate = Out.SampleRate;
        if (_rescale) f.Pts = MathUtil.Rescale(f.Pts, In.SampleRate, Out.SampleRate);
        Send(0, f);
    }
}
