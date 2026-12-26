// Port of libavcodec/qdm2.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.MpegAudio;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.QDesign;

/// <summary>
/// QDesign Music Codec 2. A packet is 16 blocks; each is the sum of tones (synthesised in the spectrum, see <see cref="Tone"/>)
/// and of the subband samples of an MPEG audio filterbank, most of which are noise with a transmitted envelope.
/// </summary>
internal sealed class Qdm2Decoder : Decoder
{
    private const int Blocks = 16, MaxTones = 1000, MaxFrame = 512, Bands = 30, Slots = 128, EdgeBins = 2;

    private readonly int _channels, _groupSize, _groupOrder, _fftSize, _blockSize, _frameSize, _bins, _subSampling, _usedBands;
    private readonly int _pointSelect, _methodSelect;

    // ---- packets
    /// <summary>Position and size of a subpacket; sizes from damaged data can be negative.</summary>
    private readonly record struct Chunk(int Type, int Position, int Size);

    private readonly Chunk[] _tonePackets = new Chunk[16];
    private int _tonePacketCount;
    /// <summary>The first subpackets of type 9 to 12: the parameters of the filterbank.</summary>
    private readonly Chunk[] _bandPackets = new Chunk[4];
    private readonly int[] _baseLevel = new int[6];
    private bool _newType, _filterbank;

    // ---- tones
    private struct Tone
    {
        public float Level;
        /// <summary>Index of its first bin in <see cref="_spectra"/>.</summary>
        public int Position;
        public int Phase, PhaseStep, Duration, Time;
        /// <summary>Index in <see cref="Qdm2Tables.ToneShapes"/>; negative: a plain pair of bins.</summary>
        public int Shape;
    }

    /// <summary>A tone as it is transmitted, in a list of the ones with the same duration that start in the same block.</summary>
    private record struct NewTone(ushort Next, byte Channel, short Offset, short Exponent, byte Phase);

    private readonly Tone[] _tones = new Tone[MaxTones];
    private int _firstTone, _endTone;
    private readonly NewTone[] _newTones = new NewTone[1 + MaxTones];
    private int _newToneCount;
    private readonly (ushort First, ushort Last)[] _starts = new (ushort, ushort)[5 * Blocks];

    /// <summary>Per channel (re, im) of the bins, after <see cref="EdgeBins"/> unused ones that tones near the edge refer to.</summary>
    private readonly float[] _spectra = new float[2 * SpectrumSize];
    private const int SpectrumSize = 2 * (EdgeBins + 256 + 1 + 5);
    private readonly Rdft _rdft;
    private readonly float[] _time;

    // ---- filterbank: [channel][band][...]
    private readonly sbyte[] _points = new sbyte[2 * 10 * 8], _fineLevel = new sbyte[2 * 3 * 64], _groupLevel = new sbyte[2 * 26 * 8], _bandLevel = new sbyte[2 * 26];
    private readonly byte[] _methods = new byte[2 * Bands * 64];
    /// <summary>Amplitude of each pair of samples, twice.</summary>
    private readonly float[] _amplitude = new float[2 * Bands * Slots];
    private readonly float[][] _bands = [new float[32 * Slots], new float[32 * Slots]];
    private readonly float[][] _history = [new float[MpaDsp.SynthSize], new float[MpaDsp.SynthSize]];
    private readonly byte[][] _filtered = [new byte[4 * 32 * Slots], new byte[4 * 32 * Slots]];
    private int _noise;

    /// <summary>Per channel the sum of the tones; the last block of a packet reaches into the next one.</summary>
    private readonly float[][] _sum = [new float[(Blocks + 2) * MaxFrame], new float[(Blocks + 2) * MaxFrame]];
    private PtsCorrection _timestamps = new();

    public Qdm2Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length < 48) throw SharpFFException.InvalidData("extradata missing or truncated");
        while (x.Length > 8 && !x.StartsWith("frmaQDM2"u8)) x = x[1..];
        if (x.Length < 44) throw SharpFFException.InvalidData($"not enough extradata ({x.Length})");
        x = x[8..];
        int size = Next(ref x);
        if (size > x.Length) throw SharpFFException.InvalidData($"extradata size too small, {x.Length} < {size}");
        if (!x.StartsWith("QDCA"u8)) throw SharpFFException.InvalidData("invalid extradata, expecting QDCA");
        x = x[8..];

        _channels = Next(ref x);
        if (_channels is < 1 or > 2) throw SharpFFException.InvalidData("Invalid number of channels");
        Par.ChannelLayout = _channels == 2 ? ChannelLayout.Stereo : ChannelLayout.Mono;
        Par.SampleRate = Next(ref x);
        if (Par.SampleRate <= 0) throw SharpFFException.InvalidData($"Invalid sample rate {Par.SampleRate}");
        Par.BitRate = (uint)Next(ref x);
        _groupSize = Next(ref x);
        _fftSize = Next(ref x);
        _blockSize = Next(ref x);
        if ((uint)_blockSize is >= 1u << 28 or <= 1) throw SharpFFException.InvalidData($"data block size invalid ({(uint)_blockSize})");

        int order = MathUtil.Log2((uint)_fftSize) + 1;
        if (order is < 7 or > 9) throw SharpFFException.NotSupported($"Unknown FFT order {order}");
        _groupOrder = MathUtil.Log2((uint)_groupSize) + 1;
        _frameSize = _groupSize / Blocks;
        if (_frameSize is <= 0 or > MaxFrame) throw SharpFFException.InvalidData("invalid frame size");
        Par.FrameSize = Blocks * _frameSize;
        _subSampling = order - 7;
        _usedBands = _subSampling >= 2 ? Bands : 8 << _subSampling;
        _bins = 255 / (1 << 2 - _subSampling);
        if (_frameSize * 4 >> _subSampling > 1152) throw SharpFFException.NotSupported("large frames");

        ReadOnlySpan<int> units = [40, 48, 56, 72, 80, 100];
        int unit = units[_subSampling * 2 + _channels - 1];
        _methodSelect = Par.BitRate > unit * 2240 ? 4 : Par.BitRate > unit * 1760 ? 3 : Par.BitRate > unit * 1440 ? 2 : Par.BitRate > unit * 1000 ? 1 : 0;
        _pointSelect = Par.BitRate <= 8000 ? 0 : Par.BitRate < 16000 ? 1 : 2;
        if (_fftSize != 1 << order - 1) throw SharpFFException.InvalidData($"FFT size {_fftSize} not power of 2.");
        _rdft = new(2 * _fftSize, inverse: true, 0.5f);
        _time = new float[2 * _fftSize];
        Par.SampleFormat = SampleFormat.S16;

        static int Next(ref ReadOnlySpan<byte> x)
        {
            int v = BinaryPrimitives.ReadInt32BigEndian(x);
            x = x[4..];
            return v;
        }
    }

    protected override void ResetState() => _timestamps = new(); // the C decoder has no flush function: tones go on after a seek

    protected override void Decode(Packet pkt)
    {
        for (int pos = 0; pos < pkt.Size; pos += _blockSize)
        {
            if (pkt.Size - pos < _blockSize) throw SharpFFException.InvalidData("incomplete block");
            var f = NewFrame();
            try
            {
                f.AllocAudio(SampleFormat.S16, Par.ChannelLayout, Blocks * _frameSize, Par.SampleRate);
                DecodeFrame(pkt.PaddedData[pos..], f.AudioData(0));
            }
            catch
            {
                Recycle(f);
                // C shifts the output by a block before it finds the error, and after another shift nothing is left of it
                Array.Clear(_sum[0]);
                Array.Clear(_sum[1]);
                throw;
            }
            SetTiming(f, pkt);
            if (pos > 0) f.Pts = f.PktDts = FFConst.NoPts;
            f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
            f.IsKey = true;
            Output(f);
        }
    }

    private void DecodeFrame(ReadOnlySpan<byte> data, Span<byte> dst)
    {
        ReadPacket(data);
        // the tones of the first two blocks came with the packet before; the filterbank runs block by block only as far as an error can show
        FilterBands(0, 2);
        AddTones(0);
        AddTones(1);
        ReadTonePackets(data);
        FilterBands(2, Blocks);
        for (int n = 2; n < Blocks; n++) AddTones(n);

        for (int ch = 0; ch < _channels && _filterbank; ch++) AddBands(_filtered[ch], _sum[ch]);
        int total = Blocks * _frameSize;
        Convert(_sum[0].AsSpan(0, total), _sum[_channels - 1].AsSpan(0, total), dst);
        for (int ch = 0; ch < _channels; ch++)
        {
            var s = _sum[ch].AsSpan();
            s.Slice(total, _frameSize).CopyTo(s);
            s[_frameSize..(total + 2 * _frameSize)].Clear();
        }
    }

    // ---------------------------------------------------------------- bitstream

    /// <summary>
    /// C stops 8 bits after the end of a subpacket and then reads the same bits again and again. Valid streams read too far as well
    /// (the end of the tones is found that way), but only damaged ones get to that point.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Limit(ref BitReaderLE br)
    {
        if (br.BitsLeft < -8) br.Seek(br.SizeInBits + 8);
    }

    private static int Bits(ref BitReaderLE br, int n)
    {
        int v = (int)br.Read(n);
        Limit(ref br);
        return v;
    }

    /// <summary>qdm2_get_vlc without the last stage.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Symbol(ref BitReaderLE br, Vlc vlc)
    {
        int v = br.ReadVlc(vlc);
        Limit(ref br);
        return v >= 0 ? v : Bits(ref br, Bits(ref br, 3) + 1);
    }

    /// <summary>A symbol that selects a range, and the position in it.</summary>
    private static int LongSymbol(ref BitReaderLE br, Vlc vlc)
    {
        int v = Symbol(ref br, vlc);
        if (v >= 60) return 0;
        int start = Qdm2Tables.RangeStart[v];
        return v < 4 ? start : start + Bits(ref br, v >> 2);
    }

    /// <summary>Zigzag, but -v/2 for even codes.</summary>
    private static int Difference(ref BitReaderLE br)
    {
        int v = Symbol(ref br, Qdm2Tables.Difference);
        return (v & 1) != 0 ? v + 1 >> 1 : -(v >> 1);
    }

    private static BitReaderLE Open(ReadOnlySpan<byte> data, Chunk c)
    {
        if (c.Size < 0) throw SharpFFException.InvalidData("invalid subpacket size");
        return new(data[Math.Min(c.Position, data.Length)..], c.Size);
    }

    private static Chunk ReadHeader(ref BitReaderLE br, int start)
    {
        int type = Bits(ref br, 8), size = 0;
        if (type == 0) return default;
        size = Bits(ref br, 8);
        if ((type & 0x80) != 0)
        {
            size = size << 8 | Bits(ref br, 8);
            type &= 0x7f;
        }
        if (type == 0x7f) type |= Bits(ref br, 8) << 8;
        return new(type, start + br.Position / 8, size);
    }

    /// <summary>qdm2_decode_super_block: collects the subpackets and decodes those of the filterbank.</summary>
    private void ReadPacket(ReadOnlySpan<byte> data)
    {
        Array.Clear(_fineLevel);
        Array.Clear(_groupLevel);
        Array.Clear(_bandLevel);
        AveragePoints();

        var br = new BitReaderLE(data, _blockSize);
        var whole = ReadHeader(ref br, 0);
        if (whole.Type is < 2 or >= 8) throw SharpFFException.InvalidData("bad superblock type");
        _newType = whole.Type is 2 or 3;
        int left = _blockSize - br.Position / 8;
        br = Open(data, whole);
        if (whole.Type is 2 or 4 or 5)
        {
            int sum = 257 * Bits(ref br, 8);
            sum += 2 * Bits(ref br, 8);
            foreach (byte b in data[.._blockSize]) sum -= b;
            if ((ushort)sum != 0) throw SharpFFException.InvalidData("bad packet checksum");
        }

        _tonePacketCount = 0;
        Array.Clear(_bandPackets);
        foreach (ref int level in _baseLevel.AsSpan()) level = Math.Max(level - 1, 0);
        int next = 0;
        for (int i = 0; left > 0; i++)
        {
            if (i >= 16) throw SharpFFException.NotSupported("too many packet bytes");
            if (i > 0)
            {
                if (next >= whole.Size) break;
                br = Open(data, whole);
                br.Seek(next * 8);
            }
            var c = ReadHeader(ref br, whole.Position);
            next = c.Size + br.Position / 8;
            int size = (c.Size > 0xff ? 1 : 0) + c.Size + 2;
            if (c.Type == 0) break;
            if (size > left)
            {
                if (c.Type is not (10 or 11 or 12)) break;
                c = c with { Size = c.Size + left - size };
            }
            left -= size;
            switch (c.Type)
            {
                case 8 or 15: throw SharpFFException.NotSupported($"packet type {c.Type}");
                case >= 9 and <= 12:
                    if (_bandPackets[c.Type - 9].Type == 0) _bandPackets[c.Type - 9] = c;
                    break;
                case 13:
                    ReadBaseLevels(ref br);
                    break;
                case 14:
                    foreach (ref int level in _baseLevel.AsSpan()) level = Symbol(ref br, Qdm2Tables.ToneLevel);
                    break;
                case (>= 16 and < 24) or (>= 31 and < 40) or 46 or 47:
                    _tonePackets[_tonePacketCount++] = c;
                    break;
            }
        }
        ReadBands(data);
    }

    private void ReadBaseLevels(ref BitReaderLE br)
    {
        foreach (ref int level in _baseLevel.AsSpan()) level = Bits(ref br, 6);
    }

    // ---------------------------------------------------------------- tones

    /// <summary>qdm2_decode_fft_packets: the tones that start in the next 16 blocks. Packets with larger types come first.</summary>
    private void ReadTonePackets(ReadOnlySpan<byte> data)
    {
        if (_tonePacketCount == 0) throw SharpFFException.InvalidData("no tones");
        _newToneCount = 0;
        Array.Clear(_starts);
        int limit = 256;
        for (int i = 0; i < _tonePacketCount; i++)
        {
            Chunk c = default;
            foreach (var p in _tonePackets.AsSpan(0, _tonePacketCount))
                if (p.Type > c.Type && p.Type < limit) c = p;
            if (c.Type == 0) throw SharpFFException.InvalidData("two packets of the same type");
            limit = c.Type;

            var br = Open(data, c);
            var levels = c.Type >= 32 ? Qdm2Tables.ToneLevel : Qdm2Tables.ToneLevelAlt;
            if (c.Type is (>= 17 and < 24) or (>= 33 and < 40))
            {
                int duration = _subSampling + 5 - (c.Type & 15);
                if (duration is >= 0 and < 5) ReadTones(ref br, duration, levels);
            }
            else if (c.Type is 31 or 46)
            {
                if (c.Type == 46) ReadBaseLevels(ref br);
                for (int duration = 0; duration < 5; duration++) ReadTones(ref br, duration, levels);
            }
        }
    }

    /// <summary>qdm2_fft_decode_tones. Errors only end the list, as in C.</summary>
    private void ReadTones(ref BitReaderLE br, int duration, Vlc levels)
    {
        int shift = 4 - duration, samples = 1 << _groupOrder - duration - 1, start = 0, block = 2, offset = 1;
        var distances = Qdm2Tables.Distance[shift];
        while (br.BitsLeft > 0)
        {
            if (_newType)
            {
                int n;
                while ((n = LongSymbol(ref br, distances)) < 2)
                {
                    if (br.BitsLeft < 0) return;
                    offset = 1;
                    start += n == 0 ? samples : 8 * samples;
                    block += (n == 0 ? 1 : 8) << shift;
                }
                offset += n - 2;
            }
            else
            {
                if (samples <= 2) return;
                offset += LongSymbol(ref br, distances);
                while (offset >= samples - 1)
                {
                    offset += 2 - samples;
                    start += samples;
                    block += 1 << shift;
                }
            }
            if (start >= _groupSize) return;
            int bin = offset >> shift;
            if (bin >= 256) return;

            int channel = 0;
            bool stereo = false;
            if (_channels > 1)
            {
                channel = Bits(ref br, 1);
                stereo = Bits(ref br, 1) != 0;
            }
            int exponent = Math.Max(Symbol(ref br, levels) + _baseLevel[Math.Clamp(BitOperations.Log2((uint)bin | 1) - 2, 0, 5)], 0);
            int phase = Bits(ref br, 3), otherExponent = 0, otherPhase = 0;
            if (stereo)
            {
                otherExponent = exponent - Symbol(ref br, Qdm2Tables.StereoLevel);
                otherPhase = phase - Symbol(ref br, Qdm2Tables.StereoPhase);
                if (otherPhase < 0) otherPhase += 8;
            }
            if (_bins > bin + 1)
            {
                if (_newToneCount + (stereo ? 2 : 1) >= _newTones.Length) return;
                AddNewTone(block, duration, new(0, (byte)channel, (short)offset, (short)exponent, (byte)phase));
                if (stereo) AddNewTone(block, duration, new(0, (byte)(1 - channel), (short)offset, (short)otherExponent, (byte)otherPhase));
            }
            offset++;
        }
    }

    private void AddNewTone(int block, int duration, NewTone tone)
    {
        if (block >= Blocks) block -= Blocks;
        if ((uint)block >= Blocks) return;
        int index = ++_newToneCount;
        _newTones[index] = tone;
        ref var list = ref _starts[duration * Blocks + block];
        if (list.Last != 0) _newTones[list.Last].Next = (ushort)index;
        else list.First = (ushort)index;
        list.Last = (ushort)index;
    }

    /// <summary>qdm2_fft_tone_synthesizer and qdm2_calculate_fft.</summary>
    private void AddTones(int block)
    {
        Array.Clear(_spectra);
        var levels = Qdm2Tables.Levels.Slice(_newType ? 0 : 64, 64);

        // tones that last for one block
        for (int i = _starts[4 * Blocks + block].First; i != 0;)
        {
            var t = _newTones[i];
            AddPair(t.Channel * SpectrumSize + 2 * (EdgeBins + t.Offset), Wave(Level(levels, t.Exponent), 64 * t.Phase));
            i = t.Next;
        }
        _starts[4 * Blocks + block].First = 0;

        for (int end = _endTone; end != _firstTone;)
        {
            AddTone(ref _tones[_firstTone]);
            _firstTone = (_firstTone + 1) % MaxTones;
        }

        for (int duration = 0; duration < 4; duration++)
        {
            ref var list = ref _starts[duration * Blocks + block];
            int shift = 4 - duration;
            for (int i = list.First; i != 0;)
            {
                var n = _newTones[i];
                i = n.Next;
                int bin = n.Offset >> shift;
                if (bin >= _bins) continue;
                int fraction = n.Offset - (bin << shift);
                var tone = new Tone
                {
                    Level = Level(levels, n.Exponent),
                    Position = n.Channel * SpectrumSize + 2 * (EdgeBins + bin),
                    Phase = 64 * n.Phase - (bin << 8) - 128,
                    PhaseStep = 2 * n.Offset + 1 << 7 - shift,
                    Duration = duration,
                    Shape = duration >= 3 || bin >= 60 ? -1 : (duration * 16 + fraction) * 3 + Math.Min(bin, 2),
                };
                AddTone(ref tone);
            }
            list.First = 0;
        }

        for (int ch = 0; ch < _channels; ch++)
        {
            var bins = _spectra.AsSpan(ch * SpectrumSize + 2 * EdgeBins, 2 * _fftSize + 2);
            bins[0] *= 2;
            bins[1] = 0;
            bins[^2..].Clear();
            _rdft.Transform(bins, _time);
            // what lies more than a block after this one is never used
            var time = _time.AsSpan(0, Math.Min(2 * _fftSize, 2 * _frameSize));
            Add(time, _sum[ch].AsSpan(block * _frameSize, time.Length));
        }
    }

    private static float Level(ReadOnlySpan<float> levels, int exponent) => exponent < 0 ? 0 : levels[exponent & 63];

    /// <summary>(re, im, re, im) of a wave with the given amplitude and phase in 1/512.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Wave(float level, int phase)
    {
        var w = Vector128.Create(Qdm2Tables.Waves.AsSpan(2 * (phase & 511), 2)) * Vector128.Create((double)level);
        return Vector128.Narrow(w, w);
    }

    private void AddPair(int position, Vector128<float> wave)
    {
        var bins = _spectra.AsSpan(position, 4);
        (Vector128.Create(bins) + (wave ^ Vector128.Create(0f, 0f, -0f, -0f))).CopyTo(bins);
    }

    /// <summary>qdm2_fft_generate_tone: adds a tone to the spectrum of this block and keeps it if it goes on.</summary>
    private void AddTone(ref Tone tone)
    {
        tone.Phase += tone.PhaseStep;
        var wave = Wave(Qdm2Tables.Envelope[tone.Duration * 31 + tone.Time] * tone.Level, tone.Phase);
        if (tone.Shape < 0) AddPair(tone.Position, wave);
        else
        {
            ref readonly var shape = ref Qdm2Tables.ToneShapes[tone.Shape];
            var bins = _spectra.AsSpan(tone.Position - 2 * EdgeBins, 12);
            (Vector128.Create(bins[..4]) + wave * shape.Below).CopyTo(bins);
            var wide = Vector256.Create(wave, wave);
            bins = bins[4..];
            (Vector256.Create(bins) + wide * shape.Mirrored + wide * shape.Direct).CopyTo(bins);
        }
        if (++tone.Time < (1 << 5 - tone.Duration) - 1)
        {
            _tones[_endTone] = tone;
            _endTone = (_endTone + 1) % MaxTones;
        }
    }

    // ---------------------------------------------------------------- filterbank parameters

    /// <summary>process_synthesis_subpackets. Without such subpackets the bands go on with averaged levels.</summary>
    private void ReadBands(ReadOnlySpan<byte> data)
    {
        Chunk points = _bandPackets[0], levels = _bandPackets[1], low = _bandPackets[2], high = _bandPackets[3];
        bool any = points.Type + levels.Type + low.Type + high.Type != 0, complete = points.Type != 0 && levels.Type != 0;
        if (!any && !_filterbank) return;

        if (points.Type != 0) ReadPoints(Open(data, points));
        if (levels.Type != 0) ReadLevels(Open(data, levels));
        MakeAmplitudes(levels.Type != 0);

        if (complete && low.Type != 0)
        {
            var br = Open(data, low);
            if (low.Size >= 4 && Bits(ref br, 13) > 3)
            {
                if (!_newType) throw SharpFFException.NotSupported("!superblocktype_2_3");
                for (int ch = 0; ch < _channels; ch++)
                    for (int sb = 0; sb < Bands; sb++) Methods(ch, sb).Fill((byte)Qdm2Tables.CodingMethod[_methodSelect * Bands + sb]);
            }
            ReadSamples(ref br, low.Size == 0, 0, 8);
        }
        else MakeNoise(0, 8);

        if (complete && high.Type != 0)
        {
            Open(data, high);
            var empty = new BitReaderLE(default); // the C code opens it with size 0: every sample is noise
            ReadSamples(ref empty, high.Size == 0, 8, _usedBands);
        }
        else MakeNoise(8, _usedBands);
        _filterbank = true;
    }

    private Span<sbyte> Points(int ch, int point) => _points.AsSpan((ch * 10 + point) * 8, 8);
    private Span<byte> Methods(int ch, int sb) => _methods.AsSpan((ch * Bands + sb) * 64, 64);
    private Span<float> Amplitude(int ch, int sb) => _amplitude.AsSpan((ch * Bands + sb) * Slots, Slots);
    private int PointCount => Qdm2Tables.PointsForBands[_pointSelect * Bands + _usedBands - 1] + 1;

    /// <summary>average_quantized_coeffs: what the levels are if the packet has no new ones.</summary>
    private void AveragePoints()
    {
        for (int ch = 0; ch < _channels; ch++)
            for (int i = 0; i < PointCount; i++)
            {
                int sum = 0;
                foreach (sbyte v in Points(ch, i)) sum += v;
                sum /= 8;
                Points(ch, i).Fill((sbyte)(sum > 0 ? sum - 1 : sum));
            }
    }

    /// <summary>process_subpacket_9: the levels of all envelope points but the first.</summary>
    private void ReadPoints(BitReaderLE br)
    {
        for (int i = 1; i < PointCount; i++)
            for (int ch = 0; ch < _channels; ch++)
            {
                var p = Points(ch, i);
                int level = Symbol(ref br, Qdm2Tables.Level);
                p[0] = (sbyte)level;
                for (int j = 0; j < 7;)
                {
                    int run = Symbol(ref br, Qdm2Tables.Run) + 1, difference = Difference(ref br);
                    if (j + run >= 8) throw SharpFFException.InvalidData("too many levels");
                    Interpolate(p.Slice(j + 1, run), level, difference);
                    level += difference;
                    j += run;
                }
            }
        for (int ch = 0; ch < _channels; ch++) Points(ch, 0).Clear();
    }

    private static void Interpolate(Span<sbyte> p, int level, int difference)
    {
        for (int k = 0; k < p.Length; k++) p[k] = (sbyte)(level + (k + 1) * difference / p.Length);
    }

    /// <summary>init_quantized_coeffs_elem0: the first envelope point.</summary>
    private void ReadFirstPoint(ref BitReaderLE br, int ch)
    {
        var p = Points(ch, 0);
        Need(ref br);
        int level = Symbol(ref br, Qdm2Tables.Level);
        p[0] = (sbyte)level;
        for (int i = 0; i < 7;)
        {
            Need(ref br);
            int run = Symbol(ref br, Qdm2Tables.Run) + 1;
            if (i + run >= 8) throw SharpFFException.InvalidData("too many levels");
            Need(ref br);
            int difference = Difference(ref br);
            Interpolate(p.Slice(i + 1, run), level, difference);
            level += difference;
            i += run;
        }

        static void Need(ref BitReaderLE br)
        {
            if (br.BitsLeft < 16) throw SharpFFException.InvalidData("levels are cut off");
        }
    }

    /// <summary>init_tone_level_dequantization: what is subtracted from the envelope in groups of bands, bands and single samples.</summary>
    private void ReadLevels(BitReaderLE br)
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            ReadFirstPoint(ref br, ch);
            if (br.BitsLeft >= 16) continue;
            Points(ch, 0).Clear();
            break;
        }

        for (int group = 0; group <= _subSampling; group++)
            for (int ch = 0; ch < _channels; ch++)
                for (int j = 0; j < 8 && br.BitsLeft >= 1; j++)
                {
                    var fine = _fineLevel.AsSpan(((ch * 3 + group) * 8 + j) * 8, 8);
                    if (Bits(ref br, 1) == 0) fine.Clear();
                    else for (int k = 0; k < 8 && br.BitsLeft >= 16; k++) fine[k] = (sbyte)Symbol(ref br, Qdm2Tables.FineLevel);
                }

        for (int sb = 0; sb < _usedBands - 4; sb++)
            for (int ch = 0; ch < _channels && br.BitsLeft >= 16; ch++)
            {
                int level = Symbol(ref br, Qdm2Tables.BandLevel);
                _bandLevel[ch * 26 + sb] = (sbyte)(sb > 19 ? level - 16 : level);
                if (sb <= 19) _groupLevel.AsSpan((ch * 26 + sb) * 8, 8).Fill(-16);
            }

        for (int sb = 0; sb < _usedBands - 5; sb++)
            for (int ch = 0; ch < _channels; ch++)
                for (int j = 0; j < 8 && br.BitsLeft >= 16; j++) _groupLevel[(ch * 26 + sb) * 8 + j] = (sbyte)(Symbol(ref br, Qdm2Tables.GroupLevel) - 32);
    }

    /// <summary>fill_tone_level_array: amplitudes from the envelope and, if they were transmitted, the levels to subtract from it.</summary>
    private void MakeAmplitudes(bool hasLevels)
    {
        bool plain = _newType && !hasLevels;
        var levels = Qdm2Tables.Levels.Slice(_newType ? 0 : 64, 64);
        int least = _newType ? 0 : 1; // a level of 0 is silence in the old type
        Span<int> envelope = stackalloc int[8];
        for (int ch = 0; ch < _channels; ch++)
            for (int sb = 0; sb < _usedBands; sb++)
            {
                BandEnvelope(ch, sb, envelope);
                var amplitude = Amplitude(ch, sb);
                if (plain || sb < 4)
                {
                    for (int i = 0; i < 8; i++)
                        amplitude.Slice(i * 16, 16).Fill(envelope[i] < least ? 0 : levels[envelope[i] & 63]);
                    continue;
                }
                int band = ch * 26 + sb - 4;
                for (int i = 0; i < 8; i++)
                {
                    var fine = _fineLevel.AsSpan(((ch * 3 + Math.Min(sb / 8, 2)) * 8 + i) * 8, 8);
                    int level = envelope[i] - _bandLevel[band] - (sb < 24 ? _groupLevel[band * 8 + i] : 0);
                    var a = amplitude.Slice(i * 16, 16);
                    for (int k = 0; k < fine.Length; k++)
                    {
                        int v = level - fine[k];
                        a[2 * k] = a[2 * k + 1] = v < least ? 0 : levels[v & 63];
                    }
                }
            }
    }

    /// <summary>The envelope of a band in 8 steps, interpolated between two points. Results wrap to 8 bits.</summary>
    private void BandEnvelope(int ch, int sb, Span<int> envelope)
    {
        int point = Qdm2Tables.PointOfBand[_pointSelect * Bands + sb];
        var weights = Qdm2Tables.PointWeight[(_pointSelect * 300 + sb)..];
        int w0 = weights[point * Bands], w1 = 0;
        ReadOnlySpan<sbyte> p0 = Points(ch, point), p1 = p0;
        if (point < Qdm2Tables.LastCoefficient[_pointSelect] - 1)
        {
            p1 = Points(ch, point + 1);
            w1 = weights[(point + 1) * Bands];
        }
        for (int i = 0; i < envelope.Length; i++)
        {
            int v = p1[i] * w1 + p0[i] * w0;
            if (v < 0) v += 0xff;
            envelope[i] = (sbyte)(v / 256);
        }
    }

    // ---------------------------------------------------------------- samples of the filterbank

    /// <summary>build_sb_samples_from_noise.</summary>
    private void MakeNoise(int firstBand, int endBand)
    {
        for (int sb = firstBand; sb < endBand; sb++) MakeNoise(sb);
    }

    private void MakeNoise(int sb)
    {
        WrapNoise();
        for (int ch = 0; ch < _channels; ch++, _noise += Slots)
            Scale(Qdm2Tables.Noise.AsSpan(_noise, Slots), Qdm2Tables.NoiseAttenuation[sb], Amplitude(ch, sb), _bands[ch].AsSpan(sb * Slots, Slots));
    }

    private void WrapNoise()
    {
        if (_noise >= 3840) _noise -= 3840;
    }

    /// <summary>dst = samples * factor * amplitude.</summary>
    private static void Scale(ReadOnlySpan<float> samples, float factor, ReadOnlySpan<float> amplitude, Span<float> dst)
    {
        var f = Vector256.Create(factor);
        for (int i = 0; i + 8 <= dst.Length; i += 8)
            (Vector256.Create(samples.Slice(i, 8)) * f * Vector256.Create(amplitude.Slice(i, 8))).CopyTo(dst.Slice(i, 8));
    }

    /// <summary>synthfilt_build_sb_samples. Samples that are missing at the end of the data are noise.</summary>
    private void ReadSamples(ref BitReaderLE br, bool empty, int firstBand, int endBand)
    {
        if (empty)
        {
            MakeNoise(firstBand, endBand);
            return;
        }
        Span<float> samples = stackalloc float[Slots + 10];
        Span<bool> negative = stackalloc bool[16];
        negative.Clear();
        for (int sb = firstBand; sb < endBand; sb++)
        {
            bool joint = _channels == 2 && sb >= 12 && (sb >= 24 || br.BitsLeft >= 1 && Bits(ref br, 1) != 0);
            if (joint)
            {
                if (br.BitsLeft >= 16)
                    foreach (ref bool n in negative) n = Bits(ref br, 1) != 0;
                Span<byte> a = Methods(0, sb), b = Methods(1, sb);
                for (int j = 0; j < a.Length; j++) a[j] = Math.Max(a[j], b[j]);
                if (!FixMethods(sb))
                {
                    MakeNoise(sb);
                    continue;
                }
            }
            for (int ch = 0; ch < (joint ? 1 : _channels); ch++)
            {
                WrapNoise();
                if (br.BitsLeft <= 0) NoiseSamples(sb, Methods(ch, sb), samples);
                else ReadSamples(ref br, sb, ch, joint, samples);
                Scale(samples[..Slots], 1, Amplitude(ch, sb), _bands[ch].AsSpan(sb * Slots, Slots));
            }
            if (joint)
            {
                for (int j = 0; j < Slots; j++)
                    if (negative[j / 8]) samples[j] = -samples[j];
                Scale(samples[..Slots], 1, Amplitude(1, sb), _bands[1].AsSpan(sb * Slots, Slots));
            }
        }
    }

    /// <summary>All samples of a band are noise; how much of it is used up still depends on the coding methods.</summary>
    private void NoiseSamples(int sb, ReadOnlySpan<byte> methods, Span<float> samples)
    {
        var noise = Qdm2Tables.Noise.AsSpan(_noise, Slots);
        float f = Qdm2Tables.NoiseAttenuation[sb];
        for (int j = 0; j < Slots; j += 8) (Vector256.Create((ReadOnlySpan<float>)noise.Slice(j, 8)) * f).CopyTo(samples.Slice(j, 8));
        int run = Run(methods[0]);
        if (methods.IndexOfAnyExcept(methods[0]) < 0) _noise += (Slots + run - 1) / run * run;
        else
        {
            int j = 0;
            while (j < Slots) j += Run(methods[j / 2]);
            _noise += j;
        }

        static int Run(byte method) => method switch { 8 => 10, 16 => 5, 24 => 3, _ => 1 };
    }

    private void ReadSamples(ref BitReaderLE br, int sb, int ch, bool joint, scoped Span<float> samples)
    {
        var noise = Qdm2Tables.Noise.AsSpan();
        float attenuation = Qdm2Tables.NoiseAttenuation[sb];
        var steps = Qdm2Tables.TwoSteps.Slice(joint ? 3 : 0, 3);
        var methods = Methods(ch, sb);
        bool sparse = Bits(ref br, 1) != 0, first = true;
        float predictor = 0, divisor = 0;
        for (int j = 0; j < Slots;)
        {
            var s = samples.Slice(j, 10);
            int method = methods[j / 2];
            int run = method switch { 8 => 10, 16 => 5, 24 => 3, _ => 1 };
            int needed = method switch { 8 or 16 => 10, 10 => 1, 24 or 34 => 7, 30 => 4, _ => int.MaxValue };
            if (br.BitsLeft < needed)
            {
                for (int k = 0; k < run; k++) s[k] = noise[_noise++] * attenuation;
                j += run;
                continue;
            }
            switch (method)
            {
                case 8:
                    ReadThreeLevels(ref br, sparse, steps, s, 2, Slots - j);
                    for (int k = 1; k < 10; k += 2) s[k] = noise[_noise++] * attenuation;
                    break;
                case 16:
                    ReadThreeLevels(ref br, sparse, steps, s, 1, Slots - j);
                    break;
                case 10:
                    s[0] = (float)((Bits(ref br, 1) != 0 ? -0.81f : 0.81f) - Qdm2Tables.Dither[(sb + 1) * (j + 5 * ch + 1) & 127] * 9.0 / 40.0);
                    break;
                case 24:
                    int n = Bits(ref br, 7);
                    if (n >= 125) throw SharpFFException.InvalidData("Invalid 7bit codeword");
                    (s[0], s[1], s[2]) = ((n / 25 - 2) * 0.5f, (n / 5 % 5 - 2) * 0.5f, (n % 5 - 2) * 0.5f);
                    break;
                case 30:
                    int index = Symbol(ref br, Qdm2Tables.Method30);
                    if (index >= Qdm2Tables.EightSteps.Length) throw SharpFFException.InvalidData($"index {index} out of type30_dequant array");
                    s[0] = Qdm2Tables.EightSteps[index];
                    break;
                case 34 when first:
                    divisor = 1 << Bits(ref br, 2);
                    s[0] = predictor = (float)((Bits(ref br, 5) - 16.0) / 15.0);
                    first = false;
                    break;
                case 34:
                    index = Symbol(ref br, Qdm2Tables.Method34);
                    if (index >= Qdm2Tables.Deltas.Length) throw SharpFFException.InvalidData($"index {index} out of type34_delta array");
                    s[0] = predictor = Qdm2Tables.Deltas[index] / divisor + predictor;
                    break;
            }
            j += run;
        }
    }

    /// <summary>Five samples that are zero, positive or negative: one by one if most are zero, else together in 8 bits.</summary>
    private static void ReadThreeLevels(ref BitReaderLE br, bool sparse, ReadOnlySpan<float> steps, scoped Span<float> s, int distance, int left)
    {
        if (sparse)
        {
            for (int k = 0; k < 5 * distance && k < left; k += distance) s[k] = Bits(ref br, 1) == 0 ? 0 : steps[2 * Bits(ref br, 1)];
            return;
        }
        int n = Bits(ref br, 8);
        if (n >= 243) throw SharpFFException.InvalidData("Invalid 8bit codeword");
        for (int k = 4; k >= 0; k--, n /= 3) s[k * distance] = steps[n % 3];
    }

    /// <summary>fix_coding_method_array, for the merged methods of joint stereo. False if a method is invalid.</summary>
    private bool FixMethods(int sb)
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            int start = (ch * Bands + sb) * 64;
            for (int j = 0; j < 64;)
            {
                byte method = _methods[start + j];
                if (method < 8) return false;
                (int run, byte value) = method switch { 8 => (10, (byte)10), 10 => (1, (byte)16), 16 => (5, (byte)24), 24 => (3, (byte)30), 30 => (1, (byte)30), _ => (1, (byte)8) };
                for (int k = 1; k < run; k++)
                {
                    if (sb + (j + k) / 64 >= Bands || _methods[start + j + k] <= method) continue;
                    var rest = _methods.AsSpan(start + j + k);
                    rest[..Math.Min(Math.Max(k, 3), rest.Length)].Fill(value);
                }
                j += run;
            }
        }
        return true;
    }

    // ---------------------------------------------------------------- output

    /// <summary>qdm2_synthesis_filter for blocks of 8 samples of each band.</summary>
    private void FilterBands(int first, int end)
    {
        if (!_filterbank) return;
        for (int ch = 0; ch < _channels; ch++)
            for (int t = first * 8, n; t < end * 8; t += n)
            {
                n = Math.Min(end * 8 - t, 32);
                MpaDsp.SynthBands(_history[ch], _bands[ch].AsSpan(t), Slots, n, _filtered[ch].AsSpan(t * 128, n * 128));
            }
    }

    /// <summary>Adds the output of the filterbank, of which only every second or fourth sample is used at low sample rates.</summary>
    private void AddBands(ReadOnlySpan<byte> filtered, Span<float> sum)
    {
        int step = 4 >> _subSampling, n = Math.Min(_frameSize, 256 / step);
        for (int block = 0; block < Blocks; block++, filtered = filtered[1024..], sum = sum[_frameSize..])
        {
            var d = sum[..n];
            if (step == 1)
                for (int i = 0; i + 8 <= d.Length; i += 8)
                    (Vector256.Create((ReadOnlySpan<float>)d.Slice(i, 8)) + Vector256.Create(filtered.Slice(4 * i, 32)).AsSingle() * (1 << 23)).CopyTo(d.Slice(i, 8));
            else
                for (int i = 0; i < d.Length; i++) d[i] += (1 << 23) * BinaryPrimitives.ReadSingleLittleEndian(filtered[(4 * step * i)..]);
        }
    }

    private static void Add(ReadOnlySpan<float> s, Span<float> d)
    {
        int i = 0;
        for (; i + 8 <= d.Length; i += 8) (Vector256.Create((ReadOnlySpan<float>)d.Slice(i, 8)) + Vector256.Create(s.Slice(i, 8))).CopyTo(d.Slice(i, 8));
        for (; i < d.Length; i++) d[i] += s[i];
    }

    /// <summary>Interleaves (if there are two channels) and converts to 16 bits with soft clipping.</summary>
    private void Convert(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<byte> dst)
    {
        var limit = Vector256.Create(Qdm2Tables.SoftClip);
        int i = 0, size = 2 * _channels;
        for (; i + 8 <= left.Length; i += 8)
        {
            var a = Vector256.ConvertToInt32Native(Vector256.Create(left.Slice(i, 8)));
            var b = Vector256.ConvertToInt32Native(Vector256.Create(right.Slice(i, 8)));
            if (Vector256.GreaterThanAny(a, limit) || Vector256.LessThanAny(a, -limit) || Vector256.GreaterThanAny(b, limit) || Vector256.LessThanAny(b, -limit))
                (a, b) = (Clip(a), Clip(b));
            if (size == 4) (a & Vector256.Create(0xffff) | b << 16).AsByte().CopyTo(dst.Slice(4 * i, 32));
            else Vector128.Narrow(a.GetLower(), a.GetUpper()).AsByte().CopyTo(dst.Slice(2 * i, 16));
        }
        for (; i < left.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(dst[(size * i)..], (short)Clip(float.ConvertToIntegerNative<int>(left[i])));
            if (size == 4) BinaryPrimitives.WriteInt16LittleEndian(dst[(size * i + 2)..], (short)Clip(float.ConvertToIntegerNative<int>(right[i])));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector256<int> Clip(Vector256<int> v)
    {
        for (int i = 0; i < 8; i++) v = v.WithElement(i, Clip(v[i]));
        return v;
    }

    private static int Clip(int v) => v switch
    {
        > Qdm2Tables.HardClip => 32767,
        > Qdm2Tables.SoftClip => Qdm2Tables.Clipped[v - Qdm2Tables.SoftClip],
        < -Qdm2Tables.HardClip => -32767,
        < -Qdm2Tables.SoftClip => -Qdm2Tables.Clipped[-v - Qdm2Tables.SoftClip],
        _ => v,
    };
}
