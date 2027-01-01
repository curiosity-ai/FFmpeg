// Port of the parts of the libavcodec decoders that find the stream parameters (LGPL-2.1-or-later).
using SharpFF.Codec.Aac;
using SharpFF.Codec.Ac3;
using SharpFF.Codec.Dca;
using SharpFF.Codec.H264;
using SharpFF.Codec.Vpx;
using SharpFF.Codec.Vvc;
using static SharpFF.Codec.Vvc.VvcSyntax;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>
/// Reads only the headers and never gives a picture or sound. Probing uses it for codecs whose decoder is in a package of its own, when
/// that is not there or the codec is blocked, so that the parameters are known and the packets can be copied into other containers.
/// </summary>
internal abstract class HeaderReader(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    public static bool Supports(CodecId id) => id is CodecId.Hevc or CodecId.H264 or CodecId.Vvc or CodecId.Vp9 or CodecId.Aac or CodecId.Aac_latm or CodecId.Ac3 or CodecId.Eac3 or CodecId.Dts;

    public static HeaderReader Create(CodecParameters par, CodecOptions options) => par.CodecId switch
    {
        CodecId.Hevc => new Hevc.HevcHeaderReader(par, options),
        CodecId.H264 => new H264HeaderReader(par, options),
        CodecId.Vvc => new VvcHeaderReader(par, options),
        CodecId.Vp9 => new Vp9HeaderReader(par, options),
        CodecId.Aac or CodecId.Aac_latm => new AacHeaderReader(par, options),
        CodecId.Ac3 or CodecId.Eac3 => new Ac3HeaderReader(par, options),
        CodecId.Dts => new DcaHeaderReader(par, options),
        _ => throw SharpFFException.NotSupported(par.CodecId.ToString()),
    };

    /// <summary>Tells probing that a decoder would have given a frame: an empty one that nobody looks at.</summary>
    protected void CountFrame() => Output(NewFrame());
}

/// <summary>What the parameter sets of H.264 say about the stream.</summary>
internal static class H264StreamInfo
{
    public static PixelFormat PixelFormatOf(H264Sps s, CodecParameters par)
    {
        bool rgb = par.ColorSpace == 0, full = par.ColorRange == ColorRange.Jpeg;
        return (s.BitDepthLuma, s.ChromaFormatIdc) switch
        {
            (8, 3) => rgb ? PixelFormat.Gbrp : full ? PixelFormat.Yuvj444p : PixelFormat.Yuv444p,
            (8, 2) => full ? PixelFormat.Yuvj422p : PixelFormat.Yuv422p,
            (8, _) => full ? PixelFormat.Yuvj420p : PixelFormat.Yuv420p,
            (9, 3) => rgb ? PixelFormat.Gbrp9le : PixelFormat.Yuv444p9le,
            (9, 2) => PixelFormat.Yuv422p9le,
            (9, _) => PixelFormat.Yuv420p9le,
            (10, 3) => rgb ? PixelFormat.Gbrp10le : PixelFormat.Yuv444p10le,
            (10, 2) => PixelFormat.Yuv422p10le,
            (10, _) => PixelFormat.Yuv420p10le,
            (12, 3) => rgb ? PixelFormat.Gbrp12le : PixelFormat.Yuv444p12le,
            (12, 2) => PixelFormat.Yuv422p12le,
            (12, _) => PixelFormat.Yuv420p12le,
            (14, 3) => rgb ? PixelFormat.Gbrp14le : PixelFormat.Yuv444p14le,
            (14, 2) => PixelFormat.Yuv422p14le,
            (14, _) => PixelFormat.Yuv420p14le,
            _ => PixelFormat.None,
        };
    }
}

internal sealed class H264HeaderReader : HeaderReader
{
    private readonly H264Parser _parser = new();
    private readonly int[] _lastPocs = new int[H264ParamSets.MaxDpbFrames];
    private readonly int _callerWidth, _callerHeight;
    private readonly bool _strict, _outputCorrupt;
    private int _x264Build = -1;
    private (int, int, PixelFormat) _format = (0, 0, PixelFormat.None);

    public H264HeaderReader(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (_callerWidth, _callerHeight) = (Par.Width, Par.Height);
        Par.PixelFormat = PixelFormat.None;
        _parser.Configure(Par);
        _parser.ActAsDecoder(options, Par.CodecTag);
        _strict = options.Strict >= 1;
        _outputCorrupt = options.OutputCorrupt;
        _lastPocs.AsSpan().Fill(int.MinValue);
    }

    public override int NumReorderFrames => _parser.ParamSets.Sps?.NumReorderFrames ?? -1;

    protected override void Decode(Packet packet)
    {
        _parser.ParseComplete(packet.Data);
        var (last, sei, poc, structure, frameNum) = _parser.Last;
        if (sei.X264Build >= 0) _x264Build = sei.X264Build;
        _hasRecoveryPoint |= sei.RecoveryFrameCnt != -1;
        if (last is not { } sps) return;
        Export(sps, sei);
        if (sps.BitstreamRestriction) Par.VideoDelay = Math.Max(Par.VideoDelay, sps.NumReorderFrames);
        var mark = _parser.LastMarking;
        if (mark.IsIdr)
        {
            _lastPocs.AsSpan().Fill(int.MinValue);
            _prevFrameNum = _shortRefs = 0;
            _hasRecoveryPoint = true;
        }
        bool second = _firstField is { } first && structure == Pict.Frame - first.Structure && frameNum == first.FrameNum;
        if (second) poc = Math.Min(poc, _firstField!.Value.Poc);
        else if (frameNum != _prevFrameNum && frameNum != (_prevFrameNum + 1 & (1 << sps.Log2MaxFrameNum) - 1) && !sps.GapsInFrameNumAllowed) _lastPocs.AsSpan().Fill(int.MinValue);
        if (mark.HasSecondField) poc = Math.Min(poc, mark.SecondPoc);
        _prevFrameNum = mark.HasReset ? 0 : frameNum;
        bool complete = second || structure == Pict.Frame || mark.HasSecondField;
        if (!complete && _firstField is not null) _missingFields++;
        else if (complete && structure != Pict.Frame) _missingFields = 0;
        _firstField = complete ? null : (structure, frameNum, poc);
        if (complete || _missingFields > 1) SelectOutput(sps, poc, mark.IsIdr);
        if (mark.HasReset)
        {
            _lastPocs.AsSpan().Fill(int.MinValue);
            _shortRefs = 0;
            _nextReset = true;
            if (complete && !_currentIsOut) _delayed[^1] = _delayed[^1] with { Reset = true };
        }
        if (mark.IsReference && !second) _shortRefs = Math.Min(_shortRefs + 1, Math.Max(sps.RefFrameCount, 1));
        if (_parser.PictureType == PictureType.I && IsAccessPoint(structure != Pict.Frame ? 1 : 0))
        {
            if (Par.VideoDelay == 0) _recovered = true;
            if (_currentIsOut) _output = _output is { } c ? c with { Recovered = true } : null;
            else if (_delayed.Count > 0) _delayed[^1] = _delayed[^1] with { Recovered = true };
        }
        if (_output is { } o && (o.Recovered || _recovered || _outputCorrupt)) CountFrame();
        _output = null;
        _currentIsOut = false;
    }

    /// <summary>"Detect unmarked random access points" of ff_h264_execute_ref_pic_marking.</summary>
    private bool IsAccessPoint(int field)
    {
        int c0 = 0, c1 = 0;
        foreach (var pps in _parser.ParamSets.PpsList)
            if (pps is not null) (c0, c1) = (Math.Max(c0, pps.RefCount0), Math.Max(c1, pps.RefCount1));
        return (_shortRefs <= 2 || c0 <= 2 && c1 <= 1 && Par.VideoDelay != 0 || c0 <= 1 + field && c1 <= 1) && c0 <= 2 + field + (_hasRecoveryPoint ? 0 : 2);
    }

    private void Export(H264Sps sps, H264Sei sei)
    {
        var p = _parser.Par!;
        (Par.Width, Par.Height, Par.Profile, Par.Level) = (p.Width, p.Height, p.Profile, p.Level);
        if (_callerWidth > 0 && _callerHeight > 0 && sps.CropTop == 0 && sps.CropLeft == 0 && _callerWidth <= p.Width && _callerHeight <= p.Height &&
            MathUtil.Align(_callerWidth, 16) == MathUtil.Align(p.Width, 16) && MathUtil.Align(_callerHeight, 16) == MathUtil.Align(p.Height, 16))
            (Par.Width, Par.Height) = (_callerWidth, _callerHeight);
        if (sps.VideoSignalTypePresent)
        {
            Par.ColorRange = sps.VideoFullRange > 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
            if (sps.ColourDescriptionPresent) (Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace) = (sps.ColourPrimaries, sps.Transfer, sps.Matrix);
        }
        if (sei.AltTransferPresent && sei.AltTransfer is >= 0 and <= 18 and not 2) Par.ColorTransfer = sei.AltTransfer;
        Par.ChromaLocation = sps.ChromaLocation;
        Par.PixelFormat = H264StreamInfo.PixelFormatOf(sps, Par);
        // h264_slice_header_init runs only then
        var format = (sps.MbWidth, sps.MbHeight, Par.PixelFormat);
        if (format == _format) return;
        _format = format;
        Par.BitsPerRawSample = sps.BitDepthLuma;
        Par.SampleAspectRatio = LosslessVideo.Ffv1Decoder.CheckSar(Par.Width, Par.Height, sps.Sar) ? sps.Sar : new(0, 1);
        if (sps.TimingInfoPresent) Par.FrameRate = Rational.Reduce((uint)_x264Build < 44u ? sps.TimeScale * 2L : sps.TimeScale, sps.NumUnitsInTick * 2L, 1 << 30);
    }

    /// <summary>h264_select_output_frame: how many pictures wait for output, from the stream or guessed, and which one comes out.</summary>
    private void SelectOutput(H264Sps sps, int poc, bool isKey)
    {
        const int Max = H264ParamSets.MaxDpbFrames;
        bool reset = _nextReset;
        _nextReset = false;
        if (sps.BitstreamRestriction || _strict) Par.VideoDelay = Math.Max(Par.VideoDelay, sps.NumReorderFrames);
        int i;
        for (i = 0; i < Max && poc >= _lastPocs[i]; i++)
            if (i != 0) _lastPocs[i - 1] = _lastPocs[i];
        if (i != 0) _lastPocs[i - 1] = poc;
        int outOfOrder = Max - i;
        if (_parser.PictureType == PictureType.B || _lastPocs[Max - 2] > int.MinValue && _lastPocs[Max - 1] - (long)_lastPocs[Max - 2] > 2) outOfOrder = Math.Max(outOfOrder, 1);
        if (outOfOrder == Max)
        {
            _lastPocs.AsSpan(1).Fill(int.MinValue);
            _lastPocs[0] = poc;
            reset = true;
        }
        else if (Par.VideoDelay < outOfOrder && !sps.BitstreamRestriction) Par.VideoDelay = outOfOrder;

        _delayed.Add(new(poc, isKey, reset, _recovered || _parser.FullPicture == 1));
        int next = 0, pics = _delayed.Count;
        for (i = 1; i < pics && !_delayed[i].Starts; i++)
            if (_delayed[i].Poc < _delayed[next].Poc) next = i;
        var o = _delayed[next];
        if (pics == 1 && o.Starts) _nextPoc = int.MinValue;
        bool late = o.Poc < _nextPoc;
        if (!late && pics <= Par.VideoDelay) return;
        _delayed.RemoveAt(next);
        _currentIsOut = next == pics - 1;
        if (late) return;
        _nextPoc = next == 0 && _delayed.Count > 0 && _delayed[0].Starts ? int.MinValue : o.Poc;
        _recovered |= o.Recovered;
        _output = o;
    }

    private readonly record struct Picture(int Poc, bool IsKey, bool Reset, bool Recovered)
    {
        public bool Starts => IsKey || Reset;
    }

    private readonly List<Picture> _delayed = [];
    private (int Structure, int FrameNum, int Poc)? _firstField;
    private Picture? _output;
    private int _nextPoc = int.MinValue, _prevFrameNum = -1, _missingFields, _shortRefs;
    private bool _nextReset = true, _currentIsOut, _recovered, _hasRecoveryPoint;
}

/// <summary>What the parameter sets of VVC say about the stream.</summary>
internal static class VvcStreamInfo
{
    public static PixelFormat PixelFormatOf(int chroma, int bitDepth)
    {
        PixelFormat[] row = bitDepth switch
        {
            8 => [PixelFormat.Gray, PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p],
            10 => [PixelFormat.Gray10le, PixelFormat.Yuv420p10le, PixelFormat.Yuv422p10le, PixelFormat.Yuv444p10le],
            12 => [PixelFormat.Gray12le, PixelFormat.Yuv420p12le, PixelFormat.Yuv422p12le, PixelFormat.Yuv444p12le],
            14 => [PixelFormat.Gray14le, PixelFormat.Yuv420p14le, PixelFormat.Yuv422p14le, PixelFormat.Yuv444p14le],
            _ => [PixelFormat.Gray16le, PixelFormat.Yuv420p16le, PixelFormat.Yuv422p16le, PixelFormat.Yuv444p16le],
        };
        return row[chroma];
    }

    /// <summary>The end of export_frame_params.</summary>
    public static void ExportVui(CodecParameters par, H266RawSPS r)
    {
        if (r.SpsVuiParametersPresentFlag == 0)
        {
            if (par.ColorRange == ColorRange.Unspecified) par.ColorRange = ColorRange.Mpeg; // in C the parser sets it, in the same context
            return;
        }
        var vui = r.Vui;
        Rational sar = new(0, 1);
        if (vui.VuiAspectRatioInfoPresentFlag != 0)
        {
            int idc = vui.VuiAspectRatioIdc;
            if (idc < Hevc.HevcParamSets.PixelAspect.Length) sar = new(Hevc.HevcParamSets.PixelAspect[idc].Item1, Hevc.HevcParamSets.PixelAspect[idc].Item2);
            else if (idc == 255) sar = new(vui.VuiSarWidth, vui.VuiSarHeight);
        }
        par.SampleAspectRatio = sar;
        (par.ColorPrimaries, par.ColorTransfer, par.ColorSpace, par.ColorRange) = (2, 2, 2, ColorRange.Mpeg);
        if (vui.VuiColourDescriptionPresentFlag == 0) return;
        par.ColorPrimaries = vui.VuiColourPrimaries is >= 1 and <= 12 and not 3 or 22 ? vui.VuiColourPrimaries : 2;
        par.ColorTransfer = vui.VuiTransferCharacteristics is >= 1 and <= 18 and not 3 ? vui.VuiTransferCharacteristics : 2;
        par.ColorSpace = vui.VuiMatrixCoeffs is <= 17 and not 3 ? vui.VuiMatrixCoeffs : 2;
        par.ColorRange = vui.VuiFullRangeFlag != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
    }
}

internal sealed class VvcHeaderReader : HeaderReader
{
    private readonly VvcPacket _packet = new(new()) { HeadersOnly = true };
    private readonly bool _isNalff;
    private readonly int _nalLengthSize;

    public VvcHeaderReader(CodecParameters par, CodecOptions options) : base(par, options)
    {
        var extra = Par.ExtraData;
        if (extra.Length == 0) return;
        _isNalff = extra[0] != 0;
        if (!(_isNalff ? _packet.SplitVvcc(extra, out _nalLengthSize) : _packet.Split(extra, false, 0))) throw SharpFFException.InvalidData("VVC extradata");
        _packet.Parse();
    }

    protected override void Decode(Packet packet)
    {
        if (!_packet.Split(packet.Data, _isNalff, _nalLengthSize)) throw SharpFFException.InvalidData("Error splitting the input into NAL units");
        _packet.Parse();
        for (int i = 0; i < _packet.Count; i++)
        {
            if (_packet.Units[i].Slice is not { } slice) continue;
            var (sps, pps) = (slice.Sps, slice.Pps);
            int depth = sps.SpsBitdepthMinus8 + 8, c = sps.SpsChromaFormatIdc;
            if (depth is not (8 or 10 or 12 or 14 or 16)) return;
            Par.PixelFormat = VvcStreamInfo.PixelFormatOf(c, depth);
            Par.Width = pps.PpsPicWidthInLumaSamples - (pps.PpsConfWinLeftOffset + pps.PpsConfWinRightOffset << (c is 1 or 2 ? 1 : 0));
            Par.Height = pps.PpsPicHeightInLumaSamples - (pps.PpsConfWinTopOffset + pps.PpsConfWinBottomOffset << (c == 1 ? 1 : 0));
            Par.VideoDelay = sps.SpsDpbParams.DpbMaxNumReorderPics[sps.SpsMaxSublayersMinus1] != 0 ? 1 : 0;
            VvcStreamInfo.ExportVui(Par, sps);
            return;
        }
    }

    protected override void Dispose(bool disposing)
    {
        _packet.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class Vp9HeaderReader : HeaderReader
{
    public Vp9HeaderReader(CodecParameters par, CodecOptions options) : base(par, options) => Par.PixelFormat = PixelFormat.None;

    protected override void Decode(Packet packet)
    {
        var b = new BitReader(packet.PaddedData, packet.Size);
        if (b.Read(2) != 2) throw SharpFFException.InvalidData("Invalid frame marker");
        int profile = (int)b.Read(1);
        profile |= (int)b.Read(1) << 1;
        if (profile == 3 && b.ReadBit()) throw SharpFFException.InvalidData("Profile 4 is not yet supported");
        Par.Profile = profile;
        if (b.ReadBit()) return; // shows a picture again
        bool key = !b.ReadBit(), invisible = !b.ReadBit(), resilient = b.ReadBit();
        if (!key)
        {
            if (!invisible || !b.ReadBit()) return; // the size is relative to other pictures
            if (!resilient) b.Skip(2);
        }
        if (b.Read(24) != 0x498342) throw SharpFFException.InvalidData("Invalid sync code");
        var c = key || profile >= 1 ? Vp9ColorConfig.Read(ref b, profile) : new() { Format = PixelFormat.Yuv420p, ColorSpace = 5, ColorRange = 1 };
        if (!key) b.Skip(8);
        (Par.Width, Par.Height) = ((int)b.Read(16) + 1, (int)b.Read(16) + 1);
        (Par.PixelFormat, Par.ColorSpace, Par.ColorRange) = (c.Format, c.ColorSpace, (ColorRange)c.ColorRange);
        CountFrame();
    }
}

/// <summary>
/// AAC with ADTS headers, in LATM or with a configuration. Not read: SBR and parametric stereo that only the coded frames tell.
/// </summary>
internal sealed class AacHeaderReader : HeaderReader
{
    private bool _known;

    public AacHeaderReader(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Par.SampleFormat = par.SampleFormat = SampleFormat.FltP;
        if (Par.ExtraData.Length == 0) return;
        if (!Mpeg4AudioConfig.TryParse(Par.ExtraData, true, out var c)) throw SharpFFException.InvalidData("invalid AudioSpecificConfig");
        Export(c, LayoutOf(Par.ExtraData, 0, c, out _));
    }

    /// <summary>A general audio configuration can describe its channels with a program configuration element.</summary>
    /// <param name="end">The position after the configuration.</param>
    private static ChannelLayout? LayoutOf(ReadOnlySpan<byte> data, int start, in Mpeg4AudioConfig c, out int end)
    {
        end = start + c.SpecificOffset;
        if (c.ObjectType is not (AudioObjectType.AacMain or AudioObjectType.AacLc or AudioObjectType.AacSsr or AudioObjectType.AacLtp or AudioObjectType.ErAacLc or AudioObjectType.ErAacLd))
            return LayoutOf(c.ChannelConfig);
        var br = new BitReader(data);
        br.Skip(end + 1);
        if (br.ReadBit()) br.Skip(14); // coreCoderDelay
        bool extension = br.ReadBit();
        ChannelLayout? layout;
        if (c.ChannelConfig != 0) layout = LayoutOf(c.ChannelConfig);
        else
        {
            br.Skip(4); // element_instance_tag
            layout = ReadLayout(c, ref br, start);
        }
        if (extension) br.Skip(1); // extensionFlag3
        end = br.Position;
        return layout;
    }

    private static ChannelLayout? ReadLayout(in Mpeg4AudioConfig c, ref BitReader br, int alignReference)
    {
        Span<LayoutTag> map = new LayoutTag[AacCommon.MaxElementId];
        map = map[..AacLayout.ReadProgramConfig(c, map, ref br, alignReference)];
        ulong mask = AacLayout.Sniff(map);
        return mask != 0 ? ChannelLayout.FromMask(mask) : ChannelLayout.Unspecified(AacLayout.CountChannels(map));
    }

    private void Export(in Mpeg4AudioConfig c, ChannelLayout? layout)
    {
        bool sbr = c.Sbr == 1, doubled = sbr && c.ExtSampleRate > c.SampleRate;
        Par.Profile = c.Ps == 1 ? 28 : sbr && c.ObjectType != AudioObjectType.ErAacEld ? 4 : (int)c.ObjectType - 1;
        int rate = doubled ? c.SampleRate << 1 : c.SampleRate; // as the decoder, not the rate of the extension
        if (rate > 0) Par.SampleRate = rate;
        // HE-AAC in one channel can have parametric stereo
        if (layout is { Channels: 1 } && (c.Ps == 1 || sbr && c.Ps == -1)) layout = layout == ChannelLayout.Mono ? ChannelLayout.Stereo : ChannelLayout.Unspecified(2);
        if (layout is { Channels: > 0 } l) Par.ChannelLayout = l;
        int samples = c.FrameLength == 0 ? 1024 : c.FrameLength, preroll = c.ObjectType == AudioObjectType.ErAacEld ? samples * (sbr ? 4 : 3) : samples * (sbr ? 2 : 1);
        Par.SeekPreroll = Math.Max(Par.SeekPreroll, preroll << (doubled ? 1 : 0));
        _known = true;
    }

    private static ChannelLayout? LayoutOf(int config) => config switch
    {
        1 => ChannelLayout.FromMask(0x4), 2 => ChannelLayout.FromMask(0x3), 3 => ChannelLayout.FromMask(0x7), 4 => ChannelLayout.FromMask(0x107),
        5 => ChannelLayout.FromMask(0x37), 6 => ChannelLayout.FromMask(0x3F), 7 or 12 => ChannelLayout.FromMask(0x63F), 11 => ChannelLayout.FromMask(0x70F),
        14 => ChannelLayout.FromMask(0x503F), _ => null,
    };

    protected override void Decode(Packet packet)
    {
        if (Par.CodecId == CodecId.Aac_latm) ReadLatm(packet);
        else if (AdtsHeader.TryParse(packet.Data, out var h))
        {
            Mpeg4AudioConfig c = new() { ObjectType = h.ObjectType, SampleRate = h.SampleRate, SamplingIndex = h.SamplingIndex, ChannelConfig = h.ChannelConfig };
            var layout = LayoutOf(h.ChannelConfig);
            int start = (h.HasCrc ? 9 : 7) * 8;
            if (h.ChannelConfig == 0 && packet.Size * 8 > start)
            {   // the frame starts with a program configuration element
                var br = new BitReader(packet.PaddedData, packet.Size);
                br.Skip(start);
                if (br.Read(3) == (int)ElementType.Pce)
                {
                    br.Skip(4);
                    layout = ReadLayout(c, ref br, start);
                }
            }
            Export(c, layout);
            Par.FrameSize = 1024;
        }
        if (_known) CountFrame();
    }

    /// <summary>The configuration in a LOAS frame with a StreamMuxConfig (latm_decode_frame), for the object types without a longer one.</summary>
    private void ReadLatm(Packet packet)
    {
        var br = new BitReader(packet.PaddedData, packet.Size);
        if (br.Read(11) != 0x2b7) throw SharpFFException.InvalidData("no LOAS sync word");
        br.Skip(13);
        if (br.ReadBit()) return; // useSameStreamMux
        bool version = br.ReadBit();
        if (version && br.ReadBit()) return;
        if (version) Value(ref br);
        br.Skip(7);
        if (br.Read(7) != 0) return; // several programs or layers
        if (version) Value(ref br);
        var copy = br;
        int start = br.Position;
        Mpeg4AudioConfig c = default;
        if (c.Read(ref copy, false) < 0 || c.ObjectType is not (AudioObjectType.AacMain or AudioObjectType.AacLc or AudioObjectType.AacLtp)) return;
        Export(c, LayoutOf(packet.Data, start, c, out int end));
        int bits = end - start;
        var config = new byte[(bits + 7) / 8];
        for (int i = 0; i < config.Length; i++, bits -= 8) config[i] = bits >= 8 ? (byte)br.Read(8) : (byte)(br.Read(bits) << (8 - bits));
        Par.FrameSize = c.FrameLength << (c.Sbr == 1 && c.ExtSampleRate > c.SampleRate ? 1 : 0);
        Par.ExtraData = config;

        static void Value(ref BitReader br) => br.Skip(((int)br.Read(2) + 1) * 8);
    }
}

internal sealed class Ac3HeaderReader(CodecParameters par, CodecOptions options) : HeaderReader(par, options)
{
    protected override void Decode(Packet packet)
    {
        var data = packet.Data;
        int sync = Ac3Header.FindSyncWord(data, data.Length);
        if (sync < 0 || !Ac3Header.TryParse(data[sync..], out var h)) throw SharpFFException.InvalidData("invalid AC-3 header");
        data = data[sync..];
        Par.SampleFormat = SampleFormat.FltP;
        Par.SampleRate = h.SampleRate;
        Par.AudioServiceType = h.BitstreamMode == 7 && h.Channels > 1 ? 8 : h.BitstreamMode;
        ulong layout = h.ChannelLayout;
        int rate = h.BitRate, atmos = h.ExtensionTypeA;
        if (data.Length > h.FrameSize && Ac3Header.TryParse(data[h.FrameSize..], out var d) && d.FrameType == Eac3FrameType.Dependent && d.NumBlocks == h.NumBlocks && d.SampleRate == h.SampleRate)
        {
            for (int i = 0; i < 16; i++)
                if ((d.ChannelMap & 1 << (15 - i)) != 0) layout |= Ac3Tables.ChannelMapLocations[2 * i + 1];
            rate += d.BitRate;
            atmos = d.ExtensionTypeA;
        }
        Par.BitRate = rate;
        Par.Profile = atmos == 1 ? 30 : -99; // AV_PROFILE_EAC3_DDP_ATMOS
        Par.ChannelLayout = ChannelLayout.FromMask(layout);
        CountFrame();
    }
}

internal sealed class DcaHeaderReader(CodecParameters par, CodecOptions options) : HeaderReader(par, options)
{
    private readonly DcaExss _exss = new();

    protected override void Decode(Packet packet)
    {
        var parser = new DcaParser(); // a new one keeps no profile of an earlier frame
        parser.ParseComplete(packet.Data);
        if (parser.Par is not { SampleRate: > 0 } p) throw SharpFFException.InvalidData("invalid DTS header");
        (Par.SampleRate, Par.Profile) = (p.SampleRate, p.Profile);
        var data = packet.Data;
        int channels = 0, bits = 24, mask = 0;
        if (DcaCoreHeader.TryParse(data, out var h))
        {
            mask = h.SpeakerMask;
            int size = MathUtil.Align(h.FrameSize, 4);
            if (h.ExtAudioPresent && h.ExtAudioType == 0) mask |= 1 << DcaConst.Cs;
            if (h.ExtAudioPresent && h.ExtAudioType == 6 && DcaSpeakers.XxchMask(DcaSpeakers.FindXxch(data[..Math.Min(h.FrameSize, data.Length)]), mask) is not 0 and var all) mask = all;
            data = data.Length > size ? data[size..] : default;
            if (h.PcmrCode < 2) bits = 16;
        }
        if (p.Profile >= DcaConst.ProfileHra)
            try
            {
                _exss.Parse(data, data.Length);
                ref var a = ref _exss.A;
                channels = a.ChannelsTotal;
                if ((a.ExtensionMask & DcaConst.ExssXll) != 0)
                {
                    if (DcaSpeakers.XllMask(data.Slice(a.XllOffset, a.XllSize), a.OneToOneMap, out int storage) is not 0 and var xll) mask = xll;
                    if (storage != 0) bits = storage == 16 ? 16 : 24;
                }
                else if ((a.ExtensionMask & DcaConst.ExssXxch) != 0 && DcaSpeakers.XxchMask(data.Slice(a.XxchOffset, a.XxchSize), h.SpeakerMask) is not 0 and var xxch) mask = xxch;
            }
            catch (SharpFFException) { }
        if (mask != 0)
        {
            Span<int> remap = stackalloc int[32];
            Par.ChannelLayout = DcaDsp.SetChannelLayout(remap, mask, false);
        }
        else if (channels > Par.ChannelLayout.Channels)
            Par.ChannelLayout = channels switch
            {
                1 => ChannelLayout.Mono, 2 => ChannelLayout.Stereo, 6 => ChannelLayout.FromMask(0x60F), 7 => ChannelLayout.FromMask(0x70F), 8 => ChannelLayout.FromMask(0x63F),
                _ => Par.ChannelLayout,
            };
        bool lossless = p.Profile == DcaConst.ProfileMa;
        Par.SampleFormat = lossless ? bits == 16 ? SampleFormat.S16P : SampleFormat.S32P : SampleFormat.FltP;
        if (lossless) Par.BitsPerRawSample = bits;
        Par.BitRate = p.Profile is DcaConst.ProfileDts or DcaConst.ProfileEs or DcaConst.Profile9624 && h.SampleRate > 0 && DcaTables.DcaBitRates[h.BrCode] is > 3 and var rate ? rate : 0;
        CountFrame();
    }
}
