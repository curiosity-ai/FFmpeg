// Port of the needed parts of libavcodec/packet.{c,h} and codec_par.{c,h} (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec;

[Flags]
public enum PacketFlags { None = 0, Key = 1, Corrupt = 2, Discard = 4, Trusted = 8, Disposable = 16, Eos = 32, DecoderReset = 64 }

/// <summary>
/// AVPacket. <see cref="Data"/> is always followed by <see cref="FFConst.InputPadding"/> readable zero bytes in the
/// same buffer (see <see cref="PaddedData"/>), so bit readers may over-read safely. Treat Data as read-only once
/// a packet has been handed to a decoder/muxer. Dispose/Unref returns the buffer to the pool.
/// </summary>
public sealed class Packet : IDisposable
{
    private RefBuffer? _buf;
    // released objects of this packet, reused by the next one it holds
    private RefBuffer? _dead;
    private List<SideData>? _deadSideData;
    private int _offset;

    public int Size { get; private set; }
    public long Pts = FFConst.NoPts, Dts = FFConst.NoPts;
    public long Duration;
    public long Position = -1;
    public int StreamIndex;
    public PacketFlags Flags;
    public Rational TimeBase = new(0, 1);
    public List<SideData>? SideData;
    /// <summary>Payload of <see cref="CodecId.Wrapped_avframe"/> packets.</summary>
    public Frame? WrappedFrame;

    public bool IsKey => (Flags & PacketFlags.Key) != 0;
    public Span<byte> Data => _buf is null ? default : _buf.Array.AsSpan(_offset, Size);
    /// <summary>Data plus the zeroed padding that follows it.</summary>
    public ReadOnlySpan<byte> PaddedData => _buf is null ? default : _buf.Array.AsSpan(_offset, Size + FFConst.InputPadding);
    /// <summary>Heap-storable view of the data; valid only while a reference to this packet's buffer is held.</summary>
    public ReadOnlyMemory<byte> Memory => _buf is null ? default : _buf.Array.AsMemory(_offset, Size);

    /// <summary>av_new_packet: pooled, payload uninitialised, padding zeroed. Properties are kept.</summary>
    public Span<byte> Alloc(int size)
    {
        ReleaseBuffer();
        _buf = RefBuffer.Rent(checked(size + FFConst.InputPadding), ref _dead);
        _offset = 0;
        Size = size;
        _buf.Span.Slice(size, FFConst.InputPadding).Clear();
        return Data;
    }

    public void CopyFrom(ReadOnlySpan<byte> payload) => payload.CopyTo(Alloc(payload.Length));

    /// <summary>av_shrink_packet.</summary>
    public void Shrink(int size)
    {
        if (size >= Size) return;
        Size = size;
        _buf!.Array.AsSpan(_offset + size, FFConst.InputPadding).Clear();
    }

    /// <summary>Drops bytes from the front without copying.</summary>
    public void TrimStart(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)bytes, (uint)Size);
        _offset += bytes;
        Size -= bytes;
    }

    public void Ref(Packet src)
    {
        Unref();
        (_buf, _offset, Size) = (src._buf?.AddRef(), src._offset, src.Size);
        if (src.WrappedFrame is { } f) (WrappedFrame ??= new()).Ref(f);
        CopyProps(src);
    }

    /// <summary>Shares the last bytes of the source buffer (its zero padding still follows). Properties are not touched.</summary>
    public void RefTail(Packet src, int offset)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)offset, (uint)src.Size);
        var b = src._buf?.AddRef();
        ReleaseBuffer();
        if (src._dead is null) (src._dead, _dead) = (_dead, null);
        (_buf, _offset, Size) = (b, src._offset + offset, src.Size - offset);
    }

    public void MoveFrom(Packet src)
    {
        Unref();
        (_buf, _offset, Size) = (src._buf, src._offset, src.Size);
        src._buf = null;
        if (src._dead is null) (src._dead, _dead) = (_dead, null); // the source will be filled again
        (WrappedFrame, src.WrappedFrame) = (src.WrappedFrame, WrappedFrame);
        (Pts, Dts, Duration, Position, StreamIndex, Flags, TimeBase, SideData) =
            (src.Pts, src.Dts, src.Duration, src.Position, src.StreamIndex, src.Flags, src.TimeBase, src.SideData);
        src.SideData = null;
        if (src._deadSideData is null) (src._deadSideData, _deadSideData) = (_deadSideData, null);
        src.Unref();
    }

    public void CopyProps(Packet src)
    {
        (Pts, Dts, Duration, Position, StreamIndex, Flags, TimeBase) =
            (src.Pts, src.Dts, src.Duration, src.Position, src.StreamIndex, src.Flags, src.TimeBase);
        SideData = src.SideData is null ? null : [.. src.SideData];
    }

    public void RescaleTs(Rational from, Rational to)
    {
        if (Pts != FFConst.NoPts) Pts = MathUtil.RescaleQ(Pts, from, to);
        if (Dts != FFConst.NoPts) Dts = MathUtil.RescaleQ(Dts, from, to);
        if (Duration > 0) Duration = MathUtil.RescaleQ(Duration, from, to);
    }

    public byte[]? GetSideData(int type)
    {
        if (SideData is not null) foreach (var s in SideData) if (s.Type == type) return s.Data;
        return null;
    }

    /// <summary>av_packet_new_side_data with replacement: one entry per type, like av_packet_side_data_add.</summary>
    public void SetSideData(int type, byte[] data)
    {
        SetSideData(new SideData(type, data));
    }

    /// <summary>Same with an object that may be shared by many packets.</summary>
    public void SetSideData(SideData item)
    {
        if (SideData is null) (SideData, _deadSideData) = (_deadSideData ?? [], null);
        for (int i = 0; i < SideData.Count; i++)
            if (SideData[i].Type == item.Type)
            {
                SideData[i] = item;
                return;
            }
        SideData.Add(item);
    }

    private void ReleaseBuffer()
    {
        if (_buf is { } b && b.ReleaseLast()) _dead = b;
        _buf = null;
    }

    public void Unref()
    {
        ReleaseBuffer();
        WrappedFrame?.Unref();
        _offset = Size = 0;
        Pts = Dts = FFConst.NoPts;
        Duration = 0;
        Position = -1;
        StreamIndex = 0;
        Flags = PacketFlags.None;
        TimeBase = new(0, 1);
        if (SideData is { } l)
        {
            l.Clear();
            (_deadSideData, SideData) = (l, null);
        }
    }

    public void Dispose() => Unref();
}

/// <summary>AVPacketSideDataType values used by the port.</summary>
public static class PacketSideDataType
{
    public const int Palette = 0, NewExtradata = 1, ParamChange = 2, H263MbInfo = 3, Replaygain = 4, Displaymatrix = 5,
        Stereo3d = 6, AudioServiceType = 7, QualityStats = 8, FallbackTrack = 9, CpbProperties = 10, SkipSamples = 11,
        JpDualmono = 12, StringsMetadata = 13, SubtitlePosition = 14, MatroskaBlockadditional = 15, WebvttIdentifier = 16, WebvttSettings = 17,
        MetadataUpdate = 18, MpegtsStreamId = 19, MasteringDisplayMetadata = 20, Spherical = 21, ContentLightLevel = 22, A53Cc = 23,
        EncryptionInitInfo = 24, EncryptionInfo = 25, Afd = 26, Prft = 27, IccProfile = 28, DoviConf = 29,
        S12mTimecode = 30, DynamicHdr10Plus = 31, IamfMixGainParam = 32, IamfDemixingInfoParam = 33, IamfReconGainInfoParam = 34, AmbientViewingEnvironment = 35,
        FrameCropping = 36, Lcevc = 37, ReferenceDisplays3d = 38, RtcpSr = 39, Exif = 40, DynamicHdrSmpte2094App5 = 41,
        HevcConf = 42, GainMapParams = 43;
}

public enum FieldOrder { Unknown, Progressive, TT, BB, TB, BT }

/// <summary>AVCodecParameters.</summary>
public sealed class CodecParameters
{
    public MediaType CodecType = MediaType.Unknown;
    public CodecId CodecId;
    public uint CodecTag;
    /// <summary>Exact-size extradata (never null; empty when absent). Codecs needing padding must copy.</summary>
    public byte[] ExtraData = [];
    /// <summary>extradata != NULL: also true for extradata of size 0 that a demuxer read, i.e. any array but the shared empty one.</summary>
    public bool HasExtraData => !ReferenceEquals(ExtraData, Array.Empty<byte>());
    public long BitRate;
    public int BitsPerCodedSample, BitsPerRawSample;
    public int Profile = -99, Level = -99;

    // Video
    public PixelFormat PixelFormat = PixelFormat.None;
    public int Width, Height;
    public Rational SampleAspectRatio = new(0, 1);
    public Rational FrameRate = new(0, 1);
    public FieldOrder FieldOrder;
    public ColorRange ColorRange;
    public int ColorPrimaries = 2, ColorTransfer = 2, ColorSpace = 2, ChromaLocation;
    public int VideoDelay;

    // Audio
    public SampleFormat SampleFormat = SampleFormat.None;
    public ChannelLayout ChannelLayout;
    public int SampleRate;
    public int BlockAlign, FrameSize;
    public int InitialPadding, TrailingPadding, SeekPreroll;
    /// <summary>AVCodecContext.audio_service_type (AVAudioServiceType).</summary>
    public int AudioServiceType;

    public List<SideData> SideData = [];

    public CodecParameters Clone()
    {
        var c = (CodecParameters)MemberwiseClone();
        c.SideData = [.. SideData];
        return c;
    }
}
