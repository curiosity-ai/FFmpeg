// Port of libavformat/mp3enc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.MpegAudio;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>MP3 with an ID3v2 tag, attached pictures and a Xing header.</summary>
internal sealed class Mp3Muxer : Muxer
{
    private const int Bags = 400, TocSize = 100, XingSize = 156;

    private Id3Writer? _tag;
    private byte[]? _xing;
    private uint _crc, _audioSize, _want = 1, _seen, _firstHeader;
    private long _xingPos, _delay, _padding;
    private int _xingOffset, _frames, _size, _pos, _firstBitRate, _audio = -1, _pictures;
    private bool _variable, _delayDone, _v1, _writeXing;
    private readonly int[] _bag = new int[Bags];
    private MpaHeader _xingHeader;
    private PacketQueue? _queue;
    private bool[] _pictureSeen = [];

    public override bool TsNegative => true;

    public override void WriteHeader()
    {
        int version = Options.Int("id3v2_version", 4, 0, 4);
        (_v1, _writeXing) = (Options.Bool("write_id3v1", false), Options.Bool("write_xing", true));
        if (version is not (0 or 3 or 4)) throw SharpFFException.InvalidArgument($"Invalid ID3v2 version requested: {version}. Only 3, 4 or 0 (disabled) are allowed.");
        foreach (var st in Streams)
        {
            if (st.Par.CodecType == MediaType.Audio)
            {
                if (_audio >= 0 || st.Par.CodecId != CodecId.Mp3) throw SharpFFException.InvalidArgument("Invalid audio stream. Exactly one MP3 audio stream is required.");
                _audio = st.Index;
            }
            else if (st.Par.CodecType != MediaType.Video) throw SharpFFException.InvalidArgument("Only audio streams and pictures are allowed in MP3.");
        }
        if (_audio < 0) throw SharpFFException.InvalidArgument("No audio stream present.");
        _pictures = Streams.Count - 1;
        _pictureSeen = new bool[Streams.Count];
        if (_pictures != 0 && version == 0) throw SharpFFException.InvalidArgument("Attached pictures were requested, but the ID3v2 header is disabled.");
        if (version != 0) (_tag = new(version)).Metadata(this);
        if (_pictures == 0) Start();
    }

    /// <summary>mp3_queue_flush: the tag is complete, audio can follow.</summary>
    private void Start()
    {
        _pictures = 0;
        _tag?.Finish(IO, Options.GetInt("metadata_header_padding", -1));
        WriteXing();
        if (_queue is null) return;
        using var p = new Packet();
        while (_queue.TryGet(p)) WriteAudio(p);
    }

    private void WriteXing()
    {
        var par = Streams[_audio].Par;
        if (!IO.CanSeek || !_writeXing) return;
        int rate = 0, version = 0;
        for (; rate < 3; rate++)
        {
            int f = rate == 0 ? 44100 : rate == 1 ? 48000 : 32000;
            version = par.SampleRate == f ? 3 : par.SampleRate == f / 2 ? 2 : par.SampleRate == f / 4 ? 0 : -1;
            if (version >= 0) break;
        }
        int channels = par.ChannelLayout.Channels;
        if (rate == 3 || channels is not (1 or 2)) return;
        uint header = 0xff000000 | (uint)(0xe0 | version << 3 | 3) << 16 | (uint)rate << 10 | (channels == 1 ? 0xc0u : 0);
        int best = 0;
        long error = int.MaxValue;
        for (int i = 1; i < 15; i++)
        {
            _ = MpaHeader.Decode(header | (uint)i << 12, out var h);
            long e = Math.Abs((int)(h.BitRate - par.BitRate));
            if (e < error) (error, best) = (e, i);
        }
        int needed;
        for (; ; best++)
        {
            if (best >= 15) return;
            if (MpaHeader.Decode(header | (uint)best << 12, out _xingHeader) != 0) throw SharpFFException.InvalidData("bad MP3 header");
            _xingOffset = (_xingHeader.Lsf ? _xingHeader.Channels == 1 ? 9 : 17 : _xingHeader.Channels == 1 ? 17 : 32) + 4;
            needed = _xingOffset + XingSize;
            if (needed <= _xingHeader.FrameSize) break;
        }
        var x = _xing = new byte[_xingHeader.FrameSize];
        BinaryPrimitives.WriteUInt32BigEndian(x, header | (uint)best << 12);
        var d = x.AsSpan(_xingOffset);
        "Xing"u8.CopyTo(d);
        d[7] = 15; // frames, size, table of contents, quality
        _size = _xingHeader.FrameSize;
        for (int i = 0; i < TocSize; i++) d[16 + i] = (byte)(255 * i / TocSize);
        var name = Meta.Get(Streams[_audio].Metadata, "encoder") is { } enc ? enc == "Lavc libmp3lame" ? "Lavf lame"u8 : Encoding.UTF8.GetBytes(enc) : "Lavf"u8;
        name[..Math.Min(name.Length, 9)].CopyTo(d[120..]);
        _xingPos = IO.Position;
        IO.Write(x);
        _audioSize = (uint)x.Length;
    }

    private void AddFrame(int size)
    {
        _frames++;
        _seen++;
        _size += size;
        if (_want != _seen) return;
        _bag[_pos] = _size;
        if (++_pos == Bags)
        {
            for (int i = 1; i < Bags; i += 2) _bag[i >> 1] = _bag[i];
            _want *= 2;
            _pos = Bags / 2;
        }
        _seen = 0;
    }

    private void WriteAudio(Packet p)
    {
        var d = p.Data;
        if (d.Length >= 4)
        {
            uint h = BinaryPrimitives.ReadUInt32BigEndian(d);
            if (MpaHeader.Decode(h, out var hdr) >= 0)
            {
                if (_firstBitRate == 0) _firstBitRate = hdr.BitRate;
                if (hdr.BitRate == 0 || _firstBitRate != hdr.BitRate) _variable = true;
                if (_xing is not null && _firstHeader == 0)
                {
                    if (hdr.Layer != _xingHeader.Layer || hdr.SampleRate != _xingHeader.SampleRate || hdr.Channels != _xingHeader.Channels)
                        throw SharpFFException.InvalidData("Error: audio packet does not match the Xing header");
                    _firstHeader = h;
                }
            }
            else Log.Warn("Audio packet of size " + d.Length + " is invalid, writing it anyway.");
            if (_xing is not null)
            {
                AddFrame(d.Length);
                _audioSize += (uint)d.Length;
                _crc = Crc.Crc16AnsiLe.Update(_crc, d);
                if (p.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } s)
                {
                    uint skip = BinaryPrimitives.ReadUInt32LittleEndian(s), discard = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(4));
                    if (!_delayDone) _delay += skip;
                    _delayDone |= skip != _xingHeader.Samples;
                    _padding = discard != 0 ? _padding + discard : 0;
                }
                else (_delayDone, _padding) = (true, 0);
            }
        }
        IO.Write(d);
    }

    public override void WritePacket(Packet p)
    {
        if (p.StreamIndex == _audio)
        {
            if (_pictures == 0) WriteAudio(p);
            else (_queue ??= new(new())).Put(p);
            return;
        }
        if (_pictures == 0 || _pictureSeen[p.StreamIndex]) return;
        _pictureSeen[p.StreamIndex] = true;
        _tag!.Picture(Streams[p.StreamIndex], p.Data);
        if (--_pictures == 0) Start();
    }

    private void UpdateXing(byte[] x)
    {
        var d = x.AsSpan(_xingOffset);
        if (!_variable) "Info"u8.CopyTo(d);
        if (_firstHeader != 0)
        {
            const uint Own = 1u << 16 | 0xfu << 12 | 1u << 9; // error protection, bit rate, padding
            BinaryPrimitives.WriteUInt32BigEndian(x, _firstHeader & ~Own | BinaryPrimitives.ReadUInt32BigEndian(x) & Own);
        }
        BinaryPrimitives.WriteInt32BigEndian(d[8..], _frames);
        BinaryPrimitives.WriteInt32BigEndian(d[12..], _size);
        d[16] = 0;
        for (int i = 1; i < TocSize; i++) d[16 + i] = (byte)Math.Min((int)(256L * _bag[i * _pos / TocSize] / _size), 255);
        foreach (var sd in Streams[0].Par.SideData)
        {
            if (sd.Type != (int)PacketSideDataType.Replaygain || sd.Data.Length < 16) continue;
            var rg = sd.Data;
            BinaryPrimitives.WriteUInt32BigEndian(d[131..], (uint)MathUtil.Rescale(BinaryPrimitives.ReadUInt32LittleEndian(rg.AsSpan(4)), 1 << 23, 100000));
            Gain(d[135..], BinaryPrimitives.ReadInt32LittleEndian(rg), 1 << 13);
            Gain(d[137..], BinaryPrimitives.ReadInt32LittleEndian(rg.AsSpan(8)), 1 << 14);
            break;
        }
        _delay = Math.Min(Math.Max(_delay - MpaHeader.DecoderDelay, 0), 4095);
        if (_padding != 0) _padding = Math.Min(_padding + MpaHeader.DecoderDelay, 4095);
        uint gap = (uint)(_delay << 12) + (uint)_padding;
        (d[141], d[142], d[143]) = ((byte)(gap >> 16), (byte)(gap >> 8), (byte)gap);
        BinaryPrimitives.WriteUInt32BigEndian(d[(XingSize - 8)..], _audioSize);
        BinaryPrimitives.WriteUInt16BigEndian(d[(XingSize - 4)..], (ushort)_crc);
        // always 190 bytes: C continues in the padding when the frame is shorter
        uint crc = Crc.Crc16AnsiLe.Update(0, x.AsSpan(0, Math.Min(190, x.Length)));
        if (x.Length < 190) crc = Crc.Crc16AnsiLe.Update(crc, stackalloc byte[190 - x.Length]);
        BinaryPrimitives.WriteUInt16BigEndian(d[(XingSize - 2)..], (ushort)crc);
        long end = IO.Position;
        IO.Seek(_xingPos);
        IO.Write(x);
        IO.Seek(end);

        static void Gain(Span<byte> d, int gain, int kind)
        {
            if (gain == int.MinValue) return;
            BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)(Math.Abs(gain / 10000) & 0x1ff | (gain < 0 ? 0x200 : 0) | kind));
        }
    }

    public override void WriteTrailer()
    {
        if (_pictures != 0)
        {
            Log.Warn("No packets were sent for some of the attached pictures.");
            Start();
        }
        Span<byte> tag = stackalloc byte[Id3.V1TagSize];
        if (_v1 && Id3Writer.CreateV1(Metadata, tag)) IO.Write(tag);
        if (_xing is not null) UpdateXing(_xing);
    }

    public override void Dispose()
    {
        _queue?.Clear();
        base.Dispose();
    }
}
