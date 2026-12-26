// Port of libavcodec/dca_lbr.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

/// <summary>DCALbrDecoder: the low bit rate extension (DTS Express).</summary>
internal sealed class DcaLbr
{
    private const int MaxChannels = 6, MaxTotal = 32, Subbands = 32, Tones = 512, Samples = 128, History = 8, Stride = Samples + 2 * History, AmpMax = 56,
        FlagLfe = 2, FlagLimitMask = 0x1c, FlagDmixStereo = 0x20, FlagDmixMulti = 0x40;

    private struct Tone
    {
        public byte Freq, Delta, Rotation;
        public ChannelBytes Amp, Phase;
    }

    [InlineArray(MaxChannels)]
    private struct ChannelBytes { private byte _e; }

    private struct Chunk { public int Id, Length, Offset; }

    private static ReadOnlySpan<sbyte> Reorder =>
    [
        0, -1, -1, -1, -1, 0, 1, -1, -1, -1, 0, 1, 2, -1, -1, 0, 1, -1, -1, -1, 1, 2, 0, -1, -1, 0, 1, 2, 3, -1, 0, 1, 3, 4, 2,
        0, -1, -1, -1, -1, 0, 1, -1, -1, -1, 0, 1, 2, -1, -1, 1, 2, -1, -1, -1, 2, 3, 0, -1, -1, 0, 1, 3, 4, -1, 0, 1, 4, 5, 2,
    ];
    private static ReadOnlySpan<byte> LfeIndex => [1, 2, 3, 0, 1, 2, 3];
    private static ReadOnlySpan<ushort> Layouts => [4, 3, 7, 0x600, 0x604, 0x603, 0x607];
    private static ReadOnlySpan<float> LpcTab =>
    [
        -0.995734176295034521871191178905f, -0.961825643172819070408796290732f, -0.895163291355062322067016499754f, -0.798017227280239503332805112796f,
        -0.673695643646557211712691912426f, -0.526432162877355800244607799141f, -0.361241666187152948744714596184f, -0.183749517816570331574408839621f,
        0.0f, 0.207911690817759337101742284405f, 0.406736643075800207753985990341f, 0.587785252292473129168705954639f,
        0.743144825477394235014697048974f, 0.866025403784438646763723170753f, 0.951056516295153572116439333379f, 0.994521895368273336922691944981f,
    ];
    private static readonly float[] s_cos = [.. Enumerable.Range(0, 256).Select(static i => (float)Math.Cos(Math.PI * i / 128))];

    private readonly DcaDecoder _dca;
    private int _sampleRate, _chMask, _flags, _bitRateOrig, _bitRateScaled, _channels, _channelsTotal, _freqRange, _bandLimit, _limitedRate, _limitedRange,
        _nsubbands, _g3AvgOnlyStart, _minMono, _maxMono, _frame, _rand = 1, _ntones, _partStereoPres;
    private readonly byte[] _quantLevels = new byte[3 * Subbands], _sbIndices = new byte[Subbands], _sbms = new byte[3 * Subbands], _lrms = new byte[3 * Subbands];
    private readonly uint[] _present = new uint[MaxChannels], _grid3Pres = new uint[MaxChannels];
    private readonly byte[] _grid1 = new byte[MaxChannels * 12 * 8], _grid2 = new byte[MaxChannels * 3 * 64], _highRes = new byte[MaxChannels * Subbands * 8],
        _partStereo = new byte[MaxChannels * Subbands / 4 * 5], _tonalScf = new byte[6];
    private readonly sbyte[] _grid3Avg = new sbyte[MaxChannels * (Subbands - 4)], _grid3 = new sbyte[MaxChannels * (Subbands - 4) * 8];
    private readonly float[] _lpc = new float[2 * MaxChannels * 3 * 2 * 8], _sbScf = new float[Subbands], _time = new float[MaxChannels * Subbands * Stride],
        _history = new float[MaxChannels * Subbands * 4], _window = new float[Subbands * 4], _lfe = new float[64], _lfeHistory = new float[10], _temp = new float[Subbands * 8];
    private float _lfeScale;
    private readonly ushort[] _tonalBounds = new ushort[5 * 32 * 2];
    private readonly Tone[] _tones = new Tone[Tones];
    private Mdct? _imdct;
    private readonly Chunk[] _chunks = new Chunk[2 + 5 + 4 * 3];

    public DcaLbr(DcaDecoder dca) => _dca = dca;

    private Span<float> Time(int ch, int sb) => _time.AsSpan((ch * Subbands + sb) * Stride + History, Samples + History);
    private Span<float> Lpc(int f, int ch, int sb, int i) => _lpc.AsSpan((((f * MaxChannels + ch) * 3 + sb) * 2 + i) * 8, 8);

    private bool ParseLfe(ReadOnlySpan<byte> data, in Chunk c)
    {
        if ((_flags & FlagLfe) == 0 || c.Length == 0) return true;
        var gb = new BitReaderLE(data[c.Offset..], c.Length);
        bool hi = c.Length >= 52;
        if (!hi && c.Length < 35) return false;
        int bits = hi ? 24 : 16, max = (1 << (bits - 1)) - 1, ps = (int)gb.Read(bits), si = ps >> (bits - 1);
        var steps = hi ? DcaTables.DcaLfeStepSize24 : DcaTables.DcaLfeStepSize16;
        float value = (((ps & max) ^ -si) + si) * (1.0f / max);
        int at = (int)gb.Read(8);
        if (at >= steps.Length) return false;
        float step = steps[at];
        for (int i = 0; i < 64; i++)
        {
            float delta;
            int code = (int)gb.Read(hi ? 6 : 4), low;
            if (hi)
            {
                low = code & 31;
                delta = step * 0.03125f;
                if ((code & 16) != 0) delta += step;
                if ((code & 8) != 0) delta += step * 0.5f;
                if ((code & 4) != 0) delta += step * 0.25f;
                if ((code & 2) != 0) delta += step * 0.125f;
                if ((code & 1) != 0) delta += step * 0.0625f;
            }
            else
            {
                low = code & 7;
                delta = step * 0.125f;
                if ((code & 4) != 0) delta += step;
                if ((code & 2) != 0) delta += step * 0.5f;
                if ((code & 1) != 0) delta += step * 0.25f;
            }
            if (code != low)
            {
                value -= delta;
                if (value < -3.0f) value = -3.0f;
            }
            else
            {
                value += delta;
                if (value > 3.0f) value = 3.0f;
            }
            at = Math.Clamp(at + (hi ? DcaTables.DcaLfeDeltaIndex24[low] : DcaTables.DcaLfeDeltaIndex16[low]), 0, steps.Length - 1);
            step = steps[at];
            _lfe[i] = value * _lfeScale;
        }
        return true;
    }

    private static int ReadVlc(ref BitReaderLE gb, Vlc vlc)
    {
        int v = gb.ReadVlc(vlc);
        return v >= 0 ? v : (int)gb.Read((int)gb.Read(3) + 1);
    }

    private bool ParseTonal(ref BitReaderLE gb, int group)
    {
        Span<uint> amp = stackalloc uint[MaxTotal], phs = stackalloc uint[MaxTotal];
        int chBits = _channelsTotal > 1 ? 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)_channelsTotal - 1) : 0;
        int diff;
        for (int sf = 0; sf < 1 << group; sf += diff != 0 ? 8 : 1)
        {
            int sfIdx = ((_frame << group) + sf) & 31;
            _tonalBounds[(group * 32 + sfIdx) * 2] = (ushort)_ntones;
            for (int freq = 1; ; freq++)
            {
                if (gb.BitsLeft < 1) return false;
                diff = ReadVlc(ref gb, DcaVlc.TnlGrp[group]);
                if (diff >= DcaTables.DcaFstAmp.Length) return false;
                diff = (int)gb.Read(diff >> 2) + DcaTables.DcaFstAmp[diff];
                if (diff <= 1) break;
                freq += diff - 2;
                if (freq >> (5 - group) > _nsubbands * 4 - 6) return false;
                int main = (int)gb.Read(chBits);
                uint mainAmp = (uint)(ReadVlc(ref gb, DcaVlc.TnlScf) + _tonalScf[DcaTables.DcaFreqToSb[freq >> (7 - group)]] + _limitedRange - 2);
                amp[main] = mainAmp < AmpMax ? mainAmp : 0;
                phs[main] = gb.Read(3);
                for (int ch = 0; ch < _channelsTotal; ch++)
                {
                    if (ch == main) continue;
                    if (gb.ReadBit())
                    {
                        amp[ch] = amp[main] - (uint)ReadVlc(ref gb, DcaVlc.Damp);
                        phs[ch] = phs[main] - (uint)ReadVlc(ref gb, DcaVlc.Dph);
                    }
                    else (amp[ch], phs[ch]) = (0, 0);
                }
                if (amp[main] == 0) continue;
                ref var t = ref _tones[_ntones];
                _ntones = (_ntones + 1) & (Tones - 1);
                t.Freq = (byte)(freq >> (5 - group));
                t.Delta = (byte)((freq & ((1 << (5 - group)) - 1)) << group);
                t.Rotation = (byte)(256 - (t.Freq & 1) * 128 - t.Delta * 4);
                int shift = DcaTables.DcaPh0Shift[(t.Freq & 3) * 2 + (freq & 1)] - ((t.Rotation << (5 - group)) - t.Rotation);
                for (int ch = 0; ch < _channels; ch++)
                {
                    t.Amp[ch] = amp[ch] < AmpMax ? (byte)amp[ch] : (byte)0;
                    t.Phase[ch] = (byte)(128 - phs[ch] * 32 + (uint)shift);
                }
            }
            _tonalBounds[(group * 32 + sfIdx) * 2 + 1] = (ushort)_ntones;
        }
        return true;
    }

    private bool ParseTonalChunk(ReadOnlySpan<byte> data, in Chunk c)
    {
        if (c.Length == 0) return true;
        var gb = new BitReaderLE(data[c.Offset..], c.Length);
        if (c.Id is 0x0e or 0x16)
        {
            if (gb.BitsLeft < 36) return false;
            for (int sb = 0; sb < 6; sb++) _tonalScf[sb] = (byte)gb.Read(6);
        }
        if (c.Id is 0x10 or 0x16)
            for (int group = 0; group < 5; group++) if (!ParseTonal(ref gb, group)) return false;
        return true;
    }

    /// <summary>ensure_bits: true when fewer than n bits are left (which are skipped). Reading past the end never happens before this check.</summary>
    private static bool Short(ref BitReaderLE gb, int n)
    {
        int left = gb.BitsLeft;
        if (left >= n) return false;
        if (left > 0) gb.Skip(left);
        return true;
    }

    private static bool ParseScaleFactors(ref BitReaderLE gb, Span<byte> scf)
    {
        if (Short(ref gb, 20)) return true;
        int prev = ReadVlc(ref gb, DcaVlc.FstRsdAmp), next = 0, sf = 0, dist;
        for (; sf < 7; sf += dist)
        {
            scf[sf] = (byte)prev;
            if (Short(ref gb, 20)) return true;
            dist = ReadVlc(ref gb, DcaVlc.RsdApprx) + 1;
            if (dist > 7 - sf) return false;
            if (Short(ref gb, 20)) return true;
            next = ReadVlc(ref gb, DcaVlc.RsdAmp);
            next = (next & 1) != 0 ? prev + ((next + 1) >> 1) : prev - (next >> 1);
            switch (dist)
            {
                case 2:
                    scf[sf + 1] = (byte)(next > prev ? prev + ((next - prev) >> 1) : prev - ((prev - next) >> 1));
                    break;
                case 4:
                    int s = next > prev ? 1 : -1, d = Math.Abs(next - prev);
                    scf[sf + 1] = (byte)(prev + s * (d >> 2));
                    scf[sf + 2] = (byte)(prev + s * (d >> 1));
                    scf[sf + 3] = (byte)(prev + s * ((d * 3) >> 2));
                    break;
                default:
                    for (int i = 1; i < dist; i++) scf[sf + i] = (byte)(prev + (next - prev) * i / dist);
                    break;
            }
            prev = next;
        }
        scf[sf] = (byte)next;
        return true;
    }

    private Span<byte> Grid1(int ch, int sb) => _grid1.AsSpan((ch * 12 + sb) * 8, 8);
    private Span<byte> Grid2(int ch, int sb) => _grid2.AsSpan((ch * 3 + sb) * 64, 64);

    private static byte ReadStereoCode(ref BitReaderLE gb, int min)
    {
        int v = ReadVlc(ref gb, DcaVlc.StGrid) + min;
        v = (v & 1) != 0 ? 16 + (v >> 1) : 16 - (v >> 1);
        return (byte)((uint)v >= (uint)DcaTables.DcaStCoeff.Length ? 16 : v);
    }

    private bool ParseGrid1(ReadOnlySpan<byte> data, in Chunk c, int ch1, int ch2)
    {
        if (c.Length == 0) return true;
        var gb = new BitReaderLE(data[c.Offset..], c.Length);
        int n = DcaTables.DcaScfToGrid1[_nsubbands - 1] + 1;
        for (int sb = 2; sb < n; sb++)
        {
            if (!ParseScaleFactors(ref gb, Grid1(ch1, sb))) return false;
            if (ch1 != ch2 && DcaTables.DcaGrid1ToScf[sb] < _minMono && !ParseScaleFactors(ref gb, Grid1(ch2, sb))) return false;
        }
        if (gb.BitsLeft < 1) return true;
        for (int sb = 0; sb < _nsubbands - 4; sb++)
        {
            ref sbyte a = ref _grid3Avg[ch1 * 28 + sb];
            a = (sbyte)(ReadVlc(ref gb, DcaVlc.AvgG3) - 16);
            if (ch1 != ch2) _grid3Avg[ch2 * 28 + sb] = sb + 4 < _minMono ? (sbyte)(ReadVlc(ref gb, DcaVlc.AvgG3) - 16) : a;
        }
        if (gb.BitsLeft < 0) return false;
        if (ch1 == ch2 || Short(ref gb, 8)) return true;
        int min1 = (int)gb.Read(4), min2 = (int)gb.Read(4);
        n = (_nsubbands - _minMono + 3) / 4;
        for (int sb = 0; sb < n; sb++)
            for (int ch = ch1; ch <= ch2; ch++)
                for (int sf = 1; sf <= 4; sf++) _partStereo[(ch * 8 + sb) * 5 + sf] = ReadStereoCode(ref gb, ch == ch1 ? min1 : min2);
        if (gb.BitsLeft >= 0) _partStereoPres |= 1 << ch1;
        return true;
    }

    private bool ParseGrid1Second(ref BitReaderLE gb, int ch2)
    {
        int n = DcaTables.DcaScfToGrid1[_nsubbands - 1] + 1;
        for (int sb = 2; sb < n; sb++)
            if (DcaTables.DcaGrid1ToScf[sb] >= _minMono && !ParseScaleFactors(ref gb, Grid1(ch2, sb))) return false;
        for (int sb = 0; sb < _nsubbands - 4; sb++)
            if (sb + 4 >= _minMono)
            {
                if (Short(ref gb, 20)) return true;
                _grid3Avg[ch2 * 28 + sb] = (sbyte)(ReadVlc(ref gb, DcaVlc.AvgG3) - 16);
            }
        return true;
    }

    private void ParseGrid3(ref BitReaderLE gb, int ch1, int ch2, int sb, bool flag)
    {
        for (int ch = ch1; ch <= ch2; ch++)
        {
            if ((ch != ch1 && sb + 4 >= _minMono) != flag || (_grid3Pres[ch] & 1u << sb) != 0) continue;
            for (int i = 0; i < 8; i++)
            {
                if (Short(ref gb, 20)) return;
                _grid3[(ch * 28 + sb) * 8 + i] = (sbyte)(ReadVlc(ref gb, DcaVlc.Grid3) - 16);
            }
            _grid3Pres[ch] |= 1u << sb;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Random(float scale)
    {
        _rand = 1103515245 * _rand + 12345;
        return _rand * scale;
    }

    private void ParseChannel(ref BitReaderLE gb, int ch, int sb, int level, bool flag)
    {
        if (Short(ref gb, 20)) return;
        var s = Time(ch, sb);
        bool method = gb.ReadBit();
        int i = 0, blocks;
        switch (level)
        {
            case 1:
                blocks = Math.Min(gb.BitsLeft / 8, Samples / 8);
                for (; i < blocks * 8; i += 8)
                {
                    int code = (int)gb.Read(8);
                    for (int j = 0; j < 8; j++) s[i + j] = DcaTables.DcaRsdLevel2a[(code >> j) & 1];
                }
                break;
            case 2:
                if (method)
                    for (; i < Samples && gb.BitsLeft >= 2; i++) s[i] = gb.ReadBit() ? DcaTables.DcaRsdLevel2b[(int)gb.Read(1)] : 0;
                else
                {
                    blocks = Math.Min(gb.BitsLeft / 8, (Samples + 4) / 5);
                    for (; i < blocks * 5; i += 5)
                    {
                        int code = DcaTables.DcaRsdPack5In8[(int)gb.Read(8)];
                        for (int j = 0; j < 5; j++) s[i + j] = DcaTables.DcaRsdLevel3[(code >> j * 2) & 3];
                    }
                }
                break;
            case 3:
                blocks = Math.Min(gb.BitsLeft / 7, (Samples + 2) / 3);
                for (; i < blocks * 3; i += 3)
                {
                    int code = (int)gb.Read(7);
                    for (int j = 0; j < 3; j++) s[i + j] = DcaTables.DcaRsdLevel5[DcaTables.DcaRsdPack3In7[code * 3 + j]];
                }
                break;
            case 4:
                for (; i < Samples && gb.BitsLeft >= 6; i++) s[i] = DcaTables.DcaRsdLevel8[gb.ReadVlc(DcaVlc.Rsd)];
                break;
            default:
                blocks = Math.Min(gb.BitsLeft / 4, Samples);
                for (; i < blocks; i++) s[i] = DcaTables.DcaRsdLevel16[(int)gb.Read(4)];
                break;
        }
        if (flag && gb.BitsLeft < 20) return;
        for (; i < Samples; i++) s[i] = Random(_sbScf[sb]);
        _present[ch] |= 1u << sb;
    }

    private bool ParseTs(ref BitReaderLE gb, int ch1, int ch2, int start, int end, bool flag)
    {
        for (int sb = start; sb < end; sb++)
        {
            int re;
            if (sb < 6) re = sb;
            else if (flag && sb < _maxMono) re = _sbIndices[sb];
            else
            {
                if (Short(ref gb, 28)) break;
                re = Math.Max((int)gb.Read(_limitedRange + 3), 6);
                _sbIndices[sb] = (byte)re;
            }
            if (re >= _nsubbands) return false;
            if (sb == 12)
                for (int g = 0; g < _g3AvgOnlyStart - 4; g++) ParseGrid3(ref gb, ch1, ch2, g, flag);
            else if (sb < 12 && re >= 4) ParseGrid3(ref gb, ch1, ch2, re - 4, flag);
            if (ch1 != ch2)
            {
                if (Short(ref gb, 20)) break;
                if (!flag || re >= _maxMono) _sbms[ch1 / 2 * Subbands + re] = (byte)gb.Read(8);
                if (flag && re >= _minMono) _lrms[ch1 / 2 * Subbands + re] = (byte)gb.Read(8);
            }
            int level = _quantLevels[ch1 / 2 * Subbands + sb];
            if (level == 0) return false;
            if (sb < _maxMono && re >= _minMono)
            {
                if (!flag) ParseChannel(ref gb, ch1, re, level, false);
                else if (ch1 != ch2) ParseChannel(ref gb, ch2, re, level, true);
            }
            else
            {
                ParseChannel(ref gb, ch1, re, level, false);
                if (ch1 != ch2) ParseChannel(ref gb, ch2, re, level, false);
            }
        }
        return true;
    }

    private void ParseLpc(ref BitReaderLE gb, int ch1, int ch2, int start, int end)
    {
        for (int sb = start; sb < end; sb++)
        {
            int n = sb < 2 ? 2 : 1;
            for (int ch = ch1; ch <= ch2; ch++)
            {
                if (Short(ref gb, 32 * n)) return;
                for (int k = 0; k < n; k++)
                {   // convert_lpc
                    var coeff = Lpc(_frame & 1, ch, sb, k);
                    for (int i = 0; i < 8; i++)
                    {
                        float rc = LpcTab[(int)gb.Read(4)];
                        for (int j = 0; j < (i + 1) / 2; j++)
                        {
                            float t1 = coeff[j], t2 = coeff[i - j - 1];
                            coeff[j] = t1 + rc * t2;
                            coeff[i - j - 1] = t2 + rc * t1;
                        }
                        coeff[i] = rc;
                    }
                }
            }
        }
    }

    private bool ParseHighResGrid(ReadOnlySpan<byte> data, in Chunk c, int ch1, int ch2)
    {
        if (c.Length == 0) return true;
        var gb = new BitReaderLE(data[c.Offset..], c.Length);
        Span<byte> levels = stackalloc byte[Subbands];
        int profile = (int)gb.Read(8), ol = (profile >> 3) & 7, st = profile >> 6, max = profile & 7;
        for (int sb = 0; sb < _nsubbands; sb++)
        {
            int f = sb * _limitedRate / _nsubbands, a = 18000 / (12 * f / 1000 + 100 + 40 * st) + 20 * ol;
            levels[sb] = (byte)(a <= 95 ? 1 : a <= 140 ? 2 : a <= 180 ? 3 : a <= 230 ? 4 : 5);
        }
        for (int sb = 0; sb < _nsubbands; sb++) _quantLevels[ch1 / 2 * Subbands + sb] = levels[sb < 8 ? DcaTables.DcaSbReorder[max * 8 + sb] : sb];
        ParseLpc(ref gb, ch1, ch2, 0, 2);
        if (!ParseTs(ref gb, ch1, ch2, 0, 2, false)) return false;
        for (int sb = 0; sb < 2; sb++)
            for (int ch = ch1; ch <= ch2; ch++) if (!ParseScaleFactors(ref gb, Grid1(ch, sb))) return false;
        return true;
    }

    private void ParseGrid2(ref BitReaderLE gb, int ch1, int ch2, int start, int end, bool flag)
    {
        end = Math.Min(end, DcaTables.DcaScfToGrid2[_nsubbands - 1] + 1);
        for (int sb = start; sb < end; sb++)
            for (int ch = ch1; ch <= ch2; ch++)
            {
                var g = Grid2(ch, sb);
                if ((ch != ch1 && DcaTables.DcaGrid2ToScf[sb] >= _minMono) != flag)
                {
                    if (!flag) Grid2(ch1, sb).CopyTo(g);
                    continue;
                }
                for (int i = 0; i < 64; i += 8)
                {
                    if (gb.BitsLeft < 1)
                    {
                        g[i..].Clear();
                        break;
                    }
                    if (gb.ReadBit())
                        for (int j = 0; j < 8 && !Short(ref gb, 20); j++) g[i + j] = (byte)ReadVlc(ref gb, DcaVlc.Grid2);
                    else g.Slice(i, 8).Clear();
                }
            }
    }

    private bool ParseTs1(ReadOnlySpan<byte> data, in Chunk c, int ch1, int ch2)
    {
        if (c.Length == 0) return true;
        var gb = new BitReaderLE(data[c.Offset..], c.Length);
        ParseLpc(ref gb, ch1, ch2, 2, 3);
        if (!ParseTs(ref gb, ch1, ch2, 2, 4, false)) return false;
        ParseGrid2(ref gb, ch1, ch2, 0, 1, false);
        return ParseTs(ref gb, ch1, ch2, 4, 6, false);
    }

    private bool ParseTs2(ReadOnlySpan<byte> data, in Chunk c, int ch1, int ch2)
    {
        if (c.Length == 0) return true;
        var gb = new BitReaderLE(data[c.Offset..], c.Length);
        ParseGrid2(ref gb, ch1, ch2, 1, 3, false);
        if (!ParseTs(ref gb, ch1, ch2, 6, _maxMono, false)) return false;
        if (ch1 != ch2)
        {
            if (!ParseGrid1Second(ref gb, ch2)) return false;
            ParseGrid2(ref gb, ch1, ch2, 0, 3, true);
        }
        return ParseTs(ref gb, ch1, ch2, _minMono, _nsubbands, true);
    }

    private void InitSampleRate()
    {
        double scale = (-1.0 / (1 << 17)) * Math.Sqrt(1 << (2 - _limitedRange));
        int perCh = _bitRateScaled / _channelsTotal;
        _imdct = new Mdct(1 << (_freqRange + 5), true, (float)scale, true);
        for (int i = 0; i < 32 << _freqRange; i++) _window[i] = DcaTables.DcaLongWindow[i << (2 - _freqRange)];
        scale = perCh < 14000 ? 0.85 : perCh < 32000 ? (perCh - 14000) * (1.0 / 120000) + 0.85 : 1.0;
        scale *= 1.0 / int.MaxValue;
        for (int i = 0; i < _nsubbands; i++) _sbScf[i] = (float)(i < 2 ? 0 : i < 5 ? (i - 1) * 0.25 * 0.785 * scale : 0.785 * scale);
        _lfeScale = (float)((16 << _freqRange) * 0.0000078265894);
    }

    private void DecoderInit(ReadOnlySpan<byte> d)
    {
        int oldRate = _sampleRate, oldLimit = _bandLimit, oldChannels = _channels;
        _sampleRate = 0;
        int code = d[0];
        if (code >= DcaTables.DcaSamplingFreqs.Length) throw Bad("LBR sample rate");
        int rate = (int)DcaTables.DcaSamplingFreqs[code];
        if (rate > 48000) throw Unsupported($"{rate} Hz LBR sample rate");
        _chMask = BinaryPrimitives.ReadUInt16LittleEndian(d[1..]);
        if ((_chMask & 7) == 0) throw Unsupported($"LBR channel mask {_chMask:x}");
        if (d[4] != 8) throw Unsupported("LBR stream version");
        _flags = d[5];
        if ((_flags & FlagDmixMulti) != 0) throw Unsupported("LBR multi-channel downmix");
        if (rate != 48000) _flags &= ~FlagLfe;
        int hi = d[6];
        _bitRateOrig = BinaryPrimitives.ReadUInt16LittleEndian(d[7..]) | (hi & 0x0f) << 16;
        _bitRateScaled = BinaryPrimitives.ReadUInt16LittleEndian(d[9..]) | (hi & 0xf0) << 12;
        _channelsTotal = CountChannels((uint)(_chMask & ~LfePair));
        _channels = Math.Min(_channelsTotal, MaxChannels);
        _bandLimit = (_flags & FlagLimitMask) switch { 0x14 => 0, 0x08 => 1, 0x10 => 2, _ => throw Unsupported("LBR band limit") };
        _freqRange = DcaTables.DcaFreqRanges[code];
        int profile = _bitRateOrig >= 44000 * (_channelsTotal + 2) ? 2 : _bitRateOrig >= 25000 * (_channelsTotal + 2) ? 1 : 0;
        _limitedRate = rate >> _bandLimit;
        _limitedRange = _freqRange - _bandLimit;
        if (_limitedRange < 0) throw Bad("LBR band limit for frequency range");
        _nsubbands = 8 << _limitedRange;
        _g3AvgOnlyStart = Math.Min(_nsubbands, _nsubbands * DcaTables.DcaAvgG3Freqs[profile] / (_limitedRate / 2));
        _minMono = Math.Min(_nsubbands, _nsubbands * 2000 / (_limitedRate / 2));
        _maxMono = Math.Min(_nsubbands, _nsubbands * 14000 / (_limitedRate / 2));
        if (oldRate != rate || oldLimit != _bandLimit) InitSampleRate();
        if ((_flags & FlagDmixStereo) != 0)
        {
            if (_channelsTotal < 3 || _channelsTotal > MaxTotal - 2) throw Bad("number of channels for LBR stereo downmix");
            _channelsTotal += 2;
            _channels = 2;
            _chMask = 2;
            _flags &= ~FlagLfe;
        }
        _sampleRate = rate;
        if (oldRate != rate || oldLimit != _bandLimit || oldChannels != _channels) Flush();
    }

    private const int LfePair = 8;

    /// <summary>ff_dca_lbr_parse.</summary>
    public void Parse(ReadOnlySpan<byte> exss, in DcaExss.Asset asset)
    {
        var d = exss.Slice(asset.LbrOffset, asset.LbrSize);
        if (d.Length < 5 || BinaryPrimitives.ReadUInt32BigEndian(d) != SyncLbr) throw Bad("LBR sync word");
        int pos = 5;
        switch (d[4])
        {
            case 1:
                if (_sampleRate == 0) throw Bad("LBR header (not initialized)");
                break;
            case 2:
                if (d.Length < 16) throw Bad("LBR header");
                DecoderInit(d[5..]);
                pos += 11;
                break;
            default: throw Bad("LBR header type");
        }
        int raw = pos < d.Length ? d[pos] : 0;
        Next(d, ref pos, out int id, out int length);
        int end = pos + length;
        if (id == 4)
        {
            if ((_dca.Detection & (ErrorDetection.CrcCheck | ErrorDetection.Careful)) != 0 && length >= 2)
            {
                ushort sum = (ushort)(raw + (length >> 8 & 255) + (length & 255));
                foreach (byte b in d[(pos + 2)..Math.Min(end, d.Length)]) sum += b;
                if (sum != BinaryPrimitives.ReadUInt16BigEndian(d[pos..]))
                {
                    if (_dca.Exploding) throw Bad("LBR checksum");
                    Log.Warn("Invalid LBR checksum");
                }
            }
            pos += 2;
        }
        else if (id != 6) throw Bad("LBR chunk type");

        Array.Clear(_quantLevels);
        Array.Fill(_sbIndices, (byte)0xff);
        Array.Clear(_sbms);
        Array.Clear(_lrms);
        Array.Clear(_present);
        Array.Clear(_grid1);
        Array.Clear(_grid2);
        Array.Clear(_grid3Avg);
        Array.Clear(_grid3);
        Array.Clear(_grid3Pres);
        Array.Clear(_tonalScf);
        Array.Clear(_lfe);
        Array.Clear(_chunks);
        _partStereoPres = 0;
        _frame = (_frame + 1) & 31;
        for (int ch = 0; ch < _channels; ch++)
            for (int sb = 0; sb < _nsubbands / 4; sb++)
            {
                int at = (ch * 8 + sb) * 5;
                (_partStereo[at], _partStereo[at + 4]) = (_partStereo[at + 4], 16);
            }
        _lpc.AsSpan((_frame & 1) * _lpc.Length / 2, _lpc.Length / 2).Clear();
        for (int group = 0; group < 5; group++)
            for (int sf = 0; sf < 1 << group; sf++) _tonalBounds.AsSpan((group * 32 + (((_frame << group) + sf) & 31)) * 2, 2).Fill((ushort)_ntones);

        while (pos < end)
        {
            Next(d[..end], ref pos, out id, out length);
            int slot = id switch
            {
                0x0a => 0,
                0x0e or 0x10 or 0x16 => 1,
                >= 0x11 and <= 0x15 => 2 + 0x15 - id,
                >= 0x17 and <= 0x1b => 2 + 0x1b - id,
                >= 0x30 and <= 0x32 => 7 + id - 0x30,
                >= 0x40 and <= 0x42 => 10 + id - 0x40,
                >= 0x50 and <= 0x52 => 13 + id - 0x50,
                >= 0x60 and <= 0x62 => 16 + id - 0x60,
                _ => -1,
            };
            if (slot >= 0) _chunks[slot] = new() { Id = id, Length = length, Offset = pos };
            pos += length;
        }

        // The spans keep the data behind a chunk, which C may read in its padding
        var data = exss[asset.LbrOffset..];
        ParseLfe(data, _chunks[0]);
        ParseTonalChunk(data, _chunks[1]);
        for (int i = 0; i < 5; i++)
        {
            ref var c = ref _chunks[2 + i];
            if (c.Length == 0) continue;
            var gb = new BitReaderLE(data[c.Offset..], c.Length);
            ParseTonal(ref gb, i);
        }
        for (int i = 0; i < (_channels + 1) / 2; i++)
        {
            int ch1 = i * 2, ch2 = Math.Min(ch1 + 1, _channels - 1);
            ref Chunk g1 = ref _chunks[7 + i], hr = ref _chunks[10 + i], t1 = ref _chunks[13 + i], t2 = ref _chunks[16 + i];
            if (!ParseGrid1(data, g1, ch1, ch2) || !ParseHighResGrid(data, hr, ch1, ch2)) continue;
            if (g1.Length == 0 || hr.Length == 0 || t1.Length == 0) continue;
            if (ParseTs1(data, t1, ch1, ch2)) ParseTs2(data, t2, ch1, ch2);
        }

        static void Next(ReadOnlySpan<byte> d, ref int pos, out int id, out int length)
        {
            int v = Byte(d, ref pos);
            length = (v & 0x80) != 0 ? Byte(d, ref pos) << 8 | Byte(d, ref pos) : Byte(d, ref pos);
            id = v & 0x7f;
            length = Math.Min(length, d.Length - pos);
        }

        static int Byte(ReadOnlySpan<byte> d, ref int pos) => pos < d.Length ? d[pos++] : 0;
    }

    private void DecodeGrid(int ch)
    {
        for (int sb = 0; sb < _nsubbands; sb++)
        {
            int g = DcaTables.DcaScfToGrid1[sb], w1 = DcaTables.DcaGrid1Weights[g * 32 + sb], w2 = DcaTables.DcaGrid1Weights[(g + 1) * 32 + sb];
            Span<byte> a = Grid1(ch, g), b = Grid1(ch, g + 1), hr = _highRes.AsSpan((ch * Subbands + sb) * 8, 8);
            if (sb < 4)
                for (int i = 0; i < 8; i++) hr[i] = (byte)((w1 * a[i] + w2 * b[i]) >> 7);
            else
            {
                var g3 = _grid3.AsSpan((ch * 28 + sb - 4) * 8, 8);
                int avg = _grid3Avg[ch * 28 + sb - 4];
                for (int i = 0; i < 8; i++) hr[i] = (byte)(((w1 * a[i] + w2 * b[i]) >> 7) - avg - g3[i]);
            }
        }
    }

    private void RandomTs(int ch)
    {
        for (int sb = 0; sb < _nsubbands; sb++)
        {
            if ((_present[ch] & 1u << sb) != 0) continue;
            var s = Time(ch, sb)[..Samples];
            if (sb < 2) s.Clear();
            else if (sb < 10)
                for (int i = 0; i < s.Length; i++) s[i] = Random(_sbScf[sb]);
            else
            {
                Span<float> t2 = Time(ch, 2), t3 = Time(ch, 3), t4 = Time(ch, 4), t5 = Time(ch, 5);
                for (int i = 0; i < s.Length; i++)
                {
                    float accum = Math.Abs(t2[i]) + Math.Abs(t3[i]) + Math.Abs(t4[i]) + Math.Abs(t5[i]);
                    s[i] = (accum * 0.25f + 0.5f) * Random(_sbScf[sb]);
                }
            }
        }
    }

    /// <summary>predict: recursive, so exactly in the order of C and without FMA. s starts with 8 samples of history.</summary>
    private static void Predict(Span<float> s, ReadOnlySpan<float> coeff)
    {
        coeff = coeff[..8];
        for (int i = 8; i < s.Length; i++)
        {
            float res = 0;
            for (int j = 0; j < coeff.Length; j++) res += coeff[j] * s[i - j - 1];
            s[i] -= res;
        }
    }

    private void SynthLpc(int ch, int sb)
    {
        if ((_present[ch] & 1u << sb) == 0) return;
        int f = _frame & 1;
        var s = _time.AsSpan((ch * Subbands + sb) * Stride, Samples + History);
        Predict(s[..24], Lpc(f ^ 1, ch, sb, sb < 2 ? 1 : 0));
        Predict(s.Slice(16, sb < 2 ? 72 : 120), Lpc(f, ch, sb, 0));
        if (sb < 2) Predict(s[80..], Lpc(f, ch, sb, 1));
    }

    private void FilterTs(int ch1, int ch2)
    {
        for (int sb = 0; sb < _nsubbands; sb++)
        {
            for (int ch = ch1; ch <= ch2; ch++)
            {
                var s = Time(ch, sb);
                var hr = _highRes.AsSpan((ch * Subbands + sb) * 8, 8);
                if (sb < 4)
                    for (int i = 0; i < 8; i++) FloatDsp.MulScalar(s.Slice(i * 16, 16), s.Slice(i * 16, 16), DcaTables.DcaQuantAmp[Math.Min((int)hr[i], AmpMax)]);
                else
                {
                    var g2 = Grid2(ch, DcaTables.DcaScfToGrid2[sb]);
                    for (int i = 0; i < 64; i++)
                    {
                        float amp = DcaTables.DcaQuantAmp[(int)Math.Min((uint)(hr[i / 8] - g2[i]), AmpMax)];
                        s[2 * i] *= amp;
                        s[2 * i + 1] *= amp;
                    }
                }
            }
            if (ch1 != ch2)
            {
                bool present = (_present[ch2] & 1u << sb) != 0;
                for (int i = 0; i < 8; i++)
                {
                    bool sbms = (_sbms[ch1 / 2 * Subbands + sb] >> i & 1) != 0, lrms = (_lrms[ch1 / 2 * Subbands + sb] >> i & 1) != 0;
                    Span<float> l = Time(ch1, sb).Slice(i * 16, 16), r = Time(ch2, sb).Slice(i * 16, 16);
                    if (sb >= _minMono)
                    {
                        if (lrms && present)
                            for (int j = 0; j < 16; j++) (l[j], r[j]) = (r[j], sbms ? -l[j] : l[j]);
                        else if (!present)
                        {
                            bool neg = sbms && (_partStereoPres & 1 << ch1) != 0;
                            for (int j = 0; j < 16; j++) r[j] = neg ? -l[j] : l[j];
                        }
                    }
                    else if (sbms && present)
                        for (int j = 0; j < 16; j++) (l[j], r[j]) = ((l[j] + r[j]) * 0.5f, (l[j] - r[j]) * 0.5f);
                }
            }
            if (sb < 3) for (int ch = ch1; ch <= ch2; ch++) SynthLpc(ch, sb);
        }
    }

    private void DecodePartStereo(int ch1, int ch2)
    {
        for (int ch = ch1; ch <= ch2; ch++)
            for (int sb = _minMono; sb < _nsubbands; sb++)
            {
                if ((_present[ch2] & 1u << sb) != 0) continue;
                var pt = _partStereo.AsSpan((ch * 8 + (sb - _minMono) / 4) * 5, 5);
                var s = Time(ch, sb);
                for (int sf = 1; sf <= 4; sf++, s = s[32..])
                {
                    float prev = DcaTables.DcaStCoeff[pt[sf - 1]], next = DcaTables.DcaStCoeff[pt[sf]];
                    for (int i = 0; i < 32; i++) s[i] *= (32 - i) * prev + i * next;
                }
            }
    }

    private void SynthTones(int ch, Span<float> values, int group, int groupSf, int synthIdx)
    {
        if (synthIdx < 0) return;
        int start = _tonalBounds[(group * 32 + groupSf) * 2], count = (_tonalBounds[(group * 32 + groupSf) * 2 + 1] - start) & (Tones - 1);
        float env = DcaTables.DcaSynthEnv[synthIdx];
        var cos = s_cos;
        for (int i = 0; i < count; i++)
        {
            ref var t = ref _tones[(start + i) & (Tones - 1)];
            byte phase = t.Phase[ch];
            if (t.Amp[ch] != 0)
            {
                float amp = env * DcaTables.DcaQuantAmp[t.Amp[ch]], c = amp * cos[phase], s = amp * cos[(phase + 64) & 255];
                var cf = DcaTables.DcaCorrCf.Slice(t.Delta * 11, 11);
                int x = t.Freq;
                if (x >= 5)
                {
                    var v = values.Slice(x - 5, 11);
                    v[0] += cf[0] * -s;
                    v[1] += cf[1] * c;
                    v[2] += cf[2] * s;
                    v[3] += cf[3] * -c;
                    v[4] += cf[4] * -s;
                    v[5] += cf[5] * c;
                    v[6] += cf[6] * s;
                    v[7] += cf[7] * -c;
                    v[8] += cf[8] * -s;
                    v[9] += cf[9] * c;
                    v[10] += cf[10] * s;
                }
                else SynthLowTone(values, cf, x, c, s);
            }
            t.Phase[ch] = (byte)(phase + t.Rotation);
        }
    }

    /// <summary>Tones near 0 Hz: lines below 0 are mirrored; C leaves them out for line 0 itself.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SynthLowTone(Span<float> values, ReadOnlySpan<float> cf, int x, float c, float s)
    {
        for (int k = 0; k < 11; k++)
        {
            int n = x - 5 + k;
            if (n < 0)
            {
                if (x == 0) continue;
                n = -n - 1;
            }
            values[n] += cf[k] * ((k & 3) switch { 0 => -s, 1 => c, 2 => s, _ => -c });
        }
    }

    /// <summary>lbr_bank_c for subframe sf.</summary>
    private void Bank(Span<float> o, int ch, int sf)
    {
        var k = DcaTables.DcaBankCoeff;
        float sw0 = k[0], sw1 = k[1], sw2 = k[2], sw3 = k[3], c1 = k[4], c2 = k[5], c3 = k[6], c4 = k[7], al1 = k[8], al2 = k[9];
        var time = _time.AsSpan((ch * Subbands) * Stride + History + sf * 4 - 4);
        Vector128<float> vb = Vector128.Create(c1, -c4, c3, -c2), vc = Vector128.Create(-c2, -c3, -c4, -c1), va = Vector128.Create(c4, -c2, c1, c3), vd = Vector128.Create(-c3, c1, c2, c4);
        for (int i = 0; i < _nsubbands; i++)
        {
            var s = time.Slice(i * Stride, 8);
            float a = s[0] * sw0 - s[3] * sw3, b = s[1] * sw1 - s[2] * sw2, c = s[6] * sw1 + s[5] * sw2, d = s[7] * sw0 + s[4] * sw3;
            (vb * b + vc * c + va * a + vd * d).CopyTo(o.Slice(i * 4, 4));
        }
        for (int i = 12; i < _nsubbands - 1; i++)
        {
            var v = o.Slice(i * 4, 8);
            float a = v[3] * al1, b = v[4] * al1;
            v[3] += b - a;
            v[4] -= b + a;
            a = v[2] * al2;
            b = v[5] * al2;
            v[2] += b - a;
            v[5] -= b + a;
        }
    }

    private void TransformChannel(int ch, Span<float> output)
    {
        int n = 32 << _freqRange;
        Span<float> values = stackalloc float[Subbands * 4], result = _temp.AsSpan(0, 2 * n), window = _window.AsSpan(0, n), hist = _history.AsSpan(ch * Subbands * 4, n);
        for (int sf = 0; sf < Samples / 4; sf++)
        {
            values[(_nsubbands * 4)..].Clear();
            Bank(values, ch, sf);
            for (int group = 0; group < 5; group++)
            {
                int groupSf = (_frame << group) + ((sf - 22) >> (5 - group)), idx = ((((sf - 22) & 31) << group) & 31) + (1 << group) - 1;
                SynthTones(ch, values, group, (groupSf - 1) & 31, 30 - idx);
                SynthTones(ch, values, group, groupSf & 31, idx);
            }
            _imdct!.Transform(values[..n], result);
            FloatDsp.MulAdd(output.Slice(sf * n, n), result[..n], window, hist);
            FloatDsp.MulReverse(hist, result[n..], window);
        }
        for (int sb = 0; sb < _nsubbands; sb++)
        {
            var s = _time.AsSpan((ch * Subbands + sb) * Stride, Samples + History);
            s[Samples..].CopyTo(s);
        }
    }

    private float[] _pcm = [];

    /// <summary>ff_dca_lbr_filter_frame.</summary>
    public Frame FilterFrame()
    {
        int conf = (_chMask & 7) - 1;
        ulong mask = Layouts[conf];
        int nch = PopCount((int)mask);
        bool lfe = (_flags & FlagLfe) != 0;
        var par = _dca.Par;
        (par.SampleRate, par.SampleFormat, par.BitsPerRawSample, par.Profile, par.BitRate) = (_sampleRate, SampleFormat.FltP, 0, ProfileExpress, _bitRateScaled);
        var layout = _dca.LayoutFromMask(lfe ? mask | 8 : mask);
        var reorder = Reorder.Slice((lfe ? 35 : 0) + conf * 5, 5);
        int n = 1024 << _freqRange;
        if (_pcm.Length < n) _pcm = new float[n];
        var f = _dca.CreateFrame();
        f.AllocAudio(SampleFormat.FltP, layout, n, _sampleRate);
        for (int i = 0; i < (_channels + 1) / 2; i++)
        {
            int ch1 = i * 2, ch2 = Math.Min(ch1 + 1, _channels - 1);
            for (int ch = ch1; ch <= ch2; ch++) DecodeGrid(ch);
            for (int ch = ch1; ch <= ch2; ch++) RandomTs(ch);
            FilterTs(ch1, ch2);
            if (ch1 != ch2 && (_partStereoPres & 1 << ch1) != 0) DecodePartStereo(ch1, ch2);
            for (int ch = ch1; ch <= ch2 && ch < nch; ch++)
            {
                TransformChannel(ch, _pcm);
                Bytes.Write(_pcm.AsSpan(0, n), f.AudioData(reorder[ch]));
            }
        }
        if (lfe)
        {
            LfeIir(_pcm.AsSpan(0, n), 16 << _freqRange);
            Bytes.Write(_pcm.AsSpan(0, n), f.AudioData(LfeIndex[conf]));
        }
        _dca.SetMatrixEncoding(f, 0);
        return f;
    }

    private void LfeIir(Span<float> o, int factor)
    {
        var iir = DcaTables.DcaLfeIir[..20];
        Span<float> h = _lfeHistory.AsSpan(0, 10);
        int at = 0;
        foreach (float v in _lfe)
        {
            float res = v;
            for (int j = 0; j < factor; j++)
            {
                for (int k = 0; k < 5; k++)
                {
                    float h0 = h[2 * k], h1 = h[2 * k + 1];
                    float tmp = h0 * iir[4 * k] + h1 * iir[4 * k + 1] + res;
                    res = h0 * iir[4 * k + 2] + h1 * iir[4 * k + 3] + tmp;
                    h[2 * k] = h1;
                    h[2 * k + 1] = tmp;
                }
                o[at++] = res;
                res = 0;
            }
        }
    }

    /// <summary>ff_dca_lbr_flush.</summary>
    public void Flush()
    {
        if (_sampleRate == 0) return;
        Array.Fill(_partStereo, (byte)16);
        Array.Clear(_lpc);
        Array.Clear(_history);
        Array.Clear(_tonalBounds);
        Array.Clear(_lfeHistory);
        (_frame, _ntones) = (0, 0);
        for (int i = 0; i < MaxChannels * Subbands; i++) _time.AsSpan(i * Stride, History).Clear();
    }
}
