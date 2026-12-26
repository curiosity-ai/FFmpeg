// Port of libavcodec/{assenc,srtenc,webvttenc,ttmlenc}.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

internal sealed class AssEncoder : SubtitleEncoder
{
    public AssEncoder(CodecParameters par, byte[] header) : base(par) => par.ExtraData = header;

    public override ReadOnlySpan<byte> Encode(Subtitle sub)
    {
        if (sub.Rects.Count != 1) throw SharpFFException.InvalidData("Only one rect per AVSubtitle is supported in ASS.");
        var r = sub.Rects[0];
        if (r.Type != SubtitleType.Ass) throw SharpFFException.InvalidArgument("Only SUBTITLE_ASS type supported.");
        return r.Ass.Length < MaxSize ? r.Ass : throw TooSmall;
    }
}

/// <summary>Base of the encoders that translate ASS events.</summary>
internal abstract class FromAssEncoder : SubtitleEncoder
{
    protected readonly AssHeader Ass;
    protected readonly Writer Out;

    /// <summary>Collects the output and keeps the stack of open tags.</summary>
    internal abstract class Writer : AssCallbacks
    {
        private readonly byte[] _stack = new byte[64];
        private int _depth;
        public readonly ByteBuilder Buf = new() { MaxLength = MaxSize - 1 };

        public override void Text(ReadOnlySpan<byte> text) => Buf.Append(text);
        public override void NewLine() => Buf.Append((byte)'\n');
        /// <summary>Called before the text of each event with its style.</summary>
        public virtual void Begin(ReadOnlySpan<byte> style) { }

        protected void Push(byte tag)
        {
            if (_depth < _stack.Length) _stack[_depth++] = tag;
            else Log.Error("tag stack overflow");
        }

        /// <summary>Closes all tags down to the innermost one of this kind; 0 closes everything.</summary>
        protected void Pop(byte tag)
        {
            int i = tag == 0 ? 0 : _stack.AsSpan(0, _depth).LastIndexOf(tag);
            if (i < 0) return;
            while (_depth > i) Buf.Append(_stack[--_depth] is var t && t == 'f' ? "</font>"u8 : t == 'b' ? "</b>"u8 : t == 'i' ? "</i>"u8 : t == 's' ? "</s>"u8 : "</u>"u8);
        }

        protected void Open(byte tag)
        {
            Buf.Append($"<{(char)tag}>");
            Push(tag);
        }
    }

    protected FromAssEncoder(CodecParameters par, byte[] header, Func<AssHeader, Writer> writer) : base(par) => Out = writer(Ass = new AssHeader(header));

    protected virtual void Begin(Subtitle sub) { }

    public override ReadOnlySpan<byte> Encode(Subtitle sub)
    {
        Out.Buf.Clear();
        Begin(sub);
        foreach (var r in sub.Rects)
        {
            if (r.Type != SubtitleType.Ass) throw SharpFFException.InvalidArgument("Only SUBTITLE_ASS type supported.");
            AssHeader.SplitDialog(r.Ass, out var style, out var text);
            Out.Begin(style);
            bool ok = AssHeader.SplitOverrides(Out, text);
            AfterEvent(ok);
        }
        return Out.Buf.IsComplete ? Out.Buf.Span : throw TooSmall;
    }

    protected virtual void AfterEvent(bool ok) { }
}

/// <summary>Raw text: no markup.</summary>
internal sealed class TextEncoder(CodecParameters par, byte[] header) : FromAssEncoder(par, header, static _ => new Plain())
{
    private sealed class Plain : Writer;
}

internal sealed class SrtEncoder(CodecParameters par, byte[] header) : FromAssEncoder(par, header, static h => new Srt(h))
{
    protected override void Begin(Subtitle sub) => ((Srt)Out).AlignmentDone = false;

    private sealed class Srt(AssHeader ass) : Writer
    {
        public bool AlignmentDone;
        private static uint Swap(uint c) => (c & 0xFF0000) >> 16 | c & 0xFF00 | (c & 0xFF) << 16;

        public override void Begin(ReadOnlySpan<byte> style)
        {
            if (ass.Style(style) is not { } st) return;
            int c = st.PrimaryColor & 0xffffff;
            bool face = st.FontName is not null && !st.FontName.AsSpan().SequenceEqual(AssDefaults.Font);
            if (face || st.FontSize != AssDefaults.FontSize || c != AssDefaults.Color)
            {
                Buf.Append("<font"u8);
                if (face) Buf.Append($" face=\"{st.FontName!}\"");
                if (st.FontSize != AssDefaults.FontSize) Buf.Append($" size=\"{st.FontSize}\"");
                if (c != AssDefaults.Color) Buf.Append($" color=\"#{Swap((uint)c):x6}\"");
                Buf.Append((byte)'>');
                Push((byte)'f');
            }
            if (st.Bold != 0) Open((byte)'b');
            if (st.Italic != 0) Open((byte)'i');
            if (st.Underline != 0) Open((byte)'u');
            if (st.Alignment == AssDefaults.Alignment) return;
            Buf.Append($"{{\\an{st.Alignment}}}");
            AlignmentDone = true;
        }

        public override void Style(byte style, int close)
        {
            if (close != 0) Pop(style);
            else Open(style);
        }

        public override void Color(uint color, int id)
        {
            if (id > 1) return;
            if (color == uint.MaxValue) Pop((byte)'f');
            else Font($"<font color=\"#{Swap(color):x6}\">");
        }

        private void Font(System.Runtime.CompilerServices.DefaultInterpolatedStringHandler tag)
        {
            Push((byte)'f');
            Buf.Append(tag.ToStringAndClear());
        }

        public override void FontName(ReadOnlySpan<byte> name)
        {
            if (name.IsEmpty) { Pop((byte)'f'); return; }
            Push((byte)'f');
            Buf.Append($"<font face=\"{name}\">");
        }

        public override void FontSize(int size)
        {
            if (size < 0) Pop((byte)'f');
            else Font($"<font size=\"{size}\">");
        }

        public override void Alignment(int alignment)
        {
            if (AlignmentDone || alignment < 0) return;
            Buf.Append($"{{\\an{alignment}}}");
            AlignmentDone = true;
        }

        public override void CancelOverrides(ReadOnlySpan<byte> style)
        {
            Pop(0);
            Begin(style);
        }

        public override void End() => Pop(0);
    }
}

internal sealed class WebVttEncoder(CodecParameters par, byte[] header) : FromAssEncoder(par, header, static h => new Vtt(h))
{
    protected override void Begin(Subtitle sub)
    {
        var w = (Vtt)Out;
        (w.Start, w.EndTime) = (0, 0);
        if (sub.Pts != FFConst.NoPts && sub.Rects.Count == 1)
        {
            w.Start = MathUtil.RescaleQ(sub.Pts, new(1, FFConst.TimeBase), new(1, 1000));
            w.EndTime = w.Start + sub.EndDisplayTime;
        }
        (w.Current, w.Last, w.Pending) = (w.Start, -1, 0);
    }

    private sealed class Vtt(AssHeader ass) : Writer
    {
        /// <summary>In ms: the cue, the current karaoke position, the last time that was written, and the length of the syllable that is open.</summary>
        public long Start, EndTime, Current, Last, Pending;

        public override void Begin(ReadOnlySpan<byte> style)
        {
            if (ass.Style(style) is not { } st) return;
            if (st.Bold != 0) Open((byte)'b');
            if (st.Italic != 0) Open((byte)'i');
            if (st.Underline != 0) Open((byte)'u');
        }

        public override void Style(byte style, int close)
        {
            if (style == 's') return; // no strike-through in WebVTT
            if (close != 0) Pop(style);
            else Open(style);
        }

        public override void CancelOverrides(ReadOnlySpan<byte> style)
        {
            Pop(0);
            Begin(style);
        }

        private void FlushKaraoke()
        {
            if (Pending <= 0) return;
            long next = Current <= long.MaxValue - Pending ? Current + Pending : long.MaxValue;
            if (next > Start && next < EndTime && next > Last)
            {
                long s = next / 1000, m = s / 60, h = m / 60;
                Buf.Append((byte)'<');
                if (h > 0) Buf.Append($"{h:02}:");
                Buf.Append($"{m % 60:02}:{s % 60:02}.{next % 1000:03}>");
                Last = next;
            }
            (Current, Pending) = (next, 0);
        }

        public override void Karaoke(uint duration)
        {
            FlushKaraoke();
            Pending = duration * 10L;
        }

        public override void End()
        {
            FlushKaraoke();
            Pop(0);
        }
    }
}

internal sealed class TtmlEncoder : FromAssEncoder
{
    private sealed class Xml : Writer
    {
        public override void Text(ReadOnlySpan<byte> text) => Buf.AppendXml(text, doubleQuotes: false);
        public override void NewLine() => Buf.Append("<br/>"u8);
        public override void Begin(ReadOnlySpan<byte> style)
        {
            Buf.Append("<span region=\""u8);
            Buf.AppendXml(style, doubleQuotes: true).Append("\">"u8);
        }
    }

    protected override void AfterEvent(bool ok)
    {
        if (!ok) Log.Warn("Splitting received ASS dialog text failed");
        Out.Buf.Append("</span>"u8);
    }

    /// <summary>Extradata: a signature, then two zero terminated strings with the attributes of the tt element and the head element.</summary>
    public TtmlEncoder(CodecParameters par, byte[] header) : base(par, header, static _ => new Xml())
    {
        int w = Ass.PlayResX, h = Ass.PlayResY;
        if (w <= 0 || h <= 0) throw SharpFFException.InvalidData($"Invalid subtitle reference resolution {w}x{h}!");
        var b = new ByteBuilder(1024).Append("lavc-ttmlenc"u8)
            .Append("  xmlns=\"http://www.w3.org/ns/ttml\"\n  xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\"\n"u8)
            .Append("  xmlns:tts=\"http://www.w3.org/ns/ttml#styling\"\n  xmlns:ttp=\"http://www.w3.org/ns/ttml#parameter\"\n"u8)
            // the script resolution as cell resolution, so that font sizes can be given in cells
            .Append($"  ttp:cellResolution=\"{w} {h}\"\n\0  <head>\n    <layout>\n");
        foreach (var s in Ass.Styles) WriteRegion(b, s, w, h);
        par.ExtraData = b.Append("    </layout>\n  </head>\n\0"u8).ToArray();
    }

    private static void WriteRegion(ByteBuilder b, AssStyle s, int w, int h)
    {
        if (s.Name is null) throw SharpFFException.InvalidData("Subtitle style name not set!");
        if (s.FontSize < 0) throw SharpFFException.InvalidData($"Invalid font size for TTML: {s.FontSize}!");
        if (s.MarginL < 0 || s.MarginR < 0 || s.MarginV < 0) throw SharpFFException.InvalidData("One or more negative margin values in subtitle style");
        if (s.Alignment is < 1 or > 9) throw SharpFFException.InvalidData($"Failed to convert ASS style alignment {s.Alignment} to TTML display and text alignment!");
        b.Append("      <region xml:id=\""u8).AppendXml(s.Name, doubleQuotes: true).Append("\"\n"u8);
        b.Append($"        tts:origin=\"{(int)MathUtil.Rescale(s.MarginL, 100, w)}% {(int)MathUtil.Rescale(s.Alignment >= 7 ? s.MarginV : 0, 100, h)}%\"\n");
        b.Append($"        tts:extent=\"{(int)MathUtil.Rescale(w - s.MarginR, 100, w)}% {(int)MathUtil.Rescale(s.Alignment <= 3 ? h - s.MarginV : h, 100, h)}%\"\n");
        b.Append($"        tts:displayAlign=\"{(s.Alignment <= 3 ? "after" : s.Alignment <= 6 ? "center" : "before")}\"\n");
        b.Append($"        tts:textAlign=\"{(s.Alignment % 3) switch { 1 => "left", 2 => "center", _ => "right" }}\"\n        tts:fontSize=\"{s.FontSize}c\"\n");
        if (s.FontName is not null) b.Append("        tts:fontFamily=\""u8).AppendXml(s.FontName, doubleQuotes: true).Append("\"\n"u8);
        b.Append("        tts:overflow=\"visible\" />\n"u8);
    }
}
