// Port of the parts of libavutil/{float_dsp,tx,samplefmt}.c and libavcodec/{audiodsp,audio_frame_queue,sinewin,lpc}.c that translated audio codecs call (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8625, IDE1006
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.CPort;

internal delegate void av_tx_fn(AVTXContext s, PU8 dst, PU8 src, long stride);

/// <summary>AVTXContext on the transforms of SharpFF.Util.Tx.</summary>
internal sealed class AVTXContext
{
    internal Fft? F; internal Mdct? M; internal Rdft? R; internal Dct? D; internal MdctInt32? I; internal Aac.EncMdct? E;
    internal float[] In = [], Out = [];
    internal int[] InI = [], OutI = [];
    internal int Src;
}

internal sealed class AVComplexFloat : ICStruct<AVComplexFloat>
{
    public float re, im;
    public void Clear() => re = im = 0;
    public void CopyFrom(AVComplexFloat o) => (re, im) = (o.re, o.im);
}

/// <summary>AVFloatDSPContext</summary>
internal sealed class AVFloatDSPContext
{
    private float[] _a = [], _b = [], _c = [], _d = [];

    private static float[] Load(ref float[] t, PF32 p, int n)
    {
        if (t.Length < n) t = new float[n];
        CLib.Floats(p, n, t);
        return t;
    }

    public void vector_fmul(PF32 d, PF32 a, PF32 b, int n)
    {
        int i = 0;
        for (; i <= n - 8; i += 8) CLib.Store8(d, i, CLib.Load8(a, i) * CLib.Load8(b, i));
        for (; i < n; i++) d[i] = a[i] * b[i];
    }
    public void vector_fmul_reverse(PF32 d, PF32 a, PF32 b, int n)
    {
        int i = 0;
        for (; i <= n - 8; i += 8) CLib.Store8(d, i, CLib.Load8(a, i) * Vector256.Shuffle(CLib.Load8(b, n - 8 - i), Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0)));
        for (; i < n; i++) d[i] = a[i] * b[n - 1 - i];
    }
    public void vector_fmul_add(PF32 d, PF32 a, PF32 b, PF32 c, int n)
    {
        int i = 0;
        for (; i <= n - 8; i += 8) CLib.Store8(d, i, CLib.Load8(a, i) * CLib.Load8(b, i) + CLib.Load8(c, i));
        for (; i < n; i++) d[i] = a[i] * b[i] + c[i];
    }
    public void vector_fmul_scalar(PF32 d, PF32 a, float mul, int n)
    {
        int i = 0;
        for (; i <= n - 8; i += 8) CLib.Store8(d, i, CLib.Load8(a, i) * mul);
        for (; i < n; i++) d[i] = a[i] * mul;
    }
    public void vector_fmac_scalar(PF32 d, PF32 a, float mul, int n)
    {
        int i = 0;
        for (; i <= n - 8; i += 8) CLib.Store8(d, i, CLib.Load8(d, i) + CLib.Load8(a, i) * mul);
        for (; i < n; i++) d[i] += a[i] * mul;
    }
    public void butterflies_float(PF32 a, PF32 b, int n)
    {
        int i = 0;
        for (; i <= n - 8; i += 8)
        {
            Vector256<float> x = CLib.Load8(a, i), y = CLib.Load8(b, i);
            CLib.Store8(a, i, x + y);
            CLib.Store8(b, i, x - y);
        }
        for (; i < n; i++) (a[i], b[i]) = (a[i] + b[i], a[i] - b[i]);
    }
    public void vector_fmul_window(PF32 dst, PF32 src0, PF32 src1, PF32 win, int len)
    {
        float[] a = Load(ref _a, src0, len), b = Load(ref _b, src1, len), w = Load(ref _c, win, 2 * len);
        if (_d.Length < 2 * len) _d = new float[2 * len];
        FloatDsp.MulWindow(_d, a, b, w, len);
        CLib.Put(dst, _d, 2 * len);
    }
    public float scalarproduct_float(PF32 a, PF32 b, int n)
    {
        var s = Vector256<float>.Zero;
        int i = 0;
        for (; i <= n - 8; i += 8) s += CLib.Load8(a, i) * CLib.Load8(b, i);
        float r = Vector256.Sum(s);
        for (; i < n; i++) r += a[i] * b[i];
        return r;
    }
}

/// <summary>AudioDSPContext</summary>
internal sealed class AudioDSPContext
{
    public void Clear() { }
    public void CopyFrom(AudioDSPContext o) => Saturate = o.Saturate;
    /// <summary>G.729 has a function of its own, where the sum does not wrap around.</summary>
    public bool Saturate;
    public int scalarproduct_int16(PS16 a, PS16 b, int n)
    {
        if (Saturate)
        {
            var wide = Vector256<long>.Zero;
            int k = 0;
            for (; k <= n - 16; k += 16)
            {
                var (al, ah) = Vector256.Widen(CLib.LoadS16(a, k));
                var (bl, bh) = Vector256.Widen(CLib.LoadS16(b, k));
                var (p0, p1) = Vector256.Widen(al * bl);
                var (p2, p3) = Vector256.Widen(ah * bh);
                wide += p0 + p1 + p2 + p3;
            }
            long sum = Vector256.Sum(wide);
            for (; k < n; k++) sum += a[k] * b[k];
            return (int)Math.Clamp(sum, int.MinValue, int.MaxValue);
        }
        var s = Vector256<int>.Zero;
        int i = 0;
        for (; i <= n - 16; i += 16) s += Vector256_MultiplyAdd(CLib.LoadS16(a, i), CLib.LoadS16(b, i));
        int r = Vector256.Sum(s);
        for (; i < n; i++) r += a[i] * b[i];
        return r;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Vector256_MultiplyAdd(Vector256<short> a, Vector256<short> b)
    {
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) return System.Runtime.Intrinsics.X86.Avx2.MultiplyAddAdjacent(a, b);
        var (al, ah) = Vector256.Widen(a);
        var (bl, bh) = Vector256.Widen(b);
        return al * bl + ah * bh;
    }
    public void vector_clip_int32(PS32 d, PS32 s, int min, int max, uint n) { for (int i = 0; i < n; i++) d[i] = Math.Clamp(s[i], min, max); }
    public void vector_clipf(PF32 d, PF32 s, int n, float min, float max) { for (int i = 0; i < n; i++) d[i] = s[i] > min ? s[i] < max ? s[i] : max : min; }
}

/// <summary>AVDownmixInfo: becomes side data when the frame leaves the decoder.</summary>
internal sealed class AVDownmixInfo
{
    public int preferred_downmix_type;
    public double center_mix_level, center_mix_level_ltrt, surround_mix_level, surround_mix_level_ltrt, lfe_mix_level;
    internal Util.SideData ToSideData() => new Util.DownmixInfo((Util.DownmixType)preferred_downmix_type, center_mix_level, center_mix_level_ltrt, surround_mix_level, surround_mix_level_ltrt, lfe_mix_level).ToSideData();
}

/// <summary>AudioFrameQueue on the queue of the port.</summary>
internal sealed class AudioFrameQueue
{
    internal Codec.AudioFrameQueue? Q;
    internal readonly Packet Tmp = new();
    public void Clear() => Q = null;
    public void CopyFrom(AudioFrameQueue o) => Q = o.Q;
    public int remaining_samples => Q?.RemainingSamples ?? 0;
    /// <summary>Not zero once a frame was added.</summary>
    public int frame_alloc => Q is { Used: true } ? 1 : 0;
    public int frame_count => Q?.Count ?? 0;
}

internal sealed class AVAudioFifo { internal byte[][] Data = []; internal int Bytes, Start, Count; }

/// <summary>SwrContext for DSD to planar float PCM only.</summary>
internal sealed class SwrContext { internal SwResample.Dsd2Pcm[] D = []; internal float[] Tmp = []; internal bool Planar; }

/// <summary>LPCContext on the port's analysis.</summary>
internal sealed class LPCContext
{
    internal LosslessAudio.Lpc L = new();
    public void Clear() => L = new();
    public void CopyFrom(LPCContext o) => L = o.L;
}

internal abstract partial class CLib
{
    // ---- float vectors on byte storage ----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> Load8(PF32 p, int i) => Vector256.Create((ReadOnlySpan<byte>)p.A.AsSpan(p.O + 4 * i, 32)).AsSingle();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Store8(PF32 p, int i, Vector256<float> v) => v.AsByte().CopyTo(p.A.AsSpan(p.O + 4 * i, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> LoadS16(PS16 p, int i) => Vector256.Create((ReadOnlySpan<byte>)p.A.AsSpan(p.O + 2 * i, 32)).AsInt16();
    internal static void Floats(PF32 p, int n, float[] d) => Bytes.Read(p.A.AsSpan(p.O, 4 * n), d.AsSpan(0, n));
    internal static void Put(PF32 p, float[] s, int n) => Bytes.Write(s.AsSpan(0, n), p.A.AsSpan(p.O, 4 * n));

    // ---- transforms ----
    public const int AV_TX_FLOAT_FFT = 0, AV_TX_FLOAT_MDCT = 1, AV_TX_INT32_MDCT = 5, AV_TX_FLOAT_RDFT = 6, AV_TX_FLOAT_DCT = 9;
    public const int AV_TX_FULL_IMDCT = 4;

    /// <summary>av_tx_init for the float FFT, MDCT, RDFT and DCT and the int32 MDCT.</summary>
    public static int av_tx_init(ref AVTXContext s, ref av_tx_fn fn, int type, int inv, int len, ref float scale, ulong flags) => TxInit(ref s, ref fn, type, inv != 0, len, scale, (flags & AV_TX_FULL_IMDCT) != 0);
    public static int av_tx_init(ref AVTXContext s, ref av_tx_fn fn, int type, int inv, int len, object? scale, ulong flags) => TxInit(ref s, ref fn, type, inv != 0, len, 1f, (flags & AV_TX_FULL_IMDCT) != 0);

    public static int av_tx_init(ref AVTXContext s, ref av_tx_fn fn, int type, int inv, int len, PU8 scale, ulong flags) => TxInit(ref s, ref fn, type, inv != 0, len, scale.IsNull ? 1f : scale.F32().V, (flags & AV_TX_FULL_IMDCT) != 0);

    private static int TxInit(ref AVTXContext s, ref av_tx_fn fn, int type, bool inv, int len, float scale, bool full)
    {
        s = new();
        switch (type)
        {
            case AV_TX_FLOAT_FFT: (s.F, s.In, s.Out) = (new(len, inv), new float[2 * len], new float[2 * len]); break;
            case AV_TX_FLOAT_MDCT when !inv && scale > 0 && (len >= 32 && int.IsPow2(len) || len % 15 == 0 && len >= 120 && int.IsPow2(len / 15)): (s.E, s.In, s.Out) = (new(len, scale), new float[2 * len], new float[len]); break; // encoders: the bits of the scalar C code
            case AV_TX_FLOAT_MDCT: (s.M, s.In, s.Out) = (new(len, inv, scale, full), new float[inv ? len : 2 * len], new float[inv && full ? 2 * len : len]); break;
            case AV_TX_INT32_MDCT: (s.I, s.InI, s.OutI) = (new(len, inv, scale, full), new int[inv ? len : 2 * len], new int[inv && full ? 2 * len : len]); break;
            case AV_TX_FLOAT_RDFT: (s.R, s.In, s.Out) = (new(len, inv, scale), new float[len + 2], new float[inv ? len : len + 2]); break;
            case AV_TX_FLOAT_DCT: (s.D, s.In, s.Out) = (new(len * 2, inv, scale), new float[len * 2 + 2], new float[len * 2 + 2]); break;
            default: return -1163346256;
        }
        fn = type == AV_TX_INT32_MDCT ? TxInt : TxFloat;
        return 0;
    }

    private static void TxFloat(AVTXContext c, PU8 d8, PU8 x8, long stride)
    {
        PF32 d = d8.F32(), x = x8.F32();
        // MDCT: the stride is that of the coefficients, input of the inverse and output of the forward transform
        bool forward = c.E is not null || c.M is not null && c.In.Length > c.Out.Length;
        if (c.M is not null && !forward && stride != 4)
            for (int i = 0; i < c.In.Length; i++) c.In[i] = x[(int)(i * stride / 4)];
        else Floats(x, Math.Min(c.In.Length, (x.A.Length - x.O) / 4), c.In);
        if (c.E is not null) c.E.Forward(c.In, c.Out);
        else if (c.M is not null) c.M.Transform(c.In, c.Out);
        else if (c.F is not null) c.F.Transform(c.In, c.Out);
        else if (c.R is not null) c.R.Transform(c.In, c.Out);
        else c.D!.Transform(c.In, c.Out);
        if (forward && stride != 4) { for (int i = 0; i < c.Out.Length; i++) d[(int)(i * stride / 4)] = c.Out[i]; return; }
        Put(d, c.Out, Math.Min(c.Out.Length, (d.A.Length - d.O) / 4));
    }

    private static void TxInt(AVTXContext c, PU8 d8, PU8 x8, long stride)
    {
        PS32 x = x8.S32();
        bool forward = c.InI.Length > c.OutI.Length;
        if (stride == 4 || forward) Bytes.Read(x.A.AsSpan(x.O, 4 * c.InI.Length), c.InI);
        else for (int i = 0; i < c.InI.Length; i++) c.InI[i] = x[(int)(i * stride / 4)];
        c.I!.Transform(c.InI, c.OutI);
        if (forward && stride != 4) { var o = d8.S32(); for (int i = 0; i < c.OutI.Length; i++) o[(int)(i * stride / 4)] = c.OutI[i]; return; }
        Bytes.Write(c.OutI, d8.A.AsSpan(d8.O, 4 * c.OutI.Length));
    }

    /// <summary>A transform between arrays of complex numbers.</summary>
    public static void c2cs_tx(AVTXContext c, av_tx_fn fn, SPtr<AVComplexFloat> d, SPtr<AVComplexFloat> x)
    {
        for (int i = 0; 2 * i < c.In.Length; i++) (c.In[2 * i], c.In[2 * i + 1]) = (x[i].re, x[i].im);
        if (c.F is not null) c.F.Transform(c.In, c.Out); else c.R!.Transform(c.In, c.Out);
        for (int i = 0; 2 * i < c.Out.Length; i++) (d[i].re, d[i].im) = (c.Out[2 * i], c.Out[2 * i + 1]);
    }
    public static void av_tx_uninit(ref AVTXContext s) => s = null!;

    // ---- DSP contexts ----
    public static AVFloatDSPContext avpriv_float_dsp_alloc(int bitexact) => new();
    public static void ff_audiodsp_init(AudioDSPContext c) { }
    public static void c2cs_saturate(AudioDSPContext c) => c.Saturate = true;
    /// <summary>ff_scalarproduct_float_c: strictly sequential.</summary>
    public static float ff_scalarproduct_float_c(PF32 a, PF32 b, int n) { float p = 0; for (int i = 0; i < n; i++) p += a[i] * b[i]; return p; }

    // ---- windows ----
    public static readonly SPtr<PF32> ff_sine_windows = SineWindows();
    public static readonly PF32 ff_sine_128 = ff_sine_windows[7];
    private static SPtr<PF32> SineWindows()
    {
        var r = SPtr<PF32>.New(14);
        for (int b = 5; b < 14; b++) ff_sine_window_init(r[b] = PF32.New(1 << b), 1 << b);
        return r;
    }
    public static void ff_init_ff_sine_windows(int index) { }
    public static void ff_sine_window_init(PF32 w, int n) { for (int i = 0; i < n; i++) w[i] = MathF.Sin((float)((i + 0.5) * (Math.PI / (2.0 * n)))); }
    public static readonly PU8 ff_reverse = PU8.Of([.. Enumerable.Range(0, 256).Select(static i => (byte)(((ulong)i * 0x0202020202UL & 0x010884422010UL) % 1023))]);

    // ---- encoders ----
    public static void ff_af_queue_init(AVCodecContext c, AudioFrameQueue q) => q.Q = new(c.sample_rate, c.time_base, c.initial_padding);
    public static void ff_af_queue_close(AudioFrameQueue q) { }
    public static int ff_af_queue_add(AudioFrameQueue q, AVFrame f) 
    {
        int n = f.nb_samples, discard = f.Trim is { } t ? System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(t.AsSpan(4)) : 0;
        q.Q!.Add(f.pts, discard > 0 && discard < n ? n - discard : n);
        return 0;
    }
    public static int ff_af_queue_remove(AudioFrameQueue q, int n, AVPacket p)
    {
        q.Tmp.SideData = null;
        q.Q!.Remove(n, q.Tmp);
        (p.pts, p.duration, p.Side) = (q.Tmp.Pts, q.Tmp.Duration, q.Tmp.SideData);
        return 0;
    }
    public static int ff_lpc_init(LPCContext c, int blocksize, int order, int type) => 0;
    public static void ff_lpc_end(LPCContext c) { }
    /// <summary>coefs has rows of 32 (MAX_LPC_ORDER) values.</summary>
    public static int ff_lpc_calc_coefs(LPCContext c, PS32 samples, int blocksize, int min, int max, int precision, PS32 coefs, PS32 shift, int type, int passes, int method, int minShift, int maxShift, int zeroShift)
    {
        int[] s = new int[blocksize], co = new int[32 * max], sh = new int[max];
        Bytes.Read(samples.A.AsSpan(samples.O, 4 * blocksize), s);
        int r = c.L.CalcCoefs(s, min, max, precision, co, sh, method, minShift, maxShift, zeroShift);
        for (int i = 32 * (min - 1); i < co.Length; i++) coefs[i] = co[i];
        for (int i = min - 1; i < max; i++) shift[i] = sh[i];
        return r;
    }

    // ---- samplefmt.h, dsd ----
    /// <summary>av_samples_get_buffer_size with align = 0: lines are padded to 32 samples.</summary>
    public static int av_samples_get_buffer_size(PS32 linesize, int channels, int n, int fmt, int align)
    {
        var f = (SampleFormat)fmt;
        if (align == 0) (align, n) = (1, MathUtil.Align(n, 32));
        int line = MathUtil.Align(n * f.BytesPerSample * (f.IsPlanar ? 1 : channels), align);
        if (!linesize.IsNull) linesize.V = line;
        return f.IsPlanar ? line * channels : line;
    }
    public static int av_samples_fill_arrays(SPtr<PU8> data, PS32 linesize, PU8 buf, int channels, int n, int fmt, int align)
    {
        int size = av_samples_get_buffer_size(linesize, channels, n, fmt, align);
        if (!((SampleFormat)fmt).IsPlanar) { data[0] = buf; return size; }
        for (int i = 0; i < channels; i++) data[i] = buf + i * (size / channels);
        return size;
    }
    public static int av_samples_alloc(SPtr<PU8> data, object? linesize, int channels, int n, int fmt, int align)
    {
        var f = (SampleFormat)fmt;
        if (!f.IsPlanar) { data[0] = PU8.New(n * channels * f.BytesPerSample); return 0; }
        for (int i = 0; i < channels; i++) data[i] = PU8.New(n * f.BytesPerSample);
        return 0;
    }
    public static int av_samples_copy(SPtr<PU8> dst, SPtr<PU8> src, int dstOffset, int srcOffset, int n, int channels, int fmt)
    {
        var f = (SampleFormat)fmt;
        int block = f.BytesPerSample * (f.IsPlanar ? 1 : channels);
        for (int i = 0; i < (f.IsPlanar ? channels : 1); i++) memcpy(dst[i] + dstOffset * block, src[i] + srcOffset * block, n * block);
        return 0;
    }
    /// <summary>av_samples_set_silence</summary>
    public static int av_samples_set_silence(SPtr<PU8> data, int offset, int n, int channels, int fmt)
    {
        for (int i = 0; i < (((SampleFormat)fmt).IsPlanar ? channels : 1); i++) av_samples_set_silence(ref data[i], offset, n, channels, fmt);
        return 0;
    }
    /// <summary>av_samples_set_silence of one plane.</summary>
    public static int av_samples_set_silence(ref PU8 data, int offset, int n, int channels, int fmt)
    {
        var f = (SampleFormat)fmt;
        int block = f.BytesPerSample * (f.IsPlanar ? 1 : channels);
        memset(data + offset * block, f is SampleFormat.U8 or SampleFormat.U8P ? 0x80 : 0, n * block);
        return 0;
    }
    public static int swr_alloc_set_opts2(ref SwrContext s, AVChannelLayout ol, int of, int orate, AVChannelLayout il, int inf, int irate, int off, object log)
    {
        if (of is not ((int)SampleFormat.FltP or (int)SampleFormat.Flt)) return -22;
        s = new() { D = [.. Enumerable.Range(0, il.nb_channels).Select(static _ => new SwResample.Dsd2Pcm())], Planar = of == (int)SampleFormat.FltP };
        return 0;
    }
    public static int swr_init(SwrContext s) => 0;
    public static void swr_free(ref SwrContext s) => s = null!;
    public static int swr_convert(SwrContext s, SPtr<PU8> o, int on, SPtr<PU8> i, int n)
    {
        if (s.Tmp.Length < n) s.Tmp = new float[n];
        for (int ch = 0; ch < s.D.Length; ch++)
        {
            s.D[ch].Translate((i[0] + ch).Bytes((n - 1) * s.D.Length + 1), s.D.Length, s.Tmp.AsSpan(0, n));
            if (s.Planar) Put(o[ch].F32(), s.Tmp, n);
            else { var q = o[0].F32(); for (int k = 0; k < n; k++) q[ch + k * s.D.Length] = s.Tmp[k]; }
        }
        return n;
    }

    // ---- nested decoders ----
    // ---- audio_fifo.h ----
    public static AVAudioFifo av_audio_fifo_alloc(int fmt, int channels, int n)
    {
        var f = (SampleFormat)fmt;
        var a = new AVAudioFifo { Data = new byte[f.IsPlanar ? channels : 1][], Bytes = f.BytesPerSample * (f.IsPlanar ? 1 : channels) };
        for (int i = 0; i < a.Data.Length; i++) a.Data[i] = new byte[Math.Max(n, 1) * a.Bytes];
        return a;
    }
    public static void av_audio_fifo_free(AVAudioFifo a) { }
    public static int av_audio_fifo_size(AVAudioFifo a) => a.Count;
    public static int av_audio_fifo_write(AVAudioFifo a, SPtr<PU8> data, int n)
    {
        int count = a.Count * a.Bytes, bytes = n * a.Bytes;
        if ((a.Start + a.Count + n) * a.Bytes > a.Data[0].Length)
        {
            for (int i = 0; i < a.Data.Length; i++)
            {
                var to = count + bytes > a.Data[i].Length ? new byte[2 * (count + bytes)] : a.Data[i];
                a.Data[i].AsSpan(a.Start * a.Bytes, count).CopyTo(to);
                a.Data[i] = to;
            }
            a.Start = 0;
        }
        for (int i = 0; i < a.Data.Length; i++) data[i].Bytes(bytes).CopyTo(a.Data[i].AsSpan(a.Start * a.Bytes + count));
        a.Count += n;
        return n;
    }
    public static int av_audio_fifo_read(AVAudioFifo a, SPtr<PU8> data, int n)
    {
        n = Math.Min(n, a.Count);
        for (int i = 0; i < a.Data.Length; i++) a.Data[i].AsSpan(a.Start * a.Bytes, n * a.Bytes).CopyTo(data[i].Bytes(n * a.Bytes));
        (a.Start, a.Count) = (a.Count == n ? 0 : a.Start + n, a.Count - n);
        return n;
    }

    // ---- opt.h, for nested decoders ----
    public static int av_opt_set(AVCodecContext c, string name, PS8 value, int flags) => 0;
    public static int av_opt_set_int(AVCodecContext c, string name, long value, int flags) { (c.InnerOptions ??= new())[name] = value.ToString(); return 0; }

    public static AVCodec avcodec_find_decoder(int id) => CodecRegistry.FindDecoder((CodecId)id) is { } d ? new() { id = id, name = d.Name, type = 1 } : null!;
    public static int av_dict_copy(ref AVDictionary d, AVDictionary? s, int flags)
    {
        if (s is null) return 0;
        (d ??= new()).Items.AddRange(s.Items);
        return 0;
    }
    /// <summary>Value of an AV_OPT_TYPE_DICT option: "key=value:key=value".</summary>
    public static AVDictionary ParseDict(string? v)
    {
        var d = new AVDictionary();
        foreach (var kv in (v ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
            if (kv.Split('=', 2) is [var k, var x]) d.Items.Add(new(k, x));
        return d;
    }
    public static void av_dict_free(ref AVDictionary d) => d = null!;
    public static void av_packet_free_side_data(AVPacket p) => (p.Side, p.side_data_elems, p.side_data) = (null, 0, default);
    public static int av_channel_layout_index_from_channel(AVChannelLayout l, int channel) => l.Layout.IndexOf(channel);
    public static ulong av_channel_layout_subset(AVChannelLayout l, ulong mask)
    {
        if (l.order is 1 or 3) return l.u.mask & mask;
        ulong r = 0;
        for (int i = 0; i < 64; i++)
            if ((mask & 1UL << i) != 0 && av_channel_layout_index_from_channel(l, i) >= 0) r |= 1UL << i;
        return r;
    }
    public static int ff_side_data_update_matrix_encoding(AVFrame f, int encoding)
    {
        av_frame_new_side_data(f, 3, 4).data.A[0] = (byte)encoding;
        return 0;
    }
    public static AVDownmixInfo av_downmix_info_update_side_data(AVFrame f) => f.Downmix = new();
    public static int av_channel_layout_compare(AVChannelLayout a, AVChannelLayout b) => a.nb_channels != b.nb_channels || a.order != b.order || a.order == 1 && a.u.mask != b.u.mask ? 1 : 0;

    /// <summary>Only for log messages.</summary>
    public static int av_channel_layout_describe(AVChannelLayout l, PS8 buf, ulong n) => 0;
    /// <summary>Value of an AV_OPT_TYPE_CHLAYOUT option.</summary>
    public static void SetLayout(AVChannelLayout l, string? s)
    {
        if (s is null) { l.Clear(); return; }
        if (!ChannelLayout.TryParse(s, out var x)) throw SharpFFException.InvalidArgument($"Invalid channel layout '{s}'");
        l.Set(x);
    }

    // ---- strings, windows ----
    public static PS8 av_strnstr(PS8 hay, string needle, ulong len)
    {
        for (int i = 0; (ulong)(i + needle.Length) <= len; i++)
        {
            int k = 0;
            while (k < needle.Length && hay[i + k] == needle[k]) k++;
            if (k == needle.Length) return hay + i;
        }
        return default;
    }
    /// <summary>av_bessel_i0</summary>
    public static double av_bessel_i0(double x)
    {
        ReadOnlySpan<double> p1 = [-2.2335582639474375249e+15, -5.5050369673018427753e+14, -3.2940087627407749166e+13, -8.4925101247114157499e+11, -1.1912746104985237192e+10, -1.0313066708737980747e+08, -5.9545626019847898221e+05, -2.4125195876041896775e+03, -7.0935347449210549190e+00, -1.5453977791786851041e-02, -2.5172644670688975051e-05, -3.0517226450451067446e-08, -2.6843448573468483278e-11, -1.5982226675653184646e-14, -5.2487866627945699800e-18,];
        ReadOnlySpan<double> q1 = [-2.2335582639474375245e+15, 7.8858692566751002988e+12, -1.2207067397808979846e+10, 1.0377081058062166144e+07, -4.8527560179962773045e+03, 1.0,];
        ReadOnlySpan<double> p2 = [-2.2210262233306573296e-04, 1.3067392038106924055e-02, -4.4700805721174453923e-01, 5.5674518371240761397e+00, -2.3517945679239481621e+01, 3.1611322818701131207e+01, -9.6090021968656180000e+00,];
        ReadOnlySpan<double> q2 = [-5.5194330231005480228e-04, 3.2547697594819615062e-02, -1.1151759188741312645e+00, 1.3982595353892851542e+01, -6.0228002066743340583e+01, 8.5539563258012929600e+01, -3.1446690275135491500e+01, 1.0,];
        if (x == 0) return 1.0;
        x = Math.Abs(x);
        if (x <= 15) return Poly(p1, x * x) / Poly(q1, x * x);
        double y = 1 / x - 1.0 / 15;
        return Math.Exp(x) / Math.Sqrt(x) * (Poly(p2, y) / Poly(q2, y));
        static double Poly(ReadOnlySpan<double> c, double x)
        {
            double sum = 0;
            for (int i = c.Length - 1; i >= 0; i--) sum = sum * x + c[i];
            return sum;
        }
    }

    // ---- libm ----
    public static double exp2(double x) => Math.Pow(2, x);
    public static float log10f(float x) => MathF.Log10(x);
    public static float log2f(float x) => MathF.Log2(x);
    public static float acosf(float x) => MathF.Acos(x);
    public static float truncf(float x) => MathF.Truncate(x);
    public static double atan(double x) => Math.Atan(x);
    public static float fminf(float a, float b) => a < b || float.IsNaN(b) ? a : b;
    public static float fmaxf(float a, float b) => a > b || float.IsNaN(b) ? a : b;
    public static float __builtin_inff() => float.PositiveInfinity;
    public static int __builtin_isfinite(double x) => double.IsFinite(x) ? 1 : 0;
    public static int __builtin_isinf_sign(double x) => double.IsPositiveInfinity(x) ? 1 : double.IsNegativeInfinity(x) ? -1 : 0;
    public static int __builtin_isnormal(double x) => double.IsNormal(x) ? 1 : 0;
    public static int __builtin_isnormal(float x) => float.IsNormal(x) ? 1 : 0;
    public static int __builtin_parity(uint x) => System.Numerics.BitOperations.PopCount(x) & 1;
    public static int __builtin_constant_p(object x) => 0;
}
