// Port of libavcodec/bsf.c (av_bsf_list) and of libavcodec/bsf/{null,noise,setts,dump_extradata,vp9_superframe_split,extract_extradata}.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>av_bsf_list_parse_str: "filter=option=value:option=value,filter".</summary>
public static class BitstreamFilters
{
    /// <summary>Parses a comma separated list and connects the filters.</summary>
    public static BitstreamFilterChain Create(string description, CodecParameters par, Rational timeBase)
    {
        var filters = new List<PacketFilter>();
        var (p, tb) = (par, timeBase);
        var items = Split(description, ',');
        // the whole list is read before the first filter starts
        foreach (string item in items)
            if (item.Split('=')[0] is var name && !Names.Contains(name)) throw new SharpFFException(ErrorCode.FilterNotFound, $"Unknown bitstream filter '{name}'");
        foreach (string item in items)
        {
            int eq = item.IndexOf('=');
            var f = Create(eq < 0 ? item : item[..eq], eq < 0 ? [] : Options(item[(eq + 1)..], FirstOption(item[..eq])), p, tb);
            if (f.OutputParameters is { } o) p = o;
            if (f.OutputTimeBase is { Num: > 0 } t) tb = t;
            filters.Add(f);
        }
        if (filters.Count == 0) throw SharpFFException.InvalidArgument($"No bitstream filters in '{description}'");
        return new(filters, timeBase, tb, p);
    }

    private static readonly System.Buffers.SearchValues<char> s_key = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-./");
    private static readonly string[] s_own = ["null", "noise", "setts", "dump_extra", "extract_extradata", "aac_adtstoasc", "h264_mp4toannexb", "hevc_mp4toannexb", "vvc_mp4toannexb", "av1_frame_merge", "evc_frame_merge", "vp9_superframe", "vp9_superframe_split", "source", "sink", "lcevc_merge"];
    /// <summary>The names of all filters.</summary>
    public static IEnumerable<string> Names => s_own.Concat(CBsf.All.Keys);

    public static PacketFilter Create(string name, Dictionary<string, string> options, CodecParameters par, Rational tb)
    {
        PacketFilter f = name switch
        {
            "null" => new NullFilter(),
            "noise" => new NoiseFilter(options, tb),
            "setts" => new SetTsFilter(options, par, tb),
            "dump_extra" => new DumpExtraFilter(options, par),
            "extract_extradata" when ExtractExtradata.Supports(par.CodecId) => new ExtractExtradataFilter(par, Flag(options, "remove")),
            "aac_adtstoasc" when par.CodecId == CodecId.Aac => new AdtsToAscFilter(par),
            "h264_mp4toannexb" when par.CodecId == CodecId.H264 => new H264ToAnnexBFilter(par),
            "hevc_mp4toannexb" when par.CodecId == CodecId.Hevc => new HevcToAnnexBFilter(par),
            "vvc_mp4toannexb" when par.CodecId == CodecId.Vvc => new MoreVideo.VvcToAnnexBFilter(par),
            "av1_frame_merge" when par.CodecId == CodecId.Av1 => new MoreVideo.Av1FrameMergeFilter(),
            "evc_frame_merge" when par.CodecId == CodecId.Evc => new MoreVideo.EvcFrameMergeFilter(),
            "vp9_superframe" when par.CodecId == CodecId.Vp9 => new Vp9SuperframeFilter(),
            "vp9_superframe_split" when par.CodecId == CodecId.Vp9 => new Vp9SuperframeSplitFilter(),
            "extract_extradata" or "aac_adtstoasc" or "h264_mp4toannexb" or "hevc_mp4toannexb" or "vvc_mp4toannexb" or "av1_frame_merge" or "evc_frame_merge" or "vp9_superframe" or "vp9_superframe_split" =>
                throw SharpFFException.InvalidArgument($"Codec '{CodecDescriptors.GetName(par.CodecId)}' ({(int)par.CodecId}) is not supported by the bitstream filter '{name}'."),
            "source" or "sink" or "lcevc_merge" => throw new SharpFFException(ErrorCode.OperationNotSupported, $"Error parsing bitstream filter sequence '{name}': Operation not supported"), // only in graphs
            _ when CBsf.All.TryGetValue(name, out var create) => new TranslatedFilter(create, options, par, tb),
            _ => throw new SharpFFException(ErrorCode.FilterNotFound, $"Unknown bitstream filter '{name}'"),
        };
        if (options.Count > 0) throw new SharpFFException(ErrorCode.OptionNotFound, $"Bitstream filter '{name}' has no option '{options.First().Key}'");
        return f;
    }

    private static bool Flag(Dictionary<string, string> options, string name) =>
        options.Remove(name, out var v) && v switch { "1" or "true" or "y" or "yes" or "enable" or "enabled" or "on" => true, "0" or "false" or "n" or "no" or "disable" or "disabled" or "off" => false, _ => throw SharpFFException.InvalidArgument($"Invalid value '{v}' for option '{name}'") };

    /// <summary>av_get_token with one separator: quotes and backslashes protect it.</summary>
    private static List<string> Split(string s, char separator)
    {
        var list = new List<string>();
        var b = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && !quoted && i + 1 < s.Length) b.Append(s[++i]);
            else if (c == '\'') quoted = !quoted;
            else if (c == separator && !quoted) { list.Add(b.ToString()); b.Clear(); }
            else b.Append(c);
        }
        if (b.Length > 0) list.Add(b.ToString());
        return list;
    }

    /// <summary>The option that may be given without its name.</summary>
    private static string? FirstOption(string filter) => filter switch
    {
        "noise" => "amount", "setts" => "ts", "dump_extra" => "freq", "extract_extradata" => "remove",
        _ => CBsf.All.TryGetValue(filter, out var f) ? f().p.options?.FirstOrDefault()?.Name : null,
    };

    private static Dictionary<string, string> Options(string s, string? first)
    {
        var d = new Dictionary<string, string>();
        foreach (string x in Split(s, ':'))
        {
            int eq = x.IndexOf('=');
            if (first is not null && (eq <= 0 || x.AsSpan(0, eq).ContainsAnyExcept(s_key))) { d[first] = x; first = null; continue; }
            first = null;
            if (eq <= 0) throw SharpFFException.InvalidArgument($"Missing key or no key/value separator found after key '{x}'");
            d[x[..eq]] = x[(eq + 1)..];
        }
        return d;
    }
}

/// <summary>Filters behind each other, with the send and receive interface of AVBSFContext.</summary>
public sealed class BitstreamFilterChain : IDisposable
{
    private sealed class Stage(PacketFilter f)
    {
        public readonly PacketFilter Filter = f;
        public bool More, InputDone, Done;
    }

    private readonly Stage[] _stages;
    private readonly Packet _input = new();
    private bool _hasInput, _eof;

    public Rational InputTimeBase { get; }
    public Rational OutputTimeBase { get; }
    public CodecParameters OutputParameters { get; }
    /// <summary>Errors of the filters are thrown; otherwise they are logged and the packet is lost.</summary>
    public bool Strict { get; set; }

    internal BitstreamFilterChain(List<PacketFilter> filters, Rational input, Rational output, CodecParameters par) =>
        (_stages, InputTimeBase, OutputTimeBase, OutputParameters) = ([.. filters.Select(static f => new Stage(f))], input, output, par);

    /// <summary>av_bsf_send_packet. The packet is not changed; null is the end of the stream. Everything must be received before the next one.</summary>
    public void Send(Packet? p)
    {
        if (p is null) { _eof = true; return; }
        _input.Ref(p);
        _hasInput = true;
    }

    /// <summary>av_bsf_receive_packet: false when more input is needed, or at the end.</summary>
    public bool TryReceive(Packet p) => Pull(_stages.Length - 1, p);

    private bool Pull(int i, Packet p)
    {
        if (i < 0)
        {
            if (!_hasInput) return false;
            _hasInput = false;
            p.MoveFrom(_input);
            return true;
        }
        var s = _stages[i];
        while (true)
        {
            try
            {
                if (s.More)
                {
                    if (s.Filter.Next(p)) return true;
                    s.More = false;
                }
                if (s.Done) return false;
                if (s.InputDone)
                {
                    if (s.Filter.Flush(p)) return true;
                    s.Done = true;
                    return false;
                }
                if (Pull(i - 1, p))
                {
                    s.More = true;
                    if (s.Filter.Filter(p)) return true;
                }
                else if (i == 0 ? _eof : _stages[i - 1].Done) s.InputDone = true;
                else return false;
            }
            catch (SharpFFException e) when (!Strict)
            {
                s.More = false;
                p.Unref();
                Log.Error($"Error applying bitstream filters to a packet: {e.Message}");
            }
        }
    }

    public void Dispose()
    {
        foreach (var s in _stages) s.Filter.Dispose();
        _input.Dispose();
    }
}

/// <summary>A filter that was translated from C.</summary>
internal sealed class TranslatedFilter(Func<FFBitStreamFilter> create, Dictionary<string, string> options, CodecParameters par, Rational tb) : PacketFilter
{
    private readonly CBsf _bsf = new(create, options, par, tb);
    public override CodecParameters? OutputParameters => _bsf.Parameters;
    public override Rational? OutputTimeBase => _bsf.TimeBase;
    public override bool Filter(Packet pkt)
    {
        _bsf.Send(pkt);
        return _bsf.TryReceive(pkt);
    }
    public override bool Next(Packet pkt) => _bsf.TryReceive(pkt);
    public override bool Flush(Packet pkt)
    {
        _bsf.Send(null);
        return _bsf.TryReceive(pkt);
    }
    public override void Dispose() => _bsf.Dispose();
}

internal sealed class NullFilter : PacketFilter
{
    public override bool Filter(Packet pkt) => true;
}

internal sealed class ExtractExtradataFilter(CodecParameters par, bool remove) : PacketFilter
{
    private readonly MemoryStream? _rest = !remove ? null : par.CodecId != CodecId.Av1 ? new() : throw SharpFFException.NotSupported("extract_extradata: remove=1 is not implemented for AV1");

    public override bool Filter(Packet pkt)
    {
        var e = _rest is null ? ExtractExtradata.ExtractStrict(par.CodecId, pkt.Data) : ExtractExtradata.Remove(par.CodecId, pkt.Data, _rest);
        if (e is null) return true;
        if (_rest is not null)
        {
            pkt.Shrink(0);
            _rest.GetBuffer().AsSpan(0, (int)_rest.Length).CopyTo(pkt.Alloc((int)_rest.Length));
        }
        pkt.SetSideData(PacketSideDataType.NewExtradata, e);
        return true;
    }
}

/// <summary>dump_extra: repeats the global headers in front of key frames, or of all packets.</summary>
internal sealed class DumpExtraFilter : PacketFilter
{
    private readonly byte[] _extra;
    private readonly bool _all;
    private readonly Packet _tmp = new();

    public DumpExtraFilter(Dictionary<string, string> options, CodecParameters par)
    {
        _extra = par.ExtraData;
        if (options.Remove("freq", out var f))
            _all = f switch { "e" or "all" or "1" => true, "k" or "keyframe" or "0" => false, _ => throw SharpFFException.InvalidArgument($"Invalid value '{f}' for option 'freq'") };
    }

    public override bool Filter(Packet pkt)
    {
        if (_extra.Length == 0 || !_all && !pkt.IsKey || pkt.Data.StartsWith(_extra)) return true;
        _tmp.MoveFrom(pkt);
        var d = pkt.Alloc(_extra.Length + _tmp.Size);
        _extra.CopyTo(d);
        _tmp.Data.CopyTo(d[_extra.Length..]);
        pkt.CopyProps(_tmp);
        _tmp.Unref();
        return true;
    }

    public override void Dispose() => _tmp.Dispose();
}

/// <summary>Damages the payload of packets, or drops packets.</summary>
internal sealed class NoiseFilter : PacketFilter
{
    private static readonly string[] s_names = ["n", "tb", "pts", "dts", "nopts", "startpts", "startdts", "duration", "d", "pos", "size", "key", "state"];
    private const int N = 0, Tb = 1, Pts = 2, Dts = 3, NoPts = 4, StartPts = 5, StartDts = 6, Duration = 7, D = 8, Pos = 9, Size = 10, Key = 11, StateVar = 12;
    private readonly Expr _amount;
    private readonly Expr? _drop;
    private readonly uint _dropAmount;
    private readonly double[] _v = new double[13];
    private uint _state, _index;
    private readonly Packet _tmp = new();

    public NoiseFilter(Dictionary<string, string> options, Rational tb)
    {
        options.Remove("amount", out var amount);
        options.Remove("drop", out var drop);
        if (options.Remove("dropamount", out var da) && !uint.TryParse(da, out _dropAmount)) throw SharpFFException.InvalidArgument($"Invalid value '{da}' for option 'dropamount'");
        _amount = Expr.Parse(amount ?? (drop is null && _dropAmount == 0 ? "-1" : "0"), s_names);
        if (drop is not null)
        {
            _dropAmount = 0;
            _drop = Expr.Parse(drop, s_names);
        }
        _v[Tb] = tb.Den != 0 ? tb.ToDouble() : 0;
        _v[NoPts] = _v[StartPts] = _v[StartDts] = FFConst.NoPts;
    }

    public override bool Filter(Packet pkt)
    {
        (_v[N], _v[Pts], _v[Dts], _v[Size], _v[Key], _v[Pos]) = (_index++, pkt.Pts, pkt.Dts, pkt.Size, pkt.IsKey ? 1 : 0, pkt.Position);
        _v[Duration] = _v[D] = pkt.Duration;
        if (_v[StartPts] == FFConst.NoPts) _v[StartPts] = pkt.Pts;
        if (_v[StartDts] == FFConst.NoPts) _v[StartDts] = pkt.Dts;
        double r = _amount.Eval(_v);
        uint amount = double.IsNaN(r) ? 0 : r < 0 ? _state % 10001 + 1 : (uint)(int)r;
        bool drop = false;
        if (_drop is not null)
        {
            r = _drop.Eval(_v);
            if (!double.IsNaN(r)) drop = r < 0 ? Math.Abs((int)r) is > 0 and var m && _state % (uint)m == 0 : r != 0;
        }
        if (_dropAmount != 0) drop = _state % _dropAmount == 0;
        if (drop)
        {
            _v[StateVar] = ++_state;
            pkt.Unref();
            return false;
        }
        uint s = _state;
        if (amount == 0) foreach (byte b in pkt.Data) s += b + 1u;
        else
        {   // the payload may be shared
            _tmp.MoveFrom(pkt);
            var d = pkt.Alloc(_tmp.Size);
            _tmp.Data.CopyTo(d);
            pkt.CopyProps(_tmp);
            _tmp.Unref();
            for (int i = 0; i < d.Length; i++)
            {
                s += d[i] + 1u;
                if (s % amount == 0) d[i] = (byte)s;
            }
        }
        _v[StateVar] = _state = s;
        return true;
    }

    public override void Dispose() => _tmp.Dispose();
}

/// <summary>Sets timestamps from expressions; works one packet behind its input.</summary>
internal sealed class SetTsFilter : PacketFilter
{
    private static readonly string[] s_names =
    [
        "N", "TS", "POS", "PREV_INPTS", "PREV_INDTS", "PREV_INDURATION", "PREV_OUTPTS", "PREV_OUTDTS", "PREV_OUTDURATION", "NEXT_PTS", "NEXT_DTS", "NEXT_DURATION",
        "PTS", "DTS", "DURATION", "STARTPTS", "STARTDTS", "TB", "TB_OUT", "SR", "NOPTS",
    ];
    private const int N = 0, Ts = 1, Pos = 2, PrevIn = 3, PrevOut = 6, Next3 = 9, Cur = 12, StartPts = 15, StartDts = 16, Tb = 17, TbOut = 18, Sr = 19, NoPts = 20;
    private readonly double[] _v = new double[21];
    private readonly Expr _ts, _duration;
    private readonly Expr? _pts, _dts;
    private readonly Rational _in, _out;
    private readonly bool _prescale, _rescale;
    private readonly Packet _cur = new(), _new = new();
    private (long Pts, long Dts, long Duration) _prevIn = (FFConst.NoPts, FFConst.NoPts, 0), _prevOut = (FFConst.NoPts, FFConst.NoPts, 0);

    public override Rational? OutputTimeBase => _out;

    public SetTsFilter(Dictionary<string, string> options, CodecParameters par, Rational tb)
    {
        Expr? Get(string name, string? def) => options.Remove(name, out var s) || (s = def) is not null ? Expr.Parse(s, s_names) : null;
        (_ts, _pts, _dts, _duration) = (Get("ts", "TS")!, Get("pts", null), Get("dts", null), Get("duration", "DURATION")!);
        (_in, _out) = (tb, tb);
        bool prescale = options.Remove("prescale", out var ps) && ps is not ("0" or "false" or "no" or "n" or "disable" or "disabled" or "off");
        if (options.Remove("time_base", out var t))
        {
            var q = ParseUtils.Ratio(t.Replace('/', ':'), int.MaxValue);
            if (q.Num > 0 && q.Den > 0) (_out, _prescale, _rescale) = (q, prescale, !prescale);
            else if (q.Num != 0 || q.Den == 0) throw SharpFFException.InvalidData($"Invalid value {t} specified for output timebase");
        }
        _v[StartPts] = _v[StartDts] = _v[NoPts] = FFConst.NoPts;
        _v[TbOut] = _out.Den != 0 ? _out.ToDouble() : 0;
        _v[Sr] = par.SampleRate;
        _v[Tb] = _prescale ? _out.ToDouble() : _in.Den != 0 ? _in.ToDouble() : 0;
    }

    private long Scaled(long x) => _prescale ? MathUtil.RescaleQ(x, _in, _out) : x;

    private void Set(int i, (long Pts, long Dts, long Duration) t, bool scale) =>
        (_v[i], _v[i + 1], _v[i + 2]) = scale ? (Scaled(t.Pts), Scaled(t.Dts), Scaled(t.Duration)) : (t.Pts, t.Dts, t.Duration);

    public override bool Filter(Packet pkt)
    {
        if (_cur.Size == 0)
        {
            _cur.MoveFrom(pkt);
            return false;
        }
        _new.MoveFrom(pkt);
        Process(pkt);
        _cur.MoveFrom(_new);
        return true;
    }

    public override bool Flush(Packet pkt)
    {
        if (_cur.Size == 0) return false;
        _new.Unref();
        Process(pkt);
        _cur.Unref();
        return true;
    }

    /// <summary>Makes the output for _cur, with _new as the next packet.</summary>
    private void Process(Packet o)
    {
        var c = _cur;
        if (_v[StartPts] == FFConst.NoPts) _v[StartPts] = Scaled(c.Pts);
        if (_v[StartDts] == FFConst.NoPts) _v[StartDts] = Scaled(c.Dts);
        (_v[Ts], _v[Pos]) = (Scaled(c.Dts), c.Position);
        Set(Cur, (c.Pts, c.Dts, c.Duration), true);
        Set(PrevIn, _prevIn, true);
        Set(PrevOut, _prevOut, false);
        Set(Next3, (_new.Pts, _new.Dts, _new.Duration), true);
        long ts = Round(_ts), duration = Round(_duration), pts = ts, dts = ts;
        if (_pts is not null) { _v[Ts] = Scaled(c.Pts); pts = Round(_pts); }
        if (_dts is not null) { _v[Ts] = Scaled(c.Dts); dts = Round(_dts); }
        _v[N]++;
        _prevIn = (c.Pts, c.Dts, c.Duration);
        o.Ref(c);
        if (_rescale) (pts, dts, duration) = (MathUtil.RescaleQ(pts, _in, _out), MathUtil.RescaleQ(dts, _in, _out), MathUtil.RescaleQ(duration, _in, _out));
        (o.Pts, o.Dts, o.Duration) = _prevOut = (pts, dts, duration);
    }

    /// <summary>llrint: values out of range, and NaN, give NoPts.</summary>
    private long Round(Expr e)
    {
        double r = Math.Round(e.Eval(_v), MidpointRounding.ToEven);
        return r is >= long.MinValue and < 9223372036854775808.0 ? (long)r : long.MinValue;
    }

    public override void Dispose()
    {
        _cur.Dispose();
        _new.Dispose();
    }
}

/// <summary>One packet for each frame of a VP9 superframe.</summary>
internal sealed class Vp9SuperframeSplitFilter : PacketFilter
{
    private readonly int[] _sizes = new int[8];
    private readonly Packet _super = new();
    private int _count, _next, _offset;

    public override bool Filter(Packet pkt)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        _count = _next = _offset = 0;
        if (d.Length == 0 || (d[^1] & 0xe0) != 0xc0) return true;
        int marker = d[^1], length = 1 + (marker >> 3 & 3), n = 1 + (marker & 7), index = 2 + n * length;
        if (d.Length < index || d[^index] != marker) return true;
        long total = 0;
        for (int i = 0; i < n; i++)
        {
            int size = 0;
            for (int j = 0; j < length; j++) size |= d[d.Length + 1 - index + i * length + j] << (8 * j);
            total += size;
            if (size <= 0 || total > d.Length - index) throw SharpFFException.InvalidArgument($"Invalid frame size in a superframe: {size}");
            _sizes[i] = size;
        }
        _count = n;
        _super.MoveFrom(pkt);
        return Next(pkt);
    }

    public override bool Next(Packet pkt)
    {
        if (_next >= _count) return false;
        pkt.RefPart(_super, _offset, _sizes[_next]);
        _offset += _sizes[_next];
        if (++_next == _count) _super.Unref();
        var br = new BitReader(pkt.Data);
        br.Skip(2);
        if (br.Read(2) == 3) br.Skip(1);
        if (br.ReadBit()) return true;
        br.Skip(1);
        if (!br.ReadBit()) pkt.Pts = FFConst.NoPts;
        return true;
    }

    public override void Dispose() => _super.Dispose();
}
