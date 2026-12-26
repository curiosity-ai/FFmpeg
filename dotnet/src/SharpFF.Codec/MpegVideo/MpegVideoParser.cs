// Port of libavcodec/mpegvideo_parser.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

/// <summary>Splits MPEG-1/2 elementary streams into frames (both fields of field pictures together).</summary>
public sealed class MpegVideoParser : Parser
{
    private const uint PictureStart = 0x100, SliceMin = 0x101, SliceMax = 0x1af, SeqStart = 0x1b3, ExtStart = 0x1b5, SeqEnd = 0x1b7;

    private readonly FrameCombiner _combiner = new();
    private uint _state = uint.MaxValue;
    private int _found;               // frame_start_found
    private Rational _frameRate;
    private bool _progressiveSequence;
    private int _width, _height;

    public MpegVideoParser()
    {
        PictureType = PictureType.None; // the first frame might be partial
        Par = new() { CodecType = MediaType.Video };
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = input.IsEmpty ? 0 : FindFrameEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end < 0) foreach (byte b in _combiner.Pending) _state = _state << 8 | b; // the overread bytes start the next frame
        if (!frame.IsEmpty) ParseComplete(frame);
        return consumed;
    }

    public override void Reset()
    {
        _combiner.Reset();
        _state = uint.MaxValue;
        _found = 0;
    }

    /// <summary>
    /// mpeg1_find_frame_end. _found: 0 frame start, 1 first sequence extension, 2 first field start, 3 second sequence
    /// extension, 4 searching the end. Odd states look at the picture structure byte by byte.
    /// </summary>
    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        uint state = _state;
        for (int i = 0; i < buf.Length; i++)
        {
            if ((_found & 1) != 0)
            {
                if (state == ExtStart && (buf[i] & 0xF0) != 0x80) _found--;
                else if (state == ExtStart + 2) _found = (buf[i] & 3) == 3 ? 0 : (_found + 1) & 3;
                state++;
                continue;
            }
            i = StartCode.Find(buf, i, ref state) - 1;
            if (_found == 0 && state is >= SliceMin and <= SliceMax)
            {
                i++;
                _found = 4;
            }
            if (state == SeqEnd)
            {
                _found = 0;
                _state = uint.MaxValue;
                return i + 1;
            }
            if (_found == 2 && state == SeqStart) _found = 0;
            if (_found < 4 && state == ExtStart) _found++;
            if (_found == 4 && (state & 0xFFFFFF00) == 0x100 && state is < SliceMin or > SliceMax)
            {
                _found = 0;
                _state = uint.MaxValue;
                return i - 3;
            }
            if (_found == 0 && state == PictureStart) FetchTimestamp?.Invoke(i - 3, true, i > 3);
        }
        _state = state;
        return int.MaxValue;
    }

    /// <summary>mpegvideo_extract_headers.</summary>
    public override void ParseComplete(ReadOnlySpan<byte> buf)
    {
        var par = Par!;
        int pos = 0, bitRate = 0, vbvDelay = 0, pictureExtensions = 0;
        bool sizeSet = false;
        FieldOrder first = FieldOrder.Unknown, order = FieldOrder.Unknown;
        while (pos < buf.Length)
        {
            uint code = uint.MaxValue;
            pos = StartCode.Find(buf, pos, ref code);
            var b = buf[pos..];
            if (code is uint.MaxValue or >= SliceMin and <= SliceMax) break;
            switch (code)
            {
                case PictureStart when b.Length >= 2:
                    PictureType = (PictureType)(b[1] >> 3 & 7);
                    if (b.Length >= 4) vbvDelay = (b[1] & 7) << 13 | b[2] << 5 | b[3] >> 3;
                    break;
                case SeqStart when b.Length >= 7:
                    _width = b[0] << 4 | b[1] >> 4;
                    _height = (b[1] & 0x0f) << 8 | b[2];
                    if (par.Width == 0 || par.Height == 0)
                    {
                        (par.Width, par.Height) = (_width, _height);
                        sizeSet = true;
                    }
                    par.FrameRate = _frameRate = Mpeg12Data.FrameRates[b[3] & 0xf];
                    bitRate = b[4] << 10 | b[5] << 2 | b[6] >> 6;
                    par.CodecId = CodecId.Mpeg1video;
                    break;
                case ExtStart when b.Length >= 6 && b[0] >> 4 == 1:
                    _progressiveSequence = (b[1] & 8) != 0;
                    par.VideoDelay = b[5] >> 7 ^ 1;
                    _width = _width & 0xFFF | ((b[1] & 1) << 1 | b[2] >> 7) << 12;
                    _height = _height & 0xFFF | (b[2] >> 5 & 3) << 12;
                    bitRate = bitRate & 0x3FFFF | ((b[2] & 0x1F) << 7 | b[3] >> 1) << 18;
                    if (sizeSet) (par.Width, par.Height) = (_width, _height);
                    par.FrameRate = new(_frameRate.Num * ((b[5] >> 5 & 3) + 1), _frameRate.Den * ((b[5] & 0x1f) + 1));
                    par.CodecId = CodecId.Mpeg2video;
                    break;
                case ExtStart when b.Length >= 5 && b[0] >> 4 == 8:
                    bool topFirst = (b[3] & 0x80) != 0, repeatFirst = (b[3] & 2) != 0, progressive = (b[4] & 0x80) != 0;
                    RepeatPict = !repeatFirst ? 1 : _progressiveSequence ? topFirst ? 5 : 3 : progressive ? 2 : 1;
                    order = _progressiveSequence || progressive ? FieldOrder.Progressive : topFirst ? FieldOrder.TT : FieldOrder.BB;
                    if (pictureExtensions == 0) first = (b[2] & 3) switch { 2 => FieldOrder.BB, 1 => FieldOrder.TT, _ => first };
                    pictureExtensions++;
                    break;
            }
        }
        if (par.CodecId == CodecId.Mpeg2video && bitRate is not (0 or 0x3FFFF)) par.MaxRate = 400L * bitRate;
        if (bitRate != 0 && (par.CodecId == CodecId.Mpeg1video && bitRate != 0x3FFFF || vbvDelay != 0xFFFF)) par.BitRate = 400L * bitRate;
        if (par.CodecId == CodecId.Mpeg1video || pictureExtensions > 1)
        {
            RepeatPict = 1;
            order = pictureExtensions > 1 ? first : FieldOrder.Progressive;
        }
        if (par.FieldOrder == FieldOrder.Unknown) par.FieldOrder = order;
    }
}
