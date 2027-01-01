// Port of libavfilter/vf_readvitc.c and vf_readeia608.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterMotion()
    {
        Add("readvitc", static () => new ReadVitcFilter());
        Add("readeia608", static () => new ReadEia608Filter());
        RegisterLate();
    }

    static partial void RegisterLate();
}

/// <summary>Reads vertical interval time codes: nine groups of two sync bits and eight data bits in a line.</summary>
public sealed class ReadVitcFilter : VideoFilter
{
    private int _scan, _black, _white, _gray, _group;
    private readonly byte[] _data = new byte[9];

    protected internal override void Init()
    {
        (_scan, _black, _white) = (Options.I("scan_max"), (int)(Options.D("thr_b") * 255), (int)(Options.D("thr_w") * 255));
        if (_black > _white) throw Invalid("black threshold greater than white threshold");
        _gray = _white - (_white - _black) / 2;
    }

    protected internal override void ConfigureInput(Link l) => _group = l.Width * 5 / 48;

    /// <summary>get_vitc_crc.</summary>
    private static byte Crc(ReadOnlySpan<byte> l)
    {
        int c = 0x01 | l[0] << 2;
        c ^= l[0] >> 6 | 0x04 | l[1] << 4;
        c ^= l[1] >> 4 | 0x10 | l[2] << 6;
        c ^= l[2] >> 2 | 0x40;
        c ^= l[3];
        c ^= 0x01 | l[4] << 2;
        c ^= l[4] >> 6 | 0x04 | l[5] << 4;
        c ^= l[5] >> 4 | 0x10 | l[6] << 6;
        c ^= l[6] >> 2 | 0x40;
        c ^= l[7] ^ 0x01;
        c &= 255;
        return (byte)(c >> 2 | c << 6);
    }

    private bool ReadLine(ReadOnlySpan<byte> s)
    {
        Array.Clear(_data);
        int x = 0, group = 0;
        for (; x < s.Length && group < 9; group++)
        {
            while (x < s.Length && s[x] < _white) x++;
            while (x < s.Length && s[x] > _black) x++;
            int start = x = Math.Max(x - (_group + 10) / 20, 1);
            if (start + _group > s.Length || Average(s, x) < _white) break;
            if (Average(s, start + _group / 10) > _black) break;
            for (int pit = 0; pit < 8; pit++)
            {
                x = start + (pit + 2) * _group / 10;
                if (Average(s, x) > _gray) _data[group] |= (byte)(1 << pit);
            }
        }
        return group == 9 && Crc(_data) == _data[8];

        static int Average(ReadOnlySpan<byte> s, int x) => (s[x - 1] + (x < s.Length ? s[x] : 0) + (x + 1 < s.Length ? s[x + 1] : 0)) / 3; // C reads the padding of the row
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool found = false;
        int h = _scan >= 0 ? Math.Min(In.Height, _scan) : In.Height;
        for (int y = 0; y < h && !found; y++) found = ReadLine(f.Row(0, y, In.Width));
        Meta(f, "lavfi.readvitc.found", found ? "1" : "0");
        if (found)
        {
            var d = _data;
            int hh = Bcd(d[7] & 3, d[6] & 15), mm = Bcd(d[5] & 7, d[4] & 15), ss = Bcd(d[3] & 7, d[2] & 15), ff = Bcd(d[1] & 3, d[0] & 15);
            Meta(f, "lavfi.readvitc.tc_str", string.Create(CultureInfo.InvariantCulture, $"{hh:D2}:{mm:D2}:{ss:D2}{((d[1] & 4) != 0 ? ';' : ':')}{ff:D2}"));
        }
        Send(0, f);

        static int Bcd(int high, int low) => high > 9 || low > 9 ? 0 : 10 * high + low;
    }
}

/// <summary>Reads the two characters of closed caption lines.</summary>
public sealed class ReadEia608Filter : VideoFilter
{
    private const int Lag = 25;
    private int _start, _end, _max, _black, _white;
    private float _spw;
    private bool _parity, _lowPass;
    private int[] _histogram = [], _input = [], _raw = [], _runs = [];
    private bool[] _high = [], _bits = [];
    private float[] _filtered = [];

    protected internal override void ConfigureInput(Link l)
    {
        _max = (1 << l.Desc.Comp[0].Depth) - 1;
        _histogram = new int[_max + 1];
        int n = l.Width + Lag;
        (_input, _raw, _runs, _high, _bits, _filtered) = (new int[n], new int[l.Width], new int[n + 1], new bool[n], new bool[n + 1], new float[n]);
        if (!SetOptions()) throw Invalid("Invalid range.");
    }

    private bool SetOptions()
    {
        (_spw, _parity, _lowPass) = (Options.F("spw"), Options.B("chp"), Options.B("lp"));
        int start = Options.I("scan_min"), end = Math.Min(Options.I("scan_max"), In.Height - 1);
        if (start > end) return false;
        (_start, _end) = (start, end);
        return true;
    }

    protected override void OnOptionsChanged()
    {
        if (SetOptions()) return;
        Options.SetValue("scan_min", _start);
        Options.SetValue("scan_max", _end);
    }

    private void Load(Frame f, int line)
    {
        int w = In.Width;
        if (_max > 255)
        {
            var s = f.Row(0, line, 2 * w);
            for (int x = 0; x < w; x++) _raw[x] = BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * x)..]);
        }
        else
        {
            var s = f.Row(0, line, w);
            for (int x = 0; x < w; x++) _raw[x] = s[x];
        }
        var d = _input.AsSpan(Lag, w);
        if (_lowPass)
            for (int x = 0; x < w; x++)
            {
                int sum = 6;
                for (int k = -3; k <= 3; k++) sum += _raw[Math.Clamp(x + k, 0, w - 1)];
                d[x] = sum / 7;
            }
        else _raw.CopyTo(d);
    }

    private void FindBlackAndWhite()
    {
        var h = _histogram;
        Array.Clear(h);
        foreach (int v in _input.AsSpan(Lag)) h[Math.Min(v, _max)]++;
        int start = Array.FindIndex(h, static n => n != 0), end = Array.FindLastIndex(h, static n => n != 0), middle = start + (end - start) / 2;
        (_black, _white) = (0, 0);
        int count = 0;
        for (int i = start; i <= middle; i++) if (h[i] > count) (count, _black) = (h[i], i);
        count = 0;
        for (int i = end; i >= middle; i--) if (h[i] > count) (count, _white) = (h[i], i);
    }

    private static (float Mean, float Deviation) Statistics(ReadOnlySpan<float> v)
    {
        float sum = 0f, d = 0f;
        foreach (float f in v) sum += f;
        float mean = sum / v.Length;
        foreach (float f in v) d += (f - mean) * (f - mean);
        return (mean, MathF.Sqrt(d / (v.Length - 1)));
    }

    /// <summary>thresholding with threshold 1 and influence 0: values far from the running average do not change the filter state.</summary>
    private void Threshold(int w)
    {
        var f = _filtered;
        for (int i = Lag; i < f.Length; i++) f[i] = _input[i] / 255f;
        int n = (int)(w * _spw);
        for (int i = 0; i < Lag; i++) f[i] = Statistics(f.AsSpan(0, n)).Mean;
        var (mean, deviation) = Statistics(f.AsSpan(0, Lag));
        for (int i = Lag; i < f.Length; i++)
        {
            float v = f[i];
            if (Math.Abs(v - mean) > 1f * deviation)
            {
                _high[i] = v > mean;
                f[i] = 0f * v + 1f * f[i - 1];
            }
            else _high[i] = Math.Abs(_input[i] - _black) > Math.Abs(_input[i] - _white);
            (mean, deviation) = Statistics(f.AsSpan(i - Lag, Lag));
        }
    }

    private int FindRuns()
    {
        int n = 0, last = Lag;
        Array.Clear(_runs);
        for (int i = Lag + 1; i < _high.Length; i++)
        {
            if (_high[i] == _high[last]) continue;
            (_runs[n], _bits[n++]) = (i - last, _high[last]);
            last = i;
        }
        (_runs[n], _bits[n]) = (_high.Length - last, _high[last]);
        return n + 1;
    }

    private bool ReadLine(Frame f, int line, out int first, out int second)
    {
        first = second = 0;
        int w = In.Width;
        Load(f, line);
        FindBlackAndWhite();
        if (_white - _black < 5) return false;
        Threshold(w);
        int n = FindRuns();
        if (n < 15 || _bits[14] || w / (float)_runs[14] is < 12f or > 15f) return false;
        float size = 0f;
        for (int i = 14; i < n; i++) size += _runs[i];
        size /= 19f;
        for (int i = 1; i < 14; i++) if (_runs[i] / size is > 1.5f or < 0.2f) return false;
        if (_runs[15] / size < 0.45f) return false;
        int codes = 0, count = 0;
        for (int i = 14; i < n && count < 19; i++)
            for (int k = 0, run = Round(_runs[i] / size); count < 19 && k < run; k++) codes |= (_bits[i] ? 1 : 0) << count++;
        (first, second) = (codes >> 3 & 255, codes >> 11 & 255);
        if (_parity)
        {
            if ((System.Numerics.BitOperations.PopCount((uint)first) & 1) == 0) first = 0x7f;
            if ((System.Numerics.BitOperations.PopCount((uint)second) & 1) == 0) second = 0x7f;
        }
        return true;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int found = 0;
        for (int y = _start; y <= _end; y++)
        {
            if (!ReadLine(f, y, out int a, out int b)) continue;
            Meta(f, string.Create(CultureInfo.InvariantCulture, $"lavfi.readeia608.{found}.cc"), $"0x{a:X2}{b:X2}");
            Meta(f, string.Create(CultureInfo.InvariantCulture, $"lavfi.readeia608.{found++}.line"), y);
        }
        Send(0, f);
    }
}
