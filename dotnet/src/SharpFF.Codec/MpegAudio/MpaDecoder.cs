// Port of libavcodec/mpegaudiodec_template.c, float build (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.MpegAudio;

/// <summary>MPADecodeContext: one MPEG audio layer I/II/III bitstream with one or two channels.</summary>
internal sealed partial class MpaDecoder
{
    public ErrorDetection Detect { get; init; }
    private const int HeaderSize = 4, BackstepSize = 512, LastBufSize = 2 * BackstepSize + 24, SbLimit = 32;

    private sealed class Granule
    {
        public byte Scfsi, BlockType;
        public bool SwitchPoint, ScalefacScale, Preflag;
        public int Part23Length, BigValues, GlobalGain, ScalefacCompress, Count1Table, ShortStart, LongEnd;
        public readonly int[] TableSelect = new int[3], SubblockGain = new int[3], RegionSize = new int[3];
        public readonly byte[] ScaleFactors = new byte[40];
        public ulong IsIllegal;
        /// <summary>576 samples and room for the vectorised loops to read past the end.</summary>
        public readonly float[] Hybrid = new float[576 + 16];
        /// <summary>The same in the fixed-point decoder.</summary>
        public int[] HybridInt = [];
    }

    /// <summary>The two bit readers of the context: Gb reads last_buf until its end, then the packet (In).</summary>
    private ref struct Bits
    {
        public BitReader Gb, In;
        public bool HasIn;
        public int Extra;
    }

    public MpaHeader Hdr;
    public bool AduMode;
    private readonly byte[] _lastBuf = new byte[LastBufSize + FFConst.InputPadding];
    private int _lastBufSize;
    private readonly Granule[] _granules = [new(), new(), new(), new()]; // [channel * 2 + granule]
    private readonly float[][] _synth = [new float[MpaDsp.SynthSize], new float[MpaDsp.SynthSize]];
    private readonly float[][] _sb = [new float[36 * 32], new float[36 * 32]];
    /// <summary>Layer I and II samples, 23 fractional bits.</summary>
    private readonly int[][] _sbInt = [new int[36 * 32], new int[36 * 32]];
    private readonly int[][]? _synthInt, _overlapInt;
    private readonly bool _fixed;
    private int _ditherState;
    private readonly int[] _mult;
    private readonly float[][] _overlap = [new float[18 * 32], new float[18 * 32]];
    private readonly short[] _exponents = new short[576];
    private readonly byte[] _alloc = new byte[64], _scaleCode = new byte[64], _scale = new byte[64 * 3];

    /// <param name="fixedPoint">Integers as in the fixed-point decoder, see <see cref="SynthesizeFixed"/>.</param>
    public MpaDecoder(bool fixedPoint)
    {
        _mult = fixedPoint ? MpaCommon.ScaleFactorMultFixed : MpaCommon.ScaleFactorMult;
        _fixed = fixedPoint;
        if (!fixedPoint) return;
        _synthInt = [new int[MpaDsp.SynthSize], new int[MpaDsp.SynthSize]];
        _overlapInt = [new int[18 * 32], new int[18 * 32]];
        foreach (var g in _granules) g.HybridInt = new int[576 + 16];
    }

    public void Flush()
    {
        _ditherState = 0;
        if (_synthInt is not null)
            foreach (var a in _synthInt) a.AsSpan().Clear();
        if (_overlapInt is not null)
            foreach (var a in _overlapInt) a.AsSpan().Clear();
        foreach (var a in _synth) a.AsSpan().Clear();
        foreach (var a in _overlap) a.AsSpan().Clear();
        _lastBufSize = 0;
    }

    private static void SkipLong(ref BitReader br, int n) => br.Seek(Math.Clamp(br.Position + n, 0, br.SizeInBits + 8));

    // ---------------------------------------------------------------- layer I / II

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int L1Unscale(int n, int mant, int scaleFactor)
    {
        int shift = scaleFactor / 3, mod = scaleFactor - 3 * shift;
        long val = Math.BigMul(mant + (-1 << n) + 1, _mult[(n - 1) * 3 + mod]);
        shift += n;
        return (int)((val + (1L << (shift - 1))) >> shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int L2UnscaleGroup(int steps, int mant, int scaleFactor)
    {
        int shift = scaleFactor / 3, mod = scaleFactor - 3 * shift;
        int val = (mant - (steps >> 1)) * MpaCommon.ScaleFactorMult2[(steps >> 2) * 3 + mod];
        return shift > 0 ? (val + (1 << (shift - 1))) >> shift : val;
    }

    /// <summary>handle_crc: bits is the size of the protected part behind the header; false if the frame must be refused.</summary>
    private bool CheckCrc(ReadOnlySpan<byte> payload, int bits)
    {
        if (!Hdr.ErrorProtection || (Detect & ErrorDetection.CrcCheck) == 0) return true;
        int bytes = bits >> 3, rest = bits & 7;
        uint crc = Crc.Crc16Ansi.Update(0xFFFF, _header.AsSpan(2, 2));
        crc = Crc.Crc16Ansi.Update(crc, payload.Slice(2, bytes));
        Span<byte> tail = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tail, ((payload[2 + bytes] & (0xFF00u >> rest)) << 24) + (uint)((payload[0] << 24 | payload[1] << 16) >>> rest));
        if (Crc.Crc16Ansi.Update(crc, tail[..3]) is not 0 and var bad)
        {
            Log.Error($"CRC mismatch {bad:X}!");
            return (Detect & ErrorDetection.Explode) == 0;
        }
        return true;
    }

    private readonly byte[] _header = new byte[HeaderSize];

    /// <summary>The checked bit reader of C never gets further than 8 bits behind the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Clamp(ref BitReader br)
    {
        if (br.BitsLeft < -8) br.Seek(br.SizeInBits + 8);
    }

    /// <summary>get_bits with the clamp.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadClamped(ref BitReader br, int n)
    {
        uint r = br.Read(n);
        Clamp(ref br);
        return r;
    }

    private int Layer1(ref BitReader br)
    {
        int channels = Hdr.Channels, bound = Hdr.Mode == MpaHeader.JointStereo ? (Hdr.ModeExt + 1) * 4 : SbLimit;
        for (int i = 0; i < bound; i++)
            for (int ch = 0; ch < channels; ch++) _alloc[ch * 32 + i] = (byte)br.Read(4);
        for (int i = bound; i < SbLimit; i++) _alloc[i] = (byte)br.Read(4);
        for (int i = 0; i < bound; i++)
            for (int ch = 0; ch < channels; ch++)
                if (_alloc[ch * 32 + i] != 0) _scale[ch * 32 + i] = (byte)br.Read(6);
        for (int i = bound; i < SbLimit; i++)
            if (_alloc[i] != 0)
            {
                _scale[i] = (byte)br.Read(6);
                _scale[32 + i] = (byte)br.Read(6);
            }
        for (int j = 0; j < 12; j++)
        {
            for (int i = 0; i < bound; i++)
                for (int ch = 0; ch < channels; ch++)
                {
                    int n = _alloc[ch * 32 + i];
                    _sbInt[ch][j * 32 + i] = n != 0 ? L1Unscale(n, (int)br.Read(n + 1), _scale[ch * 32 + i]) : 0;
                }
            for (int i = bound; i < SbLimit; i++)
            {
                int n = _alloc[i], mant = n != 0 ? (int)br.Read(n + 1) : 0;
                _sbInt[0][j * 32 + i] = n != 0 ? L1Unscale(n, mant, _scale[i]) : 0;
                _sbInt[1][j * 32 + i] = n != 0 ? L1Unscale(n, mant, _scale[32 + i]) : 0;
            }
        }
        return 12;
    }

    private int Layer2(ref BitReader br, ReadOnlySpan<byte> payload)
    {
        int channels = Hdr.Channels;
        int table = MpaHeader.Layer2Table(Hdr.BitRate / 1000, channels, Hdr.SampleRate, Hdr.Lsf);
        int sblimit = MpaTables.SbLimitTable[table];
        var allocTable = MpaCommon.AllocTable(table);
        int bound = Hdr.Mode == MpaHeader.JointStereo ? Math.Min((Hdr.ModeExt + 1) * 4, sblimit) : sblimit;

        for (int i = 0, j = 0; i < sblimit; i++)
        {
            int bits = allocTable[j];
            if (i < bound)
                for (int ch = 0; ch < channels; ch++) _alloc[ch * 32 + i] = (byte)br.Read(bits);
            else _alloc[i] = _alloc[32 + i] = (byte)br.Read(bits);
            j += 1 << bits;
        }
        for (int i = 0; i < sblimit; i++)
            for (int ch = 0; ch < channels; ch++)
                if (_alloc[ch * 32 + i] != 0) _scaleCode[ch * 32 + i] = (byte)br.Read(2);
        if (!CheckCrc(payload, br.Position - 16)) return -1;
        for (int i = 0; i < sblimit; i++)
            for (int ch = 0; ch < channels; ch++)
            {
                if (_alloc[ch * 32 + i] == 0) continue;
                var sf = _scale.AsSpan((ch * 32 + i) * 3, 3);
                sf[0] = (byte)br.Read(6);
                switch (_scaleCode[ch * 32 + i])
                {
                    case 0: sf[1] = (byte)br.Read(6); sf[2] = (byte)br.Read(6); break;
                    case 2: sf[1] = sf[2] = sf[0]; break;
                    case 1: sf[2] = (byte)br.Read(6); sf[1] = sf[0]; break;
                    default: sf[1] = sf[2] = (byte)br.Read(6); break;
                }
            }

        for (int ch = 0; ch < channels; ch++) _sbInt[ch].AsSpan().Clear();
        for (int l = 0; l < 36; l += 3)
        {
            int k = l / 12;
            for (int i = 0, j = 0; i < sblimit; i++)
            {
                int allocBits = allocTable[j];
                bool joint = i >= bound;
                for (int ch = 0; ch < (joint ? 1 : channels); ch++)
                {
                    int b = _alloc[ch * 32 + i];
                    if (b == 0) continue;
                    int scale = _scale[(ch * 32 + i) * 3 + k], scale1 = joint ? _scale[(32 + i) * 3 + k] : 0;
                    int qindex = allocTable[j + b], bits = MpaTables.QuantBits[qindex], at = l * 32 + i;
                    if (bits < 0)
                    {
                        int v = (int)br.Read(-bits), steps = MpaTables.QuantSteps[qindex];
                        for (int m = 0; m < 3; m++, at += 32)
                        {
                            int mant = m == 2 ? v : v % steps;
                            v /= steps;
                            _sbInt[ch][at] = L2UnscaleGroup(steps, mant, scale);
                            if (joint) _sbInt[1][at] = L2UnscaleGroup(steps, mant, scale1);
                        }
                    }
                    else
                    {
                        for (int m = 0; m < 3; m++, at += 32)
                        {
                            int mant = (int)br.Read(bits);
                            _sbInt[ch][at] = L1Unscale(bits - 1, mant, scale);
                            if (joint) _sbInt[1][at] = L1Unscale(bits - 1, mant, scale1);
                        }
                    }
                }
                j += 1 << allocBits;
            }
        }
        return 36;
    }

    // ---------------------------------------------------------------- layer III

    private void InitRegions(Granule g, bool split, int ra1, int ra2)
    {
        int sri = Hdr.SampleRateIndex;
        var r = g.RegionSize;
        if (split)
        {
            if (g.BlockType == 2) r[0] = sri != 8 ? 18 : 36;
            else r[0] = sri <= 2 ? 18 : sri != 8 ? 27 : 54;
            r[1] = 288;
        }
        else
        {
            r[0] = MpaCommon.BandIndexLong[sri * 23 + ra1 + 1];
            r[1] = MpaCommon.BandIndexLong[sri * 23 + Math.Min(ra1 + ra2 + 2, 22)];
        }
        r[2] = 288;
        int j = 0;
        for (int i = 0; i < 3; i++)
        {
            int k = Math.Min(r[i], g.BigValues);
            r[i] = k - j;
            j = k;
        }
        if (g.BlockType == 2)
        {
            g.LongEnd = g.SwitchPoint ? sri <= 2 ? 8 : 6 : 0;
            g.ShortStart = g.SwitchPoint ? 3 : 0;
        }
        else (g.ShortStart, g.LongEnd) = (13, 22);
    }

    private static void LsfExpand(Span<int> slen, int sf, int n1, int n2, int n3)
    {
        slen[3] = Split(ref sf, n3);
        slen[2] = Split(ref sf, n2);
        slen[1] = Split(ref sf, n1);
        slen[0] = sf;
        static int Split(ref int sf, int n)
        {
            if (n == 0) return 0;
            int m = sf / n, r = sf - n * m;
            sf = m;
            return r;
        }
    }

    private void ExponentsFromScaleFactors(Granule g)
    {
        var exp = _exponents.AsSpan();
        int gain = g.GlobalGain - 210, shift = g.ScalefacScale ? 2 : 1, sri = Hdr.SampleRateIndex;
        ReadOnlySpan<byte> bstab = MpaTables.BandSizeLong.Slice(sri * 22, 22), pretab = MpaTables.PreTab.Slice(g.Preflag ? 22 : 0, 22);
        var sf = g.ScaleFactors;
        for (int i = 0; i < g.LongEnd; i++)
        {
            int len = bstab[i];
            exp[..len].Fill((short)(gain - ((sf[i] + pretab[i]) << shift) + 400));
            exp = exp[len..];
        }
        if (g.ShortStart >= 13) return;
        bstab = MpaTables.BandSizeShort.Slice(sri * 13, 13);
        int k = g.LongEnd;
        for (int i = g.ShortStart; i < 13; i++)
        {
            int len = bstab[i];
            for (int l = 0; l < 3; l++)
            {
                exp[..len].Fill((short)(gain - (g.SubblockGain[l] << 3) - (sf[k++] << shift) + 400));
                exp = exp[len..];
            }
        }
    }

    private static void SwitchBuffer(ref Bits b, ref int pos, ref int endPos, ref int endPos2)
    {
        if (!b.HasIn || pos < b.Gb.SizeInBits - b.Extra * 8) return;
        b.Gb = b.In;
        b.HasIn = false;
        b.Extra = 0;
        SkipLong(ref b.Gb, pos - endPos);
        endPos2 = endPos = endPos2 + b.Gb.Position - pos;
        pos = b.Gb.Position;
    }

    private static int L3Unscale(int value, int exponent)
    {
        int i = 4 * value + (exponent & 3), e = MpaCommon.Pow43Exp[i] - (exponent >> 2);
        uint m = MpaCommon.Pow43[i];
        if ((uint)e > 31) return 0;
        return (int)((m + ((1u << e) >> 1)) >> e);
    }

    /// <summary>What the values of layer III are made of: floats, or integers with 23 fractional bits.</summary>
    private interface ISample<T>
    {
        static abstract T Sign(T v, uint bit);
        static abstract T From(int v);
    }

    private readonly struct FloatSample : ISample<float>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Sign(float v, uint bit) => MpaDecoder.Sign(v, bit);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float From(int v) => v;
    }

    private readonly struct IntSample : ISample<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Sign(int v, uint bit) => (v ^ -(int)bit) + (int)bit;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int From(int v) => v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sign(float v, uint bit) => BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(v) ^ (int)(bit << 31));

    /// <summary>
    /// One pair of the big values in the last bytes of the buffer. The bit reader of C stops 8 bits behind the end, so damaged data that
    /// reads further sees the same bits again.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PairAtEnd<T, TOps>(ref BitReader br, Vlc vlc, int linbits, ReadOnlySpan<T> ev, int exponent, Span<T> dst) where T : struct where TOps : ISample<T>
    {
        static T Value(ref BitReader br, int x, int linbits, ReadOnlySpan<T> ev, int exponent)
        {
            T r;
            if (x < 15) r = TOps.Sign(ev[x], br.Read(1));
            else
            {
                x += (int)br.Read(linbits);
                Clamp(ref br);
                int v = L3Unscale(x, exponent);
                r = TOps.From(br.Read(1) != 0 ? -v : v);
            }
            Clamp(ref br);
            return r;
        }
        dst.Clear();
        int y = br.ReadVlc(vlc);
        Clamp(ref br);
        if (y == 0) return;
        int x = y >> 5, low = y & 15;
        if ((y & 16) != 0)
        {
            dst[0] = Value(ref br, x, linbits, ev, exponent);
            dst[1] = Value(ref br, low, linbits, ev, exponent);
        }
        else dst[low != 0 ? 1 : 0] = Value(ref br, x + low, linbits, ev, exponent);
    }

    private void Huffman<T, TOps>(ref Bits b, Granule g, int endPos2, Span<T> hybrid, ReadOnlySpan<T> expval, ReadOnlySpan<T> expTab) where T : struct where TOps : ISample<T>
    {
        ReadOnlySpan<short> exponents = _exponents.AsSpan(0, 576);
        hybrid = hybrid[..576];
        int s = 0;
        int endPos = Math.Min(endPos2, b.Gb.SizeInBits - b.Extra * 8);
        var br = b.Gb;

        // low frequencies (called big values)
        for (int i = 0; i < 3; i++)
        {
            int j = g.RegionSize[i];
            if (j == 0) continue;
            int k = g.TableSelect[i], l = MpaTables.HuffData[k * 2], linbits = MpaTables.HuffData[k * 2 + 1];
            if (l == 0)
            {
                hybrid.Slice(s, 2 * j).Clear();
                s += 2 * j;
                continue;
            }
            var vlc = MpaCommon.Huff[l];
            for (; j > 0; j--)
            {
                int pos = br.Position;
                if (pos >= endPos)
                {
                    b.Gb = br;
                    SwitchBuffer(ref b, ref pos, ref endPos, ref endPos2);
                    br = b.Gb;
                    if (pos >= endPos) break;
                }
                if (pos > br.SizeInBits + 8 - 48)
                {
                    PairAtEnd<T, TOps>(ref br, vlc, linbits, expval.Slice(exponents[s] * 16, 16), exponents[s], hybrid.Slice(s, 2));
                    s += 2;
                    continue;
                }
                br.Ensure(48); // code (19) + 2 * (sign + linbits)
                int y = br.ReadVlc(vlc);
                T v0 = default, v1 = default;
                if (y != 0)
                {
                    int exponent = exponents[s];
                    var ev = expval.Slice(exponent * 16, 16);
                    int x = y >> 5;
                    if ((y & 16) != 0)
                    {
                        y &= 15;
                        if (x < 15) v0 = TOps.Sign(ev[x], br.ReadUnchecked(1));
                        else
                        {
                            int v = L3Unscale(x + (int)br.ReadUnchecked(linbits), exponent);
                            v0 = TOps.From(br.ReadUnchecked(1) != 0 ? -v : v);
                        }
                        if (y < 15) v1 = TOps.Sign(ev[y], br.ReadUnchecked(1));
                        else
                        {
                            int v = L3Unscale(y + (int)br.ReadUnchecked(linbits), exponent);
                            v1 = TOps.From(br.ReadUnchecked(1) != 0 ? -v : v);
                        }
                    }
                    else
                    {
                        y &= 15;
                        x += y;
                        T r;
                        if (x < 15) r = TOps.Sign(ev[x], br.ReadUnchecked(1));
                        else
                        {
                            int v = L3Unscale(x + (int)br.ReadUnchecked(linbits), exponent);
                            r = TOps.From(br.ReadUnchecked(1) != 0 ? -v : v);
                        }
                        if (y != 0) v1 = r; else v0 = r;
                    }
                }
                hybrid[s] = v0;
                hybrid[s + 1] = v1;
                s += 2;
            }
        }

        // high frequencies
        var quad = MpaCommon.Quad[g.Count1Table];
        int lastPos = 0;
        while (s <= 572)
        {
            int pos = br.Position;
            if (pos >= endPos)
            {
                if (pos > endPos2 && lastPos != 0)
                {   // some encoders generate an incorrect size for this part. We must go back into the data
                    s -= 4;
                    SkipLong(ref br, lastPos - pos);
                    if ((Detect & (ErrorDetection.Bitstream | ErrorDetection.Compliant)) != 0) s = 0;
                    break;
                }
                b.Gb = br;
                SwitchBuffer(ref b, ref pos, ref endPos, ref endPos2);
                br = b.Gb;
                if (pos >= endPos) break;
            }
            lastPos = pos;
            int code = br.ReadVlc(quad);
            if (br.BitsLeft < 0)
            {   // behind the end: the same bits are read again
                Clamp(ref br);
                for (int i = 0; i < 4; i++)
                    hybrid[s + i] = (code & 8 >> i) != 0 ? TOps.Sign(expTab[exponents[s + i]], ReadClamped(ref br, 1)) : default;
                s += 4;
                continue;
            }
            for (int i = 0; i < 4; i++)
                hybrid[s + i] = (code & 8 >> i) != 0 ? TOps.Sign(expTab[exponents[s + i]], br.Read(1)) : default;
            s += 4;
        }
        b.Gb = br;
        int left = endPos2 - br.Position;
        if (left < 0 && (Detect & (ErrorDetection.Buffer | ErrorDetection.Compliant)) != 0 || left > 0 && (Detect & (ErrorDetection.Buffer | ErrorDetection.Aggressive)) != 0)
        {
            Log.Error($"bits_left={left}");
            s = 0;
        }
        hybrid[s..].Clear();
        SkipLong(ref b.Gb, left);
        int p = b.Gb.Position;
        SwitchBuffer(ref b, ref p, ref endPos, ref endPos2);
    }

    /// <summary>Reorders short blocks from bitstream order to interleaved order.</summary>
    private void ReorderBlock<T>(Granule g, Span<T> ptr) where T : unmanaged
    {
        if (g.BlockType != 2) return;
        Span<T> tmp = stackalloc T[3 * 66];
        ptr = ptr[(g.SwitchPoint ? Hdr.SampleRateIndex != 8 ? 36 : 72 : 0)..];
        for (int i = g.ShortStart; i < 13; i++)
        {
            int len = MpaTables.BandSizeShort[Hdr.SampleRateIndex * 13 + i];
            ReadOnlySpan<T> a = ptr[..len], b = ptr.Slice(len, len), c = ptr.Slice(2 * len, len);
            for (int j = 0; j < a.Length; j++)
            {
                tmp[3 * j] = a[j];
                tmp[3 * j + 1] = b[j];
                tmp[3 * j + 2] = c[j];
            }
            tmp[..(3 * len)].CopyTo(ptr);
            ptr = ptr[(3 * len)..];
        }
    }

    private static void Intensity(Span<float> a, Span<float> b, float v1, float v2)
    {
        for (int j = 0; j < a.Length; j++)
        {
            float t = a[j];
            a[j] = t * v1;
            b[j] = t * v2;
        }
    }

    private static void MidSide(Span<float> a, Span<float> b)
    {
        const float S = 0.70710678118654752440f;
        for (int j = 0; j < a.Length; j++)
        {
            float t0 = a[j], t1 = b[j];
            a[j] = (t0 + t1) * S;
            b[j] = (t0 - t1) * S;
        }
    }

    private void Stereo(Granule g0, Granule g1)
    {
        bool ms = (Hdr.ModeExt & MpaHeader.ModeExtMs) != 0;
        if ((Hdr.ModeExt & MpaHeader.ModeExtI) == 0)
        {   // MS only: the 1/sqrt(2) factor is included in the global gain
            if (ms) FloatDsp.Butterflies(g0.Hybrid.AsSpan(0, 576), g1.Hybrid.AsSpan(0, 576));
            return;
        }
        ReadOnlySpan<float> is0, is1;
        ulong illegal = 0;
        int sfMax, sri = Hdr.SampleRateIndex;
        if (!Hdr.Lsf)
        {
            is0 = MpaCommon.IsTable[..16];
            is1 = MpaCommon.IsTable.Slice(16, 16);
            sfMax = 7;
        }
        else
        {
            int t = (g1.ScalefacCompress & 1) * 64;
            is0 = MpaCommon.IsTableLsf.AsSpan(t, 32);
            is1 = MpaCommon.IsTableLsf.AsSpan(t + 32, 32);
            illegal = g1.IsIllegal;
            sfMax = 32;
        }
        int at = 576, found = 0, k = (13 - g1.ShortStart) * 3 + g1.LongEnd - 3;
        for (int i = 12; i >= g1.ShortStart; i--)
        {
            if (i != 11) k -= 3; // for the last band, use the previous scale factor
            int len = MpaTables.BandSizeShort[sri * 13 + i];
            for (int l = 2; l >= 0; l--)
            {
                at -= len;
                Span<float> a = g0.Hybrid.AsSpan(at, len), b = g1.Hybrid.AsSpan(at, len);
                if ((found >> l & 1) == 0)
                {
                    if (b.ContainsAnyExcept(0f)) found |= 1 << l;
                    else
                    {
                        int sf = g1.ScaleFactors[k + l];
                        if (sf < sfMax && (illegal >> (k + l) & 1) == 0)
                        {
                            Intensity(a, b, is0[sf], is1[sf]);
                            continue;
                        }
                    }
                }
                if (ms) MidSide(a, b);
            }
        }
        bool any = found != 0;
        for (int i = g1.LongEnd - 1; i >= 0; i--)
        {
            int len = MpaTables.BandSizeLong[sri * 22 + i];
            at -= len;
            Span<float> a = g0.Hybrid.AsSpan(at, len), b = g1.Hybrid.AsSpan(at, len);
            if (!any)
            {
                if (b.ContainsAnyExcept(0f)) any = true;
                else
                {
                    int kk = i == 21 ? 20 : i, sf = g1.ScaleFactors[kk];
                    if (sf < sfMax && (illegal >> kk & 1) == 0)
                    {
                        Intensity(a, b, is0[sf], is1[sf]);
                        continue;
                    }
                }
            }
            if (ms) MidSide(a, b);
        }
    }

    private static readonly Vector256<float> s_cs = Vector256.Create(8.574929237365722656e-01f, 8.817420005798339844e-01f, 9.496286511421203613e-01f, 9.833145737648010254e-01f,
        9.955177903175354004e-01f, 9.991605877876281738e-01f, 9.998992085456848145e-01f, 9.999931454658508301e-01f);
    private static readonly Vector256<float> s_ca = Vector256.Create(-5.144957900047302246e-01f, -4.717319905757904053e-01f, -3.133774697780609131e-01f, -1.819131970405578613e-01f,
        -9.457419067621231079e-02f, -4.096558317542076111e-02f, -1.419856864959001541e-02f, -3.699974622577428818e-03f);

    private static void Antialias(Granule g, int bands)
    {
        if (g.BlockType == 2)
        {
            if (!g.SwitchPoint) return;
            bands = 1;
        }
        var h = g.Hybrid.AsSpan();
        Vector256<float> cs = s_cs, ca = s_ca;
        var rev = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        for (int i = 1; i <= bands; i++)
        {
            var lo = h.Slice(i * 18 - 8, 8);
            var hi = h.Slice(i * 18, 8);
            var t0 = Vector256.Shuffle(Vector256.Create<float>(lo), rev);
            var t1 = Vector256.Create<float>(hi);
            Vector256.Shuffle(t0 * cs - t1 * ca, rev).CopyTo(lo);
            (t0 * ca + t1 * cs).CopyTo(hi);
        }
    }

    private static void ComputeImdct(Granule g, Span<float> sb, Span<float> overlap)
    {
        ReadOnlySpan<float> h = g.Hybrid;
        int sblimit = Math.Max(2, h[..576].LastIndexOfAnyExcept(0f) / 18 + 1), done;
        if (g.BlockType == 2)
        {
            int j = 0;
            if (g.SwitchPoint)
            {   // two long subbands: transform eight and keep two
                Span<float> x = stackalloc float[144 + 8], d = stackalloc float[18 * 32], o = stackalloc float[18 * 32];
                h[..36].CopyTo(x);
                x[36..].Clear();
                for (int i = 0; i < 18; i++) overlap.Slice(i * 32, 8).CopyTo(o[(i * 32)..]);
                MpaDsp.Imdct36x8(x, d, o, 0);
                for (int i = 0; i < 18; i++)
                {
                    d.Slice(i * 32, 2).CopyTo(sb[(i * 32)..]);
                    o.Slice(i * 32, 2).CopyTo(overlap[(i * 32)..]);
                }
                j = 2;
            }
            for (; j < sblimit; j++) MpaDsp.Imdct12x3(h[(j * 18)..], sb[j..], overlap[j..], j);
            done = sblimit;
        }
        else
        {
            done = (sblimit + 7) & ~7;
            int window = g.BlockType + (g.SwitchPoint ? 4 : 0);
            for (int j = 0; j < done; j += 8) MpaDsp.Imdct36x8(h[(j * 18)..], sb[j..], overlap[j..], j == 0 ? window : g.BlockType);
        }
        if (done == 32) return;
        for (int i = 0; i < 18; i++)
        {
            var o = overlap[(i * 32 + done)..(i * 32 + 32)];
            o.CopyTo(sb[(i * 32 + done)..]);
            o.Clear();
        }
    }

    /// <summary>mp_decode_layer3; returns the number of time slots or -1 for invalid data.</summary>
    private int Layer3(ref Bits b, ReadOnlySpan<byte> payload)
    {
        int channels = Hdr.Channels, granules, mainDataBegin;
        if (!CheckCrc(payload, 8 * (Hdr.Lsf ? channels == 1 ? 9 : 17 : channels == 1 ? 17 : 32))) return -1;
        if (Hdr.Lsf)
        {
            mainDataBegin = (int)b.Gb.Read(8);
            SkipLong(ref b.Gb, channels);
            granules = 1;
        }
        else
        {
            mainDataBegin = (int)b.Gb.Read(9);
            SkipLong(ref b.Gb, channels == 2 ? 3 : 5);
            granules = 2;
            for (int ch = 0; ch < channels; ch++)
            {
                _granules[ch * 2].Scfsi = 0; // all scale factors are transmitted
                _granules[ch * 2 + 1].Scfsi = (byte)b.Gb.Read(4);
            }
        }
        for (int gr = 0; gr < granules; gr++)
            for (int ch = 0; ch < channels; ch++)
                if (!SideInfo(ref b.Gb, _granules[ch * 2 + gr])) return -1;

        int start = 0;
        if (!AduMode)
        {
            int at = b.Gb.Position >> 3;
            b.Extra = Math.Clamp((b.Gb.BitsLeft >> 3) - b.Extra, 0, Math.Max(0, LastBufSize - _lastBufSize));
            payload.Slice(at, b.Extra).CopyTo(_lastBuf.AsSpan(_lastBufSize));
            b.In = b.Gb;
            b.HasIn = true;
            b.Gb = new(_lastBuf, _lastBufSize + b.Extra);
            int lastBits = _lastBufSize << 3;
            for (; start < granules && (lastBits >> 3) < mainDataBegin; start++)
                for (int ch = 0; ch < channels; ch++)
                {
                    var g = _granules[ch * 2 + start];
                    lastBits += g.Part23Length;
                    if (_fixed)
                    {
                        g.HybridInt.AsSpan().Clear();
                        ComputeImdctFixed(g, _sbInt[ch].AsSpan(576 * start), _overlapInt![ch]);
                        continue;
                    }
                    g.Hybrid.AsSpan().Clear();
                    ComputeImdct(g, _sb[ch].AsSpan(576 * start), _overlap[ch]);
                }
            int skip = lastBits - 8 * mainDataBegin;
            if (skip >= b.Gb.SizeInBits - b.Extra * 8 && b.HasIn)
            {
                SkipLong(ref b.In, skip - b.Gb.SizeInBits + b.Extra * 8);
                b.Gb = b.In;
                b.HasIn = false;
                b.Extra = 0;
            }
            else SkipLong(ref b.Gb, skip);
        }
        else b.Extra = 0;

        for (int gr = start; gr < granules; gr++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                var g = _granules[ch * 2 + gr];
                int pos = b.Gb.Position;
                if (Hdr.Lsf) ScaleFactorsLsf(ref b.Gb, g, ch); else ScaleFactors(ref b.Gb, g, _granules[ch * 2].ScaleFactors);
                ExponentsFromScaleFactors(g);
                if (_fixed) Huffman<int, IntSample>(ref b, g, pos + g.Part23Length, g.HybridInt, FixedTables.ExpVal, FixedTables.Exp);
                else Huffman<float, FloatSample>(ref b, g, pos + g.Part23Length, g.Hybrid, MpaCommon.ExpVal, MpaCommon.Exp);
            }
            if (_fixed)
            {
                FinishGranuleFixed(gr, channels);
                continue;
            }
            if (Hdr.Mode == MpaHeader.JointStereo) Stereo(_granules[gr], _granules[2 + gr]);
            for (int ch = 0; ch < channels; ch++)
            {
                var g = _granules[ch * 2 + gr];
                ReorderBlock<float>(g, g.Hybrid);
                int last = g.Hybrid.AsSpan(0, 576).LastIndexOfAnyExcept(0f);
                Antialias(g, last < 0 ? 0 : Math.Min(31, last / 18 + 1));
                ComputeImdct(g, _sb[ch].AsSpan(576 * gr), _overlap[ch]);
            }
        }
        return granules * 18;
    }

    private bool SideInfo(ref BitReader br, Granule g)
    {
        g.Part23Length = (int)ReadClamped(ref br, 12);
        g.BigValues = (int)ReadClamped(ref br, 9);
        if (g.BigValues > 288) return false;
        g.GlobalGain = (int)ReadClamped(ref br, 8);
        // if MS stereo only is selected, we precompute the 1/sqrt(2) renormalization factor
        if ((Hdr.ModeExt & (MpaHeader.ModeExtMs | MpaHeader.ModeExtI)) == MpaHeader.ModeExtMs) g.GlobalGain -= 2;
        g.ScalefacCompress = (int)ReadClamped(ref br, Hdr.Lsf ? 9 : 4);
        bool split = ReadClamped(ref br, 1) != 0;
        int ra1 = 0, ra2 = 0;
        if (split)
        {
            g.BlockType = (byte)ReadClamped(ref br, 2);
            if (g.BlockType == 0) return false;
            g.SwitchPoint = ReadClamped(ref br, 1) != 0;
            for (int i = 0; i < 2; i++) g.TableSelect[i] = (int)ReadClamped(ref br, 5);
            for (int i = 0; i < 3; i++) g.SubblockGain[i] = (int)ReadClamped(ref br, 3);
        }
        else
        {
            g.BlockType = 0;
            g.SwitchPoint = false;
            for (int i = 0; i < 3; i++) g.TableSelect[i] = (int)ReadClamped(ref br, 5);
            ra1 = (int)ReadClamped(ref br, 4);
            ra2 = (int)ReadClamped(ref br, 3);
        }
        InitRegions(g, split, ra1, ra2);
        g.Preflag = !Hdr.Lsf && ReadClamped(ref br, 1) != 0;
        g.ScalefacScale = ReadClamped(ref br, 1) != 0;
        g.Count1Table = (int)ReadClamped(ref br, 1);
        return true;
    }

    private static void ScaleFactors(ref BitReader br, Granule g, byte[] previous)
    {
        int slen1 = MpaTables.SlenTable[g.ScalefacCompress], slen2 = MpaTables.SlenTable[16 + g.ScalefacCompress];
        var sf = g.ScaleFactors;
        int j = 0;
        if (g.BlockType == 2)
        {
            int n = g.SwitchPoint ? 17 : 18;
            for (int i = 0; i < n; i++) sf[j++] = (byte)ReadClamped(ref br, slen1);
            for (int i = 0; i < 18; i++) sf[j++] = (byte)ReadClamped(ref br, slen2);
            for (int i = 0; i < 3; i++) sf[j++] = 0;
            return;
        }
        for (int k = 0; k < 4; k++)
        {
            int n = k == 0 ? 6 : 5, slen = k < 2 ? slen1 : slen2;
            bool copy = (g.Scfsi & 8 >> k) != 0;
            for (int i = 0; i < n; i++, j++) sf[j] = copy ? previous[j] : (byte)ReadClamped(ref br, slen);
        }
        sf[j] = 0;
    }

    private void ScaleFactorsLsf(ref BitReader br, Granule g, int ch)
    {
        Span<int> slen = stackalloc int[4];
        int tindex = g.BlockType == 2 ? g.SwitchPoint ? 2 : 1 : 0, tindex2, sf = g.ScalefacCompress;
        if ((Hdr.ModeExt & MpaHeader.ModeExtI) != 0 && ch == 1)
        {
            sf >>= 1;
            if (sf < 180) { LsfExpand(slen, sf, 6, 6, 0); tindex2 = 3; }
            else if (sf < 244) { LsfExpand(slen, sf - 180, 4, 4, 0); tindex2 = 4; }
            else { LsfExpand(slen, sf - 244, 3, 0, 0); tindex2 = 5; }
        }
        else if (sf < 400) { LsfExpand(slen, sf, 5, 4, 4); tindex2 = 0; }
        else if (sf < 500) { LsfExpand(slen, sf - 400, 5, 4, 0); tindex2 = 1; }
        else
        {
            LsfExpand(slen, sf - 500, 3, 0, 0);
            tindex2 = 2;
            g.Preflag = true;
        }
        g.IsIllegal = 0;
        int j = 0;
        for (int k = 0; k < 4; k++)
        {
            int n = MpaTables.LsfNsfTable[(tindex2 * 3 + tindex) * 4 + k], sl = slen[k];
            for (int i = 0; i < n; i++, j++)
            {
                g.ScaleFactors[j] = (byte)ReadClamped(ref br, sl);
                // the maximum value is an illegal intensity position
                if (sl != 0 && g.ScaleFactors[j] == (1 << sl) - 1) g.IsIllegal |= 1UL << j;
            }
        }
        g.ScaleFactors.AsSpan(j).Clear();
    }

    // ---------------------------------------------------------------- frame

    /// <summary>mp_decode_frame up to the subband samples; data starts at the header. Returns the time slots per channel or -1.</summary>
    public int DecodeSubbands(ReadOnlySpan<byte> padded, int size)
    {
        padded[..HeaderSize].CopyTo(_header);
        var payload = padded[HeaderSize..];
        int len = size - HeaderSize;
        var b = new Bits { Gb = new(payload, len) };
        if (Hdr.ErrorProtection) SkipLong(ref b.Gb, 16);
        if (Hdr.Layer == 1) return CheckCrc(payload, Hdr.Channels == 1 ? 8 * 16 : 8 * 32) ? Layer1(ref b.Gb) : -1;
        if (Hdr.Layer == 2) return Layer2(ref b.Gb, payload);

        int slots = Layer3(ref b, payload), i;
        _lastBufSize = 0;
        if (b.HasIn)
        {
            b.Gb.AlignToByte();
            Clamp(ref b.Gb);
            i = (b.Gb.BitsLeft >> 3) - b.Extra;
            if (i is >= 0 and <= BackstepSize)
            {
                _lastBuf.AsSpan(b.Gb.Position >> 3, i).CopyTo(_lastBuf);
                _lastBufSize = i;
            }
            else Log.Error($"invalid old backstep {i}");
            b.Gb = b.In;
            b.Extra = 0;
        }
        b.Gb.AlignToByte();
        Clamp(ref b.Gb);
        i = (b.Gb.BitsLeft >> 3) - b.Extra;
        if (i is < 0 or > BackstepSize || slots < 0)
        {
            if (i < 0) Log.Error($"invalid new backstep {i}");
            i = Math.Min(BackstepSize, len);
        }
        payload.Slice(len - i, i).CopyTo(_lastBuf.AsSpan(_lastBufSize));
        _lastBufSize += i;
        return slots;
    }

    /// <summary>Applies the synthesis filter of one channel: slots * 32 floats.</summary>
    public void Synthesize(int ch, int slots, Span<byte> dst)
    {
        if (Hdr.Layer != 3) System.Numerics.Tensors.TensorPrimitives.ConvertTruncating<int, float>(_sbInt[ch].AsSpan(0, slots * 32), _sb[ch]);
        MpaDsp.Synth(_synth[ch], _sb[ch], slots, dst);
    }

    /// <summary>Synthesis in the fixed-point decoder; writes 16 bit samples.</summary>
    public void SynthesizeFixed(int ch, int slots, Span<byte> dst) => MpaDspFixed.Synth(_synthInt![ch], _sbInt[ch], slots, dst, ref _ditherState);
}
