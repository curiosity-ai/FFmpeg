// Common base of the filters that draw audio (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>A filter that makes one picture of every <see cref="BlockSize"/> samples.</summary>
public abstract class ScopeFilter : ActivateFilter
{
    protected int Width, Height, BlockSize;
    protected Rational Rate;
    protected Frame? Picture;

    protected ScopeFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Video]);

    protected abstract void Draw(Frame f);

    protected internal override void Init()
    {
        if (Options.Has("size")) (Width, Height) = ParseUtils.VideoSize(Options.Str("size"));
        Rate = ParseUtils.VideoRate(Options.Str("rate"));
    }

    protected void SetFormats(PixelFormat pixel, params ReadOnlySpan<SampleFormat> samples)
    {
        var s = new int[samples.Length];
        for (int i = 0; i < s.Length; i++) s[i] = (int)samples[i];
        In.In.Formats = ValueSet<int>.Of(s);
        Out.Out.Formats = ValueSet<int>.Of((int)pixel);
    }

    protected internal override void ConfigureInput(Link link) => BlockSize = (int)Math.Clamp(MathUtil.Rescale(link.SampleRate, Rate.Den, Rate.Num), 1, int.MaxValue);

    protected internal override void ConfigureOutput(Link link) =>
        (link.Width, link.Height, link.Sar, link.FrameRate, link.TimeBase) = (Width, Height, new(1, 1), Rate, new(Rate.Den, Rate.Num));

    /// <summary>The picture that is kept between calls, ready for changes; it starts out black and transparent.</summary>
    protected Frame Begin(Frame f)
    {
        if (Picture is null)
        {
            Picture = NewVideo(Out);
            Clear(Picture);
        }
        else MakeWritable(Picture);
        SetTime(Picture, f);
        return Picture;
    }

    protected virtual void Clear(Frame f)
    {
        for (int y = 0; y < f.Height; y++) f.Row(0, y, 4 * f.Width).Clear();
    }

    protected void SetTime(Frame o, Frame f) => (o.Pts, o.Duration) = (f.Pts == FFConst.NoPts ? f.Pts : Rescale(f.Pts, In.TimeBase, Out.TimeBase), 1);

    protected override bool Activate()
    {
        if (TakeSamples(0, BlockSize) is { } f)
        {
            Draw(f);
            Graph.Recycle(f);
            return true;
        }
        ForwardStatus();
        return false;
    }

    /// <summary>The conversion of a double to unsigned int as x86-64 code does it.</summary>
    private protected static uint ToUInt(double v) => v < 9.2e18 ? (uint)(long)v : 0;

    private protected static void Fill(Span<byte> d, uint color)
    {
        for (; d.Length >= 4; d = d[4..]) BinaryPrimitives.WriteUInt32LittleEndian(d, color);
    }

    /// <summary>Text in the 8x8 font; each pixel of 4 bytes is inverted, or set to a color.</summary>
    private protected static void Text(Frame f, int x, int y, string s, bool vertical = false, uint? color = null)
    {
        var d = f.Data(0);
        int stride = f.Stride(0);
        for (int i = 0; i < s.Length; i++)
        {
            if (vertical && y + i * 10 + 8 > f.Height) return;
            for (int cy = 0; cy < 8; cy++)
            {
                int bits = VgaFont.Cga[(s[i] & 255) * 8 + cy];
                for (int cx = 0; cx < 8; cx++)
                {
                    if ((bits & 0x80 >> cx) == 0) continue;
                    int at = vertical ? (y + i * 10 + cx) * stride + (x + 7 - cy) * 4 : (y + cy) * stride + (x + i * 8 + cx) * 4;
                    if (at < 0 || at + 4 > d.Length) continue;
                    var p = d.Slice(at, 4);
                    BinaryPrimitives.WriteUInt32LittleEndian(p, color ?? ~BinaryPrimitives.ReadUInt32LittleEndian(p));
                }
            }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (Picture is not null) Graph.Recycle(Picture);
        Picture = null;
    }
}
