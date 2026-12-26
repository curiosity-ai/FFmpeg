using SharpFF.Codec;
using SharpFF.Codec.Dca;

namespace SharpFF.Tests;

/// <summary>Writes syntactically valid DTS Express chunks with random values; mirrors the parsing order of dca_lbr.c.</summary>
internal sealed class LbrWriter
{
    private readonly Random _r;
    private readonly int _channels, _total, _nsub, _range, _rate, _minMono, _maxMono, _g3Start;
    private readonly bool _lfe;
    private readonly int[] _levels = new int[32], _order = new int[32];
    private readonly MemoryStream _out = new();
    private readonly List<bool> _bits = [];

    public LbrWriter(Random r, int rateCode, int channels, int flags)
    {
        _r = r;
        int rate = (int)DcaTables.DcaSamplingFreqs[rateCode], limit = (flags & 0x1c) switch { 0x14 => 0, 8 => 1, _ => 2 }, freqRange = DcaTables.DcaFreqRanges[rateCode];
        (_rate, _range) = (rate >> limit, freqRange - limit);
        _total = _channels = ((channels & 1) != 0 ? 1 : 0) + ((channels & 2) != 0 ? 2 : 0) + ((channels & 4) != 0 ? 2 : 0);
        if ((flags & 0x20) != 0) (_total, _channels) = (_total + 2, 2);
        _lfe = (flags & 2) != 0;
        _nsub = 8 << _range;
        _minMono = Math.Min(_nsub, _nsub * 2000 / (_rate / 2));
        _maxMono = Math.Min(_nsub, _nsub * 14000 / (_rate / 2));
        int bits = 192000, profile = bits >= 44000 * (_total + 2) ? 2 : bits >= 25000 * (_total + 2) ? 1 : 0;
        _g3Start = Math.Min(_nsub, _nsub * DcaTables.DcaAvgG3Freqs[profile] / (_rate / 2));
    }

    public MemoryStream Write()
    {
        if (_lfe)
        {
            bool hi = _r.Next(2) == 0;
            Put(hi ? 24 : 16, _r.Next(1 << (hi ? 24 : 16)));
            Put(8, _r.Next(40));
            for (int i = 0; i < 64; i++) Put(hi ? 6 : 4, _r.Next(hi ? 64 : 16));
            End(0x0a, 0);
        }
        Tonal();
        for (int ch1 = 0; ch1 < _channels; ch1 += 2) Pair(ch1 / 2, ch1 + 1 < _channels ? 2 : 1);
        return _out;
    }

    private void Put(int n, int v)
    {
        for (int i = 0; i < n; i++) _bits.Add((v >> i & 1) != 0);
    }

    /// <summary>Writes the code for a symbol; the reversed table is searched for its shortest index.</summary>
    private void Code(Vlc vlc, int symbol)
    {
        if (Find(vlc, 0, vlc.Bits, 0, 0, symbol)) return;
        if (!Find(vlc, 0, vlc.Bits, 0, 0, -1)) throw new InvalidOperationException($"no code for {symbol}");
        Put(3, 7); // escape: 8 bit value
        Put(8, symbol);
    }

    private bool Find(Vlc vlc, int offset, int bits, int prefix, int length, int symbol)
    {
        for (int i = 0; i < 1 << bits; i++)
        {
            int e = vlc.Table[offset + i], len = (sbyte)e;
            if (len > 0 && e >> 8 == symbol && i < 1 << len)
            {
                Put(length, prefix);
                Put(len, i);
                return true;
            }
            if (len < 0 && Find(vlc, e >> 8, -len, prefix | i << length, length + bits, symbol)) return true;
        }
        return false;
    }

    private void End(int id, int padding, int cut = 0)
    {
        Put(padding * 8, 0);
        while ((_bits.Count & 7) != 0) _bits.Add(false);
        var d = new byte[Math.Max(_bits.Count / 8 - cut, 1)];
        for (int i = 0; i < d.Length * 8; i++) if (_bits[i]) d[i / 8] |= (byte)(1 << (i & 7));
        _out.Write([(byte)(id | 0x80), (byte)(d.Length >> 8), (byte)d.Length]);
        _out.Write(d);
        _bits.Clear();
    }

    private void Tonal()
    {
        for (int i = 0; i < 6; i++) Put(6, _r.Next(16));
        int chBits = _total > 1 ? 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)_total - 1) : 0;
        for (int group = 0; group < 5; group++)
            for (int sf = 0, skip; sf < 1 << group; sf += skip != 0 ? 8 : 1)
            {
                int freq = 1;
                for (int n = _r.Next(4); n > 0; n--, freq++)
                {
                    int sym = _r.Next(2, 20), extra = _r.Next(1 << (sym >> 2)), diff = extra + DcaTables.DcaFstAmp[sym];
                    if (diff <= 1 || (freq + diff - 2) >> (5 - group) > _nsub * 4 - 6) break;
                    freq += diff - 2;
                    Code(DcaVlc.TnlGrp[group], sym);
                    Put(sym >> 2, extra);
                    int main = _r.Next(_total);
                    Put(chBits, main);
                    Code(DcaVlc.TnlScf, _r.Next(18));
                    Put(3, _r.Next(8));
                    for (int ch = 0; ch < _total; ch++)
                    {
                        if (ch == main) continue;
                        bool present = _r.Next(2) == 0;
                        Put(1, present ? 1 : 0);
                        if (!present) continue;
                        Code(DcaVlc.Damp, _r.Next(6));
                        Code(DcaVlc.Dph, _r.Next(8));
                    }
                }
                skip = _r.Next(2);
                Code(DcaVlc.TnlGrp[group], skip);
            }
        End(0x16, 8);
    }

    private void ScaleFactors()
    {
        Code(DcaVlc.FstRsdAmp, _r.Next(5, 20));
        for (int sf = 0; sf < 7;)
        {
            int dist = Math.Min(_r.Next(1, 6), 7 - sf);
            if (dist > 5) dist = 5;
            Code(DcaVlc.RsdApprx, dist - 1);
            Code(DcaVlc.RsdAmp, _r.Next(6));
            sf += dist;
        }
    }

    private static readonly int[] s_grid1Sb = [.. DcaTables.DcaGrid1ToScf];

    private void Pair(int i, int n)
    {
        int count = DcaTables.DcaScfToGrid1[_nsub - 1] + 1;
        for (int sb = 2; sb < count; sb++)
        {
            ScaleFactors();
            if (n == 2 && s_grid1Sb[sb] < _minMono) ScaleFactors();
        }
        for (int sb = 0; sb < _nsub - 4; sb++)
        {
            Code(DcaVlc.AvgG3, _r.Next(12, 17));
            if (n == 2 && sb + 4 < _minMono) Code(DcaVlc.AvgG3, _r.Next(12, 17));
        }
        bool part = n == 2 && _r.Next(3) != 0;
        if (part)
        {
            Put(8, _r.Next(256));
            for (int k = 0; k < (_nsub - _minMono + 3) / 4 * 8; k++) Code(DcaVlc.StGrid, _r.Next(20));
        }
        End(0x30 + i, part ? 4 : 0);

        int profile = _r.Next(256), ol = (profile >> 3) & 7, st = profile >> 6, max = profile & 7;
        var levels = new int[32];
        for (int sb = 0; sb < _nsub; sb++)
        {
            int f = sb * _rate / _nsub, a = 18000 / (12 * f / 1000 + 100 + 40 * st) + 20 * ol;
            levels[sb] = a <= 95 ? 1 : a <= 140 ? 2 : a <= 180 ? 3 : a <= 230 ? 4 : 5;
        }
        for (int sb = 0; sb < _nsub; sb++) _levels[sb] = levels[sb < 8 ? DcaTables.DcaSbReorder[max * 8 + sb] : sb];
        Put(8, profile);
        var g3 = new bool[2, 32];
        Lpc(2 * n * 16);
        Ts(n, 0, 2, false, g3);
        for (int k = 0; k < 2 * n; k++) ScaleFactors();
        End(0x40 + i, 8);

        Lpc(n * 8);
        Ts(n, 2, 4, false, g3);
        Grid2(n, 0, 1, false);
        Ts(n, 4, 6, false, g3);
        End(0x50 + i, 8);

        Grid2(n, 1, 3, false);
        Ts(n, 6, _maxMono, false, g3);
        if (n == 2)
        {
            for (int sb = 2; sb < count; sb++) if (s_grid1Sb[sb] >= _minMono) ScaleFactors();
            for (int sb = 0; sb < _nsub - 4; sb++) if (sb + 4 >= _minMono) Code(DcaVlc.AvgG3, _r.Next(12, 17));
            Grid2(n, 0, 3, true);
        }
        Ts(n, _minMono, _nsub, true, g3);
        End(0x60 + i, 8, _r.Next(3) == 0 ? _r.Next(_bits.Count / 8) : 0);
    }

    /// <summary>Small reflection coefficients keep the predictors stable.</summary>
    private void Lpc(int codes)
    {
        for (int k = 0; k < codes; k++) Put(4, _r.Next(6, 11));
    }

    private void Grid2(int n, int start, int end, bool flag)
    {
        for (int sb = start; sb < Math.Min(end, DcaTables.DcaScfToGrid2[_nsub - 1] + 1); sb++)
            for (int ch = 0; ch < n; ch++)
            {
                if ((ch != 0 && DcaTables.DcaGrid2ToScf[sb] >= _minMono) != flag) continue;
                for (int k = 0; k < 8; k++)
                {
                    bool coded = _r.Next(2) == 0;
                    Put(1, coded ? 1 : 0);
                    for (int j = 0; coded && j < 8; j++) Code(DcaVlc.Grid2, _r.Next(8));
                }
            }
    }

    private void Ts(int n, int start, int end, bool flag, bool[,] g3)
    {
        for (int sb = start; sb < end; sb++)
        {
            int re = sb;
            if (sb >= 6)
            {
                if (flag && sb < _maxMono) re = _order[sb];
                else
                {
                    Put(_range + 3, sb);
                    _order[sb] = re;
                }
            }
            if (sb == 12) for (int g = 0; g < _g3Start - 4; g++) Grid3(n, g, flag, g3);
            else if (sb < 12 && re >= 4) Grid3(n, re - 4, flag, g3);
            if (n == 2)
            {
                if (!flag || re >= _maxMono) Put(8, _r.Next(256));
                if (flag && re >= _minMono) Put(8, _r.Next(256));
            }
            bool mono = sb < _maxMono && re >= _minMono;
            for (int k = 0; k < (mono ? flag && n == 1 ? 0 : 1 : n); k++) Channel(_levels[sb]);
        }
    }

    private void Grid3(int n, int sb, bool flag, bool[,] done)
    {
        for (int ch = 0; ch < n; ch++)
        {
            if ((ch != 0 && sb + 4 >= _minMono) != flag || done[ch, sb]) continue;
            for (int k = 0; k < 8; k++) Code(DcaVlc.Grid3, _r.Next(12));
            done[ch, sb] = true;
        }
    }

    private void Channel(int level)
    {
        bool method = _r.Next(2) == 0;
        Put(1, method ? 1 : 0);
        switch (level)
        {
            case 1: for (int k = 0; k < 16; k++) Put(8, _r.Next(256)); break;
            case 2 when method:
                for (int k = 0; k < 128; k++) if (_r.Next(2) == 0) Put(1, 0); else Put(2, 1 | _r.Next(2) << 1);
                break;
            case 2: for (int k = 0; k < 26; k++) Put(8, _r.Next(243)); break;
            case 3: for (int k = 0; k < 43; k++) Put(7, _r.Next(125)); break;
            case 4: for (int k = 0; k < 128; k++) Code(DcaVlc.Rsd, _r.Next(8)); break;
            default: for (int k = 0; k < 128; k++) Put(4, _r.Next(16)); break;
        }
    }
}
