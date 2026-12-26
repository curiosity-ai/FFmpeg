// Port of libavcodec/ttaenc.c and ttaencdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class TtaEncoder : Encoder
{
    private readonly int _channels, _bps;
    private readonly TtaDecoder.Channel[] _ch;
    private int[] _samples = [];
    private byte[] _out = [];

    public TtaEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        Par.CodecId = CodecId.Tta;
        Par.BitsPerRawSample = par.SampleFormat switch { SampleFormat.U8 => 8, SampleFormat.S16 => 16, _ => 24 };
        if (par.SampleRate > 0x7FFFFF) throw SharpFFException.InvalidArgument("sample_rate too large");
        _bps = Par.BitsPerRawSample >> 3;
        _channels = par.ChannelLayout.Channels;
        Par.FrameSize = 256 * par.SampleRate / 245;
        _ch = new TtaDecoder.Channel[_channels];
    }

    protected override void Encode(Frame frame)
    {
        int n = frame.SampleCount * _channels;
        if (_samples.Length < n) _samples = new int[n];
        var samples = _samples.AsSpan(0, n);
        Load(frame.AudioData(0), samples);
        _ch.AsSpan().Fill(new() { K0 = 10, K1 = 10, Sum0 = 1 << 14, Sum1 = 1 << 14 });
        int size = Pack(samples);
        var p = NewPacket();
        var d = p.Alloc(size + 4);
        _out.AsSpan(0, size).CopyTo(d);
        BinaryPrimitives.WriteUInt32LittleEndian(d[size..], Crc.Crc32IeeeLe.Update(uint.MaxValue, d[..size]) ^ uint.MaxValue);
        (p.Pts, p.Dts, p.Flags) = (frame.Pts, frame.Pts, PacketFlags.Key);
        p.Duration = frame.Duration != 0 ? frame.Duration : MathUtil.RescaleQ(frame.SampleCount, new(1, Par.SampleRate), TimeBase);
        Output(p);
    }

    private void Load(ReadOnlySpan<byte> s, Span<int> d)
    {
        switch (_bps)
        {
            case 1: for (int i = 0; i < d.Length; i++) d[i] = s[i] - 0x80; break;
            case 2: for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt16LittleEndian(s.Slice(2 * i, 2)); break;
            default: for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt32LittleEndian(s.Slice(4 * i, 4)) >> 8; break;
        }
    }

    /// <summary>Returns the number of bytes in _out.</summary>
    private int Pack(ReadOnlySpan<int> samples)
    {
        int shift = TtaDecoder.FilterShift[_bps - 1], round = 1 << shift - 1, predShift = _bps == 1 ? 4 : 5, pos = 0, pending = 0;
        ulong bits = 0;
        var state = _ch.AsSpan();
        if (_out.Length < 1024) _out = new byte[samples.Length * _bps + 1024];
        Span<byte> o = _out;
        for (; samples.Length >= state.Length; samples = samples[state.Length..])
        {
            int res = 0;
            for (int c = 0; c < state.Length; c++)
            {
                ref var ch = ref state[c];
                int value = samples[c];
                if (state.Length > 1)
                {
                    if (c < state.Length - 1) value = res = samples[c + 1] - value;
                    else value -= res / 2;
                }
                int sample = value, p = ch.Predictor;
                value -= (int)((((ulong)(long)p << predShift) - (ulong)(long)p) >> predShift);
                ch.Predictor = sample;
                int sum = ch.Predict();
                ch.Push(value);
                value -= round + sum >> shift;
                ch.Error = value;

                uint v = value > 0 ? ((uint)value << 1) - 1 : (uint)-value << 1, unary = 0, k = ch.K0;
                TtaDecoder.Channel.Adapt(ref ch.K0, ref ch.Sum0, v);
                if (v >= TtaDecoder.Shift1(k))
                {
                    v -= TtaDecoder.Shift1(k);
                    k = ch.K1;
                    TtaDecoder.Channel.Adapt(ref ch.K1, ref ch.Sum1, v);
                    unary = 1 + (v >> (int)k);
                }
                // unary ones, a zero, k bits; the lowest bits come first
                if (o.Length - pos < 32 + (unary >> 3))
                {
                    Array.Resize(ref _out, _out.Length * 2 + (int)(unary >> 3));
                    o = _out;
                }
                for (; unary >= 24; unary -= 24)
                {
                    bits |= 0xFFFFFFUL << pending;
                    pending += 24;
                    Drain(o, ref pos, ref bits, ref pending);
                }
                bits |= ((1UL << (int)unary) - 1) << pending;
                pending += (int)unary + 1;
                Drain(o, ref pos, ref bits, ref pending);
                bits |= (ulong)(v & (TtaDecoder.Shift1(k) - 1)) << pending;
                pending += (int)k;
                Drain(o, ref pos, ref bits, ref pending);
            }
        }
        if (pending > 0) o[pos++] = (byte)bits;
        return pos;
    }

    /// <summary>Writes the whole bytes; at most 7 bits stay.</summary>
    private static void Drain(Span<byte> o, ref int pos, ref ulong bits, ref int pending)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(o.Slice(pos, 8), bits);
        pos += pending >> 3;
        bits >>= pending & ~7;
        pending &= 7;
    }
}
