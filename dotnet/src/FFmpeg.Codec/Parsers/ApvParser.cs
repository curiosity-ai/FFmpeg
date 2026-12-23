// Port of libavcodec/apv_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Parsers;

/// <summary>APV access units; reads the header of the primary frame.</summary>
internal sealed class ApvParser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private readonly CodecParameters _par = new();
    private uint _state = uint.MaxValue;
    private bool _found;

    private int FindEnd(ReadOnlySpan<byte> d)
    {
        if (d.IsEmpty) { (_found, _state) = (false, uint.MaxValue); return 0; }
        for (int i = 0; i < d.Length; i++)
        {
            _state = _state << 8 | d[i];
            if (_state != 0x61507631) continue; // aPv1
            if (!_found) { _found = true; continue; }
            (_found, _state) = (false, uint.MaxValue);
            return i - 3;
        }
        return int.MaxValue;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = _combiner.Combine(input, FindEnd(input), out int consumed);
        ReadUnits(frame);
        return consumed;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame) => ReadUnits(frame);

    public override void Reset()
    {
        _combiner.Reset();
        (_found, _state) = (false, uint.MaxValue);
    }

    private void ReadUnits(ReadOnlySpan<byte> d)
    {
        if (d.IsEmpty) return;
        (IsKey, PictureType) = (true, PictureType.I);
        if (d.StartsWith("aPv1"u8)) d = d[4..];
        while (d.Length > 4)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[4..];
            if (size < 4 || size > d.Length) return;
            var pbu = d[..(int)size];
            d = d[(int)size..];
            if (pbu[0] != 1) continue; // APV_PBU_PRIMARY_FRAME
            if (pbu.Length < 17) return;
            var h = pbu[4..];
            int width = h[3] << 16 | h[4] << 8 | h[5], height = h[6] << 16 | h[7] << 8 | h[8], chroma = h[9] >> 4, depth = (h[9] & 15) + 8;
            if (width == 0 || height == 0 || chroma is 1 or > 4 || depth is < 10 or > 16 || (h[2] & 7) != 0 || h[11] != 0 || (depth & 1) != 0) return;
            (_par.Width, _par.Height, _par.Profile, _par.Level) = (width, height, h[0], h[1]);
            bool described = h.Length > 16 && (h[13] & 0x80) != 0;
            uint color = described ? BinaryPrimitives.ReadUInt32BigEndian(h[13..]) << 1 : 0x02020200; // three times "unspecified", then the range flag
            (_par.CodecId, _par.ChromaLocation) = (CodecId.Apv, 3);
            (_par.ColorPrimaries, _par.ColorTransfer, _par.ColorSpace) = ((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8));
            _par.ColorRange = described && (h[16] & 0x40) != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
            Par = _par;
            return;
        }
    }
}
