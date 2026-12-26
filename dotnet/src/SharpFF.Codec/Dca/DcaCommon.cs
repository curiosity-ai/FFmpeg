// Port of libavcodec/dca.c, dca.h, dcamath.h, dcahuff.c and dcadsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Dca;

/// <summary>Constants of dca.h: speakers, speaker masks, extension masks and sync words.</summary>
public static class DcaConst
{
    public const uint SyncCoreBe = 0x7FFE8001, SyncCoreLe = 0xFE7F0180, SyncCore14BBe = 0x1FFFE800, SyncCore14BLe = 0xFF1F00E8,
        SyncXch = 0x5A5A5A5A, SyncXxch = 0x47004A03, SyncX96 = 0x1D95F262, SyncXbr = 0x655E315E, SyncLbr = 0x0A801921, SyncXll = 0x41A29547,
        SyncSubstream = 0x64582025, SyncRev1Aux = 0x9A1105A0, SyncXllX = 0x02000850, SyncXllXImax = 0xF14000D0;

    internal const int C = 0, L = 1, R = 2, Ls = 3, Rs = 4, Lfe1 = 5, Cs = 6, Lsr = 7, Rsr = 8, Lss = 9, Rss = 10, Lh = 13, Rh = 15, Lw = 17, Rw = 18,
        Lhr = 23, Rhr = 24, Rsv1 = 28, SpeakerCount = 32;
    internal const int LayoutStereo = 1 << L | 1 << R, Layout30 = LayoutStereo | 1 << C, Layout5Point0 = Layout30 | 1 << Ls | 1 << Rs,
        Layout5Point1 = Layout5Point0 | 1 << Lfe1, Layout7Point0Wide = Layout5Point0 | 1 << Lw | 1 << Rw, Layout7Point1Wide = Layout7Point0Wide | 1 << Lfe1;
    internal const int CssXxch = 2, CssX96 = 4, CssXch = 8, ExssCore = 0x10, ExssXbr = 0x20, ExssXxch = 0x40, ExssX96 = 0x80, ExssLbr = 0x100, ExssXll = 0x200,
        ExssRsv1 = 0x400, ExssRsv2 = 0x800, ExssMask = 0xff0;
    internal const int DmixLoRo = 1, DmixLtRt = 2, DmixTypeCount = 7, DmixTableSize = 242, InvDmixTableSize = 201, DmixTableOffset = DmixTableSize - InvDmixTableSize;
    internal const int ProfileDts = 20, ProfileEs = 30, Profile9624 = 40, ProfileHra = 50, ProfileMa = 60, ProfileExpress = 70, ProfileMaX = 61, ProfileMaXImax = 62;

    /// <summary>ff_dca_sample_rates.</summary>
    internal static ReadOnlySpan<int> SampleRates => [0, 8000, 16000, 32000, 0, 0, 11025, 22050, 44100, 0, 0, 12000, 24000, 48000, 96000, 192000];

    /// <summary>ff_dca_count_chs_for_mask.</summary>
    public static int CountChannels(uint mask) => BitOperations.PopCount((mask & 0xffff) | ((mask & 0xae66) << 16));
    internal static int PopCount(int v) => BitOperations.PopCount((uint)v);
    internal static SharpFFException Bad(string what) => SharpFFException.InvalidData("DTS: invalid " + what);
    internal static SharpFFException Unsupported(string what) => SharpFFException.NotSupported("DTS: " + what);

    /// <summary>ff_dca_check_crc: the CRC-16 over the bits p1 to p2 must be 0, with -err_detect crccheck or careful.</summary>
    internal static void CheckCrc(ErrorDetection detection, in BitReader gb, int p1, int p2, string what)
    {
        if ((detection & (ErrorDetection.CrcCheck | ErrorDetection.Careful)) == 0) return;
        if (((p1 | p2) & 7) != 0 || p1 < 0 || p2 > gb.SizeInBits || p2 - p1 < 16 || SharpFF.Util.Crc.Crc16Ccitt.Update(0xffff, gb.Buffer[(p1 / 8)..(p2 / 8)]) != 0) throw Bad(what + " checksum");
    }

    /// <summary>ff_dca_seek_bits.</summary>
    internal static void SeekTo(ref BitReader gb, int p, string what)
    {
        if (p < gb.Position || p > gb.SizeInBits) throw Bad(what);
        gb.Skip(p - gb.Position);
    }
}

/// <summary>DCACoreFrameHeader and avpriv_dca_convert_bitstream.</summary>
public struct DcaCoreHeader
{
    public const int Size = 18;
    public bool CrcPresent, DrcPresent, TsPresent, AuxPresent, ExtAudioPresent, SyncSsf, PredictorHistory, FilterPerfect, SumDiffFront, SumDiffSurround;
    public int PcmBlocks, FrameSize, AudioMode, SrCode, BrCode, ExtAudioType, LfePresent, PcmrCode;
    public readonly int SampleRate => DcaConst.SampleRates[SrCode];
    private static ReadOnlySpan<byte> ModeMask => [1, 6, 6, 6, 6, 7, 6 | 1 << DcaConst.Cs, 7 | 1 << DcaConst.Cs, 6 | 1 << DcaConst.Ls | 1 << DcaConst.Rs, 7 | 1 << DcaConst.Ls | 1 << DcaConst.Rs];
    internal readonly int SpeakerMask => ModeMask[AudioMode] | (LfePresent != 0 ? 1 << DcaConst.Lfe1 : 0);

    /// <summary>ff_dca_parse_core_frame_header; returns the reason of a failure or null.</summary>
    internal string? Parse(ref BitReader gb)
    {
        if (gb.Read(32) != DcaConst.SyncCoreBe) return "sync word";
        gb.Read(1);
        if (gb.Read(5) + 1 != 32) return "deficit sample count";
        CrcPresent = gb.ReadBit();
        PcmBlocks = (int)gb.Read(7) + 1;
        if ((PcmBlocks & 7) != 0) return "number of PCM sample blocks";
        FrameSize = (int)gb.Read(14) + 1;
        if (FrameSize < 96) return "core frame size";
        AudioMode = (int)gb.Read(6);
        if (AudioMode >= 10) return "audio channel arrangement";
        SrCode = (int)gb.Read(4);
        if (SampleRate == 0) return "core audio sampling frequency";
        BrCode = (int)gb.Read(5);
        if (gb.ReadBit()) return "reserved bit";
        DrcPresent = gb.ReadBit();
        TsPresent = gb.ReadBit();
        AuxPresent = gb.ReadBit();
        gb.Read(1);
        ExtAudioType = (int)gb.Read(3);
        ExtAudioPresent = gb.ReadBit();
        SyncSsf = gb.ReadBit();
        LfePresent = (int)gb.Read(2);
        if (LfePresent == 3) return "low frequency effects flag";
        PredictorHistory = gb.ReadBit();
        if (CrcPresent) gb.Skip(16);
        FilterPerfect = gb.ReadBit();
        gb.Skip(6);
        PcmrCode = (int)gb.Read(3);
        if (DcaTables.DcaBitsPerSample[PcmrCode] == 0) return "source PCM resolution";
        SumDiffFront = gb.ReadBit();
        SumDiffSurround = gb.ReadBit();
        gb.Skip(4);
        return null;
    }

    /// <summary>Parses a header stored in any of the four bitstream formats.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out DcaCoreHeader h)
    {
        h = default;
        Span<byte> hdr = stackalloc byte[Size + 8];
        hdr.Clear();
        int n = data.Length < Size ? -1 : Convert(data[..Size], hdr[..Size]);
        if (n < 0) return false;
        var gb = new BitReader(hdr, n);
        return h.Parse(ref gb) is null;
    }

    /// <summary>avpriv_dca_convert_bitstream: to 16 bit big-endian words; returns the size or -1 without a sync word. src may be read one byte too far.</summary>
    public static int Convert(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int size = Math.Min(src.Length, dst.Length);
        uint mrk = BinaryPrimitives.ReadUInt32BigEndian(src);
        switch (mrk)
        {
            case DcaConst.SyncCoreBe or DcaConst.SyncSubstream:
                src[..size].CopyTo(dst);
                return size;
            case DcaConst.SyncCoreLe:
                for (int i = 0; i + 1 < size; i += 2) (dst[i], dst[i + 1]) = (src[i + 1], src[i]);
                if ((size & 1) != 0 && size < dst.Length) (dst[size - 1], dst[size]) = (0, src[size - 1]);
                return size;
            case DcaConst.SyncCore14BBe or DcaConst.SyncCore14BLe:
                var pb = new BitWriter(dst);
                for (int i = 0; i < size; i += 2)
                {
                    int a = src[i], b = i + 1 < src.Length ? src[i + 1] : 0;
                    pb.Write(14, (uint)(mrk == DcaConst.SyncCore14BBe ? a << 8 | b : b << 8 | a) & 0x3FFF);
                }
                pb.Flush();
                return pb.BytesWritten;
            default: return -1;
        }
    }
}

/// <summary>The VLC tables of ff_dca_init_vlcs.</summary>
internal static class DcaVlc
{
    public static readonly Vlc[][] QuantIndex = new Vlc[10][];
    public static readonly Vlc[] BitAllocation = new Vlc[5], ScaleFactor = new Vlc[5], TransitionMode = new Vlc[4], TnlGrp = new Vlc[5];
    public static readonly Vlc TnlScf, Damp, Dph, FstRsdAmp, RsdApprx, RsdAmp, AvgG3, StGrid, Grid2, Grid3, Rsd;

    static DcaVlc()
    {
        int pos = 0;
        for (int i = 0; i < 10; i++)
        {
            QuantIndex[i] = new Vlc[DcaTables.DcaQuantIndexGroupSize[i]];
            for (int j = 0; j < QuantIndex[i].Length; j++)
                QuantIndex[i][j] = Init(DcaTables.BitallocMaxbits[i * 7 + j], DcaTables.DcaBitallocSizes[i], DcaTables.DcaBitallocOffsets[i], false);
        }
        for (int i = 0; i < 5; i++) BitAllocation[i] = Init(DcaTables.Bitalloc12VlcBits[i], 12, 1, false);
        for (int i = 0; i < 5; i++) ScaleFactor[i] = Init(9, 129, -64, false);
        for (int i = 0; i < 4; i++) TransitionMode[i] = Init(3, 4, 0, false);
        for (int i = 0; i < 5; i++) TnlGrp[i] = Init(9, DcaTables.TnlGrpSizes[i], -1, true);
        TnlScf = Init(9, 20, -1, true);
        Damp = Init(6, 7, -1, true);
        Dph = Init(6, 9, -1, true);
        FstRsdAmp = Init(9, 24, -1, true);
        RsdApprx = Init(5, 6, -1, true);
        RsdAmp = Init(9, 33, -1, true);
        AvgG3 = Init(9, 18, -1, true);
        StGrid = Init(9, 22, -1, true);
        Grid2 = Init(9, 20, -1, true);
        Grid3 = Init(9, 13, -1, true);
        Rsd = Init(6, 9, 0, true);

        Vlc Init(int bits, int count, int offset, bool le)
        {
            var len = new sbyte[count];
            var sym = new int[count];
            for (int i = 0; i < count; i++, pos += 2) (sym[i], len[i]) = (DcaTables.DcaVlcSrcTables[pos], (sbyte)DcaTables.DcaVlcSrcTables[pos + 1]);
            return Vlc.FromLengths(bits, len, sym, offset, le);
        }
    }
}

/// <summary>Fixed-point math of dcamath.h and the integer functions of dcadsp.c.</summary>
internal static class DcaDsp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Norm(long a, int bits) => bits > 0 ? (int)((a + (1L << (bits - 1))) >> bits) : (int)a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Mul(int a, int b, int bits) => (int)(((long)a * b + (1L << (bits - 1))) >> bits);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clip23(int a) => MathUtil.ClipIntP2(a, 23);

    /// <summary>norm(v * c, bits) per lane; requires Avx2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulNorm(Vector256<int> v, Vector256<int> c, Vector256<long> round, int bits)
    {
        var even = (Avx2.Multiply(v, c) + round).AsUInt64() >>> bits;
        var odd = (Avx2.Multiply((v.AsUInt64() >>> 32).AsInt32(), c) + round).AsUInt64() >>> bits;
        return Avx2.Blend(even.AsInt32(), (odd << 32).AsInt32(), 0xAA);
    }

    public static void MulSub(Span<int> dst, ReadOnlySpan<int> src, int coeff, int bits)
    {
        src = src[..dst.Length];
        int i = 0;
        if (Avx2.IsSupported)
        {
            var c = Vector256.Create(coeff);
            var r = Vector256.Create(1L << (bits - 1));
            for (; i + 8 <= dst.Length; i += 8)
                (Vector256.Create((ReadOnlySpan<int>)dst.Slice(i, 8)) - MulNorm(Vector256.Create(src.Slice(i, 8)), c, r, bits)).CopyTo(dst.Slice(i, 8));
        }
        for (; i < dst.Length; i++) dst[i] -= Mul(src[i], coeff, bits);
    }

    public static void MulAdd(Span<int> dst, ReadOnlySpan<int> src, int coeff, int bits)
    {
        src = src[..dst.Length];
        for (int i = 0; i < dst.Length; i++) dst[i] += Mul(src[i], coeff, bits);
    }

    public static void Scale(Span<int> dst, int scale, int bits)
    {
        for (int i = 0; i < dst.Length; i++) dst[i] = Mul(dst[i], scale, bits);
    }

    public static void Butterflies(Span<int> a, Span<int> b)
    {
        b = b[..a.Length];
        for (int i = 0; i < a.Length; i++) (a[i], b[i]) = (a[i] + b[i], a[i] - b[i]);
    }

    /// <summary>decor_c.</summary>
    public static void Decor(Span<int> dst, ReadOnlySpan<int> src, int coeff)
    {
        src = src[..dst.Length];
        int i = 0;
        for (; i + 8 <= dst.Length; i += 8)
            (Vector256.Create((ReadOnlySpan<int>)dst.Slice(i, 8)) + ((Vector256.Create(src.Slice(i, 8)) * coeff + Vector256.Create(4)) >> 3)).CopyTo(dst.Slice(i, 8));
        for (; i < dst.Length; i++) dst[i] += (src[i] * coeff + 4) >> 3;
    }

    /// <summary>assemble_freq_bands_c: band0 holds 8 history samples before its data.</summary>
    public static void AssembleFreqBands(Span<int> dst, Span<int> band0, Span<int> band1, ReadOnlySpan<int> coeff, int len)
    {
        var s0 = band0.Slice(8, len);
        var s1 = band1[..len];
        MulSub(s0, s1, coeff[0], 22);
        MulSub(s1, s0, coeff[1], 22);
        MulSub(s0, s1, coeff[2], 22);
        MulSub(s1, s0, coeff[3], 22);
        for (int i = 0; i < 8; i++)
        {
            s0 = band0.Slice(8 - i, len);
            MulSub(s0, s1, coeff[i + 4], 23);
            MulSub(s1, s0, coeff[i + 12], 23);
            MulSub(s0, s1, coeff[i + 4], 23);
        }
        s0 = band0.Slice(1, len);
        dst = dst[..(2 * len)];
        for (int i = 0; i < len; i++) (dst[2 * i], dst[2 * i + 1]) = (s1[i], s0[i]);
    }

    /// <summary>ff_dca_core_dequantize.</summary>
    public static void Dequantize(Span<int> output, ReadOnlySpan<int> input, int stepSize, int scale, bool residual)
    {
        long step = (long)stepSize * scale;
        int shift = 0;
        if (step > 1 << 23)
        {
            shift = BitOperations.Log2((ulong)(step >> 23)) + 1;
            step >>= shift;
        }
        input = input[..output.Length];
        shift = 22 - shift;
        if (!residual)
            for (int n = 0; n < output.Length; n++) output[n] = Clip23(Norm(input[n] * step, shift));
        else
            for (int n = 0; n < output.Length; n++) output[n] += Clip23(Norm(input[n] * step, shift));
    }

    /// <summary>lfe_fir_float_c; lfe[lfePos] is the first sample, preceded by its history.</summary>
    public static void LfeFir(Span<float> pcm, ReadOnlySpan<int> lfe, int lfePos, ReadOnlySpan<float> coeff, int pcmBlocks, int decSelect)
    {
        int factor = 64 << decSelect, ncoeffs = 8 >> decSelect, count = pcmBlocks >> (decSelect + 1), half = factor / 2;
        Span<float> h = stackalloc float[8];
        for (int i = 0; i < count; i++)
        {
            for (int k = 0; k < ncoeffs; k++) h[k] = lfe[lfePos + i - k];
            var o = pcm.Slice(i * factor, factor);
            for (int j = 0; j < half; j++)
            {
                float a = 0, b = 0;
                var ca = coeff.Slice(j * ncoeffs, ncoeffs);
                var cb = coeff.Slice(256 - (j + 1) * ncoeffs, ncoeffs);
                for (int k = 0; k < ca.Length; k++)
                {
                    a += ca[k] * h[k];
                    b += cb[ncoeffs - 1 - k] * h[k];
                }
                o[j] = a;
                o[half + j] = b;
            }
        }
    }

    public static void LfeX96(Span<float> dst, ReadOnlySpan<float> src, ref float hist, int len)
    {
        float prev = hist;
        for (int i = 0; i < len; i++)
        {
            float s = src[i];
            dst[2 * i] = 0.25f * s + 0.75f * prev;
            dst[2 * i + 1] = 0.75f * s + 0.25f * prev;
            prev = s;
        }
        hist = prev;
    }

    public static void LfeFirFixed(Span<int> pcm, ReadOnlySpan<int> lfe, int lfePos, ReadOnlySpan<int> coeff, int pcmBlocks)
    {
        for (int i = 0; i < pcmBlocks >> 1; i++)
        {
            var h = lfe.Slice(lfePos + i - 7, 8);
            var o = pcm.Slice(i * 64, 64);
            for (int j = 0; j < 32; j++)
            {
                long a = 0, b = 0;
                var ca = coeff.Slice(j * 8, 8);
                var cb = coeff.Slice(248 - j * 8, 8);
                for (int k = 0; k < 8; k++)
                {
                    a += (long)ca[k] * h[7 - k];
                    b += (long)cb[7 - k] * h[7 - k];
                }
                o[j] = Clip23(Norm(a, 23));
                o[32 + j] = Clip23(Norm(b, 23));
            }
        }
    }

    public static void LfeX96Fixed(Span<int> dst, ReadOnlySpan<int> src, ref int hist, int len)
    {
        int prev = hist;
        for (int i = 0; i < len; i++)
        {
            int s = src[i];
            dst[2 * i] = Clip23(Norm(2097471L * s + 6291137L * prev, 23));
            dst[2 * i + 1] = Clip23(Norm(6291137L * s + 2097471L * prev, 23));
            prev = s;
        }
        hist = prev;
    }

    /// <summary>Speaker to WAVEFORMATEXTENSIBLE channel.</summary>
    private static ReadOnlySpan<byte> Dca2WavNorm => [2, 0, 1, 9, 10, 3, 8, 4, 5, 9, 10, 6, 7, 12, 13, 14, 3, 6, 7, 11, 12, 14, 16, 15, 17, 8, 4, 5];
    private static ReadOnlySpan<byte> Dca2WavWide => [2, 0, 1, 4, 5, 3, 8, 4, 5, 9, 10, 6, 7, 12, 13, 14, 3, 6, 7, 11, 12, 14, 16, 15, 17, 8, 4, 5];

    /// <summary>ff_dca_set_channel_layout: fills the map from output channels to speakers.</summary>
    public static ChannelLayout SetChannelLayout(Span<int> remap, int mask, bool codedOrder)
    {
        var map = mask is DcaConst.Layout7Point0Wide or DcaConst.Layout7Point1Wide ? Dca2WavWide : Dca2WavNorm;
        int n = 0;
        if (codedOrder)
        {
            for (int c = 0; c < DcaConst.Rsv1; c++) if ((mask & 1 << c) != 0) remap[n++] = c;
            var ids = new int[n];
            for (int i = 0; i < n; i++) ids[i] = map[remap[i]];
            return ChannelLayout.Custom(ids);
        }
        int wavMask = 0;
        Span<int> wav = stackalloc int[18];
        for (int c = 0; c < 28; c++)
            if ((mask & 1 << c) != 0 && (wavMask & 1 << map[c]) == 0)
            {
                wav[map[c]] = c;
                wavMask |= 1 << map[c];
            }
        for (int w = 0; w < 18; w++) if ((wavMask & 1 << w) != 0) remap[n++] = wav[w];
        return ChannelLayout.FromMask((ulong)wavMask);
    }
}
