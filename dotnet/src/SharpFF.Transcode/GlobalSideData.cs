// Port of the side data map of libavcodec/utils.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

internal static class GlobalSideData
{
    /// <summary>ff_sd_global_map.</summary>
    public static readonly (int Packet, int Frame)[] FrameTypes =
    [
        (PacketSideDataType.Replaygain, 5), (PacketSideDataType.Displaymatrix, DisplayMatrix.FrameSideDataType), (PacketSideDataType.Spherical, 13), (PacketSideDataType.Stereo3d, 2),
        (PacketSideDataType.AudioServiceType, 10), (PacketSideDataType.MasteringDisplayMetadata, 11), (PacketSideDataType.ContentLightLevel, 14),
        (PacketSideDataType.IccProfile, 15), (PacketSideDataType.AmbientViewingEnvironment, 26), (PacketSideDataType.ReferenceDisplays3d, 30), (PacketSideDataType.Exif, 31),
        (PacketSideDataType.GainMapParams, GainMapParams.FrameSideDataType),
    ];
}
