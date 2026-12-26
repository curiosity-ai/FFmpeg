// Port of the frame level of libavcodec/aac/aacdec_usac.c and of parse_fac_data in aacdec_lpd.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Aac;

/// <summary>AACUsacStereo.</summary>
internal sealed class UsacStereo
{
    public bool TnsOnLeftRight, PredictMid, UsePreviousFrame;
    public int MaskMode;
    public readonly bool[] Predicted = new bool[128];
    /// <summary>Prediction coefficients [group * MaxSfbStereo + band] of this and the previous frame.</summary>
    public float[] AlphaRe = new float[128], AlphaIm = new float[128], PreviousAlphaRe = new float[128], PreviousAlphaIm = new float[128];
    /// <summary>Like in the reference, bands above the coded ones keep their values from earlier frames.</summary>
    public readonly float[] Downmix = new float[1024], PreviousDownmix = new float[1024];
    public readonly float[] DownmixIm = new float[1024];

    public void Reset()
    {
        TnsOnLeftRight = PredictMid = UsePreviousFrame = false;
        MaskMode = 0;
        foreach (var a in (ReadOnlySpan<Array>)[Predicted, AlphaRe, AlphaIm, PreviousAlphaRe, PreviousAlphaIm, Downmix, PreviousDownmix]) Array.Clear(a);
    }
}

/// <summary>
/// Unified speech and audio coding (xHE-AAC). Like the reference: frequency domain coding with 2:1 SBR and complex stereo prediction.
/// Neither has linear prediction (LPD) or eSBR; MPS212 is rejected here, while the reference outputs its downmix.
/// </summary>
internal sealed partial class AacDecoder
{
    private Mdct? _mdct768, _mdct96;
    private readonly int _targetLevel;
    private bool _frameKey = true, _warnedLoudness;

    /// <summary>ff_aac_usac_decode_frame</summary>
    private bool DecodeUsac(ref BitReader br)
    {
        var usac = _oc.Usac!;
        bool independent = br.ReadBit(), audio = false;
        int singles = 0, pairs = 0, lfes = 0;
        foreach (ref var e in usac.Elements.AsSpan())
        {
            if (e.Type == UsacElementType.Ext)
            {
                SkipUsacExtension(ref br, e);
                continue;
            }
            var (type, id) = e.Type switch { UsacElementType.Cpe => (ElementType.Cpe, pairs++), UsacElementType.Lfe => (ElementType.Lfe, lfes++), _ => (ElementType.Sce, singles++) };
            var che = GetElement(type, id) ?? throw SharpFFException.InvalidData($"channel element {type}.{id} is not allocated");
            ReadCoreCoder(ref br, usac, e, che, independent, type == ElementType.Cpe);
            audio = true;
        }
        _frameKey = independent;
        if (!audio)
        {
            _frameSamples = 0;
            return false;
        }
        int samples = usac.FrameLength << (usac.Sbr ? 1 : 0);
        if (_oc.Status != ConfigStatus.None)
        {
            Par.SampleRate = _oc.M4.ExtSampleRate;
            Par.FrameSize = samples;
            Par.SeekPreroll = Math.Max(Par.SeekPreroll, samples);
            _oc.Status = ConfigStatus.Locked;
        }
        _frameSamples = samples;
        if (singles == 2 && _oc.Layout == ChannelLayout.Stereo) _frameDmono = _dmono;
        if (_targetLevel != 0)
        {
            if (usac.LoudnessMethodValue >= 0)
            {
                float gain = MathF.Pow(10, (_targetLevel - (-57.75f + 0.25f * usac.LoudnessMethodValue)) / 20);
                foreach (var o in _outputs.AsSpan(0, _oc.Layout.Channels))
                    if (o is not null) FloatDsp.MulScalar(o.Output.AsSpan(0, samples), o.Output.AsSpan(0, samples), gain);
            }
            else if (!_warnedLoudness)
            {
                _warnedLoudness = true;
                Log.Warn("target_level set but no program/anchor loudness measurement available; normalization skipped");
            }
        }
        return true;
    }

    /// <summary>parse_ext_ele: no supported extension has a payload that changes the output.</summary>
    private static void SkipUsacExtension(ref BitReader br, in UsacElement e)
    {
        if (!br.ReadBit()) return; // usacExtElementPresent
        uint length = e.ExtDefaultLength;
        if (!br.ReadBit()) // usacExtElementUseDefaultLength
        {
            length = br.Read(8);
            if (length == 255) length += br.Read(16) - 2;
        }
        if (length == 0) return;
        if (e.ExtFragments) br.Skip(2); // start, stop
        if (br.BitsLeft < 8L * length) throw SharpFFException.InvalidData("Extension payload is not in the frame");
        br.Skip((int)length * 8);
    }

    /// <summary>decode_usac_core_coder</summary>
    private void ReadCoreCoder(ref BitReader br, UsacConfig usac, in UsacElement e, ChannelElement che, bool independent, bool pair)
    {
        int channels = pair ? 2 : 1;
        bool commonWindow = false;
        int lpd = 0;
        for (int ch = 0; ch < channels; ch++)
        {
            var sce = ch == 0 ? che.Ch0 : che.Ch1;
            sce.Tns.Present = false;
            (sce.Usac ??= new()).TnsPresent = false;
            lpd |= br.ReadBit1() << ch; // core_mode
        }
        if (pair && lpd == 0) commonWindow = ReadUsacStereo(ref br, usac, e, che, independent);

        for (int ch = 0; ch < channels; ch++)
        {
            var sce = ch == 0 ? che.Ch0 : che.Ch1;
            var ics = sce.Ics;
            var ue = sce.Usac!;
            // a channel in front of an LPD channel still updates its state for the next frame
            if ((lpd >> ch & 1) != 0) throw SharpFFException.NotSupported("AAC USAC LPD");
            if (!pair || lpd != 0) ue.TnsPresent = br.ReadBit();
            int gain = (int)br.Read(8);
            ue.NoiseLevel = 0;
            if (e.NoiseFill)
            {
                ue.NoiseLevel = (int)br.Read(3);
                ue.NoiseOffset = (int)br.Read(5);
            }
            if (!commonWindow)
            {
                ReadUsacWindow(ref br, ics);
                ReadUsacBands(ref br, ics, ue);
                SetupUsacWindow(sce, usac.FrameLength);
            }
            if (e.TimeWarp && br.ReadBit()) throw TimeWarping();
            ReadUsacScalefactors(ref br, sce, gain);
            if (ue.TnsPresent)
            {
                sce.Tns.Present = true;
                ReadTns(sce.Tns, ics, ref br);
            }
            bool reset = independent || br.ReadBit(), eight = ics.Sequence == WindowSequence.EightShort; // arith_reset_flag
            Array.Clear(sce.Coeffs);
            int length = ics.SwbOffset[ics.MaxSfb], n = eight ? usac.FrameLength / 8 : usac.FrameLength;
            for (int w = 0; w < ics.WindowCount; w++) ue.ReadSpectrum(ref br, sce.Coeffs.AsSpan(w * 128, n), reset && w == 0, length, n);
            if (br.ReadBit()) SkipFacData(ref br, usac.FrameLength / (eight ? 16 : 8));
        }

        // The reference handles LFE as a single channel here.
        var type = pair ? ElementType.Cpe : ElementType.Sce;
        if (usac.Sbr && e.Type != UsacElementType.Lfe) che.Sbr.ReadUsac(ref br, e.Sbr, _oc.M4.ExtSampleRate, type, independent);
        UsacToSamples(che, usac.FrameLength, pair, commonWindow);
        if (usac.Sbr) ApplySbr(che.Sbr, che, type, false);
    }

    private static SharpFFException TimeWarping() => SharpFFException.NotSupported("AAC USAC timewarping");

    /// <summary>ff_aac_parse_fac_data: forward aliasing cancellation is only needed next to LPD frames.</summary>
    private static void SkipFacData(ref BitReader br, int length)
    {
        br.Skip(7); // fac_gain
        if (length / 8 > 8) throw SharpFFException.NotSupported("FAC length");
        for (int i = 0; i < length / 8; i++)
        {
            int qn = 0;
            while (qn < 68 && br.ReadBit()) qn++;
            if (qn != 0) qn++;
            int nk = qn > 4 ? (qn - 3) / 2 : 0;
            if (nk > 25) throw SharpFFException.NotSupported("FAC codebook");
            br.Skip(4 * (qn - nk * 2) + 8 * nk);
        }
    }

    private static void ReadUsacWindow(ref BitReader br, IndividualChannelStream ics)
    {
        ics.PreviousSequence = ics.Sequence;
        ics.Sequence = (WindowSequence)br.Read(2);
        ics.PreviousKbd = ics.Kbd;
        ics.Kbd = br.ReadBit();
    }

    private static void ReadUsacBands(ref BitReader br, IndividualChannelStream ics, UsacChannel ue)
    {
        bool eight = ics.Sequence == WindowSequence.EightShort;
        ics.MaxSfb = (int)br.Read(eight ? 4 : 6);
        if (eight) ue.Grouping = (int)br.Read(7);
    }

    /// <summary>setup_sce</summary>
    private void SetupUsacWindow(SingleChannelElement sce, int frameLength)
    {
        var ics = sce.Ics;
        int index = _oc.M4.SamplingIndex;
        bool is768 = frameLength == 768;
        sce.Usac!.PreviousGroupCount = Math.Max(ics.GroupCount, 1);
        ics.GroupCount = 1;
        ics.GroupLength[0] = 1;
        if (ics.Sequence == WindowSequence.EightShort)
        {
            ics.SwbOffset = is768 ? UsacTables.SwbOffset96[index] : AacTables.SwbOffset128[index];
            ics.SwbCount = is768 ? UsacTables.NumSwb96[index] : AacTables.NumSwb128[index];
            ics.TnsMaxBands = UsacTables.TnsMaxBands128[index];
            for (int j = 6; j >= 0; j--)
            {
                if ((sce.Usac.Grouping >> j & 1) != 0) ics.GroupLength[ics.GroupCount - 1]++;
                else ics.GroupLength[ics.GroupCount++] = 1;
            }
            ics.WindowCount = 8;
        }
        else
        {
            ics.SwbOffset = is768 ? UsacTables.SwbOffset768[index] : AacTables.SwbOffset1024[index];
            ics.SwbCount = is768 ? UsacTables.NumSwb768[index] : AacTables.NumSwb1024[index];
            ics.TnsMaxBands = UsacTables.TnsMaxBands1024[index];
            ics.WindowCount = 1;
        }
        if (ics.MaxSfb > ics.SwbCount)
        {
            ics.MaxSfb = 0;
            throw SharpFFException.InvalidData("Number of scalefactor bands in group exceeds limit");
        }
        sce.BandTypes.AsSpan().Fill(BandType.Esc);
    }

    /// <summary>decode_usac_scale_factors</summary>
    private static void ReadUsacScalefactors(ref BitReader reader, SingleChannelElement sce, int gain)
    {
        var br = reader;
        var vlc = AacCommon.ScalefactorVlc;
        var sfo = sce.ScalefactorOffsets.AsSpan(0, sce.Ics.GroupCount * sce.Ics.MaxSfb);
        for (int i = 0; i < sfo.Length; i++)
        {
            if (i != 0) gain += br.ReadVlc(vlc) - 60;
            if ((uint)gain > 255) throw SharpFFException.InvalidData("Scalefactor out of range.");
            sfo[i] = gain - 100;
        }
        reader = br;
    }

    // ---------------------------------------------------------------- stereo

    /// <summary>decode_usac_stereo_info; returns common_window.</summary>
    private bool ReadUsacStereo(ref BitReader br, UsacConfig usac, in UsacElement e, ChannelElement cpe, bool independent)
    {
        var us = cpe.UsacStereo ??= new();
        SingleChannelElement sce1 = cpe.Ch0, sce2 = cpe.Ch1;
        IndividualChannelStream ics1 = sce1.Ics, ics2 = sce2.Ics;
        // the values of this frame are always propagated to the next one
        Array.Clear(us.AlphaRe);
        Array.Clear(us.AlphaIm);
        bool tns = br.ReadBit(), common = br.ReadBit();
        if (!common || independent) ClearPrevious(us);
        if (common)
        {
            ReadUsacWindow(ref br, ics1);
            (ics2.PreviousSequence, ics2.Sequence) = (ics2.Sequence, ics1.Sequence);
            (ics2.PreviousKbd, ics2.Kbd) = (ics2.Kbd, ics1.Kbd);
            bool eight = ics1.Sequence == WindowSequence.EightShort;
            if (eight != (ics1.PreviousSequence == WindowSequence.EightShort) || eight != (ics2.PreviousSequence == WindowSequence.EightShort)) ClearPrevious(us);
            ReadUsacBands(ref br, ics1, sce1.Usac!);
            ics2.MaxSfb = ics1.MaxSfb;
            sce2.Usac!.Grouping = sce1.Usac!.Grouping;
            if (!br.ReadBit()) ics2.MaxSfb = (int)br.Read(eight ? 4 : 6); // common_max_sfb
            SetupUsacWindow(sce1, usac.FrameLength);
            SetupUsacWindow(sce2, usac.FrameLength);

            int bands = cpe.MaxSfbStereo = Math.Max(ics1.MaxSfb, ics2.MaxSfb);
            us.MaskMode = (int)br.Read(2);
            cpe.MsMask.AsSpan().Fill(us.MaskMode == 2);
            if (us.MaskMode == 1)
                foreach (ref bool m in cpe.MsMask.AsSpan(0, ics1.GroupCount * bands)) m = br.ReadBit();
            else if (us.MaskMode == 3) ReadPrediction(ref br, us, cpe, independent);
        }
        if (e.TimeWarp) throw TimeWarping();

        us.TnsOnLeftRight = false;
        if (!tns) return common;
        bool commonTns = common && br.ReadBit();
        us.TnsOnLeftRight = br.ReadBit();
        if (commonTns)
        {
            ReadTns(sce1.Tns, ics1, ref br);
            sce1.Tns.FilterCount.CopyTo(sce2.Tns.FilterCount);
            sce1.Tns.Length.CopyTo(sce2.Tns.Length);
            sce1.Tns.Order.CopyTo(sce2.Tns.Order);
            sce1.Tns.Backward.CopyTo(sce2.Tns.Backward);
            sce1.Tns.Coef.CopyTo(sce2.Tns.Coef);
            sce1.Tns.Present = sce2.Tns.Present = true;
        }
        else if (br.ReadBit()) sce1.Usac!.TnsPresent = sce2.Usac!.TnsPresent = true;
        else sce1.Usac!.TnsPresent = !(sce2.Usac!.TnsPresent = br.ReadBit());
        return common;
    }

    private static void ClearPrevious(UsacStereo us)
    {
        Array.Clear(us.PreviousAlphaRe);
        Array.Clear(us.PreviousAlphaIm);
    }

    /// <summary>decode_usac_stereo_cplx: complex prediction data, coded for pairs of bands.</summary>
    private static void ReadPrediction(ref BitReader br, UsacStereo us, ChannelElement cpe, bool independent)
    {
        var ics = cpe.Ch0.Ics;
        int groups = ics.GroupCount, bands = cpe.MaxSfbStereo;
        var used = us.Predicted;
        if (br.ReadBit()) used.AsSpan(0, groups * bands).Fill(true); // cplx_pred_all
        else
            for (int g = 0; g < groups; g++)
                for (int sfb = 0; sfb < bands; sfb += 2)
                {
                    bool u = used[g * bands + sfb] = br.ReadBit();
                    if (sfb + 1 < bands) used[g * bands + sfb + 1] = u;
                }
        us.PredictMid = br.ReadBit();
        bool complex = br.ReadBit();
        us.UsePreviousFrame = complex && !independent && br.ReadBit();
        bool deltaTime = !independent && br.ReadBit();
        var vlc = AacCommon.ScalefactorVlc;
        float[] re = us.AlphaRe, im = us.AlphaIm;
        for (int g = 0; g < groups; g++)
            for (int sfb = 0; sfb < bands; sfb += 2)
            {
                float r = 0, i = 0;
                int at = g * bands + sfb;
                if (deltaTime)
                {
                    if (g != 0) (r, i) = (re[at - bands], im[at - bands]);
                    else
                    {   // for consecutive short blocks, the last group of the previous frame
                        int group = ics.Sequence == WindowSequence.EightShort && ics.PreviousSequence == WindowSequence.EightShort ? cpe.Ch0.Usac!.PreviousGroupCount - 1 : 0;
                        (r, i) = (us.PreviousAlphaRe[group * bands + sfb], us.PreviousAlphaIm[group * bands + sfb]);
                    }
                }
                else if (sfb != 0) (r, i) = (re[at - 1], im[at - 1]);
                if (used[at])
                {
                    r += (60 - br.ReadVlc(vlc)) * 0.1f;
                    if (complex) i += (60 - br.ReadVlc(vlc)) * 0.1f;
                }
                else r = i = 0;
                (re[at], im[at]) = (r, i);
                if (sfb + 1 < bands) (re[at + 1], im[at + 1]) = (r, i);
            }
    }

    /// <summary>complex_stereo_downmix_cur (all = false) and complex_stereo_downmix_prev (all = true).</summary>
    private static void Downmix(UsacStereo us, ChannelElement cpe, bool all)
    {
        var ics = cpe.Ch0.Ics;
        var downmix = all ? us.PreviousDownmix : us.Downmix;
        float sign = us.PredictMid ? -1 : 1;
        for (int g = 0, window = 0, idx = 0; g < ics.GroupCount; window += ics.GroupLength[g++])
            for (int sfb = 0; sfb < cpe.MaxSfbStereo; sfb++, idx++)
                for (int w = window; w < window + ics.GroupLength[g]; w++)
                {
                    int start = w * 128 + ics.SwbOffset[sfb], size = ics.SwbOffset[sfb + 1] - ics.SwbOffset[sfb];
                    ReadOnlySpan<float> c1 = cpe.Ch0.Coeffs.AsSpan(start, size), c2 = cpe.Ch1.Coeffs.AsSpan(start, size);
                    var d = downmix.AsSpan(start, size);
                    if (all || us.Predicted[idx])
                        for (int z = 0; z < d.Length; z++) d[z] = 0.5f * (c1[z] + sign * c2[z]);
                    else c1.CopyTo(d);
                }
    }

    /// <summary>complex_stereo_interpolate_imag: adds the estimated MDST spectrum; samples outside of re are mirrored.</summary>
    private static void InterpolateImaginary(Span<float> im, ReadOnlySpan<float> re, ReadOnlySpan<float> f, float even)
    {
        int n = im.Length;
        float f0 = f[0], f1 = f[1], f2 = f[2], f3 = f[3], f4 = f[4], f5 = f[5], f6 = f[6];
        Edge(im, re, f, 0, even);
        Edge(im, re, f, 1, 1);
        Edge(im, re, f, 2, even);
        Edge(im, re, f, n - 3, 1);
        Edge(im, re, f, n - 2, even);
        Edge(im, re, f, n - 1, 1);
        int i = 3;
        if (Vector.IsHardwareAccelerated)
        {
            Span<float> signs = stackalloc float[Vector<float>.Count];
            for (int k = 0; k < signs.Length; k++) signs[k] = (k & 1) != 0 ? even : 1; // i starts odd
            var factor = new Vector<float>(signs);
            for (; i <= n - 3 - Vector<float>.Count; i += Vector<float>.Count)
            {
                var s = f6 * V(re, i - 3) + f5 * V(re, i - 2) + f4 * V(re, i - 1) + f3 * V(re, i) + f2 * V(re, i + 1) + f1 * V(re, i + 2) + f0 * V(re, i + 3);
                var d = im.Slice(i, Vector<float>.Count);
                (new Vector<float>(d) + s * factor).CopyTo(d);
            }
        }
        for (; i < n - 3; i++)
            im[i] += (f6 * re[i - 3] + f5 * re[i - 2] + f4 * re[i - 1] + f3 * re[i] + f2 * re[i + 1] + f1 * re[i + 2] + f0 * re[i + 3]) * ((i & 1) != 0 ? 1 : even);

        static Vector<float> V(ReadOnlySpan<float> s, int i) => new(s.Slice(i, Vector<float>.Count));
        static void Edge(Span<float> im, ReadOnlySpan<float> re, ReadOnlySpan<float> f, int i, float factor)
        {
            float s = 0;
            for (int k = -3; k <= 3; k++)
            {
                int at = i + k;
                if (at < 0) at = -1 - at;
                else if (at >= re.Length) at = 2 * re.Length - 1 - at;
                s += f[3 - k] * re[at];
            }
            im[i] += s * factor;
        }
    }

    /// <summary>complex_stereo_get_filter</summary>
    private static ReadOnlySpan<float> MdstFilter(IndividualChannelStream ics, bool previous)
    {
        int window, shape;
        if (previous) (window, shape) = (ics.Sequence == WindowSequence.LongStop ? 1 : 0, ics.PreviousKbd ? 1 : 0);
        else
        {
            window = ics.Sequence switch { WindowSequence.LongStart => 1, WindowSequence.LongStop => 2, _ => 0 };
            shape = ics.Kbd == ics.PreviousKbd ? ics.Kbd ? 1 : 0 : ics.PreviousKbd ? 2 : 3;
        }
        return UsacTables.MdstFilter.Slice((window * 4 + shape) * 7, 7);
    }

    /// <summary>apply_complex_stereo</summary>
    private static void ApplyComplexPrediction(UsacStereo us, ChannelElement cpe)
    {
        var ics = cpe.Ch0.Ics;
        for (int g = 0, window = 0, idx = 0; g < ics.GroupCount; window += ics.GroupLength[g++])
            for (int sfb = 0; sfb < cpe.MaxSfbStereo; sfb++, idx++)
            {
                if (!us.Predicted[idx]) continue;
                float re = us.AlphaRe[idx], im = us.AlphaIm[idx];
                for (int w = window; w < window + ics.GroupLength[g]; w++)
                {
                    int start = w * 128 + ics.SwbOffset[sfb], size = ics.SwbOffset[sfb + 1] - ics.SwbOffset[sfb];
                    Span<float> c1 = cpe.Ch0.Coeffs.AsSpan(start, size), c2 = cpe.Ch1.Coeffs.AsSpan(start, size), d = us.DownmixIm.AsSpan(start, size);
                    for (int z = 0; z < d.Length; z++)
                    {
                        float residual = c2[z] - re * c1[z] - im * d[z], main = c1[z];
                        (c1[z], c2[z]) = us.PredictMid ? (residual + main, residual - main) : (main + residual, main - residual);
                    }
                }
            }
    }

    // ---------------------------------------------------------------- spectrum

    /// <summary>spectrum_scale: noise filling and scalefactors.</summary>
    private static void ScaleUsacSpectrum(SingleChannelElement sce, int frameLength)
    {
        var ics = sce.Ics;
        var ue = sce.Usac!;
        bool noise = ue.NoiseLevel != 0;
        float level = MathF.Pow(2, (ue.NoiseLevel - 14.0f) / 3.0f);
        int noiseStart = frameLength == 768 ? 120 : 160, noiseOffset = ue.NoiseOffset - 16;
        if (ics.Sequence == WindowSequence.EightShort) noiseStart /= 8;
        uint seed = ue.NoiseSeed;
        ReadOnlySpan<float> pow = AacCommon.Pow2Sf;
        for (int g = 0, window = 0, idx = 0; g < ics.GroupCount; window += ics.GroupLength[g++])
            for (int sfb = 0; sfb < ics.MaxSfb; sfb++, idx++)
            {
                int start = window * 128 + ics.SwbOffset[sfb], size = ics.SwbOffset[sfb + 1] - ics.SwbOffset[sfb], offset = sce.ScalefactorOffsets[idx];
                if (noise && ics.SwbOffset[sfb] >= noiseStart)
                {
                    bool zero = true;
                    for (int w = 0; w < ics.GroupLength[g]; w++)
                        foreach (ref float c in sce.Coeffs.AsSpan(start + w * 128, size))
                        {
                            if (c != 0)
                            {
                                zero = false;
                                continue;
                            }
                            seed = seed * 69069 + 5;
                            c = (seed & 0x10000) != 0 ? -level : level;
                        }
                    if (zero) offset = Math.Max(offset + noiseOffset, -200);
                }
                float scale = -pow[offset + AacCommon.Pow2SfZero];
                for (int w = 0; w < ics.GroupLength[g]; w++)
                {
                    var c = sce.Coeffs.AsSpan(start + w * 128, size);
                    FloatDsp.MulScalar(c, c, scale);
                }
            }
        ue.NoiseSeed = seed;
    }

    /// <summary>spectrum_decode</summary>
    private void UsacToSamples(ChannelElement che, int frameLength, bool pair, bool commonWindow)
    {
        ScaleUsacSpectrum(che.Ch0, frameLength);
        if (pair) ScaleUsacSpectrum(che.Ch1, frameLength);
        bool tnsLater = true;
        if (pair)
        {
            var us = che.UsacStereo!;
            tnsLater = us.TnsOnLeftRight;
            if (commonWindow)
            {
                if (!tnsLater) ApplyTns(che);
                if (us.MaskMode == 3)
                {
                    var im = us.DownmixIm.AsSpan(0, frameLength);
                    Downmix(us, che, false);
                    Downmix(us, che, true); // the reference takes the coefficients of the current frame here, too
                    im.Clear();
                    InterpolateImaginary(im, us.Downmix.AsSpan(0, frameLength), MdstFilter(che.Ch0.Ics, false), 1);
                    if (us.UsePreviousFrame)
                        InterpolateImaginary(im, us.PreviousDownmix.AsSpan(0, frameLength), MdstFilter(che.Ch0.Ics, true), -1);
                    ApplyComplexPrediction(us, che);
                }
                else if (us.MaskMode != 0) ApplyMidSide(che);
            }
            (us.PreviousAlphaRe, us.AlphaRe) = (us.AlphaRe, us.PreviousAlphaRe);
            (us.PreviousAlphaIm, us.AlphaIm) = (us.AlphaIm, us.PreviousAlphaIm);
        }
        if (tnsLater) ApplyTns(che);
        ImdctAndWindow(che.Ch0);
        if (pair) ImdctAndWindow(che.Ch1);

        static void ApplyTns(ChannelElement che)
        {
            if (che.Ch0.Tns.Present) AacDecoder.ApplyTns(che.Ch0.Coeffs, che.Ch0.Tns, che.Ch0.Ics, true);
            if (che.Ch1.Tns.Present) AacDecoder.ApplyTns(che.Ch1.Coeffs, che.Ch1.Tns, che.Ch1.Ics, true);
        }
    }
}
