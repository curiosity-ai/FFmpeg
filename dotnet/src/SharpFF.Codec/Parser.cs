// Simplified libavcodec/parser.{c,h} (LGPL-2.1-or-later).
using System.Buffers;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>AVCodecParser: splits an elementary byte stream into frames and extracts basic per-frame properties.</summary>
public abstract class Parser
{
    /// <summary>
    /// Feeds bytes. Returns how many bytes of <paramref name="input"/> were consumed; <paramref name="frame"/> is non-empty when a
    /// complete frame is available (valid until the next call). Call with empty input at end of stream until frame is empty.
    /// </summary>
    public abstract int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame);

    /// <summary>PARSER_FLAG_COMPLETE_FRAMES: inspects one already complete frame and only updates the properties below.</summary>
    public virtual void ParseComplete(ReadOnlySpan<byte> frame) { }
    /// <summary>True for the few C parsers (PNG, BMP, PNM) that ignore PARSER_FLAG_COMPLETE_FRAMES and still split and combine.</summary>
    public virtual bool IgnoresCompleteFrames => false;
    /// <summary>Called after creation and when the stream parameters change; gives access to the extradata (e.g. avcC).</summary>
    public virtual void Configure(CodecParameters par) { }
    /// <summary>Drops buffered data after a seek.</summary>
    public virtual void Reset() { }
    /// <summary>The parser is not used any more: gives large buffers back to the pool.</summary>
    public virtual void Close() { }
    /// <summary>ff_fetch_timestamp(offset, remove, fuzzy); set by the owner. Parse may call it with an offset relative to its input.</summary>
    public Action<int, bool, bool>? FetchTimestamp { get; set; }
    /// <summary>The parser reads (and may set) the timestamps below, which then change with every call, not with every frame.</summary>
    public virtual bool UsesTimestamps => false;
    /// <summary>pts and last_pts of the context; only valid if UsesTimestamps.</summary>
    public long Pts { get; set; } = FFConst.NoPts;
    public long LastPts { get; set; } = FFConst.NoPts;

    /// <summary>The parser pairs frames with the timestamps of the input itself: it gets BeginInput and sets FrameStart and FrameStamp.</summary>
    public virtual bool OwnsTimestamps => false;
    public virtual void BeginInput(in InputStamp stamp) { }
    /// <summary>Stream offset of the last frame and its timestamps; only valid if OwnsTimestamps.</summary>
    public long FrameStart { get; protected set; }
    public (long Pts, long Dts, long Pos, long Offset) FrameStamp { get; protected set; }

    // Properties of the last returned frame.
    /// <summary>As in C, starts as I (audio and intra-only parsers never change it); set None when the type is unknown.</summary>
    public PictureType PictureType { get; protected set; } = PictureType.I;
    /// <summary>null = unknown (caller derives it from the picture type / intra-only property).</summary>
    public bool? IsKey { get; protected set; }
    /// <summary>Timestamp stored in the bitstream in units of 1/sample rate or NoPts; only used for ParseMode.FullRaw (PARSER_FLAG_USE_CODEC_TS).</summary>
    public long CodecPts { get; protected set; } = FFConst.NoPts;
    /// <summary>Set by the few parsers that assign AVCodecParserContext.pts themselves (time base of the stream); applied and cleared by the owner.</summary>
    public long OverridePts { get; set; } = FFConst.NoPts;
    /// <summary>dts of the current and of the previous frame, set before Parse like <see cref="Pts"/>.</summary>
    public long Dts { get; set; } = FFConst.NoPts;
    public long LastDts { get; set; } = FFConst.NoPts;
    /// <summary>A dts chosen by the parser.</summary>
    public long OverrideDts { get; set; } = FFConst.NoPts;
    /// <summary>Samples for audio, 0 if unknown.</summary>
    public int Duration { get; protected set; }
    /// <summary>avpriv_parser_full_picture: 1 when the last picture is whole after decoding from the first one given to the parser, 0 when it is not, -1 if unknown.</summary>
    public virtual int FullPicture => -1;
    /// <summary>AVCodecParserContext.repeat_pict: the frame lasts 1 + RepeatPict fields (0 when the parser does not know about fields).</summary>
    public int RepeatPict { get; protected set; }
    /// <summary>Filled as far as the parser can determine (size, rate, profile, ...); null until known.</summary>
    public CodecParameters? Par { get; protected set; }
}

/// <summary>The input packet at the current offset: cur_frame_offset, cur_frame_end, cur_frame_pts/dts/pos and cur_offset.</summary>
public readonly record struct InputStamp(long Begin, long End, long Pts, long Dts, long Pos, long Current);

/// <summary>ff_combine_frame: accumulates input until a parser reports a frame end, in a buffer from the shared pool.</summary>
public sealed class FrameCombiner
{
    private byte[] _buf = [];
    private int _length;    // valid bytes
    private int _returned;  // bytes at the front already handed out

    /// <summary>Accumulated bytes that precede the current input.</summary>
    public ReadOnlySpan<byte> Pending => _buf.AsSpan(_returned, _length - _returned);

    /// <summary>
    /// <paramref name="end"/>: frame end position relative to the start of input (may be negative when the end is inside
    /// already buffered data), or int.MaxValue when no end was found (all input is buffered and empty is returned;
    /// empty input is the end of the stream and returns what was buffered).
    /// </summary>
    public ReadOnlySpan<byte> Combine(ReadOnlySpan<byte> input, int end, out int consumed)
    {
        Compact();
        if (end == int.MaxValue && input.IsEmpty) end = 0; // what is left at the end of the stream
        if (end == int.MaxValue)
        {
            Append(input);
            consumed = input.Length;
            return default;
        }
        if (end > 0)
        {
            consumed = end;
            if (_length == 0) return input[..end];
            Append(input[..end]);
            _returned = _length;
            return _buf.AsSpan(0, _length);
        }
        consumed = 0;
        _returned = _length + end;
        return _buf.AsSpan(0, _returned);
    }

    public void Reset() => _length = _returned = 0;

    /// <summary>Gives the buffer back; the last returned frame must not be used any more.</summary>
    public void Release()
    {
        Reset();
        if (_buf.Length > 0) ArrayPool<byte>.Shared.Return(_buf);
        _buf = [];
    }

    private void Compact()
    {
        if (_returned == 0) return;
        _buf.AsSpan(_returned, _length - _returned).CopyTo(_buf);
        _length -= _returned;
        _returned = 0;
    }

    private void Append(ReadOnlySpan<byte> d)
    {
        if (_length + d.Length > _buf.Length)
        {
            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(Math.Max(_buf.Length * 2, 4096), _length + d.Length)), old = _buf;
            old.AsSpan(0, _length).CopyTo(larger);
            _buf = larger;
            if (old.Length > 0) ArrayPool<byte>.Shared.Return(old);
        }
        d.CopyTo(_buf.AsSpan(_length));
        _length += d.Length;
    }
}

public static class ParserRegistry
{
    private static readonly Dictionary<CodecId, Func<Parser>> s_parsers = [];
    static ParserRegistry() => Registration.RegisterParsers();
    public static void Add(CodecId id, Func<Parser> create) => s_parsers[id] = create;
    public static Parser? Create(CodecId id) => s_parsers.TryGetValue(id, out var f) ? f() : null;
}
