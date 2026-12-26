// Port of libavcodec/qdmc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.QDesign;

/// <summary>
/// QDesign Music Codec 1: a frame is 32 subframes, each the inverse FFT of noise in frequency bands and of tones that last for
/// several subframes. Spectra are stored as pairs (imaginary, real), the order in which the noise generator makes them.
/// </summary>
internal sealed class QdmcDecoder : Decoder
{
    private const int MaxTones = 8192, Groups = 5, Subframes = 32, MaxBands = 19, MaxFft = 512;

    private readonly record struct Tone(byte Offset, byte Channel, byte Phase, short Frequency, short Amplitude);

    private readonly int _channels, _frameBits, _frameSize, _subframeSize, _blockSize, _bands;
    private readonly short[] _nodes;
    private readonly Fft _fft;
    private readonly int _fftSize;

    /// <summary>The triangle of each noise band, every value twice.</summary>
    private readonly float[][] _bandShapes;
    /// <summary>Per channel and band: indices of the amplitude for 16 pairs of subframes.</summary>
    private readonly byte[] _noise = new byte[2 * MaxBands * 17];
    private readonly float[][] _noiseLevels;
    private readonly float[] _random;
    private uint _seed;

    private readonly Tone[][] _tones = new Tone[Groups][];
    private readonly int[] _toneCount = new int[Groups], _toneNext = new int[Groups];

    /// <summary>Per channel the spectra of 64 subframes, a ring of two frames.</summary>
    private readonly float[][] _spectra;
    private int _ring;
    private readonly float[] _re = new float[MaxFft], _im = new float[MaxFft], _overlap;
    private PtsCorrection _timestamps = new();

    /// <summary>For each of 512 angles (sin, cos, -sin, -cos): what a tone adds to its bin and the next one.</summary>
    private static readonly Vector128<float>[] s_waves = MakeWaves();
    private static readonly float[] s_sine = [.. Enumerable.Range(0, 512).Select(static i => (float)Math.Sin(2f * i * Math.PI * 0.001953125f))];

    private static Vector128<float>[] MakeWaves()
    {
        var w = new Vector128<float>[512];
        for (int i = 0; i < 512; i++)
        {
            float s = (float)Math.Sin(2f * i * Math.PI * 0.001953125f), c = (float)Math.Sin(2f * (i + 128 & 511) * Math.PI * 0.001953125f);
            w[i] = Vector128.Create(s, c, -s, -c);
        }
        return w;
    }

    public QdmcDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length < 48) throw SharpFFException.InvalidData("extradata missing or truncated");
        while (x.Length > 8 && !x.StartsWith("frmaQDMC"u8)) x = x[1..];
        x = x[8..];
        if (x.Length < 36) throw SharpFFException.InvalidData($"not enough extradata ({x.Length})");
        int size = Next(ref x);
        if (size > x.Length) throw SharpFFException.InvalidData($"extradata size too small, {x.Length} < {size}");
        if (!x.StartsWith("QDCA"u8)) throw SharpFFException.InvalidData("invalid extradata, expecting QDCA");
        x = x[8..];

        _channels = Next(ref x);
        if (_channels is < 1 or > 2) throw SharpFFException.InvalidData("invalid number of channels");
        Par.ChannelLayout = _channels == 2 ? ChannelLayout.Stereo : ChannelLayout.Mono;
        Par.SampleRate = Next(ref x);
        Par.BitRate = (uint)Next(ref x);
        x = x[4..];
        int fftSize = Next(ref x), order = MathUtil.Log2((uint)fftSize) + 1;
        _blockSize = Next(ref x);
        if ((uint)_blockSize >= 1u << 28) throw SharpFFException.InvalidData($"data block size too large ({(uint)_blockSize})");

        (_frameBits, int unit) = Par.SampleRate switch { >= 32000 => (13, 28000), >= 16000 => (12, 20000), _ => (11, 16000) };
        _frameSize = Par.FrameSize = 1 << _frameBits;
        _subframeSize = _frameSize / Subframes;
        if (_channels == 2) unit = 3 * unit / 2;
        int layout = QdmcTables.BandLayout[(int)Math.Min(6, (long)Math.Floor(Par.BitRate * 3.0 / unit + 0.5))];
        if (order is < 7 or > 9) throw SharpFFException.NotSupported($"Unknown FFT order {order}");
        if (fftSize != 1 << order - 1) throw SharpFFException.InvalidData($"FFT size {fftSize} not power of 2.");
        _fftSize = 1 << order;
        _fft = new(_fftSize, inverse: true);
        Par.SampleFormat = SampleFormat.S16;

        _nodes = QdmcTables.Nodes(layout).ToArray();
        _bands = _nodes.Length - 2;
        _bandShapes = new float[_bands][];
        for (int i = 0; i < _bands; i++) _bandShapes[i] = Triangle(_nodes[i], _nodes[i + 1], _nodes[i + 2]);
        for (int i = 0; i < Groups; i++) _tones[i] = new Tone[MaxTones];
        _noiseLevels = [new float[2 * _subframeSize], new float[2 * _subframeSize]];
        _random = new float[2 * _subframeSize + 2];
        _spectra = [new float[2 * Subframes * 2 * _subframeSize], new float[2 * Subframes * 2 * _subframeSize]];
        _overlap = new float[2 * _subframeSize];

        static int Next(ref ReadOnlySpan<byte> x)
        {
            int v = BinaryPrimitives.ReadInt32BigEndian(x);
            x = x[4..];
            return v;
        }
    }

    /// <summary>make_noises: rises from the first node to the second, falls to the third. The part above the spectrum is cut off.</summary>
    private float[] Triangle(int start, int peak, int end)
    {
        var t = new float[2 * Math.Max(0, Math.Min(end, _subframeSize) - start)];
        for (int i = 0; i < t.Length; i++)
        {
            int k = start + i / 2;
            t[i] = k < peak ? (k - start) / (float)(peak - start) : (end - k) / (float)(end - peak);
        }
        return t;
    }

    protected override void ResetState()
    {
        Silence();
        _timestamps = new();
    }

    private void Silence()
    {
        Array.Clear(_overlap);
        Array.Clear(_spectra[0]);
        Array.Clear(_spectra[1]);
        (_ring, _seed) = (0, 0);
    }

    protected override void Decode(Packet pkt)
    {
        for (int pos = 0; pos < pkt.Size; pos += _blockSize)
        {
            if (pkt.Size - pos < Math.Max(_blockSize, 1)) throw SharpFFException.InvalidData("incomplete block");
            var f = NewFrame();
            try
            {
                f.AllocAudio(SampleFormat.S16, Par.ChannelLayout, _frameSize, Par.SampleRate);
                DecodeFrame(pkt.PaddedData[pos..], f.AudioData(0));
            }
            catch
            {
                Recycle(f);
                Silence();
                throw;
            }
            SetTiming(f, pkt);
            if (pos > 0) f.Pts = f.PktDts = FFConst.NoPts;
            f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
            f.IsKey = true;
            Output(f);
            if (_blockSize == 0) return;
        }
    }

    private void DecodeFrame(ReadOnlySpan<byte> data, Span<byte> dst)
    {
        var br = new BitReaderLE(data, _blockSize);
        CheckLabel(ref br, data);
        Array.Clear(_toneCount);
        Array.Clear(_toneNext);
        _ring ^= Subframes;
        ReadNoise(ref br);
        ReadTones(ref br);

        int bytes = 2 * _subframeSize * _channels;
        for (int n = 0; n < Subframes; n++, dst = dst[bytes..])
        {
            for (int ch = 0; ch < _channels; ch++)
            {
                if ((n & 1) == 0) MixNoiseLevels(ch, n / 2);
                AddNoise(_noiseLevels[ch], Spectrum(ch, n));
            }
            AddTones(n);
            Transform(n);
            Overlap(dst[..bytes]);
        }
    }

    private Span<float> Spectrum(int ch, int n) => _spectra[ch].AsSpan((_ring + n) * 2 * _subframeSize, 2 * _subframeSize);

    // ---------------------------------------------------------------- bitstream

    /// <summary>skip_label: "QMC\x01" and the sum of the bytes that follow.</summary>
    private void CheckLabel(ref BitReaderLE br, ReadOnlySpan<byte> data)
    {
        uint label = br.Read(32), sum = br.Read(16), actual = 226;
        if (_blockSize > 6) foreach (byte b in data[6.._blockSize]) actual += b;
        if (label != 0x01434D51 || (ushort)actual != sum) throw SharpFFException.InvalidData("invalid label or checksum");
    }

    private static int ReadSymbol(ref BitReaderLE br, Vlc vlc)
    {
        if (br.BitsLeft < 1) throw SharpFFException.InvalidData("no bits left");
        int v = br.ReadVlc(vlc);
        return v >= 0 ? v : (int)br.Read((int)br.Read(3) + 1);
    }

    /// <summary>A symbol that selects a range, and the position in it.</summary>
    private static int ReadLong(ref BitReaderLE br, Vlc vlc)
    {
        int v = ReadSymbol(ref br, vlc);
        if (v >= QdmcTables.Prefix.Length) throw SharpFFException.InvalidData("invalid prefix");
        return QdmcTables.Prefix[v] + (int)br.Read(v >> 2);
    }

    /// <summary>Zigzag, but -v/2 for even codes.</summary>
    private static int ReadDelta(ref BitReaderLE br)
    {
        int v = ReadSymbol(ref br, QdmcTables.Noise);
        return (v & 1) != 0 ? (v + 1) / 2 : -(v / 2);
    }

    /// <summary>read_noise_data: the amplitudes are given at some of the 16 times, the others are interpolated.</summary>
    private void ReadNoise(ref BitReaderLE br)
    {
        for (int ch = 0; ch < _channels; ch++)
            for (int band = 0; band < _bands; band++)
            {
                var levels = _noise.AsSpan(17 * (MaxBands * ch + band), 17);
                int last = ReadDelta(ref br);
                levels[0] = (byte)(last - 1);
                for (int j = 0; j < 15;)
                {
                    int length = ReadLong(ref br, QdmcTables.NoiseLength) + 1, value = last + ReadDelta(ref br);
                    if (j + 1 + length > 16) throw SharpFFException.InvalidData("invalid noise segment");
                    for (int k = 1; k <= length; k++) levels[j + k] = (byte)(last + k * (value - last) / length - 1);
                    last = value;
                    j += length;
                }
            }
    }

    /// <summary>read_wave_data: tones of the five durations, ordered by time and frequency.</summary>
    private void ReadTones(ref BitReaderLE br)
    {
        for (int group = 0; group < Groups; group++)
        {
            int size = 1 << _frameBits - group - 1, bits = 4 - group, position = 0, offset = 0;
            for (int frequency = 0; ;)
            {
                frequency += 1 + ReadLong(ref br, QdmcTables.Frequency);
                while (frequency >= size - 1)
                {
                    frequency += 2 - size;
                    position += size;
                    offset += 1 << bits;
                }
                if (position >= _frameSize) break;

                int stereo = _channels > 1 ? (int)br.Read(2) : 0;
                int amplitude = ReadSymbol(ref br, QdmcTables.ToneAmplitude), phase = (int)br.Read(3), amplitude2 = 0, phase2 = 0;
                if (stereo > 1)
                {
                    amplitude2 = amplitude - ReadSymbol(ref br, QdmcTables.AmplitudeDifference);
                    phase2 = phase - ReadSymbol(ref br, QdmcTables.PhaseDifference);
                    if (phase2 < 0) phase2 += 8;
                }
                if ((frequency >> bits) + 1 >= _subframeSize) continue;
                AddTone(group, new((byte)offset, (byte)(stereo & 1), (byte)phase, (short)frequency, (short)amplitude));
                if (stereo > 1) AddTone(group, new((byte)offset, (byte)(~stereo & 1), (byte)phase2, (short)frequency, (short)amplitude2));
            }
        }
    }

    private void AddTone(int group, Tone t)
    {
        if (t.Amplitude > 0 && _toneCount[group] < MaxTones) _tones[group][_toneCount[group]++] = t;
    }

    // ---------------------------------------------------------------- spectrum

    /// <summary>lin_calc for all bands: the amplitude of the noise at every frequency.</summary>
    private void MixNoiseLevels(int ch, int time)
    {
        var levels = _noiseLevels[ch].AsSpan();
        levels.Clear();
        for (int band = 0; band < _bands && _nodes[band] <= _subframeSize - 1; band++)
        {
            int index = _noise[17 * (MaxBands * ch + band) + time];
            if (index == 0) continue;
            float scale = 0.5f * QdmcTables.Amplitude[index & 63];
            ReadOnlySpan<float> shape = _bandShapes[band];
            var dst = levels.Slice(2 * _nodes[band], shape.Length);
            int i = 0;
            for (; i + 8 <= dst.Length; i += 8)
            {
                var d = dst.Slice(i, 8);
                (Vector256.Create((ReadOnlySpan<float>)d) + scale * Vector256.Create(shape.Slice(i, 8))).CopyTo(d);
            }
            for (; i < dst.Length; i++) dst[i] += scale * shape[i];
        }
    }

    private const uint Multiplier = 214013, Increment = 2531011;

    /// <summary>Multiplier and increment for n steps of the generator at once.</summary>
    private static (uint, uint) Steps(int n)
    {
        uint a = 1, c = 0;
        for (; n > 0; n--) (a, c) = (a * Multiplier, c * Multiplier + Increment);
        return (a, c);
    }

    private static readonly Vector256<uint> s_multipliers = Vector256.Create((ReadOnlySpan<uint>)[.. Enumerable.Range(1, 8).Select(static n => Steps(n).Item1)]),
        s_increments = Vector256.Create((ReadOnlySpan<uint>)[.. Enumerable.Range(1, 8).Select(static n => Steps(n).Item2)]);

    /// <summary>
    /// add_noise: every bin from the third to the last but one gets a random value; the next bin gets the same with the opposite sign.
    /// </summary>
    private void AddNoise(ReadOnlySpan<float> levels, Span<float> spectrum)
    {
        // element i + 2 of random belongs to element i of the spectrum
        int n = spectrum.Length;
        var random = _random.AsSpan(0, n + 2);
        levels = levels[..n];
        var state = Vector256.Create(_seed) * s_multipliers + s_increments;
        var (multiplier, increment) = (Vector256.Create(s_multipliers[7]), Vector256.Create(s_increments[7]));
        Vector256<int> mask = Vector256.Create(0x7FFF);
        Vector256<float> middle = Vector256.Create(16384f), unit = Vector256.Create(0.000030517578f);
        for (int i = 4; i + 8 <= n; i += 8) // n is a multiple of 8: the last four values are extra
        {
            var r = (Vector256.ConvertToSingle((state >>> 16).AsInt32() & mask) - middle) * unit * Vector256.Create(levels.Slice(i, 8));
            r.CopyTo(random.Slice(i + 2, 8));
            state = state * multiplier + increment;
        }
        // the four elements before the last pair
        var last = (Vector128.ConvertToSingle((state.GetLower() >>> 16).AsInt32() & mask.GetLower()) - middle.GetLower()) * unit.GetLower() * Vector128.Create(levels.Slice(n - 4, 4));
        random[n - 2] = last[0];
        random[n - 1] = last[1];
        random[n] = random[n + 1] = 0; // the last bin gets none of its own
        _seed = state[1];

        random[4] = random[5] = 0;
        for (int i = 0; i + 8 <= n; i += 8)
        {
            var d = spectrum.Slice(i, 8);
            (Vector256.Create((ReadOnlySpan<float>)d) - Vector256.Create((ReadOnlySpan<float>)random.Slice(i, 8)) + Vector256.Create((ReadOnlySpan<float>)random.Slice(i + 2, 8))).CopyTo(d);
        }
    }

    private void AddTones(int n)
    {
        for (int group = 0; group < Groups; group++)
        {
            ReadOnlySpan<Tone> tones = _tones[group].AsSpan(0, _toneCount[group]);
            int next = _toneNext[group];
            for (; next < tones.Length && tones[next].Offset <= n; next++)
                if (group < Groups - 1) AddLongTone(tones[next], group);
                else AddShortTone(tones[next]);
            _toneNext[group] = next;
        }
    }

    /// <summary>add_wave: a tone with a sine envelope over 31, 15, 7 or 3 subframes.</summary>
    private void AddLongTone(Tone t, int group)
    {
        int bits = 4 - group, position = t.Frequency >> bits, stride = 2 * _subframeSize, step = 2 * t.Frequency + 1 << 7 - bits;
        int angle = (t.Phase << 6) - (2 * position + 1 << 7);
        float amplitude = QdmcTables.Amplitude[t.Amplitude & 63];
        Span<float> spectra = _spectra[t.Channel];
        ReadOnlySpan<Vector128<float>> waves = s_waves;
        ReadOnlySpan<float> sine = s_sine;
        int at = ((_ring + t.Offset) * _subframeSize + position) * 2;
        for (int j = 1; j < 1 << bits + 1; j++)
        {
            angle += step;
            var bins = spectra.Slice(at, 4);
            (Vector128.Create((ReadOnlySpan<float>)bins) + Vector128.Create(amplitude * sine[(j << 3 + group) & 511]) * waves[angle & 511]).CopyTo(bins);
            at += stride;
            if (at >= spectra.Length) at -= spectra.Length;
        }
    }

    /// <summary>add_wave0: a tone in a single subframe.</summary>
    private void AddShortTone(Tone t)
    {
        var bins = Spectrum(t.Channel, t.Offset).Slice(2 * t.Frequency, 4);
        (Vector128.Create((ReadOnlySpan<float>)bins) + Vector128.Create(QdmcTables.Amplitude[t.Amplitude & 63]) * s_waves[t.Phase << 6 & 511]).CopyTo(bins);
    }

    // ---------------------------------------------------------------- output

    /// <summary>
    /// Only the real part of the inverse FFT of each spectrum X is used, which is the inverse FFT of (X[k] + conj X[-k]) / 2. One transform
    /// can therefore do two channels: the left one becomes its real part, the right one its imaginary part.
    /// </summary>
    private void Transform(int n)
    {
        Span<float> left = Spectrum(0, n), right = Spectrum(1, n), re = _re.AsSpan(0, _fftSize), im = _im.AsSpan(0, _fftSize);
        re.Clear();
        im.Clear();
        int bins = Math.Min(_subframeSize, _fftSize), k = 1;
        re[0] = left[1];
        im[0] = right[1];
        if (2 * bins == _fftSize && Vector256.IsHardwareAccelerated)
        {
            var half = Vector256.Create(0.5f);
            k = 8;
            Combine(left, right, re, im, 1, 8);
            for (; k + 8 <= bins; k += 8)
            {
                Deinterleave(left.Slice(2 * k, 16), out var li, out var lr);
                Deinterleave(right.Slice(2 * k, 16), out var ri, out var rr);
                ((lr - ri) * half).CopyTo(re.Slice(k, 8));
                ((li + rr) * half).CopyTo(im.Slice(k, 8));
                Reverse((lr + ri) * half).CopyTo(re.Slice(_fftSize - k - 7, 8));
                Reverse((rr - li) * half).CopyTo(im.Slice(_fftSize - k - 7, 8));
            }
        }
        Combine(left, right, re, im, k, bins);
        left.Clear();
        right.Clear();
        _fft.TransformSplit(re, im);
    }

    private static void Combine(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> re, Span<float> im, int start, int end)
    {
        for (int k = start; k < end; k++)
        {
            float li = left[2 * k], lr = left[2 * k + 1], ri = right[2 * k], rr = right[2 * k + 1];
            int mirror = re.Length - k;
            re[k] += (lr - ri) * 0.5f;
            im[k] += (li + rr) * 0.5f;
            re[mirror] += (lr + ri) * 0.5f;
            im[mirror] += (rr - li) * 0.5f;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Deinterleave(ReadOnlySpan<float> s, out Vector256<float> even, out Vector256<float> odd)
    {
        Vector256<float> a = Vector256.Create(s[..8]), b = Vector256.Create(s.Slice(8, 8));
        Vector256<float> lo = Vector256.Shuffle(a, Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7)), hi = Vector256.Shuffle(b, Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7));
        even = Vector256.Create(lo.GetLower(), hi.GetLower());
        odd = Vector256.Create(lo.GetUpper(), hi.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Reverse(Vector256<float> v) => Vector256.Shuffle(v, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));

    /// <summary>Adds the first half of the transform to the second half of the one before, which is the output, and keeps the second half.</summary>
    private void Overlap(Span<byte> dst)
    {
        int n = _subframeSize;
        ReadOnlySpan<float> left = _re.AsSpan(0, n), right = _im.AsSpan(0, n), leftBefore = _overlap.AsSpan(0, n), rightBefore = _overlap.AsSpan(n, n);
        if (_channels == 1)
            for (int i = 0; i + 16 <= n; i += 16) Vector256.Narrow(Pcm(left, leftBefore, i), Pcm(left, leftBefore, i + 8)).AsByte().CopyTo(dst.Slice(2 * i, 32));
        else
            for (int i = 0; i + 8 <= n; i += 8)
                (Pcm(left, leftBefore, i) & Vector256.Create(0xFFFF) | Pcm(right, rightBefore, i) << 16).AsByte().CopyTo(dst.Slice(4 * i, 32));
        _re.AsSpan(n, n).CopyTo(_overlap);
        _im.AsSpan(n, n).CopyTo(_overlap.AsSpan(n));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pcm(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int i)
    {
        var sum = Vector256.Create(a.Slice(i, 8)) + Vector256.Create(b.Slice(i, 8));
        return Vector256.ConvertToInt32(Vector256.Min(Vector256.Max(sum, Vector256.Create((float)short.MinValue)), Vector256.Create((float)short.MaxValue)));
    }
}
