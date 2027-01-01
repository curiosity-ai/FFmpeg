// Port of libavcodec/movtextdec.c and movtextenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>3GPP Timed Text (tx3g).</summary>
internal sealed class MovTextDecoder : TextToAssDecoder
{
    private struct Style
    {
        public int Start, End, FontId, Bold, Italic, Underline, FontSize, Color, Alpha;

        public static Style Parse(ReadOnlySpan<byte> p) => new()
        {
            FontId = BinaryPrimitives.ReadUInt16BigEndian(p), Bold = p[2] & 1, Italic = p[2] >> 1 & 1, Underline = p[2] >> 2 & 1,
            FontSize = p[3], Color = p[4] | p[5] << 8 | p[6] << 16, Alpha = p[7],
        };

        public readonly bool LooksLike(in Style o) => Bold == o.Bold && Italic == o.Italic && Underline == o.Underline && Color == o.Color &&
            Alpha == o.Alpha && FontSize == o.FontSize && FontId == o.FontId;
    }

    private const int StylBox = 1, HlitBox = 2, HclrBox = 4, TwrpBox = 8;
    private readonly List<(int Id, byte[] Name)> _fonts = [];
    private readonly List<Style> _styles = [];
    private readonly byte[] _highlight = new byte[4];
    private Style _default;
    private int _boxes, _hlitStart, _hlitEnd, _wrap;

    public MovTextDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        ReadOnlySpan<byte> x = par.ExtraData;
        if (x.Length < 40) return;
        int h = (sbyte)x[4], v = (sbyte)x[5], alignment = 0;
        if (h is >= -1 and <= 1 && v is >= -1 and <= 1) alignment = v switch { 0 => 7, 1 => 4, _ => 1 } + (h == -1 ? 2 : h);
        int back = x[6] | x[7] << 8 | x[8] << 16, backAlpha = x[9];
        _default = Style.Parse(x[22..]);
        ReadOnlySpan<byte> font = AssDefaults.Font;
        int n = BinaryPrimitives.ReadUInt16BigEndian(x[38..]), remaining = x.Length - 40 - 3 * n;
        if (remaining < 0) return;
        x = x[40..];
        for (; n > 0; n--)
        {
            int id = BinaryPrimitives.ReadUInt16BigEndian(x), len = x[2];
            if ((remaining -= len) < 0)
            {
                _fonts.Clear();
                return;
            }
            _fonts.Add((id, x.Slice(3, len).CString().ToArray()));
            x = x[(3 + len)..];
        }
        if (_fonts.FindLast(f => f.Id == _default.FontId).Name is { } name) font = name;
        int w = o.GetInt("width", 0, 0, int.MaxValue), height = o.GetInt("height", 0, 0, int.MaxValue);
        if (w == 0 || height == 0) (w, height) = (AssDefaults.PlayResX, AssDefaults.PlayResY);
        Header = AssDefaults.Header(o, w, height, font, _default.FontSize, (255 - _default.Alpha) << 24 | _default.Color, (255 - backAlpha) << 24 | back,
            _default.Bold != 0, _default.Italic != 0, _default.Underline != 0, alignment);
    }

    private void DecodeStyles(ReadOnlySpan<byte> p)
    {
        int n = BinaryPrimitives.ReadUInt16BigEndian(p);
        if (2 + n * 12 > p.Length) return;
        _styles.Clear();
        _boxes |= StylBox;
        p = p[2..];
        for (; n > 0; n--, p = p[12..])
        {
            int start = BinaryPrimitives.ReadUInt16BigEndian(p), end = BinaryPrimitives.ReadUInt16BigEndian(p[2..]);
            if (end < start || _styles.Count > 0 && start < _styles[^1].End)
            {
                _styles.Clear();
                return;
            }
            var st = Style.Parse(p[4..]);
            (st.Start, st.End) = (start, end);
            if (start == end || st.LooksLike(_default)) continue;
            if (_styles.Count > 0 && _styles[^1] is var last && start == last.End && st.LooksLike(last))
            {
                last.End = end;
                _styles[^1] = last;
            }
            else _styles.Add(st);
        }
    }

    private void DecodeBoxes(ReadOnlySpan<byte> p)
    {
        while (p.Length >= 8)
        {
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(p);
            var type = p.Slice(4, 4);
            p = p[8..];
            uint header = 8;
            if (size == 1)
            {
                if (p.Length < 8) break;
                size = BinaryPrimitives.ReadUInt64BigEndian(p);
                p = p[8..];
                header = 16;
            }
            if (size < header) throw SharpFFException.InvalidData("tsmb_size invalid");
            size -= header;
            if ((ulong)p.Length < size) break;
            var box = p[..(int)size];
            p = p[(int)size..];
            if (type.SequenceEqual("styl"u8) && size >= 2) DecodeStyles(box);
            else if (type.SequenceEqual("hlit"u8) && size >= 4)
            {
                _boxes |= HlitBox;
                (_hlitStart, _hlitEnd) = (BinaryPrimitives.ReadUInt16BigEndian(box), BinaryPrimitives.ReadUInt16BigEndian(box[2..]));
            }
            else if (type.SequenceEqual("hclr"u8) && size >= 4)
            {
                _boxes |= HclrBox;
                box[..4].CopyTo(_highlight);
            }
            else if (type.SequenceEqual("twrp"u8) && size >= 1)
            {
                _boxes |= TwrpBox;
                _wrap = box[0];
            }
        }
    }

    protected override bool Decode(Packet pkt, Subtitle sub)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (d.Length < 2) throw SharpFFException.InvalidData("mov_text: packet too small");
        int len = BinaryPrimitives.ReadUInt16BigEndian(d);
        if (d.Length == 2) return len == 0 ? false : throw SharpFFException.InvalidData("mov_text: text missing");
        _boxes = 0;
        _styles.Clear();
        Buf.Clear();
        var text = d.Slice(2, Math.Min(len, d.Length - 2));
        DecodeBoxes(d[(2 + text.Length)..]);
        WriteText(text);
        return AddEvent(sub, Buf.Span.CString());
    }

    protected override bool Convert(ReadOnlySpan<byte> s, Packet pkt) => throw new System.Diagnostics.UnreachableException();

    private void WriteText(ReadOnlySpan<byte> s)
    {
        int entry = 0, color = _default.Color;
        bool styles = (_boxes & StylBox) != 0, highlight = (_boxes & HlitBox) != 0;
        if (!s.IsEmpty && (_boxes & TwrpBox) != 0) Buf.Append(_wrap == 1 ? "{\\q1}"u8 : "{\\q2}"u8);
        for (int pos = 0; !s.IsEmpty; pos++)
        {
            if (styles && entry < _styles.Count)
            {
                if (pos == _styles[entry].End)
                {
                    Buf.Append("{\\r}"u8);
                    color = _default.Color;
                    entry++;
                }
                if (entry < _styles.Count && pos == _styles[entry].Start) OpenStyle(_styles[entry], ref color);
            }
            if (highlight) Highlight(pos, color);
            int n = Utf8.Length(s, out _);
            if (n == 0)
            {
                Log.Error("invalid UTF-8 byte in subtitle");
                n = 1;
            }
            if (s[0] == '\n') Buf.Append("\\N"u8);
            else if (s[0] != '\r') Buf.Append(s[..n]);
            s = s[n..];
        }
    }

    private void OpenStyle(in Style st, ref int color)
    {
        if (st.Bold != _default.Bold) Buf.Append($"{{\\b{st.Bold}}}");
        if (st.Italic != _default.Italic) Buf.Append($"{{\\i{st.Italic}}}");
        if (st.Underline != _default.Underline) Buf.Append($"{{\\u{st.Underline}}}");
        if (st.FontSize != _default.FontSize) Buf.Append($"{{\\fs{st.FontSize}}}");
        if (st.FontId != _default.FontId) foreach (var (id, name) in _fonts) if (id == st.FontId) Buf.Append($"{{\\fn{name}}}");
        if (st.Color != _default.Color)
        {
            color = st.Color;
            Buf.Append($"{{\\1c&H{color:X}&}}");
        }
        if (st.Alpha != _default.Alpha) Buf.Append($"{{\\1a&H{255 - st.Alpha:X2}&}}");
    }

    private void Highlight(int pos, int color)
    {
        bool custom = (_boxes & HclrBox) != 0;
        if (pos == _hlitStart)
        {
            if (custom) Buf.Append($"{{\\2c&H{_highlight[2]:x2}{_highlight[1]:x2}{_highlight[0]:x2}&}}");
            else Buf.Append("{\\1c&H000000&}{\\2c&HFFFFFF&}"u8);
        }
        if (pos == _hlitEnd) Buf.Append(custom ? $"{{\\2c&H{_default.Color:X}&}}" : $"{{\\1c&H{color:X}&}}{{\\2c&H{_default.Color:X}&}}");
    }
}

internal sealed class MovTextEncoder : FromAssEncoder
{
    private struct StyleBox
    {
        public int Start, End, FontId;
        public byte Flags, FontSize;
        public uint Color;
    }

    /// <summary>The sample description in Par.ExtraData is built from the ASS header.</summary>
    public MovTextEncoder(CodecParameters par, byte[] header, CodecOptions o) : base(par, header, static h => new Tx3g(h))
    {
        var w = (Tx3g)Out;
        if (o.GetInt("height", 0, 0, int.MaxValue) is > 0 and var height && Ass.PlayResY != 0) w.Scale = (double)height / Ass.PlayResY;
        var style = Ass.Style(default) ?? Ass.Styles.FirstOrDefault();
        var fonts = new List<byte[]>();
        uint back = 0;
        w.Default = new StyleBox { FontId = 1, FontSize = 18, Color = 0xffffffff };
        if (style is not null)
        {
            w.Default.FontSize = (byte)w.ScaleFont(style.FontSize);
            w.Default.Color = Tx3g.Rgba(style.PrimaryColor);
            w.Default.Flags = Tx3g.Flags(style);
            back = Tx3g.Rgba(style.BackColor);
            if (style.FontName is not null) fonts.Add(style.FontName);
            foreach (var s in Ass.Styles)
                if (s.FontName is { } f && !fonts.Exists(x => x.AsSpan().SequenceEqual(f))) fonts.Add(f);
        }
        else fonts.Add("Serif"u8.ToArray());
        w.Fonts = fonts;

        var b = new ByteBuilder().Append([0, 0, 0, 0, 1, 0xFF]); // display flags, justification: center, bottom
        U32(b, back);
        b.Append([0, 0, 0, 0, 0, 0, 0, 0]); // text box
        Style(b, w.Default);
        U32(b, (uint)(10 + fonts.Sum(static f => 3 + f.Length)));
        b.Append("ftab"u8);
        U16(b, fonts.Count);
        for (int i = 0; i < fonts.Count; i++)
        {
            U16(b, i + 1);
            b.Append((byte)fonts[i].Length).Append(fonts[i]);
        }
        par.ExtraData = b.ToArray();
    }

    private static void U16(ByteBuilder b, int v) => BinaryPrimitives.WriteUInt16BigEndian(b.Take(2), (ushort)v);
    private static void U32(ByteBuilder b, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.Take(4), v);

    private static void Style(ByteBuilder b, in StyleBox s)
    {
        U16(b, s.Start);
        U16(b, s.End);
        U16(b, s.FontId);
        b.Append(s.Flags).Append(s.FontSize);
        U32(b, s.Color);
    }

    protected override void Begin(Subtitle sub)
    {
        var w = (Tx3g)Out;
        w.Reset();
        w.Buf.Append("\0\0"u8); // room for the text length
    }

    public override ReadOnlySpan<byte> Encode(Subtitle sub)
    {
        var b = Out.Buf;
        base.Encode(sub);
        int len = b.Length - 2;
        if (len > ushort.MaxValue) throw SharpFFException.InvalidData("mov_text: text too long");
        BinaryPrimitives.WriteUInt16BigEndian(b.Span, (ushort)len);
        ((Tx3g)Out).WriteBoxes(b);
        return b.Length == 2 ? default : b.Length <= MaxSize ? b.Span : throw TooSmall;
    }

    private sealed class Tx3g(AssHeader ass) : Writer
    {
        private const int StylBox = 1, HlitBox = 2, HclrBox = 4;
        public StyleBox Default;
        public List<byte[]> Fonts = [];
        public double Scale = 1;
        private readonly List<StyleBox> _styles = [];
        private StyleBox _cur;
        private AssStyle? _dialogStyle;
        private int _boxes;
        private uint _highlight;
        private ushort _pos, _hlitStart, _hlitEnd;

        private static uint Rgb(uint bgr) => (bgr & 0xff) << 16 | bgr & 0xff00 | bgr >> 16 & 0xff;
        public static uint Rgba(int c) => Rgb((uint)c & 0xffffff) << 8 | 255 - ((uint)c >> 24);
        public static byte Flags(AssStyle s) => (byte)((s.Bold != 0 ? 1 : 0) | (s.Italic != 0 ? 2 : 0) | (s.Underline != 0 ? 4 : 0));
        public int ScaleFont(int size) => (int)(size * Scale + 0.5);

        public void Reset() => (_pos, _boxes) = (0, 0);

        public void WriteBoxes(ByteBuilder b)
        {
            if ((_boxes & StylBox) != 0 && _styles.Count > 0)
            {
                U32(b, (uint)(_styles.Count * 12 + 10));
                b.Append("styl"u8);
                U16(b, _styles.Count);
                foreach (var s in _styles) MovTextEncoder.Style(b, s);
            }
            _styles.Clear();
            _cur = Default;
            if ((_boxes & HlitBox) != 0)
            {
                U32(b, 12);
                b.Append("hlit"u8);
                U16(b, _hlitStart);
                U16(b, _hlitEnd);
            }
            if ((_boxes & HclrBox) != 0)
            {
                U32(b, 12);
                b.Append("hclr"u8);
                U32(b, _highlight);
            }
        }

        /// <summary>mov_text_style_start: ends the current style record if it differs from the default.</summary>
        private bool StartStyle()
        {
            if (_cur.Start == _pos) return true; // still at the same position, use the same entry
            if (_cur.Flags != Default.Flags || _cur.Color != Default.Color || _cur.FontId != Default.FontId || _cur.FontSize != Default.FontSize)
            {
                if (_styles.Count + 1 > ushort.MaxValue)
                {
                    _styles.Clear();
                    _cur = Default;
                    Buf.Truncate(2);
                    _boxes &= ~StylBox;
                    return false;
                }
                _cur.End = _pos;
                _styles.Add(_cur);
                _boxes |= StylBox;
            }
            _cur = Default;
            _cur.Start = _pos;
            return true;
        }

        public override void Style(byte style, int close)
        {
            byte flag = style switch { (byte)'b' => 1, (byte)'i' => 2, (byte)'u' => 4, _ => 0 };
            if (((_cur.Flags & flag) != 0 ? 1 : 0) != close || !StartStyle()) return;
            _cur.Flags = (byte)(close == 0 ? _cur.Flags | flag : _cur.Flags & ~flag);
        }

        private void SetColor(uint color)
        {
            if ((_cur.Color & 0xffffff00) != color && StartStyle()) _cur.Color = color & 0xffffff00 | _cur.Color & 0xff;
        }

        private void SetAlpha(byte alpha)
        {
            if ((_cur.Color & 0xff) != alpha && StartStyle()) _cur.Color = _cur.Color & 0xffffff00 | alpha;
        }

        private void SetHighlight(uint value, uint mask)
        {
            if ((_boxes & HclrBox) == 0) _highlight = _cur.Color; // the other part is not set yet: use the primary one
            if ((_boxes & HlitBox) == 0 || _hlitStart == _pos)
            {
                _boxes |= HclrBox | HlitBox;
                _hlitStart = _pos;
                _highlight = _highlight & ~mask | value;
            }
            else _hlitEnd = _pos;
        }

        public override void Color(uint color, int id)
        {
            color = Rgb(color) << 8;
            if (id == 1) SetColor(color);
            else if (id == 2) SetHighlight(color, 0xffffff00);
        }

        public override void Alpha(int alpha, int id)
        {
            alpha = 255 - alpha;
            if (id == 1) SetAlpha((byte)alpha);
            else if (id == 2) SetHighlight((uint)alpha, 0xff);
        }

        public override void FontName(ReadOnlySpan<byte> name)
        {
            int id = 1;
            if (!name.IsEmpty)
                for (int i = 0; i < Fonts.Count; i++)
                    if (name.SequenceEqual(Fonts[i]))
                    {
                        id = i + 1;
                        break;
                    }
            if (_cur.FontId != (ushort)id && StartStyle()) _cur.FontId = (ushort)id;
        }

        public override void FontSize(int size)
        {
            size = ScaleFont(size);
            if (_cur.FontSize != size && StartStyle()) _cur.FontSize = (byte)size;
        }

        public override void End() => StartStyle();

        private void Set(AssStyle? st)
        {
            if (st is null)
            {
                StartStyle();
                return;
            }
            byte flags = Flags(st);
            if ((_cur.Flags & flags) != flags && StartStyle()) _cur.Flags |= flags;
            SetColor(Rgb((uint)st.PrimaryColor & 0xffffff) << 8);
            SetAlpha((byte)(255 - ((uint)st.PrimaryColor >> 24)));
            FontSize(st.FontSize);
            FontName(st.FontName);
        }

        public override void Begin(ReadOnlySpan<byte> style) => Set(_dialogStyle = ass.Style(style));
        public override void CancelOverrides(ReadOnlySpan<byte> style) => Set(style.IsEmpty ? _dialogStyle : ass.Style(style));

        public override void Text(ReadOnlySpan<byte> text)
        {
            Buf.Append(text);
            int i = 0, n = 0;
            for (; i < text.Length; n++)
            {
                byte c = text[i];
                int len = c < 0x80 ? 1 : (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : (c & 0xF8) == 0xF0 ? 4 : 0;
                if (len == 0)
                {   // not UTF-8: count bytes
                    n = text.Length;
                    break;
                }
                i += len;
            }
            _pos += (ushort)n;
        }

        public override void NewLine()
        {
            _pos++;
            Buf.Append((byte)'\n');
        }
    }
}
