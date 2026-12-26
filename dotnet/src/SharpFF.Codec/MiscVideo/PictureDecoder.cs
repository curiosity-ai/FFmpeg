// Port of what decode_simple_internal (libavcodec/decode.c) does for video decoders (LGPL-2.1-or-later).
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Base of video decoders that make at most one new picture of each packet and output it at once.</summary>
internal abstract class PictureDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    private PtsCorrection _timestamps = new();

    /// <summary>
    /// Allocates and fills the frame. Damaged data may end it with an exception of an index or argument, which means invalid data.
    /// </summary>
    /// <returns>False if the packet has no picture.</returns>
    protected abstract bool DecodePicture(Packet packet, Frame frame);

    protected virtual void SetPictureTiming(Frame frame, Packet packet) => SetTiming(frame, packet);

    protected override void ResetState() => _timestamps = new();

    protected sealed override void Decode(Packet packet)
    {
        if (packet.Size == 0) return;
        var frame = NewFrame();
        bool ok = false;
        try
        {
            ok = DecodePicture(packet, frame);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException)
        {
            throw SharpFFException.InvalidData($"{Par.CodecId}: damaged picture");
        }
        finally
        {
            if (!ok) Recycle(frame);
        }
        if (!ok) return;
        if (AllKeyFrames) ImageUtil.SetIntra(frame);
        SetPictureTiming(frame, packet);
        if ((frame.Flags & FrameFlags.Discard) == 0) frame.BestEffortTimestamp = _timestamps.Guess(frame.Pts, packet.Dts);
        Output(frame);
    }
}
