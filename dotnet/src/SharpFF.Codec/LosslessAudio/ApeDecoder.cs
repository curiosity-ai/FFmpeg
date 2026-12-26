// Port of libavcodec/apedec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>
/// Monkey's Audio 3.80 to 3.99. In 24-bit files the encoder may have rounded with 32 or with 64 bits ("interim mode"), which the
/// stream does not tell: both are tried and the frame CRC, or samples out of range, decide.
/// </summary>
public sealed class ApeDecoder : Decoder
{
    private const int Silence = 3, PseudoStereo = 4;
    private const int Fast = 1000, High = 3000, ExtraHigh = 4000, Insane = 5000;
    private const int MaxProbeBlocks = 73728 * 16, MaxProbeBlocksInsane = 10_000_000, MaxBufferedBlocks = 73728 * 16;
    /// <summary>All frames of a packet are queued, so larger ones (encoders write up to 1.2 million blocks) are refused; C has no such limit.</summary>
    private const int MaxBlocks = 1 << 24;
    private const int Mixed = 2, Range = 3;

    private readonly int _channels, _bps, _version, _level, _blocksPerLoop;
    private readonly ApeFilter[][] _filters;
    private readonly ApePredictor _predictor = new();
    private readonly ApePredictor64 _predictor64 = new(), _rangePredictor = new();

    private byte[] _data = [];
    private int _end, _ptr, _bitPos, _bitStart;
    private ApeRangeState _range;
    private ApeRice _riceX, _riceY;
    private uint _crc, _frameFlags;
    private bool _error;

    private int[] _decoded0 = [], _decoded1 = [], _range0 = [], _range1 = [], _rest0 = [], _rest1 = [];
    private int _samples, _framePos, _frameBlocks, _frameStart, _restStart;
    private bool _buffered;

    // interim mode detection; the names are those of C
    private int _interimMode, _curInterim, _rangeMode, _rangeStart, _callMode, _diverged, _trackCrc, _preRange;
    private uint _preCrc, _outputCrc;

    public ApeDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (x.Length != 6) throw SharpFFException.InvalidArgument("ape: incorrect extradata");
        _channels = Par.ChannelLayout.Channels;
        if (_channels is < 1 or > 2) throw SharpFFException.InvalidArgument("ape: only mono and stereo is supported");
        Par.BitsPerRawSample = _bps = Par.BitsPerCodedSample;
        Par.SampleFormat = _bps switch
        {
            8 => SampleFormat.U8P, 16 => SampleFormat.S16P, 24 => SampleFormat.S32P,
            _ => throw SharpFFException.NotSupported($"ape: {_bps} bits per coded sample"),
        };
        if (_bps == 24) _interimMode = _rangeMode = -1;
        (_version, _level) = (BinaryPrimitives.ReadUInt16LittleEndian(x), BinaryPrimitives.ReadUInt16LittleEndian(x[2..]));
        if (_level % 1000 != 0 || _level is > Insane or 0 || _version < 3930 && _level == Insane) throw SharpFFException.InvalidData($"ape: incorrect compression level {_level}");
        _blocksPerLoop = options.TryGetValue("max_samples", out var max) && max == "all" ? int.MaxValue : options.GetInt("max_samples", 4608);
        if (_blocksPerLoop < 1) throw SharpFFException.InvalidArgument("ape: max_samples must be positive");
        (int, int)[] filters = _level switch
        {
            Fast => [], 2000 => [(16, 11)], High => [(64, 11)], ExtraHigh => [(32, 10), (256, 13)], _ => [(16, 11), (256, 13), (1280, 15)],
        };
        _filters = [.. filters.Select(static f => new[] { new ApeFilter(f.Item1, f.Item2), new ApeFilter(f.Item1, f.Item2) })];
        Par.ChannelLayout = ChannelLayout.FromMask(_channels == 2 ? 3u : 4u);
    }

    protected override void ResetState()
    {
        _samples = _trackCrc = 0;
        _interimMode = _bps == 24 ? -1 : 0;
    }

    // ---------------------------------------------------------------- entropy decoding

    /// <summary>init_entropy_decoder.</summary>
    private bool InitEntropy()
    {
        _error = false;
        if (_version >= 3900)
        {
            if (_end - _ptr < 6) return false;
            _crc = ReadU32();
        }
        else
        {
            var br = Bits();
            _crc = br.Read(32);
            _bitPos = br.Position;
        }
        _frameFlags = 0;
        if (_version > 3820 && (_crc & 0x80000000) != 0)
        {
            _crc &= 0x7FFFFFFF;
            if (_end - _ptr < 6) return false;
            _frameFlags = ReadU32();
        }
        _riceX = _riceY = ApeRice.Initial;
        if (_version < 3900) return true;
        _ptr++; // the first byte is skipped
        var rc = new ApeRangeDecoder(_data, _ptr, _end);
        rc.Start();
        _range = rc.Save();
        return true;
    }

    private uint ReadU32()
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_ptr));
        _ptr += 4;
        return v;
    }

    private BitReader Bits()
    {
        var br = new BitReader(_data.AsSpan(8, _end - 8 + FFConst.InputPadding), _end - 8); // zeros follow; behind them is old data
        br.Seek(_bitPos);
        return br;
    }

    private void Entropy(Span<int> d0, Span<int> d1)
    {
        if (_version < 3900)
        {
            var br = Bits();
            bool ok = _version < 3860
                ? ApeRiceDecoder.DecodeArray(ref br, d0) && (d1.IsEmpty || ApeRiceDecoder.DecodeArray(ref br, d1))
                : ApeRiceDecoder.Decode3860(ref br, d0, ref _riceY, _version > 3880) && ApeRiceDecoder.Decode3860(ref br, d1, ref _riceX, _version > 3880);
            _error |= !ok;
            _bitPos = br.Position;
            return;
        }
        var rc = new ApeRangeDecoder(_data, _end, _range);
        ApeRice y = _riceY, x = _riceX;
        if (_version >= 3990)
        {
            if (d1.IsEmpty) foreach (ref int v in d0) v = rc.Value3990(ref y);
            else
                for (int i = 0; i < d0.Length && i < d1.Length; i++)
                {
                    d0[i] = rc.Value3990(ref y);
                    d1[i] = rc.Value3990(ref x);
                }
        }
        else if (_version >= 3930 && !d1.IsEmpty)
            for (int i = 0; i < d0.Length && i < d1.Length; i++)
            {
                d0[i] = rc.Value3900(ref y, false);
                d1[i] = rc.Value3900(ref x, false);
            }
        else
        {
            foreach (ref int v in d0) v = rc.Value3900(ref y, _version < 3910);
            if (!d1.IsEmpty)
            {
                rc.Normalize();
                rc.Position--; // like the original implementation
                rc.Start();
                foreach (ref int v in d1) v = rc.Value3900(ref x, _version < 3910);
            }
        }
        (_riceY, _riceX, _range) = (y, x, rc.Save());
        _error |= rc.Error;
    }

    // ---------------------------------------------------------------- prediction

    /// <summary>ape_apply_filters.</summary>
    private void ApplyFilters(Span<int> d0, Span<int> d1, bool interim, bool detect)
    {
        foreach (var f in _filters)
        {
            bool diverged = f[0].Apply(d0, _version < 3980, interim, detect);
            if (!d1.IsEmpty) diverged |= f[1].Apply(d1, _version < 3980, interim, detect);
            if (diverged) _diverged |= 1;
        }
    }

    private void Predict(Span<int> d0, Span<int> d1)
    {
        if (_version >= 3950)
        {
            if (d1.IsEmpty) PredictMono(d0); else PredictStereo(d0, d1);
            return;
        }
        if (_version >= 3930)
        {
            ApplyFilters(d0, d1, false, false);
            _predictor.Decode3930(d0, d1);
            return;
        }
        int start = 4, shift = 10;
        if (_level == High)
        {
            start = 16;
            ApeFilter.LongHigh3800(d0, 16, 9);
            ApeFilter.LongHigh3800(d1, 16, 9);
        }
        else if (_level == ExtraHigh)
        {
            int order = 128, shift2 = 11;
            if (_version >= 3830)
            {
                (order, shift, shift2) = (256, 11, 12);
                if (d0.Length > order) ApeFilter.LongExtraHigh3830(d0[order..]);
                if (d1.Length > order) ApeFilter.LongExtraHigh3830(d1[order..]);
            }
            start = order;
            ApeFilter.LongHigh3800(d0, order, shift2);
            ApeFilter.LongHigh3800(d1, order, shift2);
        }
        _predictor.Decode3800(d0, d1, _level == Fast, start, shift);
    }

    /// <summary>predictor_decode_stereo_3950.</summary>
    private void PredictStereo(Span<int> d0, Span<int> d1)
    {
        bool detect = _curInterim < 0;
        int mode = CallMode();
        if (detect && _rangeMode < 0 && RangeInLastCall(d0.Length)) mode = Range;
        if (mode == Range)
        {
            if (_rangeMode < 0)
            {
                ApplyFilters(d0, d1, true, detect);
                PredictRange(d0, d1, detect);
                return;
            }
            mode = _rangeMode;
        }
        _callMode = mode;
        ApplyFilters(d0, d1, mode != 0, detect);
        if (_predictor64.Stereo(d0, d1, mode == 1, detect)) _diverged |= 2;
    }

    /// <summary>predictor_stereo_3950_range: tries both roundings until one leaves the 24-bit range.</summary>
    private void PredictRange(Span<int> d0, Span<int> d1, bool detect)
    {
        int count = d0.Length;
        bool wide = false;
        if (_range0.Length < count) (_range0, _range1) = (new int[_decoded0.Length], new int[_decoded0.Length]);
        Span<int> r0 = _range0.AsSpan(0, count), r1 = _range1.AsSpan(0, count);
        d0.CopyTo(r0);
        d1.CopyTo(r1);
        _rangePredictor.CopyFrom(_predictor64);
        int end0 = _predictor64.Pass(d0, d1, false, ref wide);
        if (end0 < count) _rangeMode = 1;
        int end1 = _rangePredictor.Pass(r0, r1, true, ref wide);
        if (end1 < count) _rangeMode = 0;
        if (detect)
        {
            int size = Math.Min(Math.Min(end0, end1) + 1, count);
            if (wide || !d0[..size].SequenceEqual(r0[..size]) || !d1[..size].SequenceEqual(r1[..size])) _diverged |= 2;
        }
        if (_rangeMode > 0)
        {
            r0.CopyTo(d0);
            r1.CopyTo(d1);
            _predictor64.CopyFrom(_rangePredictor);
            _callMode = 1;
        }
        else _callMode = end0 < count ? -1 : Mixed;
    }

    /// <summary>predictor_decode_mono_3950.</summary>
    private void PredictMono(Span<int> d)
    {
        bool detect = _curInterim < 0;
        int mode = CallMode();
        if (mode == Range) mode = _rangeMode != 0 ? Mixed : 0;
        _callMode = mode;
        ApplyFilters(d, default, mode != 0, detect);
        if (_predictor64.Mono(d, mode == 1, detect)) _diverged |= 2;
    }

    private int CallMode() => _curInterim >= 0 ? _curInterim : _interimMode >= 0 ? _interimMode : Range;
    private bool RangeInLastCall(int count) => _trackCrc != 0 && _framePos > count && count == _samples;

    // ---------------------------------------------------------------- frames

    /// <summary>init_frame_decoder at the start of the frame.</summary>
    private bool RestartFrame()
    {
        (_ptr, _bitPos) = (_frameStart, _bitStart);
        if (!InitEntropy()) return false;
        _predictor.Reset(_version < 3930, _level == Fast);
        _predictor64.Reset();
        foreach (var f in _filters) { f[0].Reset(); f[1].Reset(); }
        return true;
    }

    private void Restart()
    {
        if (!RestartFrame()) throw SharpFFException.InvalidData("ape: error reading frame header");
    }

    private bool IsMono => _channels == 1 || (_frameFlags & PseudoStereo) != 0;

    /// <summary>ape_decode_blocks: the next blocks of the frame to _decoded0 and _decoded1.</summary>
    private void Unpack(int count)
    {
        Span<int> d0 = _decoded0.AsSpan(0, count), d1 = _decoded1.AsSpan(0, count);
        d0.Clear();
        d1.Clear();
        _error = false;
        if (IsMono)
        {
            if ((_frameFlags & Silence) != 0) return;
            Entropy(d0, default);
            if (_error) return;
            Predict(d0, default);
            if (_channels == 2) d0.CopyTo(d1);
            return;
        }
        if ((_frameFlags & Silence) == Silence) return;
        Entropy(d0, d1);
        if (_error) return;
        Predict(d0, d1);
        for (int i = 0; i < d0.Length && i < d1.Length; i++)
        {
            int left = d1[i] - d0[i] / 2;
            d1[i] = left + d0[i];
            d0[i] = left;
        }
    }

    /// <summary>ape_frame_crc: updates the CRC and finds the first block out of the 24-bit range.</summary>
    private void FrameCrc(int pos, int count, ref uint crc, ref int inRange)
    {
        Span<byte> buf = stackalloc byte[256 * 3 * 2];
        int end = inRange;
        for (int i = 0; i < count; i += 256)
        {
            int n = Math.Min(count - i, 256), o = 0;
            for (int j = i; j < i + n; j++)
                for (int ch = 0; ch < _channels; ch++)
                {
                    int v = (ch == 0 ? _decoded0 : _decoded1)[j];
                    (buf[o], buf[o + 1], buf[o + 2]) = ((byte)v, (byte)(v >> 8), (byte)(v >> 16));
                    o += 3;
                    if ((v < -(1 << 23) || v >= 1 << 23) && pos + j < end) end = pos + j;
                }
            crc = Crc.Crc32IeeeLe.Update(crc, buf[..o]);
        }
        inRange = end;
    }

    /// <summary>ape_check_rest: decodes to the end of the frame; true when the CRC matches.</summary>
    private bool CheckRest(int pos, int count, int batch, uint crc, bool store, ref int inRange)
    {
        while (true)
        {
            FrameCrc(pos, count, ref crc, ref inRange);
            if (inRange < _frameBlocks) return false;
            if (pos + count > _framePos && store)
            {
                int size = pos + count - _framePos, skip = Math.Max(pos, _framePos) - pos;
                if (_rest0.Length < size)
                {
                    int grown = Math.Min(Math.Max(size, 2 * _rest0.Length), _frameBlocks - _framePos);
                    Array.Resize(ref _rest0, grown);
                    if (_channels == 2) Array.Resize(ref _rest1, grown);
                }
                _decoded0.AsSpan(skip, count - skip).CopyTo(_rest0.AsSpan(pos + skip - _framePos));
                if (_channels == 2) _decoded1.AsSpan(skip, count - skip).CopyTo(_rest1.AsSpan(pos + skip - _framePos));
            }
            pos += count;
            if (pos == _frameBlocks) return (~crc >> 1) == _crc;
            count = Math.Min(batch, _frameBlocks - pos);
            Unpack(count);
            if (!_error) continue;
            inRange = Math.Min(inRange, pos);
            return false;
        }
    }

    /// <summary>ape_redecode: the frame up to and including this call in the given mode.</summary>
    private void Redecode(int interim, int count, int batch)
    {
        Restart();
        _curInterim = interim;
        if (interim == Range) _rangeMode = _rangeStart;
        for (int pos = 0; pos < _framePos; pos += batch) Unpack(Math.Min(batch, _framePos - pos));
        Unpack(count);
    }

    /// <summary>ape_range_frame: lets the range check settle on a mode.</summary>
    private void RangeFrame(int batch)
    {
        Restart();
        (_curInterim, _rangeMode) = (Range, _rangeStart);
        for (int pos = 0; pos < _frameBlocks && _rangeMode < 0; pos += batch)
        {
            Unpack(Math.Min(batch, _frameBlocks - pos));
            if (_error) break;
        }
    }

    private bool CheckFrame(int interim, int batch, bool store, ref int inRange)
    {
        Restart();
        _curInterim = interim;
        inRange = _frameBlocks;
        return CheckRest(0, 0, batch, uint.MaxValue, store, ref inRange);
    }

    /// <summary>ape_probe_interim: the roundings gave different samples, so the CRC has to decide.</summary>
    private void ProbeInterim(int count, int batch)
    {
        Span<int> inRange = [_frameBlocks, _frameBlocks];
        bool all = _framePos == 0 && count == _frameBlocks;
        bool range = !IsMono && _rangeMode < 0 && !RangeInLastCall(count) && (_interimMode >= 0 || _framePos + count < _frameBlocks);
        // what this call decoded is valid for the mode in first
        int first = _callMode == Mixed ? _diverged & 1 : _callMode >= 0 ? _callMode : _interimMode > 0 ? 1 : 0;
        bool valid = _callMode == Mixed ? _diverged != 3 : _callMode >= 0;
        bool store = (!all || range) && _frameBlocks - _framePos <= MaxBufferedBlocks;
        if (_interimMode >= 0 && first != _interimMode) (valid, first) = (false, _interimMode);
        int interim = first;
        bool match;
        if ((_framePos == 0 || _trackCrc != 0) && valid)
        {
            inRange[first] = _preRange;
            _curInterim = first;
            match = CheckRest(_framePos, count, batch, _preCrc, store, ref inRange[first]);
        }
        else match = CheckFrame(first, batch, store, ref inRange[first]);
        if (range) RangeFrame(batch);
        if (!match)
        {
            interim = 1 - first;
            match = CheckFrame(interim, batch, store, ref inRange[interim]);
        }
        _trackCrc = 3;
        if (match)
        {
            _interimMode = _curInterim = interim;
            if (all && !range) return;
            if (store)
            {
                (_restStart, _buffered) = (_framePos, true);
                return;
            }
        }
        else
        {
            interim = first;
            if (inRange[1 - first] > inRange[first] && (_interimMode < 0 || inRange[1 - first] == _frameBlocks)) interim = 1 - first;
            else if (inRange[0] == inRange[1] || _interimMode >= 0 && inRange[first] < _frameBlocks) interim = Range;
        }
        Redecode(interim, count, batch);
    }

    private bool LeavesRange(int count)
    {
        for (int i = 0; i < count; i++)
            if (ApePredictor64.OutOfRange(_decoded0[i], _decoded1[i])) return true;
        return false;
    }

    protected override void Decode(Packet pkt)
    {
        _samples = 0;
        if (pkt.Size == 0) return;
        if (pkt.Size < 8) throw SharpFFException.InvalidData("ape: packet is too small");
        int size = pkt.Size & ~3;
        if (size != pkt.Size) Log.Warn("packet size is not a multiple of 4. extra bytes at the end will be skipped.");
        if (_data.Length < size + 2 + FFConst.InputPadding) _data = new byte[size + size / 8 + 2 + FFConst.InputPadding];
        SwapWords(pkt.Data[..size], _data);
        _data.AsSpan(size, 2 + FFConst.InputPadding).Clear();
        _end = _version < 3950 ? size + 2 : size; // previous versions overread two bytes
        _ptr = 0;
        uint blocks = ReadU32(), offset = ReadU32();
        _bitPos = 0;
        if (_version >= 3900)
        {
            if (offset > 3) throw SharpFFException.InvalidData("ape: incorrect offset passed");
            if (_end - _ptr < offset) throw SharpFFException.InvalidData("ape: packet is too small");
            _ptr += (int)offset;
        }
        else _bitPos = Math.Clamp((int)(_version > 3800 ? offset * 8 : offset), 0, (_end - 8) * 8 + 8);
        if (blocks is 0 or > MaxBlocks || _version < 3930 && blocks > 73728) throw SharpFFException.InvalidData($"ape: invalid sample count: {blocks}.");
        (_frameStart, _bitStart, _frameBlocks, _framePos, _buffered) = (_ptr, _bitPos, (int)blocks, 0, false);
        _trackCrc = Math.Max(_trackCrc - 1, 0);
        _curInterim = _bps == 24 ? -1 : 0;
        (_preCrc, _preRange, _rangeStart) = (uint.MaxValue, _frameBlocks, _rangeMode);
        Restart();
        _samples = _frameBlocks;
        try
        {
            while (_samples > 0) DecodeCall(pkt);
        }
        finally { _samples = 0; }
    }

    /// <summary>One call of ape_decode_frame.</summary>
    private void DecodeCall(Packet pkt)
    {
        // old files are not interleaved, so everything is decoded at once
        int count = _version < 3930 ? _samples : Math.Min(_blocksPerLoop, _samples);
        if (_curInterim < 0 && _frameBlocks > (_level == Insane ? MaxProbeBlocksInsane : MaxProbeBlocks)) _curInterim = Range;
        int batch = _curInterim < 0 ? Math.Max(count, Math.Min(_blocksPerLoop, _frameBlocks)) : count;
        if (_decoded0.Length < batch) (_decoded0, _decoded1) = (new int[batch], new int[batch]);
        if (!_buffered)
        {
            _diverged = 0;
            Unpack(count);
            if (_curInterim < 0 && _interimMode >= 0 && _rangeMode < 0 && !IsMono && !_error && _diverged == 0 && LeavesRange(count)) Redecode(Range, count, batch);
            if (_curInterim < 0 && !_error)
            {
                if (_diverged != 0) ProbeInterim(count, batch);
                else if (_callMode < 0) _trackCrc = 0;
                else if (_trackCrc != 0 && count < _samples) FrameCrc(_framePos, count, ref _preCrc, ref _preRange);
            }
        }
        if (_error) throw SharpFFException.InvalidData("ape: error decoding frame");

        var frame = NewFrame();
        frame.AllocAudio(Par.SampleFormat, Par.ChannelLayout, count, Par.SampleRate);
        for (int ch = 0; ch < _channels; ch++)
        {
            int[] src = _buffered ? ch == 0 ? _rest0 : _rest1 : ch == 0 ? _decoded0 : _decoded1;
            Store(src.AsSpan(_buffered ? _framePos - _restStart : 0, count), frame.AudioData(ch));
        }
        SetTiming(frame, pkt);
        if ((Detect & ErrorDetection.CrcCheck) != 0 && _version >= 3900 && OutputCrcMismatch(frame, count))
        {
            Log.Error("CRC mismatch! Previously decoded frames may have been affected as well.");
            if (Explode)
            {
                frame.Unref();
                throw SharpFFException.InvalidData("CRC mismatch");
            }
        }
        if (_framePos != 0) frame.Pts = frame.PktDts = frame.BestEffortTimestamp = FFConst.NoPts;
        _samples -= count;
        _framePos += count;
        MoreInPacket = _samples > 0;
        Output(frame);
    }

    /// <summary>The CRC of the samples as they are output; true if it is wrong at the end of the frame.</summary>
    private bool OutputCrcMismatch(Frame frame, int count)
    {
        if (_framePos == 0) _outputCrc = uint.MaxValue;
        int bytes = _bps >> 3, stride = _bps == 24 ? 4 : bytes, offset = _bps == 24 ? 1 : 0;
        Span<byte> buf = stackalloc byte[256 * 3 * 2];
        for (int i = 0; i < count; i += 256)
        {
            int n = Math.Min(count - i, 256), o = 0;
            for (int j = i; j < i + n; j++)
                for (int ch = 0; ch < _channels; ch++)
                {
                    frame.AudioData(ch).Slice(j * stride + offset, bytes).CopyTo(buf[o..]);
                    o += bytes;
                }
            _outputCrc = Crc.Crc32IeeeLe.Update(_outputCrc, buf[..o]);
        }
        return count == _samples && (~_outputCrc >> 1) != _crc;
    }

    /// <summary>bswap_buf.</summary>
    private static void SwapWords(ReadOnlySpan<byte> s, Span<byte> d)
    {
        var order = Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
        for (; s.Length >= 16; s = s[16..], d = d[16..]) Vector128.Shuffle(Vector128.Create(s), order).CopyTo(d);
        for (; s.Length >= 4; s = s[4..], d = d[4..]) BinaryPrimitives.WriteUInt32BigEndian(d, BinaryPrimitives.ReadUInt32LittleEndian(s));
    }

    private void Store(ReadOnlySpan<int> s, Span<byte> d)
    {
        switch (_bps)
        {
            case 8:
                d = d[..s.Length];
                for (int i = 0; i < s.Length; i++) d[i] = (byte)(s[i] + 0x80);
                break;
            case 16:
                while (s.Length >= 16)
                {
                    Vector256.Narrow(Vector256.Create(s), Vector256.Create(s[8..])).AsByte().CopyTo(d);
                    s = s[16..];
                    d = d[32..];
                }
                for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(d[(2 * i)..], (short)s[i]);
                break;
            default:
                for (; s.Length > 0; s = s[1..], d = d[4..]) BinaryPrimitives.WriteInt32LittleEndian(d, s[0] << 8);
                break;
        }
    }
}
