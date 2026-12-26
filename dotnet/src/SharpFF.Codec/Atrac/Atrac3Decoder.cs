// Port of libavcodec/atrac3.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Atrac.Atrac3Tables;

namespace SharpFF.Codec.Atrac;

/// <summary>ATRAC3 and ATRAC3 Advanced Lossless (its lossy core only, as in C).</summary>
internal sealed class Atrac3Decoder : Decoder
{
    private const int JointStereo = 0x12, Single = 0x2, Samples = 1024;

    private struct Tone
    {
        public int Pos, Count;
        public Coefs8 Coef;
    }

    [System.Runtime.CompilerServices.InlineArray(8)]
    private struct Coefs8
    {
        private float _e;
    }

    private sealed class Unit
    {
        public int Bands, Tones, Switch;
        public readonly float[] Prev = new float[Samples], Spectrum = new float[Samples], Imdct = new float[512];
        public readonly Tone[] Tone = new Tone[64];
        public readonly AtracGainInfo[] Gain = new AtracGainInfo[8];
        public readonly float[] Delay1 = new float[46], Delay2 = new float[46], Delay3 = new float[46], Out = new float[Samples];

        public Unit()
        {
            for (int i = 0; i < Gain.Length; i++) Gain[i] = new();
        }
    }

    private sealed class Pair
    {
        public readonly int[] Prev = [3, 3, 3, 3], Now = [3, 3, 3, 3], Next = [3, 3, 3, 3], Weight = [0, 7, 0, 7, 0, 7];
    }

    private static readonly float[] s_window = MakeWindow();
    private static readonly Vlc[] s_vlc = MakeVlcs();

    private readonly bool _al, _scrambled;
    private readonly int _mode, _align;
    private readonly Unit[] _units;
    private readonly Pair[] _pairs;
    private readonly byte[] _bytes = [], _reversed = [];
    private readonly AtracGain _gain = new(4, 3);
    private readonly Mdct _mdct = new(256, true, 1f / 32768, true);
    private readonly float[] _temp = new float[1070];

    private static float[] MakeWindow()
    {
        var w = new float[512];
        for (int i = 0, j = 255; i < 128; i++, j--)
        {
            float wi = (float)(Math.Sin(((i + 0.5) / 256.0 - 0.5) * Math.PI) + 1.0), wj = (float)(Math.Sin(((j + 0.5) / 256.0 - 0.5) * Math.PI) + 1.0);
            float s = (float)(0.5 * (wi * wi + wj * wj));
            w[i] = w[511 - i] = wi / s;
            w[j] = w[511 - j] = wj / s;
        }
        return w;
    }

    private static Vlc[] MakeVlcs()
    {
        var r = new Vlc[7];
        int pos = 0;
        for (int i = 0; i < r.Length; i++)
        {
            int n = HuffTabSizes[i];
            var len = new sbyte[n];
            var sym = new int[n];
            for (int k = 0; k < n; k++, pos += 2) (sym[k], len[k]) = (Atrac3Hufftabs[pos], (sbyte)Atrac3Hufftabs[pos + 1]);
            r[i] = Vlc.FromLengths(8, len, sym, -31);
        }
        return r;
    }

    public Atrac3Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        int channels = Par.ChannelLayout.Channels, version = 4, samples = Samples * channels, delay = 0x88E;
        if (channels is < 1 or > 8) throw SharpFFException.InvalidArgument("Channel configuration error!");
        _align = Par.BlockAlign;
        _al = Par.CodecId == CodecId.Atrac3al;
        if (_al) _mode = Single;
        else if (x.Length == 14)
        {
            _mode = BinaryPrimitives.ReadUInt16LittleEndian(x[6..]) != 0 ? JointStereo : Single;
            int factor = BinaryPrimitives.ReadUInt16LittleEndian(x[10..]), unit = channels * factor;
            if (_align != 96 * unit && _align != 152 * unit && _align != 192 * unit)
                throw SharpFFException.InvalidData($"Unknown frame/channel/frame_factor configuration {_align}/{channels}/{factor}");
        }
        else if (x.Length is 12 or 10)
        {
            version = BinaryPrimitives.ReadInt32BigEndian(x);
            samples = BinaryPrimitives.ReadUInt16BigEndian(x[4..]);
            delay = BinaryPrimitives.ReadUInt16BigEndian(x[6..]);
            _mode = BinaryPrimitives.ReadUInt16BigEndian(x[8..]);
            _scrambled = true;
        }
        else throw SharpFFException.InvalidArgument($"Unknown extradata size {x.Length}.");
        if (version != 4) throw SharpFFException.InvalidData($"Version {version} != 4.");
        if (samples != Samples * channels) throw SharpFFException.InvalidData($"Unknown amount of samples per frame {samples}.");
        if (delay != 0x88E) throw SharpFFException.InvalidData($"Unknown amount of delay {delay:x} != 0x88E.");
        if (_mode == JointStereo)
        {
            if ((channels & 1) != 0) throw SharpFFException.InvalidData("Invalid joint stereo channel configuration.");
        }
        else if (_mode != Single) throw SharpFFException.InvalidData($"Unknown channel coding mode {_mode:x}!");
        if (_align is > 4096 or <= 0) throw SharpFFException.InvalidArgument("invalid block_align");
        if (_scrambled) _bytes = new byte[_align];
        _reversed = new byte[_align];
        Par.SampleFormat = SampleFormat.FltP;
        _units = new Unit[channels];
        for (int i = 0; i < channels; i++) _units[i] = new();
        _pairs = new Pair[(channels + 1) / 2];
        for (int i = 0; i < _pairs.Length; i++) _pairs[i] = new();
    }

    private static void Coefficients(ref BitReader gb, int selector, bool clc, scoped Span<int> m, int count)
    {
        if (clc)
        {
            int bits = ClcLengthTab[selector];
            if (selector > 1)
                for (int i = 0; i < count; i++) m[i] = gb.ReadSigned(bits);
            else
                for (int i = 0; i < count / 2; i++)
                {
                    int code = (int)gb.Read(bits);
                    m[i * 2] = MantissaClcTab[code >> 2];
                    m[i * 2 + 1] = MantissaClcTab[code & 3];
                }
            return;
        }
        var vlc = s_vlc[selector - 1];
        if (selector != 1)
            for (int i = 0; i < count; i++) m[i] = gb.ReadVlc(vlc);
        else
            for (int i = 0; i < count / 2; i++)
            {
                int s = gb.ReadVlc(vlc);
                m[i * 2] = MantissaVlcTab[s * 2];
                m[i * 2 + 1] = MantissaVlcTab[s * 2 + 1];
            }
    }

    private static int Spectrum(ref BitReader gb, Span<float> o)
    {
        Span<int> sel = stackalloc int[32], sf = stackalloc int[32], m = stackalloc int[128];
        int last = (int)gb.Read(5);
        bool clc = gb.ReadBit();
        for (int i = 0; i <= last; i++) sel[i] = (int)gb.Read(3);
        for (int i = 0; i <= last; i++) sf[i] = sel[i] != 0 ? (int)gb.Read(6) : 0;
        for (int i = 0; i <= last; i++)
        {
            var d = o[SubbandTab[i]..SubbandTab[i + 1]];
            if (sel[i] == 0)
            {
                d.Clear();
                continue;
            }
            Coefficients(ref gb, sel[i], clc, m, d.Length);
            float scale = AtracDsp.SfTable[sf[i]] * InvMaxQuant[sel[i]];
            for (int j = 0; j < d.Length; j++) d[j] = m[j] * scale;
        }
        o[SubbandTab[last + 1]..].Clear();
        return last;
    }

    private static int Tones(ref BitReader gb, Tone[] tones, int bands)
    {
        Span<bool> flags = stackalloc bool[4];
        Span<int> m = stackalloc int[8];
        int n = (int)gb.Read(5), count = 0;
        if (n == 0) return 0;
        int selector = (int)gb.Read(2);
        if (selector == 2) return -1;
        bool mode = (selector & 1) != 0;
        for (int i = 0; i < n; i++)
        {
            for (int b = 0; b <= bands; b++) flags[b] = gb.ReadBit();
            int values = (int)gb.Read(3), quant = (int)gb.Read(3);
            if (quant <= 1) return -1;
            if (selector == 3) mode = gb.ReadBit();
            for (int b = 0; b < (bands + 1) * 4; b++)
            {
                if (!flags[b >> 2]) continue;
                int coded = (int)gb.Read(3);
                for (int c = 0; c < coded; c++)
                {
                    int sf = (int)gb.Read(6);
                    if (count >= 64) return -1;
                    ref var t = ref tones[count++];
                    t.Pos = b * 64 + (int)gb.Read(6);
                    t.Count = Math.Min(Samples - t.Pos, values + 1);
                    float scale = AtracDsp.SfTable[sf] * InvMaxQuant[quant];
                    Coefficients(ref gb, quant, mode, m, t.Count);
                    for (int k = 0; k < t.Count; k++) t.Coef[k] = m[k] * scale;
                }
            }
        }
        return count;
    }

    private bool SoundUnit(ref BitReader gb, Unit u, bool second)
    {
        if (second ? gb.Read(2) != 3 : gb.Read(6) != 0x28) return false;
        u.Bands = (int)gb.Read(2);
        Span<AtracGainInfo> now = u.Gain.AsSpan(u.Switch * 4, 4), next = u.Gain.AsSpan((1 - u.Switch) * 4, 4);
        for (int b = 0; b < 4; b++)
        {
            var g = next[b];
            g.NumPoints = b <= u.Bands ? (int)gb.Read(3) : 0;
            for (int j = 0; j < g.NumPoints; j++)
            {
                g.LevCode[j] = (int)gb.Read(4);
                g.LocCode[j] = (int)gb.Read(5);
                if (j != 0 && g.LocCode[j] <= g.LocCode[j - 1]) return false;
            }
        }
        if ((u.Tones = Tones(ref gb, u.Tone, u.Bands)) < 0) return false;
        int subbands = Spectrum(ref gb, u.Spectrum), lastTonal = -1;
        foreach (ref var t in u.Tone.AsSpan(0, u.Tones))
        {
            lastTonal = Math.Max(t.Pos + t.Count, lastTonal);
            for (int j = 0; j < t.Count; j++) u.Spectrum[t.Pos + j] += t.Coef[j];
        }
        int bands = (SubbandTab[subbands + 1] - 1) >> 8;
        if (lastTonal >= 0) bands = Math.Max((lastTonal + 256) >> 8, bands);
        for (int band = 0; band < 4; band++)
        {
            if (band <= bands)
            {
                var s = u.Spectrum.AsSpan(band * 256, 256);
                if ((band & 1) != 0) s.Reverse();
                _mdct.Transform(s, u.Imdct);
                FloatDsp.Mul(u.Imdct, u.Imdct, s_window);
            }
            else Array.Clear(u.Imdct);
            _gain.Compensate(u.Imdct, u.Prev.AsSpan(band * 256, 256), now[band], next[band], 256, u.Out.AsSpan(band * 256, 256));
        }
        u.Switch ^= 1;
        return true;
    }

    private static void ReverseMatrixing(Span<float> a, Span<float> b, int[] prev, int[] cur)
    {
        for (int i = 0; i < 4; i++)
        {
            int s1 = prev[i], s2 = cur[i], n = 0;
            Span<float> x = a.Slice(i * 256, 256), y = b.Slice(i * 256, 256);
            if (s1 != s2)
            {
                float l1 = MatrixCoeffs[s1 * 2], r1 = MatrixCoeffs[s1 * 2 + 1], l2 = MatrixCoeffs[s2 * 2], r2 = MatrixCoeffs[s2 * 2 + 1];
                for (; n < 8; n++)
                {
                    float c1 = x[n], c2 = y[n];
                    c2 = (float)(c1 * (l1 + n * 0.125 * (l2 - l1)) + c2 * (r1 + n * 0.125 * (r2 - r1)));
                    x[n] = c2;
                    y[n] = c1 * 2f - c2;
                }
            }
            x = x[n..];
            y = y[..256][n..];
            for (int k = 0; k < x.Length; k++)
            {
                float c1 = x[k], c2 = y[k];
                (x[k], y[k]) = s2 switch { 0 => (c2 * 2f, (c1 - c2) * 2f), 1 => ((c1 + c2) * 2f, c2 * -2f), _ => (c1 + c2, c1 - c2) };
            }
        }
    }

    private static (float, float) Weights(int index, int flag)
    {
        if (index == 7) return (1f, 1f);
        float a = (float)((index & 7) / 7.0), b = (float)Math.Sqrt(2 - a * a);
        return flag != 0 ? (b, a) : (a, b);
    }

    private static void Weighting(Span<float> a, Span<float> b, int[] p)
    {
        if (p[1] == 7 && p[3] == 7) return;
        var (a0, b0) = Weights(p[1], p[0]);
        var (a1, b1) = Weights(p[3], p[2]);
        for (int band = 256; band < 1024; band += 256)
        {
            for (int n = 0; n < 8; n++)
            {
                a[band + n] = (float)(a[band + n] * (a0 + n * 0.125 * (a1 - a0)));
                b[band + n] = (float)(b[band + n] * (b0 + n * 0.125 * (b1 - b0)));
            }
            for (int n = band + 8; n < band + 256; n++)
            {
                a[n] *= a1;
                b[n] *= b1;
            }
        }
    }

    private bool DecodeFrame(ReadOnlySpan<byte> data)
    {
        int channels = _units.Length;
        if (_mode != JointStereo)
        {
            for (int i = 0; i < channels; i++)
            {
                var gb = new BitReader(data.Slice(i * _align / channels, _align / channels));
                if (!SoundUnit(ref gb, _units[i], false)) return false;
            }
            return true;
        }
        int align = _align / channels * 2;
        for (int c = 0; c < channels; c += 2)
        {
            var pair = _pairs[c / 2];
            var block = data.Slice(c / 2 * align, align);
            var gb = new BitReader(block);
            if (!SoundUnit(ref gb, _units[c], false)) return false;
            var rev = _reversed.AsSpan(0, align);
            block.CopyTo(rev);
            rev.Reverse();
            int skip = 0;
            for (int i = 4; rev[skip] == 0xF8; i++, skip++)
                if (i >= align) return false;
            gb = new BitReader(rev[skip..]);
            pair.Weight.AsSpan(2, 4).CopyTo(pair.Weight);
            pair.Weight[4] = gb.ReadBit1();
            pair.Weight[5] = (int)gb.Read(3);
            for (int i = 0; i < 4; i++)
            {
                pair.Prev[i] = pair.Now[i];
                pair.Now[i] = pair.Next[i];
                pair.Next[i] = (int)gb.Read(2);
            }
            if (!SoundUnit(ref gb, _units[c + 1], true)) return false;
            ReverseMatrixing(_units[c].Out, _units[c + 1].Out, pair.Prev, pair.Now);
            Weighting(_units[c].Out, _units[c + 1].Out, pair.Weight);
        }
        return true;
    }

    private bool DecodeAl(ReadOnlySpan<byte> data)
    {
        var gb = new BitReader(data);
        foreach (var u in _units)
        {
            if (!SoundUnit(ref gb, u, false)) return false;
            while (gb.BitsLeft > 6 && gb.Peek(6) != 0x28) gb.Skip(1);
        }
        return true;
    }

    protected override void Decode(Packet packet)
    {
        var data = (ReadOnlySpan<byte>)packet.Data;
        for (bool first = true; data.Length > 0; first = false)
        {
            int used = _al ? data.Length : _align;
            if (data.Length < used) throw SharpFFException.InvalidData($"Frame too small ({data.Length} bytes). Truncated file?");
            var block = data[..used];
            if (_scrambled)
            {
                ReadOnlySpan<byte> key = [0x53, 0x7F, 0x61, 0x03];
                for (int i = 0; i < _bytes.Length; i++) _bytes[i] = (byte)(block[i] ^ key[i & 3]);
                block = _bytes;
            }
            if (!(_al ? DecodeAl(block) : DecodeFrame(block))) throw SharpFFException.InvalidData("Frame decoding error!");
            data = data[used..];
            MoreInPacket = data.Length > 0;
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, Samples, Par.SampleRate);
            for (int c = 0; c < _units.Length; c++)
            {
                var u = _units[c];
                AtracDsp.Synthesis4(u.Out, u.Delay1, u.Delay2, u.Delay3, _temp);
                Bytes.Write(u.Out, f.AudioData(c));
            }
            SetTiming(f, packet);
            if (!first) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            Output(f);
        }
    }
}
