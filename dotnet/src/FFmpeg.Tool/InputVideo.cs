using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>What fftools does to decoded video before the filter graph: container aspect ratio and cropping (FrameCropping side data).</summary>
internal sealed class InputVideo
{
    private readonly Rational _sar;
    private readonly int _top, _bottom, _left, _right;

    public InputVideo(MediaStream st)
    {
        _sar = st.Par.SampleAspectRatio = st.SampleAspectRatio.Num != 0 ? st.SampleAspectRatio : st.Par.SampleAspectRatio;
        if (st.Par.SideData.Find(static s => s.Type == PacketSideDataType.FrameCropping) is not { Data: { Length: >= 16 } d }) return;
        int Get(int i) => (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(i * 4)), int.MaxValue / 4);
        (_top, _bottom, _left, _right) = (Get(0), Get(1), Get(2), Get(3));
    }

    public void Process(Frame f)
    {
        if (_sar.Num != 0) f.SampleAspectRatio = ValidSar(f.Width, f.Height, _sar) ? _sar : new(0, 1);
        if ((_top | _bottom | _left | _right) == 0) return;
        var desc = PixelFormats.Get(f.PixelFormat);
        int maskX = -1 << desc.Log2ChromaW, maskY = -1 << desc.Log2ChromaH; // the crop filter keeps chroma aligned
        int w = f.Width - _left - _right & maskX, h = f.Height - _top - _bottom & maskY, x = _left & maskX, y = _top & maskY;
        if (w <= 0 || h <= 0) throw FFmpegException.InvalidArgument("invalid cropping");
        var planes = f.Planes;
        for (int p = 0; p < planes.Length; p++)
            planes[p].Offset += desc.LineSize(p, x) + planes[p].Stride * desc.PlaneHeight(p, y);
        (f.Width, f.Height) = (w, h);
    }

    /// <summary>av_image_check_sar, which avcodec_open2 applies to the ratio given to the encoder.</summary>
    private static bool ValidSar(int w, int h, Rational sar) => sar is { Den: > 0, Num: >= 0 } &&
        (sar.Num == 0 || sar.Num == sar.Den || (sar.Num < sar.Den ? (long)w * sar.Num / sar.Den : (long)h * sar.Den / sar.Num) > 0);
}
