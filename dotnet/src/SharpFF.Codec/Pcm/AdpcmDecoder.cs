// Port of libavcodec/adpcm.c (LGPL-2.1-or-later): the variants found in WAV, MOV, CAF, AIFF, AVI and Flash files. Those of games are in AdpcmDecoder.Games.cs.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

public sealed partial class AdpcmDecoder : Decoder
{
    /// <summary>ADPCMChannelStatus; State is the step index scaled for <see cref="ImaTable"/>.</summary>
    private struct Status
    {
        public int Predictor, State, Step, Coeff1, Coeff2, Delta, Sample1, Sample2;
    }

    private readonly CodecId _id;
    private readonly bool _planar;
    private readonly int _channels, _bits;
    private readonly ImaTable _table;
    private readonly Status[] _status;
    private short[] _samples = [];

    public AdpcmDecoder(CodecParameters par, CodecOptions o, CodecId id) : base(par, o)
    {
        _id = id;
        _channels = Par.ChannelLayout.Channels;
        if (_channels < (id == CodecId.Adpcm_dtk ? 2 : 1) || _channels > (id is CodecId.Adpcm_ms or CodecId.Adpcm_afc ? 6 : 2)) throw SharpFFException.InvalidArgument("Invalid number of channels");
        _bits = Par.BitsPerCodedSample;
        if (id == CodecId.Adpcm_ima_wav && _bits is < 2 or > 5 || id == CodecId.Adpcm_ima_xbox && _bits != 4) throw SharpFFException.InvalidData("invalid bits per coded sample");
        _planar = id is CodecId.Adpcm_ima_qt or CodecId.Adpcm_ima_wav or CodecId.Adpcm_ima_xbox or CodecId.Adpcm_aica
            or CodecId.Adpcm_ima_cunning or CodecId.Adpcm_afc or CodecId.Adpcm_dtk
            || id == CodecId.Adpcm_ms && _channels > 2 || id == CodecId.Adpcm_ima_ws && VqaVersion == 3;
        Par.SampleFormat = _planar ? SampleFormat.S16P : SampleFormat.S16;
        _table = id switch
        {
            CodecId.Adpcm_ima_wav => ImaTable.For(_bits),
            CodecId.Adpcm_ima_qt or CodecId.Adpcm_ima_ssi or CodecId.Adpcm_ima_apm => ImaTable.Bits4,
            CodecId.Adpcm_ima_escape or CodecId.Adpcm_ima_alp => ImaTable.Plain,
            CodecId.Adpcm_ima_cunning => ImaTable.Cunning,
            CodecId.Adpcm_ima_oki => ImaTable.Oki,
            _ => ImaTable.Multiply,
        };
        _status = new Status[_channels > 2 ? _channels : 2];
        ResetState();
    }

    protected override void ResetState()
    {
        Array.Clear(_status);
        if (_id == CodecId.Adpcm_ct) _status[0].Step = _status[1].Step = 511;
        ResetGameState();
    }

    private int BlockLimit(int size) => Par.BlockAlign > 0 ? Math.Min(size, Par.BlockAlign) : size;

    /// <summary>get_nb_samples.</summary>
    private int CountSamples(ReadOnlySpan<byte> b)
    {
        int size = b.Length, ch = _channels;
        if (size > int.MaxValue / 14) return 0;
        switch (_id)
        {
            case CodecId.Adpcm_ima_qt: return size < 34 * ch ? 0 : 64;
            case CodecId.Adpcm_ima_dk3: return (BlockLimit(size) - 16) * 2 / 3 * 4 / ch;
            case CodecId.Adpcm_ima_dk4:
                size = BlockLimit(size);
                return size < 4 * ch ? 0 : 1 + (size - 4 * ch) * 2 / ch;
            case CodecId.Adpcm_ima_wav or CodecId.Adpcm_ima_xbox:
                size = BlockLimit(size);
                return size < 4 * ch ? 0 : 1 + (size - 4 * ch) / (BlockBytes * ch) * BlockSamples;
            case CodecId.Adpcm_ms:
                size = BlockLimit(size);
                return size < 7 * ch ? 0 : (size - 6 * ch) * 2 / ch;
            case CodecId.Adpcm_swf:
                int bits = size * 8 - 2, nbits = (b[0] >> 6) + 2, header = 22 * ch, block = header + nbits * ch * 4095, blocks = bits / block, left = bits - blocks * block;
                return blocks * 4096 + (left >= header ? 1 + (left - header) / (nbits * ch) : 0);
            case CodecId.Adpcm_sbpro_2: return CountSoundBlaster(size, 4);
            case CodecId.Adpcm_sbpro_3: return CountSoundBlaster(size, 3);
            case CodecId.Adpcm_sbpro_4: return CountSoundBlaster(size, 2);
            case CodecId.Adpcm_afc: return size / (9 * ch) * 16;
            case CodecId.Adpcm_dtk: return size / (16 * ch) * 28;
            default: return size * 2 / ch;
        }
    }

    private int BlockBytes => _bits switch { 3 => 12, 5 => 20, _ => 4 };
    private int BlockSamples => _bits switch { 2 => 16, 4 => 8, _ => 32 };

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        for (bool first = true; !data.IsEmpty; first = false)
        {
            int n = CountSamples(data);
            if (n <= 0) throw SharpFFException.InvalidData("invalid number of samples in packet");
            int total = checked(n * _channels);
            if (_samples.Length < total) _samples = new short[total];
            int used = DecodeBlock(data, _samples.AsSpan(0, total), n);
            if (used == 0) throw SharpFFException.InvalidData("Nothing consumed");
            data = data[Math.Min(used, data.Length)..];
            int count = _id == CodecId.Adpcm_ima_xbox ? n - 1 : n;
            if (count == 0) continue;
            var f = NewFrame();
            f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, count, Par.SampleRate);
            int perPlane = _planar ? count : total;
            for (int p = 0; p < f.PlaneCount; p++) Bytes.Write(_samples.AsSpan(p * n, perPlane), f.AudioData(p));
            SetTiming(f, pkt);
            if (!first) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            f.IsKey = true;
            MoreInPacket = !data.IsEmpty;
            Output(f);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clip16(int v) => Math.Clamp(v, short.MinValue, short.MaxValue);

    private static void SetIndex(ref Status s, int index)
    {
        if ((uint)index > 88) throw SharpFFException.InvalidData($"step_index = {index}");
        s.State = index << ImaTable.Shift;
    }

    private static short S16(ReadOnlySpan<byte> b, int pos) => BinaryPrimitives.ReadInt16LittleEndian(b[pos..]);

    /// <summary>Decodes one block and returns the number of bytes used.</summary>
    private int DecodeBlock(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        int ch = _channels, st = ch - 1, pairs = n >> 1;
        var status = _status;
        switch (_id)
        {
            case CodecId.Adpcm_ima_qt:
                // chunks of 34 bytes (64 samples) per channel
                for (int c = 0; c < ch; c++)
                {
                    ref var s = ref status[c];
                    var chunk = b.Slice(34 * c, 34);
                    int predictor = BinaryPrimitives.ReadInt16BigEndian(chunk), index = predictor & 0x7F;
                    predictor &= ~0x7F;
                    if (s.State != index << ImaTable.Shift || Math.Abs(predictor - s.Predictor) > 0x7F)
                    {
                        s.Predictor = predictor;
                        SetIndex(ref s, index);
                    }
                    ImaLowFirst(ref s, _table, chunk[2..], d.Slice(64 * c, 64));
                }
                return 34 * ch;
            case CodecId.Adpcm_ima_wav or CodecId.Adpcm_ima_xbox:
                for (int c = 0; c < ch; c++)
                {
                    status[c].Predictor = d[c * n] = S16(b, c * 4);
                    SetIndex(ref status[c], _id == CodecId.Adpcm_ima_wav ? b[c * 4 + 2] : S16(b, c * 4 + 2));
                }
                if (_bits != 4) return ImaBits(b, d, n);
                int used = 4 * ch;
                if (ch == 1)
                {
                    ImaLowFirst(ref status[0], _table, b.Slice(4, pairs), d[1..]);
                    return used + pairs;
                }
                for (int i = 1; i < n; i += 8, used += 8)
                {
                    ImaLowFirst(ref status[0], _table, b.Slice(used, 4), d.Slice(i, 8));
                    ImaLowFirst(ref status[1], _table, b.Slice(used + 4, 4), d.Slice(n + i, 8));
                }
                return used;
            case CodecId.Adpcm_ima_dk4:
                for (int c = 0; c < ch; c++)
                {
                    status[c].Predictor = d[c] = S16(b, c * 4);
                    SetIndex(ref status[c], S16(b, c * 4 + 2));
                }
                return 4 * ch + ImaHighFirst(b.Slice(4 * ch, (n - 1) * ch / 2), d[ch..], 0);
            case CodecId.Adpcm_ima_oki: return ImaHighFirst(b[..(n * ch / 2)], d, 4);
            case CodecId.Adpcm_ima_apc or CodecId.Adpcm_ima_ssi or CodecId.Adpcm_ima_escape: return ImaHighFirst(b[..(n * ch / 2)], d, 0);
            case CodecId.Adpcm_ima_apm or CodecId.Adpcm_ima_alp: return ImaBytePerChannel(b, d, n, highFirst: true);
            case CodecId.Adpcm_ima_ws:
                if (_planar) ImaPlanes(b, d, n);
                else ImaBytePerChannel(b, d, n, highFirst: false);
                return b.Length;
            case CodecId.Adpcm_ima_cunning: return ImaPlanes(b, d, n);
            case CodecId.Adpcm_sbpro_2 or CodecId.Adpcm_sbpro_3 or CodecId.Adpcm_sbpro_4: return DecodeSoundBlaster(b, d, n);
            case CodecId.Adpcm_afc: return DecodeAfc(b, d, n);
            case CodecId.Adpcm_dtk: return DecodeDtk(b, d, n);
            case CodecId.Adpcm_ima_dk3: return DecodeDk3(b, d);
            case CodecId.Adpcm_ms: return ch > 2 ? MsPlanar(b, d, n) : MsInterleaved(b, d);
            case CodecId.Adpcm_ct:
                b = b[..(n * ch / 2)];
                for (int i = 0; i < b.Length; i++)
                {
                    d[2 * i] = Creative(ref status[0], b[i] >> 4);
                    d[2 * i + 1] = Creative(ref status[st], b[i] & 15);
                }
                return b.Length;
            case CodecId.Adpcm_yamaha:
                b = b[..(n * ch / 2)];
                if (ch == 1) Yamaha(ref status[0], b, d);
                else
                {
                    var (s0, s1) = (status[0], status[1]);
                    for (int i = 0; i < b.Length; i++)
                    {
                        d[2 * i] = Yamaha(ref s0, b[i] & 15);
                        d[2 * i + 1] = Yamaha(ref s1, b[i] >> 4);
                    }
                    (status[0], status[1]) = (s0, s1);
                }
                return b.Length;
            case CodecId.Adpcm_aica:
                for (int c = 0; c < ch; c++)
                {
                    Yamaha(ref status[c], b.Slice(c * pairs, pairs), d.Slice(c * n, n));
                    if ((n & 1) != 0) d[c * n + n - 1] = 0;
                }
                return pairs * ch;
            case CodecId.Adpcm_swf: return Swf(b, d);
            default: throw SharpFFException.NotSupported(_id.ToString());
        }
    }

    /// <summary>Two codes per byte of one channel, low nibble first.</summary>
    private static void ImaLowFirst(ref Status s, ImaTable table, ReadOnlySpan<byte> b, Span<short> d)
    {
        int[] diff = table.Diff;
        short[] next = table.Next;
        int p = s.Predictor, state = s.State;
        d = d[..(b.Length * 2)];
        for (int i = 0; i < b.Length; i++)
        {
            int v = b[i], e = (state | v & 15) & ImaTable.Mask, j = 2 * i;
            p = Clip16(p + diff[e]);
            state = next[e];
            d[j] = (short)p;
            e = (state | v >> 4) & ImaTable.Mask;
            p = Clip16(p + diff[e]);
            state = next[e];
            d[j + 1] = (short)p;
        }
        (s.Predictor, s.State) = (p, state);
    }

    /// <summary>Interleaved output, high nibble first; <paramref name="shift"/> scales the 12 bit output of OKI, else 0.</summary>
    private int ImaHighFirst(ReadOnlySpan<byte> b, Span<short> d, int shift)
    {
        int[] diff = _table.Diff;
        short[] next = _table.Next;
        int max = short.MaxValue >> shift, p0 = _status[0].Predictor, state0 = _status[0].State;
        d = d[..(b.Length * 2)];
        if (_channels == 1)
        {
            for (int i = 0; i < b.Length; i++)
            {
                int v = b[i], e = (state0 | v >> 4) & ImaTable.Mask, j = 2 * i;
                p0 = Math.Clamp(p0 + diff[e], ~max, max);
                state0 = next[e];
                d[j] = (short)(p0 << shift);
                e = (state0 | v & 15) & ImaTable.Mask;
                p0 = Math.Clamp(p0 + diff[e], ~max, max);
                state0 = next[e];
                d[j + 1] = (short)(p0 << shift);
            }
        }
        else
        {
            int p1 = _status[1].Predictor, state1 = _status[1].State;
            for (int i = 0; i < b.Length; i++)
            {
                int v = b[i], e0 = (state0 | v >> 4) & ImaTable.Mask, e1 = (state1 | v & 15) & ImaTable.Mask, j = 2 * i;
                p0 = Math.Clamp(p0 + diff[e0], ~max, max);
                p1 = Math.Clamp(p1 + diff[e1], ~max, max);
                state0 = next[e0];
                state1 = next[e1];
                d[j] = (short)(p0 << shift);
                d[j + 1] = (short)(p1 << shift);
            }
            (_status[1].Predictor, _status[1].State) = (p1, state1);
        }
        (_status[0].Predictor, _status[0].State) = (p0, state0);
        return b.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Ima(ref Status s, ImaTable t, int code, int max = short.MaxValue)
    {
        int e = (s.State | code) & ImaTable.Mask;
        s.State = t.Next[e];
        return s.Predictor = Math.Clamp(s.Predictor + t.Diff[e], ~max, max);
    }

    /// <summary>IMA WAV with 2, 3 or 5 bits: little-endian codes in words interleaved per channel.</summary>
    private int ImaBits(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        int ch = _channels, bits = _bits, words = BlockBytes / 4, perBlock = BlockSamples, mask = (1 << bits) - 1;
        for (int block = 0, pos = 4 * ch; block < (n - 1) / perBlock; block++, pos += words * 4 * ch)
            for (int c = 0; c < ch; c++)
            {
                ref var s = ref _status[c];
                ulong cache = 0;
                int have = 0, w = pos + 4 * c, o = c * n + 1 + block * perBlock;
                for (int m = 0; m < perBlock; m++)
                {
                    if (have < bits)
                    {
                        cache |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(b[w..]) << have;
                        have += 32;
                        w += 4 * ch;
                    }
                    d[o + m] = (short)Ima(ref s, _table, (int)cache & mask);
                    cache >>= bits;
                    have -= bits;
                }
            }
        return Par.BlockAlign < 4 * ch ? b.Length : Par.BlockAlign;
    }

    private int DecodeDk3(ReadOnlySpan<byte> b, Span<short> d)
    {
        ref var sum = ref _status[0];
        ref var diff = ref _status[1];
        (sum.Predictor, diff.Predictor) = (S16(b, 10), S16(b, 12));
        if (b[14] > 88 || b[15] > 88) throw SharpFFException.InvalidData($"step_index = {b[14]}/{b[15]}");
        SetIndex(ref sum, b[14]);
        SetIndex(ref diff, b[15]);
        int nibble = 32;
        for (int i = 0; i + 4 <= d.Length; i += 4)
        {
            Ima(ref sum, _table, Next(b));
            Ima(ref diff, _table, Next(b));
            d[i] = (short)(sum.Predictor + diff.Predictor);
            d[i + 1] = (short)(sum.Predictor - diff.Predictor);
            Ima(ref sum, _table, Next(b));
            d[i + 2] = (short)(sum.Predictor + diff.Predictor);
            d[i + 3] = (short)(sum.Predictor - diff.Predictor);
        }
        int used = nibble + 1 >> 1;
        return used + (used & 1);

        int Next(ReadOnlySpan<byte> src)
        {
            int v = src[nibble >> 1] >> ((nibble & 1) * 4) & 15;
            nibble++;
            return v;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Ms(ref Status s, int code)
    {
        int p = s.Sample1 * s.Coeff1 + s.Sample2 * s.Coeff2 >> 6;
        p += (code << 28 >> 28) * s.Delta;
        s.Sample2 = s.Sample1;
        s.Sample1 = Clip16(p);
        s.Delta = Math.Clamp(AdpcmTables.Adaptation[code & 15] * s.Delta >> 8, 16, int.MaxValue / 768);
        return (short)s.Sample1;
    }

    private static void MsPredictor(ref Status s, int predictor)
    {
        if (predictor > 6) throw SharpFFException.InvalidData($"block_predictor = {predictor}");
        (s.Coeff1, s.Coeff2) = (AdpcmTables.AdaptCoeff1[predictor], AdpcmTables.AdaptCoeff2[predictor]);
    }

    private int MsPlanar(ReadOnlySpan<byte> b, Span<short> d, int n)
    {
        int bytes = 7 + (n - 2 >> 1);
        for (int c = 0; c < _channels; c++)
        {
            ref var s = ref _status[c];
            var src = b.Slice(c * bytes, bytes);
            var dst = d.Slice(c * n, n);
            MsPredictor(ref s, src[0]);
            (s.Delta, s.Sample1, s.Sample2) = (S16(src, 1), S16(src, 3), S16(src, 5));
            (dst[0], dst[1]) = ((short)s.Sample2, (short)s.Sample1);
            MsNibbles(ref s, src[7..], dst[2..]);
            if ((n & 1) != 0) dst[n - 1] = 0;
        }
        return bytes * _channels;
    }

    private static void MsNibbles(ref Status status, ReadOnlySpan<byte> b, Span<short> d)
    {
        var s = status;
        d = d[..(b.Length * 2)];
        for (int i = 0; i < b.Length; i++)
        {
            int v = b[i];
            d[2 * i] = Ms(ref s, v >> 4);
            d[2 * i + 1] = Ms(ref s, v & 15);
        }
        status = s;
    }

    private int MsInterleaved(ReadOnlySpan<byte> b, Span<short> d)
    {
        int ch = _channels, pos = ch;
        for (int c = 0; c < ch; c++) MsPredictor(ref _status[c], b[c]);
        for (int c = 0; c < ch; c++, pos += 2) _status[c].Delta = S16(b, pos);
        for (int c = 0; c < ch; c++, pos += 2) d[ch + c] = (short)(_status[c].Sample1 = S16(b, pos));
        for (int c = 0; c < ch; c++, pos += 2) d[c] = (short)(_status[c].Sample2 = S16(b, pos));
        d = d[(2 * ch)..];
        b = b.Slice(pos, d.Length / 2);
        if (ch == 1) MsNibbles(ref _status[0], b, d);
        else
        {
            var (s0, s1) = (_status[0], _status[1]);
            d = d[..(b.Length * 2)];
            for (int i = 0; i < b.Length; i++)
            {
                int v = b[i];
                d[2 * i] = Ms(ref s0, v >> 4);
                d[2 * i + 1] = Ms(ref s1, v & 15);
            }
            (_status[0], _status[1]) = (s0, s1);
        }
        return pos + b.Length;
    }

    private static short Creative(ref Status s, int code)
    {
        int delta = code & 7, diff = (2 * delta + 1) * s.Step >> 3;
        s.Predictor = Clip16((s.Predictor * 254 >> 8) + ((code & 8) != 0 ? -diff : diff));
        s.Step = Math.Clamp(AdpcmTables.Adaptation[delta] * s.Step >> 8, 511, 32767);
        return (short)s.Predictor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short Yamaha(ref Status s, int code)
    {
        if (s.Step == 0) (s.Predictor, s.Step) = (0, 127);
        s.Predictor = Clip16(s.Predictor + s.Step * AdpcmTables.YamahaDiff[code & 15] / 8);
        s.Step = Math.Clamp(s.Step * AdpcmTables.YamahaScale[code & 15] >> 8, 127, 24576);
        return (short)s.Predictor;
    }

    private static void Yamaha(ref Status status, ReadOnlySpan<byte> b, Span<short> d)
    {
        var s = status;
        d = d[..(b.Length * 2)];
        for (int i = 0; i < b.Length; i++)
        {
            int v = b[i];
            d[2 * i] = Yamaha(ref s, v & 15);
            d[2 * i + 1] = Yamaha(ref s, v >> 4);
        }
        status = s;
    }

    /// <summary>adpcm_swf_decode: blocks of 4096 samples per channel with 2 to 5 bits per code.</summary>
    private int Swf(ReadOnlySpan<byte> b, Span<short> d)
    {
        int ch = _channels, size = b.Length * 8, o = 0, bits = (b[0] >> 6) + 2;
        var table = bits == 3 ? ImaTable.Swf3 : ImaTable.For(bits);
        var br = new BitReader(b);
        br.Skip(2);
        while (br.Position <= size - 22 * ch && o + ch <= d.Length)
        {
            for (int c = 0; c < ch; c++)
            {
                d[o++] = (short)(_status[c].Predictor = br.ReadSigned(16));
                _status[c].State = (int)br.Read(6) << ImaTable.Shift;
            }
            int count = Math.Min(4095 * ch, Math.Min((size - br.Position) / (bits * ch) * ch, d.Length - o));
            ref var s0 = ref _status[0];
            ref var s1 = ref _status[ch - 1];
            for (int i = 0; i < count; i += ch)
            {
                d[o++] = (short)Ima(ref s0, table, (int)br.Read(bits));
                if (ch == 2) d[o++] = (short)Ima(ref s1, table, (int)br.Read(bits));
            }
        }
        d[o..].Clear();
        return b.Length;
    }
}
