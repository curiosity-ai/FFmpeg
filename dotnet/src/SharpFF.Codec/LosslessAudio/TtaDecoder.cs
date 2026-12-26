// Port of libavcodec/tta.c, ttadsp.c and ttadata.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class TtaDecoder : Decoder
{
    private static ReadOnlySpan<ulong> Layouts => [0x3, 0xB, 0x33, 0, 0x3F, 0x13F, 0x6CF];
    internal static ReadOnlySpan<byte> FilterShift => [10, 9, 10];

    internal struct Channel
    {
        public Vector256<int> Qm, Dx, Dl;
        public int Error, Predictor;
        public uint K0, K1, Sum0, Sum1;

        /// <summary>tta_filter_process up to the correction of the prediction, the sum over the history.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Predict()
        {
            if (Error < 0) Qm -= Dx;
            else if (Error > 0) Qm += Dx;
            return Vector256.Sum(Dl * Qm);
        }

        /// <summary>The rest of it: the sample enters the history.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(int sample)
        {
            Vector256<int> dx = Dx, dl = Dl;
            var high = dl.GetUpper();
            var ndx = ((high >> 30) | Vector128.Create(1, 2, 2, 4)) & Vector128.Create(-1, ~1, ~1, ~3);
            // new dl[4..7] = sample - (d5 + d6 + d7, d6 + d7, d7, 0)
            var t = Vector128.Shuffle(high, Vector128.Create(1, 2, 3, -1));
            t += Vector128.Shuffle(t, Vector128.Create(1, 2, 3, -1)) + Vector128.Shuffle(t, Vector128.Create(2, 3, -1, -1));
            var rotate = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 0);
            Dx = Vector256.Shuffle(dx, rotate).WithUpper(ndx);
            Dl = Vector256.Shuffle(dl, rotate).WithUpper(Vector128.Create(sample) - t);
        }

        /// <summary>The step of the depth 0 (or 1) Rice parameter after the value v.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Adapt(ref uint k, ref uint sum, uint v)
        {
            sum += v - (sum >> 4);
            if (k > 0 && sum < Shift1(k + 4)) k--;
            else if (sum > Shift1(k + 5)) k++;
        }
    }

    private readonly Channel[] _ch;
    private readonly int _channels, _bps, _frameLength, _lastFrameLength;
    private readonly Vector256<int> _qm;
    private int[] _buffer = [];

    public TtaDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length < 22 || !x.StartsWith("TTA1"u8)) throw SharpFFException.InvalidData("Wrong extradata present");
        int format = BinaryPrimitives.ReadUInt16LittleEndian(x[4..]);
        if (format > 2) throw SharpFFException.InvalidData("Invalid format");
        if (format == 2)
        {
            if (!options.TryGetValue("password", out var pass)) throw SharpFFException.InvalidArgument("Missing password for encrypted stream. Please use the -password option");
            ulong crc = PasswordCrc(Encoding.UTF8.GetBytes(pass));
            Span<int> qm = stackalloc int[8];
            for (int i = 0; i < 8; i++) qm[i] = (sbyte)(crc >> (8 * i));
            _qm = Vector256.Create<int>(qm);
        }
        _channels = BinaryPrimitives.ReadUInt16LittleEndian(x[6..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(x[8..]);
        uint rate = BinaryPrimitives.ReadUInt32LittleEndian(x[10..]), length = BinaryPrimitives.ReadUInt32LittleEndian(x[14..]);
        if (_channels is 0 or > 16) throw SharpFFException.InvalidData("Invalid number of channels");
        ulong mask = _channels is > 1 and < 9 ? Layouts[_channels - 2] : 0;
        Par.ChannelLayout = mask != 0 ? ChannelLayout.FromMask(mask) : ChannelLayout.Unspecified(_channels);
        if (rate == 0) throw SharpFFException.InvalidData("Invalid samplerate");
        _bps = (bits + 7) / 8;
        Par.BitsPerRawSample = bits;
        Par.SampleFormat = _bps switch { 1 => SampleFormat.U8, 2 => SampleFormat.S16, 3 => SampleFormat.S32, _ => throw SharpFFException.InvalidData("Invalid/unsupported sample format.") };
        if (rate > 0x7FFFFF) throw SharpFFException.InvalidArgument("sample_rate too large");
        Par.SampleRate = (int)rate;
        _frameLength = 256 * (int)rate / 245;
        _lastFrameLength = (int)(length % (uint)_frameLength);
        _ch = new Channel[_channels];
    }

    /// <summary>tta_check_crc64.</summary>
    private static ulong PasswordCrc(ReadOnlySpan<byte> pass)
    {
        ulong crc = ulong.MaxValue;
        foreach (byte b in pass)
        {
            crc ^= (ulong)b << 56;
            for (int i = 0; i < 8; i++) crc = crc << 1 ^ 0x42F0E1EBA9EA3693 & (ulong)((long)crc >> 63);
        }
        return ~crc;
    }

    /// <summary>ff_tta_shift_1; the entries behind bit 31 stay at the top bit and the last is all ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Shift1(uint k) => k < 32 ? 1u << (int)k : k < 40 ? 0x80000000 : 0xFFFFFFFF;

    protected override void Decode(Packet pkt)
    {
        if ((Detect & ErrorDetection.CrcCheck) != 0)
        {
            if (pkt.Size < 4) throw SharpFFException.InvalidData("frame too short");
            if ((Crc.Crc32IeeeLe.Update(uint.MaxValue, pkt.Data[..^4]) ^ uint.MaxValue) != BinaryPrimitives.ReadUInt32LittleEndian(pkt.Data[^4..]))
            {
                Log.Error("CRC error");
                if (Explode) throw SharpFFException.InvalidData("CRC error");
            }
        }
        // Every sample takes at least one bit and a frame ends with a CRC: anything longer fails in C after decoding it.
        long bits = pkt.Size * 8L - 32;
        int n = (long)_frameLength * _channels <= bits ? _frameLength : _lastFrameLength;
        if (pkt.Size == 0 || n == 0 || (long)n * _channels > bits) throw SharpFFException.InvalidData("frame too short");
        // only a frame of the last length may end early
        if (_buffer.Length < n * _channels) _buffer = new int[n * _channels];
        _ch.AsSpan().Fill(new() { Qm = _qm, K0 = 10, K1 = 10, Sum0 = 1 << 14, Sum1 = 1 << 14 });
        n = Unpack(pkt.PaddedData, pkt.Size * 8, _buffer.AsSpan(0, n * _channels), n == _frameLength);
        if (n < 0) throw SharpFFException.InvalidData("invalid frame");

        var frame = NewFrame();
        frame.AllocAudio(Par.SampleFormat, Par.ChannelLayout, n, Par.SampleRate);
        Store(_buffer.AsSpan(0, n * _channels), frame.AudioData(0));
        SetTiming(frame, pkt);
        Output(frame);
    }

    /// <summary>Returns the number of samples per channel or -1.</summary>
    private int Unpack(ReadOnlySpan<byte> data, int end, Span<int> output, bool full)
    {
        ulong cache = 0;
        int valid = 0, next = 0, shift = FilterShift[_bps - 1], round = 1 << (shift - 1), predShift = _bps == 1 ? 4 : 5, channels = _channels, i = 0;
        var state = _ch.AsSpan();
        int frames = output.Length / channels;
        while (true)
        {
            for (int c = 0; c < state.Length; c++)
            {
                ref var ch = ref state[c];
                // unary: ones up to a zero or the end of the data
                if (valid < 40)
                {
                    if ((uint)next > (uint)data.Length - 8) return -1;
                    cache |= BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(next, 8)) << valid;
                    next += (63 - valid) >> 3;
                    valid |= 56;
                }
                uint unary = (uint)BitOperations.TrailingZeroCount(~cache);
                if (unary >= 24)
                {
                    int pos = next * 8 - valid, ones = 0;
                    while (pos < end && (data[pos >> 3] >> (pos & 7) & 1) != 0) { pos++; ones++; }
                    if (pos < end) pos++;
                    unary = (uint)ones;
                    next = pos >> 3;
                    cache = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(next, 8)) >> (pos & 7);
                    valid = 56 - (pos & 7);
                    next += 7;
                }
                else
                {
                    cache >>= (int)unary + 1;
                    valid -= (int)unary + 1;
                }
                bool depth = unary != 0;
                uint k = depth ? ch.K1 : ch.K0;
                if (depth) unary--;
                if (end - (next * 8 - valid) < k) return -1;
                if (k > 25 || unary > int.MaxValue >> (int)k) return -1;
                if (valid < 32)
                {
                    cache |= BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(next, 8)) << valid;
                    next += (63 - valid) >> 3;
                    valid |= 56;
                }
                uint v = (unary << (int)k) + ((uint)cache & ((1u << (int)k) - 1));
                cache >>= (int)k;
                valid -= (int)k;
                if (depth)
                {
                    Channel.Adapt(ref ch.K1, ref ch.Sum1, v);
                    v += Shift1(ch.K0);
                }
                Channel.Adapt(ref ch.K0, ref ch.Sum0, v);

                int value = 1 + (((int)v >> 1) ^ ((int)(v & 1) - 1));
                value = Filter(ref ch, value, shift, round);
                int p = ch.Predictor;
                value += (int)((((ulong)(long)p << predShift) - (ulong)(long)p) >> predShift);
                ch.Predictor = value;
                output[i * channels + c] = value;
            }
            if (channels > 1)
            {
                var s = output.Slice(i * channels, channels);
                int last = s[^1] += s[^2] / 2;
                for (int c = s.Length - 2; c >= 0; c--) s[c] = last = last - s[c];
            }
            i++;
            int left = end - (next * 8 - valid);
            if (i == _lastFrameLength && left / 8 == 4) return i;
            if (i < frames) continue;
            // align_get_bits, then the frame CRC must follow
            return full && left - (left & 7) >= 32 ? i : -1;
        }
    }

    /// <summary>tta_filter_process.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Filter(ref Channel ch, int value, int shift, int round)
    {
        int sum = ch.Predict();
        ch.Error = value;
        value += (round + sum) >> shift;
        ch.Push(value);
        return value;
    }

    private void Store(ReadOnlySpan<int> s, Span<byte> d)
    {
        switch (_bps)
        {
            case 1:
                for (int i = 0; i < s.Length; i++) d[i] = (byte)(s[i] + 0x80);
                break;
            case 2:
                while (s.Length >= 16)
                {
                    Vector256.Narrow(Vector256.Create(s), Vector256.Create(s[8..])).AsByte().CopyTo(d);
                    s = s[16..];
                    d = d[32..];
                }
                for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(d[(2 * i)..], (short)s[i]);
                break;
            default:
                while (s.Length >= 8)
                {
                    (Vector256.Create(s) << 8).AsByte().CopyTo(d);
                    s = s[8..];
                    d = d[32..];
                }
                for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(d[(4 * i)..], s[i] << 8);
                break;
        }
    }
}
