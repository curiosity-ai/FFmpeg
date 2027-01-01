// The subtitle part of libavcodec/avcodec.h, decode.c and encode.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec;

public enum SubtitleType { None, Bitmap, Text, Ass }

/// <summary>AVSubtitleRect: a PAL8 picture or an ASS event.</summary>
public sealed class SubtitleRect
{
    public SubtitleType Type;
    public int X, Y, W, H, NbColors;
    /// <summary>W * H colour indices without padding.</summary>
    public byte[] Data = [];
    /// <summary>256 ARGB entries.</summary>
    public uint[] Palette = [];
    /// <summary>"readorder,layer,style,name,marginl,marginr,marginv,effect,text" without a terminator.</summary>
    public byte[] Ass = [];
    /// <summary>AV_SUBTITLE_FLAG_FORCED.</summary>
    public bool Forced;
}

/// <summary>AVSubtitle. Reused from call to call by its owner.</summary>
public sealed class Subtitle
{
    /// <summary>False for bitmaps.</summary>
    public bool IsText;
    /// <summary>In ms, relative to Pts. An EndDisplayTime of uint.MaxValue is unknown (until the next subtitle).</summary>
    public uint StartDisplayTime, EndDisplayTime;
    public List<SubtitleRect> Rects { get; } = [];
    /// <summary>In AV_TIME_BASE units.</summary>
    public long Pts = FFConst.NoPts;

    public void Clear()
    {
        (IsText, StartDisplayTime, EndDisplayTime, Pts) = (false, 0, 0, FFConst.NoPts);
        Rects.Clear();
    }
}

/// <summary>Subtitle decoders turn one packet into at most one subtitle.</summary>
public abstract class SubtitleDecoder : IDisposable
{
    private readonly Encoding? _charset;
    private readonly bool _checkUtf8 = true;
    private Packet? _recoded;

    public CodecParameters Par { get; }
    protected CodecOptions Options { get; }
    public Rational PacketTimeBase { get; set; } = new(0, 1);
    /// <summary>-err_detect explode.</summary>
    protected bool Explode { get; }
    /// <summary>subtitle_header: the ASS script header of text decoders, for the encoder.</summary>
    public byte[] Header { get; protected set; } = [];
    /// <summary>AV_CODEC_CAP_DELAY: wants an empty packet at the end.</summary>
    public virtual bool HasDelay => false;

    protected SubtitleDecoder(CodecParameters par, CodecOptions options)
    {
        (Par, Options) = (par.Clone(), options);
        Explode = (ErrorDetectionOption.Get(options, ErrorDetection.None) & ErrorDetection.Explode) != 0;
        int mode = options.GetFlags("sub_charenc_mode", 0, ("do_nothing", -1), ("auto", 0), ("pre_decoder", 1), ("ignore", 2));
        _checkUtf8 = mode != 2;
        if (!options.TryGetValue("sub_charenc", out var name)) return;
        if ((CodecDescriptors.TryGet(par.CodecId)?.Props & CodecProps.TextSub) is null or 0) Log.Warn("Character encoding is only supported with text subtitles");
        else if (mode is 0 or 1) _charset = FindCharset(name);
    }

    private static Encoding FindCharset(string name)
    {
        var strict = DecoderFallback.ExceptionFallback;
        try
        {
            var provider = CodePagesEncodingProvider.Instance;
            string number = name.StartsWith("cp", StringComparison.OrdinalIgnoreCase) ? name[2..] : name;
            if (int.TryParse(number, out int page))
                return provider.GetEncoding(page, EncoderFallback.ExceptionFallback, strict) ?? Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, strict);
            return provider.GetEncoding(name, EncoderFallback.ExceptionFallback, strict) ?? Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, strict);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            throw SharpFFException.InvalidArgument($"Unable to use the input character encoding \"{name}\"");
        }
    }

    /// <summary>Decodes into the cleared sub; false when the packet gives no subtitle.</summary>
    protected abstract bool Decode(Packet packet, Subtitle sub);

    /// <summary>avcodec_decode_subtitle2. False when there is no output; throws on damaged packets, after which decoding can go on.</summary>
    public bool TryDecode(Packet packet, Subtitle sub)
    {
        sub.Clear();
        if (!HasDelay && packet.Size == 0) return false;
        var pkt = packet;
        if (_charset is not null && packet.Size > 0)
        {
            pkt = _recoded ??= new Packet();
            byte[] text;
            try { text = Encoding.UTF8.GetBytes(_charset.GetString(packet.Data)); }
            catch (DecoderFallbackException) { throw SharpFFException.InvalidData($"Unable to recode subtitle event from {_charset.WebName} to UTF-8"); }
            pkt.CopyFrom(text);
            (pkt.Pts, pkt.Dts, pkt.Duration, pkt.SideData) = (packet.Pts, packet.Dts, packet.Duration, packet.SideData);
        }
        bool timed = PacketTimeBase.Num != 0;
        if (timed && packet.Pts != FFConst.NoPts) sub.Pts = MathUtil.RescaleQ(packet.Pts, PacketTimeBase, new(1, FFConst.TimeBase));
        bool got;
        try { got = Decode(pkt, sub); }
        catch
        {
            sub.Clear();
            throw;
        }
        if (sub.Rects.Count > 0 && sub.EndDisplayTime == 0 && packet.Duration != 0 && timed)
            sub.EndDisplayTime = (uint)MathUtil.RescaleQ(packet.Duration, PacketTimeBase, new(1, 1000));
        sub.IsText = (CodecDescriptors.TryGet(Par.CodecId)?.Props & CodecProps.TextSub) is not (null or 0);
        if (_checkUtf8)
            foreach (var r in sub.Rects)
                if (!Utf8.IsValid(r.Ass))
                {
                    sub.Clear();
                    throw SharpFFException.InvalidData("Invalid UTF-8 in decoded subtitles text; maybe missing -sub_charenc option");
                }
        return got;
    }

    public virtual void Flush() { }
    public virtual void Dispose() => _recoded?.Dispose();
}

/// <summary>Subtitle encoders turn one subtitle into one packet payload. ExtraData of Par is valid after construction.</summary>
public abstract class SubtitleEncoder(CodecParameters par) : IDisposable
{
    /// <summary>The buffer size of fftools; larger events are refused.</summary>
    protected const int MaxSize = 1024 * 1024;
    protected static SharpFFException TooSmall => SharpFFException.InvalidData("Buffer too small for subtitle event");
    /// <summary>Codec id and dimensions on input; the encoder adds ExtraData.</summary>
    public CodecParameters Par { get; } = par;
    /// <summary>avcodec_encode_subtitle. The result is valid until the next call; it may be empty.</summary>
    public abstract ReadOnlySpan<byte> Encode(Subtitle sub);
    public virtual void Dispose() { }
}

public sealed record SubtitleDecoderInfo(string Name, CodecId Id, Func<CodecParameters, CodecOptions, SubtitleDecoder> Create);
/// <param name="Create">Receives the header of the decoder.</param>
public sealed record SubtitleEncoderInfo(string Name, CodecId Id, Func<CodecParameters, byte[], CodecOptions, SubtitleEncoder> Create);

/// <summary>The subtitle codecs; the counterpart of <see cref="CodecRegistry"/>.</summary>
public static class SubtitleRegistry
{
    private static readonly List<SubtitleDecoderInfo> s_decoders = [];
    private static readonly List<SubtitleEncoderInfo> s_encoders = [];
    static SubtitleRegistry() => Registration.RegisterSubtitleCodecs();

    internal static void Add(string name, CodecId id, Func<CodecParameters, CodecOptions, SubtitleDecoder> create) => s_decoders.Add(new(name, id, create));
    internal static void Add(string name, CodecId id, Func<CodecParameters, byte[], CodecOptions, SubtitleEncoder> create) => s_encoders.Add(new(name, id, create));

    public static IReadOnlyList<SubtitleDecoderInfo> Decoders => s_decoders;
    public static IReadOnlyList<SubtitleEncoderInfo> Encoders => s_encoders;
    public static SubtitleDecoderInfo? FindDecoder(CodecId id) => s_decoders.Find(d => d.Id == id);
    public static SubtitleDecoderInfo? FindDecoder(string name) => s_decoders.Find(d => d.Name == name);
    public static SubtitleEncoderInfo? FindEncoder(CodecId id) => s_encoders.Find(e => e.Id == id);
    /// <summary>find_codec: by encoder name, then by codec name.</summary>
    public static SubtitleEncoderInfo? FindEncoder(string name) =>
        s_encoders.Find(e => e.Name == name) ?? (Enum.TryParse<CodecId>(name, true, out var id) ? FindEncoder(id) : null);
}
