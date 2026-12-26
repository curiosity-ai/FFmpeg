// Port of libavcodec/wmaprodec.c (LGPL-2.1-or-later): the decoders around WmaProCore.
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Wma;

/// <summary>Windows Media Audio 9 Professional.</summary>
internal sealed class WmaProDecoder : Decoder
{
    private readonly WmaProCore _c;
    private byte[]? _endPadding;
    private bool _overlapDiscard;

    public WmaProDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (Par.BlockAlign <= 0) throw SharpFFException.InvalidArgument("block_align is not set");
        _c = new WmaProCore(Par, Par.BlockAlign, 0);
        Par.SampleFormat = SampleFormat.FltP;
        Par.ChannelLayout = _c.ChannelMask != 0 ? ChannelLayout.FromMask(_c.ChannelMask) : ChannelLayout.Unspecified(Par.ChannelLayout.Channels);
    }

    protected override void ResetState()
    {
        _c.Flush();
        _endPadding = null;
        _overlapDiscard = false;
    }

    /// <summary>ff_wma_save_padding.</summary>
    private void SavePadding(byte[]? side)
    {
        _endPadding = null;
        if (side is not { Length: >= 10 }) return;
        int start = BinaryPrimitives.ReadInt32LittleEndian(side);
        if (start != 0) SkipNextSamples(start < 0 ? int.MaxValue : start);
        if (BinaryPrimitives.ReadUInt32LittleEndian(side.AsSpan(4)) == 0) return;
        _endPadding = new byte[10];
        side.AsSpan(4, 4).CopyTo(_endPadding.AsSpan(4));
    }

    private Frame NewOutput(int samples)
    {
        var f = NewFrame();
        f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, samples, Par.SampleRate);
        (f.Pts, f.PktDts, f.Duration) = (FFConst.NoPts, FFConst.NoPts, 0);
        return f;
    }

    private Frame CopyOutput()
    {
        var f = NewOutput(_c.OutputSamples);
        for (int ch = 0; ch < _c.NumChannels; ch++) Bytes.Write(_c.Output[ch].AsSpan(0, _c.OutputSamples), f.AudioData(ch));
        return f;
    }

    private void SetPts(Frame f) => WmaTiming.SetFramePts(f, new(1, Par.SampleRate), PacketTimeBase, ref _c.Clock, Rounding.NearInf);

    protected override void Decode(Packet packet)
    {
        byte[]? side = packet.SideData is null ? null : packet.GetSideData(PacketSideDataType.SkipSamples);
        bool discard = (packet.Flags & PacketFlags.Discard) != 0;
        PacketTrim = (null, discard);
        if (packet.Size == 0)
        {
            if (packet.SideData is not null) SavePadding(side);
            return;
        }
        _c.SetTimeBase(PacketTimeBase);
        ReadOnlySpan<byte> data = packet.Data;
        long pts = packet.Pts != FFConst.NoPts ? packet.Pts : packet.Dts, dts = packet.Dts;
        bool any = false, first = true;
        for (int idle = 0; data.Length > 0 && idle < 64; first = false)
        {
            if (_c.PacketLoss) _c.FlushSamples = 0;
            uint number = _c.FrameNumber;
            int consumed = _c.Packet(data, packet, pts);
            if (_c.FrameNumber != number) _overlapDiscard = discard;
            if (consumed < 0)
            {
                // avcodec_send_packet leaves the first frame of the packet in the buffer when it fails after decoding it
                if (_c.OutputSamples > 0 && !any)
                {
                    var bad = CopyOutput();
                    if (first) SetTiming(bad, packet);
                    bad.Duration = packet.Duration;
                    PacketTrim = (side, discard);
                    Output(bad);
                }
                throw SharpFFException.InvalidData("WMA Pro packet lost or damaged");
            }
            SavePadding(side);
            if (_c.OutputSamples > 0)
            {
                if (side is not null)
                {
                    side = side.AsSpan().ToArray();
                    if (side.Length >= 4) side.AsSpan(0, 4).Clear(); // the leading skip is attached to the first frame
                }
                var f = CopyOutput();
                any = true;
                f.PktDts = dts;
                SetPts(f);
                Output(f);
            }
            idle = consumed > 0 ? 0 : idle + 1;
            data = data[Math.Min(consumed, data.Length)..];
            pts = dts = FFConst.NoPts;
        }
    }

    protected override void Drain()
    {
        if (_c.FlushSamples == 0) return;
        var f = NewOutput(_c.FlushSamples);
        for (int ch = 0; ch < _c.NumChannels; ch++) Bytes.Write(_c.Overlap(ch)[.._c.FlushSamples], f.AudioData(ch));
        _c.FlushSamples = 0;
        SetPts(f);
        if (_endPadding is not null && BinaryPrimitives.ReadUInt32LittleEndian(_endPadding.AsSpan(4)) > (uint)f.SampleCount)
            BinaryPrimitives.WriteInt32LittleEndian(_endPadding.AsSpan(4), f.SampleCount);
        PacketTrim = (_endPadding, _overlapDiscard);
        Output(f);
    }
}

/// <summary>Xbox Media Audio 1 and 2: up to eight mono or stereo WMA Pro streams.</summary>
internal sealed class XmaDecoder : Decoder
{
    private const int BlockAlign = 2048, FrameLen = 512;
    private readonly WmaProCore[] _s;
    private readonly int[] _startChannel;
    private readonly Fifo[] _fifo;
    private readonly bool[] _frameValid;
    private int _current, _trimStart, _trimEnd;
    private bool _flushed;

    /// <summary>AVAudioFifo for one channel.</summary>
    private sealed class Fifo
    {
        private float[] _data = new float[64 * FrameLen];
        private int _read, _write;
        public int Count => _write - _read;
        public void Reset() => _read = _write = 0;

        public void Write(ReadOnlySpan<float> s)
        {
            if (_write + s.Length > _data.Length)
            {
                int n = Count;
                if (n + s.Length > _data.Length / 2)
                {
                    var d = new float[2 * _data.Length];
                    _data.AsSpan(_read, n).CopyTo(d);
                    _data = d;
                }
                else _data.AsSpan(_read, n).CopyTo(_data);
                (_read, _write) = (0, n);
            }
            s.CopyTo(_data.AsSpan(_write));
            _write += s.Length;
        }

        public ReadOnlySpan<float> Read(int n)
        {
            var r = _data.AsSpan(_read, Math.Min(n, Count));
            _read += r.Length;
            return r;
        }
    }

    public XmaDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        ReadOnlySpan<byte> x = Par.ExtraData;
        if (Par.ChannelLayout.Channels <= 0 || x.Length == 0) throw SharpFFException.InvalidData("no channels or extradata");
        int n;
        if (Par.CodecId == CodecId.Xma2 && x.Length == 34)
        {
            uint mask = BinaryPrimitives.ReadUInt32LittleEndian(x[2..]);
            Par.ChannelLayout = mask != 0 ? ChannelLayout.FromMask(mask) : ChannelLayout.Unspecified(Par.ChannelLayout.Channels);
            n = BinaryPrimitives.ReadUInt16LittleEndian(x);
        }
        else if (Par.CodecId == CodecId.Xma2 && x.Length >= 2)
        {
            n = x[1];
            if (x.Length != 32 + (x[0] == 3 ? 0 : 8) + 4 * n) throw SharpFFException.InvalidArgument("Incorrect XMA2 extradata size");
        }
        else if (Par.CodecId == CodecId.Xma1 && x.Length > 4)
        {
            n = x[4];
            if (x.Length != 8 + 20 * n) throw SharpFFException.InvalidArgument("Incorrect XMA1 extradata size");
        }
        else throw SharpFFException.InvalidArgument("Incorrect XMA config");
        if (Par.ChannelLayout.Channels > 16 || n is > 8 or <= 0) throw SharpFFException.NotSupported($"{Par.ChannelLayout.Channels} channels in {n} streams");
        (_s, _startChannel, _fifo, _frameValid) = (new WmaProCore[n], new int[n], new Fifo[2 * n], new bool[n]);
        int start = 0;
        for (int i = 0; i < n; i++)
        {
            _s[i] = new WmaProCore(Par, BlockAlign, i);
            _startChannel[i] = start;
            start += _s[i].NumChannels;
            (_fifo[2 * i], _fifo[2 * i + 1]) = (new Fifo(), new Fifo());
        }
        if (start != Par.ChannelLayout.Channels) throw SharpFFException.InvalidData("channel count mismatch");
        Par.BlockAlign = BlockAlign;
        Par.SampleFormat = SampleFormat.FltP;
    }

    protected override void ResetState()
    {
        foreach (var f in _fifo) f.Reset();
        foreach (var s in _s) s.Flush();
        _current = 0;
        _flushed = false;
    }

    private int Stream(int i, ReadOnlySpan<byte> data, out bool got)
    {
        int ret = _s[i].Packet(data, null, FFConst.NoPts);
        if (_s[i].FrameDropped) _frameValid[i] = false;
        got = _s[i].OutputSamples > 0;
        return ret;
    }

    /// <summary>xma_decode_packet; returns the consumed bytes or -1.</summary>
    private int DecodeSome(ReadOnlySpan<byte> data, Packet? packet, bool firstCall, out bool output)
    {
        output = false;
        bool got = false, eof = false;
        int ret = 0;
        if (!_frameValid[_current])
        {
            SkipNextSamples(64);
            _frameValid[_current] = true;
        }
        if (!_s[_current].EofDone) ret = Stream(_current, data, out got);
        if (data.Length == 0)
        {
            eof = true;
            for (int i = 0; i < _s.Length; i++)
            {
                if (!_s[i].EofDone && _frameValid[i]) ret = Stream(i, data, out got);
                eof &= _s[i].EofDone;
            }
        }
        if (_s[0].TrimStart != 0) _trimStart = _s[0].TrimStart;
        if (_s[0].TrimEnd != 0) _trimEnd = _s[0].TrimEnd;
        var cur = _s[_current];
        if (got)
            for (int c = 0; c < cur.NumChannels; c++) _fifo[2 * _current + c].Write(cur.Output[c]);
        else if (ret < 0)
        {
            _current = 0;
            return ret;
        }
        if (!cur.PacketDone && !cur.PacketLoss) return ret;
        int n = int.MaxValue;
        if (cur.SkipPackets != 0)
        {
            int min = 0;
            for (int i = 1; i < _s.Length; i++)
                if (_s[i].SkipPackets < _s[min].SkipPackets) min = i;
            _current = min;
        }
        for (int i = 0; i < _s.Length; i++)
        {
            _s[i].SkipPackets = Math.Max(0, _s[i].SkipPackets - 1);
            n = Math.Min(n, _fifo[2 * i].Count);
        }
        if (!eof && data.Length > 0) n -= Math.Min(n, 4096);
        if ((n > 0 || eof || data.Length == 0) && !_flushed)
        {
            if (eof)
            {
                n -= Math.Clamp(_trimEnd + _trimStart - 128 - 64, 0, n);
                _flushed = true;
            }
            if (n <= 0) return ret;
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, n, Par.SampleRate);
            for (int i = 0; i < _s.Length; i++)
                for (int c = 0; c < _s[i].NumChannels; c++) Bytes.Write(_fifo[2 * i + c].Read(n), f.AudioData(_startChannel[i] + c));
            if (packet is not null) SetTiming(f, packet);
            if (!firstCall) (f.Pts, f.PktDts, f.BestEffortTimestamp) = (FFConst.NoPts, FFConst.NoPts, FFConst.NoPts);
            output = true;
            Output(f);
        }
        return ret;
    }

    protected override void Decode(Packet packet)
    {
        ReadOnlySpan<byte> data = packet.Data;
        bool first = true;
        for (int idle = 0; data.Length > 0 && idle < 64; first = false)
        {
            int consumed = DecodeSome(data, packet, first, out _);
            if (consumed < 0) throw SharpFFException.InvalidData("XMA packet lost or damaged");
            idle = consumed > 0 ? 0 : idle + 1;
            data = data[Math.Min(consumed, data.Length)..];
        }
    }

    protected override void Drain()
    {
        PacketTrim = default;
        bool output;
        do DecodeSome(default, null, false, out output);
        while (output);
    }
}
