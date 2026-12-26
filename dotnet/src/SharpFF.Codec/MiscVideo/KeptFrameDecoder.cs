// Port of ff_reget_buffer and ff_copy_palette of libavcodec/decode.c (LGPL-2.1-or-later).
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Base of decoders that change parts of one kept picture per packet.</summary>
public abstract class KeptFrameDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    protected Frame Kept { get; } = new();
    /// <summary>256 entries in memory order of PAL8 (B, G, R, A).</summary>
    protected byte[] Palette { get; } = new byte[1024];
    private PtsCorrection _timestamps = new();
    /// <summary>For the copy of a kept picture that is still in use.</summary>
    private readonly Frame _copy = new();

    /// <summary>ff_reget_buffer: afterwards the kept picture may be written and has its old content.</summary>
    protected void Reget()
    {
        if (Kept.HasBuffers && (Kept.Width != Par.Width || Kept.Height != Par.Height || Kept.PixelFormat != Par.PixelFormat)) Kept.Unref();
        if (!Kept.HasBuffers)
        {
            ImageUtil.GetBuffer(Kept, Par, Pictures);
            return;
        }
        bool writable = true;
        foreach (ref var p in Kept.Planes) writable &= p.Buffer!.IsWritable;
        if (writable) return;
        // Frame.MakeWritable without its garbage
        _copy.AllocVideo(Kept.PixelFormat, Kept.Width, Kept.Height, pool: Pictures);
        Kept.CopyDataTo(_copy);
        _copy.CopyProps(Kept);
        Kept.MoveFrom(_copy);
    }

    /// <summary>ff_copy_palette: takes over the palette of the container; true if there is one.</summary>
    protected bool CopyPalette(Packet pkt)
    {
        if (pkt.GetSideData(PacketSideDataType.Palette) is not { Length: 1024 } s) return false;
        s.CopyTo(Palette, 0);
        return true;
    }

    protected void OutputKept(Packet pkt, bool key = false, PictureType type = PictureType.None)
    {
        var f = NewFrame();
        f.Ref(Kept);
        ImageUtil.SetProps(f, Par);
        f.IsKey = key;
        f.PictureType = type;
        SetTiming(f, pkt);
        Show(f, pkt);
    }

    /// <summary>Output with the timestamp that C guesses. Frames that will be dropped do not count for that.</summary>
    private protected void Show(Frame f, Packet pkt)
    {
        if ((f.Flags & FrameFlags.Discard) != 0)
        {
            Recycle(f);
            return;
        }
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, pkt.Dts);
        Output(f);
    }

    private protected void ResetTimestamps() => _timestamps = new();

    protected override void ResetState()
    {
        ResetTimestamps();
        Kept.Unref();
    }

    protected override void Dispose(bool disposing)
    {
        Kept.Dispose();
        _copy.Dispose();
        base.Dispose(disposing);
    }
}
