// Port of libavcodec/dstdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec.MpegVideo;
using SharpFF.SwResample;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>Direct Stream Transfer: compressed DSD of Super Audio CDs. The output is DSD on request, else float samples.</summary>
internal sealed class DstDecoder : Decoder
{
    private const int MaxChannels = 6, MaxRate = 512 * 44100;
    private const byte Silence = 0x69;

    /// <summary>Filters or probability tables, with up to 128 values each.</summary>
    private sealed class Table
    {
        public int Count;
        public readonly int[] Lengths = new int[DstSamples.MaxFilters], Values = new int[DstSamples.MaxFilters * DstSamples.Taps];
        public Span<int> Of(int i) => Values.AsSpan(i * DstSamples.Taps, DstSamples.Taps);
    }

    private static ReadOnlySpan<sbyte> FilterPrediction => [-8, 0, 0, -16, 8, 0, -9, -5, 6];
    private static ReadOnlySpan<sbyte> ProbabilityPrediction => [-8, 0, 0, -16, 8, 0, -24, 24, -8];

    private readonly int _channels, _count;
    private readonly DstSamples _samples = new();
    private readonly DstSamples.Channel[] _state;
    private readonly Table _filters = new(), _probabilities = new();
    /// <summary>For float output.</summary>
    private readonly Dsd2Pcm[] _toPcm;
    private readonly byte[] _dsd;
    private readonly float[] _pcm;
    private PtsCorrection _timestamps = new();

    public DstDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _channels = Par.ChannelLayout.Channels;
        if (_channels > MaxChannels) throw SharpFFException.NotSupported($"Channel count {_channels}");
        if (Par.SampleRate > MaxRate) throw SharpFFException.InvalidData("sample rate too high");
        int bits = 588 * (int)(Par.SampleRate * 8L / 44100);
        if ((bits & 7) != 0) throw SharpFFException.NotSupported($"Sample rate {Par.SampleRate}");
        _count = bits / 8;
        _state = new DstSamples.Channel[_channels];
        bool raw = options.TryGetValue("request_sample_fmt", out var f) && f == "dsd";
        Par.SampleFormat = raw ? SampleFormat.Dsd : SampleFormat.Flt;
        (_toPcm, _dsd, _pcm) = raw ? ([], [], []) : (new Dsd2Pcm[_channels], new byte[_count * _channels], new float[_count]);
        for (int i = 0; i < _toPcm.Length; i++) _toPcm[i] = new();
    }

    protected override void ResetState() => _timestamps = new();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        if (pkt.Size == 1 || _count <= 0 || _channels <= 0) throw SharpFFException.InvalidData("dst: no data");
        var f = NewFrame();
        try
        {
            f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, _count, Par.SampleRate);
            int size = _count * _channels;
            var dsd = _toPcm.Length != 0 ? _dsd.AsSpan(0, size) : f.AudioData(0)[..size];
            DecodeFrame(pkt.Data, dsd);
            if (_toPcm.Length != 0) ToPcm(f.AudioData(0));
        }
        catch
        {
            Recycle(f);
            throw;
        }
        SetTiming(f, pkt);
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, pkt.Dts);
        Output(f);
    }

    private void ToPcm(Span<byte> dst)
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            _toPcm[ch].Translate(_dsd.AsSpan(ch), _channels, _pcm);
            for (int i = 0, o = 4 * ch; i < _pcm.Length; i++, o += 4 * _channels) BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(o, 4), _pcm[i]);
        }
    }

    private void DecodeFrame(ReadOnlySpan<byte> data, Span<byte> dsd)
    {
        var gb = new BitReader(data);
        if (!gb.ReadBit())
        {
            gb.Skip(1);
            if (gb.Read(6) != 0) throw SharpFFException.InvalidData("dst: reserved bits");
            var plain = data[1..Math.Min(data.Length, dsd.Length + 1)];
            plain.CopyTo(dsd);
            dsd[plain.Length..].Fill(Silence);
            return;
        }
        if (!gb.ReadBit()) throw SharpFFException.NotSupported("Not Same Segmentation");
        if (!gb.ReadBit()) throw SharpFFException.NotSupported("Not Same Segmentation For All Channels");
        if (!gb.ReadBit()) throw SharpFFException.NotSupported("Not End Of Channel Segmentation");

        Span<int> filter = stackalloc int[MaxChannels], set = stackalloc int[MaxChannels];
        bool same = gb.ReadBit();
        _filters.Count = ReadMap(ref gb, filter[.._channels]);
        if (same)
        {
            _probabilities.Count = _filters.Count;
            filter.CopyTo(set);
        }
        else _probabilities.Count = ReadMap(ref gb, set[.._channels]);

        Span<bool> half = stackalloc bool[MaxChannels];
        for (int i = 0; i < _channels; i++) half[i] = gb.ReadBit();
        ReadTable(ref gb, _filters, FilterPrediction, lengthBits: 7, bits: 9, signed: true, offset: 0);
        ReadTable(ref gb, _probabilities, ProbabilityPrediction, lengthBits: 6, bits: 7, signed: false, offset: 1);
        for (int i = 0; i < _channels; i++)
            _state[i] = new()
            {
                Plain = half[i] ? _filters.Lengths[filter[i]] : 0, Filter = filter[i],
                Probabilities = set[i] * DstSamples.Taps, LastProbability = _probabilities.Lengths[set[i]] - 1,
            };

        if (gb.ReadBit()) throw SharpFFException.InvalidData("dst: reserved bit");
        uint a = 4095, c = gb.Read(12);
        for (int i = 0; i < _filters.Count; i++)
            if (!_samples.SetFilter(i, _filters.Of(i)[.._filters.Lengths[i]])) throw SharpFFException.InvalidData("dst: filter too large");
        SkipFirstBit(ref gb, ref a, ref c, ReverseBits7(_filters.Values[0]) + 1);
        _samples.Decode(dsd, _state, _probabilities.Values, data, gb.Position, a, c);
    }

    /// <summary>read_map: which table every channel uses. Returns the number of tables.</summary>
    private static int ReadMap(ref BitReader gb, scoped Span<int> map)
    {
        int count = 1;
        map.Clear();
        if (gb.ReadBit()) return count;
        for (int i = 1; i < map.Length; i++)
        {
            map[i] = (int)gb.Read(BitOperations.Log2((uint)count) + 1);
            if (map[i] > count) throw SharpFFException.InvalidData("dst: bad map");
            if (map[i] == count) count++;
        }
        return count;
    }

    private static void ReadTable(ref BitReader gb, Table table, ReadOnlySpan<sbyte> prediction, int lengthBits, int bits, bool signed, int offset)
    {
        for (int i = 0; i < table.Count; i++)
        {
            int length = table.Lengths[i] = (int)gb.Read(lengthBits) + 1;
            var values = table.Of(i);
            int order = length;
            bool coded = gb.ReadBit();
            if (coded && (order = (int)gb.Read(2) + 1) == 4) throw SharpFFException.InvalidData("dst: bad prediction");
            for (int k = 0; k < order; k++) values[k] = (signed ? gb.ReadSigned(bits) : (int)gb.Read(bits)) + offset;
            if (!coded) continue;

            var weights = prediction.Slice(3 * (order - 1), order);
            int lowBits = (int)gb.Read(3);
            for (int k = order; k < length; k++)
            {
                int x = 0;
                for (int j = 0; j < weights.Length; j++) x += weights[j] * values[k - j - 1];
                int v = ReadSignedRice(ref gb, lowBits);
                v = x >= 0 ? v - (x + 4) / 8 : v + (3 - x) / 8;
                if (!signed && (v < offset || v >= offset + (1 << bits))) throw SharpFFException.InvalidData("dst: bad probability");
                values[k] = v;
            }
        }
    }

    /// <summary>get_sr_golomb_dst with get_ur_golomb_jpegls: a unary count of zeros, k bits and a sign.</summary>
    private static int ReadSignedRice(ref BitReader gb, int k)
    {
        int v = -1, zeros = 0, limit = gb.BitsLeft;
        while (zeros < limit && gb.Peek(1) == 0)
        {
            zeros++;
            gb.SkipUnchecked(1);
        }
        gb.Skip(1);
        if (zeros < limit - 1) v = (int)gb.Read(k) + (zeros << k);
        return v != 0 && gb.ReadBit() ? -v : v;
    }

    /// <summary>ac_get for the bit before the samples, which has no use.</summary>
    private static void SkipFirstBit(ref BitReader gb, ref uint a, ref uint c, int probability)
    {
        uint q = (a >> 8 | a >> 7 & 1) * (uint)probability, rest = a - q;
        if (c < rest) a = rest;
        else (a, c) = (q, c - rest);
        if (a >= 2048) return;
        int n = 11 - BitOperations.Log2(a);
        a <<= n;
        c = c << n | gb.Read(n);
    }

    private static int ReverseBits7(int v)
    {
        int r = 0;
        for (int i = 0; i < 7; i++) r = r << 1 | v >> i & 1;
        return r;
    }
}
