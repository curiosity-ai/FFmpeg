// Port of libavfilter/af_anull.c, af_aformat.c, af_aresample.c and af_volume.c (LGPL-2.1-or-later).
using System.Runtime.InteropServices;
using SharpFF.SwResample;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterAudio()
    {
        Add("anull", "", static () => new ANullFilter());
        Add("acopy", "", static () => new ANullFilter());
        Add("aformat", "sample_fmts|f sample_rates|r channel_layouts|cl", static () => new AFormatFilter());
        Add("aresample", "sample_rate=0 osr|out_sample_rate osf|out_sample_fmt ochl|out_chlayout isr|in_sample_rate isf|in_sample_fmt ichl|in_chlayout tsf|internal_sample_fmt " +
            "clev|center_mix_level slev|surround_mix_level lfe_mix_level rmvol|rematrix_volume rematrix_maxval swr_flags|flags uchl|used_chlayout dither_scale dither_method filter_size phase_shift " +
            "linear_interp exact_rational cutoff|resample_cutoff resampler precision cheby min_comp min_hard_comp comp_duration max_soft_comp async first_pts matrix_encoding filter_type kaiser_beta output_sample_bits", static () => new AResampleFilter());
        RegisterAudioMore();
        RegisterEchoTempoBiquads();
    }

    static partial void RegisterAudioMore();
    static partial void RegisterEchoTempoBiquads();
}

public sealed class ANullFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    public ANullFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);
    protected override void OnFrame(int pad, Frame f) => Send(0, f);
}

public sealed class AFormatFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    public AFormatFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void QueryFormats()
    {
        if (Options.Str("sample_fmts") is { Length: > 0 } f)
            SetSampleFormats([.. f.Split('|').Select(static s => ResamplerOptions.Format("sample_fmts", s) is not SampleFormat.None and var x ? x : throw SharpFFException.InvalidArgument($"Error parsing sample format: {s}."))]);
        if (Options.Str("sample_rates") is { Length: > 0 } r) SetCommon(ValueSet<int>.Of([.. r.Split('|').Select(static s => ResamplerOptions.Rate("sample_rates", s, 1))]), static (l, s) => l.SampleRates = s);
        if (Options.Str("channel_layouts") is { Length: > 0 } c)
            SetCommon(ValueSet<ChannelLayout>.Of([.. c.Split('|').Select(static s => ChannelLayout.TryParse(s, out var l) ? l : throw SharpFFException.InvalidArgument($"Error parsing channel layout: {s}."))]), static (l, s) => l.Layouts = s);
    }

    protected override void OnFrame(int pad, Frame f) => Send(0, f);
}

public sealed class AResampleFilter : Filter
{
    private ResamplerOptions _opts = new();
    private int _rate;
    private SampleFormat _format = SampleFormat.None;
    private ChannelLayout? _layout;
    private ResampleFilter? _swr;
    private readonly Queue<Frame> _queue = new();
    private readonly Stack<Frame> _free = new();
    /// <summary>The start of the last frame; as in C it is also the time of the end of the stream.</summary>
    private long _last;

    public AResampleFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        foreach (var (k, v) in Options.Values)
            switch (k)
            {
                case "sample_rate" or "osr":
                    if (ResamplerOptions.Rate(k, v) is > 0 and var r && _rate == 0) _rate = r; // sample_rate comes first and wins
                    break;
                case "osf": _format = ResamplerOptions.Format(k, v); break;
                case "ochl": _layout = ChannelLayout.TryParse(v, out var l) ? l : throw SharpFFException.InvalidArgument($"invalid channel layout '{v}'"); break;
                case "enable": break;
                default: _opts = _opts.With(k, v) ?? throw SharpFFException.NotSupported($"aresample option '{k}'"); break;
            }
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of(FormatLists.AllSampleFormats);
        Out.Out.Formats = _format != SampleFormat.None ? ValueSet<int>.Of((int)_format) : ValueSet<int>.Of(FormatLists.AllSampleFormats);
        In.In.SampleRates = ValueSet<int>.All;
        Out.Out.SampleRates = _rate > 0 ? ValueSet<int>.Of(_rate) : ValueSet<int>.All;
        In.In.Layouts = ValueSet<ChannelLayout>.All;
        Out.Out.Layouts = _layout is { } l ? ValueSet<ChannelLayout>.Of(l) : ValueSet<ChannelLayout>.All;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        o.TimeBase = new(1, o.SampleRate);
        if (In.SideData is { } sides)
        {   // over the options of the user, as in C
            bool stereo = o.Layout == ChannelLayout.Stereo;
            if (stereo && sides.Find(static s => s.Type == DownmixInfo.MatrixSideDataType) is { } data && DownmixInfo.Matrix(data.Data) is { } m && In.Layout.Channels * 2 == m.Length)
                _opts = _opts with { Matrix = m };
            if (DownmixInfo.From(sides) is { } d)
            {
                bool ltrt = stereo && d.Preferred is (DownmixType.LtRt or DownmixType.ProLogic2);
                _opts = _opts with
                {
                    CenterMixLevel = (float)(ltrt ? d.CenterLtRt : d.Center), SurroundMixLevel = (float)(ltrt ? d.SurroundLtRt : d.Surround), LfeMixLevel = (float)d.Lfe,
                    MatrixEncoding = !ltrt ? MatrixEncoding.None : d.Preferred == DownmixType.LtRt ? MatrixEncoding.Dolby : MatrixEncoding.DolbyProLogic2,
                };
            }
            if (o.Layout != In.Layout) o.SideData = null;
        }
        _swr = new(new(In.Layout, In.SampleFormat, In.SampleRate, o.Layout, o.SampleFormat, o.SampleRate, _opts), _free);
    }

    private void Forward()
    {
        while (_queue.TryDequeue(out var f)) Send(0, f);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_free.Count == 0) _free.Push(Graph.NewFrame());
        _swr!.Send(f, In.TimeBase, _queue);
        Graph.Recycle(f);
        if (_queue.TryPeek(out var o) && o.Pts != FFConst.NoPts) _last = o.Pts;
        Forward();
    }

    protected override void OnEof(int pad, long pts)
    {
        _swr!.SendEof(_queue);
        Forward();
        SendEof(0, _last);
    }

    public override void Dispose() => _swr?.Dispose();
}
