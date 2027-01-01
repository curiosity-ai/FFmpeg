// Port of the parts of libavcodec/hevc/hevcdec.c that find the stream parameters (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Hevc;

/// <summary>What parameter sets and SEI messages say about the stream.</summary>
internal static class HevcStreamInfo
{
    /// <summary>export_stream_params.</summary>
    public static void Export(CodecParameters par, HevcSps sps)
    {
        par.PixelFormat = sps.PixFmt;
        (par.Width, par.Height) = (sps.DisplayWidth, sps.DisplayHeight);
        par.VideoDelay = sps.TemporalLayer[sps.MaxSubLayers - 1].NumReorderPics;
        (par.Profile, par.Level) = (sps.ProfileIdc, sps.LevelIdc);
        par.SampleAspectRatio = LosslessVideo.Ffv1Decoder.CheckSar(par.Width, par.Height, sps.Sar) ? sps.Sar : new(0, 1);
        par.ColorRange = sps.VideoSignalTypePresent && sps.FullRange ? ColorRange.Jpeg : ColorRange.Mpeg;
        (par.ColorPrimaries, par.ColorTransfer, par.ColorSpace) =
            sps.ColourDescriptionPresent ? (sps.ColourPrimaries, sps.Transfer, sps.Matrix) : (2, 2, 2);
        par.ChromaLocation = sps.ChromaFormatIdc == 1 ? sps.ChromaLocation : 0;
        if (HevcParamSets.FrameRate(sps) is { } rate) par.FrameRate = rate;
    }

    /// <summary>map_to_alpha_format; None if there is no such format.</summary>
    public static PixelFormat AlphaFormat(PixelFormat f) => f switch
    {
        PixelFormat.Yuv420p or PixelFormat.Yuvj420p => PixelFormat.Yuva420p,
        PixelFormat.Yuv420p10le => PixelFormat.Yuva420p10le,
        PixelFormat.Yuv444p => PixelFormat.Yuva444p,
        PixelFormat.Yuv422p => PixelFormat.Yuva422p,
        PixelFormat.Yuv444p10le => PixelFormat.Yuva444p10le,
        PixelFormat.Yuv422p10le => PixelFormat.Yuva422p10le,
        PixelFormat.Yuv444p12le => PixelFormat.Yuva444p12le,
        PixelFormat.Yuv422p12le => PixelFormat.Yuva422p12le,
        _ => PixelFormat.None,
    };

    /// <summary>The start of export_stream_params_from_slice: the parameter set that a slice of the base layer uses.</summary>
    public static HevcSps? SpsOfSlice(HevcPacket packet, in HevcNal nal, HevcParamSets ps)
    {
        if (!NalUnit.IsSlice(nal.Type) || nal.LayerId != 0) return null;
        var gb = packet.Payload(nal);
        gb.Get1(); // first_slice_segment_in_pic_flag
        if (nal.Type >= NalUnit.BlaWLp) gb.Get1(); // no_output_of_prior_pics_flag
        uint id = gb.UeLong();
        return id < (uint)ps.Pps.Length ? ps.Pps[id]?.Sps : null;
    }

    public static void ExportFromSlice(CodecParameters par, HevcSps sps)
    {
        Export(par, sps);
        if (sps.Vps!.IsAlphaVideo && AlphaFormat(sps.PixFmt) is not PixelFormat.None and var alpha) par.PixelFormat = alpha;
    }

    /// <summary>export_stream_params_from_sei.</summary>
    public static void ExportSei(CodecParameters par, HevcSei sei)
    {
        if (sei.AltTransferPresent && sei.AltTransfer is >= 0 and <= 18 and not 2) par.ColorTransfer = sei.AltTransfer;
    }
}

/// <summary>
/// Reads only the headers and never gives a picture. Probing uses it for HEVC streams when the decoder is not there (it is in the package
/// SharpFF.Codec.Hevc) or blocked, so that their size and format are known and their packets can be copied into other containers.
/// </summary>
internal sealed class HevcHeaderReader : HeaderReader
{
    private readonly HevcParamSets _ps = new();
    private readonly HevcSei _sei = new();
    private readonly HevcPacket _packet = new() { HeadersOnly = true };
    private bool _isNalff;
    private int _nalLengthSize;

    public HevcHeaderReader(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Par.PixelFormat = PixelFormat.None;
        _ps.IgnoreCrop = options.IgnoreCrop;
        if (Par.ExtraData.Length == 0) return;
        if (!HevcParseUtil.DecodeExtradata(Par.ExtraData, _ps, _sei, ref _isNalff, ref _nalLengthSize, false)) throw SharpFFException.InvalidData("Invalid extradata");
        if (Array.Find(_ps.Sps, static s => s is not null) is { } sps) HevcStreamInfo.Export(Par, sps);
        HevcStreamInfo.ExportSei(Par, _sei);
    }

    protected override void Decode(Packet packet)
    {
        if (packet.GetSideData(1) is { Length: > 0 } extra) HevcParseUtil.DecodeExtradata(extra, _ps, _sei, ref _isNalff, ref _nalLengthSize, false);
        if (!_packet.Split(packet.Data, _isNalff, _nalLengthSize)) throw SharpFFException.InvalidData("Error splitting the input into NAL units");
        for (int i = 0; i < _packet.Count; i++)
        {
            ref var nal = ref _packet.Nals[i];
            switch (nal.Type)
            {
                case NalUnit.Vps: _ps.DecodeVps(_packet.Payload(nal), _packet.Raw(nal)); break;
                case NalUnit.Sps: _ps.DecodeSps(_packet.Payload(nal), _packet.Raw(nal), nal.LayerId, false); break;
                case NalUnit.Pps: _ps.DecodePps(_packet.Payload(nal), _packet.Raw(nal)); break;
                case NalUnit.SeiPrefix or NalUnit.SeiSuffix: _sei.Decode(_packet.Payload(nal), _ps, nal.Type == NalUnit.SeiPrefix); break;
                default:
                    if (HevcStreamInfo.SpsOfSlice(_packet, nal, _ps) is not { } sps) break;
                    HevcStreamInfo.ExportFromSlice(Par, sps);
                    HevcStreamInfo.ExportSei(Par, _sei);
                    return;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        _packet.Dispose();
        base.Dispose(disposing);
    }
}
