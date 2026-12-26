// Port of libavcodec/atrac9dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Atrac.Atrac9Tables;

namespace SharpFF.Codec.Atrac;

internal sealed class Atrac9Decoder : Decoder
{
    private enum BlockType { Single, Pair, Lfe }

    private sealed class Channel
    {
        public int BandExt, Units;
        public readonly int[] ExtData = new int[4], Scale = new int[31], ScalePrev = new int[31];
        public readonly int[] Coarse = new int[30], Fine = new int[30], Mask = new int[30], Codebook = new int[30];
        public readonly int[] QCoarse = new int[256], QFine = new int[256];
        public readonly float[] Coeffs = new float[256], Overlap = new float[128];
    }

    private sealed class Block
    {
        public BlockType Type;
        public readonly int[] Planes = new int[2];
        public readonly Channel[] Channels = [new(), new()];
        public int BandCount, Units, UnitsPrev, StereoUnit, ExtUnit, GradMode, GradBoundary, Base;
        public bool HasExt, HasExtData, Reusable;
        public readonly int[] Gradient = new int[31], Signs = new int[30];
    }

    private static readonly (string Layout, string Types)[] s_layouts = [("mono", "S"), ("stereo", "SS"), ("stereo", "P"), ("5.1(side)", "PSLP"), ("7.1", "PSLPP"), ("quad", "PP")];
    private static readonly Vlc?[] s_sfUnsigned = new Vlc?[8], s_sfSigned = new Vlc?[8], s_coeff = new Vlc?[2 * 8 * 4];

    private readonly Block[] _blocks;
    private readonly Lfg _lfg = new(0xFBADF00D);
    private readonly int _log2, _avgSize, _frames, _rateIndex;
    private readonly byte[] _curve = new byte[48 * 48];
    private readonly Mdct _mdct;
    private readonly float[] _window = new float[256], _temp = new float[256];

    static Atrac9Decoder()
    {
        int pos = 0;
        for (int i = 1; i < 7; i++) s_sfUnsigned[i] = Make(At9SfbATab, ref pos, At9HuffmanSfUnsigned[i * 4], 8, 0);
        pos = 0;
        for (int i = 2; i < 6; i++) s_sfSigned[i] = Make(At9SfbBTab, ref pos, At9HuffmanSfSigned[i * 4], 8, -16);
        pos = 0;
        for (int i = 0; i < 2; i++)
            for (int j = 2; j < 8; j++)
                for (int k = i; k < 4; k++)
                {
                    int n = (i * 8 + j) * 4 + k;
                    s_coeff[n] = Make(At9CoeffsTab, ref pos, At9HuffmanCoeffs[n * 4], 9, 0);
                }
    }

    private static Vlc Make(ReadOnlySpan<byte> tab, ref int pos, int n, int bits, int offset)
    {
        var len = new sbyte[n];
        var sym = new int[n];
        for (int i = 0; i < n; i++, pos += 2) (sym[i], len[i]) = (tab[pos], (sbyte)tab[pos + 1]);
        return Vlc.FromLengths(bits, len, sym, offset);
    }

    public Atrac9Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (Par.BlockAlign <= 0) throw SharpFFException.InvalidData("Invalid block align");
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length != 12) throw SharpFFException.InvalidData("Invalid extradata length!");
        int version = BinaryPrimitives.ReadInt32LittleEndian(x);
        if (version > 2) throw SharpFFException.InvalidData($"Unsupported version ({version})!");
        var gb = new BitReader(x[4..]);
        if (gb.Read(8) != 0xFE) throw SharpFFException.InvalidData("Incorrect magic byte!");
        _rateIndex = (int)gb.Read(4);
        Par.SampleRate = At9TabSamplerates[_rateIndex];
        int config = (int)gb.Read(3);
        if (config > 5) throw SharpFFException.InvalidData("Incorrect block config!");
        if (gb.ReadBit()) throw SharpFFException.InvalidData("Incorrect verification bit!");
        _avgSize = (int)gb.Read(11) + 1;
        int super = (int)gb.Read(2);
        if ((super & 1) != 0) throw SharpFFException.InvalidData("Invalid superframe index!");
        _frames = 1 << super;
        _log2 = At9TabSriFrameLog2[_rateIndex];
        ChannelLayout.TryParse(s_layouts[config].Layout, out Par.ChannelLayout);
        Par.SampleFormat = SampleFormat.FltP;
        string types = s_layouts[config].Types;
        _blocks = new Block[types.Length];
        for (int i = 0, plane = 0; i < types.Length; i++)
        {
            var b = _blocks[i] = new Block { Type = types[i] switch { 'P' => BlockType.Pair, 'L' => BlockType.Lfe, _ => BlockType.Single } };
            b.Planes[0] = plane++;
            if (b.Type == BlockType.Pair) b.Planes[1] = plane++;
        }
        int size = 1 << _log2;
        _mdct = new(size, true, 1f / 32768f);
        for (int i = 0; i < size; i++)
        {
            float s = (i + 0.5f) / size, e = (size - i - 0.5f) / size;
            float sc = MathF.Sin((float)(s * Math.PI - Math.PI / 2)) * 0.5f + 0.5f, ec = MathF.Sin((float)(e * Math.PI - Math.PI / 2)) * 0.5f + 0.5f;
            _window[i] = sc / (sc * sc + ec * ec);
        }
        for (int i = 1; i <= 48; i++)
            for (int j = 0; j < i; j++) _curve[(i - 1) * 48 + j] = At9TabBDist[j * 48 / i];
    }

    /// <summary>Bytes read by the last successful frame; lets the tests cut blocks out of random data.</summary>
    internal int BytesRead { get; private set; }

    private static SharpFFException Bad(string m) => SharpFFException.InvalidData(m);

    // ---- Side information ----

    private void ParseGradient(Block b, ref BitReader gb)
    {
        int r0, r1 = 31, v0, v1 = 31;
        b.GradMode = (int)gb.Read(2);
        if (b.GradMode != 0)
        {
            r0 = (int)gb.Read(5);
            v0 = (int)gb.Read(5);
        }
        else
        {
            r0 = (int)gb.Read(6);
            r1 = (int)gb.Read(6) + 1;
            v0 = (int)gb.Read(5);
            v1 = (int)gb.Read(5);
        }
        b.GradBoundary = (int)gb.Read(4);
        if (r0 >= r1 || r1 > 31 || b.GradBoundary > b.Units) throw Bad("invalid gradient");
        int values = v1 - v0, sign = values < 0 ? -1 : 1, start = v0 + sign;
        float scale = (Math.Abs(values) - 1) / 31.0f;
        var curve = _curve.AsSpan((r1 - r0 - 1) * 48, 48);
        for (int i = 0; i <= b.Units; i++) b.Gradient[i] = i >= r0 ? v1 : v0;
        for (int i = r0; i < r1; i++) b.Gradient[i] = start + sign * (int)(scale * curve[i - r0]);
    }

    private static void Precision(Block b, Channel c)
    {
        int[] sf = c.Scale, pc = c.Coarse, mask = c.Mask;
        int n = b.Units;
        Array.Clear(mask);
        for (int i = 1; i < n; i++)
        {
            int delta = Math.Abs(sf[i] - sf[i - 1]) - 1;
            if (delta > 0) mask[i - (sf[i - 1] > sf[i] ? 1 : 0)] += Math.Min(delta, 5);
        }
        for (int i = 0; i < n; i++)
        {
            int p = sf[i] - b.Gradient[i];
            if (b.GradMode != 0)
            {
                p += mask[i];
                if (p >= 0) p = b.GradMode switch { 1 => p >> 1, 2 => 3 * p >> 3, _ => p >> 2 };
            }
            p = Math.Max(p, 1);
            if (i < b.GradBoundary) p++;
            c.Fine[i] = p > 15 ? Math.Min(p, 30) - 15 : 0;
            pc[i] = Math.Min(p, 15);
        }
    }

    private static void ParseBandExt(Block b, ref BitReader gb, int stereo)
    {
        int ext = 0;
        if (b.HasExt)
        {
            if (b.Units is < 13 or > 20) throw Bad("invalid band extension");
            ext = At9TabBandExtGroup[(b.Units - 13) * 3 + 2];
            if (stereo != 0)
            {
                int v = (int)gb.Read(2);
                b.Channels[1].BandExt = ext > 2 ? v : 4;
            }
            else gb.Skip(1);
        }
        b.HasExtData = gb.ReadBit();
        if (!b.HasExtData) return;
        if (!b.HasExt)
        {
            gb.Skip(2);
            gb.Skip((int)gb.Read(5));
            return;
        }
        int m = (int)gb.Read(2);
        b.Channels[0].BandExt = ext > 2 ? m : 4;
        bool read = gb.Read(5) != 0;
        for (int i = 0; i <= stereo; i++)
        {
            var c = b.Channels[i];
            int count = At9TabBandExtCnt[c.BandExt * 6 + ext];
            for (int j = 0; j < count; j++)
            {
                int len = At9TabBandExtLengths[(c.BandExt * 6 + ext) * 4 + j];
                c.ExtData[j] = read ? (int)gb.Read(len) : Math.Clamp(c.ExtData[j], 0, (1 << len) - 1);
            }
        }
    }

    private static void ReadScaleFactors(Block b, Channel c, ref BitReader gb, int ch, bool first)
    {
        int raw = (int)gb.Read(2), mode = ch == 0 || raw == 0 ? raw : raw + 1, n = b.ExtUnit;
        int[] sf = c.Scale;
        Array.Clear(sf);
        if (first && (mode == 4 || mode == 3 && ch == 0)) throw Bad("Invalid scalefactor coding mode!");
        switch (mode)
        {
            case 0:
            {
                var w = At9TabSfWeights.Slice((int)gb.Read(3) * 32, 32);
                int start = (int)gb.Read(5), len = (int)gb.Read(2) + 3;
                Deltas(ref gb, sf, len, n);
                for (int i = 0; i < n; i++) sf[i] += start - w[i];
                break;
            }
            case 1:
            {
                int len = (int)gb.Read(2) + 2, start = len < 5 ? (int)gb.Read(5) : 0;
                for (int i = 0; i < n; i++) sf[i] = start + (int)gb.Read(len);
                break;
            }
            case 2 or 4:
            {
                bool other = mode != 4 && ch != 0;
                int[] from = other ? b.Channels[0].Scale : c.ScalePrev;
                int len = (int)gb.Read(2) + 2, count = Math.Min(n, other ? n : b.UnitsPrev);
                var v = s_sfSigned[len]!;
                for (int i = 0; i < count; i++) sf[i] = from[i] + gb.ReadVlc(v);
                for (int i = count; i < n; i++) sf[i] = (int)gb.Read(5);
                break;
            }
            default:
            {
                int[] from = ch != 0 ? b.Channels[0].Scale : c.ScalePrev;
                int start = (int)gb.Read(5) - 16, len = (int)gb.Read(2) + 1, count = Math.Min(n, ch != 0 ? n : b.UnitsPrev);
                Deltas(ref gb, sf, len, count);
                for (int i = 0; i < count; i++) sf[i] += start + from[i];
                for (int i = count; i < n; i++) sf[i] = (int)gb.Read(5);
                break;
            }
        }
        for (int i = 0; i < n; i++)
            if (sf[i] is < 0 or > 31) throw Bad("invalid scalefactor");
        sf.CopyTo(c.ScalePrev, 0);

        static void Deltas(ref BitReader gb, int[] sf, int len, int n)
        {
            var v = s_sfUnsigned[len]!;
            sf[0] = (int)gb.Read(len);
            for (int i = 1; i < n; i++) sf[i] = (sf[i - 1] + gb.ReadVlc(v)) & ((1 << len) - 1);
        }
    }

    private void CodebookIndexes(Channel c)
    {
        int[] sf = c.Scale, set = c.Codebook;
        int n = c.Units, avg = 0;
        Array.Clear(set);
        if (n <= 1 || _rateIndex > 7) return;
        int last = sf[n];
        sf[n] = sf[n - 1];
        if (n > 12)
        {
            for (int i = 0; i < 12; i++) avg += sf[i];
            avg = (avg + 6) / 12;
        }
        for (int i = 8; i < n; i++)
            if (sf[i] - Math.Min(sf[i - 1], sf[i + 1]) >= 3 || 2 * sf[i] - sf[i - 1] - sf[i + 1] >= 3) set[i] = 1;
        for (int i = 12; i < n; i++)
            if (set[i] == 0 && sf[i] - Math.Min(sf[i + 1], sf[i - 1]) >= 2 && sf[i] >= avg - (At9QUnitToCoeffCnt[i] == 16 ? 1 : 0)) set[i] = 1;
        sf[n] = last;
    }

    // ---- Coefficients ----

    private void ReadCoefficients(Channel c, ref BitReader reader)
    {
        var gb = reader;
        int max = _rateIndex > 7 ? 1 : 7;
        Array.Clear(c.QCoarse);
        for (int i = 0; i < c.Units; i++)
        {
            var o = c.QCoarse.AsSpan(At9QUnitToCoeffIdx[i], At9QUnitToCoeffCnt[i]);
            int prec = c.Coarse[i] + 1;
            if (prec > max)
            {
                for (int j = 0; j < o.Length; j++) o[j] = gb.ReadSigned(prec);
                continue;
            }
            int n = (c.Codebook[i] * 8 + prec) * 4 + At9QUnitToCodebookidx[i];
            var vlc = s_coeff[n]!;
            int count = At9HuffmanCoeffs[n * 4 + 1], bits = At9HuffmanCoeffs[n * 4 + 3], sh = 32 - bits;
            for (int j = 0; j + count <= o.Length; j += count)
            {
                int val = gb.ReadVlc(vlc) & 0xFFFF;
                for (int k = 0; k < count; k++, val >>= bits) o[j + k] = val << sh >> sh;
            }
        }
        Array.Clear(c.QFine);
        for (int i = 0; i < c.Units; i++)
            if (c.Fine[i] > 0)
                foreach (ref int q in c.QFine.AsSpan(At9QUnitToCoeffIdx[i], At9QUnitToCoeffCnt[i])) q = gb.ReadSigned(c.Fine[i] + 1);
        reader = gb;
    }

    private static void Dequantize(Channel c)
    {
        Array.Clear(c.Coeffs);
        for (int i = 0; i < c.Units; i++)
        {
            int start = At9QUnitToCoeffIdx[i], end = At9QUnitToCoeffIdx[i + 1];
            float qc = At9QuantStepCoarse[c.Coarse[i]], qf = At9QuantStepFine[c.Fine[i]];
            for (int j = start; j < end; j++) c.Coeffs[j] = c.QCoarse[j] * qc + c.QFine[j] * qf;
        }
    }

    private static void IntensityStereo(Block b)
    {
        float[] src = b.Channels[b.Base].Coeffs, dst = b.Channels[1 - b.Base].Coeffs;
        for (int i = b.StereoUnit; i < b.Units; i++)
            for (int j = At9QUnitToCoeffIdx[i]; j < At9QUnitToCoeffIdx[i + 1]; j++) dst[j] = b.Signs[i] * src[j];
    }

    private static void ApplyScale(Block b, int stereo)
    {
        for (int i = 0; i <= stereo; i++)
        {
            var c = b.Channels[i];
            for (int j = 0; j < b.Units; j++)
            {
                float scale = At9ScalefactorC[c.Scale[j]];
                foreach (ref float v in c.Coeffs.AsSpan(At9QUnitToCoeffIdx[j], At9QUnitToCoeffCnt[j])) v *= scale;
            }
        }
    }

    // ---- Band extension ----

    private void Noise(Span<float> o)
    {
        float max = 0f;
        for (int i = 0; i + 1 < o.Length; i += 2)
        {
            double x1, x2, w; // av_bmg_get
            do
            {
                x1 = 2.0 / uint.MaxValue * _lfg.Next() - 1.0;
                x2 = 2.0 / uint.MaxValue * _lfg.Next() - 1.0;
                w = x1 * x1 + x2 * x2;
            }
            while (w >= 1.0);
            w = Math.Sqrt(-2.0 * Math.Log(w) / w);
            x1 *= w;
            x2 *= w;
            o[i] = (float)x1;
            o[i + 1] = (float)x2;
            double m = Math.Abs(x1) > Math.Abs(x2) ? Math.Abs(x1) : Math.Abs(x2);
            max = (float)(m > max ? m : max);
        }
        for (int i = 0; i < o.Length; i++) o[i] /= max;
    }

    private void BandExtension(Block b, int stereo)
    {
        int group = (b.Units - 13) * 3, u0 = b.Units, u1 = At9TabBandExtGroup[group], u2 = At9TabBandExtGroup[group + 1], u3 = Math.Max(u2, 22);
        ReadOnlySpan<int> idx = At9QUnitToCoeffIdx;
        ReadOnlySpan<int> bins = [idx[u0], idx[u1], idx[u2], idx[u3]];
        Span<float> sf = stackalloc float[16];
        for (int ch = 0; ch <= stereo; ch++)
        {
            var c = b.Channels[ch];
            float[] x = c.Coeffs;
            int[] d = c.ExtData;
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < bins[i + 1] - bins[i]; j++) x[bins[i] + j] = x[bins[i] - j - 1];
            sf.Clear();
            switch (c.BandExt)
            {
                case 0:
                {
                    int kind = At9TabBandExtGroup[group + 2] - 3;
                    ReadOnlySpan<byte> from = kind == 2 ? [0, 1, 1] : [0, 0, 1, 2, 3];
                    for (int i = 0; i < from.Length; i++) sf[i] = At9BandExtScalesM0[(kind * 5 + i) * 32 + d[from[i]]];
                    sf[u3 - u0 - 1] = At9ScalefactorC[c.Scale[u0]];
                    Noise(x.AsSpan(idx[u3 - 1], At9QUnitToCoeffCnt[u3 - 1]));
                    ScaleUnits(x, sf, u0, u3);
                    break;
                }
                case 1:
                    for (int i = u0; i < u3; i++) sf[i - u0] = At9ScalefactorC[c.Scale[i]];
                    Noise(x.AsSpan(bins[0], bins[3] - bins[0]));
                    ScaleUnits(x, sf, u0, u3);
                    break;
                case 2:
                    for (int i = 0; i < 2; i++)
                        for (int j = bins[i]; j < bins[i + 1]; j++) x[j] *= At9BandExtScalesM2[d[i]];
                    break;
                case 3:
                {
                    float scale = At9BandExtScalesM3[d[0] * 2], rate = (float)Math.Pow(2, At9BandExtScalesM3[d[1] * 2 + 1]);
                    for (int i = bins[0]; i < bins[3]; i++)
                    {
                        scale *= rate;
                        x[i] *= scale;
                    }
                    break;
                }
                default:
                {
                    float m = At9BandExtScalesM4[d[0]];
                    ReadOnlySpan<float> g = [0.7079468f * m, 0.5011902f * m, 0.3548279f * m];
                    for (int i = 0; i < 3; i++)
                        for (int j = bins[i]; j < bins[i + 1]; j++) x[j] *= g[i];
                    break;
                }
            }
        }

        static void ScaleUnits(float[] x, ReadOnlySpan<float> sf, int from, int to)
        {
            for (int i = from; i < to; i++)
                foreach (ref float v in x.AsSpan(At9QUnitToCoeffIdx[i], At9QUnitToCoeffCnt[i])) v *= sf[i - from];
        }
    }

    // ---- Blocks and frames ----

    private void ParseLfe(Block b, ref BitReader gb, bool reuse)
    {
        var c = b.Channels[0];
        int precision = reuse ? 8 : 4;
        c.Units = b.Units = 2;
        Array.Clear(c.Scale);
        Array.Clear(c.QFine);
        Array.Clear(c.QCoarse);
        for (int i = 0; i < 2; i++)
        {
            c.Scale[i] = (int)gb.Read(5);
            c.Coarse[i] = precision;
            c.Fine[i] = 0;
        }
        for (int j = 0; j < At9QUnitToCoeffIdx[2]; j++) c.QCoarse[j] = (int)gb.Read(precision + 1);
        Dequantize(c);
        ApplyScale(b, 0);
    }

    private void ParseParameters(Block b, ref BitReader gb, bool stereo)
    {
        int min = _rateIndex > 7 ? 1 : 3;
        b.Reusable = false;
        b.BandCount = (int)gb.Read(4) + min;
        b.Units = b.ExtUnit = b.StereoUnit = At9TabBandQUnitMap[b.BandCount];
        if (b.BandCount > At9TabSriMaxBands[_rateIndex]) throw Bad($"Invalid band count {b.BandCount}!");
        if (stereo)
        {
            int band = (int)gb.Read(4) + min;
            if (band > b.BandCount) throw Bad($"Invalid stereo band {band}!");
            b.StereoUnit = At9TabBandQUnitMap[band];
        }
        b.HasExt = gb.ReadBit();
        if (b.HasExt)
        {
            int band = (int)gb.Read(4) + min;
            if (band < b.BandCount) throw Bad($"Invalid extension band {band}!");
            b.ExtUnit = At9TabBandQUnitMap[band];
        }
        b.Reusable = true;
    }

    private void DecodeBlock(ref BitReader gb, Block b, Frame f, int frame)
    {
        bool first = !gb.ReadBit(), reuse = gb.ReadBit();
        int stereo = b.Type == BlockType.Pair ? 1 : 0;
        if (b.Type == BlockType.Lfe) ParseLfe(b, ref gb, reuse);
        else
        {
            if (first && reuse) throw Bad("Invalid block flags!");
            if (!reuse) ParseParameters(b, ref gb, stereo != 0);
            if (!b.Reusable) throw Bad("invalid block reused!");
            ParseGradient(b, ref gb);
            b.Base = 0;
            if (stereo != 0)
            {
                b.Base = gb.ReadBit1();
                if (gb.ReadBit())
                    for (int i = b.StereoUnit; i < b.Units; i++) b.Signs[i] = 1 - 2 * gb.ReadBit1();
                else Array.Fill(b.Signs, 1);
            }
            ParseBandExt(b, ref gb, stereo);
            for (int i = 0; i <= stereo; i++)
            {
                var c = b.Channels[i];
                c.Units = i == b.Base ? b.Units : b.StereoUnit;
                ReadScaleFactors(b, c, ref gb, i, first);
                Precision(b, c);
                CodebookIndexes(c);
                ReadCoefficients(c, ref gb);
                Dequantize(c);
            }
            b.UnitsPrev = b.HasExt ? b.ExtUnit : b.Units;
            if (stereo != 0) IntensityStereo(b);
            ApplyScale(b, stereo);
            if (b.HasExt && b.HasExtData) BandExtension(b, stereo);
        }
        int size = 1 << _log2;
        Span<float> o = stackalloc float[256];
        o = o[..size];
        for (int i = 0; i <= stereo; i++)
        {
            var c = b.Channels[i];
            _mdct.Transform(c.Coeffs.AsSpan(0, size), _temp.AsSpan(0, size));
            FloatDsp.MulWindow(o, c.Overlap, _temp, _window, size / 2);
            _temp.AsSpan(size / 2, size / 2).CopyTo(c.Overlap);
            Bytes.Write(o, f.AudioData(b.Planes[i])[(frame * size * 4)..]);
        }
    }

    protected override void Decode(Packet packet)
    {
        var data = (ReadOnlySpan<byte>)packet.Data;
        for (bool start = true; data.Length > 0; start = false)
        {
            int frames = Math.Min(data.Length / _avgSize, _frames);
            if (frames == 0) throw SharpFFException.InvalidArgument("ATRAC9 packet too small");
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, frames << _log2, Par.SampleRate);
            var gb = new BitReader(data);
            try
            {
                for (int i = 0; i < frames; i++)
                    foreach (var b in _blocks)
                    {
                        DecodeBlock(ref gb, b, f, i);
                        gb.AlignToByte();
                    }
            }
            catch (SharpFFException)
            {
                Recycle(f);
                throw;
            }
            BytesRead = gb.Position >> 3;
            data = data[Math.Min(frames < _frames ? gb.Position >> 3 : Par.BlockAlign, data.Length)..];
            MoreInPacket = data.Length > 0;
            SetTiming(f, packet);
            if (!start) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            Output(f);
        }
    }

    protected override void ResetState()
    {
        foreach (var b in _blocks)
            foreach (var c in b.Channels) Array.Clear(c.Overlap);
    }
}
