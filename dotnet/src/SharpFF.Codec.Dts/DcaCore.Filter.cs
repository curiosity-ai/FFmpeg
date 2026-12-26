// Port of the synthesis part of libavcodec/dca_core.c (LGPL-2.1-or-later).
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

internal sealed partial class DcaCore
{
    private readonly DcaSynth[] _synth = [.. Enumerable.Range(0, MaxChannels).Select(static _ => new DcaSynth())];
    private readonly Mdct _imdct32 = new(32, true), _imdct64 = new(64, true);
    private float _lfeHistFloat;
    private int _lfeHistFixed, _filterMode = 0;
    private readonly float[]?[] _outF = new float[SpeakerCount][];
    /// <summary>Fixed-point output per speaker, also used by XLL residuals.</summary>
    public readonly int[]?[] Output = new int[SpeakerCount][];
    public int PcmSamples, OutputRate;
    private readonly int[] _remap = new int[SpeakerCount];
    public bool FixedMode => (_filterMode & 2) != 0;

    private static T[] Buffer<T>(ref T[]? b, int n)
    {
        if (b is null || b.Length < n) b = new T[n];
        return b;
    }

    private int SpeakerOf(int ch)
    {
        int pos = DcaTables.DcaChannels[_audioMode];
        bool xxch = (_extMask & (CssXxch | ExssXxch)) != 0;
        if (ch < pos)
        {
            int spkr = ChannelSpeaker[_audioMode * 5 + ch];
            if (!xxch || (_xxchCoreMask & 1 << spkr) != 0) return spkr;
            if (spkr == Ls && (_xxchCoreMask & 1 << Lss) != 0) return Lss;
            if (spkr == Rs && (_xxchCoreMask & 1 << Rss) != 0) return Rss;
            return -1;
        }
        if ((_extMask & CssXch) != 0 && ch == pos) return Cs;
        if (xxch)
            for (int spkr = Cs; spkr < _xxchMaskBits; spkr++)
                if ((_xxchSpkrMask & 1 << spkr) != 0 && pos++ == ch) return spkr;
        return -1;
    }

    private void EraseDspHistory()
    {
        foreach (var s in _synth) s.Clear();
        _lfeHistFixed = 0;
        _lfeHistFloat = 0;
    }

    private void SetFilterMode(int mode)
    {
        if (_filterMode == mode) return;
        EraseDspHistory();
        _filterMode = mode;
    }

    private int SpeakerChecked(int ch)
    {
        int s = SpeakerOf(ch);
        return s >= 0 && (ChMask & 1 << s) != 0 ? s : throw SharpFFException.InvalidArgument("DTS: channel without speaker");
    }

    /// <summary>ff_dca_core_filter_fixed; x96Synth: 1 forces, -1 forbids the 64 band filter.</summary>
    public void FilterFixed(int x96Synth)
    {
        int x96Channels = 0;
        if (x96Synth == 0 && (_extMask & (CssX96 | ExssX96)) != 0)
        {
            x96Channels = _x96Channels;
            x96Synth = 1;
        }
        int x = Math.Max(x96Synth, 0), n = 32 << x;
        OutputRate = SampleRate << x;
        int nsamples = PcmSamples = (_h.PcmBlocks * 32) << x;
        for (int s = 0; s < SpeakerCount; s++) if ((ChMask & 1 << s) != 0) Buffer(ref Output[s], nsamples);
        SetFilterMode(x | 2);
        var coeff = x != 0 ? DcaTables.DcaFir64bandsFixed : _h.FilterPerfect ? DcaTables.DcaFir32bandsPerfectFixed : DcaTables.DcaFir32bandsNonperfectFixed;
        Span<int> input = stackalloc int[n];
        for (int ch = 0; ch < Channels; ch++)
        {
            Span<int> o = Output[SpeakerChecked(ch)];
            input.Clear();
            for (int j = 0; j < _h.PcmBlocks; j++)
            {
                Gather(_sub, ch, j, input[..32]);
                if (ch < x96Channels)
                {
                    int at = _sub96.At(ch, 0) + j;
                    for (int i = 0; i < 32; i++, at += _sub96.Stride) input[i] += _sub96.Data[at];
                    for (int i = 32; i < 64; i++, at += _sub96.Stride) input[i] = _sub96.Data[at];
                }
                _synth[ch].FilterFixed(o.Slice(j * n, n), input, coeff);
            }
        }
        if (_h.LfePresent != 0)
        {
            if (_h.LfePresent == 1) throw SharpFFException.InvalidArgument("Fixed point mode doesn't support LFF=1");
            Span<int> lfe = Output[Lfe1];
            var o = x != 0 ? lfe[(nsamples / 2)..] : lfe;
            DcaDsp.LfeFirFixed(o, _lfe, LfeHistory, DcaTables.DcaLfeFir64Fixed, _h.PcmBlocks);
            if (x != 0) DcaDsp.LfeX96Fixed(lfe, o, ref _lfeHistFixed, nsamples / 2);
            _lfe.AsSpan(_h.PcmBlocks >> 1, LfeHistory).CopyTo(_lfe);
        }
    }

    private static void Gather(in Bank bank, int ch, int j, Span<int> d)
    {
        int at = bank.At(ch, 0) + j, stride = bank.Stride;
        var data = bank.Data;
        for (int i = 0; i < d.Length; i++, at += stride) d[i] = data[at];
    }

    private bool SumDiffFront => (_h.SumDiffFront && _audioMode > 0) || _audioMode == 3;

    private Frame FixedFrame(int requestMask, ChannelLayout layout)
    {
        if ((_dca.PacketMask & DcaDecoder.PacketXll) == 0) FilterFixed(0);
        int n = PcmSamples;
        var par = _dca.Par;
        (par.SampleRate, par.SampleFormat, par.BitsPerRawSample) = (OutputRate, SampleFormat.S32P, 24);
        if ((_h.PcmrCode & 1) != 0 && (_extMask & CssXch) != 0 && _audioMode >= 8)
        {
            Span<int> l = O(Ls), r = O(Rs), c = O(Cs);
            for (int i = 0; i < n; i++)
            {
                int cs = DcaDsp.Mul(c[i], 5931520, 23);
                l[i] -= cs;
                r[i] -= cs;
            }
        }
        if ((_extMask & (CssXxch | ExssXxch)) != 0 && _xxchDmixEmbedded)
        {
            int at = 0, first = DcaTables.DcaChannels[_audioMode];
            for (int s = 0; s < _xxchMaskBits; s++) if ((_xxchCoreMask & 1 << s) != 0) DcaDsp.Scale(O(s), _xxchScaleInv, 16);
            for (int ch = first; ch < Channels; ch++)
            {
                int src = SpeakerChecked(ch);
                for (int s = 0; s < _xxchMaskBits; s++)
                {
                    if ((_xxchDmixMask[ch - first] & 1 << s) == 0) continue;
                    int coeff = DcaDsp.Mul(_xxchDmixCoeff[at++], _xxchScaleInv, 16);
                    if (coeff != 0) DcaDsp.MulSub(O(s), O(src), coeff, 15);
                }
            }
        }
        if ((_extMask & (CssXxch | CssXch | ExssXxch)) == 0)
        {
            if (SumDiffFront) DcaDsp.Butterflies(O(L), O(R));
            if (_h.SumDiffSurround && _audioMode >= 8) DcaDsp.Butterflies(O(Ls), O(Rs));
        }
        if (requestMask != ChMask) DownmixStereo(Output, 0, _dmixCoeff, n, ChMask);
        var f = _dca.CreateFrame();
        f.AllocAudio(SampleFormat.S32P, layout, n, OutputRate);
        for (int i = 0; i < layout.Channels; i++) WriteS32(O(_remap[i]), f.AudioData(i), 0);
        return f;

        Span<int> O(int s) => Output[s].AsSpan(0, n);
    }

    /// <summary>clip23(sample &lt;&lt; shift) &lt;&lt; 8 as bytes; the samples are overwritten.</summary>
    public static void WriteS32(Span<int> s, Span<byte> d, int shift)
    {
        for (int i = 0; i < s.Length; i++) s[i] = DcaDsp.Clip23(s[i] << shift) << 8;
        Bytes.Write(s, d);
    }

    /// <summary>ff_dca_downmix_to_stereo_fixed; the samples of a speaker start at ofs.</summary>
    public static void DownmixStereo(int[]?[] samples, int ofs, ReadOnlySpan<int> coeff, int n, int mask)
    {
        int count = PopCount(mask), pos = mask & 1, at = 0;
        var l = samples[L].AsSpan(ofs, n);
        var r = samples[R].AsSpan(ofs, n);
        DcaDsp.Scale(l, coeff[pos], 15);
        DcaDsp.Scale(r, coeff[count + pos + 1], 15);
        for (int s = 0; s < SpeakerCount; s++)
        {
            if ((mask & 1 << s) == 0) continue;
            int cl = coeff[at], cr = coeff[count + at++];
            if (cl != 0 && s != L) DcaDsp.MulAdd(l, samples[s].AsSpan(ofs, n), cl, 15);
            if (cr != 0 && s != R) DcaDsp.MulAdd(r, samples[s].AsSpan(ofs, n), cr, 15);
        }
    }

    private Frame FloatFrame(int requestMask, ChannelLayout layout)
    {
        int x = 0, x96Channels = 0;
        if ((_extMask & (CssX96 | ExssX96)) != 0) (x96Channels, x) = (_x96Channels, 1);
        int n = 32 << x, nsamples = (_h.PcmBlocks * 32) << x;
        var par = _dca.Par;
        (par.SampleRate, par.SampleFormat, par.BitsPerRawSample) = (SampleRate << x, SampleFormat.FltP, 0);
        for (int s = 0; s < SpeakerCount; s++) if ((ChMask & 1 << s) != 0) Buffer(ref _outF[s], nsamples);
        SetFilterMode(x);
        var coeff = x != 0 ? DcaTables.DcaFir64bands : _h.FilterPerfect ? DcaTables.DcaFir32bandsPerfect : DcaTables.DcaFir32bandsNonperfect;
        float scale = 1.0f / (1 << (17 - x));
        Span<float> input = stackalloc float[n];
        for (int ch = 0; ch < Channels; ch++)
        {
            var o = O(SpeakerChecked(ch));
            input.Clear();
            for (int j = 0; j < _h.PcmBlocks; j++)
            {
                int at = _sub.At(ch, 0) + j, stride = _sub.Stride;
                var data = _sub.Data;
                if (ch < x96Channels)
                {
                    int at96 = _sub96.At(ch, 0) + j;
                    for (int i = 0; i < 32; i++, at += stride, at96 += _sub96.Stride)
                    {
                        int v = data[at] + _sub96.Data[at96];
                        input[i] = ((i - 1) & 2) != 0 ? -v : v;
                    }
                    for (int i = 32; i < 64; i++, at96 += _sub96.Stride)
                    {
                        int v = _sub96.Data[at96];
                        input[i] = ((i - 1) & 2) != 0 ? -v : v;
                    }
                }
                else
                    for (int i = 0; i < 32; i += 4, at += 4 * stride)
                    {
                        input[i] = -data[at];
                        input[i + 1] = data[at + stride];
                        input[i + 2] = data[at + 2 * stride];
                        input[i + 3] = -data[at + 3 * stride];
                    }
                _synth[ch].Filter(x != 0 ? _imdct64 : _imdct32, o.Slice(j * n, n), input, coeff, scale);
            }
        }
        if (_h.LfePresent != 0)
        {
            int dec = _h.LfePresent == 1 ? 1 : 0;
            var lfe = O(Lfe1);
            var o = x != 0 ? lfe[(nsamples / 2)..] : lfe;
            DcaDsp.LfeFir(o, _lfe, LfeHistory, dec != 0 ? DcaTables.DcaLfeFir128 : DcaTables.DcaLfeFir64, _h.PcmBlocks, dec);
            if (x != 0) DcaDsp.LfeX96(lfe, o, ref _lfeHistFloat, nsamples / 2);
            _lfe.AsSpan(_h.PcmBlocks >> (dec + 1), LfeHistory).CopyTo(_lfe);
        }
        const float Sqrt12 = 0.70710678118654752440f;
        if ((_h.PcmrCode & 1) != 0 && (_extMask & CssXch) != 0 && _audioMode >= 8)
        {
            FloatDsp.MacScalar(O(Ls), O(Cs), -Sqrt12);
            FloatDsp.MacScalar(O(Rs), O(Cs), -Sqrt12);
        }
        if ((_extMask & (CssXxch | ExssXxch)) != 0 && _xxchDmixEmbedded)
        {
            float inv = _xxchScaleInv * (1.0f / (1 << 16));
            int at = 0, first = DcaTables.DcaChannels[_audioMode];
            for (int ch = first; ch < Channels; ch++)
            {
                int src = SpeakerChecked(ch);
                for (int s = 0; s < _xxchMaskBits; s++)
                {
                    if ((_xxchDmixMask[ch - first] & 1 << s) == 0) continue;
                    int c = _xxchDmixCoeff[at++];
                    if (c != 0) FloatDsp.MacScalar(O(s), O(src), c * (-1.0f / (1 << 15)));
                }
            }
            for (int s = 0; s < _xxchMaskBits; s++) if ((_xxchCoreMask & 1 << s) != 0) FloatDsp.MulScalar(O(s), O(s), inv);
        }
        if ((_extMask & (CssXxch | CssXch | ExssXxch)) == 0)
        {
            if (SumDiffFront) FloatDsp.Butterflies(O(L), O(R));
            if (_h.SumDiffSurround && _audioMode >= 8) FloatDsp.Butterflies(O(Ls), O(Rs));
        }
        if (requestMask != ChMask)
        {   // ff_dca_downmix_to_stereo_float
            const float S = 1.0f / (1 << 15);
            int count = PopCount(ChMask), pos = ChMask & 1, at = 0;
            FloatDsp.MulScalar(O(L), O(L), _dmixCoeff[pos] * S);
            FloatDsp.MulScalar(O(R), O(R), _dmixCoeff[count + pos + 1] * S);
            for (int s = 0; s < SpeakerCount; s++)
            {
                if ((ChMask & 1 << s) == 0) continue;
                int cl = _dmixCoeff[at], cr = _dmixCoeff[count + at++];
                if (cl != 0 && s != L) FloatDsp.MacScalar(O(L), O(s), cl * S);
                if (cr != 0 && s != R) FloatDsp.MacScalar(O(R), O(s), cr * S);
            }
        }
        var f = _dca.CreateFrame();
        f.AllocAudio(SampleFormat.FltP, layout, nsamples, par.SampleRate);
        for (int i = 0; i < layout.Channels; i++) Bytes.Write(O(_remap[i]), f.AudioData(i));
        return f;

        Span<float> O(int s) => _outF[s].AsSpan(0, nsamples);
    }

    /// <summary>ff_dca_core_filter_frame.</summary>
    public Frame FilterFrame()
    {
        int request = _dca.RequestLayout == LayoutStereo && _audioMode > 0 && _dmixEmbedded && (_dmixType is DmixLoRo or DmixLtRt) ? LayoutStereo : ChMask;
        var layout = _dca.SetLayout(_remap, request);
        var f = _dca.BitExact || ((_dca.PacketMask & DcaDecoder.PacketExss) != 0 && (_dca.Exss.A.ExtensionMask & ExssXll) != 0) ? FixedFrame(request, layout) : FloatFrame(request, layout);
        _dca.Par.Profile = (_extMask & ExssMask) != 0 ? ProfileHra : (_extMask & (CssXxch | CssXch)) != 0 ? ProfileEs : (_extMask & CssX96) != 0 ? Profile9624 : ProfileDts;
        _dca.Par.BitRate = BitRate > 3 && (_extMask & ExssMask) == 0 ? BitRate : 0;
        if (request == ChMask && _dmixEmbedded && !SumDiffFront && !_h.SumDiffSurround && (_extMask & (CssXxch | CssXch | ExssXxch)) == 0 && _audioMode >= 8 && (_dmixType is DmixLoRo or DmixLtRt))
            _dca.SetDownmixMatrix(f, _dmixType, ChMask, _dmixCoeff, _remap);
        _dca.SetMatrixEncoding(f, _audioMode == 4 || (request != ChMask && _dmixType == DmixLtRt) ? 1 : 0);
        return f;
    }
}
