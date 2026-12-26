// Port of libavcodec/wavpack.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.SwResample;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class WavPackDecoder : Decoder
{
    private const int HeaderSize = 32, MaxTerms = 16, MaxSamples = 150000, Prefix = WavPackDecorrelation.Prefix;
    private const uint Mono = 4, HybridMode = 8, JointStereo = 0x10, FloatData = 0x80, HybridBitrate = 0x200, SingleBlock = 0x1800, FalseStereo = 0x40000000, DsdData = 0x80000000;
    private const int ShiftOnes = 1, ShiftSame = 2, ShiftSent = 4, ZeroSent = 8, ZeroSign = 0x10;
    private static ReadOnlySpan<int> Rates => [6000, 8000, 9600, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000, 192000, 0];

    private readonly WavPackTerm[] _terms = new WavPackTerm[MaxTerms];
    private readonly WavPackChannel[] _ch = new WavPackChannel[2];
    private readonly bool _rawDsd;
    private int[] _left = [], _right = [];
    private int _samples, _chOffset;

    private WavPackDsd? _dsd;
    private Resampler? _swr;
    private Frame? _dsdFrame;
    private int _dsdChannels;

    // int32 and float post-processing of the current block
    private int _extraBits, _and, _or, _shift, _postShift, _clipMin, _clipMax, _floatFlag, _floatShift, _floatMaxExp;
    private bool _hybrid;

    public WavPackDecoder(CodecParameters par, CodecOptions options) : base(par, options) =>
        _rawDsd = options.TryGetValue("request_sample_fmt", out var f) && f == "dsd";

    protected override void ResetState() => ResetDsd();

    private void ResetDsd()
    {
        _swr?.Dispose();
        _swr = null;
        _dsdChannels = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ResetDsd();
            _dsdFrame?.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void Decode(Packet pkt)
    {
        var buf = pkt.PaddedData;
        int left = pkt.Size, block = 0;
        if (left <= HeaderSize) throw SharpFFException.InvalidData("packet too small");
        _chOffset = 0;
        _samples = BinaryPrimitives.ReadInt32LittleEndian(buf[20..]);
        bool dsd = (BinaryPrimitives.ReadUInt32LittleEndian(buf[24..]) & DsdData) != 0;
        if (_samples is <= 0 or > MaxSamples) throw SharpFFException.InvalidData($"Invalid number of samples: {_samples}");
        var frame = NewFrame();
        try
        {
            while (left > HeaderSize)
            {
                int size = BinaryPrimitives.ReadInt32LittleEndian(buf[4..]) - 12;
                buf = buf[20..];
                left -= 20;
                if (size <= 0 || size > left) throw SharpFFException.InvalidData($"Block {block} has invalid size (size {size} vs. {left} bytes left)");
                DecodeBlock(frame, buf, size, dsd, pkt.Size);
                block++;
                buf = buf[size..];
                left -= size;
            }
            if (_chOffset != Par.ChannelLayout.Channels) throw SharpFFException.InvalidData("Not enough channels coded in a packet.");
            if (_swr is { } swr) swr.Convert(_dsdFrame, frame, _samples);
            SetTiming(frame, pkt);
            Output(frame);
            frame = null;
        }
        finally { if (frame is not null) Recycle(frame); }
    }

    /// <summary>GetByteContext: reads past the end return 0.</summary>
    private ref struct Bytes(ReadOnlySpan<byte> d)
    {
        public ReadOnlySpan<byte> D = d;
        public uint Read(int n)
        {
            uint v = 0;
            if (D.Length < n) { D = []; return 0; }
            for (int i = 0; i < n; i++) v |= (uint)D[i] << (8 * i);
            D = D[n..];
            return v;
        }
        public void Skip(int n) => D = D[Math.Min(n, D.Length)..];
        public int Exp2() => WavPackMath.Exp2((short)Read(2));
    }

    /// <summary>wavpack_decode_block; buf continues behind the block and is padded.</summary>
    private void DecodeBlock(Frame frame, ReadOnlySpan<byte> buf, int bufSize, bool dsdPacket, int packetSize)
    {
        var gb = new Bytes(buf[..bufSize]);
        _terms.AsSpan().Clear();
        _ch.AsSpan().Clear();
        _extraBits = _and = _or = _shift = 0;
        int samples = (int)gb.Read(4);
        if (samples != _samples) throw SharpFFException.InvalidData($"Mismatching number of samples in a sequence: {_samples} and {samples}");
        uint flags = gb.Read(4);
        var fmt = (flags & DsdData) != 0 ? _rawDsd ? SampleFormat.Dsd : SampleFormat.FltP : (flags & FloatData) != 0 ? SampleFormat.FltP : (flags & 3) <= 1 ? SampleFormat.S16P : SampleFormat.S32P;
        if (_chOffset != 0 && Par.SampleFormat != fmt) throw SharpFFException.InvalidData("sample format changes within a packet");
        int bpp = fmt.BytesPerSample, origBits = ((int)(flags & 3) + 1) << 3;
        bool stereo = (flags & Mono) == 0, stereoIn = stereo && (flags & FalseStereo) == 0, bitrate = (flags & HybridBitrate) != 0;
        int si = stereoIn ? 1 : 0;
        _hybrid = (flags & HybridMode) != 0;
        _postShift = bpp * 8 - origBits + ((int)(flags >> 13) & 0x1F);
        if (_postShift is < 0 or > 31) throw SharpFFException.InvalidData("invalid shift");
        _clipMax = (int)((1L << (origBits - 1)) - 1);
        _clipMin = (int)(-1L << (origBits - 1));
        uint crc = gb.Read(4);

        ReadOnlySpan<byte> pcm = default, extra = default, dsd = default;
        int pcmSize = 0, extraSize = 0, terms = 0, chan = 0, customRate = 0, rateX = 1, dsdMode = 0;
        bool gotTerms = false, gotWeights = false, gotSamples = false, gotEntropy = false, gotHybrid = false, gotFloat = false, gotPcm = false, gotExtra = false, gotDsd = false;
        uint chMask = 0;
        while (gb.D.Length != 0)
        {
            int id = (int)gb.Read(1), size = (int)gb.Read(1);
            if ((id & 0x80) != 0) size |= (int)gb.Read(2) << 8;
            size <<= 1;
            int full = size;
            if ((id & 0x40) != 0) size--;
            if (size < 0) { Log.Error($"Got incorrect block {id:X2} with size {size}"); break; }
            if (gb.D.Length < full) { Log.Error($"Block size {size} is out of bounds"); break; }
            // the C code leaves some rejected blocks unread, so that they are parsed as blocks again
            switch (id & 0x3F)
            {
                case 2:
                    if (size > MaxTerms) { Log.Error("Too many decorrelation terms"); terms = 0; gb.Skip(full); continue; }
                    terms = size;
                    for (int i = terms - 1; i >= 0; i--)
                    {
                        int val = (int)gb.Read(1);
                        (_terms[i].Value, _terms[i].Delta) = ((val & 0x1F) - 5, val >> 5);
                    }
                    gotTerms = true;
                    break;
                case 3:
                    if (!gotTerms) { Log.Error("No decorrelation terms met"); continue; }
                    int weights = size >> si;
                    if (weights > terms) { Log.Error("Too many decorrelation weights"); gb.Skip(full); continue; }
                    for (int i = 0; i < weights; i++)
                    {
                        ref var t = ref _terms[terms - i - 1];
                        t.WeightA = Weight(ref gb);
                        if (stereoIn) t.WeightB = Weight(ref gb);
                    }
                    gotWeights = true;
                    break;
                case 4:
                    if (!gotTerms) { Log.Error("No decorrelation terms met"); continue; }
                    for (int i = terms - 1, used = 0; i >= 0 && used < size; i--)
                    {
                        ref var t = ref _terms[i];
                        if (t.Value > 8)
                        {
                            (t.A[0], t.A[1]) = (gb.Exp2(), gb.Exp2());
                            if (stereoIn) (t.B[0], t.B[1]) = (gb.Exp2(), gb.Exp2());
                            used += 4 << si;
                        }
                        else if (t.Value < 0)
                        {
                            (t.A[0], t.B[0]) = (gb.Exp2(), gb.Exp2());
                            used += 4;
                        }
                        else
                        {
                            for (int j = 0; j < t.Value; j++)
                            {
                                t.A[j] = gb.Exp2();
                                if (stereoIn) t.B[j] = gb.Exp2();
                            }
                            used += t.Value * 2 << si;
                        }
                    }
                    gotSamples = true;
                    break;
                case 5:
                    if (size != 6 << si) { Log.Error($"Entropy vars size should be {6 << si}, got {size}."); gb.Skip(full); continue; }
                    for (int j = 0; j <= si; j++) (_ch[j].Median0, _ch[j].Median1, _ch[j].Median2) = (gb.Exp2(), gb.Exp2(), gb.Exp2());
                    gotEntropy = true;
                    break;
                case 6:
                    if (bitrate)
                        for (int i = 0; i <= si; i++, size -= 2) _ch[i].SlowLevel = gb.Exp2();
                    for (int i = 0; i <= si; i++, size -= 2) _ch[i].BitrateAcc = gb.Read(2) << 16;
                    for (int i = 0; i <= si; i++) _ch[i].BitrateDelta = size > 0 ? (uint)gb.Exp2() : 0;
                    gotHybrid = true;
                    break;
                case 8:
                    if (size != 4) { Log.Error($"Invalid FLOATINFO, size = {size}"); gb.Skip(full); continue; }
                    (_floatFlag, _floatShift, _floatMaxExp) = ((int)gb.Read(1), (int)gb.Read(1), (int)gb.Read(1));
                    if (_floatShift > 31) { Log.Error($"Invalid FLOATINFO, shift = {_floatShift} (> 31)"); _floatShift = 0; continue; }
                    gotFloat = true;
                    gb.Skip(1);
                    break;
                case 9:
                    if (size != 4)
                    {
                        Log.Error($"Invalid INT32INFO, size = {size}");
                        gb.Skip(Math.Max(full - 4, 0));
                        continue;
                    }
                    int v0 = (int)gb.Read(1), v1 = (int)gb.Read(1), v2 = (int)gb.Read(1), v3 = (int)gb.Read(1);
                    if (v0 > 30) { Log.Error($"Invalid INT32INFO, extra_bits = {v0} (> 30)"); continue; }
                    _extraBits = v0;
                    if (v1 != 0) _shift = v1;
                    if (v2 != 0) (_and, _or, _shift) = (1, 1, v2);
                    if (v3 != 0) (_and, _shift) = (1, v3);
                    if (_shift > 31) { Log.Error($"Invalid INT32INFO, shift = {_shift} (> 31)"); _and = _or = _shift = 0; continue; }
                    // the original decoder treats 32-bit lossy sound as 24-bit in order to clip properly
                    if (_hybrid && bpp == 4 && _postShift < 8 && _shift > 8)
                    {
                        _postShift += 8;
                        _shift -= 8;
                        _clipMax >>= 8;
                        _clipMin >>= 8;
                    }
                    break;
                case 10:
                    pcm = buf[(bufSize - gb.D.Length)..];
                    (pcmSize, gotPcm) = (size, true);
                    gb.Skip(size);
                    break;
                case 12:
                    if (size <= 4) { Log.Error($"Invalid EXTRABITS, size = {size}"); gb.Skip(size); continue; }
                    extra = buf[(bufSize - gb.D.Length)..];
                    (extraSize, gotExtra) = (size, true);
                    gb.Skip(size);
                    break;
                case 13:
                    if (size <= 1) throw SharpFFException.InvalidData("Insufficient channel information");
                    chan = (int)gb.Read(1);
                    switch (size - 2)
                    {
                        case 0 or 1 or 2 or 3: chMask = gb.Read(size - 1); break;
                        case 4 or 5:
                            gb.Skip(1);
                            chan = (chan | (int)(gb.Read(1) & 0xF) << 8) + 1;
                            chMask = gb.Read(size - 3);
                            break;
                        default: Log.Error($"Invalid channel info size {size}"); break;
                    }
                    break;
                case 14:
                    if (size < 2) { Log.Error($"Invalid DSD_DATA, size = {size}"); gb.Skip(full); continue; }
                    rateX = (int)gb.Read(1);
                    if (rateX > 30) throw SharpFFException.InvalidData("invalid DSD rate");
                    rateX = 1 << rateX;
                    dsdMode = (int)gb.Read(1);
                    if (dsdMode is not (0 or 1 or 3)) throw SharpFFException.InvalidData($"Invalid DSD encoding mode: {dsdMode}");
                    dsd = gb.D[..(size - 2)];
                    gotDsd = true;
                    gb.Skip(size - 2);
                    break;
                case 0x27:
                    if (size != 3) throw SharpFFException.InvalidData("Invalid custom sample rate.");
                    customRate = (int)gb.Read(3);
                    break;
                default: gb.Skip(size); break;
            }
            if ((id & 0x40) != 0) gb.Skip(1);
        }

        if (gotPcm)
        {
            if (!gotTerms || !gotWeights || !gotSamples || !gotEntropy) throw SharpFFException.InvalidData("No block with decorrelation terms, weights, samples or entropy info");
            if (_hybrid && !gotHybrid) throw SharpFFException.InvalidData("Hybrid config not found");
            if (!gotFloat && fmt == SampleFormat.FltP) throw SharpFFException.InvalidData("Float information not found");
            if (gotExtra && fmt != SampleFormat.FltP && extraSize * 8 - 32 < samples * _extraBits << si)
            {
                Log.Error("Too small EXTRABITS");
                gotExtra = false;
            }
        }
        if (!gotPcm && !gotDsd) throw SharpFFException.InvalidData("Packed samples not found");
        if (gotPcm && dsdPacket || gotDsd && !dsdPacket) throw SharpFFException.InvalidData("Invalid PCM/DSD mix encountered");
        if (_chOffset == 0) StartFrame(frame, flags, fmt, stereo, chan, chMask, customRate, rateX, gotDsd, origBits, packetSize);

        int channels = Par.ChannelLayout.Channels;
        if (_chOffset + (stereo ? 1 : 0) >= channels)
        {
            Log.Warn("Too many channels coded in a packet.");
            if (_chOffset == 0 || Explode) throw SharpFFException.InvalidData("Too many channels coded in a packet.");
            return;
        }
        int first = _chOffset;
        _chOffset += stereo ? 2 : 1;
        if (gotDsd)
        {
            var dst = (_swr is null ? frame : _dsdFrame!).AudioData(0);
            (_dsd ??= new()).Unpack(dsdMode, dsd, crc, dst[first..], stereoIn ? dst[(first + 1)..] : default, samples, channels, (Detect & ErrorDetection.CrcCheck) != 0);
            if (stereo && !stereoIn) for (int i = 0; i < samples; i++) dst[i * channels + first + 1] = dst[i * channels + first];
            return;
        }
        _checkCrc = (Detect & ErrorDetection.CrcCheck) != 0;
        (_blockCrc, _extraCrc) = (crc, uint.MaxValue);
        UnpackPcm(frame, fmt, first, pcm, pcmSize, terms, stereoIn, bitrate, (flags & JointStereo) != 0, gotExtra ? extra : default, extraSize);
        if (stereo && !stereoIn) frame.AudioData(first)[..(bpp * samples)].CopyTo(frame.AudioData(first + 1));

        static int Weight(ref Bytes gb)
        {
            int w = (sbyte)gb.Read(1) * 8;
            return w > 0 ? w + ((w + 64) >> 7) : w;
        }
    }

    private void StartFrame(Frame frame, uint flags, SampleFormat fmt, bool stereo, int chan, uint chMask, int customRate, int rateX, bool dsd, int bits, int packetSize)
    {
        int sr = (int)(flags >> 23) & 0xF;
        if (sr == 0xF && customRate == 0) throw SharpFFException.InvalidData("Custom sample rate missing.");
        long rate = (sr == 0xF ? customRate : Rates[sr]) * (long)rateX;
        if (rate > int.MaxValue) throw SharpFFException.InvalidData("invalid sample rate");
        int count = stereo ? 2 : 1;
        if ((flags & SingleBlock) != SingleBlock)
        {
            count = chMask != 0 ? BitOperations.PopCount(chMask) : chan;
            if (chMask != 0 && chan != 0 && chan != count) throw SharpFFException.InvalidData("Channel mask does not match the channel count");
        }
        else chMask = 0;
        // every block needs its header and codes at most two channels: refuse before allocating
        if (count <= 0 || count > (packetSize / HeaderSize + 1) * 2) throw SharpFFException.InvalidData("Not enough channels coded in a packet.");
        var layout = chMask != 0 ? ChannelLayout.FromMask(chMask) : ChannelLayout.Default(count);
        bool reset = !_rawDsd && (_swr is not null && !dsd || dsd && (count != _dsdChannels || layout != Par.ChannelLayout || rate != Par.SampleRate));
        (Par.ChannelLayout, Par.SampleRate, Par.SampleFormat, Par.BitsPerRawSample) = (layout, (int)rate, fmt, bits);
        if (reset)
        {
            ResetDsd();
            if (dsd)
            {
                _swr = new Resampler(layout, SampleFormat.Dsd, (int)rate, layout, fmt, (int)rate);
                _dsdChannels = count;
            }
        }
        if (_swr is not null) (_dsdFrame ??= new()).AllocAudio(SampleFormat.Dsd, layout, _samples, (int)rate);
        else frame.AllocAudio(fmt, layout, _samples, (int)rate);
    }

    // wv_check_crc: only with -err_detect crccheck
    private bool _checkCrc;
    private uint _blockCrc, _extraCrc;

    private void UnpackPcm(Frame frame, SampleFormat fmt, int channel, ReadOnlySpan<byte> data, int size, int terms, bool stereo, bool bitrate, bool joint, ReadOnlySpan<byte> extra, int extraSize)
    {
        int n = _samples;
        if (_left.Length < n + Prefix) (_left, _right) = (new int[n + Prefix], new int[n + Prefix]);
        Span<int> l = _left.AsSpan(0, n + Prefix), r = stereo ? _right.AsSpan(0, n + Prefix) : default;
        int count = WavPackEntropy.Decode(data, size, l[Prefix..], stereo ? r[Prefix..] : default, _ch, _hybrid, bitrate);
        if (count < n) Log.Error("Too few bits left");
        l = l[..(count + Prefix)];
        if (stereo) r = r[..(count + Prefix)];
        bool wide = fmt != SampleFormat.S16P;
        foreach (ref readonly var t in _terms.AsSpan(0, terms))
            if (stereo) WavPackDecorrelation.Stereo(t, l, r, wide);
            else WavPackDecorrelation.Mono(t, l, wide);
        l = l[Prefix..];
        if (terms == 0 && !stereo) l.Clear(); // damaged streams only: C's mono loop outputs 0 without a term
        if (stereo)
        {
            r = r[Prefix..];
            if (!wide) CheckRange(l, r);
            if (joint) JointStereoUndo(l, r);
        }

        bool badCrc = false;
        if (_checkCrc)
        {
            uint sum = uint.MaxValue;
            for (int i = 0; i < count; i++)
            {
                sum = sum * 3 + (uint)l[i];
                if (stereo) sum = sum * 3 + (uint)r[i];
            }
            badCrc = sum != _blockCrc;
        }
        uint storedExtra = 0;
        var reader = default(BitReaderLE);
        bool hasExtra = !extra.IsEmpty;
        if (hasExtra)
        {
            reader = new BitReaderLE(extra, extraSize);
            storedExtra = reader.Read(32);
        }
        Span<byte> dl = frame.AudioData(channel)[..(n * fmt.BytesPerSample)], dr = stereo ? frame.AudioData(channel + 1)[..(n * fmt.BytesPerSample)] : default;
        dl[(count * fmt.BytesPerSample)..].Clear();
        if (stereo) dr[(count * fmt.BytesPerSample)..].Clear();
        if (fmt == SampleFormat.FltP)
        {
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(dl[(4 * i)..], FloatValue(ref reader, hasExtra, l[i]));
                if (stereo) BinaryPrimitives.WriteUInt32LittleEndian(dr[(4 * i)..], FloatValue(ref reader, hasExtra, r[i]));
            }
            CheckCrc();
            return;
        }
        if (_extraBits != 0)
        {
            for (int i = 0; i < count; i++)
            {
                l[i] = AddExtra(ref reader, hasExtra, l[i]);
                if (stereo) r[i] = AddExtra(ref reader, hasExtra, r[i]);
            }
        }
        Store(l, dl, wide);
        if (stereo) Store(r, dr, wide);
        CheckCrc();

        void CheckCrc()
        {
            if (!_checkCrc) return;
            if (badCrc) Log.Error("CRC error");
            else if (hasExtra && _extraCrc != storedExtra) Log.Error("Extra bits CRC error");
            else return;
            if (stereo || Explode) throw SharpFFException.InvalidData("CRC error"); // mono blocks only fail with explode
        }
    }

    /// <summary>The "sample too large" check of 16-bit stereo, which rejects the packet.</summary>
    private static void CheckRange(ReadOnlySpan<int> l, ReadOnlySpan<int> r)
    {
        var max = Vector256<uint>.Zero;
        int i = 0;
        for (; i + 8 <= l.Length; i += 8)
        {
            Vector256<uint> a = Vector256.Abs(Vector256.Create(l[i..])).AsUInt32(), b = Vector256.Abs(Vector256.Create(r[i..])).AsUInt32();
            // the sum of two values <= 2^31 may wrap to 0: also look at the values themselves
            max = Vector256.Max(max, Vector256.Max(a + b, a));
        }
        bool bad = Vector256.GreaterThanAny(max, Vector256.Create(1u << 19));
        for (; i < l.Length; i++) bad |= Math.Abs((long)l[i]) + Math.Abs((long)r[i]) > 1 << 19;
        if (bad) throw SharpFFException.InvalidData("sample too large");
    }

    private static void JointStereoUndo(Span<int> l, Span<int> r)
    {
        while (l.Length >= 8 && r.Length >= 8)
        {
            Vector256<int> a = Vector256.Create<int>(l), b = Vector256.Create<int>(r) - (a >> 1);
            b.CopyTo(r);
            (a + b).CopyTo(l);
            l = l[8..];
            r = r[8..];
        }
        for (int i = 0; i < l.Length; i++)
        {
            r[i] -= l[i] >> 1;
            l[i] += r[i];
        }
    }

    private int AddExtra(ref BitReaderLE reader, bool has, int s)
    {
        s <<= _extraBits;
        if (has && reader.BitsLeft >= _extraBits)
        {
            s |= (int)reader.Read(_extraBits);
            if (_checkCrc) _extraCrc = _extraCrc * 9 + (uint)(s & 0xffff) * 3 + ((uint)s >> 16);
        }
        return s;
    }

    /// <summary>The rest of wv_get_value_integer.</summary>
    private void Store(ReadOnlySpan<int> s, Span<byte> d, bool wide)
    {
        Vector256<int> and = Vector256.Create(_and), or = Vector256.Create(_or), min = Vector256.Create(_clipMin), max = Vector256.Create(_clipMax);
        while (s.Length >= 16)
        {
            Vector256<int> a = Convert(Vector256.Create(s), and, or, min, max), b = Convert(Vector256.Create(s[8..]), and, or, min, max);
            if (wide)
            {
                a.AsByte().CopyTo(d);
                b.AsByte().CopyTo(d[32..]);
                d = d[64..];
            }
            else
            {
                Vector256.Narrow(a, b).AsByte().CopyTo(d);
                d = d[32..];
            }
            s = s[16..];
        }
        for (int i = 0; i < s.Length; i++)
        {
            int bit = (s[i] & _and) | _or;
            bit = ((s[i] + bit) << _shift) - bit;
            if (_hybrid) bit = Math.Clamp(bit, _clipMin, _clipMax);
            bit <<= _postShift;
            if (wide) BinaryPrimitives.WriteInt32LittleEndian(d[(4 * i)..], bit);
            else BinaryPrimitives.WriteInt16LittleEndian(d[(2 * i)..], (short)bit);
        }
    }

    private Vector256<int> Convert(Vector256<int> s, Vector256<int> and, Vector256<int> or, Vector256<int> min, Vector256<int> max)
    {
        var bit = (s & and) | or;
        bit = ((s + bit) << _shift) - bit;
        if (_hybrid) bit = Vector256.Min(Vector256.Max(bit, min), max);
        return bit << _postShift;
    }

    /// <summary>The checked bit reader of C stops 8 bits behind the end.</summary>
    private static uint ReadClamped(ref BitReaderLE r, int n)
    {
        uint v = r.Read(n);
        if (r.BitsLeft < -8) r.Seek(r.SizeInBits + 8);
        return v;
    }

    /// <summary>wv_get_value_float; returns the bits of the float.</summary>
    private uint FloatValue(ref BitReaderLE x, bool has, int s)
    {
        uint sign = 0;
        int exp = 0;
        if (s != 0)
        {
            exp = _floatMaxExp;
            s <<= _floatShift;
            if (s < 0) (sign, s) = (1, -s);
            if ((uint)s >= 0x1000000)
            {
                s = has && ReadClamped(ref x, 1) != 0 ? (int)ReadClamped(ref x, 23) : 0;
                exp = 255;
            }
            else if (exp != 0)
            {
                int shift = 23 - MathUtil.Log2((uint)s);
                if (exp <= shift) shift = --exp;
                exp -= shift;
                if (shift != 0)
                {
                    s <<= shift;
                    if ((_floatFlag & ShiftOnes) != 0 || has && (_floatFlag & ShiftSame) != 0 && ReadClamped(ref x, 1) != 0) s |= (1 << shift) - 1;
                    else if (has && (_floatFlag & ShiftSent) != 0) s |= (int)ReadClamped(ref x, shift);
                }
            }
            s &= 0x7FFFFF;
        }
        else if (has && (_floatFlag & ZeroSent) != 0)
        {
            if (ReadClamped(ref x, 1) != 0)
            {
                s = (int)ReadClamped(ref x, 23);
                if (_floatMaxExp >= 25) exp = (int)ReadClamped(ref x, 8);
                sign = ReadClamped(ref x, 1);
            }
            else if ((_floatFlag & ZeroSign) != 0) sign = ReadClamped(ref x, 1);
        }
        if (_checkCrc) _extraCrc = _extraCrc * 27 + (uint)s * 9 + (uint)exp * 3 + sign;
        return sign << 31 | (uint)exp << 23 | (uint)s;
    }
}
