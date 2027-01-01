// Port of libavcodec/alacenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class AlacEncoder : Encoder
{
    private const int MaxLpcOrder = 30, MaxParamBytes = (55 + 16 + 16 + 16 * MaxLpcOrder + 7) / 8;
    private const int HistoryMult = 40, InitialHistory = 10, KModifier = 14, RiceModifier = 4;

    private readonly int _channels, _bps, _level, _minOrder, _maxOrder;
    private readonly int[][] _samples = [new int[Alac.FrameSize], new int[Alac.FrameSize]], _residual = [new int[Alac.FrameSize], new int[Alac.FrameSize]];
    private readonly int[][] _lpcCoefs = [new int[Lpc.MaxOrder], new int[Lpc.MaxOrder]];
    private readonly int[] _lpcOrder = new int[2], _lpcQuant = new int[2];
    private readonly int[] _coefs = new int[Lpc.MaxOrder * Lpc.MaxOrder], _shift = new int[Lpc.MaxOrder];
    private readonly Lpc _lpc = new();
    private int _n, _extraBits;
    private bool _verbatim;

    public AlacEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        _channels = Par.ChannelLayout.Channels;
        if (_channels is < 1 or > Alac.MaxChannels) throw SharpFFException.InvalidArgument($"{_channels} channels not supported");
        if (_channels > 2 && Par.ChannelLayout != Alac.Layouts[_channels - 1])
            throw SharpFFException.InvalidArgument($"Specified channel layout '{Par.ChannelLayout}' is not supported by the alac encoder");
        if (Par.SampleFormat == SampleFormat.S32P)
        {
            if (Par.BitsPerRawSample != 24) Log.Warn("encoding as 24 bits-per-sample");
            _bps = 24;
        }
        else if (Par.SampleFormat == SampleFormat.S16P) _bps = 16;
        else throw SharpFFException.InvalidArgument("the alac encoder accepts s32p and s16p");
        (Par.CodecId, Par.FrameSize, Par.BitsPerRawSample) = (CodecId.Alac, Alac.FrameSize, _bps);
        int level = options.GetInt("compression_level", -1);
        _level = level == -1 ? 2 : Math.Clamp(level, 0, 2);
        _minOrder = options.GetInt("min_prediction_order", 4, Lpc.MinOrder, MaxLpcOrder);
        _maxOrder = options.GetInt("max_prediction_order", 6, Lpc.MinOrder, MaxLpcOrder);
        if (_maxOrder < _minOrder)
            throw SharpFFException.InvalidArgument($"invalid prediction orders: min={_minOrder} max={_maxOrder}");

        var x = new byte[Alac.ExtraDataSize];
        BinaryPrimitives.WriteInt32BigEndian(x, Alac.ExtraDataSize);
        "alac"u8.CopyTo(x.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(x.AsSpan(12), Alac.FrameSize);
        (x[17], x[21]) = ((byte)_bps, (byte)_channels);
        BinaryPrimitives.WriteInt32BigEndian(x.AsSpan(24), MaxFrameBytes(Alac.FrameSize));
        BinaryPrimitives.WriteInt32BigEndian(x.AsSpan(28), Par.SampleRate * _channels * _bps);
        BinaryPrimitives.WriteInt32BigEndian(x.AsSpan(32), Par.SampleRate);
        if (_level > 0) (x[18], x[19], x[20]) = (HistoryMult, InitialHistory, KModifier);
        if (Par.BitRate == 0) Par.BitRate = options.GetLong("b", 128000); // unused, but containers write it
        Par.ExtraData = x;
    }

    private int MaxFrameBytes(int n) => (23 + (n < Alac.FrameSize ? 32 : 0) + _bps * _channels * n + 3 + 7) / 8;

    protected override void Encode(Frame f)
    {
        _n = f.SampleCount;
        if (_n is < 1 or > Alac.FrameSize || f.SampleFormat != Par.SampleFormat || f.ChannelLayout.Channels != _channels)
            throw SharpFFException.InvalidArgument("frame does not match the alac encoder configuration");
        int max = MaxFrameBytes(_n);
        var pkt = NewPacket();
        var buf = pkt.Alloc(4 * max + _channels * MaxParamBytes);
        _verbatim = _level == 0;
        _extraBits = _verbatim ? 0 : _bps - 16;
        int size = WriteFrame(buf, f);
        if (size > max)
        {
            _verbatim = true;
            _extraBits = 0;
            size = WriteFrame(buf, f);
        }
        pkt.Shrink(size);
        pkt.Pts = pkt.Dts = f.Pts;
        pkt.Duration = MathUtil.RescaleQ(_n, new(1, Par.SampleRate), TimeBase);
        pkt.Flags = PacketFlags.Key;
        Output(pkt);
    }

    private int WriteFrame(Span<byte> buf, Frame f)
    {
        var w = new BitWriter(buf);
        var map = Alac.ChannelOffsets[_channels - 1];
        int ch = 0, sce = 0, cpe = 0;
        foreach (byte e in Alac.Elements[_channels - 1])
        {
            if (e == Alac.TypeCpe) WriteElement(ref w, e, cpe++, f, map[ch], map[ch + 1], 2);
            else WriteElement(ref w, e, sce++, f, map[ch], 0, 1);
            ch += e == Alac.TypeCpe ? 2 : 1;
        }
        w.Write(3, Alac.TypeEnd);
        w.Flush();
        return w.BytesWritten;
    }

    private void WriteElement(ref BitWriter w, int element, int instance, Frame f, int ch0, int ch1, int channels)
    {
        Load(f.AudioData(ch0), _samples[0].AsSpan(0, _n));
        if (channels == 2) Load(f.AudioData(ch1), _samples[1].AsSpan(0, _n));

        w.Write(3, (uint)element);
        w.Write(4, (uint)instance);
        w.Write(12, 0);
        w.WriteBit(_n < Alac.FrameSize);
        w.Write(2, (uint)(_extraBits >> 3));
        w.WriteBit(_verbatim);
        if (_n < Alac.FrameSize) w.Write(32, (uint)_n);
        if (_verbatim)
        {
            for (int i = 0; i < _n; i++)
                for (int c = 0; c < channels; c++) w.WriteSigned(_bps, _samples[c][i]);
            return;
        }

        int sampleSize = _bps - _extraBits + channels - 1, shift = 0, weight = 0;
        if (_extraBits != 0)
        {
            int mask = (1 << _extraBits) - 1;
            for (int c = 0; c < channels; c++)
            {
                Span<int> smp = _samples[c].AsSpan(0, _n), extra = _residual[c].AsSpan(0, _n);
                for (int i = 0; i < smp.Length; i++)
                {
                    extra[i] = smp[i] & mask;
                    smp[i] >>= _extraBits;
                }
            }
        }
        if (channels == 2) StereoDecorrelation(out shift, out weight);
        w.Write(8, (uint)shift);
        w.Write(8, (uint)weight);
        for (int c = 0; c < channels; c++)
        {
            CalcPredictor(c);
            w.Write(4, 0); // prediction type
            w.Write(4, (uint)_lpcQuant[c]);
            w.Write(3, RiceModifier);
            w.Write(5, (uint)_lpcOrder[c]);
            for (int j = 0; j < _lpcOrder[c]; j++) w.WriteSigned(16, _lpcCoefs[c][j]);
        }
        if (_extraBits != 0)
            for (int i = 0; i < _n; i++)
                for (int c = 0; c < channels; c++) w.Write(_extraBits, (uint)_residual[c][i]);
        for (int c = 0; c < channels; c++)
        {
            LinearPredictor(_samples[c].AsSpan(0, _n), _residual[c].AsSpan(0, _n), _lpcCoefs[c].AsSpan(0, _lpcOrder[c]), _lpcQuant[c], sampleSize);
            EntropyCoder(ref w, _residual[c].AsSpan(0, _n), sampleSize);
        }
    }

    private void Load(ReadOnlySpan<byte> src, Span<int> dst)
    {
        if (_bps == 16) for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src[(2 * i)..]);
        else for (int i = 0; i < dst.Length; i++) dst[i] = BinaryPrimitives.ReadInt32LittleEndian(src[(4 * i)..]) >> 8;
    }

    private void StereoDecorrelation(out int shift, out int weight)
    {
        Span<int> l = _samples[0].AsSpan(0, _n), r = _samples[1].AsSpan(0, _n);
        Span<ulong> sum = stackalloc ulong[4];
        FlacEncDsp.StereoSums(l, r, sum, wide: false);
        ReadOnlySpan<ulong> score = [sum[0] + sum[1], sum[0] + sum[3], sum[1] + sum[3], sum[2] + sum[3]];
        int mode = 0;
        for (int i = 1; i < 4; i++) if (score[i] < score[mode]) mode = i;
        (shift, weight) = mode switch { 0 => (0, 0), 1 => (0, 1), 2 => (31, 1), _ => (1, 1) };
        if (mode == 1) FlacEncDsp.Difference(l, r, r);
        else if (mode == 2)
            for (int i = 0; i < l.Length; i++)
            {
                int t = r[i];
                r[i] = l[i] - t;
                l[i] = t + (r[i] >> 31);
            }
        else if (mode == 3) FlacEncDsp.MidSide(l, r);
    }

    private void CalcPredictor(int c)
    {
        if (_level == 1)
        {
            (_lpcOrder[c], _lpcQuant[c]) = (6, 6);
            ((ReadOnlySpan<int>)[160, -190, 170, -130, 80, -25]).CopyTo(_lpcCoefs[c]);
            return;
        }
        int order = _lpc.CalcCoefs(_samples[c].AsSpan(0, _n), _minOrder, _maxOrder, 9, _coefs, _shift, Lpc.OrderEst, 0, 9, 1);
        (_lpcOrder[c], _lpcQuant[c]) = (order, _shift[order - 1]);
        _coefs.AsSpan((order - 1) * Lpc.MaxOrder, order).CopyTo(_lpcCoefs[c]);
    }

    /// <summary>alac_linear_predictor. The coefficients adapt on a copy because the header has already been written.</summary>
    private static void LinearPredictor(ReadOnlySpan<int> smp, Span<int> res, Span<int> coefs, int quant, int sampleSize)
    {
        int order = coefs.Length, ext = 32 - sampleSize;
        res = res[..smp.Length];
        res[0] = smp[0];
        for (int i = 1; i <= order && i < smp.Length; i++) res[i] = (smp[i] - smp[i - 1]) << ext >> ext;
        // lpc_quant 0 only occurs when the shift search ended at the minimum; x86 masks the shift count of 1 << -1
        int round = 1 << (quant - 1);
        for (int i = order + 1; i < smp.Length; i++)
        {
            int d = smp[i - order - 1], sum = round;
            var h = smp.Slice(i - order, order); // h[^(j+1)] belongs to coefs[j]
            for (int j = 0; j < coefs.Length; j++) sum += (h[^(j + 1)] - d) * coefs[j];
            int e = (smp[i] - ((sum >> quant) + d)) << ext >> ext;
            res[i] = e;
            if (e > 0)
                for (int j = 0; j < h.Length; j++)
                {
                    int v = d - h[j];
                    coefs[^(j + 1)] -= Math.Sign(v);
                    e -= (Math.Abs(v) >> quant) * (j + 1);
                    if (e <= 0) break;
                }
            else if (e < 0)
                for (int j = 0; j < h.Length; j++)
                {
                    int v = d - h[j];
                    coefs[^(j + 1)] += Math.Sign(v);
                    e -= (-Math.Abs(v) >> quant) * (j + 1);
                    if (e >= 0) break;
                }
        }
    }

    private static void EntropyCoder(ref BitWriter writer, ReadOnlySpan<int> res, int sampleSize)
    {
        var w = writer;
        uint history = InitialHistory;
        int signModifier = 0;
        for (int i = 0; i < res.Length;)
        {
            int k = MathUtil.Log2((history >> 9) + 3);
            int x = -2 * res[i++] - 1;
            x ^= x >> 31;
            EncodeScalar(ref w, x - signModifier, k, sampleSize);
            history += (uint)x * HistoryMult - ((history * HistoryMult) >> 9);
            if (x - signModifier > 0xFFFF) history = 0xFFFF;
            signModifier = 0;
            if (history < 128 && i < res.Length)
            {
                k = 7 - MathUtil.Log2(history) + (int)((history + 16) >> 6);
                int run = res[i..].IndexOfAnyExcept(0);
                if (run < 0) run = res.Length - i;
                i += run;
                EncodeScalar(ref w, run, k, 16);
                signModifier = run <= 0xFFFF ? 1 : 0;
                history = 0;
            }
        }
        writer = w;
    }

    private static void EncodeScalar(ref BitWriter w, int x, int k, int sampleSize)
    {
        k = Math.Min(k, KModifier);
        uint div = (1u << k) - 1, q = (uint)x / div, r = (uint)x - q * div;
        if (q > 8)
        {
            w.Write(9, 0x1FF);
            w.Write(sampleSize, (uint)x);
            return;
        }
        // q ones, a zero, then r + 1 in k bits or k - 1 zeros
        uint prefix = ((1u << (int)q) - 1) << 1;
        int len = (int)q + 1;
        if (k != 1)
        {
            if (r > 0) (prefix, len) = (prefix << k | r + 1, len + k);
            else (prefix, len) = (prefix << (k - 1), len + k - 1);
        }
        w.Write(len, prefix);
    }
}
