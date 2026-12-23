// Port of the parts of libavcodec/{parser.c,parser.h,avcodec.h,parser_internal.h} that translated parsers use (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using FFmpeg.Util;

namespace FFmpeg.Codec.CPort;

public sealed class AVCodecParser { public PS32 codec_ids; }
public sealed class FFCodecParser
{
    public AVCodecParser p;
    public PS32 codec_ids;
    public Func<object> new_priv;
    public Func<AVCodecParserContext, int> init;
    public CParse parse;
    public Action<AVCodecParserContext> close;
}
public delegate int CParse(AVCodecParserContext s, AVCodecContext avctx, ref PU8 outbuf, ref int outsize, PU8 buf, int size);

public sealed class AVCodecParserContext
{
    public object priv_data;
    public int flags, pict_type = 1, repeat_pict, key_frame = -1, duration, field_order, picture_structure, output_picture_number, width, height, coded_width, coded_height, format = -1;
    public long pts = FFConst.NoPts, dts = FFConst.NoPts, last_pts = FFConst.NoPts, last_dts = FFConst.NoPts, pos = -1;
}

public sealed class ParseContext : ICStruct<ParseContext>
{
    public PU8 buffer;
    public int index, last_index, frame_start_found, overread, overread_index;
    public uint buffer_size, state;
    public ulong state64;
    public void Clear() => (buffer, index, last_index, frame_start_found, overread, overread_index, buffer_size, state, state64) = (default, 0, 0, 0, 0, 0, 0, 0, 0);
    public void CopyFrom(ParseContext o) => (buffer, index, last_index, frame_start_found, overread, overread_index, buffer_size, state, state64) =
        (o.buffer, o.index, o.last_index, o.frame_start_found, o.overread, o.overread_index, o.buffer_size, o.state, o.state64);
}

/// <summary>Base class of translated parsers.</summary>
public abstract class CLibParser : CLib
{
    private static void Grow(ParseContext pc, int size)
    {
        if (!pc.buffer.IsNull && pc.buffer.A.Length >= size) return;
        pc.buffer = PU8.Realloc(pc.buffer, size + size / 2 + 4096);
    }

    public static int ff_combine_frame(ParseContext pc, int next, ref PU8 buf, ref int size)
    {
        for (; pc.overread > 0; pc.overread--) pc.buffer[pc.index++] = pc.buffer[pc.overread_index++];
        if (next > size) return -22;
        if (size == 0 && next == -100) next = 0;
        if ((next == -100 ? size : next) > int.MaxValue - 64 - pc.index) { pc.index = 0; return -12; }
        pc.last_index = pc.index;
        if (next == -100)
        {
            Grow(pc, size + pc.index + 64);
            memcpy(pc.buffer + pc.index, buf, size);
            memset(pc.buffer + (pc.index + size), 0, 64);
            pc.index += size;
            return -1;
        }
        size = pc.overread_index = pc.index + next;
        if (pc.index != 0)
        {
            Grow(pc, next + pc.index + 64);
            if (next > -64) memcpy(pc.buffer + pc.index, buf, next + 64);
            pc.index = 0;
            buf = pc.buffer;
        }
        if (next < -8) { pc.overread += -8 - next; next = -8; }
        for (; next < 0; next++)
        {
            pc.state = pc.state << 8 | pc.buffer[pc.last_index + next];
            pc.state64 = pc.state64 << 8 | pc.buffer[pc.last_index + next];
            pc.overread++;
        }
        return 0;
    }
    public static PU8 dirac_grow(PU8 p, int size) => !p.IsNull && p.A.Length >= size + 64 ? p : PU8.Realloc(p, size + size / 2 + 4096);
    public static void ff_parse_close(AVCodecParserContext s) { }
}

/// <summary>Runs a translated parser behind the Parser API.</summary>
public sealed class CParser : Parser
{
    private readonly FFCodecParser _p;
    private readonly AVCodecContext _c = new();
    private readonly CodecParameters _par = new();
    private AVCodecParserContext _s = new();
    private byte[] _in = new byte[64];

    private CParser(FFCodecParser p, CodecId id)
    {
        _p = p;
        _c.codec_id = (int)id;
        Open();
    }

    public static void Add(Func<FFCodecParser> create)
    {
        for (var ids = create().p.codec_ids; ids.V != 0; ids++)
        {
            var id = (CodecId)ids.V;
            ParserRegistry.Add(id, () => new CParser(create(), id));
        }
    }

    private void Open()
    {
        if (_p.new_priv is not null) _s.priv_data = _p.new_priv();
        _p.init?.Invoke(_s);
    }

    public override void Configure(CodecParameters par)
    {
        (_c.width, _c.height, _c.codec_tag, _c.sample_rate, _c.pix_fmt, _c.framerate) = (par.Width, par.Height, par.CodecTag, par.SampleRate, (int)par.PixelFormat, par.FrameRate);
        _c.extradata_size = par.ExtraData.Length;
        _c.extradata = par.ExtraData.Length > 0 ? new([.. par.ExtraData, .. new byte[64]]) : default;
    }

    public override void Reset()
    {
        _p.close?.Invoke(_s);
        _s = new();
        Open();
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        _s.flags |= 1;
        Parse(frame, out _);
        _s.flags &= ~1;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        if (_in.Length < input.Length + 64) _in = new byte[input.Length + input.Length / 2 + 64];
        input.CopyTo(_in);
        _in.AsSpan(input.Length, 64).Clear();
        PU8 o = default;
        int size = 0, used;
        frame = default;
        (_s.pts, _s.dts, _s.last_pts, _s.last_dts) = (Pts, Dts, LastPts, LastDts);
        try { used = _p.parse(_s, _c, ref o, ref size, new(_in), input.Length); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or NullReferenceException or OverflowException) { return input.Length; } // where C reads out of bounds
        if (size > 0 && !o.IsNull) frame = o.Bytes(size);
        if (_s.pts != Pts) Pts = OverridePts = _s.pts;
        if (_s.dts != Dts) Dts = OverrideDts = _s.dts;
        Report();
        return Math.Clamp(used, 0, input.Length);
    }

    private void Report()
    {
        PictureType = (PictureType)_s.pict_type;
        IsKey = _s.key_frame < 0 ? null : _s.key_frame != 0;
        (Duration, RepeatPict) = (_s.duration, _s.repeat_pict);
        if (_s.width > 0 && _c.width <= 0) _c.width = _s.width;
        if (_s.height > 0 && _c.height <= 0) _c.height = _s.height;
        if (_c.width <= 0 && _c.sample_rate <= 0 && _c.framerate.num <= 0 && _c.has_b_frames == 0) return;
        (_par.Width, _par.Height, _par.SampleRate, _par.FrameRate, _par.VideoDelay, _par.PixelFormat) = (_c.width, _c.height, _c.sample_rate, _c.framerate, _c.has_b_frames, (PixelFormat)_c.pix_fmt);
        if (_c.codec_id is (int)CodecId.Jpegxl or (int)CodecId.Jpegxl_anim)
        {
            _par.CodecId = (CodecId)_c.codec_id;
            (_par.ColorSpace, _par.ColorPrimaries, _par.ColorTransfer, _par.PixelFormat) = (_c.colorspace, _c.color_primaries, _c.color_trc, (PixelFormat)_s.format);
        }
        Par = _par;
    }
}
