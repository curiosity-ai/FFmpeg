// Port of libavcodec/dolby_e.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.DolbyE;

/// <summary>
/// Dolby E: up to 8 channels for contribution lines, with the length of a video frame. Each half of a frame is an MDCT of 1024
/// coefficients or some shorter ones, with exponents and a bit allocation like those of AC-3.
/// </summary>
internal sealed class DolbyEDecoder : Decoder
{
    private const int Half = DolbyEReader.FrameSamples / 2, Overlap = 256;

    private readonly DolbyEReader _reader = new();
    private readonly bool _codedOrder;
    private bool _warned;

    /// <summary>[half][channel]</summary>
    private readonly DolbyEChannel[][] _channels = [NewChannels(), NewChannels()];
    private readonly float[][] _history = [.. Enumerable.Range(0, 8).Select(static _ => new float[Overlap])];
    private readonly Mdct[] _transforms = [new(128, true, 2f), new(256, true, 2f), new(1024, true, 2f)];
    private readonly float[] _wave = new float[2048], _sum = new float[Half + Overlap], _samples = new float[DolbyEReader.FrameSamples];
    private PtsCorrection _timestamps = new();

    private static DolbyEChannel[] NewChannels() => [.. Enumerable.Range(0, 8).Select(static _ => new DolbyEChannel())];

    public DolbyEDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _codedOrder = options.TryGetValue("channel_order", out var order) && order switch { "coded" => true, "default" => false, _ => options.GetInt("channel_order", 0) != 0 };
        _warned = _codedOrder;
        Par.SampleFormat = SampleFormat.FltP;
    }

    protected override void ResetState()
    {
        foreach (var h in _history) Array.Clear(h);
        _timestamps = new();
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        ReadOnlySpan<byte> data = pkt.Data;
        var r = _reader;
        if (r.ReadHeader(data) is { } error) throw SharpFFException.InvalidData(error);
        if (r.Programs > 1 && !_warned)
        {
            Log.Warn($"Stream has {r.Programs} programs (configuration {r.Configuration}), channels will be output in native order.");
            _warned = true;
        }
        Par.ChannelLayout = r.Layout;
        Par.SampleRate = r.SampleRate;
        Par.SampleFormat = SampleFormat.FltP;

        int half = r.Channels / 2, key = r.HasKey ? 1 : 0;
        ReadChannels(data, 0, half, 0);
        ReadChannels(data, half, r.Channels, 0);
        if (r.ExtensionSize != 0) Need(r.Skip(key + r.ExtensionSize + 1));
        ReadChannels(data, 0, half, 1);
        ReadChannels(data, half, r.Channels, 1);
        if (r.MeterSize != 0) Need(r.Skip(key + r.MeterSize + 1));

        var f = NewFrame();
        f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, DolbyEReader.FrameSamples, Par.SampleRate);
        var order = OutputOrder;
        for (int ch = 0; ch < r.Channels; ch++)
        {
            Transform(_channels[0][ch], _history[ch], _samples.AsSpan(0, Half));
            Transform(_channels[1][ch], _history[ch], _samples.AsSpan(Half));
            ApplyGain(_samples, r.StartGain[ch], r.EndGain[ch]);
            var dst = f.AudioData(order[ch]);
            for (int i = 0; i < DolbyEReader.FrameSamples; i += 8) Vector256.Create(_samples.AsSpan(i, 8)).AsByte().CopyTo(dst.Slice(4 * i, 32));
        }
        SetTiming(f, pkt);
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
        f.IsKey = true;
        Output(f);
    }

    private ReadOnlySpan<byte> OutputOrder => _reader.Channels switch
    {
        4 => [0, 2, 1, 3],
        6 => [0, 2, 4, 1, 3, 5],
        _ => _reader.Programs == 1 && !_codedOrder ? [0, 2, 6, 4, 1, 3, 7, 5] : [0, 2, 4, 6, 1, 3, 5, 7],
    };

    private static void Need(bool ok)
    {
        if (!ok) throw SharpFFException.InvalidData("packet too short");
    }

    /// <summary>parse_audio: half of the channels in half of the frame, a part with a key of its own.</summary>
    private void ReadChannels(ReadOnlySpan<byte> data, int start, int end, int half)
    {
        var r = _reader;
        int key = r.ReadKey(data);
        Need(key >= 0);
        for (int ch = start; ch < end; ch++)
        {
            var channel = _channels[half][ch];
            channel.Blocks = [];
            if (r.Size[ch] == 0) continue;
            Need(r.Unscramble(data, r.Size[ch], key));
            string? error = r.Revision[ch] > 1 ? $"unknown encoder revision {r.Revision[ch]}"
                : channel.Read(r, half, ch == DolbyETables.LfeChannel[r.Configuration]);
            if (error is not null)
            {
                Log.Error(error);
                if (Explode) throw SharpFFException.InvalidData(error);
                channel.Blocks = [];
            }
            Need(r.Skip(r.Size[ch]));
        }
        Need(r.Skip(1));
    }

    // ---------------------------------------------------------------- synthesis

    /// <summary>transform: the sum of the windowed blocks; the end overlaps with the next half frame.</summary>
    private void Transform(DolbyEChannel c, float[] history, Span<float> y)
    {
        var sum = _sum.AsSpan();
        sum.Clear();
        foreach (var b in c.Blocks)
        {
            Inverse(b, c.Mantissas.AsSpan(b.FirstMantissa, 128 << (b.Size == 2 ? 3 : b.Size)));
            var d = sum.Slice(b.At, b.Length);
            ReadOnlySpan<float> x = _wave.AsSpan(b.Skip, b.Length), w = DolbyETables.Windows.AsSpan(b.Window, b.Length);
            for (; d.Length >= 8 && x.Length >= 8 && w.Length >= 8; d = d[8..], x = x[8..], w = w[8..])
                (Vector256.Create(x) * Vector256.Create(w) + Vector256.Create((ReadOnlySpan<float>)d)).CopyTo(d);
        }
        for (int i = 0; i < Overlap; i += 8) (Vector256.Create(history.AsSpan(i, 8)) + Vector256.Create(_sum.AsSpan(i, 8))).CopyTo(y[i..]);
        sum[Overlap..Half].CopyTo(y[Overlap..]);
        sum[Half..].CopyTo(history);
    }

    /// <summary>imdct_calc: the full output of an inverse MDCT, of which half is redundant.</summary>
    private void Inverse(DolbyEBlock b, ReadOnlySpan<float> x)
    {
        int half = x.Length;
        var y = _wave.AsSpan(0, 2 * half);
        switch (b.Phase)
        {
            case 0:
                _transforms[b.Size].Transform(x, y[..half]);
                Mirror(y[..half], y[half..], default);
                break;
            case 1:
                int quarter = half / 2;
                _transforms[b.Size].Transform(x, y.Slice(quarter, half));
                Mirror(y.Slice(quarter, quarter), y[..quarter], Vector256.Create(-0f));
                Mirror(y.Slice(half, quarter), y[(half + quarter)..], default);
                break;
            default:
                _transforms[b.Size].Transform(x, y[half..]);
                Mirror(y[half..], y[..half], Vector256.Create(-0f));
                break;
        }
    }

    /// <summary>Copies backwards, with the sign changed as given.</summary>
    private static void Mirror(ReadOnlySpan<float> s, Span<float> d, Vector256<float> sign)
    {
        for (; d.Length >= 8 && s.Length >= 8; d = d[8..], s = s[..^8])
            (Vector256.Shuffle(Vector256.Create(s[^8..]), Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0)) ^ sign).CopyTo(d);
    }

    /// <summary>apply_gain: a linear fade; 960 is a gain of 1.</summary>
    private static void ApplyGain(Span<float> x, int start, int end)
    {
        if (start == 960 && end == 960) return;
        var gains = DolbyETables.Gain;
        if (start == end)
        {
            for (; x.Length >= 8; x = x[8..]) (Vector256.Create((ReadOnlySpan<float>)x) * gains[end]).CopyTo(x);
            return;
        }
        float a = gains[start] * (1f / (DolbyEReader.FrameSamples - 1)), b = gains[end] * (1f / (DolbyEReader.FrameSamples - 1));
        for (int i = 0; i < x.Length; i++) x[i] *= a * (x.Length - i - 1) + b * i;
    }
}
