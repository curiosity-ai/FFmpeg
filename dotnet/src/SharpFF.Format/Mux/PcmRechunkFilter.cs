// Port of libavcodec/bsf/pcm_rechunk.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>Packets with a fixed number of samples, or a fixed number of packets per second.</summary>
internal sealed class PcmRechunkFilter : PacketFilter
{
    private readonly Packet _in = new(), _out = new();
    private readonly CodecParameters _par;
    private readonly int _sampleSize, _samples;
    private readonly Rational _rate, _inTb;
    private readonly bool _pad;
    private long _n;
    private int _filled;

    public PcmRechunkFilter(CodecParameters par, Rational timeBase, int samples = 1024, Rational rate = default, bool pad = true)
    {
        int bits = AudioUtil.BitsPerSample(par.CodecId);
        if (par.ChannelLayout.Channels <= 0 || par.SampleRate <= 0 || bits == 0) throw SharpFFException.InvalidArgument("pcm_rechunk: invalid audio parameters");
        (_par, _inTb, _samples, _rate, _pad) = (par, timeBase, samples, rate, pad);
        _sampleSize = par.ChannelLayout.Channels * bits / 8;
        long min = rate.Num != 0 ? MathUtil.RescaleQRnd(1, new(par.SampleRate, 1), rate, Rounding.Down) : samples;
        if (min <= 0 || min > int.MaxValue / _sampleSize - 1) throw SharpFFException.InvalidArgument("pcm_rechunk: invalid packet size");
    }

    public override Rational? OutputTimeBase => new(1, _par.SampleRate);

    private int NextSamples()
    {
        if (_rate.Num == 0) return _samples;
        Rational sr = new(_par.SampleRate, 1);
        return (int)(MathUtil.RescaleQ(_n + 1, sr, _rate) - MathUtil.RescaleQ(_n, sr, _rate));
    }

    public override bool Filter(Packet pkt)
    {
        _in.MoveFrom(pkt);
        _in.RescaleTs(_inTb, new(1, _par.SampleRate));
        return Next(pkt);
    }

    public override bool Next(Packet pkt)
    {
        int samples = NextSamples(), size = samples * _sampleSize;
        if (_in.Size == 0) return false;
        if (_filled == 0 && _in.Size >= size)
        {
            pkt.CopyProps(_in);
            _in.Data[..size].CopyTo(pkt.Alloc(size));
            Drain(size);
            return Send(pkt, samples);
        }
        int n = Math.Min(_in.Size, size - _filled);
        if (_filled == 0)
        {
            _out.Alloc(size);
            _out.CopyProps(_in);
        }
        _in.Data[..n].CopyTo(_out.Data[_filled..]);
        _filled += n;
        Drain(n);
        if (_filled < size) return false;
        pkt.MoveFrom(_out);
        _filled = 0;
        return Send(pkt, samples);
    }

    private void Drain(int bytes)
    {
        if (bytes == _in.Size)
        {
            _in.Unref();
            return;
        }
        _in.TrimStart(bytes);
        if (_in.Dts != FFConst.NoPts) _in.Dts += bytes / _sampleSize;
        if (_in.Pts != FFConst.NoPts) _in.Pts += bytes / _sampleSize;
    }

    private bool Send(Packet pkt, int samples)
    {
        pkt.Duration = samples;
        _n++;
        return true;
    }

    public override bool Flush(Packet pkt)
    {
        if (_filled == 0) return false;
        int samples = NextSamples();
        if (_pad) _out.Data[_filled..].Fill(_par.CodecId switch { CodecId.Pcm_u8 => 0x80, CodecId.Pcm_alaw => 0xD5, CodecId.Pcm_mulaw or CodecId.Pcm_vidc => 0xFF, _ => 0 });
        else
        {
            samples = _filled / _sampleSize;
            _out.Shrink(_filled);
        }
        _filled = 0;
        pkt.MoveFrom(_out);
        return Send(pkt, samples);
    }
}
