// Port of kvazaar src/rate_control.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Kvazaar;

/// <summary>
/// Chooses QP and lambda of pictures and CTUs. The lambda algorithm learns only from the last picture of the same frame state; the OBA algorithm
/// ("optimal bit allocation") shares its models between all pictures.
/// </summary>
internal sealed class RateControl
{
    private const int MinSmoothingWindow = 40;
    private const double MinLambda = 0.1, MaxLambda = 10000, Beta1 = 1.2517;

    private readonly EncoderControl _control;
    private readonly Config _cfg;

    // Models of the OBA algorithm, by GOP layer.
    private readonly double[][] _cPara = new double[Config.MaxGopLayers][], _kPara = new double[Config.MaxGopLayers][];
    private readonly double[] _pictureC = new double[Config.MaxGopLayers], _pictureK = new double[Config.MaxGopLayers];
    // C uses layer -1 for intra pictures without a GOP and so reads the last picture model as a lambda, hence the additional first element.
    private readonly double[] _layerLambdas = new double[Config.MaxGopLayers + 1];
    private double _lastLambda, _intraAlpha = 6.7542, _intraBeta = 1.7860;
    private int _smoothingWindow = MinSmoothingWindow;

    public RateControl(EncoderControl control)
    {
        (_control, _cfg) = (control, control.Config);
        for (int i = 0; i < Config.MaxGopLayers; i++)
        {
            (_cPara[i], _kPara[i]) = (new double[control.LcuCount], new double[control.LcuCount]);
            _cPara[i].AsSpan().Fill(5.0);
            _kPara[i].AsSpan().Fill(-0.1);
        }
        _pictureC.AsSpan().Fill(5.0);
        _pictureK.AsSpan().Fill(-0.1);
        _layerLambdas[0] = -0.1;
    }

    // The macros of C, which treat NaN in their own way.
    private static double Max(double a, double b) => a > b ? a : b;
    private static double Min(double a, double b) => a < b ? a : b;
    private static double Clip(double low, double high, double v) => Max(low, Min(high, v));
    private static double ClipLambda(double v) => double.IsNaN(v) ? MaxLambda : Clip(MinLambda, MaxLambda, v);
    private static int ClipQp(int qp) => Math.Clamp(qp, 0, 51);

    /// <summary>C returns int8_t.</summary>
    private static int LambdaToQp(double lambda) => ClipQp((sbyte)(4.2005 * Math.Log(lambda) + 13.7223 + 0.5));
    private static double QpToLambda(int qp) => 0.57 * Math.Pow(2.0, (qp - 12) / 3.0);

    private static int CeilDiv(int a, int b) => (a + b - 1) / b;

    /// <summary>Corrects the model lambda = alpha * bpp ^ beta with what a block really took.</summary>
    private static void UpdateParameters(uint bits, uint pixels, double lambda, ref double alpha, ref double beta)
    {
        double bpp = bits / (double)pixels;
        double computed = ClipLambda(alpha * Math.Pow(bpp, beta));
        double ratio = Math.Log(lambda) - Math.Log(computed);
        alpha += 0.10 * ratio * alpha;
        alpha = Clip(0.05, 20, alpha);
        beta += 0.05 * ratio * Clip(-5.0, -1.0, Math.Log(bpp));
        beta = Clip(-3, -0.1, beta);
    }

    private double AllocateGopBits(FrameState f)
    {
        ulong coded = f.TotalBits;
        int gop = _cfg.GopLength, owf = _control.Owf;
        int pictures = gop != 0 ? Math.Max(0, f.Num - CeilDiv(owf, gop) * gop) : Math.Max(0, f.Num - owf);
        if (gop > 0 && owf > 0) coded -= f.GopBits;
        _smoothingWindow = Math.Max(MinSmoothingWindow, _smoothingWindow - Math.Max(gop / 2, 1));
        double target = -1;
        while (target < 0 && _smoothingWindow < 150)
        {
            target = (_control.TargetBitsPerPicture * (pictures + _smoothingWindow) - coded) * Math.Max(1, gop) / _smoothingWindow;
            if (target < 0) _smoothingWindow += 10;
        }
        return Max(200, target);
    }

    /// <summary>The Hadamard cost of 8x8 pixels without their mean.</summary>
    private static int IntraCost(byte[] pixels, int offset, int stride)
    {
        Vector128<short> r0 = Row(0), r1 = Row(1), r2 = Row(2), r3 = Row(3), r4 = Row(4), r5 = Row(5), r6 = Row(6), r7 = Row(7);
        Hadamard();
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Hadamard();
        int sum = Sum(r0) + Sum(r1) + Sum(r2) + Sum(r3) + Sum(r4) + Sum(r5) + Sum(r6) + Sum(r7) - Math.Abs((int)r0[0]);
        return sum + 2 >> 2;

        Vector128<short> Row(int y) => Simd.Widen8(Simd.Load8(pixels, offset + y * stride));
        static int Sum(Vector128<short> v)
        {
            v = Vector128.Abs(v);
            return Vector128.Sum(Vector128.WidenLower(v) + Vector128.WidenUpper(v));
        }
        void Hadamard()
        {
            (r0, r4, r1, r5, r2, r6, r3, r7) = (r0 + r4, r0 - r4, r1 + r5, r1 - r5, r2 + r6, r2 - r6, r3 + r7, r3 - r7);
            (r0, r2, r1, r3, r4, r6, r5, r7) = (r0 + r2, r0 - r2, r1 + r3, r1 - r3, r4 + r6, r4 - r6, r5 + r7, r5 - r7);
            (r0, r1, r2, r3, r4, r5, r6, r7) = (r0 + r1, r0 - r1, r2 + r3, r2 - r3, r4 + r5, r4 - r5, r6 + r7, r6 - r7);
        }
    }

    private int HeaderBits(FrameState f)
    {
        int bits = 48 + 24 + 12 * _control.HeightInLcu;
        bits += _cfg.Hash switch { PictureHash.Checksum => 168, PictureHash.Md5 => 456, _ => 0 };
        if (Headers.HasParameterSets(_cfg, f.Num)) bits += 613;
        if (f.Num == 0 && _cfg.AddEncoderInfo) bits += 1392;
        return bits;
    }

    private double AllocatePictureBits(FrameState f)
    {
        int gop = _cfg.GopLength;
        if (gop == 0 || f.GopOffset == 0 || f.Num == 0)
        {
            f.GopTargetBits = AllocateGopBits(f);
            f.GopBits = 0;
        }
        else f.GopTargetBits = f.Previous.GopTargetBits;

        if (f.IsIrap && _cfg.IntraBitAllocation)
        {
            int total = 0;
            Picture source = f.Source!;
            for (int y = 0; y < _cfg.Height; y += 8)
            {
                for (int x = 0; x < _cfg.Width; x += 8)
                {
                    int cost = IntraCost(source.Y, x + y * source.Stride, source.Stride);
                    total += cost;
                    f.Stats[x / 64 + y / 64 * _control.WidthInLcu].IntraCost += cost;
                }
            }
            f.IntraCost = f.RemainingWeight = total;
            double bits = f.GopTargetBits / Math.Max(gop, 1);
            double alpha = bits * 40 < _cfg.Width * _cfg.Height ? 0.25 : 0.3;
            bool lambda = _cfg.RateAlgorithm == RateAlgorithm.Lambda, fast = _cfg.RdLevel < 2;
            double low = (lambda && fast ? 1.0 : 1.2) * Math.Pow(_cfg.FrameRate, -0.873) * _cfg.TargetBitrate;
            double high = (fast ? lambda ? 1.1 : 3.5 : 2.25) * Math.Pow(_cfg.FrameRate, -0.61) * _cfg.TargetBitrate;
            double original = alpha * Math.Pow(f.IntraCost * 4 / bits, 0.5582) * bits;
            return Min(Max(low, original), high);
        }
        if (gop <= 0) return f.GopTargetBits;

        double weight = _control.LayerWeights[_cfg.Gop[f.GopOffset].Layer - 1];
        double target = f.GopTargetBits * weight - HeaderBits(f);
        double intra = f.IsIrap ? (_cfg.RdLevel < 2 ? 4 : 6) * _control.TargetBitsPerPicture : target;
        return Max(Max(100, target), intra);
    }

    /// <summary>kvz_set_picture_lambda_and_qp: constant QP and the lambda algorithm.</summary>
    public void SetPicture(FrameState f)
    {
        if (_cfg.TargetBitrate > 0)
        {
            if (f.Num > _control.Owf) UpdateParameters(f.StreamLength * 8, (uint)_control.PixelsPerPicture, f.Lambda, ref f.Alpha, ref f.Beta);
            double target = AllocatePictureBits(f);
            f.Lambda = ClipLambda(f.Alpha * Math.Pow(target / _control.PixelsPerPicture, f.Beta));
            f.Qp = LambdaToQp(f.Lambda);
            f.PictureTargetBits = target;
            return;
        }
        if (_cfg.GopLength > 0 && f.SliceType != SliceType.I)
        {
            GopPicture gop = _cfg.Gop[f.GopOffset];
            double qp = _cfg.Qp;
            qp += gop.QpOffset;
            qp += Clip(0.0, 3.0, qp * gop.ModelScale + gop.ModelOffset);
            f.Qp = ClipQp((int)(qp + 0.5));
        }
        else f.Qp = ClipQp(_cfg.Qp + _cfg.IntraQpOffset);
        f.Lambda = QpToLambda(f.Qp);
    }

    /// <summary>kvz_set_lcu_lambda_and_qp.</summary>
    public void SetLcu(FrameState f, StateNode s, LcuPosition pos)
    {
        Tile tile = s.Tile;
        int x = pos.X + tile.LcuX, y = pos.Y + tile.LcuY, column = pos.X;
        ref LcuStats lcu = ref f.Stats[x + y * _control.WidthInLcu];
        if (f.Roi != null)
        {
            int delta = f.Roi[x * f.RoiWidth / _control.WidthInLcu + y * f.RoiHeight / _control.HeightInLcu * f.RoiWidth];
            // C clears the position, which matters for the offset of the adaptive quantisation.
            if (delta != 0) column = 0;
            s.Qp = ClipQp(f.Qp + delta);
            s.Lambda = QpToLambda(s.Qp);
        }
        else if (_cfg.TargetBitrate > 0)
        {
            uint pixels = (uint)(Math.Min(64, tile.Width - 64 * pos.X) * Math.Min(64, tile.Height - 64 * pos.Y));
            bool feedback = f.Num > _control.Owf;
            if (feedback) UpdateParameters(lcu.Bits, pixels, lcu.Lambda, ref lcu.Alpha, ref lcu.Beta);
            else (lcu.Alpha, lcu.Beta) = (f.Alpha, f.Beta);

            double target = Max(1, f.PictureTargetBits * (feedback ? lcu.Weight : 1.0 / _control.LcuCount));
            double lambda = ClipLambda(lcu.Alpha * Math.Pow(target / pixels, lcu.Beta));
            if (feedback)
            {
                double computed = ClipLambda(lcu.Alpha * Math.Pow(lcu.Bits / (double)pixels, lcu.Beta));
                lambda = Clip(computed * 0.7937005259840998, computed * 1.2599210498948732, lambda);
            }
            lambda = ClipLambda(Clip(f.Lambda * 0.6299605249474366, f.Lambda * 1.5874010519681994, lambda));
            s.Lambda = lambda;
            s.Qp = LambdaToQp(lambda);
        }
        else (s.Qp, s.Lambda) = (f.Qp, f.Lambda);
        s.LambdaSqrt = Math.Sqrt(s.Lambda);
        lcu.Lambda = s.Lambda;
        lcu.Qp = (sbyte)s.Qp;
        if (_cfg.Vaq != 0) AddVarianceOffset(f, s, column, pos.Y);
    }

    /// <summary>Variance adaptive quantisation. C takes the width of the tile for that of the picture in the index.</summary>
    private static void AddVarianceOffset(FrameState f, StateNode s, int x, int y)
    {
        int id = x + s.Tile.LcuX + (y + s.Tile.LcuY) * s.Tile.WidthInLcu;
        // The QP of C is a signed byte: the offset of a flat block, which is minus infinity, and so the smallest integer, changes nothing.
        s.Qp = (sbyte)(s.Qp + (int)Math.Round(f.AqOffsets[id], MidpointRounding.AwayFromZero));
        s.Qp = ClipQp(Math.Clamp(s.Qp, f.Qp - 13, f.Qp + 25));
        s.Lambda = QpToLambda(s.Qp);
        s.LambdaSqrt = Math.Sqrt(s.Lambda);
    }

    /// <summary>Makes the weights that the CTUs got from the last picture sum up to one.</summary>
    public void NormalizeWeights(FrameState f)
    {
        if (f.Num == 0) return;
        double sum = 0;
        foreach (ref LcuStats s in f.Stats.AsSpan()) sum += s.Weight;
        foreach (ref LcuStats s in f.Stats.AsSpan()) s.Weight /= sum;
    }

    /// <summary>The bits of a CTU at a lambda in the model of distortion c * bpp ^ k.</summary>
    private static double ModelBits(FrameState f, int i, double lambda)
    {
        double c = f.CPara[i], k = f.KPara[i];
        double a = -c * k / Math.Pow(f.Stats[i].Pixels, k - 1.0);
        return Math.Pow(a / lambda, -1.0 / (k - 1.0));
    }

    /// <summary>Finds the lambda at which some CTUs take the target together, with a Taylor expansion around the estimate.</summary>
    private static double SolveCubic(FrameState f, int first, int end, double estimate, double target)
    {
        double pa = 0, pb = 0, pc = 0, pd = 0;
        for (int i = first; i < end; i++)
        {
            double cl = f.CPara[i], kl = f.KPara[i];
            double a = -cl * kl / Math.Pow(f.Stats[i].Pixels, kl - 1.0), b = -1.0 / (kl - 1.0), d = estimate, c = Math.Pow(a / d, b);
            double b2 = Math.Pow(b, 2.0), b3 = Math.Pow(b, 3.0), log = Math.Log(d), log2 = Math.Pow(log, 2.0);
            pa = pa - c * b3 / 6.0;
            pb = pb + (b2 / 2.0 + b3 * log / 2.0) * c;
            pc = pc - (b3 / 2.0 * log2 + b2 * log + b) * c;
            pd = pd + c * (1 + b * log + b2 / 2 * log2 + b3 / 6 * Math.Pow(log, 3.0));
        }
        pd -= target;
        double aa = pb * pb - 3 * pa * pc, bb = pb * pc - 9 * pa * pd, cc = pc * pc - 3 * pb * pd, delta = bb * bb - 4 * aa * cc;
        double best = estimate;
        if (delta > 0.0)
        {
            double part1 = aa * pb + 3 * pa * (-bb - Math.Pow(delta, 0.5)) / 2.0, part2 = aa * pb + 3 * pa * (-bb + Math.Pow(delta, 0.5)) / 2.0;
            double sign1 = 1.0, sign2 = 1.0;
            if (part1 < 0.0) (part1, sign1) = (-part1, -1.0);
            if (part2 < 0.0) (part2, sign2) = (-part2, -1.0);
            best = Math.Exp((-pb - sign1 * Math.Pow(part1, 1.0 / 3.0) - sign2 * Math.Pow(part2, 1.0 / 3.0)) / 3 / pa);
        }
        return Clip(0.001, 100000000.0, best);
    }

    /// <summary>gop=0 leaves the table of the last structure in place, and C uses the layer from there.</summary>
    private int Layer(FrameState f) => _cfg.Gop[f.GopOffset].Layer - (f.IsIrap ? 1 : 0);

    /// <summary>kvz_estimate_pic_lambda: the picture level of the OBA algorithm.</summary>
    public void SetPictureOba(FrameState f)
    {
        int layer = Layer(f), count = _control.LcuCount;
        double alpha, beta;
        bool intraModel = f.IsIrap && _cfg.IntraBitAllocation;
        if (intraModel) (alpha, beta) = (_intraAlpha, _intraBeta);
        else if (f.Poc == 0) (alpha, beta) = (f.Alpha, f.Beta);
        else (alpha, beta) = (-_pictureC[layer] * _pictureK[layer], _pictureK[layer] - 1);

        double bits = AllocatePictureBits(f), lambda;
        f.PictureTargetBits = bits;
        int pixels = _cfg.Width * _cfg.Height;
        double bpp = bits / pixels;
        if (intraModel)
        {
            f.IntraBitsLeft = bits;
            lambda = alpha / 256 * Math.Pow(Math.Pow(f.IntraCost / pixels, Beta1) / bpp, beta);
        }
        else if (f.IsIrap) lambda = alpha * Math.Pow(bpp, beta) * 0.5;
        else lambda = alpha * Math.Pow(bpp, beta);

        double last = _layerLambdas[layer + 1];
        if (last > 0.0)
        {
            last = Clip(0.1, 10000.0, last);
            lambda = Clip(last * 0.5, last * 2, lambda);
        }
        if (_lastLambda > 0.0)
        {
            last = Clip(0.1, 2000.0, _lastLambda);
            lambda = Clip(last * Math.Pow(2.0, -10.0 / 3.0), last * Math.Pow(2.0, 10.0 / 3.0), lambda);
        }
        lambda = Clip(0.1, 10000.0, lambda);

        LcuStats[] stats = f.Stats;
        double total = 0;
        if (!f.IsIrap)
        {
            _cPara[layer].CopyTo(f.CPara, 0);
            _kPara[layer].CopyTo(f.KPara, 0);
            double best = lambda, sum;
            int iterations = 0;
            do
            {
                best = SolveCubic(f, 0, count, best, bits);
                sum = 0;
                for (int i = 0; i < count; i++) sum += ModelBits(f, i, best);
                iterations++;
            }
            while (Math.Abs(sum - bits) > 0.01 && iterations <= 11);
            for (int i = 0; i < count; i++)
            {
                stats[i].OriginalWeight = stats[i].Weight = ModelBits(f, i, best);
                if (stats[i].Weight < 0.01) stats[i].Weight = 0.01;
                total += stats[i].Weight;
            }
            f.RemainingWeight = bits;
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                stats[i].Weight = Max(0.01, stats[i].Pixels * Math.Pow(lambda / alpha, 1.0 / beta));
                total += stats[i].Weight;
            }
        }
        for (int i = 0; i < count; i++) stats[i].Weight = bits * stats[i].Weight / total;
        f.Lambda = lambda;
        f.Qp = LambdaToQp(lambda);
    }

    /// <summary>C stores all of these in integers.</summary>
    private int LcuBits(FrameState f, Tile tile, LcuPosition pos)
    {
        int count = _control.LcuCount, index = pos.X + pos.Y * tile.WidthInLcu;
        LcuStats[] stats = f.Stats;
        int bits;
        if (f.IsIrap && _cfg.IntraBitAllocation)
        {
            int left = count - index + 1, window = Math.Min(4, left);
            double cost = stats[pos.X + tile.LcuX + (pos.Y + tile.LcuY) * _control.WidthInLcu].IntraCost;
            double bitsLeft = f.PictureTargetBits - f.FrameBits;
            double weighted = (bitsLeft * window + (bitsLeft - f.IntraBitsLeft) * left) / window;
            bits = ToInt(cost * weighted / f.RemainingWeight);
            f.RemainingWeight -= cost;
            f.IntraBitsLeft -= f.PictureTargetBits * cost / f.IntraCost;
        }
        else if (f.IsIrap) bits = ToInt(f.PictureTargetBits * ((double)stats[index].Pixels / (_control.Height * _control.Width)));
        else
        {
            int used = Math.Min(4, (_cfg.Wpp ? (pos.Y + 1) * _control.WidthInLcu : count) - index), end = index + used, target = 0;
            for (int i = index; i < end; i++) target = ToInt(target + stats[i].Weight);
            target = ToInt(Max(target + f.PictureTargetBits - f.FrameBits - ToInt(f.RemainingWeight), 10));
            double lambda = f.Lambda, sum;
            int iterations = 0;
            do
            {
                lambda = SolveCubic(f, index, end, lambda, target);
                sum = 0;
                for (int i = index; i < end; i++) sum += ModelBits(f, i, lambda);
                iterations++;
            }
            while (Math.Abs(sum - target) > 0.01 && iterations < 5);
            stats[index].Weight = Max(ModelBits(f, index, lambda), 0.01);
            bits = ToInt(stats[index].Weight + 0.5);
        }
        return Math.Max(bits, 1);
    }

    /// <summary>The conversion of x86, where everything out of range becomes the smallest integer.</summary>
    private static int ToInt(double v) => v is > int.MinValue - 1.0 and < int.MaxValue + 1.0 ? (int)v : int.MinValue;

    /// <summary>kvz_set_ctu_qp_lambda: the CTU level of the OBA algorithm.</summary>
    public void SetLcuOba(FrameState f, StateNode s, LcuPosition pos)
    {
        double bits = LcuBits(f, s.Tile, pos);
        int index = pos.X + pos.Y * _control.WidthInLcu;
        LcuStats[] stats = f.Stats;
        ref LcuStats lcu = ref stats[index];
        double bpp = bits / lcu.Pixels, alpha, beta, lambda;
        int qp;
        if (f.IsIrap && _cfg.IntraBitAllocation)
        {
            double cost = Math.Pow((double)lcu.IntraCost / lcu.Pixels, Beta1);
            lambda = _intraAlpha / 256.0 * Math.Pow(cost / bpp, _intraBeta);
            double high = Math.Exp((f.Qp + 2.49 - 13.7122) / 4.2005), low = Math.Exp((f.Qp - 2.49 - 13.7122) / 4.2005);
            lambda = Clip(low, high, lambda);
            qp = LambdaToQp(lambda);
        }
        else
        {
            if (f.Num == 0) (alpha, beta) = (f.Alpha, f.Beta);
            else (alpha, beta) = (-f.CPara[index] * f.KPara[index], f.KPara[index] - 1);
            lambda = alpha * Math.Pow(bpp, beta) * (f.IsIrap ? 0.5 : 1);
            int limit = _cfg.Wpp ? pos.Y * _control.WidthInLcu : 0, nearQp = -1;
            double near = -1;
            if (_cfg.ClipNeighbour || f.Num == 0)
            {
                for (int i = index - 1; i >= limit; i--)
                {
                    if (stats[i].Lambda > 0)
                    {
                        near = stats[i].Lambda;
                        break;
                    }
                }
                for (int i = index - 1; i >= limit; i--)
                {
                    if (stats[i].Qp > -1)
                    {
                        nearQp = stats[i].Qp;
                        break;
                    }
                }
            }
            else
            {
                if (lcu.Lambda > 0) near = f.PreviousOfLayer.Stats[index].Lambda;
                if (lcu.Qp > 0) nearQp = f.PreviousOfLayer.Stats[index].Qp;
            }
            if (near > 0) lambda = Clip(near * Math.Pow(2, -1.0 / 3.0), near * Math.Pow(2.0, 1.0 / 3.0), lambda);
            lambda = f.Lambda > 0 ? Clip(f.Lambda * Math.Pow(2, -2.0 / 3.0), f.Lambda * Math.Pow(2.0, 1.0 / 3.0), lambda) : Clip(10.0, 1000.0, lambda);
            if (lambda < 0.1) lambda = 0.1;
            qp = LambdaToQp(lambda);
            if (nearQp > -1) qp = Math.Clamp(qp, nearQp - 1, nearQp + 1);
            qp = Math.Clamp(qp, f.Qp - 2, f.Qp + 2);
        }
        (s.Lambda, s.LambdaSqrt, s.Qp) = (lambda, Math.Sqrt(lambda), qp);
        (lcu.Qp, lcu.Lambda, lcu.IntraCost) = ((sbyte)qp, lambda, 0);
        if (_cfg.Vaq != 0) AddVarianceOffset(f, s, pos.X, pos.Y);
    }

    /// <summary>kvz_update_after_picture: the OBA algorithm learns from the picture that is done.</summary>
    public void Update(FrameState f)
    {
        int pixels = _control.PixelsPerPicture, layer = Layer(f), count = _control.LcuCount;
        double pictureBpp = (double)f.FrameBits / pixels;
        if (f.IsIrap && _cfg.IntraBitAllocation)
        {
            double log = Math.Log(Math.Pow(f.IntraCost / pixels, Beta1));
            double difference = _intraBeta * Math.Log(f.FrameBits) - Math.Log(f.PictureTargetBits);
            difference = Clip(-0.125, 0.125, 0.25 * difference);
            _intraAlpha *= Math.Exp(difference);
            _intraBeta += difference / log;
        }
        Picture source = f.Source!, rec = f.Rec!;
        double distortion = 0, lambda = 0;
        for (int i = 0; i < count; i++)
        {
            int x = i % _control.WidthInLcu * 64, y = i / _control.WidthInLcu * 64;
            int sum = 0;
            for (int row = y; row < Math.Min(y + 64, _control.Height); row++)
            {
                int offset = row * source.Stride + x, width = Math.Min(64, _control.Width - x);
                sum += Pixels.Ssd(source.Y.AsSpan(offset, width), rec.Y.AsSpan(offset, width));
            }
            ref LcuStats lcu = ref f.Stats[i];
            lcu.Distortion = (double)sum / lcu.Pixels;
            distortion += (double)sum / lcu.Pixels;
            lambda += lcu.Lambda / count;
        }
        distortion /= count;
        _lastLambda = _layerLambdas[layer + 1] = lambda;

        bool all = f.IsIrap || f.Num <= 4;
        double k = Clip(-3.0, -0.001, -pictureBpp * lambda / distortion), c = Clip(.1, 100.0, distortion / Math.Pow(pictureBpp, -pictureBpp * lambda / distortion));
        for (int i = all ? 1 : layer; i < (all ? 5 : layer + 1); i++) (_pictureC[i], _pictureK[i]) = (c, k);
        for (int i = 0; i < count; i++)
        {
            ref LcuStats lcu = ref f.Stats[i];
            if (lcu.Skipped) continue;
            double d = Max(lcu.Distortion, 0.0001), bpp = Clip(0.0001, 10.0, (double)lcu.Bits / lcu.Pixels);
            k = Clip(-3.0, -0.001, -bpp * lcu.Lambda / d);
            c = Clip(.1, 100.0, d / Math.Pow(bpp, k));
            for (int j = all ? 1 : layer; j < (all ? 5 : layer + 1); j++) (_cPara[j][i], _kPara[j][i]) = (c, k);
        }
    }
}
