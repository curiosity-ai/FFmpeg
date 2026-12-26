// Port of libavfilter/af_surround.c (LGPL-2.1-or-later).
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>Spreads the channels of the input over more loudspeakers.</summary>
public sealed class SurroundFilter : BlockFilter
{
    private const int FL = 0, FR = 1, FC = 2, LFE = 3, BL = 4, BR = 5, BC = 6, SL = 7, SR = 8, Count = 9;
    private const float Pi = MathF.PI, HalfPi = (float)(Math.PI / 2), QuarterPi = (float)(Math.PI / 4), MinSum = 0.00000001f;
    private static readonly string[] s_names = ["fl", "fr", "fc", "lfe", "bl", "br", "bc", "sl", "sr"];
    private static ReadOnlySpan<int> Speakers => [0, 1, 2, 3, 4, 5, 8, 9, 10];

    private ChannelLayout _in, _out;
    private readonly float[] _x = new float[Count], _y = new float[Count];
    private float[] _levelIn = [], _levelOut = [];
    private int _size, _bins;
    private float _windowGain, _low, _high;
    private float[] _window = [], _work = [];
    private float[][] _history = [], _input = [], _output = [], _overlap = [], _factor = [], _smooth = [];
    private float[] _xPos = [], _yPos = [], _lPhase = [], _rPhase = [], _cPhase = [], _cMag = [], _lfeMag = [], _lfePhase = [], _total = [];
    private ExactRdft<float>? _forward, _inverse;
    private readonly Samples<float> _d = new();

    protected internal override void Init()
    {
        int lowcut = Options.I("lfe_low"), highcut = Options.I("lfe_high");
        if (lowcut >= highcut) throw SharpFFException.InvalidArgument($"Low cut-off '{lowcut}' should be less than high cut-off '{highcut}'.");
        if (!ChannelLayout.TryParse(Options.Str("chl_in"), out _in) || !ChannelLayout.TryParse(Options.Str("chl_out"), out _out))
            throw SharpFFException.InvalidArgument("surround: invalid channel layout");
        ReadOnlySpan<string> outputs =
        [
            "mono", "stereo", "2.1", "3.0(back)", "quad(side)", "3.0", "3.1", "quad", "4.0", "4.1", "5.0(side)", "5.1(side)", "5.0", "5.1", "6.0", "6.1", "7.0", "7.1", "octagonal",
        ];
        bool known = false;
        foreach (string s in outputs) known |= ChannelLayout.TryParse(s, out var l) && l == _out;
        bool wide = _out.Order == ChannelOrder.Native && _out.Mask == 0x63f;
        if (!known || _in.Order != ChannelOrder.Native || !(_in.Mask is 0x3 or 0xb or 0x7 || wide && _in.Mask is 0x607 or 0x60f or 0x3f))
            throw SharpFFException.InvalidArgument($"Unsupported upmix: '{_in.Describe()}' -> '{_out.Describe()}'.");
        _size = Options.I("win_size");
        _window = new float[_size];
        float overlap = WindowFunctions.Generate(_window, Options.I("win_func"));
        if (Options.F("overlap") == 1) Options.SetRuntime(Name, "overlap", overlap.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        for (int i = 0; i < _size; i++) _window[i] = MathF.Sqrt(_window[i] / _size);
        SetHop();
        var sum = new float[_size];
        for (int j = 0; j < _size; j += Hop)
            for (int i = 0; i < _size; i++) sum[(i + j) % _size] += _window[i];
        float max = 0;
        foreach (float v in sum) max = FMath<float>.Max(v, max);
        _windowGain = 1f / (max * MathF.Sqrt(_size));
        for (int i = 0; i < Count; i++) if (i != LFE) (_x[i], _y[i]) = (Options.F(s_names[i] + "x"), Options.F(s_names[i] + "y"));
        SpreadAll("");
    }

    private void SetHop() => Hop = Math.Max(1, (int)(_size * (1.0 - Options.F("overlap"))));

    private void SpreadAll(string cmd)
    {
        if (cmd is "" or "allx" && Options.F("allx") >= 0) Array.Fill(_x, Options.F("allx"));
        if (cmd is "" or "ally" && Options.F("ally") >= 0) Array.Fill(_y, Options.F("ally"));
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.FltP);
        In.In.Layouts = ValueSet<ChannelLayout>.Of(_in);
        Out.Out.Layouts = ValueSet<ChannelLayout>.Of(_out);
    }

    private void SetLevels(float[] levels, ChannelLayout layout, string suffix, bool all)
    {
        if (all) Array.Fill(levels, Options.F("level" + suffix));
        for (int i = 0; i < Count; i++)
        {
            int ch = layout.IndexOf(Speakers[i]);
            if (ch >= 0) levels[ch] = Options.F(s_names[i] + suffix);
        }
    }

    protected internal override void ConfigureInput(Link link)
    {
        int n = link.Layout.Channels;
        _forward = new(_size, false);
        _levelIn = new float[n];
        SetLevels(_levelIn, _in, "_in", true);
        (_history, _input, _work) = (Buffers(n, _size), Buffers(n, _size + 2), new float[_size + 2]);
        _low = (float)(1f * Options.I("lfe_low") / (link.SampleRate * 0.5) * (_size / 2));
        _high = (float)(1f * Options.I("lfe_high") / (link.SampleRate * 0.5) * (_size / 2));
    }

    protected internal override void ConfigureOutput(Link link)
    {
        int n = link.Layout.Channels;
        _inverse = new(_size, true);
        _levelOut = new float[n];
        SetLevels(_levelOut, _out, "_out", true);
        _bins = _size / 2 + 1;
        (_factor, _smooth, _output, _overlap) = (Buffers(n, _bins), Buffers(n, _bins), Buffers(n, _size + 2), Buffers(n, _size * 2));
        (_xPos, _yPos, _lPhase, _rPhase, _cPhase) = (new float[_bins], new float[_bins], new float[_bins], new float[_bins], new float[_bins]);
        (_cMag, _lfeMag, _lfePhase, _total) = (new float[_bins], new float[_bins], new float[_bins], new float[_bins]);
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        for (int i = 0; i < Count; i++)
            if (i == LFE) continue;
            else if (cmd == s_names[i] + "x") _x[i] = Options.F(cmd);
            else if (cmd == s_names[i] + "y") _y[i] = Options.F(cmd);
        SpreadAll(cmd);
        SetLevels(_levelIn, _in, "_in", cmd == "level_in");
        SetLevels(_levelOut, _out, "_out", cmd == "level_out");
        SetHop();
        return true;
    }

    // ----- positions -----

    private static float Clip(float v) => CMath.Clip(v, -1f, 1f);
    private static float Square(float v) => v * v;
    private static int DiffSign(float a, float b) => (a > b ? 1 : 0) - (a < b ? 1 : 0);
    private static float Distance(float a) => FMath<float>.Min(MathF.Sqrt(1f + Square(MathF.Tan(a))), MathF.Sqrt(1f + Square(1f / MathF.Tan(a))));

    private static void TurnAngle(ref float x, ref float y, float angle)
    {
        if (angle == 90f) return;
        float reference = angle * Pi / 180f, r = Hypot(x, y), a = MathF.Atan2(x, y);
        r /= Distance(a);
        if (Math.Abs(a) <= QuarterPi) a *= reference / HalfPi;
        else a = Pi + (-2f * Pi + reference) * (Pi - Math.Abs(a)) * DiffSign(a, 0f) / (3f * HalfPi);
        r *= Distance(a);
        x = Clip(MathF.Sin(a) * r);
        y = Clip(MathF.Cos(a) * r);
    }

    private static void ApplyFocus(ref float x, ref float y, float focus)
    {
        if (focus == 0f) return;
        float a = MathF.Atan2(x, y), ra = Distance(a), r = CMath.Clip(Hypot(x, y) / ra, 0f, 1f);
        r = focus > 0f ? 1f - MathF.Pow(1f - r, 1f + focus * 20f) : MathF.Pow(r, 1f - focus * 20f);
        r *= ra;
        x = Clip(MathF.Sin(a) * r);
        y = Clip(MathF.Cos(a) * r);
    }

    private static void Position(float a, float p, out float x, out float y)
    {
        if (p > Pi) p = 2f * Pi - p;
        x = Clip(a + a * FMath<float>.Max(0f, p * p - HalfPi));
        y = Clip(MathF.Cos(a * HalfPi + Pi) * MathF.Cos(HalfPi - p / Pi) * 2.30258509299404568402f + 1f);
    }

    private float Lfe(bool output, int n, float center, ref float total, int mode)
    {
        if (!output || !(n < _high)) return 0;
        float m = n < _low ? 1f : .5f * (1f + MathF.Cos(Pi * (_low - n) / (_low - _high)));
        m *= center;
        if (mode != 0) total -= m;
        return m;
    }

    /// <summary>filter_stereo, filter_2_1 and filter_surround.</summary>
    private void Analyse()
    {
        bool center = _in.Mask == 0x7, low = _in.Mask == 0xb, lfe = !low && Options.B("lfe") && _out.IndexOf(3) >= 0;
        float angle = Options.F("angle"), focus = Options.F("focus");
        int mode = Options.I("lfe_mode");
        ReadOnlySpan<float> left = _input[0], right = _input[1], third = center || low ? _input[2] : default;
        for (int n = 0; n < _bins; n++)
        {
            float lr = left[2 * n], li = left[2 * n + 1], rr = right[2 * n], ri = right[2 * n + 1];
            float lm = Hypot(lr, li), rm = Hypot(rr, ri), total = Hypot(lm, rm), lp = MathF.Atan2(li, lr), rp = MathF.Atan2(ri, rr), sum = lm + rm;
            float cm = center ? Hypot(third[2 * n], third[2 * n + 1]) : sum * 0.5f;
            _cPhase[n] = center ? MathF.Atan2(third[2 * n + 1], third[2 * n]) : MathF.Atan2(li + ri, lr + rr);
            sum = sum < MinSum ? 1f : sum;
            Position((lm - rm) / sum, Math.Abs(lp - rp), out float x, out float y);
            TurnAngle(ref x, ref y, angle);
            ApplyFocus(ref x, ref y, focus);
            if (low) (_lfeMag[n], _lfePhase[n]) = (Hypot(third[2 * n], third[2 * n + 1]), MathF.Atan2(third[2 * n + 1], third[2 * n]));
            else _lfeMag[n] = Lfe(lfe, n, cm, ref total, mode);
            (_xPos[n], _yPos[n], _lPhase[n], _rPhase[n], _cMag[n], _total[n]) = (x, y, lp, rp, cm, total);
        }
    }

    /// <summary>calculate_factors.</summary>
    private void Factors(Span<float> f, int speaker)
    {
        ReadOnlySpan<float> xs = _xPos.AsSpan(0, f.Length), ys = _yPos.AsSpan(0, f.Length);
        if (speaker < 0)
        {
            f.Fill(1);
            return;
        }
        float px = _x[speaker], py = _y[speaker];
        for (int n = 0; n < f.Length; n++)
        {
            float x = xs[n], y = ys[n];
            float a = speaker switch
            {
                FC or LFE or BC => 1f - Math.Abs(x),
                FL or BL or SL => .5f * (x + 1f),
                _ => .5f * (-x + 1f),
            };
            float b = speaker switch
            {
                FC or FL or FR => (y + 1f) * .5f,
                LFE or SL or SR => 1f - Math.Abs(y),
                BC => (1f - y) * .5f,
                _ => 1f - (y + 1f) * .5f,
            };
            f[n] = MathF.Pow(a, px) * MathF.Pow(b, py);
        }
    }

    /// <summary>stereo_upmix, l2_1_upmix and surround_upmix.</summary>
    private void Upmix(int ch)
    {
        int speaker = Speakers.IndexOf(_out.ChannelAt(ch));
        bool low = _in.Mask == 0xb;
        Span<float> factor = _factor[ch];
        Factors(factor, low && speaker == LFE || _in.Mask == 0x7 && speaker == FC ? -1 : speaker);
        float smooth = Options.F("smooth");
        if (smooth > 0)
        {
            var s = _smooth[ch].AsSpan(0, factor.Length);
            for (int n = 0; n < s.Length; n++) s[n] = smooth * factor[n] + (1f - smooth) * s[n];
            factor = s;
        }
        ReadOnlySpan<float> mag = speaker switch { FC => _cMag, LFE => _lfeMag, _ => _total };
        ReadOnlySpan<float> phase = speaker switch { LFE when low => _lfePhase, FC or LFE or BC => _cPhase, FL or BL or SL => _lPhase, _ => _rPhase };
        var dst = _output[ch].AsSpan(0, 2 * factor.Length);
        for (int n = 0; n < factor.Length; n++)
        {
            float m = mag[n] * factor[n];
            var (sin, cos) = MathF.SinCos(phase[n]);
            dst[2 * n] = m * cos;
            dst[2 * n + 1] = m * sin;
        }
    }

    private static void Put(float[] d, int n, float mag, float phase)
    {
        var (sin, cos) = MathF.SinCos(phase);
        d[2 * n] = mag * cos;
        d[2 * n + 1] = mag * sin;
    }

    private static float Weight(float x, float y, float px, float py, float mag) => MathF.Pow(x, px) * MathF.Pow((y + 1f) * .5f, py) * mag;

    /// <summary>filter_5_0_side, filter_5_1_side and filter_5_1_back, all with 7.1 as output.</summary>
    private void Widen()
    {
        bool back = _in.Mask == 0x3f, withLfe = _in.Mask != 0x607, lfe = Options.B("lfe") && _out.IndexOf(3) >= 0;
        int mode = Options.I("lfe_mode"), first = withLfe ? 4 : 3;
        float[] fl = _input[0], fr = _input[1], fc = _input[2], sl = _input[first], sr = _input[first + 1];
        for (int n = 0; n < _bins; n++)
        {
            int k = 2 * n;
            float cr = fc[k], ci = fc[k + 1], fml = Hypot(fl[k], fl[k + 1]), fmr = Hypot(fr[k], fr[k + 1]), sml = Hypot(sl[k], sl[k + 1]), smr = Hypot(sr[k], sr[k + 1]);
            float fpl = MathF.Atan2(fl[k + 1], fl[k]), fpr = MathF.Atan2(fr[k + 1], fr[k]), spl = MathF.Atan2(sl[k + 1], sl[k]), spr = MathF.Atan2(sr[k + 1], sr[k]);
            float suml = fml + sml, sumr = fmr + smr, totall = Hypot(fml, sml), totalr = Hypot(fmr, smr);
            float dl = suml < MinSum ? DiffSign(fml, sml) : (fml - sml) / suml, dr = sumr < MinSum ? DiffSign(fmr, smr) : (fmr - smr) / sumr;
            // the phases of the pair of channels that the input does not have
            float npl = MathF.Atan2(fl[k + 1] + sl[k + 1], fl[k] + sl[k]), npr = MathF.Atan2(fr[k + 1] + sr[k + 1], fr[k] + sr[k]);
            Position(dl, Math.Abs(fpl - spl), out float xl, out float yl);
            Position(dr, Math.Abs(fpr - spr), out float xr, out float yr);
            Put(_output[0], n, Weight(.5f * (xl + 1f), yl, _x[FL], _y[FL], totall), fpl);
            Put(_output[1], n, Weight(.5f * (xr + 1f), yr, _x[FR], _y[FR], totalr), fpr);
            (_output[2][k], _output[2][k + 1]) = (cr, ci);
            if (withLfe) (_output[3][k], _output[3][k + 1]) = (_input[3][k], _input[3][k + 1]);
            else
            {
                float total = 0;
                Put(_output[3], n, Lfe(lfe, n, Hypot(cr, ci), ref total, mode), MathF.Atan2(ci, cr));
            }
            Put(_output[4], n, Weight(.5f * (-xl + 1f), yl, _x[BL], _y[BL], totall), back ? spl : npl);
            Put(_output[5], n, Weight(.5f * (-xr + 1f), yr, _x[BR], _y[BR], totalr), back ? spr : npr);
            Put(_output[6], n, Weight(1f - Math.Abs(xl), yl, _x[SL], _y[SL], totall), back ? npl : spl);
            Put(_output[7], n, Weight(1f - Math.Abs(xr), yr, _x[SR], _y[SR], totalr), back ? npr : spr);
        }
    }

    protected override void Block(Frame f)
    {
        for (int c = 0; c < _history.Length; c++)
        {
            Append(_history[c], f, c);
            float level = _levelIn[c];
            ReadOnlySpan<float> s = _history[c];
            Span<float> t = _work.AsSpan(0, s.Length), w = _window.AsSpan(0, s.Length);
            for (int n = 0; n < t.Length; n++) t[n] = s[n] * w[n] * level;
            _forward!.Transform(t, _input[c]);
        }
        bool spread = _in.Mask is 0x3 or 0xb or 0x7;
        if (spread) Analyse();
        else Widen();
        var o = NewAudio(Out, f.SampleCount);
        _d.Alloc(_output.Length, Hop);
        for (int c = 0; c < _output.Length; c++)
        {
            if (spread) Upmix(c);
            _inverse!.Transform(_output[c], _work);
            var ov = _overlap[c];
            ov.AsSpan(Hop, _size).CopyTo(ov);
            ov.AsSpan(_size, Hop).Clear();
            float level = _levelOut[c] * _windowGain;
            Span<float> d = ov.AsSpan(0, _size), w = _window.AsSpan(0, d.Length), t = _work.AsSpan(0, d.Length);
            for (int n = 0; n < d.Length; n++) d[n] += t[n] * w[n] * level;
            d[..Hop].CopyTo(_d.Span(c));
        }
        o.CopyProps(f);
        _d.Alloc(_output.Length, f.SampleCount).Save(o);
        Graph.Recycle(f);
        Send(0, o);
    }
}
