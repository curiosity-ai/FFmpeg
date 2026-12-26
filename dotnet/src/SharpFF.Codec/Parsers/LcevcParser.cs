// Port of libavcodec/lcevc_parser.c and the tables of lcevctab.c it uses (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.H264;
using SharpFF.Util;

namespace SharpFF.Codec.Parsers;

/// <summary>LCEVC enhancement data as a stream of its own: access units with start codes or, with lvcC extradata, unit sizes.</summary>
internal sealed class LcevcParser : Parser
{
    private const int NonIdr = 28, Idr = 29;
    private readonly FrameCombiner _combiner = new();
    private byte[] _rbsp = [];
    private ulong _state;
    private bool _found;
    private int _lengthSize; // 0: start codes

    private static ReadOnlySpan<ushort> Sizes =>
    [
        0, 0, 360, 200, 400, 240, 480, 320, 640, 360, 640, 480, 768, 480, 800, 600, 852, 480, 854, 480, 856, 480, 960, 540, 960, 640, 1024, 576, 1024, 600, 1024, 768,
        1152, 864, 1280, 720, 1280, 800, 1280, 1024, 1360, 768, 1366, 768, 1400, 1050, 1440, 900, 1600, 1200, 1680, 1050, 1920, 1080, 1920, 1200, 2048, 1080, 2048, 1152,
        2048, 1536, 2160, 1440, 2560, 1440, 2560, 1600, 2560, 2048, 3200, 1800, 3200, 2048, 3200, 2400, 3440, 1440, 3840, 1600, 3840, 2160, 3840, 2400,
        4096, 2160, 4096, 3072, 5120, 2880, 5120, 3200, 5120, 4096, 6400, 4096, 6400, 4800, 7680, 4320, 7680, 4800,
    ];

    internal static (int Width, int Height) Resolution(int type) => type * 2 < Sizes.Length ? (Sizes[type * 2], Sizes[type * 2 + 1]) : (0, 0);

    private static readonly PixelFormat[] s_formats =
    [
        PixelFormat.Gray, PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p, PixelFormat.Gray10le, PixelFormat.Yuv420p10le, PixelFormat.Yuv422p10le, PixelFormat.Yuv444p10le,
        PixelFormat.Gray12le, PixelFormat.Yuv420p12le, PixelFormat.Yuv422p12le, PixelFormat.Yuv444p12le, PixelFormat.Gray14le, PixelFormat.Yuv420p14le, PixelFormat.Yuv422p14le, PixelFormat.Yuv444p14le,
    ];

    public LcevcParser() => PictureType = PictureType.None;

    public override void Configure(CodecParameters par)
    {
        if (par.ExtraData is { Length: > 4 } d) _lengthSize = d[0] != 0 ? (d[4] >> 6) + 1 : 0;
    }

    private int FindEnd(ReadOnlySpan<byte> d)
    {
        for (int i = 0; i < d.Length; i++)
        {
            _state = _state << 8 | d[i];
            if ((_state >> 24 & 0xFFFFFF) != 1 || (_state >> 17 & 31) is not (NonIdr or Idr)) continue;
            _found = !_found;
            if (!_found) return i - ((_state >> 48 & 0xFF) == 0 ? 6 : 5);
        }
        return d.IsEmpty ? 0 : int.MaxValue;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = FindEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end < 0)
            foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
        if (!frame.IsEmpty) ParseComplete(frame);
        return consumed;
    }

    public override void Reset()
    {
        _combiner.Reset();
        (_state, _found) = (0, false);
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        IsKey = false;
        while (!frame.IsEmpty)
        {
            int start, size;
            if (_lengthSize != 0)
            {
                if (frame.Length < _lengthSize) return;
                long n = 0;
                foreach (byte b in frame[..(start = _lengthSize)]) n = n << 8 | b;
                if (n > frame.Length - start) return;
                size = (int)n;
            }
            else
            {
                start = frame.IndexOf("\0\0\u0001"u8);
                if (start < 0) return;
                start += 3;
                size = frame[start..].IndexOf("\0\0\u0001"u8) is >= 0 and var next ? next : frame.Length - start;
            }
            var unit = frame.Slice(start, size);
            frame = frame[(start + size)..];
            if (unit.Length < 2 || (unit[0] >> 1 & 31) is not (NonIdr or Idr)) continue;
            if ((unit[0] >> 1 & 31) == Idr) IsKey = true;
            if (_rbsp.Length < unit.Length + 64) _rbsp = new byte[unit.Length + unit.Length / 2 + 64];
            H264Packet.ExtractRbsp(unit, _rbsp, out int length);
            ParseUnit(_rbsp.AsSpan(0, length));
        }
    }

    /// <summary>parse_nal_unit.</summary>
    private void ParseUnit(ReadOnlySpan<byte> d)
    {
        while (d.Length > 0 && d[^1] == 0) d = d[..^1]; // trailing zeros are not part of the unit
        if (d.Length < 2) return;
        for (d = d[2..]; d.Length > 1;)
        {
            int code = d[0] >> 5, type = d[0] & 31, p = 1;
            ulong size = (ulong)code;
            if (code == 6) return;
            if (code == 7)
            {
                size = 0;
                for (int i = 0; i < 10; i++)
                {
                    byte b = p < d.Length ? d[p] : (byte)0;
                    p++;
                    size = size << 7 | (uint)b & 127;
                    if ((b & 128) == 0) break;
                }
            }
            if (size > (ulong)(int.MaxValue - p) || (long)size + p >= d.Length) return;
            var payload = d[p..];
            Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Lcevc };
            if (type == 0) (Par.Profile, Par.Level) = (payload[0] >> 4, payload[0] & 15);
            else if (type == 1) ParseGlobalConfig(payload);
            d = d[(p + (int)size)..];
        }
    }

    private void ParseGlobalConfig(ReadOnlySpan<byte> d)
    {
        if (d.Length < 2) return;
        bool planes = (d[0] & 0x80) != 0;
        int resolution = d[0] >> 1 & 63;
        Par!.PixelFormat = s_formats[(d[1] >> 2 & 3) * 4 + (d[1] >> 6)];
        if (resolution < 63)
        {
            (Par.Width, Par.Height) = Resolution(resolution);
            return;
        }
        // the syntax elements before the size
        if (d.Length < 5) return;
        var bits = new BitReader(d);
        bits.Skip(1 + 6 + 1 + 2 + 2 + 2);
        bool step = bits.Read(1) != 0;
        bits.Skip(3);
        int upsample = (int)bits.Read(3);
        bool filter = bits.Read(1) != 0;
        bits.Skip(4);
        int tiles = (int)bits.Read(2);
        bits.Skip(4 + (planes ? 8 : 0) + (step ? 8 : 0));
        bits.Skip((upsample == 4 ? 64 : 0) + (filter ? 8 : 0) + (tiles == 3 ? 32 : 0) + (tiles != 0 ? 8 : 0));
        if (bits.BitsLeft < 32) return;
        (Par.Width, Par.Height) = ((int)bits.Read(16), (int)bits.Read(16));
    }
}
