// Port of libavformat/mpegenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

/// <summary>MPEG-1 system streams and MPEG-2 program streams: mpeg, vcd, svcd, vob and dvd.</summary>
internal sealed class MpegPsMuxer(string format) : Muxer
{
    private const long NoPts = FFConst.NoPts;
    private const int AudioId = 0xC0, VideoId = 0xE0, H264Id = 0xE2, Ac3Id = 0x80, DtsId = 0x88, LpcmId = 0xA0, SubId = 0x20;
    private const uint PackStart = 0x1BA, SystemHeaderStart = 0x1BB, PrivateStream1 = 0x1BD, PaddingStream = 0x1BE, PrivateStream2 = 0x1BF;
    private const long VcdPaddingDen = 2279 * 2294;

    private struct PacketDesc
    {
        public long Pts, Dts;
        public int Size, Unwritten;
    }

    private sealed class PsStream
    {
        public MediaType Type;
        public byte Id;
        public int MaxBufferSize, BufferIndex, PacketNumber, LpcmAlign, BytesToIframe;
        public bool AlignIframe;
        public long VobuStartPts;
        public readonly byte[] LpcmHeader = new byte[3];
        /// <summary>Ring of the packets that are not decoded yet (Decode..Tail); those from Premux on are not completely written.</summary>
        private PacketDesc[] _ring = new PacketDesc[16];
        public int Decode, Premux, Tail;
        /// <summary>Payload that is not written yet.</summary>
        public byte[] Fifo = new byte[4096];
        public int FifoStart, FifoEnd;

        public int Available => FifoEnd - FifoStart;
        public ref PacketDesc this[int i] => ref _ring[i & _ring.Length - 1];

        public void Add(in PacketDesc d)
        {
            if (Tail - Decode == _ring.Length)
            {
                var n = new PacketDesc[_ring.Length * 2];
                for (int i = Decode; i != Tail; i++) n[i & n.Length - 1] = this[i];
                _ring = n;
            }
            this[Tail++] = d;
        }

        public void Append(ReadOnlySpan<byte> d)
        {
            if (Fifo.Length - FifoEnd < d.Length)
            {
                int n = Available;
                var to = Fifo;
                if (Fifo.Length - n < d.Length || n > Fifo.Length / 2) to = new byte[checked((int)Math.Min(Array.MaxLength, Math.Max(2L * Fifo.Length, 2L * (n + (long)d.Length))))];
                Fifo.AsSpan(FifoStart, n).CopyTo(to);
                (Fifo, FifoStart, FifoEnd) = (to, 0, n);
            }
            d.CopyTo(Fifo.AsSpan(FifoEnd));
            FifoEnd += d.Length;
        }
    }

    private readonly bool _vcd = format == "vcd", _svcd = format == "svcd", _dvd = format == "dvd", _mpeg2 = format is "vob" or "dvd" or "svcd";
    private PsStream[] _streams = [];
    private int _packetSize, _packetNumber, _packFreq, _systemFreq, _muxRate, _audioBound, _videoBound;
    private long _lastScr = NoPts, _vcdPaddingNum, _vcdPaddingWritten, _preload, _maxDelay;
    private int _withoutData;
    private readonly byte[] _header = new byte[128];

    public override bool TsNegative => false;

    public static void Register()
    {
        foreach (var (name, extensions, mpeg2) in new (string, string, bool)[] { ("mpeg", "mpg,mpeg", false), ("vcd", "", false), ("svcd", "vob", true), ("vob", "vob", true), ("dvd", "dvd", true) })
            FormatRegistry.Add(new MuxerInfo(name, extensions, mpeg2 ? CodecId.Mpeg2video : CodecId.Mpeg1video, CodecId.Mp2, () => new MpegPsMuxer(name)));
    }

    private static SharpFFException Invalid(string s) => SharpFFException.InvalidArgument(s);

    private int Option(string name, int def, int min, int max) => Options.GetInt(name, def) is var v && v >= min && v <= max ? v
        : throw SharpFFException.OutOfRange($"Value {v} for parameter '{name}' out of range [{min} - {max}]");

    // ---------------------------------------------------------------- headers

    private long Scr30(long t) => (t >> 30 & 7) << 33 | 1L << 32 | (t >> 15 & 0x7fff) << 17 | 1 << 16 | (t & 0x7fff) << 1 | 1;

    /// <summary>put_pack_header.</summary>
    private int PackHeader(long scr)
    {
        var b = _header.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(b, PackStart);
        long v = Scr30(scr); // 36 bits
        if (_mpeg2)
        {
            // 01, 36 bits, 9 bits of clock extension, marker
            v = 1L << 46 | v << 10 | 1;
            BinaryPrimitives.WriteInt64BigEndian(b[4..], v << 16);
            BinaryPrimitives.WriteUInt32BigEndian(b[10..], (uint)(_muxRate << 2 | 3) << 8 | 0xF8);
            return 14;
        }
        BinaryPrimitives.WriteInt64BigEndian(b[4..], (2L << 36 | v) << 24);
        BinaryPrimitives.WriteUInt32BigEndian(b[8..], (uint)b[8] << 24 | 1u << 23 | (uint)_muxRate << 1 | 1);
        return 12;
    }

    /// <summary>put_system_header, after the first "at" bytes of the header buffer.</summary>
    private int SystemHeader(int at, int onlyFor)
    {
        var b = _header.AsSpan(at);
        BinaryPrimitives.WriteUInt32BigEndian(b, SystemHeaderStart);
        uint rate = 1u << 23 | (uint)_muxRate << 1 | 1;
        (b[6], b[7], b[8]) = ((byte)(rate >> 16), (byte)(rate >> 8), (byte)rate);
        b[9] = (byte)((_vcd && onlyFor == VideoId ? 0 : _audioBound & 63) << 2 | (_vcd ? 1 : 0));
        b[10] = (byte)((_vcd || _dvd ? 0xC0 : 0) | 0x20 | (_vcd && (onlyFor & 0xE0) == AudioId ? 0 : _videoBound & 31));
        b[11] = (byte)(_dvd ? 0x7F : 0xFF);
        int n = 12;
        if (_dvd)
        {
            int video = 0, audio = 0, priv = 0;
            foreach (var s in _streams)
            {
                if (s.Id == 0xBD) priv = Math.Max(priv, s.MaxBufferSize);
                else if (s.Id is >= 0xC0 and <= 0xC7) audio = Math.Max(audio, s.MaxBufferSize);
                else if (s.Id == 0xE0) video = Math.Max(video, s.MaxBufferSize);
            }
            Bound(b, ref n, 0xB9, 1, video / 1024);
            Bound(b, ref n, 0xB8, 0, (audio == 0 ? 4096 : audio) / 128);
            Bound(b, ref n, 0xBD, 0, priv / 128);
            Bound(b, ref n, 0xBF, 1, 2);
        }
        else
        {
            bool coded = false;
            foreach (var s in _streams)
            {
                if (_vcd && s.Id != onlyFor && onlyFor != 0) continue;
                int id = s.Id;
                if (id < 0xC0)
                {
                    if (coded) continue;
                    coded = true;
                    id = 0xBD;
                }
                if (id < 0xE0) Bound(b, ref n, id, 0, s.MaxBufferSize / 128);
                else Bound(b, ref n, id, 1, s.MaxBufferSize / 1024);
            }
        }
        BinaryPrimitives.WriteUInt16BigEndian(b[4..], (ushort)(n - 6));
        return n;

        static void Bound(Span<byte> b, ref int n, int id, int scale, int size)
        {
            b[n] = (byte)id;
            BinaryPrimitives.WriteUInt16BigEndian(b[(n + 1)..], (ushort)(3 << 14 | scale << 13 | size & 0x1FFF));
            n += 3;
        }
    }

    /// <summary>get_system_header_size.</summary>
    private int SystemHeaderSize()
    {
        if (_dvd) return 18;
        int n = 12;
        bool coded = false;
        foreach (var s in _streams)
        {
            if (s.Id < 0xC0)
            {
                if (coded) continue;
                coded = true;
            }
            n += 3;
        }
        return n;
    }

    // ---------------------------------------------------------------- initialisation

    private static byte[]? Cpb(CodecParameters p)
    {
        foreach (var s in p.SideData) if (s.Type == PacketSideDataType.CpbProperties && s.Data.Length >= 32) return s.Data;
        return null;
    }

    private void InitAudio(PsStream s, CodecParameters p, ref int mpa, ref int ac3, ref int dts, ref int lpcm)
    {
        int channels = p.ChannelLayout.Channels;
        if (!_mpeg2 && p.CodecId is CodecId.Ac3 or CodecId.Dts or CodecId.Pcm_s16be or CodecId.Pcm_dvd)
            Log.Warn($"{CodecDescriptors.GetName(p.CodecId)} in MPEG-1 system streams is not widely supported, consider using the vob or the dvd muxer to force a MPEG-2 program stream.");
        switch (p.CodecId)
        {
            case CodecId.Ac3: s.Id = (byte)ac3++; break;
            case CodecId.Dts: s.Id = (byte)dts++; break;
            case CodecId.Pcm_s16be:
            {
                int j = p.SampleRate switch { 48000 => 0, 96000 => 1, 44100 => 2, 32000 => 3, _ => throw Invalid("Invalid sampling rate for PCM stream.") };
                if (channels > 8) throw Invalid("At most 8 channels allowed for LPCM streams.");
                s.Id = (byte)lpcm++;
                (s.LpcmHeader[0], s.LpcmHeader[1], s.LpcmHeader[2]) = (0x0C, (byte)(channels - 1 | j << 4), 0x80);
                s.LpcmAlign = channels * 2;
                break;
            }
            case CodecId.Pcm_dvd:
            {
                int j = p.SampleRate switch { 48000 => 0, 96000 => 1, 44100 => 2, 32000 => 3, _ => throw Invalid("Unsupported sample rate.") };
                s.Id = (byte)lpcm++;
                (s.LpcmHeader[0], s.LpcmHeader[1], s.LpcmHeader[2]) = (0x0C, (byte)(j << 4 | (p.BitsPerCodedSample - 16) / 4 << 6 | channels - 1), 0x80);
                s.LpcmAlign = channels * p.BitsPerCodedSample / 8;
                if (s.LpcmAlign <= 0) throw Invalid("Invalid sample size of the PCM stream.");
                break;
            }
            case CodecId.Mp1 or CodecId.Mp2 or CodecId.Mp3: s.Id = (byte)mpa++; break;
            case CodecId.Mlp or CodecId.Truehd: throw SharpFFException.NotSupported("MLP and TrueHD in program streams");
            default: throw Invalid("Unsupported audio codec. Must be one of mp1, mp2, mp3, 16-bit pcm_dvd, pcm_s16be, ac3 or dts.");
        }
        s.MaxBufferSize = 4 * 1024;
        _audioBound++;
    }

    /// <summary>mpeg_mux_init.</summary>
    public override void WriteHeader()
    {
        int userRate = Option("muxrate", 0, 0, ((1 << 22) - 1) * (8 * 50));
        _preload = Option("preload", 500000, 0, int.MaxValue);
        _packetSize = Options.GetInt("packetsize", 0);
        if (_packetSize == 0) _packetSize = 2048;
        else if (_packetSize is < 20 or > (1 << 23) + 10) throw Invalid($"Invalid packet size {_packetSize}");
        int delay = Options.GetInt("max_delay", -1);
        _maxDelay = MathUtil.Rescale(delay < 0 ? 700000 : delay, 90000, 1_000_000);

        int mpa = AudioId, ac3 = Ac3Id, dts = DtsId, video = VideoId, h264 = H264Id, sub = SubId, lpcm = LpcmId;
        _streams = new PsStream[Streams.Count];
        for (int i = 0; i < _streams.Length; i++)
        {
            var p = Streams[i].Par;
            Streams[i].TimeBase = new(1, 90000);
            var s = _streams[i] = new() { Type = p.CodecType };
            switch (p.CodecType)
            {
                case MediaType.Audio: InitAudio(s, p, ref mpa, ref ac3, ref dts, ref lpcm); break;
                case MediaType.Video:
                {
                    s.Id = (byte)(p.CodecId == CodecId.H264 ? h264++ : video++);
                    long size = Cpb(p) is { } d ? BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(24)) : 0;
                    if (size == 0) Log.Warn("VBV buffer size not set, using default size of 230KB");
                    s.MaxBufferSize = size != 0 ? (int)(6 * 1024 + size / 8) : 230 * 1024;
                    if (s.MaxBufferSize > 1024 * 8191)
                    {
                        Log.Warn($"buffer size {s.MaxBufferSize}, too large");
                        s.MaxBufferSize = 1024 * 8191;
                    }
                    if (s.MaxBufferSize <= 0) throw Invalid("Invalid VBV buffer size");
                    _videoBound++;
                    break;
                }
                case MediaType.Subtitle:
                    s.Id = (byte)sub++;
                    s.MaxBufferSize = 16 * 1024;
                    break;
                default: throw Invalid($"Invalid media type for output stream #{i}");
            }
        }
        if (SystemHeaderSize() > 128 - 14) throw Invalid("Too many streams to fit the MPEG program stream system header");

        int bitrate = 0, audioRate = 0, videoRate = 0;
        for (int i = 0; i < _streams.Length; i++)
        {
            var p = Streams[i].Par;
            int rate = (int)(Cpb(p) is { } d ? BinaryPrimitives.ReadInt64LittleEndian(d) : p.BitRate);
            if (rate == 0) rate = (1 << 21) * 8 * 50 / _streams.Length;
            bitrate += rate;
            if ((_streams[i].Id & 0xE0) == AudioId) audioRate += rate;
            else if (p.CodecType == MediaType.Video) videoRate += rate;
        }
        if (userRate != 0) _muxRate = (userRate + 8 * 50 - 1) / (8 * 50);
        else
        {
            bitrate += bitrate / 20;
            bitrate += 10000;
            _muxRate = (bitrate + 8 * 50 - 1) / (8 * 50);
            if (_muxRate >= 1 << 22)
            {
                Log.Warn($"mux rate {_muxRate} is too large");
                _muxRate = (1 << 22) - 1;
            }
        }
        if (_muxRate <= 0) throw Invalid("Invalid mux rate");
        if (_vcd)
        {
            long overhead = audioRate * 2294L * (2324 - 2279) + videoRate * 2279L * (2324 - 2294);
            _vcdPaddingNum = (2324L * 75 * 8 - bitrate) * 2279 * 2294 - overhead;
        }
        _packFreq = _vcd || _mpeg2 ? 1 : 2 * bitrate / _packetSize / 8;
        if (_packFreq == 0) _packFreq = 1;
        _systemFreq = _mpeg2 ? _packFreq * 40 : _vcd ? int.MaxValue : _packFreq * 5;
        if (_systemFreq == 0) _systemFreq = 1;
    }

    // ---------------------------------------------------------------- packs

    private void Fill(byte v, int n)
    {
        Span<byte> b = stackalloc byte[256];
        b.Fill(v);
        for (; n > 0; n -= b.Length) IO.Write(b[..Math.Min(n, b.Length)]);
    }

    private void WriteTimestamp(int id, long t)
    {
        IO.WriteByte((byte)(id << 4 | (int)(t >> 30 & 7) << 1 | 1));
        IO.WriteU16BE((ushort)((t >> 15 & 0x7fff) << 1 | 1));
        IO.WriteU16BE((ushort)((t & 0x7fff) << 1 | 1));
    }

    /// <summary>put_padding_packet.</summary>
    private void WritePadding(int n)
    {
        IO.WriteU32BE(PaddingStream);
        IO.WriteU16BE((ushort)(n - 6));
        if (!_mpeg2)
        {
            IO.WriteByte(0x0F);
            n--;
        }
        Fill(0xFF, n - 6);
    }

    /// <summary>get_nb_frames.</summary>
    private static int FrameCount(PsStream s, int len)
    {
        int n = 0;
        for (int i = s.Premux; len > 0 && i != s.Tail; i++)
        {
            ref var d = ref s[i];
            if (d.Size == d.Unwritten) n++;
            len -= d.Unwritten;
        }
        return n;
    }

    /// <summary>The empty navigation packets at the start of a VOBU.</summary>
    private void WriteNavigation()
    {
        IO.WriteU32BE(PrivateStream2);
        IO.WriteU16BE(0x03D4);
        Fill(0, 980); // substream 0 (PCI)
        IO.WriteU32BE(PrivateStream2);
        IO.WriteU16BE(0x03FA);
        IO.WriteByte(1); // DSI
        Fill(0, 1017);
    }

    /// <summary>flush_packet.</summary>
    private int FlushPacket(PsStream s, long pts, long dts, long scr, int trailer)
    {
        int id = s.Id, zeros = 0, pad = 0, n = 0;
        bool general = false;
        if (_packetNumber % _packFreq == 0 || _lastScr != scr)
        {
            int size = n = PackHeader(scr);
            _lastScr = scr;
            if (_vcd)
            {
                if (s.PacketNumber == 0) n += SystemHeader(n, id);
            }
            else if (_dvd)
            {
                if (s.AlignIframe || _packetNumber == 0)
                {
                    int fill = _packetSize - size - 10;
                    if (pts != NoPts) fill -= dts != pts ? 10 : 5;
                    if (s.BytesToIframe == 0 || _packetNumber == 0)
                    {
                        n += SystemHeader(n, 0);
                        IO.Write(_header.AsSpan(0, n));
                        WriteNavigation();
                        _packetNumber++;
                        s.AlignIframe = false;
                        scr += ScrStep;
                        n = PackHeader(scr);
                        _lastScr = scr;
                    }
                    else if (s.BytesToIframe < fill) pad = fill - s.BytesToIframe;
                }
            }
            else if (_packetNumber % _systemFreq == 0) n += SystemHeader(n, 0);
        }
        IO.Write(_header.AsSpan(0, n));
        int packet = _packetSize - n;
        if (_vcd && (id & 0xE0) == AudioId) zeros += 20;
        if (_vcd && s.PacketNumber == 0 || _svcd && _packetNumber == 0)
        {
            if (_svcd) general = true;
            pad = packet - zeros;
        }
        packet -= pad + zeros;
        int payload = 0, stuffing = 0;
        if (packet > 0)
        {
            packet -= 6;
            int header = _mpeg2 ? s.PacketNumber == 0 ? 7 : 4 : 0;
            if (pts != NoPts) header += dts != pts ? 10 : 5;
            else if (!_mpeg2) header++;
            payload = packet - header;
            uint start = 0x100u + (uint)id;
            if (id < 0xC0)
            {
                start = PrivateStream1;
                payload -= id >= 0xA0 ? 7 : id >= 0x40 ? 4 : 1;
            }
            stuffing = payload - s.Available;
            // the first byte of the next frame does not fit: no time stamp
            if (payload <= trailer && pts != NoPts)
            {
                int len = (dts != pts ? 5 : 0) + (_mpeg2 ? 5 : 4);
                pts = dts = NoPts;
                header -= len;
                if (_dvd && s.AlignIframe)
                {
                    pad += len;
                    packet -= len;
                }
                else payload += len;
                stuffing += len;
                if (payload > trailer) stuffing += payload - trailer;
            }
            // too little for a padding packet
            if (pad is > 0 and <= 7)
            {
                packet += pad;
                payload += pad;
                stuffing = stuffing < 0 ? pad : stuffing + pad;
                pad = 0;
            }
            if (stuffing < 0) stuffing = 0;
            if (start == PrivateStream1 && id >= 0xA0 && payload < s.Available) stuffing += payload % s.LpcmAlign;
            if (stuffing > 16)
            {
                pad += stuffing;
                packet -= stuffing;
                payload -= stuffing;
                stuffing = 0;
            }
            int frames = FrameCount(s, payload - stuffing);
            WritePesHeader(s, start, packet, header, stuffing, pts, dts);
            if (start == PrivateStream1)
            {
                IO.WriteByte((byte)id);
                if (id >= 0xA0)
                {
                    IO.WriteByte(7);
                    IO.WriteU16BE(4);
                    IO.Write(s.LpcmHeader);
                }
                else if (id >= 0x40)
                {
                    IO.WriteByte((byte)frames);
                    IO.WriteU16BE((ushort)(trailer + 1));
                }
            }
            int data = payload - stuffing;
            if (data < 0 || data > s.Available) throw Invalid("The packet size is too small for this stream");
            IO.Write(s.Fifo.AsSpan(s.FifoStart, data));
            s.FifoStart += data;
            s.BytesToIframe -= data;
        }
        if (pad > 0) WritePadding(pad);
        Fill(0, zeros);
        _packetNumber++;
        if (!general) s.PacketNumber++;
        return payload - stuffing;
    }

    private void WritePesHeader(PsStream s, uint start, int packet, int header, int stuffing, long pts, long dts)
    {
        IO.WriteU32BE(start);
        IO.WriteU16BE((ushort)packet);
        if (!_mpeg2)
        {
            Fill(0xFF, stuffing);
            if (pts == NoPts) IO.WriteByte(0x0F);
            else if (dts == pts) WriteTimestamp(2, pts);
            else
            {
                WriteTimestamp(3, pts);
                WriteTimestamp(1, dts);
            }
            return;
        }
        int flags = (pts == NoPts ? 0 : dts != pts ? 0xC0 : 0x80) | (s.PacketNumber == 0 ? 1 : 0);
        IO.WriteByte(0x80);
        IO.WriteByte((byte)flags);
        IO.WriteByte((byte)(header - 3 + stuffing));
        if ((flags & 0x80) != 0) WriteTimestamp((flags & 0x40) != 0 ? 3 : 2, pts);
        if ((flags & 0x40) != 0) WriteTimestamp(1, dts);
        if ((flags & 1) != 0)
        {
            IO.WriteByte(0x10);
            IO.WriteU16BE((ushort)((s.Id & 0xE0) == AudioId ? 0x4000 | s.MaxBufferSize / 128 : 0x6000 | s.MaxBufferSize / 1024));
        }
        Fill(0xFF, 1 + stuffing);
    }

    private long ScrStep => _packetSize * 90000L / (_muxRate * 50L);

    /// <summary>get_vcd_padding_size.</summary>
    private int VcdPadding(long pts) => _vcdPaddingNum > 0 && pts != NoPts
        ? Math.Max((int)(MathUtil.Rescale(_vcdPaddingNum, pts, 90000L * 8 * VcdPaddingDen) - _vcdPaddingWritten), 0) : 0;

    /// <summary>remove_decoded_packets.</summary>
    private void RemoveDecoded(long scr)
    {
        for (int i = 0; i < _streams.Length; i++)
        {
            var s = _streams[i];
            while (s.Decode != s.Tail && scr > s[s.Decode].Dts)
            {
                int size = s[s.Decode].Size;
                if (s.BufferIndex < size || s.Decode == s.Premux)
                {
                    Log.Error($"buffer underflow st={i} bufi={s.BufferIndex} size={size}");
                    break;
                }
                s.BufferIndex -= size;
                s.Decode++;
            }
        }
    }

    /// <summary>output_packet: writes one pack if a stream has enough data.</summary>
    private bool OutputPack(bool flush)
    {
        bool ignoreConstraints = false, ignoreDelay = false;
        long scr = _lastScr;
        PsStream? best;
        while (true)
        {
            best = null;
            int bestScore = int.MinValue;
            foreach (var s in _streams)
            {
                int avail = s.Available, space = s.MaxBufferSize - s.BufferIndex, rel = (int)(1024L * space / s.MaxBufferSize);
                if (_packetSize > avail && !flush && s.Type != MediaType.Subtitle) return false;
                if (avail == 0 || space < _packetSize && !ignoreConstraints) continue;
                if (s.Premux != s.Tail && s[s.Premux].Dts - scr > _maxDelay && !ignoreDelay) continue;
                if (s.Decode != s.Tail && s[s.Decode].Size > s.BufferIndex) rel += 1 << 28;
                if (rel > bestScore) (bestScore, best) = (rel, s);
            }
            if (best != null) break;
            long bestDts = long.MaxValue;
            bool premux = false;
            foreach (var s in _streams)
            {
                if (s.Decode != s.Tail) bestDts = Math.Min(bestDts, s[s.Decode].Dts);
                premux |= s.Premux != s.Tail;
            }
            if (bestDts < long.MaxValue)
            {
                if (scr >= bestDts + 1 && !ignoreConstraints)
                {
                    Log.Error("packet too large, ignoring buffer limits to mux it");
                    ignoreConstraints = true;
                }
                scr = Math.Max(bestDts + 1, scr);
                RemoveDecoded(scr);
            }
            else if (premux && flush)
            {
                Log.Error("delay too large, ignoring ...");
                ignoreDelay = ignoreConstraints = true;
            }
            else return false;
        }

        int at = best.Premux, trailer = 0;
        if (best[at].Unwritten != best[at].Size) trailer = best[at++].Unwritten;
        int size = at != best.Tail ? FlushPacket(best, best[at].Pts, best[at].Dts, scr, trailer) : FlushPacket(best, NoPts, NoPts, scr, trailer);
        // some packets hold only headers and padding; C writes them without end when the headers leave no room in any packet
        _withoutData = size > 0 ? 0 : _withoutData + 1;
        if (_withoutData > 1000) throw Invalid("The packet size is too small for this stream");
        if (_vcd)
            while (VcdPadding(best[best.Premux].Pts) >= _packetSize)
            {
                Fill(0, _packetSize);
                _vcdPaddingWritten += _packetSize;
                _packetNumber++;
                _lastScr += ScrStep;
            }
        best.BufferIndex += size;
        _lastScr += ScrStep;
        while (best.Premux != best.Tail && best[best.Premux].Unwritten <= size) size -= best[best.Premux++].Unwritten;
        if (size != 0) best[best.Premux].Unwritten -= size;
        RemoveDecoded(_lastScr);
        return true;
    }

    /// <summary>mpeg_mux_write_packet.</summary>
    public override void WritePacket(Packet pkt)
    {
        var s = _streams[pkt.StreamIndex];
        var par = Streams[pkt.StreamIndex].Par;
        ReadOnlySpan<byte> d = pkt.Data;
        long preload = MathUtil.Rescale(_preload, 90000, 1_000_000), pts = pkt.Pts, dts = pkt.Dts;
        if (_lastScr == NoPts)
        {
            if (dts == NoPts || dts < preload && AvoidNegativeTs != 0 || _dvd)
            {
                if (dts != NoPts) _preload = (int)(_preload + MathUtil.Rescale(-dts, 1_000_000, 90000)); // an int in C
                _lastScr = 0;
            }
            else
            {
                _lastScr = dts - preload;
                _preload = 0;
            }
            preload = MathUtil.Rescale(_preload, 90000, 1_000_000);
        }
        if (dts != NoPts) dts += preload;
        if (pts != NoPts) pts += preload;
        if (par.CodecId == CodecId.Pcm_dvd)
        {
            if (d.Length < 3) throw Invalid($"Invalid packet size {d.Length}");
            d = d[3..];
        }
        s.Add(new() { Pts = pts, Dts = dts, Size = d.Length, Unwritten = d.Length });
        if (_dvd && s.Type == MediaType.Video && (pkt.Flags & PacketFlags.Key) != 0 && (_packetNumber == 0 || pts != NoPts && pts - s.VobuStartPts >= 36000))
        {
            s.BytesToIframe = s.Available;
            s.AlignIframe = true;
            s.VobuStartPts = pts;
        }
        s.Append(d);
        while (OutputPack(false)) { }
    }

    /// <summary>mpeg_mux_end.</summary>
    public override void WriteTrailer()
    {
        while (OutputPack(true)) { }
    }
}
