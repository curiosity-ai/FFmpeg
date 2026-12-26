// Port of libavcodec/wmaenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Wma;

/// <summary>Windows Media Audio 1 and 2 encoder: one block size, fixed exponents, constant packet size.</summary>
internal sealed class WmaEncoder : Encoder
{
    private const int FixedExp = 20;
    private readonly WmaState _s;
    private readonly AudioFrameQueue _queue;
    private readonly Mdct _mdct;
    private readonly float[] _window, _fft = new float[2 * WmaState.BlockMaxSize];
    private readonly float[][] _out = [new float[2 * WmaState.BlockMaxSize], new float[2 * WmaState.BlockMaxSize]];
    private readonly float[][] _coefs = [new float[WmaState.BlockMaxSize], new float[WmaState.BlockMaxSize]];
    private readonly int[] _levels = new int[WmaState.BlockMaxSize * 2];
    private readonly byte[] _scratch = new byte[2 * WmaState.MaxSuperframe];
    private readonly (long Pts, long Duration, byte[]? Trim)[] _props = new (long, long, byte[]?)[3];
    private readonly bool _ms;
    private int _outputDelay;
    private bool _failed;

    public WmaEncoder(CodecParameters par, Rational timeBase, CodecOptions options, bool v1) : base(par, timeBase, options)
    {
        Par.CodecId = v1 ? CodecId.Wmav1 : CodecId.Wmav2;
        Par.BitRate = Pcm.AudioUtil.BitRateOption(options);
        if (Par.ChannelLayout.Channels > 2) throw SharpFFException.InvalidArgument($"too many channels: got {Par.ChannelLayout.Channels}, need 2 or fewer");
        if (Par.SampleRate > 48000) throw SharpFFException.InvalidArgument($"sample rate is too high: {Par.SampleRate} > 48kHz");
        if (Par.BitRate < 24000) throw SharpFFException.InvalidArgument($"bitrate too low: got {Par.BitRate}, need 24000 or higher");
        const int Flags2 = 1;
        var extra = new byte[v1 ? 4 : 10];
        extra[v1 ? 2 : 4] = Flags2;
        Par.ExtraData = extra;
        _s = new WmaState(Par, v1, Flags2, true, false);
        _ms = _s.Channels == 2;
        _mdct = new Mdct(_s.FrameLen, false, 1f);
        _window = WmaCommon.SineWindow(_s.FrameLenBits);
        Par.BlockAlign = (int)Math.Min(Par.BitRate * _s.FrameLen / (Par.SampleRate * 8L), WmaState.MaxSuperframe);
        Par.FrameSize = _s.FrameLen;
        Par.InitialPadding = _outputDelay = 2 * _s.FrameLen;
        _queue = new AudioFrameQueue(Par.SampleRate, TimeBase, 2 * _s.FrameLen);
    }

    private long ToTimeBase(long samples) => MathUtil.RescaleQ(samples, new(1, Par.SampleRate), TimeBase);

    private void SetProps(Packet pkt, Frame? f, int priming)
    {
        if (f is not null)
            _props[2] = (f.Pts, f.Duration, f.SideData?.Find(static s => s.Type == (int)PacketSideDataType.SkipSamples && s.Data.Length >= 10)?.Data);
        if (priming > 0)
        {
            long pts = _props[priming / _s.FrameLen].Pts, delay = ToTimeBase(priming);
            pkt.Pts = pts == FFConst.NoPts ? pts : MathUtil.SatSub(pts, delay);
            pkt.Duration = delay - ToTimeBase(priming - _s.FrameLen);
        }
        else
        {
            var (pts, duration, trim) = _props[0];
            if (trim is not null)
            {
                uint start = BinaryPrimitives.ReadUInt32LittleEndian(trim), discard = BinaryPrimitives.ReadUInt32LittleEndian(trim.AsSpan(4));
                if ((start | discard) != 0)
                {
                    var sd = trim.AsSpan(0, 10).ToArray();
                    uint padding = pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } old ? BinaryPrimitives.ReadUInt32LittleEndian(old.AsSpan(4)) : 0;
                    BinaryPrimitives.WriteUInt32LittleEndian(sd.AsSpan(4), (uint)Math.Min((ulong)padding + discard, uint.MaxValue));
                    if (discard == 0) sd[9] = 0;
                    pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
                }
            }
            pkt.Pts = pts;
            if (duration > 0) pkt.Duration = duration;
        }
        (_props[0], _props[1], _props[2]) = (_props[1], _props[2], default);
    }

    private void WindowAndMdct(Frame? f)
    {
        int len = _s.FrameLen, count = f?.SampleCount ?? 0;
        float n = (float)(2.0 * 32768.0 / len);
        for (int ch = 0; ch < _s.Channels; ch++)
        {
            Span<float> prev = _out[ch].AsSpan(0, len), next = _out[ch].AsSpan(len, len);
            prev.CopyTo(_fft);
            FloatDsp.MulReverse(_fft.AsSpan(len, len), next, _window);
            FloatDsp.Mul(prev, next, _window);
            if (count > 0)
            {
                Bytes.Read(f!.AudioData(ch)[..(count * 4)], next[..count]);
                FloatDsp.MulScalar(next[..count], next[..count], n);
            }
            next[count..].Clear();
            _mdct.Transform(_fft.AsSpan(0, 2 * len), _coefs[ch].AsSpan(0, len));
            if (!float.IsFinite(_coefs[ch][0]))
            {
                _failed = true;
                throw SharpFFException.InvalidArgument("Input contains NaN/+-Inf");
            }
        }
    }

    /// <summary>coefs1 = lrint(coefs / scale); false when a level is out of range.</summary>
    private static bool Quantize(ReadOnlySpan<float> src, Span<int> dst, float scale)
    {
        int i = 0;
        if (Avx.IsSupported)
        {
            Vector256<float> s = Vector256.Create(scale), lo = Vector256.Create(-32768f), hi = Vector256.Create(32767f);
            for (; i <= src.Length - 8; i += 8)
            {
                var t = Vector256.Create(src.Slice(i, 8)) / s;
                if (!Vector256.GreaterThanOrEqualAll(t, lo) || !Vector256.LessThanOrEqualAll(t, hi)) return false;
                Avx.ConvertToVector256Int32(t).CopyTo(dst.Slice(i, 8));
            }
        }
        for (; i < src.Length; i++)
        {
            float t = src[i] / scale;
            if (!(t >= -32768 && t <= 32767)) return false;
            dst[i] = (int)MathF.Round(t);
        }
        return true;
    }

    /// <summary>encode_frame: bytes written, or int.MaxValue.</summary>
    private int EncodeFrame(int totalGain)
    {
        var pb = new BitWriter(_scratch);
        int channels = _s.Channels, len = _s.FrameLen, start = _s.CoefsStart, n = _s.CoefsEnd[0] - start;
        if (channels == 2) pb.WriteBit(_ms);
        float exponent = (float)WmaCommon.Exp10(FixedExp * (1.0 / 16.0));
        for (int ch = 0; ch < channels; ch++)
        {
            float mult = (float)(WmaCommon.Exp10(totalGain * 0.05) / exponent);
            mult *= _s.MdctNorm(len);
            if (!Quantize(_coefs[ch].AsSpan(start, n), _levels.AsSpan(ch * WmaState.BlockMaxSize, n), exponent * mult)) return int.MaxValue;
        }
        for (int ch = 0; ch < channels; ch++) pb.Write(1, 1);
        int v = totalGain - 1;
        for (; v >= 127; v -= 127) pb.Write(7, 127);
        pb.Write(7, (uint)v & 127);
        int coefBits = WmaCommon.TotalGainToBits(totalGain);
        if (_s.UseNoise)
            for (int ch = 0; ch < channels; ch++) pb.Write(_s.HighSizes[0], 0);
        for (int ch = 0; ch < channels; ch++)
        {
            int count = _s.ExponentSizes[0], last = 36, i = 0;
            if (_s.Version == 1)
            {
                pb.Write(5, FixedExp - 10);
                last = FixedExp;
                i = 1;
            }
            for (; i < count; i++)
            {
                int code = FixedExp - last + 60;
                pb.Write(Aac.AacTables.ScalefactorBits[code], Aac.AacTables.ScalefactorCode[code]);
                last = FixedExp;
            }
        }
        for (int ch = 0; ch < channels; ch++)
        {
            if (!Coefs(ref pb, _s.CoefVlcs[ch == 1 && _ms ? 1 : 0], _levels.AsSpan(ch * WmaState.BlockMaxSize, n), coefBits)) return int.MaxValue;
            if (_s.Version == 1 && channels >= 2) pb.AlignToByte();
        }
        pb.AlignToByte();
        pb.Flush();
        return pb.BytesWritten;
    }

    private bool Coefs(ref BitWriter writer, CoefVlc t, ReadOnlySpan<int> levels, int coefBits)
    {
        BitWriter pb = writer;
        ReadOnlySpan<byte> bits = t.Bits;
        ReadOnlySpan<uint> codes = t.Codes;
        int run = 0;
        for (int i = 0; i < levels.Length; i++)
        {
            int level = levels[i];
            if (level == 0)
            {
                run++;
                continue;
            }
            int abs = Math.Abs(level), code = 0;
            if (abs <= t.Levels.Length && run < t.Levels[abs - 1]) code = run + t.First[abs - 1];
            pb.Write(bits[code], codes[code]);
            if (code == 0)
            {
                if (1 << coefBits <= abs) return false;
                pb.Write(coefBits, (uint)abs);
                pb.Write(_s.FrameLenBits, (uint)run);
            }
            pb.Write(1, (uint)level >> 31);
            run = 0;
        }
        if (run > 0) pb.Write(bits[1], codes[1]);
        writer = pb;
        return true;
    }

    private void Superframe(Frame? f)
    {
        if (_failed) throw SharpFFException.InvalidArgument("WMA encoder failed before");
        if (f is not null) _queue.Add(f);
        WindowAndMdct(f);
        int len = _s.FrameLen, align = Par.BlockAlign;
        if (_ms)
        {
            Span<float> l = _coefs[0].AsSpan(0, len), r = _coefs[1].AsSpan(0, len);
            for (int i = 0; i < l.Length; i++)
            {
                float a = l[i] * 0.5f, b = r[i] * 0.5f;
                (l[i], r[i]) = (a + b, a - b);
            }
        }
        int gain = 128, bytes = 0;
        long error = 0;
        for (int i = 64; i > 0; i >>= 1)
        {
            bytes = EncodeFrame(gain - i);
            error = (long)bytes - align;
            if (bytes != int.MaxValue && error <= 0) gain -= i;
            else error = 1;
        }
        while (gain <= 128 && error > 0)
        {
            bytes = EncodeFrame(gain++);
            error = bytes == int.MaxValue ? 1 : (long)bytes - align;
        }
        if (error > 0)
        {
            _failed = true;
            throw SharpFFException.InvalidArgument("Invalid input data or requested bitrate too low, cannot encode");
        }
        var pkt = NewPacket();
        var dst = pkt.Alloc(align);
        _scratch.AsSpan(0, bytes).CopyTo(dst);
        dst[bytes..].Fill((byte)'N');
        int priming = _outputDelay;
        _queue.Remove(len, pkt);
        _outputDelay = Math.Max(_outputDelay - len, 0);
        SetProps(pkt, f, priming);
        pkt.Dts = pkt.Pts;
        pkt.Flags = PacketFlags.Key;
        Output(pkt);
    }

    protected override void Encode(Frame frame)
    {
        if (frame.SampleFormat != SampleFormat.FltP || frame.ChannelLayout.Channels != _s.Channels || frame.SampleCount > _s.FrameLen) throw SharpFFException.InvalidArgument("unexpected input format");
        Superframe(frame);
    }

    protected override void Drain()
    {
        while (_queue.Used && _queue.RemainingSamples > 0) Superframe(null);
    }
}
