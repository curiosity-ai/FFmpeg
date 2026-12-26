// Port of libavfilter/af_headphone.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>Mixes loudspeaker channels to headphones, with the impulse responses of the other inputs.</summary>
public sealed class HeadphoneFilter : ActivateAudioFilter
{
    private const int MaxResponse = 65536;

    private int _size, _responses, _lfe, _length, _padded, _ringLength, _fftSize, _next;
    private bool _time, _multi, _ready;
    private readonly List<int> _mapping = [];
    private ChannelLayout _mapLayout;
    private readonly int[] _index = new int[64];
    private float _lfeGain;
    private float[][] _ir = [], _ring = [], _acc = [];
    private float[] _temp = [], _in = [], _out = [];
    private int _write;
    private ExactFft<float>? _fft, _ifft;
    private readonly Samples<float> _s = new(), _d = new();

    protected internal override void Init()
    {
        (_size, _time, _multi) = (Options.I("size"), Options.I("type") == 0, Options.I("hrir") == 1);
        string map = Options.Str("map");
        if (map.Length == 0) throw SharpFFException.InvalidArgument("Valid mapping must be set.");
        ulong used = 0;
        foreach (string name in map.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            int ch = ChannelLayout.ChannelFromName(name);
            if (ch is < 0 or >= 64) Log.Warn($"[{Instance} @ 0x0] Failed to parse '{name}' as channel name.");
            else if ((used & 1ul << ch) != 0) Log.Warn($"[{Instance} @ 0x0] Ignoring duplicate channel '{name}'.");
            else
            {
                used |= 1ul << ch;
                _mapping.Add(ch);
            }
        }
        _mapLayout = ChannelLayout.FromMask(used);
        _responses = _multi ? 1 : _mapping.Count;
        InputTypes = new MediaType[_responses + 1];
        Array.Fill(InputTypes, MediaType.Audio);
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Flt);
        var stereo = ValueSet<ChannelLayout>.Of(ChannelLayout.Stereo);
        In.In.Layouts = ValueSet<ChannelLayout>.All;
        Out.Out.Layouts = stereo;
        for (int i = 1; i < Inputs.Length; i++) Inputs[i]!.In.Layouts = _multi ? ValueSet<ChannelLayout>.All : stereo;
    }

    protected internal override void ConfigureInput(Link link)
    {
        if (link != In) return;
        if (_mapping.Count < link.Layout.Channels) throw SharpFFException.InvalidArgument($"Number of HRIRs must be >= {link.Layout.Channels}.");
        _lfe = link.Layout.IndexOf(3);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (_multi && Inputs[1]!.Layout.Channels < In.Layout.Channels * 2)
            throw SharpFFException.InvalidArgument($"Number of channels in HRIR stream must be >= {In.Layout.Channels * 2}.");
        _lfeGain = MathF.Exp((float)((Options.F("gain") - 3 * In.Layout.Channels + Options.F("lfe")) / 20 * 2.30258509299404568402));
    }

    private static int BitLength(int v) => 32 - BitOperations.LeadingZeroCount((uint)v);

    private void LoadResponses()
    {
        int channels = In.Layout.Channels, count = _multi ? Inputs[1]!.Layout.Channels : _responses * 2;
        float gain = MathF.Exp((float)((Options.F("gain") - 3 * channels) / 20 * 2.30258509299404568402));
        for (int i = 0; i < _responses; i++) _length = Math.Max(_length, QueuedSamples(i + 1));
        _padded = 1 << BitLength(_length);
        if (_time) _padded = MathUtil.Align(_padded, 32);
        _ringLength = 1 << BitLength(_padded);
        _fftSize = 1 << BitLength(_length + _size);
        int step = _time ? _padded : 2 * _fftSize;
        _ir = [new float[step * count], new float[step * count]];
        _ring = [new float[_time ? _ringLength * channels : _ringLength], new float[_time ? 0 : _ringLength]];
        if (_time) _temp = new float[_padded];
        else
        {
            (_fft, _ifft, _in, _out) = (new(_fftSize), new(_fftSize, true), new float[2 * _fftSize], new float[2 * _fftSize]);
            _acc = [new float[2 * _fftSize], new float[2 * _fftSize]];
        }
        for (int i = 0; i < _responses; i++)
        {
            int len = QueuedSamples(i + 1);
            var f = TakeSamples(i + 1, len)!;
            _s.Load(f);
            Graph.Recycle(f);
            float[] s = _s[0];
            int n = _multi ? count : 2, pairs = _multi ? Math.Min(n / 2, _mapping.Count) : 1;
            for (int k = 0; k < pairs; k++)
            {
                int index = _multi ? In.Layout.IndexOf(_mapping[k]) : _mapLayout.IndexOf(_mapping[i]);
                if (index < 0) continue;
                _index[_multi ? k : i] = index;
                for (int ear = 0; ear < 2; ear++)
                {
                    int first = 2 * k + ear;
                    if (_time)
                    {
                        var d = _ir[ear].AsSpan(index * step + _length - len, len);
                        for (int j = 0; j < len; j++) d[j] = s[(len - 1 - j) * n + first] * gain;
                        continue;
                    }
                    Array.Clear(_in);
                    for (int j = 0; j < len; j++) _in[2 * j] = s[j * n + first] * gain;
                    _fft!.Transform(_in, _ir[ear].AsSpan(index * step, step));
                }
            }
        }
        _ready = true;
    }

    protected override bool Activate()
    {
        for (; _next < _responses; _next++)
        {
            int queued = QueuedSamples(_next + 1);
            if (queued > MaxResponse) throw SharpFFException.InvalidArgument($"Too big length of IRs: {queued} > {MaxResponse}.");
            if (!Inputs[_next + 1]!.Eof)
            {
                Want(_next + 1);
                return false;
            }
            if (queued == 0) throw SharpFFException.InvalidData($"No samples provided for HRIR stream {_next}.");
        }
        if (!_ready) LoadResponses();
        if (TakeSamples(0, _size) is { } f)
        {
            Process(f);
            return true;
        }
        ForwardStatus();
        return false;
    }

    private void Process(Frame f)
    {
        var o = NewAudio(Out, f.SampleCount);
        o.Pts = f.Pts;
        _s.Load(f);
        _d.Alloc(1, 2 * f.SampleCount);
        if (_time) Convolve(f.SampleCount);
        else FastConvolve(f.SampleCount);
        int clipped = 0;
        foreach (float v in _d.Span(0)) if (Math.Abs(v) > 1) clipped++;
        if (clipped > 0) Log.Warn($"[{Instance} @ 0x0] {clipped} of {o.SampleCount * 2} samples clipped. Please reduce gain.");
        _d.Save(o);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Convolve(int count)
    {
        int channels = In.Layout.Channels, mask = _ringLength - 1, wr = _write, n = MathUtil.Align(_length, 32);
        ReadOnlySpan<float> src = _s.Span(0);
        var dst = _d.Span(0);
        var ring = _ring[0];
        for (int i = 0; i < count; i++)
        {
            float left = 0, right = 0;
            for (int c = 0; c < channels; c++)
            {
                float x = src[i * channels + c];
                var buffer = ring.AsSpan(c * _ringLength, _ringLength);
                buffer[wr] = x;
                if (c == _lfe)
                {
                    left += x * _lfeGain;
                    right += x * _lfeGain;
                    continue;
                }
                int read = wr - (_length - 1) & mask, first = Math.Min(_length, _ringLength - read);
                buffer.Slice(read, first).CopyTo(_temp);
                buffer[..(_length - first)].CopyTo(_temp.AsSpan(first));
                var t = _temp.AsSpan(0, n);
                left += Dsp<float>.Dot(_ir[0].AsSpan(c * _padded, n), t);
                right += Dsp<float>.Dot(_ir[1].AsSpan(c * _padded, n), t);
            }
            (dst[2 * i], dst[2 * i + 1]) = (left, right);
            wr = wr + 1 & mask;
        }
        _write = wr;
    }

    /// <summary>acc += a * b for complex numbers.</summary>
    private static void Multiply(Span<float> acc, ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        a = a[..acc.Length];
        b = b[..acc.Length];
        var sign = Vector256.Create(-1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f);
        int i = 0;
        for (; i <= acc.Length - 8; i += 8)
        {
            Vector256<float> x = Vector256.Create(a.Slice(i, 8)), y = Vector256.Create(b.Slice(i, 8));
            var re = Vector256.Shuffle(x, Vector256.Create(0, 0, 2, 2, 4, 4, 6, 6)) * y;
            var im = Vector256.Shuffle(x, Vector256.Create(1, 1, 3, 3, 5, 5, 7, 7)) * Vector256.Shuffle(y, Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6));
            (Vector256.Create<float>(acc.Slice(i, 8)) + (re + im * sign)).CopyTo(acc.Slice(i, 8));
        }
        for (; i + 1 < acc.Length; i += 2)
        {
            acc[i] += a[i] * b[i] - a[i + 1] * b[i + 1];
            acc[i + 1] += a[i] * b[i + 1] + a[i + 1] * b[i];
        }
    }

    private void FastConvolve(int count)
    {
        int channels = In.Layout.Channels, mask = _ringLength - 1, step = 2 * _fftSize, read = Math.Min(_length, count);
        float scale = 1f / _fftSize;
        ReadOnlySpan<float> src = _s.Span(0);
        var dst = _d.Span(0);
        dst.Clear();
        for (int ear = 0; ear < 2; ear++)
        {
            Array.Clear(_acc[ear]);
            for (int j = 0; j < read; j++)
            {
                ref float r = ref _ring[ear][_write + j & mask];
                dst[2 * j + ear] = r;
                r = 0;
            }
        }
        _write = _write + read & mask;
        for (int c = 0; c < channels; c++)
        {
            if (c == _lfe)
            {
                for (int j = 0; j < count; j++)
                {
                    float x = src[j * channels + c] * _lfeGain;
                    dst[2 * j] += x;
                    dst[2 * j + 1] += x;
                }
                continue;
            }
            Array.Clear(_in);
            for (int j = 0; j < count; j++) _in[2 * j] = src[j * channels + c];
            _fft!.Transform(_in, _out);
            for (int ear = 0; ear < 2; ear++) Multiply(_acc[ear], _out, _ir[ear].AsSpan(_index[c] * step, step));
        }
        for (int ear = 0; ear < 2; ear++)
        {
            _ifft!.Transform(_acc[ear], _out);
            for (int j = 0; j < count; j++) dst[2 * j + ear] += _out[2 * j] * scale;
            var ring = _ring[ear];
            for (int j = 0; j < _length - 1; j++) ring[_write + j & mask] += _out[2 * (count + j)] * scale;
        }
    }
}
