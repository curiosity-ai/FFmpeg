// Port of libavcodec/error_resilience.c for H.264 (LGPL-2.1-or-later).
namespace FFmpeg.Codec.H264;

internal sealed class H264ErrorResilience(H264Decoder h)
{
    public const int VpStart = 1, AcError = 2, DcError = 4, MvError = 8, MbError = AcError | DcError | MvError, MbEnd = 16 | 32 | 64;
    private readonly H264Decoder _h = h;

    public void Alloc() { }
    public void FrameStart() { }
    public void FrameEnd(H264Picture last) => _ = _h;
    public void CheckSliceStart(H264Slice sl) { }
    public void AddSlice(int startX, int startY, int endX, int endY, int status) { }
}
