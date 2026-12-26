// Port of LAME libmp3lame/encoder.c and the buffering in lame.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor,
// 2000-2005 Takehiro Tominaga, 2000-2017 Robert Hegemann, 2001 Gabriel Bouvigne, 2001 John Dahlstrom).
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Lame;

/// <summary>The encoder of LAME: samples in, bytes of the stream out.</summary>
internal sealed class LameEncoder
{
    /// <summary>Samples that the stream starts before the input, and what a decoder adds.</summary>
    public const int EncoderDelay = 576, DecoderDelay = 528;
    private const int EndPadding = 1152, FftOffset = 272, FftSize = 1024, MaxChunk = 1152;

    private readonly LameConfig _cfg;
    private readonly LamePsyModel _psy;
    private readonly LameMdct[] _mdct;
    private readonly LameReservoir _reservoir;
    private readonly LameQuantizer _quantizer;
    private readonly LameBitstream _bitstream;
    private readonly int _frameSize, _needed;

    /// <summary>Samples per channel, scaled as 16 bit integers.</summary>
    private readonly float[][] _samples;
    private int _buffered = EncoderDelay - 48;
    private int _toEncode = EncoderDelay + EndPadding;
    private int _frames;
    private int _slotLag;

    private readonly LameGranuleAnalysis[] _analysis;
    private readonly float[] _entropy, _sideRatio = new float[2];
    private readonly LameRatio[] _ratios;
    private readonly float[] _entropyHistory = new float[19];

    public LameEncoder(LameSettings settings)
    {
        _cfg = new LameConfig(settings);
        int channels = _cfg.Channels, granules = _cfg.Granules;
        _frameSize = 576 * granules;
        _needed = Math.Max(FftSize + _frameSize - FftOffset, 512 + _frameSize - 32);
        _psy = new LamePsyModel(_cfg);
        _reservoir = new LameReservoir(_cfg);
        _quantizer = new LameQuantizer(_cfg, _psy, _reservoir);
        _bitstream = new LameBitstream(_cfg, _reservoir);
        _mdct = new LameMdct[channels];
        _samples = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            _mdct[ch] = new LameMdct(_cfg.PolyphaseGain);
            _samples[ch] = new float[_needed + _frameSize];
        }
        _analysis = new LameGranuleAnalysis[granules];
        for (int gr = 0; gr < granules; gr++) _analysis[gr] = new LameGranuleAnalysis();
        _entropy = new float[granules * channels];
        _ratios = new LameRatio[granules * channels];
        _slotLag = _cfg.FractionalSlots;
        _entropyHistory.AsSpan().Fill(700 * granules * channels);
    }

    public int FrameSize => _frameSize;

    /// <summary>Encodes samples of 16 bit scale, times the factor of the settings. <paramref name="right"/> is not used for mono.</summary>
    public int Encode(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<byte> output)
    {
        int written = 0;
        while (left.Length > 0)
        {
            int n = Math.Min(left.Length, _frameSize);
            Scale(left[..n], _samples[0].AsSpan(_buffered));
            left = left[n..];
            if (_cfg.Channels == 2)
            {
                Scale(right[..n], _samples[1].AsSpan(_buffered));
                right = right[n..];
            }
            written += Advance(n, output[written..]);
        }
        return written;
    }

    private void Scale(ReadOnlySpan<float> x, Span<float> d) => System.Numerics.Tensors.TensorPrimitives.Multiply(x, _cfg.Scale, d);

    private int Advance(int n, Span<byte> output)
    {
        _buffered += n;
        _toEncode += n;
        if (_buffered < _needed) return 0;
        int bytes = EncodeFrame(output);
        _buffered -= _frameSize;
        _toEncode -= _frameSize;
        foreach (float[] s in _samples) s.AsSpan(_frameSize, _buffered).CopyTo(s);
        return bytes;
    }

    /// <summary>Encodes what is left and completes the last frame.</summary>
    public int Flush(Span<byte> output)
    {
        if (_toEncode < 1) return 0;
        int samples = _toEncode - EndPadding, padding = _frameSize - samples % _frameSize, written = 0;
        if (padding < 576) padding += _frameSize;
        for (int left = (samples + padding) / _frameSize; left > 0;)
        {
            int before = _frames, n = Math.Clamp(_needed - _buffered, 1, MaxChunk);
            while (n > 0)
            {
                int part = Math.Min(n, _frameSize);
                foreach (float[] s in _samples) s.AsSpan(_buffered, part).Clear();
                written += Advance(part, output[written..]);
                n -= part;
            }
            left -= _frames - before;
        }
        _toEncode = 0;
        return written + _bitstream.Finish(output[written..]);
    }

    /// <summary>The filters start with a frame that ends where the input begins, taken as short blocks.</summary>
    private void Prime()
    {
        int length = 286 + 576 * (1 + _cfg.Granules);
        // the last slot reads beyond that
        float[] primer = new float[Math.Max(length, _needed)];
        for (int ch = 0; ch < _mdct.Length; ch++)
        {
            _samples[ch].AsSpan(0, length - _frameSize).CopyTo(primer.AsSpan(_frameSize));
            _mdct[ch].Filter(primer, _cfg.Granules);
        }
    }

    private int EncodeFrame(Span<byte> output)
    {
        int channels = _cfg.Channels, granules = _cfg.Granules;
        if (_frames++ == 0) Prime();
        _slotLag -= _cfg.FractionalSlots;
        _reservoir.Padding = _slotLag < 0;
        if (_slotLag < 0) _slotLag += _cfg.SampleRate;

        for (int gr = 0; gr < granules; gr++)
        {
            var a = _analysis[gr];
            int start = 576 + gr * 576 - FftOffset;
            _psy.Analyse(_samples[0].AsSpan(start, FftSize), channels == 2 ? _samples[1].AsSpan(start, FftSize) : default, a);
            for (int ch = 0; ch < channels; ch++) _quantizer.Granules[gr * channels + ch].BlockType = a.BlockType[ch];
            _sideRatio[gr] = .5f;
            if (_cfg.Stereo != LameStereoMode.JointStereo) continue;
            float sum = a.Energy[2] + a.Energy[3];
            _sideRatio[gr] = sum > 0 ? a.Energy[3] / sum : sum;
        }
        _psy.AdjustAth(_analysis);

        for (int ch = 0; ch < channels; ch++)
        {
            _mdct[ch].Filter(_samples[ch], granules);
            for (int gr = 0; gr < granules; gr++)
            {
                var g = _quantizer.Granules[gr * channels + ch];
                _mdct[ch].Transform(gr, g.BlockType, g.Xr);
            }
        }

        bool midSide = _quantizer.MidSide = UseMidSide();
        for (int gr = 0; gr < granules; gr++)
            for (int ch = 0; ch < channels; ch++)
            {
                _entropy[gr * channels + ch] = _analysis[gr].PerceptualEntropy[midSide ? ch + 2 : ch];
                _ratios[gr * channels + ch] = _analysis[gr].Ratio[midSide ? ch + 2 : ch];
            }
        if (_cfg.Mode != LameRateMode.Vbr) SmoothEntropy();
        _quantizer.EncodeFrame(_entropy, _sideRatio, _ratios);
        return _bitstream.Write(_quantizer.Granules, _quantizer.Scfsi, midSide, output);
    }

    /// <summary>Mid and side, if they have less entropy than left and right, and the windows are the same.</summary>
    private bool UseMidSide()
    {
        if (_cfg.Stereo != LameStereoMode.JointStereo) return false;
        float midSide = 0, leftRight = 0;
        foreach (var a in _analysis)
            for (int ch = 0; ch < 2; ch++)
            {
                midSide += a.PerceptualEntropy[ch + 2];
                leftRight += a.PerceptualEntropy[ch];
            }
        if (!(midSide <= leftRight)) return false;
        foreach (var a in _analysis)
            if (a.BlockType[0] != a.BlockType[1]) return false;
        return true;
    }

    /// <summary>Scales the entropies so that their average over 19 frames is what the bit allocation is made for.</summary>
    private void SmoothEntropy()
    {
        ReadOnlySpan<float> weights =
        [
            (float)(-0.0207887 * 5), (float)(-0.0378413 * 5), (float)(-0.0432472 * 5), (float)(-0.031183 * 5), (float)(7.79609e-18 * 5),
            (float)(0.0467745 * 5), (float)(0.10091 * 5), (float)(0.151365 * 5), (float)(0.187098 * 5),
        ];
        Span<float> history = _entropyHistory;
        history[1..].CopyTo(history);
        float f = 0;
        foreach (float e in _entropy) f += e;
        history[18] = f;
        f = history[9];
        for (int i = 0; i < 9; i++) f += (history[i] + history[18 - i]) * weights[i];
        f = 670 * 5 * _cfg.Granules * _cfg.Channels / f;
        foreach (ref float e in _entropy.AsSpan()) e *= f;
    }
}
