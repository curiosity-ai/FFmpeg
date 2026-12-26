// Port of the inner loops of libavcodec/ac3enc.c and ac3enc_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Ac3;

namespace SharpFF.Codec.CPort;

internal partial class Ac3EncFixed
{
    /// <summary>mecc.sad[0] of 16 lines of 16 bytes.</summary>
    private static int c2cs_sad16(PU8 a, PU8 b) => Ac3EncDsp.Sad256(a.Bytes(256), b.Bytes(256));

    /// <summary>apply_channel_coupling: adds the coefficients of a channel to the coupling channel; whole groups of 32.</summary>
    private static void c2cs_add(PS32 dst, PS32 src, int n)
    {
        for (int i = 0; i < n; i += 8) Store(dst, i, Load(dst, i) + Load(src, i));
    }

    /// <summary>ac3_apply_rematrixing: half the sum and half the difference of two channels.</summary>
    private static void c2cs_rematrix(PS32 left, PS32 right, int start, int end)
    {
        int i = start;
        for (; i <= end - 8; i += 8)
        {
            Vector256<int> l = Load(left, i), r = Load(right, i);
            Store(left, i, l + r >> 1);
            Store(right, i, l - r >> 1);
        }
        for (; i < end; i++) (left[i], right[i]) = (left[i] + right[i] >> 1, left[i] - right[i] >> 1);
    }

    private static int Symmetric(int c, int e, int levels) => (levels * c >> 24 - e) + levels >> 1;
    private static int Asymmetric(int c, int e, int bits) => Math.Min((c << e >> 24 - bits) + 1 >> 1, (1 << bits - 1) - 1);

    /// <summary>
    /// Quantizes mantissas. Those of 3, 5 and 11 levels go into groups of 3, 3 and 2: the first place gets the number of the group,
    /// which may begin in the channel before, and the others 128.
    /// </summary>
    private static void quantize_mantissas_blk_ch(AC3Mant s, PS32 fixed_coef, PU8 exp, PU8 bap, PS16 qmant, int start_freq, int end_freq)
    {
        int n = end_freq - start_freq;
        if (n <= 0) return;
        ReadOnlySpan<byte> coefs = fixed_coef.A.AsSpan(fixed_coef.O + 4 * start_freq, 4 * n);
        ReadOnlySpan<byte> exps = (exp + start_freq).Bytes(n), baps = (bap + start_freq).Bytes(n);
        // All channels are in one array
        Span<byte> all = qmant.A;
        int at = qmant.O + 2 * start_freq;
        int count1 = s.mant1_cnt, count2 = s.mant2_cnt, count4 = s.mant4_cnt, group1 = s.qmant1_ptr.O, group2 = s.qmant2_ptr.O, group4 = s.qmant4_ptr.O;
        for (int i = 0; i < exps.Length && i < baps.Length; i++, at += 2)
        {
            int c = BinaryPrimitives.ReadInt32LittleEndian(coefs.Slice(4 * i, 4)), e = exps[i], v = baps[i];
            switch (v)
            {
                case 0: break;
                case 1:
                    v = Symmetric(c, e, 3);
                    if (count1 == 0) (group1, count1, v) = (at, 1, 9 * v);
                    else
                    {
                        AddTo(all, group1, count1 == 1 ? 3 * v : v);
                        (count1, v) = (count1 == 1 ? 2 : 0, 128);
                    }
                    break;
                case 2:
                    v = Symmetric(c, e, 5);
                    if (count2 == 0) (group2, count2, v) = (at, 1, 25 * v);
                    else
                    {
                        AddTo(all, group2, count2 == 1 ? 5 * v : v);
                        (count2, v) = (count2 == 1 ? 2 : 0, 128);
                    }
                    break;
                case 3: v = Symmetric(c, e, 7); break;
                case 4:
                    v = Symmetric(c, e, 11);
                    if (count4 == 0) (group4, count4, v) = (at, 1, 11 * v);
                    else
                    {
                        AddTo(all, group4, v);
                        (count4, v) = (0, 128);
                    }
                    break;
                case 5: v = Symmetric(c, e, 15); break;
                case 14: v = Asymmetric(c, e, 14); break;
                case 15: v = Asymmetric(c, e, 16); break;
                default: v = Asymmetric(c, e, v - 1); break;
            }
            BinaryPrimitives.WriteInt16LittleEndian(all.Slice(at, 2), (short)v);
        }
        (s.mant1_cnt, s.mant2_cnt, s.mant4_cnt) = (count1, count2, count4);
        s.qmant1_ptr = s.qmant2_ptr = s.qmant4_ptr = qmant;
        (s.qmant1_ptr.O, s.qmant2_ptr.O, s.qmant4_ptr.O) = (group1, group2, group4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddTo(Span<byte> values, int at, int v)
    {
        var place = values.Slice(at, 2);
        BinaryPrimitives.WriteInt16LittleEndian(place, (short)(BinaryPrimitives.ReadInt16LittleEndian(place) + v));
    }

    /// <summary>Bits of a mantissa, or of a group that starts there.</summary>
    private static ReadOnlySpan<byte> MantissaBits => [0, 5, 7, 3, 7, 4, 5, 6, 7, 8, 9, 10, 11, 12, 14, 16];

    /// <summary>
    /// output_audio_block: the mantissas of a channel. No branch depends on them: values without a code, which are those of bap 0
    /// and the later ones of a group, take no bits.
    /// </summary>
    private static void c2cs_put_mantissas(PutBitContext pb, PS16 qmant, PU8 bap, int n)
    {
        if (n <= 0) return;
        ReadOnlySpan<byte> q = qmant.Shorts16(n), b = bap.Bytes(n), table = MantissaBits;
        ulong buffer = pb.bit_buf;
        int left = pb.bit_left, position = pb.buf_ptr.O;
        Span<byte> output = pb.buf_ptr.A.AsSpan(0, pb.buf_end.O);
        for (int i = 0; i < b.Length; i++)
        {
            int kind = b[i] & 15, v = q.S(i);
            // 0x16: the kinds 1, 2 and 4, whose value is 128 if it is not the first of its group
            int later = (v ^ 128) - 1 >> 31 & -(0x16 >> kind & 1), bits = table[kind] & ~later;
            ulong code = (ulong)v & (1UL << bits) - 1;
            if (bits < left)
            {
                buffer = buffer << bits | code;
                left -= bits;
                continue;
            }
            // As put_bits, which keeps old bits above the new ones
            ulong full = left == 64 ? 0 : buffer << left;
            full |= code >> bits - left;
            if (output.Length - position >= 8)
            {
                BinaryPrimitives.WriteUInt64BigEndian(output.Slice(position, 8), full);
                position += 8;
            }
            left += 64 - bits;
            buffer = code;
        }
        (pb.bit_buf, pb.bit_left, pb.buf_ptr.O) = (buffer, left, position);
    }
}
