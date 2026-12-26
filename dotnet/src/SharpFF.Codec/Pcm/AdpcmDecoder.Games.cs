// Port of libavcodec/adpcm.c (LGPL-2.1-or-later): variants of games.
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

public sealed partial class AdpcmDecoder
{
    /// <summary>Sound Blaster Pro: a packet with the two raw first samples has been seen.</summary>
    private bool _started;

    private int VqaVersion => Par.ExtraData is { Length: >= 2 } x ? BinaryPrimitives.ReadUInt16LittleEndian(x) : 0;

    private void ResetGameState()
    {
        _started = false;
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (_id == CodecId.Adpcm_ima_apc && x.Length >= 8)
        {
            _status[0].Predictor = Predictor(x);
            _status[1].Predictor = Predictor(x[4..]);
        }
        else if (_id == CodecId.Adpcm_ima_apm && x.Length >= 28)
        {
            (_status[0].Predictor, _status[0].State) = (Predictor(x[16..]), State(x[20..]));
            (_status[1].Predictor, _status[1].State) = (Predictor(x[4..]), State(x[8..]));
        }

        static int Predictor(ReadOnlySpan<byte> x) => Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(x), -1 << 18, (1 << 18) - 1);
        static int State(ReadOnlySpan<byte> x) => Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(x), 0, 88) << ImaTable.Shift;
    }

    /// <summary>Each channel in one piece, low nibble first.</summary>
    private int ImaPlanes(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        int bytes = n / 2;
        for (int c = 0; c < _channels; c++)
        {
            var plane = d.Slice(c * n, n);
            ImaLowFirst(ref _status[c], _table, b.Slice(c * bytes, bytes), plane);
            plane[(2 * bytes)..].Clear(); // of an odd number of bytes; C leaves it as it was
        }
        return bytes * _channels;
    }

    /// <summary>Interleaved samples from bytes that take turns between the channels, with two codes of one channel each.</summary>
    private int ImaBytePerChannel(ReadOnlySpan<byte> b, Span<short> d, int n, bool highFirst)
    {
        int ch = _channels, bytes = n / 2 * ch, first = highFirst ? 4 : 0, second = 4 - first;
        int[] diff = _table.Diff;
        short[] next = _table.Next;
        b = b[..bytes];
        for (int c = 0; c < ch; c++)
        {
            int p = _status[c].Predictor, state = _status[c].State;
            for (int i = c, o = c; i < b.Length; i += ch, o += 2 * ch)
            {
                int v = b[i], e = (state | v >> first & 15) & ImaTable.Mask;
                p = Clip16(p + diff[e]);
                state = next[e];
                d[o] = (short)p;
                e = (state | v >> second & 15) & ImaTable.Mask;
                p = Clip16(p + diff[e]);
                state = next[e];
                d[o + ch] = (short)p;
            }
            (_status[c].Predictor, _status[c].State) = (p, state);
        }
        d[(2 * bytes)..].Clear();
        return bytes;
    }

    // ---------------------------------------------------------------- Sound Blaster Pro

    /// <summary>
    /// adpcm_sbpro_expand_nibble multiplied out: entry step * 16 + code has the change of the predictor times 256 plus the next step times 16.
    /// </summary>
    private static readonly int[] s_sbpro2 = SoundBlasterTable(2, 2), s_sbpro3 = SoundBlasterTable(3, 0), s_sbpro3Last = SoundBlasterTable(2, 0),
        s_sbpro4 = SoundBlasterTable(4, 0);

    private static int[] SoundBlasterTable(int bits, int shift)
    {
        var t = new int[64];
        int sign = 1 << bits - 1;
        for (int step = 0; step < 4; step++)
            for (int code = 0; code < 2 * sign; code++)
            {
                int delta = code & sign - 1, diff = delta << 7 + step + shift, next = step;
                if (delta >= 2 * bits - 3 && step < 3) next++;
                else if (delta == 0 && step > 0) next--;
                t[step << 4 | code] = ((code & sign) != 0 ? -diff : diff) * 256 + (next << 4);
            }
        return t;
    }

    /// <summary>The first packet starts with a raw sample per channel.</summary>
    private int CountSoundBlaster(int size, int samplesPerByte)
    {
        if (_started) return size * samplesPerByte / _channels;
        return size < _channels ? 0 : 1 + (size - _channels) * samplesPerByte / _channels;
    }

    private int DecodeSoundBlaster(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        int ch = _channels, raw = 0;
        if (!_started)
        {
            for (; raw < ch; raw++) d[raw] = (short)(128 * (b[raw] - 0x80));
            _started = true;
            d = d[ch..];
            b = b[ch..];
        }
        (int perByte, var table) = _id switch { CodecId.Adpcm_sbpro_2 => (4, s_sbpro2), CodecId.Adpcm_sbpro_3 => (3, s_sbpro3), _ => (2, s_sbpro4) };
        b = b[..(d.Length / perByte)];
        d[(b.Length * perByte)..].Clear();
        // with three codes per byte, both channels share a state, as in C
        if (perByte == 3) SoundBlaster3(ref _status[0], b, d);
        else if (ch == 1) SoundBlaster(ref _status[0], table, b, d, 8 / perByte);
        else SoundBlasterStereo(ref _status[0], ref _status[1], table, b, d, 8 / perByte);
        return raw + b.Length;
    }

    private const int SbMin = -16384, SbMax = 16256;

    private static void SoundBlaster(ref Status s, int[] table, ReadOnlySpan<byte> b, Span<short> d, int bits)
    {
        ReadOnlySpan<int> t = table.AsSpan(0, 64);
        int p = s.Predictor, step = s.Step, o = 0;
        if (bits == 2)
        {
            d = d[..(4 * b.Length)];
            for (int i = 0; i < b.Length; i++, o += 4)
            {
                int v = b[i], e = t[(step | v >> 6) & 63];
                var four = d.Slice(o, 4);
                p = Math.Clamp(p + (e >> 8), SbMin, SbMax);
                four[0] = (short)p;
                e = t[(e | v >> 4 & 3) & 63];
                p = Math.Clamp(p + (e >> 8), SbMin, SbMax);
                four[1] = (short)p;
                e = t[(e | v >> 2 & 3) & 63];
                p = Math.Clamp(p + (e >> 8), SbMin, SbMax);
                four[2] = (short)p;
                step = t[(e | v & 3) & 63];
                p = Math.Clamp(p + (step >> 8), SbMin, SbMax);
                four[3] = (short)p;
            }
        }
        else
        {
            d = d[..(2 * b.Length)];
            for (int i = 0; i < b.Length; i++, o += 2)
            {
                int v = b[i], e = t[(step | v >> 4) & 63];
                p = Math.Clamp(p + (e >> 8), SbMin, SbMax);
                d[o] = (short)p;
                step = t[(e | v & 15) & 63];
                p = Math.Clamp(p + (step >> 8), SbMin, SbMax);
                d[o + 1] = (short)p;
            }
        }
        (s.Predictor, s.Step) = (p, step & 0x30);
    }

    private static void SoundBlasterStereo(ref Status s0, ref Status s1, int[] table, ReadOnlySpan<byte> b, Span<short> d, int bits)
    {
        ReadOnlySpan<int> t = table.AsSpan(0, 64);
        int p0 = s0.Predictor, p1 = s1.Predictor, step0 = s0.Step, step1 = s1.Step, mask = (1 << bits) - 1, o = 0;
        for (int i = 0; i < b.Length; i++)
            for (int shift = 8 - bits; shift > 0; shift -= 2 * bits, o += 2)
            {
                int v = b[i];
                step0 = t[(step0 | v >> shift & mask) & 63];
                step1 = t[(step1 | v >> shift - bits & mask) & 63];
                p0 = Math.Clamp(p0 + (step0 >> 8), SbMin, SbMax);
                p1 = Math.Clamp(p1 + (step1 >> 8), SbMin, SbMax);
                d[o] = (short)p0;
                d[o + 1] = (short)p1;
            }
        (s0.Predictor, s0.Step, s1.Predictor, s1.Step) = (p0, step0 & 0x30, p1, step1 & 0x30);
    }

    private static void SoundBlaster3(ref Status s, ReadOnlySpan<byte> b, Span<short> d)
    {
        ReadOnlySpan<int> t = s_sbpro3.AsSpan(0, 64), last = s_sbpro3Last.AsSpan(0, 64);
        int p = s.Predictor, step = s.Step;
        for (int i = 0, o = 0; i < b.Length; i++, o += 3)
        {
            int v = b[i], e = t[(step | v >> 5) & 63];
            d[o] = (short)(p = Math.Clamp(p + (e >> 8), SbMin, SbMax));
            e = t[(e | v >> 2 & 7) & 63];
            d[o + 1] = (short)(p = Math.Clamp(p + (e >> 8), SbMin, SbMax));
            step = last[(e | v & 3) & 63];
            d[o + 2] = (short)(p = Math.Clamp(p + (step >> 8), SbMin, SbMax));
        }
        (s.Predictor, s.Step) = (p, step & 0x30);
    }

    // ---------------------------------------------------------------- Nintendo

    /// <summary>Blocks of 9 bytes for 16 samples: exponent and filter, then the codes.</summary>
    private int DecodeAfc(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        // the first byte of the extradata is the number of samples before the other channel follows
        int run = Par.ExtraData is [> 0 and var x] ? x : n, blocks = run / 16;
        if (run != 16 && run != n) d.Clear(); // the runs overlap in C, which leaves holes
        for (int m = 0, pos = 0; m < n / run; m++)
            for (int c = 0; c < _channels; c++, pos += 9 * blocks)
                AfcBlocks(ref _status[c], b.Slice(pos, 9 * blocks), d.Slice(c * n + 16 * m, 16 * blocks));
        return b.Length;
    }

    private static void AfcBlocks(ref Status s, ReadOnlySpan<byte> b, Span<short> d)
    {
        int prev1 = s.Sample1, prev2 = s.Sample2;
        for (; b.Length >= 9 && d.Length >= 16; b = b[9..], d = d[16..])
        {
            int scale = b[0] >> 4, factor1 = AdpcmTables.AfcCoeff1[b[0] & 15], factor2 = AdpcmTables.AfcCoeff2[b[0] & 15];
            var codes = b.Slice(1, 8);
            var block = d[..16];
            for (int i = 0; i < codes.Length; i++)
            {
                int v = codes[i];
                int s0 = Clip16((prev1 * factor1 + prev2 * factor2 >> 11) + (v << 24 >> 28 << scale));
                prev2 = Clip16((s0 * factor1 + prev1 * factor2 >> 11) + (v << 28 >> 28 << scale));
                block[2 * i] = (short)s0;
                block[2 * i + 1] = (short)prev2;
                (prev1, prev2) = (prev2, s0);
            }
        }
        (s.Sample1, s.Sample2) = (prev1, prev2);
    }

    /// <summary>GameCube disc streams: 32 bytes for 28 samples of two channels, the left one in the low nibbles.</summary>
    private int DecodeDtk(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        for (int c = 0; c < 2; c++)
        {
            ref var s = ref _status[c];
            int s1 = s.Sample1, s2 = s.Sample2, up = c == 0 ? 28 : 24;
            var plane = d.Slice(c * n, n);
            for (int block = 0; block < n / 28; block++)
            {
                var src = b.Slice(32 * block, 32);
                var dst = plane.Slice(28 * block, 28);
                int header = src[c], shift = header & 15;
                (int factor1, int factor2) = (header >> 4) switch { 1 => (0x3c, 0), 2 => (0x73, -0x34), 3 => (0x62, -0x37), _ => (0, 0) };
                src = src.Slice(4, 28);
                for (int i = 0; i < dst.Length && i < src.Length; i++)
                {
                    int prev = Math.Clamp(s1 * factor1 + s2 * factor2 + 0x20 >> 6, -1 << 21, (1 << 21) - 1);
                    s2 = s1;
                    s1 = (src[i] << up >> 28 << 12 >> shift) * 64 + prev; // keeps 6 bits more than the output
                    dst[i] = (short)Clip16(s1 >> 6);
                }
            }
            (s.Sample1, s.Sample2) = (s1, s2);
        }
        return n / 28 * 32;
    }
}
