// Port of the parts of libavutil/frame.{c,h} needed by the C# codecs (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Util;

public enum MediaType { Unknown = -1, Video, Audio, Data, Subtitle, Attachment }
public enum PictureType { None, I, P, B, S, SI, SP, BI }

[Flags]
public enum FrameFlags { None = 0, Corrupt = 1, Key = 2, Discard = 4, Interlaced = 8, TopFieldFirst = 16, Lossless = 32 }

public enum ColorRange { Unspecified = 0, Mpeg = 1, Jpeg = 2 }

/// <summary>One data plane: a window into a <see cref="RefBuffer"/>. Row y starts at Offset + y*Stride; Stride may be negative.</summary>
public struct FramePlane
{
    public RefBuffer? Buffer;
    public int Offset;
    public int Stride;
}

public sealed class SideData(int type, byte[] data)
{
    /// <summary>AVPacketSideDataType / AVFrameSideDataType value (same numeric value as C).</summary>
    public int Type { get; } = type;
    public byte[] Data { get; } = data;
    /// <summary>The "name" entry of the metadata of AVFrameSideData (ICC profiles).</summary>
    public string? Name { get; init; }
}

/// <summary>
/// AVFrame. All sample storage is little-endian bytes; use <see cref="Bytes"/>, BinaryPrimitives or
/// Vector*.Create(span).AsXxx() for wider samples. Dispose/Unref returns the buffers to the pool.
/// Video: up to 4 planes. Audio: one plane when packed, one per channel when planar (any channel count).
/// </summary>
public sealed class Frame : IDisposable
{
    private FramePlane[] _planes = new FramePlane[4];

    public int PlaneCount { get; private set; }
    public Span<FramePlane> Planes => _planes.AsSpan(0, PlaneCount);

    // Video
    public int Width, Height;
    public PixelFormat PixelFormat = PixelFormat.None;
    public PictureType PictureType;
    public Rational SampleAspectRatio = new(0, 1);
    public int CropTop, CropBottom, CropLeft, CropRight;
    public int RepeatPict;
    public ColorRange ColorRange;
    /// <summary>AVColorPrimaries / AVColorTransferCharacteristic / AVColorSpace / AVChromaLocation numeric values (2 = unspecified; chroma 0 = unspecified).</summary>
    public int ColorPrimaries = 2, ColorTransfer = 2, ColorSpace = 2, ChromaLocation;

    // Audio
    public int SampleCount;
    public int SampleRate;
    public SampleFormat SampleFormat = SampleFormat.None;
    public ChannelLayout ChannelLayout;

    // Common
    /// <summary>AVAlphaMode: 0 unspecified, 1 premultiplied, 2 straight.</summary>
    public int AlphaMode;
    /// <summary>Position and size of the packet the frame was decoded from, -1 if unknown.</summary>
    public long PacketPosition = -1;
    public int PacketSize = -1;
    public long Pts = FFConst.NoPts, PktDts = FFConst.NoPts, BestEffortTimestamp = FFConst.NoPts;
    public long Duration;
    public Rational TimeBase = new(0, 1);
    public FrameFlags Flags;
    public List<SideData>? SideData;
    public Dictionary<string, string>? Metadata;

    public bool IsVideo => PixelFormat != PixelFormat.None;
    public bool IsKey { get => (Flags & FrameFlags.Key) != 0; set => Flags = value ? Flags | FrameFlags.Key : Flags & ~FrameFlags.Key; }
    /// <summary>Whether decode_error_flags is set; only on the frame that comes from the decoder, as filters write to other buffers.</summary>
    public bool HasDecodeErrors
    {
        get => PlaneCount > 0 && _planes[0].Buffer is { HasDecodeErrors: true };
        set
        {
            if (PlaneCount > 0 && _planes[0].Buffer is { } b) b.HasDecodeErrors = value;
        }
    }
    public bool HasBuffers => PlaneCount > 0 && _planes[0].Buffer is not null;

    /// <summary>
    /// Allocates video planes, from the <paramref name="pool"/> of a decoder or else uninitialised from the shared one. <paramref name="edge"/> adds that many pixels of padding (rounded
    /// to keep alignment) around every plane, reachable at negative offsets - for motion compensation.
    /// Every plane additionally has 64 readable bytes after its last row. For paletted formats plane 1 is a 1024 byte palette.
    /// </summary>
    public void AllocVideo(PixelFormat fmt, int width, int height, int edge = 0, PicturePool? pool = null)
    {
        if (width <= 0 || height <= 0 || (long)(width + 2 * edge) * (height + 2 * edge) > int.MaxValue / 16)
            throw SharpFFException.InvalidArgument($"invalid picture size {width}x{height}");
        Unref();
        var d = PixelFormats.Get(fmt);
        (PixelFormat, Width, Height) = (fmt, width, height);
        PlaneCount = d.Has(PixFmtFlags.Palette) ? 2 : d.PlaneCount;
        pool?.Configure(fmt, width, height, edge);
        for (int p = 0; p < PlaneCount; p++)
        {
            bool pal = p == 1 && d.Has(PixFmtFlags.Palette);
            int ex = 0, ey = 0;
            if (edge > 0 && !pal)
            {
                bool chroma = p is 1 or 2;
                ex = MathUtil.Align(d.LineSize(p, MathUtil.Align(edge, 1 << d.Log2ChromaW)), FFConst.StrideAlign);
                ey = chroma ? MathUtil.CeilRShift(edge, d.Log2ChromaH) : edge;
            }
            int stride = MathUtil.Align(d.LineSize(p, width), FFConst.StrideAlign) + 2 * ex;
            int rows = d.PlaneHeight(p, height) + 2 * ey;
            // Loop filters work on whole blocks at the bottom edge, and some read whole vectors below it; avcodec_align_dimensions2 makes room for them.
            if (pool is not null && !pal) rows = d.PlaneHeight(p, MathUtil.Align(height, 32)) + 16 + 2 * ey;
            int size = checked(stride * rows + 64);
            _planes[p] = new() { Buffer = pool?.Rent(p, size) ?? RefBuffer.Rent(size), Offset = ey * stride + ex, Stride = stride };
        }
    }

    /// <summary>Allocates pooled audio planes (uninitialised), one per channel for planar formats.</summary>
    public void AllocAudio(SampleFormat fmt, ChannelLayout layout, int samples, int sampleRate = 0)
    {
        if (samples < 0 || layout.Channels <= 0) throw SharpFFException.InvalidArgument("invalid audio frame parameters");
        Unref();
        (SampleFormat, ChannelLayout, SampleCount) = (fmt, layout, samples);
        if (sampleRate != 0) SampleRate = sampleRate;
        bool planar = fmt.IsPlanar;
        int planes = planar ? layout.Channels : 1;
        int line = checked(samples * fmt.BytesPerSample * (planar ? 1 : layout.Channels));
        if (_planes.Length < planes) _planes = new FramePlane[planes];
        PlaneCount = planes;
        for (int p = 0; p < planes; p++)
            _planes[p] = new() { Buffer = RefBuffer.Rent(line + 64), Offset = 0, Stride = line };
    }

    /// <summary>Raw setter for wrapping/cropping/flipping; takes over the caller's reference on <paramref name="plane"/>.Buffer.</summary>
    public void SetPlane(int index, FramePlane plane)
    {
        if (index >= _planes.Length) Array.Resize(ref _planes, index + 1);
        _planes[index].Buffer?.Release();
        _planes[index] = plane;
        PlaneCount = Math.Max(PlaneCount, index + 1);
    }

    /// <summary>Everything from the first pixel of row 0 to the end of the buffer (positive strides), i.e. C's data[p].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> Data(int plane)
    {
        ref var p = ref _planes[plane];
        return p.Buffer!.Span[p.Offset..];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Stride(int plane) => _planes[plane].Stride;

    /// <summary>The used bytes of one row; works for negative strides.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> Row(int plane, int y, int byteCount)
    {
        ref var p = ref _planes[plane];
        return p.Buffer!.Span.Slice(p.Offset + y * p.Stride, byteCount);
    }

    /// <summary>From the start of a row to the end of the buffer; works for negative strides.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> Row(int plane, int y)
    {
        ref var p = ref _planes[plane];
        return p.Buffer!.Span[(p.Offset + y * p.Stride)..];
    }

    /// <summary>All sample bytes of an audio plane.</summary>
    public Span<byte> AudioData(int plane) =>
        Data(plane)[..(SampleCount * SampleFormat.BytesPerSample * (SampleFormat.IsPlanar ? 1 : ChannelLayout.Channels))];

    /// <summary>av_frame_ref: makes this a new reference to src's buffers and copies all properties.</summary>
    public void Ref(Frame src)
    {
        Unref();
        if (_planes.Length < src.PlaneCount) _planes = new FramePlane[src.PlaneCount];
        PlaneCount = src.PlaneCount;
        for (int i = 0; i < PlaneCount; i++)
        {
            _planes[i] = src._planes[i];
            _planes[i].Buffer?.AddRef();
        }
        (Width, Height, PixelFormat) = (src.Width, src.Height, src.PixelFormat);
        (SampleCount, SampleFormat, ChannelLayout) = (src.SampleCount, src.SampleFormat, src.ChannelLayout);
        CopyProps(src);
    }

    /// <summary>
    /// av_frame_apply_cropping. With aligned (no AV_FRAME_CROP_UNALIGNED), less is cut off on the left if the lines would not start at a
    /// multiple of 32 bytes. Impossible values are dropped.
    /// </summary>
    public void ApplyCropping(bool aligned)
    {
        if ((CropLeft | CropRight | CropTop | CropBottom) == 0) return;
        if (CropLeft + CropRight < Width && CropTop + CropBottom < Height)
        {
            var d = PixelFormats.Get(PixelFormat);
            if (aligned && CropLeft != 0)
            {
                int min = int.MaxValue;
                for (int p = 0; p < PlaneCount; p++)
                    if (Offset(d, p) is var o and not 0) min = Math.Min(min, BitOperations.TrailingZeroCount(o));
                if (min < 5) CropLeft &= ~((1 << 5 + BitOperations.TrailingZeroCount(CropLeft) - min) - 1);
            }
            for (int p = 0; p < PlaneCount; p++) _planes[p].Offset += Offset(d, p);
            Width -= CropLeft + CropRight;
            Height -= CropTop + CropBottom;
        }
        CropLeft = CropRight = CropTop = CropBottom = 0;

        int Offset(PixFmtDescriptor d, int p) =>
            (CropTop >> (p is 1 or 2 ? d.Log2ChromaH : 0)) * _planes[p].Stride + (CropLeft >> (p is 1 or 2 ? d.Log2ChromaW : 0)) * Step(d, p);

        static int Step(PixFmtDescriptor d, int p)
        {
            foreach (var c in d.Comp) if (c.Plane == p) return c.Step;
            return 0;
        }
    }

    /// <summary>av_frame_copy_props.</summary>
    public void CopyProps(Frame src)
    {
        PictureType = src.PictureType;
        SampleAspectRatio = src.SampleAspectRatio;
        (CropTop, CropBottom, CropLeft, CropRight) = (src.CropTop, src.CropBottom, src.CropLeft, src.CropRight);
        RepeatPict = src.RepeatPict;
        (ColorRange, ColorPrimaries, ColorTransfer, ColorSpace, ChromaLocation) =
            (src.ColorRange, src.ColorPrimaries, src.ColorTransfer, src.ColorSpace, src.ChromaLocation);
        SampleRate = src.SampleRate;
        (Pts, PktDts, BestEffortTimestamp, Duration, TimeBase, Flags) =
            (src.Pts, src.PktDts, src.BestEffortTimestamp, src.Duration, src.TimeBase, src.Flags);
        (PacketPosition, PacketSize, AlphaMode) = (src.PacketPosition, src.PacketSize, src.AlphaMode);
        SideData = src.SideData is null ? null : [.. src.SideData];
        Metadata = src.Metadata is null ? null : new(src.Metadata);
    }

    /// <summary>av_frame_move_ref: takes over src's content, leaving src empty.</summary>
    public void MoveFrom(Frame src)
    {
        Unref();
        (_planes, src._planes) = (src._planes, _planes);
        (PlaneCount, src.PlaneCount) = (src.PlaneCount, 0);
        (Width, Height, PixelFormat) = (src.Width, src.Height, src.PixelFormat);
        (SampleCount, SampleFormat, ChannelLayout) = (src.SampleCount, src.SampleFormat, src.ChannelLayout);
        CopyPropsMove(src);
        src.Unref();
    }

    private void CopyPropsMove(Frame src)
    {
        var (sd, md) = (src.SideData, src.Metadata);
        (src.SideData, src.Metadata) = (null, null);
        CopyProps(src);
        (SideData, Metadata) = (sd, md);
    }

    /// <summary>av_frame_make_writable: copies the picture/samples if any buffer is shared.</summary>
    public void MakeWritable()
    {
        bool ok = true;
        for (int i = 0; i < PlaneCount; i++) ok &= _planes[i].Buffer!.IsWritable;
        if (ok) return;
        using var copy = new Frame();
        if (IsVideo) copy.AllocVideo(PixelFormat, Width, Height);
        else copy.AllocAudio(SampleFormat, ChannelLayout, SampleCount);
        CopyDataTo(copy);
        copy.CopyProps(this);
        MoveFrom(copy);
    }

    /// <summary>av_frame_copy: copies visible samples into an already allocated frame of the same format and size.</summary>
    public void CopyDataTo(Frame dst)
    {
        if (!IsVideo)
        {
            for (int i = 0; i < PlaneCount; i++) AudioData(i).CopyTo(dst.Data(i));
            return;
        }
        var d = PixelFormats.Get(PixelFormat);
        for (int p = 0; p < PlaneCount; p++)
        {
            int line = d.LineSize(p, Width), rows = d.PlaneHeight(p, Height);
            for (int y = 0; y < rows; y++) Row(p, y, line).CopyTo(dst.Row(p, y, line));
        }
    }

    /// <summary>av_frame_unref: releases buffers and resets every field to its default.</summary>
    public void Unref()
    {
        for (int i = 0; i < PlaneCount; i++) _planes[i].Buffer?.Release();
        Array.Clear(_planes);
        PlaneCount = 0;
        Width = Height = 0;
        PixelFormat = PixelFormat.None;
        PictureType = PictureType.None;
        SampleAspectRatio = new(0, 1);
        CropTop = CropBottom = CropLeft = CropRight = RepeatPict = 0;
        ColorRange = ColorRange.Unspecified;
        ColorPrimaries = ColorTransfer = ColorSpace = 2;
        ChromaLocation = 0;
        SampleCount = SampleRate = 0;
        SampleFormat = SampleFormat.None;
        ChannelLayout = default;
        Pts = PktDts = BestEffortTimestamp = FFConst.NoPts;
        PacketPosition = PacketSize = -1;
        AlphaMode = 0;
        Duration = 0;
        TimeBase = new(0, 1);
        Flags = FrameFlags.None;
        SideData = null;
        Metadata = null;
    }

    public void Dispose() => Unref();
}
