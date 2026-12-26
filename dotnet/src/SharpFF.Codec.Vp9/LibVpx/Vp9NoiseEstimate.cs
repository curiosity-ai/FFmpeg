// Port of libvpx vp9/encoder/vp9_noise_estimate.{c,h} (BSD-3-Clause; Copyright (c) 2015 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

internal enum NoiseLevel { LowLow, Low, Medium, High }

/// <summary>NOISE_ESTIMATE: how much blocks without motion differ from frame to frame, in low delay video of at least 640x360.</summary>
internal sealed class Vp9NoiseEstimate(Vp9Encoder cpi)
{
    private const int Bins = 20;
    public bool Enabled;
    public NoiseLevel Level;
    private int _value, _count, _thresh, _adaptThresh, _framesEstimate, _lastWidth, _lastHeight;

    /// <summary>vp9_noise_estimate_init.</summary>
    public void Init(int width, int height)
    {
        int area = width * height;
        Enabled = false;
        Level = area < 1280 * 720 ? NoiseLevel.LowLow : NoiseLevel.Low;
        _value = _count = _lastWidth = _lastHeight = 0;
        _thresh = area >= 1920 * 1080 ? 200 : area >= 1280 * 720 ? 140 : area >= 640 * 360 ? 115 : 90;
        _framesEstimate = 15;
        _adaptThresh = 3 * _thresh >> 1;
    }

    /// <summary>vp9_noise_estimate_extract_level.</summary>
    public NoiseLevel ExtractLevel() =>
        _value > _thresh << 1 ? NoiseLevel.High : _value > _thresh ? NoiseLevel.Medium : _value > _thresh >> 1 ? NoiseLevel.Low : NoiseLevel.LowLow;

    /// <summary>vp9_update_noise_estimate.</summary>
    public void Update()
    {
        var cm = cpi.Cm;
        var oxcf = cpi.Oxcf;
        Enabled = !cm.HighBitDepth && oxcf.Pass == 0 && oxcf.RcMode == RateControlMode.Cbr && oxcf.AqMode == AqMode.CyclicRefresh && oxcf.Speed >= 5 && !cpi.UseSvc
            && oxcf.Content != TuneContent.Screen && cm.Width * cm.Height >= 640 * 360;
        if (cpi.LastSource is not { } last) return;
        bool sameSize = _lastWidth == cm.Width && _lastHeight == cm.Height;
        (_lastWidth, _lastHeight) = (cm.Width, cm.Height);
        if (!Enabled || cm.CurrentVideoFrame % 8 != 0 || !sameSize) return;

        Span<uint> hist = stackalloc uint[Bins];
        hist.Clear();
        var zero = cpi.ConsecutiveZeroMv;
        int cols = cm.MiCols, low = 0;
        for (int i = 0; i < cm.MiRows * cols; i++)
            if (zero[i] > 6) low++;
        if (low >= 3 * cm.MiRows * cols >> 3 && !cpi.Rc.HighSourceSad)
            for (int row = 0; row < cm.MiRows - 1; row += 4)
                for (int col = 0; col < cols - 1; col += 4)
                {
                    int b = row * cols + col, still = Math.Min(Math.Min(zero[b], zero[b + 1]), Math.Min(zero[b + cols], zero[b + cols + 1]));
                    if (still <= 6) continue;
                    var x = cpi.X;
                    var y = x.At(cpi.Source!, 0, row, col);
                    if (cpi.UseSkinDetection && Vp9BlockCoder.IsSkinBlock(y, x.At(cpi.Source!, 1, row, col), x.At(cpi.Source!, 2, row, col), Block16x16, still)) continue;
                    var o = x.At(last, 0, row, col);
                    uint bin = x.Dsp.Variance(y.Buf, y.Off, y.Stride, o.Buf, o.Off, o.Stride, 16, 16, out _) / 100;
                    if (bin < Bins) hist[(int)bin]++;
                    else if (bin < 3 * (Bins >> 1)) hist[Bins - 1]++;
                }
        if (hist[0] > 10 && hist[Bins - 1] > hist[0] >> 2)
        {
            hist[0] = 0;
            hist[1] >>= 2;
            hist[2] >>= 2;
            hist[3] >>= 2;
            hist[4] >>= 1;
            hist[5] >>= 1;
            hist[6] = 3 * hist[6] >> 1;
            hist[Bins - 1] >>= 1;
        }
        uint most = 0;
        int best = 0;
        for (int i = 0; i < Bins; i++)
        {
            uint avg = i switch
            {
                0 => (hist[0] + hist[1] + hist[2]) / 3,
                Bins - 1 => hist[Bins - 1] >> 2,
                Bins - 2 => hist[i - 1] + 2 * hist[i] + (hist[i + 1] >> 1) + 2 >> 2,
                _ => hist[i - 1] + 2 * hist[i] + hist[i + 1] + 2 >> 2,
            };
            if (avg > most) (most, best) = (avg, i);
        }
        _value = 3 * _value + best * 40 >> 2;
        if (Level < NoiseLevel.Medium && _value > _adaptThresh) _count = _framesEstimate;
        else _count++;
        if (_count != _framesEstimate) return;
        _framesEstimate = 30;
        _count = 0;
        Level = ExtractLevel();
    }
}
