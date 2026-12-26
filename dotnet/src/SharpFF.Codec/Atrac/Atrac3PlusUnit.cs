// Port of libavcodec/atrac3plus.c and atrac3plus.h (LGPL-2.1-or-later).
using SharpFF.Util;
using static SharpFF.Codec.Atrac.Atrac3PlusTables;

namespace SharpFF.Codec.Atrac;

/// <summary>Atrac3pChanUnitCtx: the state and the bitstream parser of one mono or stereo channel unit.</summary>
internal sealed class Atrac3PlusUnit
{
    public const int Subbands = 16, SubbandSamples = 128, FrameSamples = 2048, PowerCompOff = 15;

    public struct Envelope
    {
        public bool HasStart, HasStop;
        public int Start, Stop;
    }

    public struct Waves
    {
        public Envelope Pending, Current;
        public int Count, Index;
    }

    public struct Wave
    {
        public int Freq, Amp, Phase;
    }

    public sealed class WaveSet
    {
        public bool Present;
        public int Bands, Index;
        public readonly byte[] Sharing = new byte[16], Master = new byte[16], Invert = new byte[16];
        public readonly Wave[] Waves = new Wave[48];
    }

    public sealed class Channel
    {
        public int Number, Coded, FillMode, SplitPoint, TableType;
        public readonly int[] WordLen = new int[32], ScaleIndex = new int[32], TabIndex = new int[32];
        public readonly short[] Spectrum = new short[FrameSamples];
        public readonly byte[] PowerLevels = new byte[5];
        public byte[] Shape = new byte[16], ShapePrev = new byte[16];
        public AtracGainInfo[] Gain = NewGain(), GainPrev = NewGain();
        public Waves[] Tones = new Waves[16], TonesPrev = new Waves[16];
        public readonly float[] Overlap = new float[FrameSamples];
        public readonly float[] History1 = new float[24 * 8], History2 = new float[24 * 8];
        public int HistoryPos;

        private static AtracGainInfo[] NewGain()
        {
            var g = new AtracGainInfo[Subbands];
            for (int i = 0; i < g.Length; i++) g[i] = new();
            return g;
        }
    }

    public bool Stereo, Mute;
    public int QuantUnits, NumSubbands, UsedUnits, CodedSubbands;
    private bool _fullTable;
    public readonly byte[] Swap = new byte[16], Negate = new byte[16];
    public readonly Channel[] Channels = [new() { Number = 0 }, new() { Number = 1 }];
    public WaveSet Tones = new(), TonesPrev = new();
    private readonly bool[] _bandHasTones = new bool[16];
    private readonly int[] _refWaves = new int[48];

    private static readonly Vlc[] s_wl = new Vlc[4], s_ct = new Vlc[4], s_sf = new Vlc[8], s_spec = new Vlc[112], s_gain = new Vlc[11], s_tone = new Vlc[7];

    static Atrac3PlusUnit()
    {
        int pos = 0;
        for (int i = 0; i < 4; i++)
        {
            s_wl[i] = Build(Atrac3pWlCbs[(12 * i)..], Atrac3pWlCtXlats, ref pos);
            s_ct[i] = Build(Atrac3pCtCbs[(12 * i)..], Atrac3pWlCtXlats, ref pos);
        }
        pos = 0;
        for (int i = 0; i < 8; i++) s_sf[i] = Build(Atrac3pSfCbs[(12 * i)..], Atrac3pSfXlats, ref pos);
        pos = 0;
        Span<byte> cb = stackalloc byte[12];
        for (int i = 0; i < 112; i++)
        {
            var c = Atrac3pSpectraCbs.Slice(12 * i, 12);
            if (c[0] < 0)
            {
                s_spec[i] = s_spec[-c[0]];
                continue;
            }
            for (int j = 0; j < 12; j++) cb[j] = (byte)c[j];
            s_spec[i] = Build(cb, Atrac3pSpectraXlats, ref pos);
        }
        pos = 0;
        for (int i = 0; i < 11; i++) s_gain[i] = Build(Atrac3pGainCbs[(12 * i)..], Atrac3pGainXlats, ref pos);
        pos = 0;
        for (int i = 0; i < 7; i++) s_tone[i] = Build(Atrac3pToneCbs[(12 * i)..], Atrac3pToneXlats, ref pos);
    }

    private static Vlc Build(ReadOnlySpan<byte> cb, ReadOnlySpan<byte> xlat, ref int pos)
    {
        Span<sbyte> len = stackalloc sbyte[256];
        Span<int> sym = stackalloc int[256];
        int n = 0;
        for (int b = 1; b <= 12; b++)
            for (int i = cb[b - 1]; i > 0; i--)
            {
                sym[n] = xlat[pos++];
                len[n++] = (sbyte)b;
            }
        return Vlc.FromLengths(len[n - 1], len[..n], sym[..n]);
    }

    private static SharpFFException Bad(string m) => SharpFFException.InvalidData(m);
    private static int Bits(ref BitReader gb, int n) => n == 0 ? 0 : (int)gb.Read(n);
    private static int SignExtend(int v, int bits) => v << (32 - bits) >> (32 - bits);

    // ---- Word lengths, scale factors, code tables ----

    private void NumCoded(ref BitReader gb, Channel c)
    {
        c.FillMode = (int)gb.Read(2);
        if (c.FillMode == 0)
        {
            c.Coded = QuantUnits;
            return;
        }
        c.Coded = (int)gb.Read(5);
        if (c.Coded > QuantUnits) throw Bad("Invalid number of transmitted units!");
        if (c.FillMode == 3) c.SplitPoint = (int)gb.Read(2) + (c.Number << 1) + 1;
    }

    private static void UnpackShape(int start, ReadOnlySpan<sbyte> shape, int[] dst, int n)
    {
        if (n == 0) return;
        dst[0] = dst[1] = dst[2] = start;
        for (int i = 3; i < n; i++) dst[i] = start - shape[Atrac3pQuNumToSeg[i] - 1];
    }

    private static void UnpackSf(ref BitReader gb, int[] dst, int n)
    {
        int start = (int)gb.Read(6);
        UnpackShape(start, Atrac3pSfShapes.Slice((int)gb.Read(6) * 9, 9), dst, n);
    }

    private void WordLen(ref BitReader gb, int ch)
    {
        Channel c = Channels[ch], r = Channels[0];
        int[] wl = c.WordLen, rw = r.WordLen;
        int weight = 0, i;
        c.FillMode = 0;
        switch (gb.Read(2))
        {
            case 0:
                for (i = 0; i < QuantUnits; i++) wl[i] = (int)gb.Read(3);
                break;
            case 1:
                if (ch != 0)
                {
                    NumCoded(ref gb, c);
                    if (c.Coded == 0) break;
                    var v = s_wl[gb.Read(2)];
                    for (i = 0; i < c.Coded; i++) wl[i] = (rw[i] + gb.ReadVlc(v)) & 7;
                }
                else
                {
                    weight = (int)gb.Read(2);
                    NumCoded(ref gb, c);
                    if (c.Coded == 0) break;
                    int pos = (int)gb.Read(5);
                    if (pos > c.Coded) throw Bad("WL mode 1: invalid position!");
                    int bits = (int)gb.Read(2), min = (int)gb.Read(3);
                    for (i = 0; i < pos; i++) wl[i] = (int)gb.Read(3);
                    for (i = pos; i < c.Coded; i++) wl[i] = (min + Bits(ref gb, bits)) & 7;
                }
                break;
            case 2:
                NumCoded(ref gb, c);
                if (c.Coded == 0) break;
                if (ch != 0)
                {
                    var v = s_wl[gb.Read(2)];
                    wl[0] = (rw[0] + gb.ReadVlc(v)) & 7;
                    for (i = 1; i < c.Coded; i++) wl[i] = (wl[i - 1] + rw[i] - rw[i - 1] + gb.ReadVlc(v)) & 7;
                }
                else
                {
                    bool pairs = gb.ReadBit();
                    var v = s_wl[gb.ReadBit1()];
                    int start = (int)gb.Read(3);
                    UnpackShape(start, Atrac3pWlShapes.Slice((start * 16 + (int)gb.Read(4)) * 9, 9), wl, c.Coded);
                    if (!pairs)
                        for (i = 0; i < c.Coded; i++) wl[i] = (wl[i] + gb.ReadVlc(v)) & 7;
                    else
                    {
                        for (i = 0; i < (c.Coded & -2); i += 2)
                            if (!gb.ReadBit())
                            {
                                wl[i] = (wl[i] + gb.ReadVlc(v)) & 7;
                                wl[i + 1] = (wl[i + 1] + gb.ReadVlc(v)) & 7;
                            }
                        if ((c.Coded & 1) != 0) wl[i] = (wl[i] + gb.ReadVlc(v)) & 7;
                    }
                }
                break;
            default:
                weight = (int)gb.Read(2);
                NumCoded(ref gb, c);
                if (c.Coded == 0) break;
                {
                    var v = s_wl[gb.Read(2)];
                    wl[0] = (int)gb.Read(3);
                    for (i = 1; i < c.Coded; i++) wl[i] = (wl[i - 1] + gb.ReadVlc(v)) & 7;
                }
                break;
        }
        if (c.FillMode == 2)
            for (i = c.Coded; i < QuantUnits; i++) wl[i] = ch != 0 ? gb.ReadBit1() : 1;
        else if (c.FillMode == 3)
        {
            int pos = Math.Min(ch != 0 ? c.Coded + c.SplitPoint : QuantUnits - c.SplitPoint, 32);
            for (i = c.Coded; i < pos; i++) wl[i] = 1;
        }
        if (weight == 0) return;
        var w = Atrac3pWlWeights.Slice((ch * 3 + weight - 1) * 32, 32);
        for (i = 0; i < QuantUnits; i++)
        {
            wl[i] += w[i];
            if (wl[i] is < 0 or > 7) throw Bad("WL index out of range");
        }
    }

    private void ScaleFactors(ref BitReader gb, int ch)
    {
        int[] sf = Channels[ch].ScaleIndex, rs = Channels[0].ScaleIndex;
        int weight = 0, i, used = UsedUnits;
        switch (gb.Read(2))
        {
            case 0:
                for (i = 0; i < used; i++) sf[i] = (int)gb.Read(6);
                break;
            case 1:
                if (ch != 0)
                {
                    var v = s_sf[gb.Read(2)];
                    for (i = 0; i < used; i++) sf[i] = (rs[i] + gb.ReadVlc(v)) & 63;
                    break;
                }
                weight = (int)gb.Read(2);
                if (weight == 3)
                {
                    UnpackSf(ref gb, sf, used);
                    int n = (int)gb.Read(5), bits = (int)gb.Read(2), min = (int)gb.Read(4) - 7;
                    for (i = 0; i < n; i++) sf[i] = (sf[i] + (int)gb.Read(4) - 7) & 63;
                    for (i = n; i < used; i++) sf[i] = (sf[i] + min + Bits(ref gb, bits)) & 63;
                }
                else
                {
                    int n = (int)gb.Read(5), bits = (int)gb.Read(3), min = (int)gb.Read(6);
                    if (n > used || bits == 7) throw Bad("SF mode 1: invalid parameters!");
                    for (i = 0; i < n; i++) sf[i] = (int)gb.Read(6);
                    for (i = n; i < used; i++) sf[i] = (min + Bits(ref gb, bits)) & 63;
                }
                break;
            case 2:
                if (ch != 0)
                {
                    var v = s_sf[gb.Read(2)];
                    sf[0] = (rs[0] + gb.ReadVlc(v)) & 63;
                    for (i = 1; i < used; i++) sf[i] = (sf[i - 1] + rs[i] - rs[i - 1] + gb.ReadVlc(v)) & 63;
                }
                else
                {
                    var v = s_sf[gb.Read(2) + 4];
                    UnpackSf(ref gb, sf, used);
                    for (i = 0; i < used; i++) sf[i] = (sf[i] + SignExtend(gb.ReadVlc(v), 4)) & 63;
                }
                break;
            default:
                if (ch != 0)
                {
                    rs.AsSpan(0, used).CopyTo(sf);
                    break;
                }
                weight = (int)gb.Read(2);
                int sel = (int)gb.Read(2);
                if (weight == 3)
                {
                    var v = s_sf[sel + 4];
                    UnpackSf(ref gb, sf, used);
                    int diff = ((int)gb.Read(4) + 56) & 63;
                    sf[0] = (sf[0] + diff) & 63;
                    for (i = 1; i < used; i++)
                    {
                        diff = (diff + SignExtend(gb.ReadVlc(v), 4)) & 63;
                        sf[i] = (diff + sf[i]) & 63;
                    }
                }
                else
                {
                    var v = s_sf[sel];
                    sf[0] = (int)gb.Read(6);
                    for (i = 1; i < used; i++) sf[i] = (sf[i - 1] + gb.ReadVlc(v)) & 63;
                }
                break;
        }
        if (weight is 0 or 3) return;
        var w = Atrac3pSfWeights.Slice((weight - 1) * 32, 32);
        for (i = 0; i < used; i++)
        {
            sf[i] -= w[i];
            if (sf[i] is < 0 or > 63) throw Bad("SF index out of range");
        }
    }

    private void CodeTables(ref BitReader gb, int ch)
    {
        Channel c = Channels[ch], r = Channels[0];
        int mask = _fullTable ? 7 : 3, pred = 0;
        c.TableType = gb.ReadBit1();
        int mode = (int)gb.Read(2);
        if (mode == 3 && ch == 0) return;
        Vlc v = s_ct[!_fullTable ? 0 : mode == 3 ? 3 : 1], delta = s_ct[_fullTable ? 2 : 0];
        int n = UsedUnits;
        if (gb.ReadBit() && (n = (int)gb.Read(5)) > UsedUnits) throw Bad("Invalid number of code table indexes");
        for (int i = 0; i < n; i++)
        {
            if (c.WordLen[i] == 0)
            {
                if (ch != 0 && r.WordLen[i] != 0) c.TabIndex[i] = gb.ReadBit1();
                continue;
            }
            c.TabIndex[i] = pred = mode switch
            {
                0 => (int)gb.Read(_fullTable ? 3 : 2),
                1 => gb.ReadVlc(v),
                2 => i == 0 ? gb.ReadVlc(v) : (pred + gb.ReadVlc(delta)) & mask,
                _ => (r.TabIndex[i] + gb.ReadVlc(v)) & mask,
            };
        }
    }

    // ---- Spectrum ----

    private static void QuantUnit(ref BitReader reader, int tab, Span<short> o)
    {
        var gb = reader;
        var vlc = s_spec[tab];
        int group = Atrac3pSpectraTabs[tab * 4], count = Atrac3pSpectraTabs[tab * 4 + 1], bits = Atrac3pSpectraTabs[tab * 4 + 2];
        bool signed = Atrac3pSpectraTabs[tab * 4 + 3] != 0;
        int mask = (1 << bits) - 1, sh = 32 - bits;
        for (int pos = 0; pos < o.Length;)
        {
            if (group != 1 && !gb.ReadBit())
            {
                pos += group * count;
                continue;
            }
            for (int j = 0; j < group; j++)
            {
                uint val = (uint)gb.ReadVlc(vlc);
                for (int i = 0; i < count; i++, val >>= bits)
                {
                    int cf = (int)val & mask;
                    if (signed) cf = cf << sh >> sh;
                    else if (cf != 0 && gb.ReadBit()) cf = -cf;
                    if ((uint)pos < (uint)o.Length) o[pos] = (short)cf;
                    pos++;
                }
            }
        }
        reader = gb;
    }

    private void SpectrumData(ref BitReader gb, int channels)
    {
        for (int ch = 0; ch < channels; ch++)
        {
            Channel c = Channels[ch], r = Channels[0];
            Array.Clear(c.Spectrum);
            Array.Fill(c.PowerLevels, (byte)PowerCompOff);
            for (int qu = 0; qu < UsedUnits; qu++)
            {
                int start = Atrac3pQuToSpecPos[qu], n = Atrac3pQuToSpecPos[qu + 1] - start, wl = c.WordLen[qu], tab = c.TabIndex[qu];
                if (wl != 0)
                {
                    if (!_fullTable) tab = Atrac3pCtRestrictedToFull[(c.TableType * 7 + wl - 1) * 4 + (tab & 3)];
                    QuantUnit(ref gb, (c.TableType * 8 + (tab & 7)) * 7 + wl - 1, c.Spectrum.AsSpan(start, n));
                }
                else if (ch != 0 && r.WordLen[qu] != 0 && tab == 0)
                {
                    r.Spectrum.AsSpan(start, n).CopyTo(c.Spectrum.AsSpan(start));
                    c.WordLen[qu] = r.WordLen[qu];
                }
            }
            if (UsedUnits <= 2) continue;
            int groups = Atrac3pSubbandToNumPowgrps[CodedSubbands - 1];
            for (int i = 0; i < groups; i++) c.PowerLevels[i] = (byte)gb.Read(4);
        }
    }

    private static void Flags(ref BitReader gb, byte[] o, int n)
    {
        Array.Clear(o, 0, n);
        if (!gb.ReadBit()) return;
        if (gb.ReadBit())
            for (int i = 0; i < n; i++) o[i] = (byte)gb.ReadBit1();
        else o.AsSpan(0, n).Fill(1);
    }

    // ---- Gain control ----

    private void GainPoints(ref BitReader gb, int ch, int bands)
    {
        AtracGainInfo[] g = Channels[ch].Gain, r = Channels[0].Gain;
        switch (gb.Read(2))
        {
            case 0:
                for (int i = 0; i < bands; i++) g[i].NumPoints = (int)gb.Read(3);
                break;
            case 1:
                for (int i = 0; i < bands; i++) g[i].NumPoints = gb.ReadVlc(s_gain[0]);
                break;
            case 2:
                if (ch != 0)
                    for (int i = 0; i < bands; i++) g[i].NumPoints = (r[i].NumPoints + gb.ReadVlc(s_gain[1])) & 7;
                else
                {
                    g[0].NumPoints = gb.ReadVlc(s_gain[0]);
                    for (int i = 1; i < bands; i++) g[i].NumPoints = (g[i - 1].NumPoints + gb.ReadVlc(s_gain[1])) & 7;
                }
                break;
            default:
                if (ch != 0)
                    for (int i = 0; i < bands; i++) g[i].NumPoints = r[i].NumPoints;
                else
                {
                    int bits = (int)gb.Read(2), min = (int)gb.Read(3);
                    for (int i = 0; i < bands; i++)
                    {
                        int n = min + Bits(ref gb, bits);
                        if (n > 7) throw Bad("Invalid number of gain points");
                        g[i].NumPoints = n;
                    }
                }
                break;
        }
    }

    private static void LevelClone(AtracGainInfo d, AtracGainInfo r)
    {
        for (int i = 0; i < d.NumPoints; i++) d.LevCode[i] = i >= r.NumPoints ? 7 : r.LevCode[i];
    }

    private static void LevelDelta(ref BitReader gb, AtracGainInfo d)
    {
        if (d.NumPoints > 0) d.LevCode[0] = gb.ReadVlc(s_gain[2]);
        for (int i = 1; i < d.NumPoints; i++) d.LevCode[i] = (d.LevCode[i - 1] + gb.ReadVlc(s_gain[3])) & 15;
    }

    private static void LevelRef(ref BitReader gb, AtracGainInfo d, AtracGainInfo r, Vlc v)
    {
        for (int i = 0; i < d.NumPoints; i++) d.LevCode[i] = ((i >= r.NumPoints ? 7 : r.LevCode[i]) + gb.ReadVlc(v)) & 15;
    }

    private void GainLevels(ref BitReader gb, int ch, int bands)
    {
        AtracGainInfo[] g = Channels[ch].Gain, r = Channels[0].Gain;
        switch (gb.Read(2))
        {
            case 0:
                for (int sb = 0; sb < bands; sb++)
                    for (int i = 0; i < g[sb].NumPoints; i++) g[sb].LevCode[i] = (int)gb.Read(4);
                break;
            case 1:
                for (int sb = 0; sb < bands; sb++)
                    if (ch != 0) LevelRef(ref gb, g[sb], r[sb], s_gain[5]);
                    else LevelDelta(ref gb, g[sb]);
                break;
            case 2:
                if (ch != 0)
                {
                    for (int sb = 0; sb < bands; sb++)
                        if (g[sb].NumPoints > 0)
                        {
                            if (gb.ReadBit()) LevelDelta(ref gb, g[sb]);
                            else LevelClone(g[sb], r[sb]);
                        }
                }
                else
                {
                    LevelDelta(ref gb, g[0]);
                    for (int sb = 1; sb < bands; sb++) LevelRef(ref gb, g[sb], g[sb - 1], s_gain[4]);
                }
                break;
            default:
                if (ch != 0)
                    for (int sb = 0; sb < bands; sb++) LevelClone(g[sb], r[sb]);
                else
                {
                    int bits = (int)gb.Read(2), min = (int)gb.Read(4);
                    for (int sb = 0; sb < bands; sb++)
                        for (int i = 0; i < g[sb].NumPoints; i++)
                        {
                            int v = min + Bits(ref gb, bits);
                            if (v > 15) throw Bad("Invalid gain level");
                            g[sb].LevCode[i] = v;
                        }
                }
                break;
        }
    }

    private static void LocDirect(ref BitReader gb, AtracGainInfo d, int pos)
    {
        int prev = pos == 0 ? 0 : d.LocCode[pos - 1];
        if (pos == 0 || prev < 15) d.LocCode[pos] = (int)gb.Read(5);
        else if (prev >= 30) d.LocCode[pos] = 31;
        else d.LocCode[pos] = prev + (int)gb.Read(MathUtil.Log2((uint)(30 - prev)) + 1) + 1;
    }

    private static void LocDelta(ref BitReader gb, AtracGainInfo d)
    {
        if (d.NumPoints <= 0) return;
        d.LocCode[0] = (int)gb.Read(5);
        for (int i = 1; i < d.NumPoints; i++) d.LocCode[i] = d.LocCode[i - 1] + gb.ReadVlc(s_gain[d.LevCode[i] <= d.LevCode[i - 1] ? 7 : 9]);
    }

    private void GainLocations(ref BitReader gb, int ch, int bands)
    {
        AtracGainInfo[] g = Channels[ch].Gain, refs = Channels[0].Gain;
        switch (gb.Read(2))
        {
            case 0:
                for (int sb = 0; sb < bands; sb++)
                    for (int i = 0; i < g[sb].NumPoints; i++) LocDirect(ref gb, g[sb], i);
                break;
            case 1:
                for (int sb = 0; sb < bands; sb++)
                {
                    AtracGainInfo d = g[sb], r = refs[sb];
                    if (ch == 0)
                    {
                        LocDelta(ref gb, d);
                        continue;
                    }
                    if (d.NumPoints <= 0) continue;
                    d.LocCode[0] = ((r.NumPoints > 0 ? r.LocCode[0] : 0) + gb.ReadVlc(s_gain[10])) & 31;
                    for (int i = 1; i < d.NumPoints; i++)
                    {
                        bool more = i >= r.NumPoints;
                        if (d.LevCode[i] > d.LevCode[i - 1])
                        {
                            if (more) d.LocCode[i] = d.LocCode[i - 1] + gb.ReadVlc(s_gain[9]);
                            else if (gb.ReadBit()) LocDirect(ref gb, d, i);
                            else d.LocCode[i] = r.LocCode[i];
                        }
                        else if (more) d.LocCode[i] = d.LocCode[i - 1] + gb.ReadVlc(s_gain[7]);
                        else d.LocCode[i] = (r.LocCode[i] + gb.ReadVlc(s_gain[10])) & 31;
                    }
                }
                break;
            case 2:
                if (ch == 0)
                    for (int i = 0; i < g[0].NumPoints; i++) LocDirect(ref gb, g[0], i);
                for (int sb = ch != 0 ? 0 : 1; sb < bands; sb++)
                {
                    var d = g[sb];
                    if (d.NumPoints <= 0) continue;
                    if (ch != 0)
                    {
                        var r = refs[sb];
                        if (d.NumPoints > r.NumPoints || gb.ReadBit()) LocDelta(ref gb, d);
                        else r.LocCode.AsSpan(0, d.NumPoints).CopyTo(d.LocCode);
                        continue;
                    }
                    var p = g[sb - 1];
                    d.LocCode[0] = ((p.NumPoints > 0 ? p.LocCode[0] : 0) + gb.ReadVlc(s_gain[6])) & 31;
                    for (int i = 1; i < d.NumPoints; i++)
                    {
                        bool more = i >= p.NumPoints;
                        int delta = gb.ReadVlc(s_gain[(d.LevCode[i] > d.LevCode[i - 1] ? 2 : 0) + (more ? 1 : 0) + 6]);
                        d.LocCode[i] = more ? d.LocCode[i - 1] + delta : (p.LocCode[i] + delta) & 31;
                    }
                }
                break;
            default:
                if (ch != 0)
                {
                    for (int sb = 0; sb < bands; sb++)
                        for (int i = 0; i < g[sb].NumPoints; i++)
                            if (i >= refs[sb].NumPoints) LocDirect(ref gb, g[sb], i);
                            else g[sb].LocCode[i] = refs[sb].LocCode[i];
                }
                else
                {
                    int bits = (int)gb.Read(2) + 1, min = (int)gb.Read(5);
                    for (int sb = 0; sb < bands; sb++)
                        for (int i = 0; i < g[sb].NumPoints; i++) g[sb].LocCode[i] = min + i + (int)gb.Read(bits);
                }
                break;
        }
        for (int sb = 0; sb < bands; sb++)
            for (int i = 0; i < g[sb].NumPoints; i++)
                if (g[sb].LocCode[i] is < 0 or > 31 || i != 0 && g[sb].LocCode[i] <= g[sb].LocCode[i - 1]) throw Bad("Invalid gain location");
    }

    private void GainData(ref BitReader gb, int channels)
    {
        for (int ch = 0; ch < channels; ch++)
        {
            var g = Channels[ch].Gain;
            foreach (var i in g) i.Clear();
            if (!gb.ReadBit()) continue;
            int bands = (int)gb.Read(4) + 1, all = gb.ReadBit() ? (int)gb.Read(4) + 1 : bands;
            GainPoints(ref gb, ch, bands);
            GainLevels(ref gb, ch, bands);
            GainLocations(ref gb, ch, bands);
            for (int sb = bands; sb < all; sb++) g[sb].CopyFrom(g[sb - 1]);
        }
    }

    // ---- Tones ----

    private void ToneFrequencies(ref BitReader gb, int ch)
    {
        Waves[] dst = Channels[ch].Tones, rf = Channels[0].Tones;
        bool delta = ch != 0 && gb.ReadBit();
        for (int sb = 0; sb < Tones.Bands; sb++)
        {
            int n = dst[sb].Count;
            if (!_bandHasTones[sb] || n == 0) continue;
            var o = Tones.Waves.AsSpan(dst[sb].Index, n);
            if (delta)
            {
                int rn = rf[sb].Count, ri = rf[sb].Index;
                for (int i = 0; i < n; i++)
                {
                    int d = SignExtend(gb.ReadVlc(s_tone[6]), 8);
                    int pred = rn == 0 ? 0 : Tones.Waves[ri + Math.Min(i, rn - 1)].Freq;
                    o[i].Freq = (pred + d) & 0x3FF;
                }
            }
            else if (n > 1 && gb.ReadBit())
            {
                o[n - 1].Freq = (int)gb.Read(10);
                for (int i = n - 2; i >= 0; i--) o[i].Freq = (int)gb.Read(MathUtil.Log2((uint)o[i + 1].Freq | 1) + 1);
            }
            else
                for (int i = 0; i < n; i++)
                {
                    if (i == 0 || o[i - 1].Freq < 512) o[i].Freq = (int)gb.Read(10);
                    else
                    {
                        int bits = MathUtil.Log2((uint)(1023 - o[i - 1].Freq) | 1) + 1;
                        o[i].Freq = (int)gb.Read(bits) + 1024 - (1 << bits);
                    }
                }
        }
    }

    private void ToneAmplitudes(ref BitReader gb, int ch)
    {
        Waves[] dst = Channels[ch].Tones, rf = Channels[0].Tones;
        var w = Tones.Waves;
        if (ch != 0)
        {
            Array.Clear(_refWaves);
            for (int sb = 0; sb < Tones.Bands; sb++)
            {
                if (!_bandHasTones[sb]) continue;
                int si = dst[sb].Index, ri = rf[sb].Index;
                for (int j = 0; j < dst[sb].Count; j++)
                {
                    int best = 1024, fi = 0;
                    for (int i = 0; i < rf[sb].Count; i++)
                    {
                        int diff = Math.Abs(w[si + j].Freq - w[ri + i].Freq);
                        if (diff < best) (best, fi) = (diff, i);
                    }
                    _refWaves[si + j] = best < 8 ? fi + ri : j < rf[sb].Count ? j + ri : -1;
                }
            }
        }
        int mode = (int)gb.Read(ch + 1);
        for (int sb = 0; sb < Tones.Bands; sb++)
        {
            if (!_bandHasTones[sb]) continue;
            int start = dst[sb].Index;
            for (int k = start; k < start + dst[sb].Count; k++)
            {
                int from = _refWaves[k];
                w[k].Amp = mode switch
                {
                    0 => (int)gb.Read(6),
                    1 => gb.ReadVlc(s_tone[3]) + 20,
                    2 => ((from >= 0 ? w[from].Amp : 34) + SignExtend(gb.ReadVlc(s_tone[5]), 5)) & 63,
                    _ => from >= 0 ? w[from].Amp : 32,
                };
            }
        }
    }

    private void ToneData(ref BitReader gb, int channels)
    {
        for (int ch = 0; ch < channels; ch++) Array.Clear(Channels[ch].Tones);
        var t = Tones;
        t.Present = gb.ReadBit();
        if (!t.Present) return;
        Array.Clear(t.Waves);
        if (!gb.ReadBit()) throw SharpFFException.NotSupported("GHA amplitude mode 0");
        t.Bands = gb.ReadVlc(s_tone[0]) + 1;
        if (channels == 2)
        {
            Flags(ref gb, t.Sharing, t.Bands);
            Flags(ref gb, t.Master, t.Bands);
            Flags(ref gb, t.Invert, t.Bands);
        }
        t.Index = 0;
        var rf = Channels[0].Tones;
        for (int ch = 0; ch < channels; ch++)
        {
            var dst = Channels[ch].Tones;
            for (int i = 0; i < t.Bands; i++) _bandHasTones[i] = ch == 0 || t.Sharing[i] == 0;
            bool copy = ch != 0 && gb.ReadBit();
            for (int sb = 0; sb < t.Bands; sb++)
            {
                if (!_bandHasTones[sb]) continue;
                ref var e = ref dst[sb].Pending;
                if (copy)
                {
                    e = rf[sb].Pending;
                    continue;
                }
                e.HasStart = gb.ReadBit();
                e.Start = e.HasStart ? (int)gb.Read(5) : -1;
                e.HasStop = gb.ReadBit();
                e.Stop = e.HasStop ? (int)gb.Read(5) : 32;
            }
            int mode = (int)gb.Read(ch + 1);
            for (int sb = 0; sb < t.Bands; sb++)
                if (_bandHasTones[sb])
                    dst[sb].Count = mode switch
                    {
                        0 => (int)gb.Read(4),
                        1 => gb.ReadVlc(s_tone[1]),
                        2 => (rf[sb].Count + SignExtend(gb.ReadVlc(s_tone[2]), 3)) & 15,
                        _ => rf[sb].Count,
                    };
            for (int sb = 0; sb < t.Bands; sb++)
            {
                if (!_bandHasTones[sb]) continue;
                if (t.Index + dst[sb].Count > 48) throw Bad("Too many tones");
                dst[sb].Index = t.Index;
                t.Index += dst[sb].Count;
            }
            ToneFrequencies(ref gb, ch);
            ToneAmplitudes(ref gb, ch);
            for (int sb = 0; sb < t.Bands; sb++)
                if (_bandHasTones[sb])
                    for (int i = 0; i < dst[sb].Count; i++) t.Waves[dst[sb].Index + i].Phase = (int)gb.Read(5);
        }
        if (channels != 2) return;
        var second = Channels[1].Tones;
        for (int i = 0; i < t.Bands; i++)
        {
            if (t.Sharing[i] != 0) second[i] = rf[i];
            if (t.Master[i] != 0) (rf[i], second[i]) = (second[i], rf[i]);
        }
    }

    /// <summary>ff_atrac3p_decode_channel_unit.</summary>
    public void Parse(ref BitReader gb, int channels)
    {
        QuantUnits = (int)gb.Read(5) + 1;
        if (QuantUnits is > 28 and < 32) throw Bad($"Invalid number of quantization units: {QuantUnits}!");
        Mute = gb.ReadBit();
        for (int ch = 0; ch < channels; ch++)
        {
            Array.Clear(Channels[ch].WordLen);
            WordLen(ref gb, ch);
        }
        int n = QuantUnits;
        while (n > 0 && Channels[0].WordLen[n - 1] == 0 && (channels != 2 || Channels[1].WordLen[n - 1] == 0)) n--;
        UsedUnits = n;
        NumSubbands = Atrac3pQuToSubband[QuantUnits - 1] + 1;
        CodedSubbands = n != 0 ? Atrac3pQuToSubband[n - 1] + 1 : 0;
        if (n != 0)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                Array.Clear(Channels[ch].ScaleIndex);
                ScaleFactors(ref gb, ch);
            }
            _fullTable = gb.ReadBit();
            for (int ch = 0; ch < channels; ch++)
            {
                Array.Clear(Channels[ch].TabIndex);
                CodeTables(ref gb, ch);
            }
        }
        SpectrumData(ref gb, channels);
        if (channels == 2)
        {
            Flags(ref gb, Swap, CodedSubbands);
            Flags(ref gb, Negate, CodedSubbands);
        }
        for (int ch = 0; ch < channels; ch++) Flags(ref gb, Channels[ch].Shape, NumSubbands);
        GainData(ref gb, channels);
        ToneData(ref gb, channels);
        if (gb.ReadBit()) gb.Skip(8); // global noise info
    }
}
