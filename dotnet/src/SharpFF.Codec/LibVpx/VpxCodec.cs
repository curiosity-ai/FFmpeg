// Port of the encoder interface of libvpx, vpx/vpx_encoder.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>vpx_codec_enc_cfg_t: the settings both encoders are created with. The defaults are those of VP9.</summary>
internal sealed class VpxConfig
{
    /// <summary>VPX_CS_SRGB and VP9E_TEMPORAL_LAYERING_MODE_BYPASS.</summary>
    public const int ColorSpaceSrgb = 7, LayeringBypass = 1;
    public int Threads, Profile, Width, Height, BitDepth = 8, SubX = 1, SubY = 1;
    public Rational TimeBase;
    /// <summary>VPX_ERROR_RESILIENT_DEFAULT = 1 and VPX_ERROR_RESILIENT_PARTITIONS = 2.</summary>
    public int ErrorResilient;
    public int Pass, LagInFrames = 25, DropFrameThreshold;
    public RateControlMode RcMode = RateControlMode.Vbr;
    public byte[]? Statistics;
    /// <summary>In kbit/s.</summary>
    public long TargetBitrate = 256;
    public int MinQuantizer, MaxQuantizer = 63;
    public int UndershootPct = 25, OvershootPct = 25;
    /// <summary>The model of the decoder's buffer, in milliseconds.</summary>
    public long BufferSize = 6000, BufferInitial = 4000, BufferOptimal = 5000;
    public int VbrBiasPct = 50, VbrMinSectionPct, VbrMaxSectionPct = 2000, VbrCorpusComplexity;
    public int KeyMinDistance, KeyMaxDistance = 128;
    public int TsNumberLayers = 1, TsPeriodicity;
    public readonly int[] TsTargetBitrate = new int[5], TsRateDecimator = new int[5], TsLayerId = new int[16], LayerTargetBitrate = new int[12];
    public int TemporalLayeringMode;

    public VpxConfig Clone() => (VpxConfig)MemberwiseClone();
}

/// <summary>vp8e_enc_control_id: what can be set once the encoder exists.</summary>
internal enum VpxControl
{
    CpuUsed, EnableAutoAltRef, ArnrMaxFrames, ArnrStrength, ArnrType, Tuning, Sharpness, NoiseSensitivity, TokenPartitions, StaticThreshold, CqLevel, MaxIntraBitratePct,
    Lossless, TileColumns, TileRows, FrameParallelDecoding, AqMode, ColorSpace, ColorRange, TargetLevel, RowMt, TuneContent, Tpl, MinGfInterval, ScreenContentMode,
}

/// <summary>A coded frame, or several of which only the last one is shown.</summary>
internal sealed class VpxPacket
{
    public byte[] Data = [];
    public int Size;
    public long Pts;
    public bool Key, Invisible;

    public void Append(ReadOnlySpan<byte> data)
    {
        if (Data.Length < Size + data.Length) Array.Resize(ref Data, Math.Max(Size + data.Length, 2 * Data.Length));
        data.CopyTo(Data.AsSpan(Size));
        Size += data.Length;
    }
}

/// <summary>vpx_codec_iface_t: what the wrapper sees of an encoder.</summary>
internal abstract class VpxCodec
{
    public const int DeadlineBest = 0, DeadlineRealtime = 1, DeadlineGood = 1000000;

    private readonly Queue<VpxPacket> _ready = new();
    private readonly Stack<VpxPacket> _free = new();

    /// <summary>The packets that the wrapper has not taken yet.</summary>
    public Queue<VpxPacket> Packets => _ready;
    /// <summary>The statistics of the first pass so far.</summary>
    public readonly MemoryStream Statistics = new();
    /// <summary>VP8E_GET_LAST_QUANTIZER_64.</summary>
    public abstract int LastQuantizer { get; }
    /// <summary>VP9E_GET_LEVEL, for codecs that have levels.</summary>
    public virtual int? Level => null;
    /// <summary>VP9E_SET_SVC_REF_FRAME_CONFIG, for VP9 only.</summary>
    public virtual VpxReferenceConfig UseReferenceConfig() => throw new NotSupportedException();

    /// <summary>vpx_codec_control for integers; returns what is wrong with the value, in which case the old one stays.</summary>
    public abstract string? Control(VpxControl id, int value);
    /// <summary>vpx_codec_encode; without a frame it codes what is left.</summary>
    public abstract void Encode(Frame? frame, int firstPlane, long pts, long duration, int flags, int deadline);
    /// <summary>VP8E_SET_TEMPORAL_LAYER_ID and VP9E_SET_SVC_LAYER_ID; returns what is wrong, in which case the frame is coded nevertheless.</summary>
    public abstract string? SetTemporalLayer(int layer);
    public abstract bool SetRoiMap(ReadOnlySpan<byte> map, int rows, int cols, ReadOnlySpan<int> deltaQ);

    protected VpxPacket NewPacket()
    {
        var p = _free.TryPop(out var old) ? old : new();
        (p.Size, p.Key, p.Invisible) = (0, false, false);
        return p;
    }

    public void Recycle(VpxPacket p) => _free.Push(p);

    protected static SharpFFException Invalid(string detail) => SharpFFException.InvalidArgument($"Failed to initialize encoder: Invalid parameter ({detail})");
}
