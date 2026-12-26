// Port of libavcodec/alac_data.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

internal static class Alac
{
    public const int MaxChannels = 8, ExtraDataSize = 36, FrameSize = 4096;
    public const int TypeSce = 0, TypeCpe = 1, TypeLfe = 3, TypeEnd = 7;

    /// <summary>ff_alac_channel_layout_offsets: output channel of every coded channel.</summary>
    public static readonly byte[][] ChannelOffsets =
    [
        [0], [0, 1], [2, 0, 1], [2, 0, 1, 3], [2, 0, 1, 3, 4], [2, 0, 1, 4, 5, 3], [2, 0, 1, 4, 5, 6, 3], [2, 6, 7, 0, 1, 4, 5, 3],
    ];

    /// <summary>ff_alac_ch_layouts: mono, stereo, 3.0, 4.0, 5.0(back), 5.1(back), 6.1(back), 7.1(wide back).</summary>
    public static readonly ChannelLayout[] Layouts =
    [
        ChannelLayout.FromMask(0x4), ChannelLayout.FromMask(0x3), ChannelLayout.FromMask(0x7), ChannelLayout.FromMask(0x107),
        ChannelLayout.FromMask(0x37), ChannelLayout.FromMask(0x3F), ChannelLayout.FromMask(0x13F), ChannelLayout.FromMask(0xFF),
    ];

    /// <summary>ff_alac_channel_elements.</summary>
    public static readonly byte[][] Elements =
    [
        [0], [1], [0, 1], [0, 1, 0], [0, 1, 1], [0, 1, 1, 0], [0, 1, 1, 0, 0], [0, 1, 1, 1, 0],
    ];
}
