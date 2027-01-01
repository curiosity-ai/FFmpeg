// Port of libavcodec/alac.c and alacdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class AlacDecoder : Decoder
{
    private readonly int _channels, _maxSamples, _sampleSize, _riceHistoryMult, _riceInitialHistory, _riceLimit;
    private readonly bool _extraBitBug, _riceHistoryBug;
    private readonly byte[] _offsets = new byte[Alac.MaxChannels];
    private readonly int[][] _error, _output, _extra;
    private int _samples; // in the current frame

    public AlacDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length < Alac.ExtraDataSize) throw SharpFFException.InvalidData("extradata is too small");
        uint max = BinaryPrimitives.ReadUInt32BigEndian(x[12..]);
        if (max is 0 or > 4096 * 4096) throw SharpFFException.InvalidData($"max samples per frame invalid: {max}");
        _maxSamples = (int)max;
        (_sampleSize, _riceHistoryMult, _riceInitialHistory, _riceLimit, _channels) = (x[17], x[18], x[19], x[20], x[21]);
        int rate = BinaryPrimitives.ReadInt32BigEndian(x[32..]);
        Par.SampleFormat = _sampleSize switch
        {
            16 => SampleFormat.S16P,
            20 or 24 or 32 => SampleFormat.S32P,
            _ => throw SharpFFException.NotSupported($"Sample depth {_sampleSize}"),
        };
        Par.BitsPerRawSample = _sampleSize;
        Par.SampleRate = rate;
        if (rate <= 0) throw SharpFFException.InvalidData($"Invalid sample rate {rate}");
        if (_channels < 1)
        {
            Log.Warn("Invalid channel count");
            _channels = Par.ChannelLayout.Channels;
            if (_channels < 1) throw SharpFFException.InvalidArgument("invalid channel count");
        }
        if (_channels > Alac.MaxChannels) throw SharpFFException.NotSupported($"Channel count {_channels}");
        MapChannels();
        _extraBitBug = options.GetBool("extra_bits_bug", 0) != 0;
        _riceHistoryBug = options.GetBool("rice_history_bug", 0) != 0;
        int n = Math.Min(_channels, 2);
        // The declared frame size may be up to 16M samples: buffers grow with the frames that are really there.
        (_error, _output, _extra) = (new int[n][], new int[n][], new int[n][]);
        Grow(Math.Min(_maxSamples, Alac.FrameSize));
    }

    private void Grow(int samples)
    {
        for (int c = 0; c < _error.Length; c++)
        {
            if (_error[c] is { } e && e.Length >= samples) return;
            (_error[c], _output[c], _extra[c]) = (new int[samples], new int[samples], new int[samples]);
        }
    }

    /// <summary>Maps the fixed coded order to native output, keeping the container's choice of surround speakers.</summary>
    private void MapChannels()
    {
        const int backLeft = 4, backRight = 5, sideLeft = 9, sideRight = 10;
        var l = Par.ChannelLayout;
        ulong mask = 0;
        for (int i = 0; i < l.Channels; i++)
            if (l.ChannelAt(i) is >= 0 and < 64 and var ch) mask |= 1UL << ch;
        int c = 0;
        if (l.Channels == _channels && BitOperations.PopCount(mask) == _channels)
        {
            Par.ChannelLayout = l = ChannelLayout.FromMask(mask);
            for (; c < _channels; c++)
            {
                int ch = Alac.Layouts[_channels - 1].ChannelAt(Alac.ChannelOffsets[_channels - 1][c]);
                int dst = l.IndexOf(ch);
                if (dst < 0 && ch == backLeft) dst = l.IndexOf(sideLeft);
                if (dst < 0 && ch == backRight) dst = l.IndexOf(sideRight);
                if (dst < 0) break;
                _offsets[c] = (byte)dst;
            }
        }
        if (c == _channels) return;
        Par.ChannelLayout = Alac.Layouts[_channels - 1];
        Alac.ChannelOffsets[_channels - 1].CopyTo(_offsets, 0);
    }

    protected override void Decode(Packet pkt)
    {
        var data = pkt.PaddedData;
        var br = new BitReader(data, pkt.Size);
        bool end = false;
        int ch = 0;
        _samples = 0;
        var frame = NewFrame();
        try
        {
            while (br.BitsLeft >= 3)
            {
                int element = (int)br.Read(3);
                if (element == Alac.TypeEnd) { end = true; break; }
                if (element > Alac.TypeCpe && element != Alac.TypeLfe) throw SharpFFException.NotSupported($"Syntax element {element}");
                int channels = element == Alac.TypeCpe ? 2 : 1;
                if (ch + channels > _channels) throw SharpFFException.InvalidData("invalid element channel count");
                if (DecodeElement(data, ref br, frame, ch, channels) is { } error && br.BitsLeft != 0) throw error;
                ch += channels;
            }
            if (!end) throw SharpFFException.InvalidData("no end tag found. incomplete packet.");
            if (br.BitsLeft > 8) Log.Error($"Error : {br.BitsLeft} bits left");
            if (ch != _channels || _samples == 0) { Log.Warn("Failed to decode all channels"); return; }
            SetTiming(frame, pkt);
            Output(frame);
            frame = null;
        }
        finally { if (frame is not null) Recycle(frame); }
    }

    /// <summary>Returns the failure instead of throwing because errors at the exact end of the packet are ignored.</summary>
    private SharpFFException? DecodeElement(ReadOnlySpan<byte> data, ref BitReader br, Frame frame, int chIndex, int channels)
    {
        br.Skip(16); // element instance tag, unused header bits
        bool hasSize = br.ReadBit();
        int extraBits = (int)br.Read(2) << 3, bps = _sampleSize - extraBits + channels - 1;
        if (bps > 32) return SharpFFException.NotSupported($"bps {bps}");
        if (bps < 1) return SharpFFException.InvalidData("invalid sample size");
        bool compressed = !br.ReadBit();
        uint count = hasSize ? br.Read(32) : (uint)_maxSamples;
        if (count == 0 || count > _maxSamples) return SharpFFException.InvalidData($"invalid samples per frame: {count}");
        int n = (int)count;
        if (_samples == 0)
        {
            // zero runs compress without bound in theory; still require a few bits per 4096 samples before allocating
            if (n > Alac.FrameSize && br.BitsLeft < n / 65536) return SharpFFException.InvalidData("truncated packet");
            Grow(n);
            frame.AllocAudio(Par.SampleFormat, Par.ChannelLayout, n, Par.SampleRate);
        }
        else if (n != _samples) return SharpFFException.InvalidData($"sample count mismatch: {n} != {_samples}");
        _samples = n;

        int decorrShift = 0, decorrWeight = 0;
        if (compressed)
        {
            if (_riceLimit == 0) return SharpFFException.NotSupported("Compression with rice limit 0");
            decorrShift = (int)br.Read(8);
            decorrWeight = (int)br.Read(8);
            if (channels == 2 && decorrWeight != 0 && decorrShift > 31) return SharpFFException.InvalidData("invalid decorrelation shift");
            Span<int> type = stackalloc int[2], quant = stackalloc int[2], mult = stackalloc int[2], order = stackalloc int[2], coefs = stackalloc int[64];
            for (int c = 0; c < channels; c++)
            {
                type[c] = (int)br.Read(4);
                quant[c] = (int)br.Read(4);
                mult[c] = (int)br.Read(3);
                order[c] = (int)br.Read(5);
                if (order[c] >= _maxSamples || quant[c] == 0) return SharpFFException.InvalidData("invalid predictor");
                for (int i = order[c] - 1; i >= 0; i--) coefs[c * 32 + i] = br.ReadSigned(16);
            }
            if (extraBits != 0)
            {
                if (br.BitsLeft < (long)n * channels * extraBits) return SharpFFException.InvalidData("truncated extra bits");
                var bits = br;
                Span<int> x0 = _extra[0].AsSpan(0, n), x1 = _extra[channels - 1].AsSpan(0, n);
                for (int i = 0; i < x0.Length; i++)
                {
                    x0[i] = (int)bits.Read(extraBits);
                    if (channels == 2) x1[i] = (int)bits.Read(extraBits);
                }
                br = bits;
            }
            for (int c = 0; c < channels; c++)
            {
                var err = _error[c].AsSpan(0, n);
                if (!RiceDecompress(data, ref br, err, bps, mult[c] * _riceHistoryMult / 4)) return SharpFFException.InvalidData("truncated residual");
                if (type[c] == 15) AlacPredictor.FirstOrder(err, err, bps);
                else if (type[c] > 0) Log.Warn($"unknown prediction type: {type[c]}");
                AlacPredictor.Predict(err, _output[c].AsSpan(0, n), bps, coefs.Slice(c * 32, order[c]), quant[c]);
            }
        }
        else
        {
            if (br.BitsLeft < (long)n * channels * _sampleSize) return SharpFFException.InvalidData("truncated samples");
            for (int i = 0; i < n; i++)
                for (int c = 0; c < channels; c++) _output[c][i] = br.ReadSigned(_sampleSize);
            extraBits = 0;
        }

        Span<int> a = _output[0].AsSpan(0, n), b = _output[channels - 1].AsSpan(0, n);
        if (extraBits != 0 && channels == 2 && _extraBitBug) AppendExtra();
        if (channels == 2 && decorrWeight != 0) DecorrelateStereo(a, b, decorrShift, decorrWeight);
        if (extraBits != 0 && !(channels == 2 && _extraBitBug)) AppendExtra();
        for (int c = 0; c < channels; c++)
        {
            var dst = frame.AudioData(_offsets[chIndex + c]);
            if (_sampleSize == 16) StoreS16(_output[c].AsSpan(0, n), dst);
            else StoreS32(_output[c].AsSpan(0, n), dst, 32 - _sampleSize);
        }
        return null;

        void AppendExtra()
        {
            for (int c = 0; c < channels; c++)
            {
                Span<int> o = _output[c].AsSpan(0, n), e = _extra[c].AsSpan(0, n);
                while (o.Length >= 8)
                {
                    (Vector256.Create<int>(o) << extraBits | Vector256.Create<int>(e)).CopyTo(o);
                    o = o[8..];
                    e = e[8..];
                }
                for (int i = 0; i < o.Length; i++) o[i] = o[i] << extraBits | e[i];
            }
        }
    }

    private static void DecorrelateStereo(Span<int> l, Span<int> r, int shift, int weight)
    {
        while (l.Length >= 8 && r.Length >= 8)
        {
            Vector256<int> a = Vector256.Create<int>(l), b = Vector256.Create<int>(r);
            a -= (b * Vector256.Create(weight)) >> shift;
            (b + a).CopyTo(l);
            a.CopyTo(r);
            l = l[8..];
            r = r[8..];
        }
        for (int i = 0; i < l.Length; i++)
        {
            int a = l[i] - (r[i] * weight >> shift);
            (l[i], r[i]) = (r[i] + a, a);
        }
    }

    private static void StoreS16(ReadOnlySpan<int> s, Span<byte> d)
    {
        while (s.Length >= 16 && d.Length >= 32)
        {
            Vector256.Narrow(Vector256.Create(s), Vector256.Create(s[8..])).AsByte().CopyTo(d);
            s = s[16..];
            d = d[32..];
        }
        for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(d[(2 * i)..], (short)s[i]);
    }

    private static void StoreS32(ReadOnlySpan<int> s, Span<byte> d, int shift)
    {
        while (s.Length >= 8 && d.Length >= 32)
        {
            (Vector256.Create(s) << shift).AsByte().CopyTo(d);
            s = s[8..];
            d = d[32..];
        }
        for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(d[(4 * i)..], s[i] << shift);
    }

    /// <summary>rice_decompress with the bit reader state in locals; data is padded so that eight bytes can be read at any valid position.</summary>
    private bool RiceDecompress(ReadOnlySpan<byte> data, ref BitReader br, Span<int> output, int bps, int mult)
    {
        int sizeBits = br.SizeInBits, pos = br.Position, limit = _riceLimit;
        uint history = (uint)_riceInitialHistory, signModifier = 0;
        bool historyBug = _riceHistoryBug;
        int next = pos >> 3;
        if (pos >= sizeBits) return false;
        ulong cache = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(next, 8)) << (pos & 7);
        int valid = 56 - (pos & 7);
        next += 7;
        for (int i = 0; i < output.Length; i++)
        {
            if (next * 8 - valid >= sizeBits) return false;
            if (valid < 41) // 9 bits of prefix and up to 32 bits of value
            {
                cache |= BinaryPrimitives.ReadUInt64BigEndian(data.Slice(next, 8)) >> valid;
                next += (63 - valid) >> 3;
                valid |= 56;
            }
            int k = Math.Min(31 - BitOperations.LeadingZeroCount((history >> 9) + 3), limit);
            uint coded = Scalar(ref cache, ref valid, k, bps), x = coded + signModifier;
            signModifier = 0;
            output[i] = (int)(x >> 1) ^ -(int)(x & 1);
            if ((historyBug ? x : coded) > 0xFFFF) history = 0xFFFF;
            else history += x * (uint)mult - ((history * (uint)mult) >> 9);

            if (history < 128 && i + 1 < output.Length)
            {
                if (valid < 41)
                {
                    if ((uint)next > (uint)data.Length - 8) return false;
                    cache |= BinaryPrimitives.ReadUInt64BigEndian(data.Slice(next, 8)) >> valid;
                    next += (63 - valid) >> 3;
                    valid |= 56;
                }
                k = Math.Min(7 - MathUtil.Log2(history) + (int)((history + 16) >> 6), limit);
                int block = (int)Scalar(ref cache, ref valid, k, 16);
                if (block > 0)
                {
                    if (block >= output.Length - i)
                    {
                        Log.Error($"invalid zero block size of {block} {output.Length} {i}");
                        block = output.Length - i - 1;
                    }
                    output.Slice(i + 1, block).Clear();
                    i += block;
                }
                if (block <= 0xFFFF) signModifier = 1;
                history = 0;
            }
        }
        br.Seek(next * 8 - valid);
        return true;
    }

    /// <summary>decode_scalar.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Scalar(ref ulong cache, ref int valid, int k, int bps)
    {
        int ones = BitOperations.LeadingZeroCount(~cache);
        if (ones > 8)
        {
            uint v = (uint)(cache << 9 >> (64 - bps));
            cache = cache << 9 << bps;
            valid -= 9 + bps;
            return v;
        }
        cache <<= ones + 1;
        valid -= ones + 1;
        uint x = (uint)ones;
        if (k == 1) return x;
        uint extra = (uint)(cache >> 1 >> (63 - k));
        int used = extra > 1 ? k : k - 1;
        cache <<= used;
        valid -= used;
        x = (x << k) - x;
        return extra > 1 ? x + extra - 1 : x;
    }
}
