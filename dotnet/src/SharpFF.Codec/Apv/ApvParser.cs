// Port of libavcodec/apv_parser.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Apv;

internal sealed class ApvParser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private readonly ApvFrameHeader _header = new();
    private uint _state = uint.MaxValue;
    private bool _found;

    public ApvParser() => PictureType = PictureType.None;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = _combiner.Combine(input, FindEnd(input), out int consumed);
        if (!frame.IsEmpty) ParseComplete(frame);
        return consumed;
    }

    /// <summary>find_frame_end.</summary>
    private int FindEnd(ReadOnlySpan<byte> d)
    {
        if (d.IsEmpty)
        {
            (_found, _state) = (false, uint.MaxValue);
            return 0;
        }
        for (int i = 0; i < d.Length; i++)
        {
            _state = _state << 8 | d[i];
            if (_state != ApvFrameHeader.Signature) continue;
            if (_found)
            {
                (_found, _state) = (false, uint.MaxValue);
                return i - 3;
            }
            _found = true;
        }
        return int.MaxValue;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        try
        {
            var rest = ApvFrameHeader.Open(frame);
            bool found = false;
            while (!rest.IsEmpty)
            {
                var unit = ApvFrameHeader.NextUnit(ref rest, out int type);
                if (type != ApvUnit.PrimaryFrame || found) continue;
                _header.Read(unit);
                found = true;
            }
            (IsKey, PictureType) = (true, PictureType.I);
            if (!found || (_header.BitDepth & 1) != 0) return;
        }
        catch (SharpFFException)
        {
            return; // logged by C, the packet passes
        }
        var h = _header;
        Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Apv };
        (Par.Width, Par.Height, Par.Profile, Par.Level) = (h.Width, h.Height, h.Profile, h.Level);
        (Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace) = (h.ColorPrimaries, h.TransferCharacteristics, h.MatrixCoefficients);
        Par.ColorRange = h.FullRange ? ColorRange.Jpeg : ColorRange.Mpeg;
        Par.ChromaLocation = 3; // AVCHROMA_LOC_TOPLEFT
    }

    public override void Reset()
    {
        _combiner.Reset();
        (_found, _state) = (false, uint.MaxValue);
    }
}
