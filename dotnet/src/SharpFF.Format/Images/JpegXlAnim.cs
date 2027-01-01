// Port of libavformat/jpegxl_anim_dec.c and jpegxl_probe of img2dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Format.Images;

/// <summary>Animated JPEG XL: the whole file is one packet, because the decoder wants it like that.</summary>
internal sealed class JpegXlAnimDemuxer : Demuxer
{
    private const int HeadSize = 256;
    private byte[]? _initial;
    private int _initialSize;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoTimestamps;

    private static bool IsContainer(ReadOnlySpan<byte> d) => d.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 12, (byte)'J', (byte)'X', (byte)'L', (byte)' ']);

    /// <summary>ff_jpegxl_parse_codestream_header: below 0 for damaged headers. Animation is the position of the animation header.</summary>
    private static int ParseHeader(ReadOnlySpan<byte> d, int level, out int animation, out Rational timeBase)
    {
        var meta = new jpegxl_parser.FFJXLMetadata();
        byte[] copy = new byte[d.Length + 64];
        d.CopyTo(copy);
        int ret;
        try { ret = new jpegxl_parser().ff_jpegxl_parse_codestream_header(new(copy), d.Length, meta, level); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException) { ret = -1; } // where C reads its padding
        (animation, timeBase) = (meta.animation_offset, meta.timebase);
        return ret;
    }

    /// <summary>ff_jpegxl_collect_codestream_header: appends what the boxes contain of the codestream.</summary>
    private static int Collect(ReadOnlySpan<byte> d, byte[] head, ref int size)
    {
        byte[] copy = new byte[d.Length + 64], part = new byte[head.Length - size + 64];
        d.CopyTo(copy);
        int copied = 0, ret = new jpegxl_parser().ff_jpegxl_collect_codestream_header(new(copy), d.Length, new(part), head.Length - size, ref copied);
        part.AsSpan(0, copied).CopyTo(head.AsSpan(size));
        size += copied;
        return ret;
    }

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int animation;
        if (d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A])) return ParseHeader(d, 5, out animation, out _) >= 0 && animation > 0 ? 100 : 0;
        if (!IsContainer(d)) return 0;
        var head = new byte[4096];
        int size = 0;
        if (Collect(d, head, ref size) <= 0 || size == 0) return 0;
        return ParseHeader(head.AsSpan(0, size), 10, out animation, out _) >= 0 && animation > 0 ? 100 : 0;
    }

    /// <summary>jpegxl_probe.</summary>
    public static int ProbeStill(ReadOnlySpan<byte> d) =>
        IsContainer(d) ? 51 : d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A]) && ParseHeader(d, 5, out _, out _) >= 0 ? 98 : 0;

    public override void ReadHeader()
    {
        var head = new byte[HeadSize];
        int size = 0;
        Span<byte> start = stackalloc byte[2];
        if (IO.ReadExact(start) == 2 && start.SequenceEqual((ReadOnlySpan<byte>)[0xFF, 0x0A]))
        {
            start.CopyTo(head);
            size = 2 + IO.ReadExact(head.AsSpan(2));
            (_initial, _initialSize) = (head[..size], size);
        }
        else
        {
            Span<byte> box = stackalloc byte[12];
            start.CopyTo(box);
            bool cut = IO.ReadExact(box[2..]) != 10;
            if (!IsContainer(box)) throw SharpFFException.InvalidData("not a JPEG XL file");
            if (cut) throw new SharpFFException(ErrorCode.EndOfFile, "no JPEG XL header");
            _initial = [0, 0, 0, 12, (byte)'J', (byte)'X', (byte)'L', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A];
            _initialSize = 12;
            var buf = new byte[4096];
            while (true)
            {
                int n = IO.ReadExact(buf);
                if (n == 0) throw new SharpFFException(ErrorCode.EndOfFile, "no JPEG XL header");
                if (_initial.Length < _initialSize + n) Array.Resize(ref _initial, 2 * _initialSize + n);
                buf.AsSpan(0, n).CopyTo(_initial.AsSpan(_initialSize));
                _initialSize += n;
                Collect(buf.AsSpan(0, n), head, ref size);
                if (size >= HeadSize || n < buf.Length) break;
            }
        }
        if (ParseHeader(head.AsSpan(0, size), 0, out int animation, out var timeBase) < 0 || animation <= 0) throw SharpFFException.InvalidData("not an animated JPEG XL file");
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Jpegxl_anim, ParseMode.Full);
        st.SetTimeBase(timeBase.Num, timeBase.Den, 1);
    }

    public override bool ReadPacket(Packet pkt)
    {
        long size = IO.Length;
        if (size < 0) throw new SharpFFException(ErrorCode.NotSupported, "the size of the file must be known");
        if (size > int.MaxValue - 64) throw SharpFFException.InvalidData("file too large");
        if (size == 0) size = 4096;
        int have = 0;
        long pos = IO.Position;
        if (_initial is not null)
        {
            have = _initialSize;
            size = Math.Max(size, have);
        }
        else if (IO.Remaining(1) <= 0) return false;
        var d = pkt.Alloc((int)size);
        _initial.AsSpan(0, have).CopyTo(d);
        _initial = null;
        int n = IO.ReadExact(d[have..]);
        if (n == 0 && IO.Eof)
        {
            pkt.Unref(); // C loses a file that is no longer than what the header took
            return false;
        }
        pkt.Shrink(have + n);
        (pkt.Position, pkt.StreamIndex) = (pos - have, 0);
        return true;
    }
}
