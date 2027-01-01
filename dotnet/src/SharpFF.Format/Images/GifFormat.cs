// Ports of libavformat/gifdec.c and gif.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Images;

internal sealed class GifDemuxer : Demuxer
{
    private int _totalIter, _iter;
    private bool _ignoreLoop;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    private void SkipSubBlocks()
    {
        int n;
        while ((n = IO.ReadByte()) != 0) IO.Skip(n);
    }

    private void Resync()
    {
        for (int i = 0; i < 6; i++)
        {
            byte b = IO.ReadByte();
            if (b != "GIF87a"u8[i] && b != "GIF89a"u8[i]) i = b != 'G' ? -1 : 0;
            if (IO.Eof) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
        }
    }

    public override void ReadHeader()
    {
        int defaultDelay = Options.GetInt("default_delay", 10, 0, 6000);
        Options.GetInt("min_delay", 2, 0, 6000); // these two have no effect in C either
        Options.GetInt("max_gif_delay", 65535, 0, 65535);
        _ignoreLoop = Options.GetBool("ignore_loop", 1) != 0;
        Resync();
        long start = IO.Position;
        int w = IO.ReadU16LE(), h = IO.ReadU16LE(), flags = IO.ReadByte();
        IO.Skip(1);
        int n = IO.ReadByte();
        if (w == 0 || h == 0) throw SharpFFException.InvalidData("invalid GIF size");
        var st = NewStream();
        long frames = 0, duration = 0;
        if (IO.CanSeek)
        {
            if ((flags & 0x80) != 0) IO.Skip(3 * (1 << ((flags & 7) + 1)));
            Span<byte> data = stackalloc byte[256];
            while (true)
            {
                int type = IO.ReadByte();
                if (type == 0x3b || IO.Eof) break;
                if (type == 0x2c)
                {
                    IO.Skip(8);
                    flags = IO.ReadByte();
                    if ((flags & 0x80) != 0) IO.Skip(3 * (1 << ((flags & 7) + 1)));
                    IO.Skip(1);
                    SkipSubBlocks();
                    frames++;
                    continue;
                }
                if (type != 0x21) break;
                int sub = IO.ReadByte();
                if (sub == 0xfe)
                {
                    using var text = new MemoryStream();
                    int len;
                    while ((len = IO.ReadByte()) != 0) text.Write(data[..IO.ReadExact(data[..len])]);
                    var all = text.GetBuffer().AsSpan(0, (int)text.Length);
                    int end = all.IndexOf((byte)0);
                    Meta.Set(Metadata, "comment", Encoding.UTF8.GetString(end < 0 ? all : all[..end]));
                }
                else if (sub == 0xf9)
                {
                    int len = IO.ReadByte();
                    if (len == 4)
                    {
                        IO.Skip(1);
                        int delay = IO.ReadU16LE();
                        duration += delay != 0 ? delay : defaultDelay;
                        IO.Skip(1);
                    }
                    else IO.Skip(len);
                    SkipSubBlocks();
                }
                else if (sub == 0xff)
                {
                    int len = IO.ReadByte();
                    if (len == 0 || IO.ReadExact(data[..len]) <= 0) break;
                    if (len == 11)
                    {
                        len = IO.ReadByte();
                        if (len == 0 || IO.ReadExact(data[..len]) <= 0) break;
                        if (len == 3 && data[0] == 1)
                        {
                            _totalIter = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
                            if (_totalIter == 0) _totalIter = -1;
                        }
                    }
                    SkipSubBlocks();
                }
                else SkipSubBlocks();
            }
            IO.Seek(start - 6);
        }
        st.SetTimeBase(1, 100);
        st.NeedParsing = ParseMode.FullRaw;
        (st.Par.CodecType, st.Par.CodecId, st.Par.Width, st.Par.Height) = (MediaType.Video, CodecId.Gif, w, h);
        if (frames > 1) st.AvgFrameRate = Rational.Reduce(100, duration / frames);
        else if (duration != 0) st.AvgFrameRate = new(100, (int)duration);
        (st.StartTime, st.Duration, st.FrameCount) = (0, duration, frames);
        if (n != 0) st.Par.SampleAspectRatio = new(n + 15, 64);
    }

    public override bool ReadPacket(Packet pkt)
    {
        long pos = IO.Position;
        if (IO.CanSeek && !_ignoreLoop && pos >= IO.Length && (_totalIter < 0 || ++_iter < _totalIter)) IO.Seek(pos = 0);
        if (!IO.ReadPacket(pkt, 1024)) return false;
        pkt.Flags = PacketFlags.None; // avio_read_partial: a short read is not marked corrupt
        pkt.StreamIndex = 0;
        pkt.Position = pos;
        return true;
    }
}

internal sealed class GifMuxer : Muxer
{
    public override bool TsNegative => false;

    private readonly Packet _prev = new();
    private bool _have, _haveEnd;
    private int _loop, _lastDelay, _duration;

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != CodecId.Gif) throw SharpFFException.InvalidArgument("GIF muxer supports only a single video GIF stream.");
        Streams[0].SetTimeBase(1, 100);
        _loop = Options.GetInt("loop", 0, -1, 65535);
        _lastDelay = Options.GetInt("final_delay", -1, -1, 65535);
    }

    /// <summary>gif_parse_packet: position of the delay field, or 0.</summary>
    private static int FindDelay(ReadOnlySpan<byte> d)
    {
        int p = 0;
        byte Next(ReadOnlySpan<byte> s) => p < s.Length ? s[p++] : (byte)0;
        while (p < d.Length)
        {
            if (Next(d) != 0x21) return 0;
            int x = Next(d);
            while (x != 0xf9 && p < d.Length)
            {
                int n = Next(d);
                if (n == 0) break;
                p = Math.Min(p + n, d.Length);
            }
            if (x == 0xf9) return p + 2;
        }
        return 0;
    }

    private int Delay(Packet? next)
    {
        if (next is not null && next.Pts != FFConst.NoPts) _duration = (int)Math.Clamp(next.Pts - _prev.Pts, 0, 65535);
        else if (next is null && _lastDelay >= 0) _duration = _lastDelay;
        else if (_prev.Duration != 0) _duration = (int)_prev.Duration;
        return _duration;
    }

    private void Body(ReadOnlySpan<byte> d, Packet? next)
    {
        int at = FindDelay(d);
        if (at > 0 && at < d.Length - 2)
        {
            IO.Write(d[..at]);
            IO.WriteU16LE((ushort)Delay(next));
            d = d[(at + 2)..];
        }
        IO.Write(d);
    }

    private void Flush(Packet? next)
    {
        ReadOnlySpan<byte> d = _prev.Data;
        if (d.Length > 0) _haveEnd = d[^1] == 0x3b;
        if (IO.Position == 0) // in a pipe of several files only the first one gets the loop extension
        {
            int off = 13;
            if (d.Length < 13) throw SharpFFException.InvalidArgument("GIF packet too small");
            if ((d[10] & 0x80) != 0) off += 3 * (1 << ((d[10] & 7) + 1));
            if (d.Length < off + 2) throw SharpFFException.InvalidArgument("GIF packet too small");
            IO.Write(d[..off]);
            if (d[off] == 0x21 && d[off + 1] == 0xff) off += 19;
            if (d.Length <= off) throw SharpFFException.InvalidArgument("GIF packet too small");
            if (_loop >= 0)
            {
                IO.WriteByte(0x21);
                IO.WriteByte(0xff);
                IO.WriteByte(11);
                IO.Write("NETSCAPE2.0"u8);
                IO.WriteByte(3);
                IO.WriteByte(1);
                IO.WriteU16LE((ushort)_loop);
                IO.WriteByte(0);
            }
            d = d[off..];
        }
        Body(d, next);
    }

    public override void WritePacket(Packet pkt)
    {
        if (_have) Flush(pkt);
        _prev.Unref();
        _prev.Ref(pkt);
        _have = true;
    }

    public override void WriteTrailer()
    {
        if (!_have) throw SharpFFException.InvalidArgument("no GIF packet written");
        Flush(null);
        if (!_haveEnd) IO.WriteByte(0x3b);
        _prev.Unref();
    }
}
