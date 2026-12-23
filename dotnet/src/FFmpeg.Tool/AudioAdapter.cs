// Port of the audio parts of fftools/ffmpeg_filter.c and the format selection of libavfilter/avfiltergraph.c (LGPL-2.1-or-later).
using System.Numerics;
using FFmpeg.Codec;
using FFmpeg.SwResample;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>Audio half of <see cref="FrameConverter"/>: chooses the encoder input format like the C filter graph and converts to it with aresample.</summary>
internal sealed class AudioAdapter(SampleFormat format, int rate, ChannelLayout layout, ResamplerOptions options, bool force) : IDisposable
{
    private readonly Stack<Frame> _free = new();
    private ResampleFilter? _filter;
    private (SampleFormat, int, ChannelLayout) _from;
    private DownmixInfo? _downmix;

    /// <summary>True when frames in this format need no filter (the C filter graph is "meta").</summary>
    public bool IsPassThrough(Frame f) => !force && f.SampleFormat == format && f.SampleRate == rate && f.ChannelLayout == layout;

    public static AudioAdapter Create(ToolOptions o, EncoderInfo enc, Frame f, CodecParameters par)
    {
        var options = new ResamplerOptions();
        foreach (var (k, v) in o.OutputOptions) if (k != "flags") options = options.With(k, v) ?? options;
        int filterRate = 0;
        bool force = false;
        var filterFormat = SampleFormat.None;
        if (o.AudioFilter is { } af)
        {
            if (!af.StartsWith("aresample") || af.Contains(',')) throw FFmpegException.NotSupported($"audio filter '{af}'");
            force = true;
            foreach (var arg in af.Length > 9 ? af[10..].Split(':') : [])
            {
                int eq = arg.IndexOf('=');
                if (eq < 0) filterRate = int.Parse(arg);
                else if (arg[..eq] is "osr" or "out_sample_rate" or "sample_rate") filterRate = int.Parse(arg[(eq + 1)..]);
                else if (arg[..eq] is "osf" or "out_sample_fmt") filterFormat = SampleFormats.FromName(arg[(eq + 1)..]);
                else options = options.With(arg[..eq], arg[(eq + 1)..]) ?? throw FFmpegException.InvalidArgument($"unknown aresample option '{arg[..eq]}'");
            }
        }

        var format = o.SampleFormat != SampleFormat.None ? o.SampleFormat : filterFormat != SampleFormat.None ? filterFormat : PickFormat(f.SampleFormat, enc.SampleFormats);
        if (enc.SampleFormats is { Length: > 0 } sf && !sf.Contains(format)) throw FFmpegException.InvalidArgument($"Specified sample format {format.Name} is not supported by the {enc.Name} encoder");
        int rate = o.SampleRate > 0 ? o.SampleRate : filterRate > 0 ? filterRate : enc.SampleRates is { Length: > 0 } sr && !sr.Contains(f.SampleRate) ? sr.MinBy(r => Math.Abs(r - f.SampleRate)) : f.SampleRate;
        if (enc.SampleRates is { Length: > 0 } rates && !rates.Contains(rate)) throw FFmpegException.InvalidArgument($"Specified sample rate {rate} is not supported by the {enc.Name} encoder");
        ChannelLayout layout = f.ChannelLayout;
        if (o.ChannelLayout is { } s) layout = ChannelLayout.TryParse(s, out var l) ? l : throw FFmpegException.InvalidArgument($"invalid channel layout '{s}'");
        else if (o.Channels > 0) layout = ChannelLayout.Unspecified(o.Channels);
        else if (enc.ChannelLayouts is { Length: > 0 } cl) layout = PickLayout(layout.Order == ChannelOrder.Unspecified ? ChannelLayout.Default(layout.Channels) : layout, cl);
        if (o.ChannelLayout is null && o.Channels > 0) // set_channel_layout; a layout the decoder left unspecified stays so
        {
            int n = layout.Channels, i = enc.ChannelLayouts is { } a ? Array.FindIndex(a, x => x.Channels == n) : -1;
            layout = i >= 0 ? enc.ChannelLayouts![i] : ChannelLayout.Default(n);
        }
        (par.SampleFormat, par.SampleRate, par.ChannelLayout) = (format, rate, layout);
        return new(format, rate, layout, options, force);
    }

    /// <summary>swap_sample_fmts_on_filter.</summary>
    public static SampleFormat PickFormat(SampleFormat input, SampleFormat[]? allowed)
    {
        if (allowed is null or [] || allowed.Contains(input)) return input;
        if (allowed.Length == 1) return allowed[0];
        int bps = input.BytesPerSample, best = int.MinValue;
        var result = allowed[0];
        foreach (var f in allowed)
        {
            int obps = f.BytesPerSample;
            if (f.ToPacked() == input || f.ToPlanar() == input || bps == 4 && obps == 8) return f;
            int score = -Math.Abs(obps - bps) + (obps >= bps ? int.MaxValue / 2 : 0);
            if (score > best) (best, result) = (score, f);
        }
        return result;
    }

    private const ulong Front = 0x3, Center = 0xC0, Wide = 0x180000000, FC = 0x4, Side = 0x600, Direct = 0x600000000, Back = 0x30, BC = 0x100, Lfe = 0x8;
    private static readonly (ulong, ulong)[] s_subst =
    [
        (Front, Center), (Front, Wide), (Front, FC), (Center, Front), (Center, Wide), (Center, FC), (Wide, Front), (Wide, Center), (Wide, FC), (FC, Front), (FC, Center), (FC, Wide),
        (Side, Direct), (Side, Back), (Side, BC), (Back, Direct), (Back, Side), (Back, BC), (BC, Back), (BC, Direct), (BC, Side),
    ];

    /// <summary>swap_channel_layouts_on_filter for known layouts.</summary>
    private static ChannelLayout PickLayout(ChannelLayout input, ChannelLayout[] allowed)
    {
        if (allowed.Contains(input)) return input;
        int bestScore = int.MinValue, bestDiff = int.MaxValue;
        var best = allowed[0];
        foreach (var l in allowed)
        {
            ulong i = input.Mask, o = l.Mask;
            int score = 100000, diff = l.Channels - input.Channels;
            foreach (var (a, b) in s_subst)
                if ((i & a) != 0 && (o & a) == 0 && (o & b) != 0 && (i & b) == 0)
                {
                    i &= ~a;
                    o &= ~b;
                    score += 10 * BitOperations.PopCount(b) - 2;
                }
            if ((i & o & Lfe) != 0) score += 10;
            i &= ~Lfe;
            o &= ~Lfe;
            score += 10 * BitOperations.PopCount(i & o) - 5 * BitOperations.PopCount(o & ~i);
            if (score > bestScore || diff < bestDiff && score == bestScore) (best, bestScore, bestDiff) = (l, score, diff);
        }
        return best;
    }

    /// <summary>Takes over the frame (Pts in 1/SampleRate) and queues converted ones (Pts in 1/output rate).</summary>
    public void Send(Frame f, Queue<Frame> output)
    {
        if (f.ChannelLayout.Order == ChannelOrder.Unspecified && ChannelLayout.Default(f.ChannelLayout.Channels) is { Order: ChannelOrder.Native } known) f.ChannelLayout = known;
        if (_filter is null && IsPassThrough(f))
        {
            var r = NewFrame();
            r.MoveFrom(f);
            output.Enqueue(r);
            return;
        }
        var from = (f.SampleFormat, f.SampleRate, f.ChannelLayout);
        var downmix = DownmixInfo.From(f.SideData);
        if (_filter is null || _from != from || _downmix != downmix)
        {
            SendEof(output); // parameters changed: the C tool drains the old graph and configures a new one
            _filter = IsPassThrough(f) ? null : new(new(f.ChannelLayout, f.SampleFormat, f.SampleRate, layout, format, rate, WithDownmix(downmix)), _free);
            (_from, _downmix) = (from, downmix);
            if (_filter is null) { Send(f, output); return; }
        }
        _filter.Send(f, new(1, f.SampleRate), output);
        f.Unref();
    }

    /// <summary>The mix levels of the source, as config_output of af_aresample.c applies them.</summary>
    private ResamplerOptions WithDownmix(DownmixInfo? info)
    {
        if (info is not { } d) return options;
        bool stereo = layout == ChannelLayout.Stereo, ltrt = stereo && d.Preferred is (DownmixType.LtRt or DownmixType.ProLogic2);
        return options with
        {
            CenterMixLevel = (float)(ltrt ? d.CenterLtRt : d.Center), SurroundMixLevel = (float)(ltrt ? d.SurroundLtRt : d.Surround), LfeMixLevel = (float)d.Lfe,
            MatrixEncoding = !ltrt ? MatrixEncoding.None : d.Preferred == DownmixType.LtRt ? MatrixEncoding.Dolby : MatrixEncoding.DolbyProLogic2,
        };
    }

    public void SendEof(Queue<Frame> output) => _filter?.SendEof(output);
    public Frame NewFrame() => _free.TryPop(out var f) ? f : new Frame();
    public void Recycle(Frame f)
    {
        f.Unref();
        if (_free.Count < 16) _free.Push(f);
    }
    public void Dispose() => _filter?.Dispose();
}
