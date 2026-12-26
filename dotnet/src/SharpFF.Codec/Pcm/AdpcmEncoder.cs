// Port of libavcodec/adpcmenc.c (LGPL-2.1-or-later): IMA WAV, IMA QuickTime, Microsoft, Shockwave Flash and Yamaha.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

internal struct AdpcmEncoderStatus
{
    /// <summary>Prev: previous reconstructed sample of the IMA variants; Step: step index, step size or idelta.</summary>
    public int Prev, Step, Sample1, Sample2, Coeff1, Coeff2;
}

public sealed class AdpcmEncoder : Encoder
{
    private readonly CodecId _id;
    private readonly int _channels, _frame;
    private readonly bool _planar;
    private readonly AdpcmEncoderStatus[] _status = new AdpcmEncoderStatus[2];
    private readonly short[] _samples;
    private readonly AdpcmTrellis? _trellis;
    private readonly byte[] _codes = [];

    public AdpcmEncoder(CodecParameters par, Rational tb, CodecOptions o, CodecId id) : base(par, tb, o)
    {
        _id = id;
        int ch = _channels = Par.ChannelLayout.Channels, block = o.GetInt("block_size", 1024), trellis = o.GetInt("trellis", 0);
        if (ch is < 1 or > 2) throw SharpFFException.InvalidArgument("ADPCM encoders support mono and stereo only");
        if (block is < 32 or > 8192) throw SharpFFException.OutOfRange($"Value {block} for parameter 'block_size' out of range [32 - 8192]");
        if ((block & (block - 1)) != 0) throw SharpFFException.InvalidArgument("block size must be power of 2");
        if ((uint)trellis > 16) throw SharpFFException.InvalidArgument("invalid trellis size");
        Par.CodecId = id;
        Par.BitsPerCodedSample = AudioUtil.BitsPerSample(id);
        Par.BlockAlign = block;
        Par.BitRate = AudioUtil.BitRateOption(o);
        _planar = id is CodecId.Adpcm_ima_wav or CodecId.Adpcm_ima_qt;
        Par.SampleFormat = _planar ? SampleFormat.S16P : SampleFormat.S16;
        switch (id)
        {
            case CodecId.Adpcm_ima_wav:
                Par.FrameSize = (block - 4 * ch) * 8 / (4 * ch) + 1;
                Par.BitsPerCodedSample = 4;
                Par.BitRate = block * 8L * Par.SampleRate / Par.FrameSize;
                break;
            case CodecId.Adpcm_ima_qt: (Par.FrameSize, Par.BlockAlign) = (64, 34 * ch); break;
            case CodecId.Adpcm_ms:
                Par.FrameSize = (block - 7 * ch) * 2 / ch + 2;
                Par.BitsPerCodedSample = 4;
                Par.BitRate = block * 8L * Par.SampleRate / Par.FrameSize;
                var e = Par.ExtraData = new byte[32];
                BinaryPrimitives.WriteInt16LittleEndian(e, (short)Par.FrameSize);
                e[2] = 7; // wNumCoef
                for (int i = 0; i < 7; i++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(e.AsSpan(4 + 4 * i), (short)(AdpcmTables.AdaptCoeff1[i] * 4));
                    BinaryPrimitives.WriteInt16LittleEndian(e.AsSpan(6 + 4 * i), (short)(AdpcmTables.AdaptCoeff2[i] * 4));
                }
                break;
            case CodecId.Adpcm_yamaha: Par.FrameSize = block * 2 / ch; break;
            case CodecId.Adpcm_swf:
                if (Par.SampleRate is not (11025 or 22050 or 44100)) throw SharpFFException.InvalidArgument("adpcm_swf supports 11025, 22050 and 44100 Hz only");
                (Par.FrameSize, Par.BlockAlign) = (4096, (2 + ch * (22 + 4 * 4095) + 7) / 8);
                break;
            default: throw SharpFFException.NotSupported(id.ToString());
        }
        _frame = Par.FrameSize;
        _samples = new short[_frame * ch];
        if (trellis > 0)
        {
            _trellis = new(id, trellis);
            _codes = new byte[_frame * ch];
        }
    }

    protected override void Encode(Frame f)
    {
        if (f.SampleFormat != Par.SampleFormat || f.ChannelLayout.Channels != _channels) throw SharpFFException.InvalidArgument("unexpected input format");
        int n = f.SampleCount;
        if (n > _frame) throw SharpFFException.InvalidArgument($"nb_samples ({n}) > frame_size ({_frame})");
        // the last frame is padded with silence
        int stride = _planar ? 1 : _channels;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            var plane = _samples.AsSpan(p * _frame, _frame * stride);
            Bytes.Read(f.AudioData(p), plane[..(n * stride)]);
            plane[(n * stride)..].Clear();
        }
        var pkt = NewPacket();
        var dst = pkt.Alloc(Par.BlockAlign);
        if ((_frame & 1) != 0) dst[^1] = 0;
        switch (_id)
        {
            case CodecId.Adpcm_ima_wav: ImaWav(dst); break;
            case CodecId.Adpcm_ima_qt: ImaQt(dst); break;
            case CodecId.Adpcm_ms: Ms(dst); break;
            case CodecId.Adpcm_swf: Swf(dst); break;
            default: YamahaBlock(dst); break;
        }
        (pkt.Pts, pkt.Dts, pkt.Flags) = (f.Pts, f.Pts, PacketFlags.Key);
        pkt.Duration = MathUtil.RescaleQ(n, new(1, Par.SampleRate), TimeBase);
        if (n < _frame)
        {
            var sd = new byte[10];
            BinaryPrimitives.WriteInt32LittleEndian(sd.AsSpan(4), _frame - n);
            pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
        }
        Output(pkt);
    }

    private ReadOnlySpan<short> Plane(int c) => _samples.AsSpan(c * _frame, _frame);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clip16(int v) => Math.Clamp(v, short.MinValue, short.MaxValue);

    /// <summary>adpcm_ima_compress_sample.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Ima(ref AdpcmEncoderStatus s, int sample)
    {
        int delta = sample - s.Prev, step = AdpcmTables.Step[s.Step];
        int code = Math.Min(7, Math.Abs(delta) * 4 / step) + (delta < 0 ? 8 : 0);
        s.Prev = Clip16(s.Prev + step * AdpcmTables.YamahaDiff[code] / 8);
        s.Step = Math.Clamp(s.Step + AdpcmTables.Index[code], 0, 88);
        return code;
    }

    /// <summary>adpcm_ima_qt_compress_sample.</summary>
    private static int Qt(ref AdpcmEncoderStatus s, int sample)
    {
        int delta = sample - s.Prev, step = AdpcmTables.Step[s.Step], code = delta < 0 ? 8 : 0;
        delta = Math.Abs(delta);
        int diff = delta + (step >> 3);
        for (int bit = 4; bit != 0; bit >>= 1, step >>= 1)
            if (delta >= step)
            {
                code |= bit;
                delta -= step;
            }
        diff -= delta;
        s.Prev = Clip16(s.Prev + ((code & 8) != 0 ? -diff : diff));
        s.Step = Math.Clamp(s.Step + AdpcmTables.Index[code], 0, 88);
        return code;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Ms(ref AdpcmEncoderStatus s, int sample)
    {
        int predictor = s.Sample1 * s.Coeff1 + s.Sample2 * s.Coeff2 >> 6, code = sample - predictor;
        code = Math.Clamp((code + (code >= 0 ? s.Step / 2 : -s.Step / 2)) / s.Step, -8, 7);
        s.Sample2 = s.Sample1;
        s.Sample1 = Clip16(predictor + code * s.Step);
        code &= 15;
        s.Step = Math.Max(16, AdpcmTables.Adaptation[code] * s.Step >> 8);
        return code;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Yamaha(ref AdpcmEncoderStatus s, int sample)
    {
        if (s.Step == 0) (s.Prev, s.Step) = (0, 127);
        int delta = sample - s.Prev, code = Math.Min(7, Math.Abs(delta) * 4 / s.Step) + (delta < 0 ? 8 : 0);
        s.Prev = Clip16(s.Prev + s.Step * AdpcmTables.YamahaDiff[code] / 8);
        s.Step = Math.Clamp(s.Step * AdpcmTables.YamahaScale[code] >> 8, 127, 24576);
        return code;
    }

    private void ImaWav(Span<byte> dst)
    {
        int ch = _channels, codes = (_frame - 1) / 8 * 8, pos = 0;
        for (int c = 0; c < ch; c++, pos += 4)
        {
            ref var s = ref _status[c];
            s.Prev = Plane(c)[0];
            BinaryPrimitives.WriteInt16LittleEndian(dst[pos..], (short)s.Prev);
            (dst[pos + 2], dst[pos + 3]) = ((byte)s.Step, 0);
            _trellis?.Compress(Plane(c)[1..], _codes.AsSpan(c * codes, codes), ref s, 1);
        }
        for (int i = 0; i < codes; i += 8)
            for (int c = 0; c < ch; c++, pos += 4)
            {
                var o = dst.Slice(pos, 4);
                if (_trellis is not null)
                {
                    ReadOnlySpan<byte> t = _codes.AsSpan(c * codes + i, 8);
                    for (int j = 0; j < 4; j++) o[j] = (byte)(t[2 * j] | t[2 * j + 1] << 4);
                    continue;
                }
                ref var s = ref _status[c];
                var x = Plane(c).Slice(1 + i, 8);
                for (int j = 0; j < 4; j++)
                {
                    int v = Ima(ref s, x[2 * j]);
                    o[j] = (byte)(v | Ima(ref s, x[2 * j + 1]) << 4);
                }
            }
    }

    private void ImaQt(Span<byte> dst)
    {
        for (int c = 0; c < _channels; c++)
        {
            ref var s = ref _status[c];
            var o = dst.Slice(34 * c, 34);
            var x = Plane(c);
            BinaryPrimitives.WriteUInt16BigEndian(o, (ushort)(s.Prev & 0xFF80 | s.Step));
            _trellis?.Compress(x, _codes.AsSpan(0, 64), ref s, 1);
            for (int i = 0; i < 32; i++)
            {
                int a = _trellis is null ? Qt(ref s, x[2 * i]) : _codes[2 * i], b = _trellis is null ? Qt(ref s, x[2 * i + 1]) : _codes[2 * i + 1];
                o[2 + i] = (byte)(b << 4 | a);
            }
        }
    }

    private void Ms(Span<byte> dst)
    {
        int ch = _channels, pos = ch;
        dst[..ch].Clear(); // predictor 0
        ReadOnlySpan<short> x = _samples;
        for (int c = 0; c < ch; c++, pos += 2)
        {
            ref var s = ref _status[c];
            (s.Coeff1, s.Coeff2, s.Step) = (AdpcmTables.AdaptCoeff1[0], AdpcmTables.AdaptCoeff2[0], Math.Max(s.Step, 16));
            BinaryPrimitives.WriteInt16LittleEndian(dst[pos..], (short)s.Step);
            (s.Sample2, s.Sample1) = (x[c], x[ch + c]);
            BinaryPrimitives.WriteInt16LittleEndian(dst[(pos + 2 * ch)..], x[ch + c]);
            BinaryPrimitives.WriteInt16LittleEndian(dst[(pos + 4 * ch)..], x[c]);
        }
        x = x[(2 * ch)..];
        dst = dst[(7 * ch)..];
        if (_trellis is not null)
        {
            Interleave(x, dst, 4, 0);
            return;
        }
        ref var s0 = ref _status[0];
        ref var s1 = ref _status[ch - 1];
        for (int i = 0; i < dst.Length; i++)
        {
            int v = Ms(ref s0, x[2 * i]) << 4;
            dst[i] = (byte)(v | Ms(ref s1, x[2 * i + 1]));
        }
    }

    private void YamahaBlock(Span<byte> dst)
    {
        ReadOnlySpan<short> x = _samples;
        if (_trellis is not null)
        {
            Interleave(x, dst, 0, 4);
            return;
        }
        ref var s0 = ref _status[0];
        ref var s1 = ref _status[_channels - 1];
        for (int i = 0; i < dst.Length; i++)
        {
            int v = Yamaha(ref s0, x[2 * i]);
            dst[i] = (byte)(v | Yamaha(ref s1, x[2 * i + 1]) << 4);
        }
    }

    /// <summary>Trellis search on interleaved samples; the first and second code of a byte are shifted by <paramref name="first"/> and <paramref name="second"/>.</summary>
    private void Interleave(ReadOnlySpan<short> x, Span<byte> dst, int first, int second)
    {
        int ch = _channels, n = dst.Length * 2 / ch;
        for (int c = 0; c < ch; c++) _trellis!.Compress(x[c..], _codes.AsSpan(c * n, n), ref _status[c], ch);
        for (int i = 0; i < dst.Length; i++)
            dst[i] = (byte)(ch == 1 ? _codes[2 * i] << first | _codes[2 * i + 1] << second : _codes[i] << first | _codes[n + i] << second);
    }

    private void Swf(Span<byte> dst)
    {
        int ch = _channels, n = _frame - 1;
        ReadOnlySpan<short> x = _samples;
        var w = new BitWriter(dst);
        w.Write(2, 2); // 4 bit codes
        for (int c = 0; c < ch; c++)
        {
            ref var s = ref _status[c];
            s.Step = Math.Clamp(s.Step, 0, 63); // fits 6 bits
            s.Prev = x[c];
            w.WriteSigned(16, x[c]);
            w.Write(6, (uint)s.Step);
        }
        if (_trellis is not null)
            for (int c = 0; c < ch; c++) _trellis.Compress(x[(ch + c)..], _codes.AsSpan(c * n, n), ref _status[c], ch);
        for (int i = 0; i < n; i++)
            for (int c = 0; c < ch; c++) w.Write(4, (uint)(_trellis is not null ? _codes[c * n + i] : Ima(ref _status[c], x[(i + 1) * ch + c])));
        w.Flush();
    }
}

/// <summary>adpcm_compress_trellis: a beam search over the predictor states.</summary>
internal sealed class AdpcmTrellis(CodecId id, int bits)
{
    private struct Node
    {
        public uint Ssd;
        public int Path, Sample1, Sample2, Step;
    }

    private const int FreezeInterval = 128;
    private readonly int _frontier = 1 << bits;
    private readonly (byte Code, int Prev)[] _paths = new (byte, int)[FreezeInterval << bits];
    private readonly Node[] _nodes = new Node[2 << bits];
    // indexes into _nodes, or -1; the current ones are always a heap sorted by Ssd
    private int[] _current = new int[1 << bits], _next = new int[1 << bits];
    private readonly byte[] _hash = new byte[65536];

    // state of the step in progress
    private int _heapPos, _alloc, _pathCount, _generation;

    public void Compress(ReadOnlySpan<short> samples, Span<byte> dst, ref AdpcmEncoderStatus c, int stride)
    {
        int frontier = _frontier, froze = -1;
        _hash.AsSpan().Fill(0xFF);
        _pathCount = _generation = 0;
        _current.AsSpan().Fill(-1);
        _current[0] = frontier;
        ref var root = ref _nodes[frontier];
        root = new() { Step = c.Step, Sample1 = id == CodecId.Adpcm_ms ? c.Sample1 : c.Prev, Sample2 = c.Sample2 };
        if (id == CodecId.Adpcm_yamaha && c.Step == 0) (root.Step, root.Sample1) = (127, 0);

        for (int i = 0; i < dst.Length; i++)
        {
            int sample = samples[i * stride];
            _heapPos = 0;
            _alloc = frontier * (i & 1);
            _next.AsSpan().Fill(-1);
            for (int j = 0; j < frontier && _current[j] >= 0; j++)
            {
                // higher j have higher ssd already, so they're likely to yield a suboptimal next sample too
                int range = j < frontier / 2 ? 1 : 0;
                ref readonly var node = ref _nodes[_current[j]];
                int step = node.Step;
                if (id == CodecId.Adpcm_ms)
                {
                    int predictor = node.Sample1 * c.Coeff1 + node.Sample2 * c.Coeff2 >> 6, div = (sample - predictor) / step;
                    int max = Math.Clamp(div + range, -7, 7);
                    for (int x = Math.Clamp(div - range, -8, 6); x <= max; x++)
                        Store(node, sample, predictor + x * step, x & 15, Math.Max(16, AdpcmTables.Adaptation[x & 15] * step >> 8));
                }
                else
                {
                    bool yamaha = id == CodecId.Adpcm_yamaha;
                    int size = yamaha ? step : AdpcmTables.Step[step], predictor = node.Sample1, div = (sample - predictor) * 4 / size;
                    int min = Math.Clamp(div - range, -7, 6), max = Math.Clamp(div + range, -6, 7);
                    if (min <= 0) min--; // distinguish -0 from +0
                    if (max < 0) max--;
                    for (int x = min; x <= max; x++)
                    {
                        int code = x < 0 ? 7 - x : x;
                        Store(node, sample, predictor + size * AdpcmTables.YamahaDiff[code] / 8, code,
                            yamaha ? Math.Clamp(step * AdpcmTables.YamahaScale[code] >> 8, 127, 24576) : Math.Clamp(step + AdpcmTables.Index[code], 0, 88));
                    }
                }
            }
            (_current, _next) = (_next, _current);
            if (++_generation == 255)
            {
                _hash.AsSpan().Fill(0xFF);
                _generation = 0;
            }
            uint best = _nodes[_current[0]].Ssd;
            if (best > 1 << 28) // prevent overflow
                for (int j = 0; j < frontier && _current[j] >= 0; j++) _nodes[_current[j]].Ssd -= best;

            // merge old paths to save memory
            if (i == froze + FreezeInterval)
            {
                Trace(dst, i, froze);
                froze = i;
                _pathCount = 0;
                _current.AsSpan(1).Fill(-1); // other nodes might use paths that don't coincide with the frozen one
            }
        }
        Trace(dst, dst.Length - 1, froze);
        ref readonly var end = ref _nodes[_current[0]];
        (c.Sample1, c.Sample2, c.Step) = (end.Sample1, end.Sample2, end.Step);
        if (id is CodecId.Adpcm_yamaha or CodecId.Adpcm_ima_qt) c.Prev = end.Sample1;
    }

    private void Trace(Span<byte> dst, int from, int froze)
    {
        int p = _nodes[_current[0]].Path;
        for (int k = from; k > froze; k--) (dst[k], p) = _paths[p];
    }

    private void Store(in Node node, int sample, int decoded, int code, int step)
    {
        decoded = Math.Clamp(decoded, short.MinValue, short.MaxValue);
        int d = sample - decoded, pos;
        uint ssd = unchecked(node.Ssd + (uint)d * (uint)d);
        if (ssd < node.Ssd) return; // wraparound
        // collapse any two states with the same previous sample value
        ref byte h = ref _hash[(ushort)decoded];
        if (h == _generation) return;
        int[] next = _next;
        if (_heapPos < _frontier) pos = _heapPos++;
        else
        {
            // try to replace one of the leaf nodes with the new one, but try a different slot each time
            pos = (_frontier >> 1) + (_heapPos & ((_frontier >> 1) - 1));
            if (ssd > _nodes[next[pos]].Ssd) return;
            _heapPos++;
        }
        h = (byte)_generation;
        int u = next[pos];
        if (u < 0)
        {
            next[pos] = u = _alloc++;
            _nodes[u].Path = _pathCount++;
        }
        ref var n = ref _nodes[u];
        (n.Ssd, n.Step, n.Sample2, n.Sample1) = (ssd, step, node.Sample1, decoded);
        _paths[n.Path] = ((byte)code, node.Path);
        while (pos > 0) // sift up
        {
            int parent = (pos - 1) >> 1;
            if (_nodes[next[parent]].Ssd <= ssd) break;
            (next[parent], next[pos]) = (next[pos], next[parent]);
            pos = parent;
        }
    }
}
