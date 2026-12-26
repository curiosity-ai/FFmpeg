// Port of libavcodec/atrac3plusdec.c and atrac3plusdsp.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Codec.Wma;
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Atrac.Atrac3PlusTables;

namespace SharpFF.Codec.Atrac;

/// <summary>ATRAC3+ and ATRAC3+ Advanced Lossless (its lossy core only, as in C).</summary>
internal sealed class Atrac3PlusDecoder : Decoder
{
    private const int FrameSamples = Atrac3PlusUnit.FrameSamples, Band = Atrac3PlusUnit.SubbandSamples;

    private static readonly float[] s_sine = new float[2048], s_hann = new float[256], s_amp = new float[64];
    private static readonly float[] s_fir1 = Interleave(IpqfCoeffs1), s_fir2 = Interleave(IpqfCoeffs2);
    private static readonly string[] s_layouts = ["mono", "stereo", "3.0", "4.0", "", "5.1", "6.1(back)", "7.1"];

    private readonly bool _al;
    private readonly bool[] _stereoBlocks;
    private readonly byte[] _map;
    private readonly Atrac3PlusUnit[] _units;
    private readonly Mdct _dct = new(16, true, 32f / 32768f), _mdct = new(128, true, -1f, true);
    private readonly AtracGain _gain = new(6, 2);
    private readonly float[][] _samples = [new float[FrameSamples], new float[FrameSamples]];
    private readonly float[] _imdct = new float[256], _time = new float[FrameSamples], _out = new float[FrameSamples];
    private readonly float[] _wave1 = new float[128], _wave2 = new float[128], _noise = new float[128];

    static Atrac3PlusDecoder()
    {
        for (int i = 0; i < 2048; i++) s_sine[i] = (float)Math.Sin(2 * Math.PI * i / 2048);
        for (int i = 0; i < 256; i++) s_hann[i] = (float)((1.0f - Math.Cos(2 * Math.PI * i / 256.0f)) * 0.5f);
        for (int i = 0; i < 64; i++) s_amp[i] = MathF.Pow(2f, (i - 3) / 4.0f);
    }

    /// <summary>12 rows of 8 coefficients for the low outputs, then 8 for the high outputs in reversed order.</summary>
    private static float[] Interleave(ReadOnlySpan<float> c)
    {
        var o = c.ToArray();
        for (int t = 0; t < 12; t++) o.AsSpan(t * 16 + 8, 8).Reverse();
        return o;
    }

    public Atrac3PlusDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (Par.BlockAlign == 0) throw SharpFFException.InvalidArgument("block_align is not set");
        int n = Par.ChannelLayout.Channels;
        _al = Par.CodecId == CodecId.Atrac3pal;
        (_stereoBlocks, _map) = n switch
        {
            1 => (new[] { false }, new byte[] { 0 }),
            2 => ([true], [0, 1]),
            3 => ([true, false], [0, 1, 2]),
            4 => ([true, false, false], [0, 1, 2, 3]),
            6 => ([true, false, true, false], [0, 1, 2, 4, 5, 3]),
            7 => ([true, false, true, false, false], [0, 1, 2, 4, 5, 6, 3]),
            8 => ([true, false, true, true, false], [0, 1, 2, 4, 5, 6, 7, 3]),
            _ => throw SharpFFException.InvalidData($"Unsupported channel count: {n}!"),
        };
        ChannelLayout.TryParse(s_layouts[n - 1], out Par.ChannelLayout);
        Par.SampleFormat = SampleFormat.FltP;
        _units = new Atrac3PlusUnit[_stereoBlocks.Length];
        for (int i = 0; i < _units.Length; i++) _units[i] = new();
    }

    // ---- Spectrum ----

    private void Residual(Atrac3PlusUnit u, int channels)
    {
        for (int ch = 0; ch < channels; ch++) Array.Clear(_samples[ch]);
        if (u.Mute) return;
        int seed = 0;
        for (int qu = 0; qu < u.UsedUnits; qu++) seed += u.Channels[0].ScaleIndex[qu] + u.Channels[1].ScaleIndex[qu];
        for (int ch = 0; ch < channels; ch++)
        {
            var c = u.Channels[ch];
            for (int qu = 0; qu < u.UsedUnits; qu++)
            {
                if (c.WordLen[qu] <= 0) continue;
                int start = Atrac3pQuToSpecPos[qu], n = Atrac3pQuToSpecPos[qu + 1] - start;
                float q = Atrac3pSfTab[c.ScaleIndex[qu]] * Atrac3pMantTab[c.WordLen[qu]];
                var s = c.Spectrum.AsSpan(start, n);
                var d = _samples[ch].AsSpan(start, n);
                for (int i = 0; i < s.Length; i++) d[i] = s[i] * q;
            }
            for (int sb = 0; sb < u.CodedSubbands; sb++) PowerCompensation(u, ch, _samples[ch], seed + 128 * sb & 0x3FC, sb);
        }
        if (!u.Stereo) return;
        for (int sb = 0; sb < u.CodedSubbands; sb++)
        {
            Span<float> a = _samples[0].AsSpan(sb * Band, Band), b = _samples[1].AsSpan(sb * Band, Band);
            if (u.Swap[sb] != 0)
                for (int i = 0; i < a.Length; i++) (a[i], b[i]) = (b[i], a[i]);
            if (u.Negate[sb] != 0)
                for (int i = 0; i < b.Length; i++) b[i] = -b[i];
        }
    }

    private void PowerCompensation(Atrac3PlusUnit u, int ch, float[] sp, int rng, int sb)
    {
        int swap = u.Stereo ? u.Swap[sb] : 0;
        Atrac3PlusUnit.Channel from = u.Channels[ch ^ swap], c = u.Channels[ch];
        int level = from.PowerLevels[SubbandToPowgrp[sb]];
        if (level == Atrac3PlusUnit.PowerCompOff) return;
        for (int i = 0; i < 128; i++) _noise[i] = NoiseTab[rng + i & 0x3FF];
        AtracGainInfo g1 = from.Gain[sb], g2 = from.GainPrev[sb];
        int gain = g1.NumPoints > 0 ? 6 - g1.LevCode[0] : 0, gcv = 0;
        for (int i = 0; i < g2.NumPoints; i++) gcv = Math.Max(gcv, gain - (g2.LevCode[i] - 6));
        for (int i = 0; i < g1.NumPoints; i++) gcv = Math.Max(gcv, 6 - g1.LevCode[i]);
        float group = PwcLevs[level] / (1 << gcv);
        for (int qu = SubbandToQu[sb] + (sb == 0 ? 2 : 0); qu < SubbandToQu[sb + 1]; qu++)
        {
            int wl = c.WordLen[qu];
            if (wl <= 0) continue;
            float lev = Atrac3pSfTab[c.ScaleIndex[qu]] * Atrac3pMantTab[wl] / (1 << wl) * group;
            int start = Atrac3pQuToSpecPos[qu], n = Atrac3pQuToSpecPos[qu + 1] - start;
            FloatDsp.MacScalar(sp.AsSpan(start, n), _noise.AsSpan(0, n), lev);
        }
    }

    private void Imdct(Span<float> s, int window, int sb)
    {
        if ((sb & 1) != 0) s.Reverse();
        var o = _imdct.AsSpan();
        _mdct.Transform(s, o);
        ReadOnlySpan<float> w64 = WmaCommon.SineWindow(6), w128 = WmaCommon.SineWindow(7);
        if ((window & 2) != 0)
        {
            o[..32].Clear();
            FloatDsp.Mul(o.Slice(32, 64), o.Slice(32, 64), w64);
        }
        else FloatDsp.Mul(o[..128], o[..128], w128);
        if ((window & 1) != 0)
        {
            FloatDsp.MulReverse(o.Slice(160, 64), o.Slice(160, 64), w64);
            o[224..].Clear();
        }
        else FloatDsp.MulReverse(o[128..], o[128..], w128);
    }

    // ---- Tones ----

    private static void Synthesize(Atrac3PlusUnit.WaveSet set, in Atrac3PlusUnit.Waves waves, bool invert, int offset, float[] o)
    {
        var e = waves.Current;
        foreach (ref readonly var w in set.Waves.AsSpan(waves.Index, waves.Count))
        {
            double amp = s_amp[w.Amp & 63];
            int inc = w.Freq, pos = ((w.Phase & 31) << 6) - (offset ^ 128) * inc & 2047;
            for (int i = 0; i < o.Length; i++)
            {
                o[i] = (float)(o[i] + s_sine[pos & 2047] * amp);
                pos += inc;
            }
        }
        if (invert)
            for (int i = 0; i < o.Length; i++) o[i] *= -1f;
        if (e.HasStart)
        {
            int pos = (e.Start << 2) - offset;
            if (pos is > 0 and <= 128)
            {
                Array.Clear(o, 0, pos);
                // pos + 3 can reach behind the buffer in C as well, where it hits unused stack
                if (!e.HasStop || e.Start != e.Stop)
                    for (int i = 0; i < 4 && pos + i < 128; i++) o[pos + i] *= s_hann[32 * i];
            }
        }
        if (e.HasStop)
        {
            int pos = (e.Stop + 1 << 2) - offset;
            if (pos is > 0 and <= 128)
            {
                for (int i = 1; i <= 4; i++) o[pos - i] *= s_hann[32 * (i - 1)];
                o.AsSpan(pos).Clear();
            }
        }
    }

    private void AddTones(Atrac3PlusUnit u, int ch, int sb, Span<float> o)
    {
        ref var now = ref u.Channels[ch].TonesPrev[sb];
        ref var next = ref u.Channels[ch].Tones[sb];
        ref var e = ref next.Current;
        if (next.Pending.HasStart && next.Pending.Start < next.Pending.Stop) (e.HasStart, e.Start) = (true, next.Pending.Start + 32);
        else if (now.Pending.HasStart) (e.HasStart, e.Start) = (true, now.Pending.Start);
        else (e.HasStart, e.Start) = (false, 0);
        if (now.Pending.HasStop && now.Pending.Stop >= e.Start) (e.HasStop, e.Stop) = (true, now.Pending.Stop);
        else if (next.Pending.HasStop) (e.HasStop, e.Stop) = (true, next.Pending.Stop + 32);
        else (e.HasStop, e.Stop) = (false, 64);

        bool one = now.Count != 0 && now.Current.Stop >= 32, two = next.Count != 0 && e.Start < 32;
        Array.Clear(_wave1);
        Array.Clear(_wave2);
        if (one) Synthesize(u.TonesPrev, now, (u.TonesPrev.Invert[sb] & ch) != 0, 128, _wave1);
        if (two) Synthesize(u.Tones, next, (u.Tones.Invert[sb] & ch) != 0, 0, _wave2);
        if (one && two || now.Count != 0 && !now.Current.HasStop) FloatDsp.Mul(_wave1, _wave1, s_hann.AsSpan(128, 128));
        if (one && two || next.Count != 0 && !e.HasStart) FloatDsp.Mul(_wave2, _wave2, s_hann.AsSpan(0, 128));
        for (int i = 0; i < o.Length; i++) o[i] += _wave1[i] + _wave2[i];
    }

    // ---- Filterbank ----

    private void Pqf(Atrac3PlusUnit.Channel c, ReadOnlySpan<float> input, Span<float> o)
    {
        Span<float> src = stackalloc float[16], dst = stackalloc float[16];
        float[] h1 = c.History1, h2 = c.History2, c1 = s_fir1, c2 = s_fir2;
        for (int s = 0; s < Band; s++)
        {
            for (int sb = 0; sb < 16; sb++) src[sb] = input[sb * Band + s];
            _dct.Transform(src, dst);
            int pos = c.HistoryPos;
            var up = Vector256.Create((ReadOnlySpan<float>)dst[8..]);
            var down = Vector256.Shuffle(Vector256.Create((ReadOnlySpan<float>)dst), Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));
            up.CopyTo(h1, pos * 8);
            down.CopyTo(h2, pos * 8);
            Vector256<float> lo = default, hi = default;
            int now = pos, next = pos == 23 ? 0 : pos + 1;
            for (int t = 0; t < 12; t++)
            {
                Vector256<float> a = Vector256.Create(h1, now * 8), b = Vector256.Create(h2, next * 8);
                lo += a * Vector256.Create(c1, t * 16) + b * Vector256.Create(c2, t * 16);
                hi += a * Vector256.Create(c1, t * 16 + 8) + b * Vector256.Create(c2, t * 16 + 8);
                if ((now += 2) >= 24) now -= 24;
                if ((next += 2) >= 24) next -= 24;
            }
            lo.CopyTo(o[(s * 16)..]);
            Vector256.Shuffle(hi, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0)).CopyTo(o[(s * 16 + 8)..]);
            c.HistoryPos = pos == 0 ? 23 : pos - 1;
        }
    }

    private void Reconstruct(Atrac3PlusUnit u, int channels, Frame f, int firstChannel)
    {
        bool tones = u.Tones.Present || u.TonesPrev.Present;
        for (int ch = 0; ch < channels; ch++)
        {
            var c = u.Channels[ch];
            for (int sb = 0; sb < u.NumSubbands; sb++)
            {
                Imdct(_samples[ch].AsSpan(sb * Band, Band), c.ShapePrev[sb] << 1 | c.Shape[sb], sb);
                _gain.Compensate(_imdct, c.Overlap.AsSpan(sb * Band, Band), c.GainPrev[sb], c.Gain[sb], Band, _time.AsSpan(sb * Band, Band));
            }
            c.Overlap.AsSpan(u.NumSubbands * Band).Clear();
            _time.AsSpan(u.NumSubbands * Band).Clear();
            if (tones)
                for (int sb = 0; sb < u.NumSubbands; sb++)
                    if (c.Tones[sb].Count != 0 || c.TonesPrev[sb].Count != 0) AddTones(u, ch, sb, _time.AsSpan(sb * Band, Band));
            Pqf(c, _time, _out);
            Bytes.Write(_out, f.AudioData(_map[firstChannel + ch]));
        }
        for (int ch = 0; ch < channels; ch++)
        {
            var c = u.Channels[ch];
            (c.Shape, c.ShapePrev) = (c.ShapePrev, c.Shape);
            (c.Gain, c.GainPrev) = (c.GainPrev, c.Gain);
            (c.Tones, c.TonesPrev) = (c.TonesPrev, c.Tones);
        }
        (u.Tones, u.TonesPrev) = (u.TonesPrev, u.Tones);
    }

    private void DecodeFrame(ReadOnlySpan<byte> data, Frame f)
    {
        var gb = new BitReader(data);
        if (gb.ReadBit()) throw SharpFFException.InvalidData("Invalid start bit!");
        int block = 0, first = 0;
        while (gb.BitsLeft >= 2)
        {
            int id = (int)gb.Read(2);
            if (id == 3) break;
            if (id == 2) throw SharpFFException.NotSupported("Channel unit extension");
            if (block >= _units.Length || _stereoBlocks[block] != (id == 1)) throw SharpFFException.InvalidData("Frame data doesn't match channel configuration!");
            var u = _units[block++];
            u.Stereo = id == 1;
            u.Parse(ref gb, id + 1);
            Residual(u, id + 1);
            Reconstruct(u, id + 1, f, first);
            first += id + 1;
        }
        for (; first < _map.Length; first++) f.AudioData(_map[first]).Clear();
    }

    protected override void Decode(Packet packet)
    {
        var data = (ReadOnlySpan<byte>)packet.Data;
        for (bool start = true; data.Length > 0; start = false)
        {
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, FrameSamples, Par.SampleRate);
            try
            {
                DecodeFrame(data, f);
            }
            catch (SharpFFException)
            {
                Recycle(f);
                throw;
            }
            data = data[(_al ? data.Length : Math.Min(Par.BlockAlign, data.Length))..];
            MoreInPacket = data.Length > 0;
            SetTiming(f, packet);
            if (!start) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            Output(f);
        }
    }
}
