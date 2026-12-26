// Port of the DSD part of libavcodec/wavpack.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>Unpacks one DSD block to interleaved bytes. right is empty for mono data.</summary>
internal sealed class WavPackDsd
{
    private const int Bins = 256, Up = 0x010000fe, Down = 0x00010000, DecayShift = 8, Precision = 20, PrecisionUse = 12, MaxHistoryBins = 32, MaxBinBytes = 1280;

    private readonly int[] _table = new int[Bins];
    private readonly byte[] _lookup = new byte[MaxHistoryBins * MaxBinBytes], _probabilities = new byte[MaxHistoryBins * 256];
    private readonly ushort[] _summed = new ushort[MaxHistoryBins * 256];
    private readonly int[] _lookupStart = new int[MaxHistoryBins];

    private struct Filters { public int Value, F0, F1, F2, F3, F4, F5, F6, Factor; public uint Byte; }

    /// <summary>Range coder input: low, high, value and the bytes that follow.</summary>
    private ref struct Range(ReadOnlySpan<byte> d)
    {
        public ReadOnlySpan<byte> D = d;
        public uint Low = 0, High = 0xFFFFFFFF, Value = 0;

        public byte Next()
        {
            if (D.Length == 0) return 0;
            byte b = D[0];
            D = D[1..];
            return b;
        }
        public uint Next32()
        {
            if (D.Length < 4) { D = []; return 0; }
            uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(D);
            D = D[4..];
            return v;
        }
        public readonly bool Ready => ((Low ^ High) & 0xFF000000) == 0;
        public void Normalize()
        {
            while (Ready && D.Length != 0)
            {
                Value = Value << 8 | D[0];
                D = D[1..];
                High = High << 8 | 0xFF;
                Low <<= 8;
            }
        }
    }

    public void Unpack(int mode, ReadOnlySpan<byte> data, uint crc, Span<byte> left, Span<byte> right, int samples, int stride, bool check)
    {
        uint sum = mode switch { 3 => High(data, left, right, samples, stride), 1 => Fast(data, left, right, samples, stride), _ => Copy(data, left, right, samples, stride) };
        if (sum == crc) return;
        Log.Error("CRC error");
        if (check) throw SharpFFException.InvalidData("CRC error");
        for (int i = 0; i < samples; i++)
        {
            left[i * stride] = 0x69;
            if (right.Length != 0) right[i * stride] = 0x69;
        }
    }

    private static uint Copy(ReadOnlySpan<byte> d, Span<byte> left, Span<byte> right, int samples, int stride)
    {
        bool stereo = right.Length != 0;
        if (d.Length != samples * (stereo ? 2 : 1)) throw SharpFFException.InvalidData("DSD block size mismatch");
        uint sum = 0xFFFFFFFF;
        for (int i = 0, p = 0; i < samples; i++)
        {
            sum = sum * 3 + (left[i * stride] = d[p++]);
            if (stereo) sum = sum * 3 + (right[i * stride] = d[p++]);
        }
        return sum;
    }

    private uint Fast(ReadOnlySpan<byte> data, Span<byte> left, Span<byte> right, int samples, int stride)
    {
        var rc = new Range(data);
        bool stereo = right.Length != 0;
        if (data.Length < 2 || data[0] > 5) throw SharpFFException.InvalidData("invalid DSD history bits");
        int bins = 1 << rc.Next(), max = rc.Next();
        var prob = _probabilities.AsSpan(0, bins * 256);
        if (max < 0xFF)
        {
            int o = 0;
            while (o < prob.Length && rc.D.Length != 0)
            {
                int code = rc.Next();
                if (code == 0) break;
                if (code > max)
                {
                    int n = Math.Min(code - max, prob.Length - o);
                    prob.Slice(o, n).Clear();
                    o += n;
                }
                else prob[o++] = (byte)code;
            }
            if (o < prob.Length || rc.D.Length != 0 && rc.Next() != 0) throw SharpFFException.InvalidData("invalid DSD probabilities");
        }
        else if (rc.D.Length > prob.Length)
        {
            rc.D[..prob.Length].CopyTo(prob);
            rc.D = rc.D[prob.Length..];
        }
        else throw SharpFFException.InvalidData("invalid DSD probabilities");

        int total = 0, v = 0;
        for (int p = 0; p < bins; p++)
        {
            int s = 0;
            for (int i = 0; i < 256; i++) _summed[p * 256 + i] = (ushort)(s += prob[p * 256 + i]);
            if (s == 0) continue;
            if ((total += s) > bins * MaxBinBytes) throw SharpFFException.InvalidData("invalid DSD probabilities");
            _lookupStart[p] = v;
            for (int i = 0; i < 256; i++)
            {
                int c = prob[p * 256 + i];
                _lookup.AsSpan(v, c).Fill((byte)i);
                v += c;
            }
        }
        if (rc.D.Length < 4) throw SharpFFException.InvalidData("truncated DSD block");
        rc.Value = rc.Next32();
        uint sum = 0xFFFFFFFF;
        int p0 = 0, p1 = 0, n2 = stereo ? samples * 2 : samples;
        for (int i = 0; i < n2; i++)
        {
            uint all = _summed[p0 * 256 + 255];
            if (all == 0) throw SharpFFException.InvalidData("invalid DSD data");
            uint mult = (rc.High - rc.Low) / all;
            if (mult == 0)
            {
                if (rc.D.Length >= 4) rc.Value = rc.Next32();
                (rc.Low, rc.High) = (0, 0xFFFFFFFF);
                mult = rc.High / all;
            }
            uint index = (rc.Value - rc.Low) / mult;
            if (index >= all) throw SharpFFException.InvalidData("invalid DSD data");
            int code = _lookup[_lookupStart[p0] + (int)index];
            if (code != 0) rc.Low += _summed[p0 * 256 + code - 1] * mult;
            if (!stereo) left[i * stride] = (byte)code;
            else if ((i & 1) != 0) right[(i >> 1) * stride] = (byte)code;
            else left[(i >> 1) * stride] = (byte)code;
            rc.High = rc.Low + prob[p0 * 256 + code] * mult - 1;
            sum = sum * 3 + (uint)code;
            if (!stereo) p0 = code & (bins - 1);
            else (p0, p1) = (p1, code & (bins - 1));
            rc.Normalize();
        }
        return sum;
    }

    /// <summary>init_ptable.</summary>
    private void InitTable(int rateI, int rateS)
    {
        int value = 0x808000, rate = rateI << 8;
        for (int c = (rate + 128) >> 8; c > 0; c--) value += (Down - value) >> DecayShift;
        for (int i = 0; i < Bins / 2; i++)
        {
            _table[i] = value;
            _table[Bins - 1 - i] = 0x100ffff - value;
            if (value > 0x010000)
            {
                rate += (rate * rateS + 128) >> 8;
                for (int c = (rate + 64) >> 7; c > 0; c--) value += (Down - value) >> DecayShift;
            }
        }
    }

    private uint High(ReadOnlySpan<byte> data, Span<byte> left, Span<byte> right, int samples, int stride)
    {
        bool stereo = right.Length != 0;
        if (data.Length < (stereo ? 20 : 13)) throw SharpFFException.InvalidData("truncated DSD block");
        var rc = new Range(data);
        int rateI = rc.Next(), rateS = rc.Next();
        if (rateS != 20) throw SharpFFException.InvalidData("invalid DSD rate");
        InitTable(rateI, rateS);
        Filters a = default, b = default;
        Init(ref a, ref rc);
        if (stereo) Init(ref b, ref rc);
        rc.Value = rc.Next32();
        uint sum = 0xFFFFFFFF;
        for (int i = 0; i < samples; i++)
        {
            a.Value = a.F1 - a.F5 + ((a.F6 * a.Factor) >> 2);
            if (stereo) b.Value = b.F1 - b.F5 + ((b.F6 * b.Factor) >> 2);
            for (int bit = 0; bit < 8; bit++)
            {
                Bit(ref a, ref rc, _table);
                if (stereo) Bit(ref b, ref rc, _table);
            }
            sum = sum * 3 + (left[i * stride] = (byte)a.Byte);
            a.Factor -= (a.Factor + 512) >> 10;
            if (!stereo) continue;
            sum = sum * 3 + (right[i * stride] = (byte)b.Byte);
            b.Factor -= (b.Factor + 512) >> 10;
        }
        return sum;

        static void Init(ref Filters f, ref Range rc)
        {
            f.F1 = rc.Next() << (Precision - 8);
            f.F2 = rc.Next() << (Precision - 8);
            f.F3 = rc.Next() << (Precision - 8);
            f.F4 = rc.Next() << (Precision - 8);
            f.F5 = rc.Next() << (Precision - 8);
            f.Factor = (short)(rc.Next() | rc.Next() << 8);
        }
    }

    private static void Bit(ref Filters s, ref Range rc, int[] table)
    {
        ref int pp = ref table[(s.Value >> (Precision - PrecisionUse)) & (Bins - 1)];
        uint split = rc.Low + ((rc.High - rc.Low) >> 8) * (uint)(pp >> 16);
        if (rc.Value <= split)
        {
            rc.High = split;
            pp += (Up - pp) >> DecayShift;
            s.F0 = -1;
        }
        else
        {
            rc.Low = split + 1;
            pp += (Down - pp) >> DecayShift;
            s.F0 = 0;
        }
        if (rc.Ready)
        {
            if (rc.D.Length == 0) throw SharpFFException.InvalidData("truncated DSD block");
            rc.Normalize();
        }
        int f0 = s.F0, f6 = s.F6, v = s.Value + f6 * 8;
        s.Byte = s.Byte << 1 | (uint)(f0 & 1);
        s.Factor += (((v ^ f0) >> 31) | 1) & ((v ^ (v - f6 * 16)) >> 31);
        s.F1 += ((f0 & 1 << Precision) - s.F1) >> 6;
        s.F2 += ((f0 & 1 << Precision) - s.F2) >> 4;
        s.F3 += (s.F2 - s.F3) >> 4;
        s.F4 += (s.F3 - s.F4) >> 4;
        v = (s.F4 - s.F5) >> 4;
        s.F5 += v;
        s.F6 = f6 + ((v - f6) >> 3);
        s.Value = s.F1 - s.F5 + ((s.F6 * s.Factor) >> 2);
    }
}
