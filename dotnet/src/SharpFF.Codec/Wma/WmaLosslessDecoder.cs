// Port of libavcodec/wmalosslessdec.c and the C code of lossless_audiodsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Wma;

/// <summary>Windows Media Audio Lossless.</summary>
internal sealed class WmaLosslessDecoder : Decoder
{
    private const int MaxChannels = 8, MaxSubframes = 32, MaxFrameSize = 32768, MaxOrder = 256, BlockMaxSize = 1 << 14, Pad = 16;

    /// <summary>One cascaded sign-LMS filter.</summary>
    private sealed class Lms
    {
        public int Order, Scaling, CoefsEnd, Bits, Recent;
        public bool Dirty = true; // updates behind the window may be non-zero
        public readonly short[] Coefs = new short[MaxOrder + Pad], Updates = new short[MaxOrder * 2 + Pad];
        // The C code uses one buffer for both sample sizes; a stream uses one of them.
        public readonly short[] Prev16;
        public readonly int[] Prev32;

        public Lms(bool wide)
        {
            Prev16 = wide ? [] : new short[MaxOrder * 2 + Pad];
            Prev32 = wide ? new int[MaxOrder * 2 + Pad] : [];
        }

        public void Clear()
        {
            Array.Clear(Coefs);
            Array.Clear(Updates);
            Array.Clear(Prev16);
            Array.Clear(Prev32);
        }
    }

    private sealed class Channel
    {
        public int NumSubframes, CurSubframe, DecodedSamples, Transient, Ttl, UpdateSpeed;
        public bool Coded;
        public uint AveSum;
        public readonly int[] SubframeLen = new int[MaxSubframes + 1], Residues = new int[BlockMaxSize], AcPrev = new int[16];
        public readonly Lms[] Filters = new Lms[9];
    }

    private readonly int _channels, _bits, _blockAlign, _log2FrameSize, _frameLen, _maxSubframes, _minSubframe;
    private readonly bool _lenPrefix, _drc, _v3Rtm;
    private readonly Channel[] _ch;
    private readonly WmaBitStore _store;
    private readonly short[] _acCoefs = new short[16];
    private readonly short[] _mclmsCoefs = new short[MaxChannels * MaxChannels * 32], _mclmsCur = new short[MaxChannels * MaxChannels];
    private readonly int[] _mclmsPrev = new int[MaxChannels * 2 * 32], _mclmsUpdates = new int[MaxChannels * 2 * 32];
    private readonly short[] _out16;
    private readonly int[] _out32;

    private bool _packetLoss = true, _packetDone, _acFilter, _interCh, _mclms, _seekable, _discardReservoir;
    private int _nextPacketStart, _packetOffset, _sequence, _acOrder, _acScaling, _mclmsOrder, _mclmsScaling, _mclmsRecent, _movave, _quantStep;
    private int _packetSkip, _reservoirSkip;
    private long _clock, _packetPts;
    private byte[]? _endPadding;

    public WmaLosslessDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        _blockAlign = Par.BlockAlign;
        if (_blockAlign is <= 0 or > 1 << 21) throw SharpFFException.InvalidArgument("block_align is not set or invalid");
        if (x.Length < 18) throw SharpFFException.NotSupported("Unsupported extradata size");
        if (Par.SampleRate <= 0) throw SharpFFException.InvalidArgument("no sample rate");
        uint flags = BinaryPrimitives.ReadUInt16LittleEndian(x[14..]), mask = BinaryPrimitives.ReadUInt32LittleEndian(x[2..]);
        _bits = BinaryPrimitives.ReadUInt16LittleEndian(x);
        if (_bits == 16) Par.SampleFormat = SampleFormat.S16P;
        else if (_bits == 24) (Par.SampleFormat, Par.BitsPerRawSample) = (SampleFormat.S32P, 24);
        else throw SharpFFException.InvalidData("Unknown bit-depth: " + _bits);
        if (mask != 0) Par.ChannelLayout = ChannelLayout.FromMask(mask);
        _channels = Par.ChannelLayout.Channels;
        if (_channels > MaxChannels) throw SharpFFException.NotSupported("More than 8 channels");
        if (_channels <= 0) throw SharpFFException.InvalidArgument("no channels");
        _store = new WmaBitStore(MaxFrameSize * _channels);
        _log2FrameSize = MathUtil.Log2((uint)_blockAlign) + 4;
        _lenPrefix = (flags & 0x40) != 0;
        _frameLen = 1 << WmaCommon.FrameLenBits(Par.SampleRate, 3, flags);
        _maxSubframes = 1 << (int)((flags & 0x38) >> 3);
        _minSubframe = _frameLen / _maxSubframes;
        _drc = (flags & 0x80) != 0;
        _v3Rtm = (flags & 0x100) != 0;
        if (_maxSubframes > MaxSubframes) throw SharpFFException.InvalidData($"invalid number of subframes {_maxSubframes}");
        _ch = new Channel[_channels];
        for (int c = 0; c < _channels; c++)
        {
            var ch = _ch[c] = new Channel();
            for (int i = 0; i < ch.Filters.Length; i++) ch.Filters[i] = new Lms(_bits > 16);
        }
        (_out16, _out32) = _bits == 16 ? (new short[_frameLen], Array.Empty<int>()) : ([], new int[_frameLen]);
    }

    protected override void ResetState()
    {
        _packetLoss = true;
        _packetDone = false;
        _store.Bits = _store.Offset = _nextPacketStart = 0;
        _store.ResetWriter();
        _ch[0].Filters[0].Order = 0;
        _packetSkip = _reservoirSkip = 0;
        _endPadding = null;
    }

    private int SubframeLength(ref BitReader gb, int offset)
    {
        if (offset == _frameLen - _minSubframe) return _minSubframe;
        int len = _minSubframe * ((int)gb.Read(MathUtil.Log2((uint)(_maxSubframes - 1)) + 1) + 1);
        return len < _minSubframe || len > _frameLen ? -1 : len;
    }

    private bool TileHeader(ref BitReader gb)
    {
        Span<int> samples = stackalloc int[MaxChannels];
        Span<bool> contains = stackalloc bool[MaxChannels];
        samples.Clear();
        int current = _channels, min = 0;
        foreach (var c in _ch) c.NumSubframes = 0;
        bool aligned = gb.ReadBit(), isFixed = _maxSubframes == 1 || aligned;
        do
        {
            bool used = false;
            for (int c = 0; c < _ch.Length; c++)
                used |= contains[c] = samples[c] == min && (isFixed || current == 1 || min == _frameLen - _minSubframe || gb.ReadBit());
            if (!used) return false;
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
                    if (samples[c] > _frameLen) return false;
                }
                else if (samples[c] <= min)
                {
                    if (samples[c] < min) (current, min) = (0, samples[c]);
                    current++;
                }
            }
        } while (min < _frameLen);
        return true;
    }

    private static int CeilLog2(int v)
    {
        int b = MathUtil.Log2((uint)v);
        return 1 << b < v ? b + 1 : b;
    }

    private void DecodeMclms(ref BitReader gb)
    {
        _mclmsOrder = ((int)gb.Read(4) + 1) * 2;
        _mclmsScaling = (int)gb.Read(4);
        if (!gb.ReadBit()) return;
        int bits = (int)gb.Read(CeilLog2(_mclmsScaling + 1)) + 2;
        for (int i = 0; i < _mclmsOrder * _channels * _channels; i++) _mclmsCoefs[i] = (short)gb.Read(bits);
        for (int i = 0; i < _channels; i++)
            for (int c = 0; c < i; c++) _mclmsCur[i * _channels + c] = (short)gb.Read(bits);
    }

    private bool DecodeCdlms(ref BitReader gb)
    {
        bool send = gb.ReadBit();
        foreach (var ch in _ch)
        {
            ch.Ttl = (int)gb.Read(3) + 1;
            var f = ch.Filters.AsSpan(0, ch.Ttl);
            foreach (var l in f)
            {
                l.Order = ((int)gb.Read(7) + 1) * 8;
                l.Dirty = true;
                if (l.Order <= MaxOrder) continue;
                _ch[0].Filters[0].Order = 0;
                return false;
            }
            foreach (var l in f) l.Scaling = (int)gb.Read(4);
            if (send)
                foreach (var l in f)
                {
                    l.CoefsEnd = (int)gb.Read(CeilLog2(l.Order)) + 1;
                    l.Bits = (int)gb.Read(CeilLog2(l.Scaling + 1)) + 2;
                    int left = 32 - l.Bits, right = 32 - l.Scaling - 2;
                    for (int j = 0; j < l.CoefsEnd; j++) l.Coefs[j] = (short)(gb.Read(l.Bits) << left >> right);
                }
            foreach (var l in f) l.Coefs.AsSpan(l.Order, Pad / 2).Clear();
        }
        return true;
    }

    private void DecodeResidues(ref BitReader reader, Channel ch, int size)
    {
        BitReader gb = reader;
        bool transient = gb.ReadBit();
        if (transient)
        {
            gb.Skip(MathUtil.Log2((uint)size));
            ch.Transient = Math.Max(ch.Transient, _frameLen / 2);
        }
        Span<int> r = ch.Residues.AsSpan(0, size);
        int i = 0, movave = _movave;
        uint sum = ch.AveSum;
        if (_seekable)
        {
            sum = gb.Read(_bits) << (movave + 1);
            r[i++] = gb.ReadSigned(_bits + (_interCh ? 1 : 0));
        }
        for (; i < r.Length; i++)
        {
            uint quo = 0;
            for (; ; )
            {
                int n = BitOperations.LeadingZeroCount(~gb.Peek(32)); // zero bits follow the end of the data
                quo += (uint)n;
                if (n < 32)
                {
                    gb.Skip(n + 1);
                    break;
                }
                gb.Skip(32);
            }
            if (quo != 0 && gb.Position == _store.Bits + 1)
            {   // the ones reach the end of the frame: the other samples keep their old values
                gb.Seek(_store.Bits);
                break;
            }
            if (quo >= 32) quo += gb.Read((int)gb.Read(5) + 1);
            uint mean = (sum + (1u << movave)) >> (movave + 1), residue = quo;
            if (mean > 1)
            {
                int bits = MathUtil.Log2((mean - 1) << 1);
                residue = (quo << bits) + gb.Read(bits);
            }
            sum = residue + sum - (sum >> movave);
            r[i] = (int)((residue >> 1) ^ (uint)-(int)(residue & 1));
        }
        ch.AveSum = sum;
        reader = gb;
    }

    private void ClearBuffers()
    {
        Array.Clear(_acCoefs);
        Array.Clear(_mclmsCoefs);
        Array.Clear(_mclmsCur);
        Array.Clear(_mclmsPrev);
        Array.Clear(_mclmsUpdates);
        foreach (var ch in _ch)
        {
            Array.Clear(ch.AcPrev);
            foreach (var l in ch.Filters.AsSpan(0, ch.Ttl)) l.Clear();
            ch.AveSum = 0;
        }
    }

    private void RevertMclms(int size)
    {
        int nch = _channels, n = _mclmsOrder * nch, range = 1 << (_bits - 1);
        Span<int> pred = stackalloc int[MaxChannels];
        for (int i = 0; i < size; i++)
        {
            ReadOnlySpan<int> prev = _mclmsPrev.AsSpan(_mclmsRecent, n), updates = _mclmsUpdates.AsSpan(_mclmsRecent, n);
            for (int c = 0; c < nch; c++)
            {
                pred[c] = 0;
                if (!_ch[c].Coded) continue;
                ReadOnlySpan<short> co = _mclmsCoefs.AsSpan(n * c, n);
                int p = MclmsSum(prev, co);
                for (int k = 0; k < c; k++) p += _ch[k].Residues[i] * _mclmsCur[k + nch * c];
                p += (int)((1u << _mclmsScaling) >> 1);
                p >>= _mclmsScaling;
                pred[c] = p;
                _ch[c].Residues[i] += p;
            }
            for (int c = 0; c < nch; c++)
            {
                int error = _ch[c].Residues[i] - pred[c];
                if (error == 0) continue;
                int sign = error > 0 ? 1 : -1;
                Span<short> co = _mclmsCoefs.AsSpan(n * c, n);
                if (sign > 0) for (int k = 0; k < co.Length; k++) co[k] += (short)updates[k];
                else for (int k = 0; k < co.Length; k++) co[k] -= (short)updates[k];
                for (int k = 0; k < c; k++) _mclmsCur[c * nch + k] += (short)(sign * Math.Sign(_ch[k].Residues[i]));
            }
            for (int c = nch - 1; c >= 0; c--)
            {
                int v = _ch[c].Residues[i];
                _mclmsRecent--;
                _mclmsPrev[_mclmsRecent] = Math.Clamp(v, -range, range - 1);
                _mclmsUpdates[_mclmsRecent] = Math.Sign(v);
            }
            if (_mclmsRecent == 0)
            {
                _mclmsPrev.AsSpan(0, n).CopyTo(_mclmsPrev.AsSpan(n));
                _mclmsUpdates.AsSpan(0, n).CopyTo(_mclmsUpdates.AsSpan(n));
                _mclmsRecent = n;
            }
        }
    }

    private static int MclmsSum(ReadOnlySpan<int> prev, ReadOnlySpan<short> co)
    {
        int p = 0, k = 0;
        var sum = Vector256<int>.Zero;
        for (; k <= co.Length - 8; k += 8) sum += Vector256.Create(prev.Slice(k, 8)) * Vector256.WidenLower(Vector128.Create(co.Slice(k, 8)).ToVector256());
        p = Vector256.Sum(sum);
        for (; k < co.Length; k++) p += prev[k] * co[k];
        return p;
    }

    private void SetUpdateSpeed(Channel ch, int speed)
    {
        if (ch.UpdateSpeed != speed)
            foreach (var l in ch.Filters.AsSpan(0, ch.Ttl))
            {
                var u = l.Updates.AsSpan(_v3Rtm ? l.Recent : 0, l.Order);
                if (speed == 16) for (int i = 0; i < u.Length; i++) u[i] *= 2;
                else for (int i = 0; i < u.Length; i++) u[i] /= 2;
            }
        ch.UpdateSpeed = speed;
    }

    /// <summary>scalarproduct_and_madd_int16: sum(v1 * v2), then v1 += mul * v3 (mul is -1, 0 or 1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Madd(Span<short> v1, ReadOnlySpan<short> v2, ReadOnlySpan<short> v3, int mul)
    {
        v2 = v2[..v1.Length];
        v3 = v3[..v1.Length];
        var m = Vector256.Create((short)mul);
        var sum = Vector256<int>.Zero;
        for (int i = 0; i <= v1.Length - 16; i += 16)
        {
            Vector256<short> a = Vector256.Create((ReadOnlySpan<short>)v1.Slice(i, 16)), b = Vector256.Create(v2.Slice(i, 16)), c = Vector256.Create(v3.Slice(i, 16));
            if (Avx2.IsSupported)
            {
                sum += Avx2.MultiplyAddAdjacent(a, b);
                (a + Avx2.Sign(c, m)).CopyTo(v1.Slice(i, 16));
            }
            else
            {
                var (al, ah) = Vector256.Widen(a);
                var (bl, bh) = Vector256.Widen(b);
                sum += al * bl + ah * bh;
                (a + c * m).CopyTo(v1.Slice(i, 16));
            }
        }
        return Vector256.Sum(sum);
    }

    /// <summary>scalarproduct_and_madd_int32.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Madd(Span<short> v1, ReadOnlySpan<int> v2, ReadOnlySpan<short> v3, int mul)
    {
        v2 = v2[..v1.Length];
        v3 = v3[..v1.Length];
        var m = Vector128.Create((short)mul);
        var sum = Vector256<int>.Zero;
        for (int i = 0; i <= v1.Length - 8; i += 8)
        {
            Vector128<short> a = Vector128.Create((ReadOnlySpan<short>)v1.Slice(i, 8));
            sum += Vector256.WidenLower(a.ToVector256()) * Vector256.Create(v2.Slice(i, 8));
            (a + Vector128.Create(v3.Slice(i, 8)) * m).CopyTo(v1.Slice(i, 8));
        }
        return Vector256.Sum(sum);
    }

    /// <summary>The part of lms_update that does not depend on the sample size.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateSigns(Lms l, Span<short> updates, int recent, int order, int sign)
    {
        updates[recent] = (short)sign;
        updates[recent + (order >> 4)] >>= 2;
        updates[recent + (order >> 3)] >>= 1;
        if (l.Dirty)
        {
            updates[(recent + order)..].Clear();
            l.Dirty = false;
        }
        else updates[recent + order] = 0;
    }

    private void RevertCdlms16(Channel ch, int size)
    {
        int max = (1 << (_bits - 1)) - 1, speed = ch.UpdateSpeed;
        Span<int> residues = ch.Residues.AsSpan(0, size);
        for (int f = ch.Ttl - 1; f >= 0; f--)
        {
            var l = ch.Filters[f];
            int order = l.Order, scaling = l.Scaling, round = (1 << scaling) >> 1, recent = l.Recent, aligned = (order + 15) & ~15;
            Span<short> prev = l.Prev16, updates = l.Updates, coefs = l.Coefs.AsSpan(0, aligned);
            for (int i = 0; i < residues.Length; i++)
            {
                int residue = residues[i];
                int pred = round + Madd(coefs, prev[recent..], updates[recent..], Math.Sign(residue));
                int input = residue + (pred >> scaling);
                if (recent > 0) recent--;
                else
                {
                    prev[..order].CopyTo(prev[order..]);
                    updates[..order].CopyTo(updates[order..]);
                    recent = order - 1;
                }
                prev[recent] = (short)Math.Clamp(input, -max - 1, max);
                UpdateSigns(l, updates, recent, order, Math.Sign(input) * speed);
                residues[i] = input;
            }
            l.Recent = recent;
        }
    }

    private void RevertCdlms32(Channel ch, int size)
    {
        int max = (1 << (_bits - 1)) - 1, speed = ch.UpdateSpeed;
        Span<int> residues = ch.Residues.AsSpan(0, size);
        for (int f = ch.Ttl - 1; f >= 0; f--)
        {
            var l = ch.Filters[f];
            int order = l.Order, scaling = l.Scaling, round = (1 << scaling) >> 1, recent = l.Recent;
            Span<int> prev = l.Prev32;
            Span<short> updates = l.Updates, coefs = l.Coefs.AsSpan(0, order);
            for (int i = 0; i < residues.Length; i++)
            {
                int residue = residues[i];
                int pred = round + Madd(coefs, prev[recent..], updates[recent..], Math.Sign(residue));
                int input = residue + (pred >> scaling);
                if (recent > 0) recent--;
                else
                {
                    prev[..order].CopyTo(prev[order..]);
                    updates[..order].CopyTo(updates[order..]);
                    recent = order - 1;
                }
                prev[recent] = Math.Clamp(input, -max - 1, max);
                UpdateSigns(l, updates, recent, order, Math.Sign(input) * speed);
                residues[i] = input;
            }
            l.Recent = recent;
        }
    }

    private void RevertAcFilter(int size)
    {
        int order = _acOrder, scaling = _acScaling;
        ReadOnlySpan<short> co = _acCoefs.AsSpan(0, order);
        foreach (var ch in _ch)
        {
            int[] prev = ch.AcPrev;
            Span<int> r = ch.Residues.AsSpan(0, size);
            for (int i = 0; i < r.Length; i++)
            {
                int pred = 0;
                if (i < order)
                    for (int j = 0; j < co.Length; j++) pred += co[j] * (i <= j ? prev[j - i] : r[i - j - 1]);
                else
                {
                    var h = r.Slice(i - co.Length, co.Length);
                    for (int j = 0; j < co.Length; j++) pred += h[h.Length - 1 - j] * co[j];
                }
                r[i] += pred >> scaling;
            }
            for (int j = order - 1; j >= 0; j--) prev[j] = size <= j ? prev[j - size] : r[size - j - 1];
        }
    }

    /// <summary>decode_subframe: number of channels decoded, 0 or less on errors; frame is dropped (-2) without filters.</summary>
    private int Subframe(ref BitReader gb, Frame f)
    {
        int offset = _frameLen, len = _frameLen;
        foreach (var c in _ch)
            if (offset > c.DecodedSamples) (offset, len) = (c.DecodedSamples, c.SubframeLen[c.CurSubframe]);
        _seekable = gb.ReadBit();
        if (_seekable)
        {
            ClearBuffers();
            if (gb.ReadBit()) return -1; // arithmetic coding
            _acFilter = gb.ReadBit();
            _interCh = gb.ReadBit();
            _mclms = gb.ReadBit();
            if (_acFilter)
            {
                _acOrder = (int)gb.Read(4) + 1;
                _acScaling = (int)gb.Read(4);
                for (int i = 0; i < _acOrder; i++) _acCoefs[i] = (short)(gb.Read(_acScaling) + 1);
            }
            if (_mclms) DecodeMclms(ref gb);
            if (!DecodeCdlms(ref gb)) return -1;
            _movave = (int)gb.Read(3);
            _quantStep = (int)gb.Read(8) + 1;
            _mclmsRecent = _mclmsOrder * _channels;
            foreach (var c in _ch)
            {
                foreach (var l in c.Filters.AsSpan(0, c.Ttl)) l.Recent = l.Order;
                c.Transient = _frameLen;
            }
        }
        bool raw = gb.ReadBit();
        if (!raw && _ch[0].Filters[0].Order == 0) return -2; // waiting for a seekable tile
        foreach (var c in _ch) c.Coded = true;
        if (!raw)
        {
            foreach (var c in _ch) c.Coded = gb.ReadBit();
            if (_v3Rtm && gb.ReadBit()) // LPC: read, but expect wrong output
            {
                int order = (int)gb.Read(5) + 1, scaling = (int)gb.Read(4), bits = scaling + (int)gb.Read(3) + 1;
                gb.Skip(_channels * order * bits);
            }
        }
        if (_store.Bits - gb.Position < 1) return -1;
        int zeroes = gb.ReadBit() ? (int)gb.Read(5) : 0;
        if (raw)
        {
            int bits = _bits - zeroes;
            if (bits <= 0) return -1;
            foreach (var c in _ch)
            {
                var r = c.Residues.AsSpan(0, len);
                for (int j = 0; j < r.Length; j++) r[j] = gb.ReadSigned(bits);
            }
        }
        else
        {
            if (_bits < zeroes) return -1;
            foreach (var c in _ch)
            {
                if (!c.Coded)
                {
                    c.Residues.AsSpan(0, len).Clear();
                    continue;
                }
                DecodeResidues(ref gb, c, len);
                SetUpdateSpeed(c, _seekable ? 16 : 8);
                if (_bits > 16) RevertCdlms32(c, len);
                else RevertCdlms16(c, len);
            }
            if (_mclms) RevertMclms(len);
            if (_interCh && _channels == 2 && (_ch[0].Coded || _ch[1].Coded))
            {
                Span<int> a = _ch[0].Residues.AsSpan(0, len), b = _ch[1].Residues.AsSpan(0, len);
                for (int i = 0; i < a.Length; i++)
                {
                    a[i] -= b[i] >> 1;
                    b[i] += a[i];
                }
            }
            if (_acFilter) RevertAcFilter(len);
            if (_quantStep != 1)
                foreach (var c in _ch)
                {
                    var r = c.Residues.AsSpan(0, len);
                    for (int j = 0; j < r.Length; j++) r[j] *= _quantStep;
                }
        }
        int channels = 0;
        for (int c = 0; c < _ch.Length; c++)
        {
            var ch = _ch[c];
            if (ch.DecodedSamples != offset || ch.CurSubframe == ch.NumSubframes || ch.SubframeLen[ch.CurSubframe] != len) continue;
            int visible = Math.Clamp(f.SampleCount - offset, 0, len); // the end may be trimmed
            ReadOnlySpan<int> r = ch.Residues.AsSpan(0, visible);
            if (visible == 0) { }
            else if (_bits == 16)
            {
                var d = _out16.AsSpan(0, visible);
                for (int j = 0; j < d.Length; j++) d[j] = (short)(r[j] << zeroes);
                Bytes.Write(d, f.AudioData(c)[(offset * 2)..]);
            }
            else
            {
                var d = _out32.AsSpan(0, visible);
                for (int j = 0; j < d.Length; j++) d[j] = r[j] << 8 << zeroes;
                Bytes.Write(d, f.AudioData(c)[(offset * 4)..]);
            }
            ch.DecodedSamples += len;
            ch.CurSubframe++;
            channels++;
        }
        return channels;
    }

    private Frame GetFrame(ref int skip)
    {
        var f = NewFrame();
        f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, _frameLen, Par.SampleRate);
        if (skip > 0) SkipNextSamples(skip);
        skip = 0;
        return f;
    }

    /// <summary>decode_frame: true when more frames follow in the saved bits; f.SampleCount = 0 without output.</summary>
    private bool DecodeFrame(Frame f)
    {
        var gb = _store.Reader();
        bool more = DecodeFrame(ref gb, f);
        _store.Position = gb.Position;
        return more;
    }

    private bool DecodeFrame(ref BitReader gb, Frame f)
    {
        int len = 0, subframes = 0;
        if (_lenPrefix) len = (int)gb.Read(_log2FrameSize);
        if (!TileHeader(ref gb))
        {
            _packetLoss = true;
            f.SampleCount = 0;
            return true; // an error, like any other non-zero value
        }
        if (_drc) gb.Skip(8);
        if (gb.ReadBit())
        {
            int bits = MathUtil.Log2((uint)(_frameLen * 2));
            if (gb.ReadBit()) gb.Skip(bits);
            if (gb.ReadBit())
            {
                f.SampleCount = _frameLen - (int)gb.Read(bits);
                if (f.SampleCount <= 0)
                {
                    f.SampleCount = 0;
                    return true;
                }
            }
        }
        foreach (var c in _ch)
        {
            c.DecodedSamples = c.CurSubframe = 0;
            subframes += c.NumSubframes;
        }
        while (subframes > 0)
        {
            int n = Subframe(ref gb, f);
            if (n <= 0)
            {
                _packetLoss = true;
                f.SampleCount = n == -2 ? 0 : _ch[0].DecodedSamples;
                return false;
            }
            subframes -= n;
        }
        if (_lenPrefix)
        {
            int used = gb.Position - _store.Offset;
            if (len != used + 2)
            {
                _packetLoss = true;
                return false;
            }
            gb.Skip(len - used - 1);
        }
        return gb.ReadBit();
    }

    private void Save(ReadOnlySpan<byte> data, ref BitReader gb, int len, bool append)
    {
        int saved = append ? _store.Bits : gb.Position & 7;
        if (len <= 0 || (saved + len + 8) >> 3 > _store.Size)
        {
            _packetLoss = true;
            _store.Bits = 0;
            return;
        }
        _store.Save(data, gb.Position, len, append);
        gb.Skip(len);
    }

    private void Finish(Frame f, Packet? packet, bool first)
    {
        Rational tb = new(1, Par.SampleRate);
        f.PktDts = packet is null || !first ? FFConst.NoPts : packet.Dts;
        f.Pts = FFConst.NoPts;
        f.Duration = 0;
        bool fine = (long)PacketTimeBase.Num * tb.Den < (long)tb.Num * PacketTimeBase.Den;
        WmaTiming.SetFramePts(f, tb, PacketTimeBase, ref _clock, fine ? Rounding.Zero : Rounding.NearInf);
    }

    protected override void Decode(Packet packet)
    {
        byte[]? side = packet.SideData is null ? null : packet.GetSideData(PacketSideDataType.SkipSamples);
        if (side is { Length: < 10 }) side = null;
        int start = side is null ? 0 : (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(side), int.MaxValue);
        byte[]? end = null;
        if (side is not null && BinaryPrimitives.ReadUInt32LittleEndian(side.AsSpan(4)) != 0)
        {
            end = new byte[10];
            side.AsSpan(4, 4).CopyTo(end.AsSpan(4));
        }
        if (packet.Size == 0)
        {
            if (packet.SideData is null || side is null) return;
            if (start != 0)
            {
                _reservoirSkip = 0;
                SkipNextSamples(start);
            }
            _endPadding = end;
            return;
        }

        bool discard = (packet.Flags & PacketFlags.Discard) != 0, any = false, first = true;
        ReadOnlySpan<byte> all = packet.Data;
        for (int idle = 0; all.Length > 0 && idle < 64; first = false)
        {
            ReadOnlySpan<byte> data = all;
            Frame? f = null;
            BitReader gb;
            int bitsEnd;
            if (_packetDone || _packetLoss)
            {
                int size = Math.Min(_blockAlign, data.Length);
                data = data[..size];
                bitsEnd = size * 8;
                gb = new BitReader(data);
                int sequence = (int)gb.Read(4);
                gb.Skip(2);
                int prev = (int)gb.Read(_log2FrameSize);
                if (!_packetLoss && ((_sequence + 1) & 15) != sequence)
                {
                    _packetLoss = true;
                    Log.Error($"Packet loss detected! seq {_sequence:x} vs {sequence:x}");
                }
                int skip = start;
                start = 0;
                if (!_packetLoss && prev > 0 && prev < bitsEnd - gb.Position) f = GetFrame(ref _reservoirSkip);
                _nextPacketStart = all.Length - size;
                _packetDone = false;
                _sequence = sequence;
                _packetPts = first ? WmaTiming.PacketPts(packet, PacketTimeBase, Par.SampleRate, Rounding.Zero) : FFConst.NoPts;
                if (skip > 0) _packetSkip = skip;
                _endPadding = end;
                if (prev > 0)
                {
                    int left = bitsEnd - gb.Position;
                    if (prev >= left) (prev, _packetDone) = (left, true);
                    Save(data, ref gb, prev, true);
                    if (f is not null)
                    {
                        if (_packetLoss) f.SampleCount = 0;
                        else DecodeFrame(f);
                    }
                }
                if (_packetLoss)
                {
                    _store.Bits = _reservoirSkip = 0;
                    _packetLoss = false;
                    _store.ResetWriter();
                    _clock = _packetPts;
                }
            }
            else
            {
                if (data.Length < _nextPacketStart) throw SharpFFException.InvalidData("damaged WMA Lossless packet");
                data = data[..(data.Length - _nextPacketStart)];
                bitsEnd = data.Length * 8;
                gb = new BitReader(data);
                gb.Skip(_packetOffset);
                int left = bitsEnd - gb.Position, size = _lenPrefix && left > _log2FrameSize ? (int)gb.Peek(_log2FrameSize) : 0;
                if (size > 0 && size <= left)
                {
                    Save(data, ref gb, size, false);
                    _discardReservoir = discard;
                    if (!_packetLoss)
                    {
                        f = GetFrame(ref _packetSkip);
                        _packetDone = !DecodeFrame(f);
                    }
                }
                else if (!_lenPrefix && _store.Bits > _store.Position)
                {
                    f = GetFrame(ref _reservoirSkip);
                    _packetDone = !DecodeFrame(f);
                }
                else _packetDone = true;
            }
            int rest = bitsEnd - gb.Position;
            if (rest < 0) _packetLoss = true;
            bool got = f is { SampleCount: > 0 }, frameDiscard = _discardReservoir;
            if (got) Finish(f!, packet, first);
            if (_packetDone && !_packetLoss && rest > 0)
            {
                Save(data, ref gb, rest, false);
                _reservoirSkip = _packetSkip;
                _packetSkip = 0;
                _discardReservoir = discard;
                if (!_packetLoss && !_lenPrefix && _packetPts != FFConst.NoPts) _clock = _packetPts;
            }
            _packetOffset = gb.Position & 7;
            // avcodec_send_packet keeps the first frame of a packet when it fails after decoding it
            if (got && (!_packetLoss || !any))
            {
                PacketTrim = (null, frameDiscard);
                Output(f!);
                any = true;
            }
            else if (f is not null) Recycle(f);
            int consumed = gb.Position >> 3;
            if (_packetLoss || consumed == all.Length) _packetSkip = 0;
            if (_packetLoss) throw SharpFFException.InvalidData("damaged WMA Lossless packet");
            idle = consumed > 0 ? 0 : idle + 1;
            all = all[Math.Min(consumed, all.Length)..];
        }
    }

    protected override void Drain()
    {
        for (int i = 0; i < 256; i++)
        {
            _packetDone = false;
            if (_store.Bits <= _store.Position) return;
            var f = GetFrame(ref _reservoirSkip);
            bool last = !DecodeFrame(f);
            if (_store.Position > _store.Bits) f.SampleCount = 0;
            if (last || f.SampleCount == 0) _store.Bits = 0;
            if (f.SampleCount == 0 || _packetLoss && i > 0)
            {
                Recycle(f);
                if (_packetLoss) continue;
                return;
            }
            Finish(f, null, false);
            byte[]? trim = null;
            if (last && _endPadding is not null)
            {
                trim = _endPadding;
                if (BinaryPrimitives.ReadUInt32LittleEndian(trim.AsSpan(4)) > (uint)f.SampleCount) BinaryPrimitives.WriteInt32LittleEndian(trim.AsSpan(4), f.SampleCount);
            }
            PacketTrim = (trim, _discardReservoir);
            Output(f);
        }
    }
}
