// Port of libavcodec/ratecontrol.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal abstract partial class MpvEnc
{
    private struct RcEntry
    {
        public int PictType, NewPictType, ICount, FCode, BCode, MvBits, ITexBits, PTexBits, MiscBits, HeaderBits;
        public float QScale, NewQScale;
        public ulong ExpectedBits;
        public long McMbVarSum, MbVarSum;
    }

    private struct Predictor
    {
        public double Coeff, Count, Decay;
    }

    private RcEntry[] _rcEntries = [];
    private RcEntry _rce;
    private double _bufferIndex, _shortTermQSum, _shortTermQCount, _pass1RcEqSum, _pass1WantedBits, _lastQScale;
    private readonly Predictor[] _pred = new Predictor[5];
    private readonly double[] _lastQScaleFor = new double[5], _rcValues = new double[20];
    private long _lastMcMbVarSum, _lastMbVarSum;
    private readonly ulong[] _iCplxSum = new ulong[5], _pCplxSum = new ulong[5], _mvBitsSum = new ulong[5], _qScaleSum = new ulong[5];
    private readonly int[] _frameCount = new int[5];
    private int _rcLastNonB;
    private Expr _rcEq = null!;
    private float[] _cplxTab = [], _bitsTab = [];

    private static readonly string[] s_rcConsts = ["PI", "E", "iTex", "pTex", "tex", "mv", "fCode", "iCount", "mcVar", "var", "isI", "isP", "isB", "avgQP", "qComp",
        "avgIITex", "avgPITex", "avgPPTex", "avgBPTex", "avgTex"];

    private string Pass1Stats(MpvContext s) => string.Create(CultureInfo.InvariantCulture,
        $"in:{s.Cur.DisplayNumber} out:{s.Cur.CodedNumber} type:{(int)s.PictType} q:{s.Cur.Quality} itex:{s.ITexBits} ptex:{s.PTexBits} mv:{s.MvBits} misc:{s.MiscBits} "
        + $"fcode:{s.FCode} bcode:{s.BCode} mc-var:{_mcMbVarSum} var:{_mbVarSum} icount:{s.ICount} hbits:{_headerBits};\n");

    private double Fps => Par.FrameRate.Num > 0 && Par.FrameRate.Den > 0 ? (double)Par.FrameRate.Num / Par.FrameRate.Den : (double)TbDen / TbNum;

    private static double Qp2Bits(in RcEntry r, double qp) => r.QScale * (double)(r.ITexBits + r.PTexBits + 1) / qp;
    private static double Bits2Qp(in RcEntry r, double bits) => r.QScale * (double)(r.ITexBits + r.PTexBits + 1) / bits;

    private double DiffLimitedQ(in RcEntry r, double q)
    {
        int type = r.NewPictType;
        double lastP = _lastQScaleFor[2], lastNonB = _lastQScaleFor[_rcLastNonB];
        if (type == 1 && (Opt.IQFactor > 0.0 || _rcLastNonB == 2)) q = lastP * Math.Abs(Opt.IQFactor) + Opt.IQOffset;
        else if (type == 3 && Opt.BQFactor > 0.0) q = lastNonB * Opt.BQFactor + Opt.BQOffset;
        if (q < 1) q = 1;
        if (_rcLastNonB == type || type != 1)
        {
            double last = _lastQScaleFor[type];
            int max = 118 * Opt.QDiff;
            if (q > last + max) q = last + max;
            else if (q < last - max) q = last - max;
        }
        _lastQScaleFor[type] = q;
        if (type != 3) _rcLastNonB = type;
        return q;
    }

    /// <summary>ff_rate_control_get_qminmax.</summary>
    private void QMinMax(out int qmin, out int qmax, int type)
    {
        double min = _lMin, max = _lMax;
        if (type == 3)
        {
            min = _lMin * Math.Abs(Opt.BQFactor) + Opt.BQOffset + 0.5;
            max = _lMax * Math.Abs(Opt.BQFactor) + Opt.BQOffset + 0.5;
        }
        else if (type == 1)
        {
            min = _lMin * Math.Abs(Opt.IQFactor) + Opt.IQOffset + 0.5;
            max = _lMax * Math.Abs(Opt.IQFactor) + Opt.IQOffset + 0.5;
        }
        min = Math.Clamp(min, 1, LambdaMax);
        qmin = (int)min;
        qmax = (int)Math.Clamp(max, min, LambdaMax);
    }

    private double ModifyQScale(in RcEntry r, double q, int frame)
    {
        double size = Opt.BufferSize, fps = Fps, minRate = Opt.MinRate / fps, maxRate = Opt.MaxRate / fps;
        int type = r.NewPictType;
        QMinMax(out int qmin, out int qmax, type);
        if (Opt.QModFreq != 0 && frame % Opt.QModFreq == 0 && type == 2) q *= Opt.QModAmp;
        if (size != 0)
        {
            double expected = _bufferIndex, limit;
            if (minRate != 0)
            {
                double d = 2 * (size - expected) / size;
                d = d > 1.0 ? 1.0 : d < 0.0001 ? 0.0001 : d;
                q *= Math.Pow(d, 1.0 / Opt.BufAggressivity);
                limit = Bits2Qp(r, Math.Max((minRate - size + _bufferIndex) * Opt.MinVbvUse, 1));
                if (q > limit) q = limit;
            }
            if (maxRate != 0)
            {
                double d = 2 * expected / size;
                d = d > 1.0 ? 1.0 : d < 0.0001 ? 0.0001 : d;
                q /= Math.Pow(d, 1.0 / Opt.BufAggressivity);
                limit = Bits2Qp(r, Math.Max(_bufferIndex * Opt.MaxVbvUse, 1));
                if (q < limit) q = limit;
            }
        }
        if (Opt.QSquish == 0.0 || qmin == qmax) return q < qmin ? qmin : q > qmax ? qmax : q;
        double min2 = Math.Log(qmin), max2 = Math.Log(qmax);
        q = Math.Log(q);
        q = (q - min2) / (max2 - min2) - 0.5;
        q *= -4.0;
        q = 1.0 / (1.0 + Math.Exp(q));
        q = q * (max2 - min2) + min2;
        return Math.Exp(q);
    }

    private double RcQScale(in RcEntry r, double rateFactor, int frame)
    {
        int type = r.NewPictType;
        double mbNum = Main.MbNum;
        var v = _rcValues;
        v[0] = Math.PI;
        v[1] = Math.E;
        v[2] = r.ITexBits * r.QScale;
        v[3] = r.PTexBits * r.QScale;
        v[4] = (r.ITexBits + r.PTexBits) * (double)r.QScale;
        v[5] = r.MvBits / mbNum;
        v[6] = r.PictType == 3 ? (r.FCode + r.BCode) * 0.5 : r.FCode;
        v[7] = r.ICount / mbNum;
        v[8] = r.McMbVarSum / mbNum;
        v[9] = r.MbVarSum / mbNum;
        v[10] = r.PictType == 1 ? 1 : 0;
        v[11] = r.PictType == 2 ? 1 : 0;
        v[12] = r.PictType == 3 ? 1 : 0;
        v[13] = _qScaleSum[type] / (double)_frameCount[type];
        v[14] = Opt.QComp;
        v[15] = _iCplxSum[1] / (double)_frameCount[1];
        v[16] = _iCplxSum[2] / (double)_frameCount[2];
        v[17] = _pCplxSum[2] / (double)_frameCount[2];
        v[18] = _pCplxSum[3] / (double)_frameCount[3];
        v[19] = (_iCplxSum[type] + _pCplxSum[type]) / (double)_frameCount[type];
        _rce = r;
        double bits = _rcEq.Eval(v);
        if (double.IsNaN(bits)) throw SharpFFException.InvalidArgument($"Error evaluating rc_eq \"{Opt.RcEq}\"");
        _pass1RcEqSum += bits;
        bits *= rateFactor;
        if (bits < 0.0) bits = 0.0;
        bits += 1.0;
        foreach (var o in Opt.RcOverride)
        {
            if (frame < o.Start || frame > o.End) continue;
            if (o.QScale != 0) bits = Qp2Bits(r, o.QScale); else bits *= o.Factor;
        }
        double q = Bits2Qp(r, bits);
        if (type == 1 && Opt.IQFactor < 0.0) q = -q * Opt.IQFactor + Opt.IQOffset;
        else if (type == 3 && Opt.BQFactor < 0.0) q = -q * Opt.BQFactor + Opt.BQOffset;
        return q < 1 ? 1 : q;
    }

    /// <summary>uint64 += float, which C evaluates in single precision.</summary>
    private static void AddF(ref ulong sum, float v) => sum = (ulong)((float)sum + v);

    private void CountEntry(in RcEntry r)
    {
        AddF(ref _iCplxSum[r.PictType], r.ITexBits * r.QScale);
        AddF(ref _pCplxSum[r.PictType], r.PTexBits * r.QScale);
        _mvBitsSum[r.PictType] += (ulong)(long)r.MvBits;
        _frameCount[r.PictType]++;
    }

    private void InitPass2()
    {
        int n = _rcEntries.Length, tooBig = 0, filter = (int)(Opt.QBlur * 4) | 1;
        ulong constBits = 0;
        var fps = Par.FrameRate.Num > 0 && Par.FrameRate.Den > 0 ? Par.FrameRate : new Rational(TbDen, TbNum);
        ulong available = (ulong)MathUtil.RescaleQ(Opt.BitRate, new Rational(n, 1), fps);
        for (int i = 0; i < n; i++)
        {
            ref var r = ref _rcEntries[i];
            r.NewPictType = r.PictType;
            CountEntry(r);
            constBits += (ulong)(long)(r.MvBits + r.MiscBits);
        }
        if (available < constBits) throw SharpFFException.InvalidArgument("requested bitrate is too low");
        double[] qscale = new double[n], blurred = new double[n];
        double rateFactor = 0, expected = 0;
        for (double step = 256 * 256; step > 0.0000001; step *= 0.5)
        {
            expected = 0;
            rateFactor += step;
            _bufferIndex = Opt.BufferSize / 2;
            for (int i = 0; i < n; i++)
            {
                qscale[i] = RcQScale(_rcEntries[i], rateFactor, i);
                _lastQScaleFor[_rcEntries[i].PictType] = qscale[i];
            }
            for (int i = Math.Max(0, n - 300); i < n; i++) qscale[i] = DiffLimitedQ(_rcEntries[i], qscale[i]);
            for (int i = n - 1; i >= 0; i--) qscale[i] = DiffLimitedQ(_rcEntries[i], qscale[i]);
            for (int i = 0; i < n; i++)
            {
                double q = 0.0, sum = 0.0;
                for (int j = 0; j < filter; j++)
                {
                    int index = i + j - filter / 2;
                    double d = index - i, coeff = Opt.QBlur == 0 ? 1.0 : Math.Exp(-d * d / (Opt.QBlur * Opt.QBlur));
                    if (index < 0 || index >= n || _rcEntries[i].NewPictType != _rcEntries[index].NewPictType) continue;
                    q += qscale[index] * coeff;
                    sum += coeff;
                }
                blurred[i] = q / sum;
            }
            for (int i = 0; i < n; i++)
            {
                ref var r = ref _rcEntries[i];
                r.NewQScale = (float)ModifyQScale(r, blurred[i], i);
                double bits = Qp2Bits(r, r.NewQScale) + r.MvBits + r.MiscBits;
                bits += 8 * VbvUpdate((int)bits);
                r.ExpectedBits = (ulong)expected;
                expected += bits;
            }
            if (expected > available)
            {
                rateFactor -= step;
                ++tooBig;
            }
        }
        if (tooBig == 40) throw SharpFFException.InvalidArgument("[lavc rc] Error: bitrate too low for this video with these parameters.");
        if (tooBig != 0 && Math.Abs(expected / available - 1.0) > 0.01) throw SharpFFException.InvalidArgument("[lavc rc] Error: 2pass curve failed to converge");
    }

    private void ReadStats(string stats)
    {
        int lines = 0;
        foreach (char c in stats) if (c == ';') lines++;
        int n = lines + _maxBFrames;
        if (n <= 0) throw SharpFFException.InvalidArgument("no 2-pass statistics");
        _rcEntries = new RcEntry[n];
        foreach (ref var r in _rcEntries.AsSpan())
        {
            r.PictType = r.NewPictType = 2;
            r.QScale = r.NewQScale = 118 * 2;
            r.MiscBits = Main.MbNum + 10;
            r.MbVarSum = Main.MbNum * 100;
        }
        int line = 0;
        string[] names = ["in", "out", "type", "q", "itex", "ptex", "mv", "misc", "fcode", "bcode", "mc-var", "var", "icount", "hbits"];
        var v = new double[14];
        foreach (string s in stats.Split(';'))
        {
            if (line >= lines) break;
            var parts = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < 14; i++)
                if (i >= parts.Length || !parts[i].StartsWith(names[i] + ":", StringComparison.Ordinal)
                    || !double.TryParse(parts[i].AsSpan(names[i].Length + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !double.IsFinite(v[i]))
                    throw SharpFFException.InvalidArgument($"statistics are damaged at line {line}, parser out={i}");
            if (v[0] < 0 || v[0] >= n) throw SharpFFException.InvalidArgument($"statistics are damaged at line {line}");
            if (v[2] is not (1 or 2 or 3)) throw SharpFFException.InvalidArgument($"invalid picture type {v[2]} at line {line}");
            if (v[8] < 0 || v[8] > MpvContext.MaxFCode || v[9] < 0 || v[9] > MpvContext.MaxFCode) throw SharpFFException.InvalidArgument($"invalid fcode {v[8]} / bcode {v[9]} at line {line}");
            ref var r = ref _rcEntries[(int)v[0]];
            (r.PictType, r.QScale, r.ITexBits, r.PTexBits, r.MvBits, r.MiscBits) = ((int)v[2], (float)v[3], (int)v[4], (int)v[5], (int)v[6], (int)v[7]);
            (r.FCode, r.BCode, r.McMbVarSum, r.MbVarSum, r.ICount, r.HeaderBits) = ((int)v[8], (int)v[9], (long)v[10], (long)v[11], (int)v[12], (int)v[13]);
            line++;
        }
    }

    /// <summary>ff_rate_control_init.</summary>
    private void InitRateControl()
    {
        if (Opt.MaxVbvUse == 0 && Opt.BufferSize != 0)
            Opt.MaxVbvUse = Opt.MaxRate != 0 ? Math.Clamp((float)(Opt.MaxRate / (Opt.BufferSize * Fps)), (float)(1.0 / 3), 1.0f) : 1.0f;
        _rcEq = Expr.Parse(Opt.RcEq ?? "tex^qComp", s_rcConsts, [("bits2qp", b => Bits2Qp(_rce, b)), ("qp2bits", q => Qp2Bits(_rce, q))]);
        for (int i = 0; i < 5; i++)
        {
            _pred[i] = new() { Coeff = 118 * 7.0, Count = 1.0, Decay = 0.4 };
            _iCplxSum[i] = _pCplxSum[i] = _mvBitsSum[i] = _qScaleSum[i] = 1;
            _frameCount[i] = 1;
            _lastQScaleFor[i] = 118 * 5;
        }
        _bufferIndex = Opt.InitialOccupancy;
        if (_bufferIndex == 0) _bufferIndex = (int)((uint)Opt.BufferSize * 3) / 4;
        if (Has(Flag.Pass2))
        {
            ReadStats(Opt.StatsIn ?? "");
            InitPass2();
        }
        else
        {
            _shortTermQSum = _shortTermQCount = _pass1RcEqSum = _pass1WantedBits = 0.001;
            if (Opt.QBlur > 1.0) throw SharpFFException.InvalidArgument("qblur too large");
            if (Opt.InitCplx != 0)
                for (int i = 0; i < 60 * 30; i++)
                {
                    double bits = Opt.InitCplx * (i / 10000.0 + 1.0) * Main.MbNum;
                    var r = new RcEntry { QScale = 118 * 2, FCode = 2, BCode = 1, MiscBits = 1, MbVarSum = Main.MbNum, McMbVarSum = (long)(bits * Main.MbNum / 100000) };
                    r.PictType = r.NewPictType = i % ((_gopSize + 3) / 4) == 0 ? 1 : i % (_maxBFrames + 1) != 0 ? 3 : 2;
                    r.PTexBits = (int)(bits * 0.9); // pict_type is still unset in C, so that every entry is treated as a P picture
                    r.MvBits = (int)(bits * 0.1);
                    CountEntry(r);
                    RcQScale(r, _pass1WantedBits / _pass1RcEqSum, i);
                    _pass1WantedBits += Opt.BitRate / Fps;
                }
        }
        if (AdaptiveQuant) (_cplxTab, _bitsTab) = (new float[Main.MbNum], new float[Main.MbNum]);
    }

    /// <summary>ff_vbv_update; returns the number of stuffing bytes.</summary>
    protected int VbvUpdate(int frameSize)
    {
        int size = Opt.BufferSize;
        if (size == 0) return 0;
        double fps = Fps, minRate = Opt.MinRate / fps, maxRate = Opt.MaxRate / fps;
        _bufferIndex -= frameSize;
        if (_bufferIndex < 0)
        {
            Log.Write(LogLevel.Error, "rc buffer underflow");
            _bufferIndex = 0;
        }
        int left = (int)(size - _bufferIndex - 1), lo = (int)minRate, hi = (int)maxRate;
        _bufferIndex += left < lo ? lo : left > hi ? hi : left;
        if (_bufferIndex <= size) return 0;
        int stuffing = (int)Math.Ceiling((_bufferIndex - size) / 8);
        if (stuffing < 4 && Id == CodecId.Mpeg4) stuffing = 4;
        _bufferIndex -= 8 * stuffing;
        return stuffing;
    }

    private static void UpdatePredictor(ref Predictor p, double q, double var, double size)
    {
        double coeff = size * q / (var + 1);
        if (var < 10) return;
        p.Count *= p.Decay;
        p.Coeff *= p.Decay;
        p.Count++;
        p.Coeff += coeff;
    }

    private void AdaptiveQuantization(double q)
    {
        var s = Main;
        float lumi = (float)(Opt.LumiMask / (128.0 * 128.0)), dark = (float)(Opt.DarkMask / (128.0 * 128.0));
        float bitsSum = 0, cplxSum = 0;
        int qmin = Opt.MbLMin, qmax = Opt.MbLMax, w = s.MbWidth, h = s.MbHeight;
        if (qmin == 0 || qmax == 0)
        {
            QMinMax(out int pmin, out int pmax, (int)s.PictType);
            if (qmin == 0) qmin = qmax != 0 ? Math.Min(pmin, qmax) : pmin;
            if (qmax == 0) qmax = Math.Max(pmax, qmin);
        }
        for (int i = 0; i < s.MbNum; i++)
        {
            int mbx = i % w, mby = i / w, xy = mbx + mby * s.MbStride, l = s.MbMean[xy], dist;
            float temp = (float)Math.Sqrt(s.McMbVar[xy]), spat = (float)Math.Sqrt(s.MbVar[xy]), cplx, factor, mbFactor = 0;
            if (spat < 4) spat = 4;
            if (temp < 4) temp = 4;
            if ((s.MbType[xy] & Cand.Intra) != 0)
            {
                cplx = spat;
                factor = (float)(1.0 + Opt.PMask);
            }
            else
            {
                cplx = temp;
                factor = (float)Math.Pow(temp, -Opt.TcplxMask);
            }
            factor = (float)(factor * Math.Pow(spat, -Opt.ScplxMask));
            factor = (float)(factor * (1.0 - (l - 128) * (l - 128) * (l > 127 ? lumi : dark)));
            if (mbx < w / 5)
            {
                dist = w / 5 - mbx;
                mbFactor = (float)dist / (w / 5);
            }
            else if (mbx > 4 * w / 5)
            {
                dist = mbx - 4 * w / 5;
                mbFactor = (float)dist / (w / 5);
            }
            if (mby < h / 5) mbFactor = MaxF(mbFactor, (float)(h / 5 - mby) / (h / 5));
            else if (mby > 4 * h / 5) mbFactor = MaxF(mbFactor, (float)(mby - 4 * h / 5) / (h / 5));
            factor = (float)(factor * (1.0 - Opt.BorderMask * mbFactor));
            if (factor < 0.00001) factor = 0.00001f;
            float bits = cplx * factor;
            cplxSum += cplx;
            bitsSum += bits;
            _cplxTab[i] = cplx;
            _bitsTab[i] = bits;
        }
        bool naq = (MpvFlags & MpvFlag.NAq) != 0;
        if (naq)
        {
            float factor = bitsSum / cplxSum;
            for (int i = 0; i < s.MbNum; i++)
            {
                float nq = (float)(q * _cplxTab[i] / _bitsTab[i]);
                nq *= factor;
                if (nq > qmax)
                {
                    bitsSum -= _bitsTab[i];
                    cplxSum = (float)(cplxSum - _cplxTab[i] * q / qmax);
                }
                else if (nq < qmin)
                {
                    bitsSum -= _bitsTab[i];
                    cplxSum = (float)(cplxSum - _cplxTab[i] * q / qmin);
                }
            }
            if (bitsSum < 0.001) bitsSum = 0.001f;
            if (cplxSum < 0.001) cplxSum = 0.001f;
        }
        for (int i = 0; i < s.MbNum; i++)
        {
            float nq = (float)(q * _cplxTab[i] / _bitsTab[i]);
            if (naq) nq *= bitsSum / cplxSum;
            double rounded = nq + 0.5; // naq can leave the range of int, which gives the smallest int in C
            int iq = rounded is > -2147483649.0 and < 2147483648.0 ? (int)rounded : int.MinValue;
            s.LambdaTable[i % w + i / w * s.MbStride] = iq > qmax ? qmax : iq < qmin ? qmin : iq;
        }

        static float MaxF(float a, float b) => a > b ? a : b;
    }

    private void Get2PassFCode()
    {
        if (Main.PictureNumber >= _rcEntries.Length) throw SharpFFException.InvalidArgument("Input is longer than 2-pass log file");
        Main.FCode = _rcEntries[Main.PictureNumber].FCode;
        Main.BCode = _rcEntries[Main.PictureNumber].BCode;
    }

    /// <summary>ff_rate_estimate_qscale.</summary>
    private float RateEstimateQScale(bool dryRun)
    {
        var s = Main;
        int number = s.PictureNumber, type = (int)s.PictType;
        QMinMax(out int qmin, out int qmax, type);
        double fps = Fps;
        if (number > 2 && !dryRun)
            UpdatePredictor(ref _pred[(int)_lastPictType], _lastQScale, Math.Sqrt(_lastPictType == PictureType.I ? _lastMbVarSum : _lastMcMbVarSum), _frameBits - _stuffingBits);
        bool pass2 = Has(Flag.Pass2);
        long wanted;
        if (pass2)
        {
            if (number >= _rcEntries.Length) throw SharpFFException.InvalidArgument("Input is longer than 2-pass log file");
            wanted = (long)_rcEntries[number].ExpectedBits;
        }
        else
        {
            var dts = type == 3 || LowDelay ? s.Cur : s.Last;
            double w = dts == null || dts.Pts == FFConst.NoPts ? Opt.BitRate * (double)number / fps : Opt.BitRate * (double)dts.Pts / fps;
            wanted = w >= 9223372036854775808.0 ? long.MaxValue : (long)Math.Max(w, long.MinValue);
        }
        double diff = (double)_totalBits - wanted;
        float comp = (float)((Opt.BitRateTolerance - diff) / Opt.BitRateTolerance), q;
        if (comp <= 0.0) comp = 0.001f;
        long var = type == 1 ? _mbVarSum : _mcMbVarSum;
        if (pass2) q = _rcEntries[number].NewQScale / comp;
        else
        {
            var r = new RcEntry { PictType = type, NewPictType = type, McMbVarSum = _mcMbVarSum, MbVarSum = _mbVarSum, QScale = 118 * 2, FCode = s.FCode, BCode = s.BCode, MiscBits = 1 };
            ref var p = ref _pred[type];
            double bits = p.Coeff * Math.Sqrt(var) / (r.QScale * p.Count);
            if (type == 1)
            {
                r.ICount = s.MbNum;
                r.ITexBits = (int)bits;
            }
            else
            {
                r.PTexBits = (int)(bits * 0.9);
                r.MvBits = (int)(bits * 0.1);
            }
            CountEntry(r);
            q = (float)RcQScale(r, _pass1WantedBits / _pass1RcEqSum * comp, number);
            q = (float)DiffLimitedQ(r, q);
            if (type == 2 || IntraOnly)
            {
                _shortTermQSum *= Opt.QBlur;
                _shortTermQCount *= Opt.QBlur;
                _shortTermQSum += q;
                _shortTermQCount++;
                q = (float)(_shortTermQSum / _shortTermQCount);
            }
            q = (float)ModifyQScale(r, q, number);
            _pass1WantedBits += Opt.BitRate / fps;
        }
        if (q < qmin) q = qmin;
        else if (q > qmax) q = qmax;
        if (AdaptiveQuant) AdaptiveQuantization(q);
        else q = (int)(q + 0.5);
        if (!dryRun)
        {
            _lastQScale = q;
            _lastMcMbVarSum = _mcMbVarSum;
            _lastMbVarSum = _mbVarSum;
        }
        return q;
    }
}
