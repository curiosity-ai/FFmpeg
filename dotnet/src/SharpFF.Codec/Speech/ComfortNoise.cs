// Port of libavcodec/cngdec.c and cngenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>RFC 3389 comfort noise generator.</summary>
internal sealed class ComfortNoiseDecoder : Decoder
{
    private const int Order = 12, Samples = 640;
    private readonly float[] _refl = new float[Order], _target = new float[Order], _filter = new float[Samples + Order], _excitation = new float[Samples];
    private readonly float[][] _lpc = [new float[Order], new float[Order]];
    private readonly short[] _out = new short[Samples];
    private readonly Lfg _lfg = new(0);
    private int _energy, _targetEnergy;
    private bool _inited;

    public ComfortNoiseDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Par.SampleFormat = SampleFormat.S16;
        Par.ChannelLayout = ChannelLayout.Mono;
        Par.SampleRate = 8000;
        Par.FrameSize = Samples;
    }

    protected override void ResetState() => _inited = false;

    protected override void Decode(Packet packet)
    {
        var data = packet.Data;
        if (data.Length == 0) return;
        _targetEnergy = (int)(1081109975 * Celp.Exp10(-data[0] / 10.0) * 0.75);
        Array.Clear(_target);
        for (int i = 0; i < Math.Min(data.Length - 1, Order); i++) _target[i] = (float)((data[1 + i] - 127) / 128.0);
        if (PendingSkipSamples > 10 * Samples)
        {
            SkipNextSamples(0);
            throw SharpFFException.InvalidData("too many samples to skip");
        }
        if (_inited)
        {
            _energy = _energy / 2 + _targetEnergy / 2;
            for (int i = 0; i < Order; i++) _refl[i] = (float)(0.6 * _refl[i] + 0.4 * _target[i]);
        }
        else
        {
            _energy = _targetEnergy;
            _target.CopyTo(_refl, 0);
            _inited = true;
        }
        float[] cur = _lpc[0], next = _lpc[1];
        for (int m = 0; m < Order; m++)
        {
            next[m] = _refl[m];
            for (int i = 0; i < m; i++) next[i] = cur[i] + _refl[m] * cur[m - i - 1];
            (cur, next) = (next, cur);
        }
        float e = 1f;
        for (int i = 0; i < Order; i++) e = (float)(e * (1.0 - _refl[i] * _refl[i]));
        float scaling = (float)Math.Sqrt(e * _energy / 1081109975);
        for (int i = 0; i < Samples; i++) _excitation[i] = scaling * ((int)(_lfg.Next() & 0xffff) - 0x8000);
        Celp.Synthesis(_filter, Order, cur, _excitation, Samples);
        for (int i = 0; i < Samples; i++)
        {
            float v = _filter[i + Order];
            _out[i] = !float.IsFinite(v) ? (short)0 : (short)Math.Clamp(v, short.MinValue, short.MaxValue);
        }
        _filter.AsSpan(Samples, Order).CopyTo(_filter);
        var f = NewFrame();
        f.AllocAudio(SampleFormat.S16, ChannelLayout.Mono, Samples, Par.SampleRate);
        Bytes.Write(_out, f.AudioData(0));
        SetTiming(f, packet);
        Output(f);
    }
}

internal sealed class ComfortNoiseEncoder : Encoder
{
    private const int Order = 10, Samples = 640;
    private readonly Lpc _lpc = new();
    private readonly int[] _in = new int[Samples];
    private readonly double[] _ref = new double[Order];

    public ComfortNoiseEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options) =>
        (Par.CodecId, Par.FrameSize) = (CodecId.Comfortnoise, Samples);

    protected override void Encode(Frame frame)
    {
        var src = frame.AudioData(0);
        Array.Clear(_in);
        double energy = 0;
        for (int i = 0; i < frame.SampleCount; i++)
        {
            int s = _in[i] = BinaryPrimitives.ReadInt16LittleEndian(src[(2 * i)..]);
            energy += s * s;
        }
        energy /= Samples;
        int q = energy > 0 ? MathUtil.ClipUIntP2((int)-Math.Floor(10 * Math.Log10(energy / 1081109975)), 7) : 127;
        _lpc.CalcRefCoefs(_in, Order, _ref);
        var pkt = NewPacket();
        var o = pkt.Alloc(1 + Order);
        o[0] = (byte)q;
        for (int i = 0; i < Order; i++) o[1 + i] = (byte)(int)(_ref[i] * 127 + 127);
        SpeechCommon.SetPacketProps(pkt, frame, Samples, Par.SampleRate, TimeBase);
        Output(pkt);
    }
}
