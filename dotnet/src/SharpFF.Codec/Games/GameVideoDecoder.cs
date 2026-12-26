using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Base of decoders that make a new picture from every packet, if need be with the help of the last one (<see cref="KeptFrameDecoder.Kept"/>).</summary>
internal abstract class GameVideoDecoder(CodecParameters par, CodecOptions o) : KeptFrameDecoder(par, o)
{
    /// <summary>Decodes to <paramref name="f"/>, which has to be allocated first. False: the packet has no picture to show.</summary>
    protected abstract bool DecodePicture(Packet pkt, Frame f);

    protected sealed override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        var f = NewFrame();
        bool shown = false;
        try { shown = DecodePicture(pkt, f); }
        finally { if (!shown) Recycle(f); }
        if (!shown) return;
        SetTiming(f, pkt);
        Show(f, pkt);
    }

    /// <summary>C does not drop its pictures either.</summary>
    protected override void ResetState() => ResetTimestamps();

    /// <summary>ff_get_buffer.</summary>
    protected void Allocate(Frame f)
    {
        ImageUtil.GetBuffer(f, Par, Pictures);
        if (AllKeyFrames) f.PictureType = PictureType.I;
    }

    /// <summary>av_frame_replace: the following pictures refer to this one.</summary>
    protected void Keep(Frame f)
    {
        Kept.Unref();
        Kept.Ref(f);
    }

    /// <summary>The size of the packet; another one than before drops the last picture.</summary>
    protected void ChangeSize(int width, int height)
    {
        if (Par.Width == width && Par.Height == height) return;
        Kept.Unref();
        ImageUtil.SetDimensions(Par, width, height);
    }
}
