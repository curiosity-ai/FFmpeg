// Port of libavcodec/wmaprodec.c (LGPL-2.1-or-later): one stream of WMA Pro, XMA1 or XMA2.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Wma;

internal sealed class WmaProCore
{
    public const int MaxChannels = 8, MaxSubframes = 32, MaxBands = 29, BlockMinBits = 6, BlockMaxBits = 13, BlockMaxSize = 1 << BlockMaxBits, BlockSizes = BlockMaxBits - BlockMinBits + 1;
    private const int MinFrameBuffer = 32768;

    private static readonly Vlc s_sf = Pairs(8, WmaProTables.ScaleTable, -60), s_sfRl = Pairs(9, WmaProTables.ScaleRlTable, 0),
        s_vec4 = Vlc.FromLengths(9, SBytes(WmaProTables.Vec4Lens), Ints(WmaProTables.Vec4Syms), -1), s_vec2 = Pairs(9, WmaProTables.Vec2Table, -1), s_vec1 = Pairs(9, WmaProTables.Vec1Table, 0);
    private static readonly CoefVlc[] s_coef =
    [
        new(Vlc.FromLengths(9, SBytes(WmaProTables.Coef0Lens), Ints(WmaProTables.Coef0Syms)), WmaProTables.Coef0Run, WmaProTables.Coef0Level),
        new(Pairs(9, WmaProTables.Coef1Table, 0), WmaProTables.Coef1Run, WmaProTables.Coef1Level),
    ];
    private static readonly int s_vec1Last = WmaProTables.Vec1Table.Length / 2 - 1;
    private static readonly float[] s_sin64 = Sin64();
    private static readonly float[] s_phantomCenter =
    [
        1, 0, 0, 0, 0, 0,
        0, 1, 0, 0, 0, 0,
        0.5f, 0.5f, 0, 0, 0, 0,
        0, 0, 0, 1, 0, 0,
        0, 0, 0, 0, 1, 0,
        0, 0, 0, 0, 0, 1,
    ];

    private static float[] Sin64()
    {
        var t = new float[33];
        for (int i = 0; i < 33; i++) t[i] = (float)Math.Sin(i * Math.PI / 64.0);
        return t;
    }

    private static sbyte[] SBytes(ReadOnlySpan<byte> b)
    {
        var r = new sbyte[b.Length];
        for (int i = 0; i < r.Length; i++) r[i] = (sbyte)b[i];
        return r;
    }

    private static int[] Ints(ReadOnlySpan<ushort> b)
    {
        var r = new int[b.Length];
        for (int i = 0; i < r.Length; i++) r[i] = b[i];
        return r;
    }

    private static Vlc Pairs(int bits, ReadOnlySpan<byte> t, int offset)
    {
        var (len, sym) = (new sbyte[t.Length / 2], new int[t.Length / 2]);
        for (int i = 0; i < len.Length; i++) (sym[i], len[i]) = (t[2 * i], (sbyte)t[2 * i + 1]);
        return Vlc.FromLengths(bits, len, sym, offset);
    }

    private sealed class Channel
    {
        public int PrevBlockLen, NumSubframes, CurSubframe, DecodedSamples, QuantStep, ScaleStep, MaxScale, SfIndex, TableIndex, CoefOffset, NumVecCoefs;
        public bool TransmitCoefs, Grouped, ReuseSf;
        public readonly int[] SubframeLen = new int[MaxSubframes + 1];
        public readonly int[][] SavedSf = [new int[MaxBands], new int[MaxBands]];
        public int[] Sf = [];
        public readonly float[] Out = new float[BlockMaxSize + BlockMaxSize / 2];
    }

    private sealed class Group
    {
        public int Channels;
        public bool Transform;
        public readonly bool[] Band = new bool[MaxBands];
        public readonly float[] Matrix = new float[MaxChannels * MaxChannels];
        public readonly int[] Data = new int[MaxChannels];
    }

    private readonly CodecId _id;
    private readonly bool _pro, _lenPrefix, _drc, _maxSubframeLenBit, _postprocDefault;
    private readonly int _blockAlign, _sampleRate, _maxSubframes, _subframeLenBits, _minSubframe, _log2FrameSize, _bitsPerSample, _lfe = -1;
    private readonly int[] _numSfb = new int[BlockSizes], _cutoffs = new int[BlockSizes];
    private readonly int[][] _sfbOffsets = new int[BlockSizes][];
    private readonly sbyte[] _sfOffsets = new sbyte[BlockSizes * BlockSizes * MaxBands];
    private readonly Mdct?[] _tx = new Mdct?[BlockSizes];
    private readonly float[][] _windows = new float[BlockSizes][];
    private readonly Channel[] _ch;
    private readonly Group[] _groups = new Group[MaxChannels];
    private readonly float[] _tmp = new float[BlockMaxSize];
    private readonly float[] _quant = new float[4096];
    private readonly WmaBitStore _store;
    private readonly int[] _curChannels = new int[MaxChannels];
    private readonly float[] _customMatrix = new float[MaxChannels * MaxChannels], _prevMatrix = new float[MaxChannels * MaxChannels], _delta = new float[MaxChannels * MaxChannels];

    private int _packetOffset, _sequence, _nextPacketStart, _curCount, _subframeLen, _numBands, _tableIdx, _escLen, _numGroups, _postprocStart;
    private bool _transmitVec, _hasPrevMatrix, _skipFrame = true;

    public readonly int SamplesPerFrame, NumChannels;
    public readonly ulong ChannelMask;
    /// <summary>Output of the last frame, SamplesPerFrame samples per channel.</summary>
    public readonly float[][] Output;
    public int OutputSamples, FlushSamples, TrimStart, TrimEnd, SkipPackets;
    public bool PacketDone, PacketLoss = true, EofDone;
    public uint FrameNumber;
    public long Clock = FFConst.NoPts, AnchorPts = FFConst.NoPts;
    public ReadOnlySpan<float> Overlap(int ch) => _ch[ch].Out;

    public WmaProCore(CodecParameters par, int blockAlign, int stream)
    {
        (_id, _blockAlign, _sampleRate) = (par.CodecId, blockAlign, par.SampleRate);
        _pro = _id == CodecId.Wmapro;
        ReadOnlySpan<byte> x = par.ExtraData;
        uint flags = 0x10d6, mask = 0;
        _bitsPerSample = 16;
        if (_sampleRate <= 0) throw SharpFFException.InvalidArgument("no sample rate");
        if (_id == CodecId.Xma2 && x.Length == 34) NumChannels = (stream + 1) * 2 > par.ChannelLayout.Channels ? 1 : 2;
        else if (_id == CodecId.Xma2) NumChannels = x[32 + (x[0] == 3 ? 0 : 8) + 4 * stream];
        else if (_id == CodecId.Xma1) NumChannels = x[8 + 20 * stream + 17];
        else if (_pro && x.Length >= 18)
        {
            flags = BinaryPrimitives.ReadUInt16LittleEndian(x[14..]);
            mask = BinaryPrimitives.ReadUInt32LittleEndian(x[2..]);
            _postprocDefault = mask == 0x3f;
            _bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(x);
            NumChannels = mask != 0 ? BitOperations.PopCount(mask) : par.ChannelLayout.Channels;
            if (_bitsPerSample is > 32 or < 1) throw SharpFFException.NotSupported("bits per sample is " + _bitsPerSample);
        }
        else throw SharpFFException.NotSupported("Unknown extradata size");
        ChannelMask = mask;

        _log2FrameSize = MathUtil.Log2((uint)blockAlign) + 4;
        if (_log2FrameSize > 25) throw SharpFFException.NotSupported("Large block align");
        _store = new WmaBitStore(Math.Max(MinFrameBuffer, 2 * blockAlign + 1));
        _lenPrefix = (flags & 0x40) != 0;
        if (_pro)
        {
            int bits = WmaCommon.FrameLenBits(_sampleRate, 3, flags);
            if (bits > BlockMaxBits) throw SharpFFException.NotSupported("14-bit block sizes");
            SamplesPerFrame = 1 << bits;
        }
        else SamplesPerFrame = 512;
        int log2Max = (int)(flags & 0x38) >> 3;
        _maxSubframes = 1 << log2Max;
        _maxSubframeLenBit = _maxSubframes is 16 or 4;
        _subframeLenBits = MathUtil.Log2((uint)log2Max) + 1;
        int sizes = log2Max + 1;
        _minSubframe = SamplesPerFrame / _maxSubframes;
        _drc = (flags & 0x80) != 0;
        if (_maxSubframes > MaxSubframes) throw SharpFFException.InvalidData($"invalid number of subframes {_maxSubframes}");
        if (_minSubframe < 1 << BlockMinBits) throw SharpFFException.InvalidData($"min_samples_per_subframe of {_minSubframe} too small");
        if (NumChannels <= 0) throw SharpFFException.InvalidData("invalid number of channels");
        if (!_pro && NumChannels > 2) throw SharpFFException.InvalidData("invalid number of channels per XMA stream");
        if (NumChannels > MaxChannels || NumChannels > par.ChannelLayout.Channels) throw SharpFFException.NotSupported("More than 8 channels");

        _ch = new Channel[NumChannels];
        Output = new float[NumChannels][];
        for (int i = 0; i < NumChannels; i++) (_ch[i], Output[i]) = (new Channel { PrevBlockLen = SamplesPerFrame }, new float[SamplesPerFrame]);
        for (int i = 0; i < _groups.Length; i++) _groups[i] = new Group();
        if ((mask & 8) != 0)
            for (uint m = 1; m < 16; m <<= 1)
                if ((mask & m) != 0) _lfe++;

        int rate = _pro ? _sampleRate : _sampleRate > 44100 ? 48000 : _sampleRate > 32000 ? 44100 : _sampleRate > 24000 ? 32000 : 24000;
        for (int i = 0; i < sizes; i++)
        {
            int len = SamplesPerFrame >> i, band = 1;
            var o = _sfbOffsets[i] = new int[MaxBands + 1];
            for (int k = 0; k < MaxBands - 1 && o[band - 1] < len; k++)
            {
                int offset = (len * 2 * WmaProTables.CriticalFreq[k] / rate + 2) & ~3;
                if (offset > o[band - 1]) o[band++] = offset;
                if (offset >= len) break;
            }
            o[band - 1] = len;
            _numSfb[i] = band - 1;
            if (_numSfb[i] <= 0) throw SharpFFException.InvalidData("num_sfb invalid");
        }
        for (int i = 0; i < sizes; i++)
            for (int b = 0; b < _numSfb[i]; b++)
            {
                int offset = ((_sfbOffsets[i][b] + _sfbOffsets[i][b + 1] - 1) << i) >> 1;
                for (int k = 0; k < sizes; k++)
                {
                    int v = 0;
                    while (_sfbOffsets[k][v + 1] << k < offset) v++;
                    _sfOffsets[(i * BlockSizes + k) * MaxBands + b] = (sbyte)v;
                }
            }
        for (int i = 0; i < sizes; i++)
        {
            int size = SamplesPerFrame >> i, k = MathUtil.Log2((uint)size) - BlockMinBits;
            _cutoffs[i] = (int)Math.Clamp((440 * size + 3L * (_sampleRate >> 1) - 1) / _sampleRate, 4, size);
            float scale = (float)(1.0 / (1 << (BlockMinBits + k - 1)) / (1L << (_bitsPerSample - 1)));
            _tx[k] = new Mdct(size, true, scale);
            _windows[k] = WmaCommon.SineWindow(BlockMinBits + k);
        }
        for (int i = 0; i < _quant.Length; i++) _quant[i] = QuantValue(i - _quant.Length / 2);
    }

    private float QuantValue(int exp) => (float)WmaCommon.Exp10(_pro ? exp * 0.05f : exp / 20.0);

    private float Quant(int exp)
    {
        int i = exp + _quant.Length / 2;
        return (uint)i < (uint)_quant.Length ? _quant[i] : QuantValue(exp);
    }

    public void Flush()
    {
        foreach (var c in _ch) c.Out.AsSpan(0, SamplesPerFrame).Clear();
        PacketLoss = _skipFrame = true;
        SkipPackets = FlushSamples = _postprocStart = 0;
        EofDone = _hasPrevMatrix = false;
    }

    private int SubframeLength(ref BitReader gb, int offset)
    {
        if (offset == SamplesPerFrame - _minSubframe) return _minSubframe;
        if (_store.Bits - gb.Position < 1) return -1;
        int shift = 0;
        if (_maxSubframeLenBit)
        {
            if (gb.ReadBit()) shift = 1 + (int)gb.Read(_subframeLenBits - 1);
        }
        else shift = (int)gb.Read(_subframeLenBits);
        int len = SamplesPerFrame >> shift;
        return len < _minSubframe || len > SamplesPerFrame ? -1 : len;
    }

    private bool TileHeader(ref BitReader gb)
    {
        Span<int> samples = stackalloc int[MaxChannels];
        Span<bool> contains = stackalloc bool[MaxChannels];
        samples.Clear();
        int current = NumChannels, min = 0;
        foreach (var c in _ch) c.NumSubframes = 0;
        bool isFixed = _maxSubframes == 1 || gb.ReadBit();
        do
        {
            for (int c = 0; c < _ch.Length; c++)
                contains[c] = samples[c] == min && (isFixed || current == 1 || min == SamplesPerFrame - _minSubframe || gb.ReadBit());
            int len = SubframeLength(ref gb, min);
            if (len <= 0) return false;
            min += len;
            for (int c = 0; c < _ch.Length; c++)
            {
                var ch = _ch[c];
                if (contains[c])
                {
                    if (ch.NumSubframes >= MaxSubframes) return false;
                    ch.SubframeLen[ch.NumSubframes++] = len;
                    samples[c] += len;
                    if (samples[c] > SamplesPerFrame) return false;
                }
                else if (samples[c] <= min)
                {
                    if (samples[c] < min) (current, min) = (0, samples[c]);
                    current++;
                }
            }
        } while (min < SamplesPerFrame);
        return true;
    }

    private void DecorrelationMatrix(ref BitReader gb, Group g)
    {
        int n = g.Channels, offset = 0;
        Span<int> rotation = stackalloc int[MaxChannels * MaxChannels];
        Span<float> m = g.Matrix;
        m[..(NumChannels * NumChannels)].Clear();
        for (int i = 0; i < n * (n - 1) >> 1; i++) rotation[i] = (int)gb.Read(6);
        for (int i = 0; i < n; i++) m[n * i + i] = gb.ReadBit() ? 1f : -1f;
        for (int i = 1; i < n; i++)
        {
            for (int x = 0; x < i; x++)
            {
                int r = rotation[offset + x];
                float sin = r < 32 ? s_sin64[r] : s_sin64[64 - r], cos = r < 32 ? s_sin64[32 - r] : -s_sin64[r - 32];
                for (int y = 0; y < i + 1; y++)
                {
                    float v1 = m[x * n + y], v2 = m[i * n + y];
                    m[y + x * n] = v1 * sin - v2 * cos;
                    m[y + i * n] = v1 * cos + v2 * sin;
                }
            }
            offset += i;
        }
    }

    private bool ChannelTransform(ref BitReader gb)
    {
        _numGroups = 0;
        if (NumChannels <= 1) return true;
        int remaining = _curCount;
        if (gb.ReadBit()) return false; // channel transform bit
        for (; remaining > 0 && _numGroups < _curCount; _numGroups++)
        {
            var g = _groups[_numGroups];
            int n = 0;
            g.Transform = false;
            for (int i = 0; i < _curCount; i++)
            {
                var c = _ch[_curChannels[i]];
                if (c.Grouped || remaining > 2 && !gb.ReadBit()) continue;
                g.Data[n++] = _curChannels[i];
                c.Grouped = true;
            }
            g.Channels = remaining > 2 ? n : remaining;
            if (g.Channels == 2)
            {
                if (gb.ReadBit())
                {
                    if (gb.ReadBit()) return false; // unknown channel transform type
                }
                else
                {
                    g.Transform = true;
                    float v = NumChannels == 2 ? 1f : 0.70703125f;
                    (g.Matrix[0], g.Matrix[1], g.Matrix[2], g.Matrix[3]) = (v, -v, v, v);
                }
            }
            else if (g.Channels > 2 && gb.ReadBit())
            {
                g.Transform = true;
                int size = g.Channels * g.Channels;
                if (gb.ReadBit()) DecorrelationMatrix(ref gb, g);
                else if (g.Channels <= 6)
                    WmaProTables.DefaultDecorrelationMatrices.Slice(g.Channels switch { 3 => 5, 4 => 14, 5 => 30, _ => 55 }, size).CopyTo(g.Matrix);
                if (_pro)
                    for (int i = 0; i < size; i++) g.Matrix[i] = MathF.Round(g.Matrix[i] * 256, MidpointRounding.AwayFromZero) / 256;
            }
            if (g.Transform)
            {
                if (!gb.ReadBit())
                    for (int i = 0; i < _numBands; i++) g.Band[i] = gb.ReadBit();
                else g.Band.AsSpan(0, _numBands).Fill(true);
            }
            remaining -= g.Channels;
        }
        return true;
    }

    private void Coefs(ref BitReader reader, Channel ci)
    {
        BitReader gb = reader;
        CoefVlc t = s_coef[gb.ReadBit1()];
        int len = _subframeLen, cur = 0, zeros = 0, count = ci.NumVecCoefs, limit = len >> 8;
        bool rl = false;
        Span<float> o = ci.Out.AsSpan(ci.CoefOffset, len);
        while ((_transmitVec || !rl) && cur + 3 < count)
        {
            int idx = gb.ReadVlc(s_vec4), v0, v1, v2, v3;
            if (idx < 0)
            {
                (v0, v1) = Vec2(ref gb);
                (v2, v3) = Vec2(ref gb);
            }
            else (v0, v1, v2, v3) = (idx >> 12, (idx >> 8) & 15, (idx >> 4) & 15, idx & 15);
            var d = o.Slice(cur, 4);
            cur += 4;
            d[0] = Signed(ref gb, v0, ref zeros, ref rl, limit);
            d[1] = Signed(ref gb, v1, ref zeros, ref rl, limit);
            d[2] = Signed(ref gb, v2, ref zeros, ref rl, limit);
            d[3] = Signed(ref gb, v3, ref zeros, ref rl, limit);
        }
        if (cur < len)
        {
            o[cur..].Clear();
            WmaCommon.RunLevelDecode(ref gb, t, true, o, cur, len, _escLen, 0); // C ignores errors as well
        }
        reader = gb;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static float Signed(ref BitReader gb, int v, ref int zeros, ref bool rl, int limit)
        {
            if (v != 0)
            {
                zeros = 0;
                return gb.ReadBit() ? (uint)v : -(float)(uint)v;
            }
            rl |= ++zeros > limit;
            return 0;
        }
    }

    private static (int, int) Vec2(ref BitReader gb)
    {
        int idx = gb.ReadVlc(s_vec2);
        if (idx >= 0) return (idx >> 4, idx & 15);
        int a = Vec1(ref gb), b = Vec1(ref gb);
        return (a, b);
    }

    private static int Vec1(ref BitReader gb)
    {
        int v = gb.ReadVlc(s_vec1);
        if (v == s_vec1Last) v += (int)WmaCommon.LargeValue(ref gb);
        return v;
    }

    private bool ScaleFactors(ref BitReader gb)
    {
        for (int i = 0; i < _curCount; i++)
        {
            var c = _ch[_curChannels[i]];
            Span<int> sf = c.Sf = c.SavedSf[c.SfIndex ^ 1];
            sf = sf[.._numBands];
            if (c.ReuseSf)
            {
                ReadOnlySpan<sbyte> map = _sfOffsets.AsSpan((_tableIdx * BlockSizes + c.TableIndex) * MaxBands, MaxBands);
                int[] saved = c.SavedSf[c.SfIndex];
                for (int b = 0; b < sf.Length; b++) sf[b] = saved[map[b]];
            }
            if (c.CurSubframe == 0 || gb.ReadBit())
            {
                if (!c.ReuseSf)
                {
                    c.ScaleStep = (int)gb.Read(2) + 1;
                    int val = 45 / c.ScaleStep;
                    for (int b = 0; b < sf.Length; b++) sf[b] = val += gb.ReadVlc(s_sf);
                }
                else
                {
                    for (int b = 0; b < sf.Length; b++)
                    {
                        int idx = gb.ReadVlc(s_sfRl), skip, val, sign;
                        if (idx == 0)
                        {
                            uint code = gb.Read(14);
                            (val, sign, skip) = ((int)(code >> 6), (int)(code & 1) - 1, (int)(code & 0x3f) >> 1);
                        }
                        else if (idx == 1) break;
                        else
                        {
                            if (idx < 0) return false;
                            (skip, val) = (WmaProTables.ScaleRlRun[idx], WmaProTables.ScaleRlLevel[idx]);
                            sign = gb.ReadBit1() - 1;
                        }
                        b += skip;
                        if (b >= sf.Length) return false;
                        sf[b] += (val ^ sign) - sign;
                    }
                }
                c.SfIndex ^= 1;
                c.TableIndex = _tableIdx;
                c.ReuseSf = true;
            }
            int max = sf[0];
            foreach (int v in sf) max = Math.Max(max, v);
            c.MaxScale = max;
        }
        return true;
    }

    /// <summary>apply_matrix for one matrix: every group of samples times the matrix, summed in channel order.</summary>
    private void Decorrelate(Group g, int start, int end)
    {
        int n = g.Channels;
        if (n == 2)
        {
            Span<float> a = Coef(g, 0)[start..end], b = Coef(g, 1)[start..end];
            float m0 = g.Matrix[0], m1 = g.Matrix[1], m2 = g.Matrix[2], m3 = g.Matrix[3];
            int i = 0;
            for (; i + 8 <= a.Length; i += 8)
            {
                Vector256<float> x = Vector256.Create((ReadOnlySpan<float>)a.Slice(i, 8)), y = Vector256.Create((ReadOnlySpan<float>)b.Slice(i, 8));
                (x * m0 + y * m1).CopyTo(a.Slice(i, 8));
                (x * m2 + y * m3).CopyTo(b.Slice(i, 8));
            }
            for (; i < a.Length; i++)
            {
                float x = a[i], y = b[i];
                (a[i], b[i]) = (x * m0 + y * m1, x * m2 + y * m3);
            }
            return;
        }
        ReadOnlySpan<float> matrix = g.Matrix.AsSpan(0, n * n);
        Span<Vector256<float>> v = stackalloc Vector256<float>[MaxChannels];
        for (; start + 8 <= end; start += 8)
        {
            for (int k = 0; k < n; k++) v[k] = Vector256.Create((ReadOnlySpan<float>)Coef(g, k).Slice(start, 8));
            for (int j = 0; j < n; j++)
            {
                var row = matrix.Slice(j * n, n);
                var sum = Vector256<float>.Zero;
                for (int k = 0; k < row.Length; k++) sum += v[k] * row[k];
                sum.CopyTo(Coef(g, j).Slice(start, 8));
            }
        }
        Span<float> s = stackalloc float[MaxChannels];
        for (; start < end; start++)
        {
            for (int k = 0; k < n; k++) s[k] = Coef(g, k)[start];
            for (int j = 0; j < n; j++)
            {
                float sum = 0;
                for (int k = 0; k < n; k++) sum += s[k] * matrix[j * n + k];
                Coef(g, j)[start] = sum;
            }
        }
    }

    private Span<float> Coef(Group g, int i)
    {
        var c = _ch[g.Data[i]];
        return c.Out.AsSpan(c.CoefOffset, _subframeLen);
    }

    private void InverseChannelTransform()
    {
        int[] offsets = _sfbOffsets[_tableIdx];
        for (int i = 0; i < _numGroups; i++)
        {
            var g = _groups[i];
            if (!g.Transform) continue;
            for (int band = 0; band < _numBands; band++)
            {
                int start = offsets[band], end = Math.Min(offsets[band + 1], _subframeLen);
                if (g.Band[band]) Decorrelate(g, start, end);
                else if (NumChannels == 2)
                    for (int ch = 0; ch < 2; ch++) FloatDsp.MulScalar(_ch[ch].Out.AsSpan(_ch[ch].CoefOffset + start, end - start), _ch[ch].Out.AsSpan(_ch[ch].CoefOffset + start, end - start), (float)(181.0 / 128));
            }
        }
    }

    private void Window()
    {
        for (int i = 0; i < _curCount; i++)
        {
            var c = _ch[_curChannels[i]];
            int len = c.PrevBlockLen, start = c.CoefOffset - (len >> 1);
            if (_subframeLen < len)
            {
                start += (len - _subframeLen) >> 1;
                len = _subframeLen;
            }
            Span<float> o = c.Out.AsSpan(start, len);
            FloatDsp.MulWindow(o, o[..(len >> 1)], o[(len >> 1)..], _windows[MathUtil.Log2((uint)len) - BlockMinBits], len >> 1);
            c.PrevBlockLen = _subframeLen;
        }
    }

    /// <summary>decode_subframe: number of decoded channel subframes, or -1.</summary>
    private int Subframe(ref BitReader gb)
    {
        int offset = SamplesPerFrame, len = SamplesPerFrame;
        foreach (var c in _ch)
        {
            c.Grouped = false;
            if (offset > c.DecodedSamples) (offset, len) = (c.DecodedSamples, c.SubframeLen[c.CurSubframe]);
        }
        if (len == 0) return -1;
        _curCount = 0;
        for (int i = 0; i < _ch.Length; i++)
        {
            var c = _ch[i];
            if (offset != c.DecodedSamples || len != c.SubframeLen[c.CurSubframe]) continue;
            c.DecodedSamples += len;
            _curChannels[_curCount++] = i;
        }
        _tableIdx = MathUtil.Log2((uint)(SamplesPerFrame / len));
        _numBands = _numSfb[_tableIdx];
        int[] sfb = _sfbOffsets[_tableIdx];
        offset += SamplesPerFrame >> 1;
        if (offset + len > _ch[0].Out.Length) return -1;
        ReadOnlySpan<int> cur = _curChannels.AsSpan(0, _curCount);
        foreach (int i in cur) _ch[i].CoefOffset = offset;
        _subframeLen = len;
        _escLen = MathUtil.Log2((uint)(len - 1)) + 1;

        if (gb.ReadBit()) // extended header
        {
            int fill = (int)gb.Read(2);
            if (fill == 0) fill = (int)gb.Read((int)gb.Read(4)) + 1;
            if (gb.Position + fill > _store.Bits) return -1;
            gb.Skip(fill);
        }
        if (gb.ReadBit()) return -1; // reserved bit
        if (!ChannelTransform(ref gb)) return -1;
        bool transmit = false;
        foreach (int i in cur) transmit |= _ch[i].TransmitCoefs = gb.ReadBit();
        if (transmit)
        {
            int quant = 90 * _bitsPerSample >> 4;
            if (_transmitVec = gb.ReadBit())
            {
                int bits = MathUtil.Log2((uint)((len + 3) / 4)) + 1;
                foreach (int i in cur)
                {
                    int n = (int)gb.Read(bits) << 2;
                    if (n > len) return -1;
                    _ch[i].NumVecCoefs = n;
                }
            }
            else
                foreach (int i in cur) _ch[i].NumVecCoefs = len;
            int step = gb.ReadSigned(6);
            quant += step;
            if (step is -32 or 31)
            {
                int sign = (step == 31 ? 1 : 0) - 1, q = 0;
                while (gb.Position + 5 < _store.Bits && (step = (int)gb.Read(5)) == 31) q += 31;
                quant += ((q + step) ^ sign) - sign;
            }
            if (cur.Length == 1) _ch[cur[0]].QuantStep = quant;
            else
            {
                int modifier = (int)gb.Read(3);
                foreach (int i in cur)
                {
                    _ch[i].QuantStep = quant;
                    if (gb.ReadBit()) _ch[i].QuantStep += modifier > 0 ? (int)gb.Read(modifier) + 1 : 1;
                }
            }
            if (!ScaleFactors(ref gb)) return -1;
        }
        foreach (int i in cur)
        {
            var c = _ch[i];
            if (c.TransmitCoefs && gb.Position < _store.Bits) Coefs(ref gb, c);
            else c.Out.AsSpan(offset, len).Clear();
        }
        if (transmit)
        {
            var tx = _tx[MathUtil.Log2((uint)len) - BlockMinBits]!;
            InverseChannelTransform();
            foreach (int i in cur)
            {
                var c = _ch[i];
                Span<float> co = c.Out.AsSpan(offset, len), tmp = _tmp.AsSpan(0, len);
                for (int b = 0; b < _numBands; b++)
                {
                    int start = sfb[b], end = Math.Min(sfb[b + 1], len);
                    FloatDsp.MulScalar(tmp[start..end], co[start..end], Quant(c.QuantStep - (c.MaxScale - c.Sf[b]) * c.ScaleStep));
                }
                if (i == _lfe) tmp[_cutoffs[_tableIdx]..].Clear();
                tx.Transform(tmp, co);
            }
        }
        Window();
        foreach (int i in cur)
            if (_ch[i].CurSubframe++ >= _ch[i].NumSubframes) return -1;
        return _curCount;
    }

    private void Postproc(float[] cur, int tail)
    {
        int nch = NumChannels, size = nch * nch, start = _postprocStart, end = SamplesPerFrame + tail;
        bool interp = false;
        if (_hasPrevMatrix)
            for (int i = 0; i < size; i++) interp |= BitConverter.SingleToInt32Bits(_prevMatrix[i]) != BitConverter.SingleToInt32Bits(cur[i]);
        if (!interp && cur == s_phantomCenter)
        {
            float[] l = _ch[0].Out, r = _ch[1].Out, c = _ch[2].Out;
            for (int i = start; i < end; i++) c[i] = 0.5f * l[i] + 0.5f * r[i];
            return;
        }
        Span<float> x = stackalloc float[MaxChannels];
        for (int i = start; i < end; i++)
        {
            float t = interp ? (float)(i - start) / (end - start) : 1f;
            for (int j = 0; j < nch; j++) x[j] = _ch[j].Out[i];
            for (int j = 0; j < nch; j++)
            {
                float sum = 0;
                for (int k = 0; k < nch; k++)
                {
                    int p = j * nch + k;
                    sum += x[k] * (interp ? _prevMatrix[p] * (1f - t) + cur[p] * t : cur[p]);
                }
                _ch[j].Out[i] = sum;
            }
        }
    }

    /// <summary>decode_frame: true when more frames follow; the output, if any, is in <see cref="Output"/>.</summary>
    private bool Frame()
    {
        var gb = _store.Reader();
        bool more = Frame(ref gb);
        _store.Position = gb.Position;
        return more;
    }

    private bool Frame(ref BitReader gb)
    {
        int len = 0, samples = SamplesPerFrame, subframes = 0, first = 0, last = 0;
        float[]? matrix = null;
        if (_lenPrefix) len = (int)gb.Read(_log2FrameSize);
        if (!TileHeader(ref gb))
        {
            PacketLoss = true;
            return false;
        }
        if (NumChannels > 1 && gb.ReadBit()) // postproc transform
        {
            bool custom = gb.ReadBit();
            int size = NumChannels * NumChannels;
            if (custom && !_pro) gb.Skip(4 * size);
            else if (custom)
            {
                for (int i = 0; i < size; i++) _customMatrix[i] = gb.ReadSigned(4) * -0.125f;
                matrix = _customMatrix;
            }
            else if (_postprocDefault) matrix = s_phantomCenter;
        }
        if (_drc) gb.Skip(8);
        if (gb.ReadBit())
        {
            int bits = MathUtil.Log2((uint)(SamplesPerFrame * 2));
            if (gb.ReadBit()) TrimStart = (int)gb.Read(bits);
            if (gb.ReadBit()) TrimEnd = (int)gb.Read(bits);
        }
        else TrimStart = TrimEnd = 0;
        foreach (var c in _ch)
        {
            c.DecodedSamples = c.CurSubframe = 0;
            c.ReuseSf = false;
            subframes += c.NumSubframes;
            first = Math.Max(first, c.SubframeLen[0]);
            last = Math.Max(last, c.SubframeLen[c.NumSubframes - 1]);
        }
        if (AnchorPts != FFConst.NoPts)
        {
            int offset = (SamplesPerFrame + first) >> 1;
            if (_skipFrame) offset -= SamplesPerFrame;
            Clock = MathUtil.SatSub(AnchorPts, offset);
            AnchorPts = FFConst.NoPts;
        }
        while (subframes > 0)
        {
            int n = Subframe(ref gb);
            if (n <= 0)
            {
                PacketLoss = true;
                return false;
            }
            subframes -= n;
        }
        if (_pro)
        {
            int tail = (SamplesPerFrame - last) >> 1;
            if (matrix is not null)
            {
                Postproc(matrix, tail);
                matrix.AsSpan(0, NumChannels * NumChannels).CopyTo(_prevMatrix);
            }
            _hasPrevMatrix = matrix is not null;
            _postprocStart = tail;
            FlushSamples = Math.Max(tail - TrimEnd, 0);
            samples -= Math.Max(TrimEnd - tail, 0);
            TrimStart = TrimEnd = 0;
        }
        OutputSamples = !_skipFrame && samples > 0 ? samples : 0;
        FrameDropped = OutputSamples == 0;
        _skipFrame = false;
        for (int i = 0; i < _ch.Length; i++)
        {
            Span<float> o = _ch[i].Out;
            o[..OutputSamples].CopyTo(Output[i]);
            o.Slice(SamplesPerFrame, SamplesPerFrame >> 1).CopyTo(o);
        }
        if (_lenPrefix)
        {
            int used = gb.Position - _store.Offset;
            if (len != used + 2)
            {
                PacketLoss = true;
                FlushSamples = 0;
                return false;
            }
            gb.Skip(len - used - 1);
        }
        else
            while (gb.Position < _store.Bits && !gb.ReadBit()) { }
        bool more = gb.ReadBit();
        FrameNumber++;
        return more;
    }

    /// <summary>The last frame had no output and released its buffer.</summary>
    public bool FrameDropped;

    private void Save(ReadOnlySpan<byte> data, ref BitReader gb, int len, bool append)
    {
        int size = append ? (_store.Written + len + 7) >> 3 : ((gb.Position & 7) + len + 7) >> 3;
        if (len <= 0 || size > _store.Size)
        {
            if (!append) _store.Offset = _store.Bits = gb.Position & 7;
            PacketLoss = true;
            return;
        }
        _store.Save(data, gb.Position, len, append);
        gb.Skip(len);
    }

    /// <summary>
    /// decode_packet: decodes at most one frame (OutputSamples > 0) and returns the consumed bytes, or -1. No data drains.
    /// </summary>
    public int Packet(ReadOnlySpan<byte> data, Packet? packet, long pts)
    {
        OutputSamples = 0;
        FrameDropped = false;
        if (data.Length == 0)
        {
            PacketDone = false;
            if (EofDone) return 0;
            for (int i = 0; i < _ch.Length; i++)
            {
                Output[i].AsSpan().Clear();
                _ch[i].Out.AsSpan(0, SamplesPerFrame >> 1).CopyTo(Output[i]);
            }
            OutputSamples = SamplesPerFrame;
            EofDone = PacketDone = true;
            return 0;
        }
        BitReader gb;
        int bitsEnd;
        if (PacketDone || PacketLoss)
        {
            PacketDone = false;
            if (_pro && data.Length < _blockAlign)
            {
                PacketLoss = true;
                return -1;
            }
            int size = Math.Min(data.Length, _blockAlign);
            _nextPacketStart = data.Length - size;
            data = data[..size];
            bitsEnd = size * 8;
            gb = new BitReader(data);
            int sequence = 0;
            if (_id != CodecId.Xma2)
            {
                sequence = (int)gb.Read(4);
                gb.Skip(2);
            }
            else gb.Skip(6);
            int prev = (int)gb.Read(_log2FrameSize);
            if (!_pro)
            {
                gb.Skip(3);
                SkipPackets = (int)gb.Read(8);
            }
            bool inSequence = ((_sequence + 1) & 15) == sequence;
            if (_pro && !PacketLoss && !inSequence)
            {
                PacketLoss = true;
                Log.Error("Packet loss detected! seq " + _sequence + " vs " + sequence);
            }
            _sequence = sequence;
            if (prev > 0)
            {
                int left = bitsEnd - gb.Position;
                if (prev >= left) (prev, PacketDone) = (left, true);
                Save(data, ref gb, prev, true);
                if (!PacketLoss) Frame();
            }
            bool anchor = _lenPrefix && bitsEnd - gb.Position > 0;
            if (PacketLoss)
            {
                _store.Bits = 0;
                PacketLoss = false;
                Clock = PacketPts(packet, pts);
                AnchorPts = _pro && anchor && (_skipFrame ? prev != 0 : inSequence) ? Clock : FFConst.NoPts;
            }
            else if (anchor) AnchorPts = PacketPts(packet, pts);
        }
        else
        {
            if (data.Length < _nextPacketStart)
            {
                PacketLoss = true;
                return -1;
            }
            data = data[..^_nextPacketStart];
            bitsEnd = data.Length * 8;
            gb = new BitReader(data);
            gb.Skip(_packetOffset);
            int left = bitsEnd - gb.Position, size = _lenPrefix && left > _log2FrameSize ? (int)gb.Peek(_log2FrameSize) : 0;
            if (size > 0 && size <= left)
            {
                Save(data, ref gb, size, false);
                if (!PacketLoss) PacketDone = !Frame();
            }
            else if (!_lenPrefix && _store.Bits > _store.Position) PacketDone = !Frame();
            else PacketDone = true;
        }
        int rest = bitsEnd - gb.Position;
        if (rest < 0) PacketLoss = true;
        if (PacketDone && !PacketLoss && rest > 0) Save(data, ref gb, rest, false);
        _packetOffset = gb.Position & 7;
        return PacketLoss ? -1 : gb.Position >> 3;
    }

    private Rational _packetTb;
    public void SetTimeBase(Rational tb) => _packetTb = tb;
    private long PacketPts(Packet? p, long pts) =>
        p is null || pts == FFConst.NoPts || _packetTb.Num <= 0 || _packetTb.Den <= 0 ? FFConst.NoPts : MathUtil.RescaleQRnd(pts, _packetTb, new(1, _sampleRate), Rounding.NearInf);
}
