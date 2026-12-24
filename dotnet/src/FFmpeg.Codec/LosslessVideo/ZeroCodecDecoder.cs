// Port of libavcodec/zerocodec.c (LGPL-2.1-or-later).
using System.Buffers;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Images;
using FFmpeg.Codec.MpegVideo;
using FFmpeg.Util;

namespace FFmpeg.Codec.LosslessVideo;

/// <summary>ZeroCodec: UYVY pictures from the bottom up, compressed with zlib. Bytes that are 0 stay as they were in the last picture.</summary>
internal sealed class ZeroCodecDecoder : Decoder
{
    private readonly ZLibDecoder _inflate = new();
    private readonly Frame _last = new();
    private PtsCorrection _timestamps = new();
    private byte[] _data = [];

    public ZeroCodecDecoder(CodecParameters par, CodecOptions options) : base(par, options) =>
        (Par.PixelFormat, Par.BitsPerRawSample) = (PixelFormat.Uyvy422, 8);

    protected override void ResetState()
    {
        _timestamps = new();
        _last.Unref();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inflate.Dispose();
        _last.Dispose();
        base.Dispose(disposing);
    }

    protected override void Decode(Packet packet)
    {
        if (packet.Size == 0) return;
        bool key = (packet.Flags & PacketFlags.Key) != 0;
        if (!key && !_last.HasBuffers) throw FFmpegException.InvalidData("Missing reference frame.");
        var frame = NewFrame();
        bool ok = false;
        try
        {
            ImageUtil.GetBuffer(frame, Par, Pictures);
            Inflate(packet.Data);
            Fill(frame, key);
            ok = true;
        }
        finally
        {
            if (!ok) Recycle(frame);
        }
        (frame.IsKey, frame.PictureType) = (key, key ? PictureType.I : PictureType.P);
        _last.Ref(frame);
        SetTiming(frame, packet);
        if ((frame.Flags & FrameFlags.Discard) == 0) frame.BestEffortTimestamp = _timestamps.Guess(frame.Pts, packet.Dts);
        Output(frame);
    }

    /// <summary>C inflates line by line and fails when there is nothing for a line, unless the stream has ended.</summary>
    private void Inflate(ReadOnlySpan<byte> source)
    {
        int line = 2 * Par.Width, size = checked(line * Par.Height), filled = 0;
        if (_data.Length < size) _data = new byte[size];
        _inflate.Reset();
        while (filled < size)
        {
            var status = _inflate.Decompress(source, _data.AsSpan(filled, size - filled), out int used, out int written);
            source = source[used..];
            filled += written;
            if (status == OperationStatus.InvalidData) throw FFmpegException.InvalidData("Inflate failed");
            if (status == OperationStatus.Done) break;
            if ((used | written) != 0) continue;
            if (filled <= size - line) throw FFmpegException.InvalidData("Inflate failed: missing data");
            break;
        }
        _data.AsSpan(filled, size - filled).Clear();
    }

    private void Fill(Frame frame, bool key)
    {
        int line = 2 * Par.Width, height = Par.Height;
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> source = _data.AsSpan((height - 1 - y) * line, line);
            var to = frame.Row(0, y, line);
            if (key) source.CopyTo(to);
            else Merge(source, _last.Row(0, y, line), to);
        }
    }

    private static void Merge(ReadOnlySpan<byte> source, ReadOnlySpan<byte> last, Span<byte> to)
    {
        int i = 0;
        last = last[..source.Length];
        to = to[..source.Length];
        for (; i <= source.Length - 32; i += 32)
        {
            var v = Vector256.Create(source.Slice(i, 32));
            (v | Vector256.Equals(v, Vector256<byte>.Zero) & Vector256.Create(last.Slice(i, 32))).CopyTo(to.Slice(i, 32));
        }
        for (; i < source.Length; i++) to[i] = source[i] != 0 ? source[i] : last[i];
    }
}
