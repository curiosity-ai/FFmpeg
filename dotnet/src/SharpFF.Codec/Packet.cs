// Port of the needed parts of libavcodec/packet.{c,h} and codec_par.{c,h} (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec;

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
    private int _offset;
    /// <summary>An empty list kept for the next side data of this packet; no other packet refers to it.</summary>
    private List<SideData>? _spare;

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
    internal CPort.HPtr<byte> Pointer => _buf is null ? default : new(_buf.Array, _offset);
    public ReadOnlySpan<byte> PaddedData => _buf is null ? default : _buf.Array.AsSpan(_offset, Size + FFConst.InputPadding);
    /// <summary>Heap-storable view of the data; valid only while a reference to this packet's buffer is held.</summary>
    public ReadOnlyMemory<byte> Memory => _buf is null ? default : _buf.Array.AsMemory(_offset, Size);

    /// <summary>The array behind Data, and the index of its first byte.</summary>
    public (byte[] Array, int Offset) Storage => _buf is null ? ([], 0) : (_buf.Array, _offset);

    /// <summary>A new reference to the buffer behind Data, for pictures that are in the packet as they are.</summary>
    internal RefBuffer ShareReadOnly()
    {
        var b = _buf!.AddRef();
        b.SetReadOnly();
        return b;
    }

    /// <summary>Takes over a buffer with at least InputPadding readable bytes behind the payload. Properties are kept.</summary>
    public void Attach(RefBuffer buf, int offset, int size)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)offset + size + FFConst.InputPadding, buf.Length);
        _buf?.Release();
        (_buf, _offset, Size) = (buf, offset, size);
    }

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

    /// <summary>A reference to some bytes of the source, with its properties. What follows them in the buffer is not zeroed.</summary>
    public void RefPart(Packet src, int offset, int size)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)size, (uint)(src.Size - offset));
        Ref(src);
        (_offset, Size) = (_offset + offset, size);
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
        (src.SideData, src._spare, _spare) = (null, src._spare ?? _spare, src._spare is null ? null : _spare);
        src.Unref();
    }

    public void CopyProps(Packet src)
    {
        (Pts, Dts, Duration, Position, StreamIndex, Flags, TimeBase) =
            (src.Pts, src.Dts, src.Duration, src.Position, src.StreamIndex, src.Flags, src.TimeBase);
        RecycleSideData();
        if (src.SideData is not { } list) return;
        (SideData, _spare) = (_spare ?? new(list.Count), null);
        SideData.AddRange(list);
    }

    private void RecycleSideData()
    {
        if (SideData is null) return;
        SideData.Clear();
        (_spare, SideData) = (SideData, null);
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

    /// <summary>av_packet_pack_dictionary.</summary>
    public static byte[] PackDictionary(Dictionary<string, string> d)
    {
        using var ms = new MemoryStream();
        foreach (var (k, v) in d)
        {
            ms.Write(Utf8Text.Encode(k));
            ms.WriteByte(0);
            ms.Write(Utf8Text.Encode(v));
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    /// <summary>av_packet_unpack_dictionary: pairs of zero terminated strings.</summary>
    public static Dictionary<string, string> UnpackDictionary(ReadOnlySpan<byte> d)
    {
        var tags = new Dictionary<string, string>();
        while (!d.IsEmpty)
        {
            int k = d.IndexOf((byte)0);
            if (k <= 0) break;
            string key = Utf8Text.Decode(d[..k]);
            d = d[(k + 1)..];
            int v = d.IndexOf((byte)0);
            if (v < 0) break;
            tags[key] = Utf8Text.Decode(d[..v]);
            d = d[(v + 1)..];
        }
        return tags;
    }

    /// <summary>av_packet_new_side_data with replacement: one entry per type, like av_packet_side_data_add.</summary>
    public void SetSideData(int type, byte[] data) => SetSideData(new(type, data));

    /// <summary>For side data that many packets share: allocates nothing once the packet is reused.</summary>
    public void SetSideData(SideData data)
    {
        if (SideData is null) (SideData, _spare) = (_spare ?? new(1), null);
        for (int i = 0; i < SideData.Count; i++)
        {
            if (SideData[i].Type != data.Type) continue;
            SideData[i] = data;
            return;
        }
        SideData.Add(data);
    }

    /// <summary>The reference to the buffer goes to the caller. Size and properties stay until Unref.</summary>
    internal RefBuffer TakeBuffer() { var b = _buf!; _buf = null; return b; }

    /// <summary>A released buffer object for the next Alloc, and the way back: filters whose packets change their owner pass them on.</summary>
    internal bool NeedsSpare => _dead is null;
    internal void GiveSpare(RefBuffer? dead) => _dead = dead;
    internal RefBuffer? TakeSpare() { var d = _dead; _dead = null; return d; }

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
        RecycleSideData();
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
    /// <summary>AVAlphaMode: 0 unspecified, 1 premultiplied, 2 straight.</summary>
    public int AlphaMode;
    public int VideoDelay;

    // Audio
    public SampleFormat SampleFormat = SampleFormat.None;
    public ChannelLayout ChannelLayout;
    public int SampleRate;
    public int BlockAlign, FrameSize;
    public int InitialPadding, TrailingPadding, SeekPreroll;
    /// <summary>AVCodecContext.audio_service_type (AVAudioServiceType).</summary>
    public int AudioServiceType;
    /// <summary>AVCodecContext.rc_max_rate and rc_buffer_size as found by a decoder or parser; streams carry them as CPB side data.</summary>
    public long MaxRate, RateBufferSize;

    public List<SideData> SideData = [];

    /// <summary>Copies every field without allocating; the side data list is shared.</summary>
    internal void CopyFrom(CodecParameters s)
    {
        (CodecType, CodecId, CodecTag, ExtraData, BitRate) = (s.CodecType, s.CodecId, s.CodecTag, s.ExtraData, s.BitRate);
        (BitsPerCodedSample, BitsPerRawSample, Profile, Level) = (s.BitsPerCodedSample, s.BitsPerRawSample, s.Profile, s.Level);
        (PixelFormat, Width, Height, SampleAspectRatio, FrameRate) = (s.PixelFormat, s.Width, s.Height, s.SampleAspectRatio, s.FrameRate);
        (FieldOrder, ColorRange, ColorPrimaries, ColorTransfer, ColorSpace) = (s.FieldOrder, s.ColorRange, s.ColorPrimaries, s.ColorTransfer, s.ColorSpace);
        (ChromaLocation, VideoDelay, SampleFormat, ChannelLayout, SampleRate) = (s.ChromaLocation, s.VideoDelay, s.SampleFormat, s.ChannelLayout, s.SampleRate);
        (BlockAlign, FrameSize, InitialPadding, TrailingPadding, SeekPreroll) = (s.BlockAlign, s.FrameSize, s.InitialPadding, s.TrailingPadding, s.SeekPreroll);
        (AudioServiceType, SideData, AlphaMode) = (s.AudioServiceType, s.SideData, s.AlphaMode);
    }

    public CodecParameters Clone()
    {
        var c = (CodecParameters)MemberwiseClone();
        c.SideData = [.. SideData];
        return c;
    }
}
