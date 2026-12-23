// Port of libavcodec/error_resilience.c and mpeg_er.c for MPEG-1/2 (LGPL-2.1-or-later).
namespace FFmpeg.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    private readonly bool _concealment;
    private byte[] _mbSkipTable = [];

    private void InitConcealment() => _mbSkipTable = new byte[_mbStride * _mbHeight];
    private void ConcealmentFrameStart() { }
    private void ConcealmentFrameEnd() { }
    private void AddSlice(int startX, int startY, int endX, int endY, bool ok) { }
}
