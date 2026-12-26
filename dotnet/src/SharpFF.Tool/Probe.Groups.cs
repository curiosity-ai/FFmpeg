// Port of the printing of stream groups of fftools/ffprobe.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Transcode;
using SharpFF.Util;

namespace SharpFF.Tool;

internal sealed partial class Probe
{
    private static string GroupName(StreamGroupType type) => type switch
    {
        StreamGroupType.TrackReference => "Track Reference",
        StreamGroupType.Lcevc => "LCEVC (Split video and enhancement)",
        StreamGroupType.DolbyVision => "Dolby Vision (Split base and enhancement layer)",
        StreamGroupType.TileGrid => "Tile Grid",
        StreamGroupType.Alpha => "Alpha (Split color and alpha channels)",
        StreamGroupType.GainMap => "Gain Map (Split base rendition and gain map)",
        StreamGroupType.IamfAudioElement => "IAMF Audio Element",
        _ => "IAMF Mix Presentation",
    };

    private void ShowGroup(StreamGroup g, int index, bool nested)
    {
        _t.Begin(nested ? SectionId.StreamGroupStreamGroup : SectionId.StreamGroup);
        _t.Int("index", index);
        if ((_d.Flags & DemuxerFlags.ShowIds) != 0) _t.Str("id", $"0x{g.Id:x}"); else _t.Opt("id", "N/A");
        _t.Int("nb_streams", g.StreamIndexes.Count);
        _t.Str("type", GroupName(g.Type));
        if (nested)
        {
            _t.End();
            return;
        }
        if (_show[(int)SectionId.StreamGroupComponents]) ShowComponents(g);
        if (_show[(int)SectionId.StreamGroupDisposition])
        {
            _t.Begin(SectionId.StreamGroupDisposition);
            for (int i = 0; i < 32; i++) if (ProbeTables.DispositionBit(i) is { } name) _t.Int(name, ((uint)g.Disposition >> i & 1) != 0);
            _t.End();
        }
        if (_show[(int)SectionId.StreamGroupTags]) ShowTags(g.Metadata, SectionId.StreamGroupTags);
        var (width, height) = g.Type switch { StreamGroupType.TileGrid => (g.Grid!.Width, g.Grid.Height), StreamGroupType.GainMap => (g.Width, g.Height), _ => (0, 0) };
        ShowSideData(g.SideData, SectionId.StreamGroupSideDataList, SectionId.StreamGroupSideData, width, height);
        _t.Begin(SectionId.StreamGroupStreamGroups);
        for (int i = 0; i < g.StreamIndexes.Count; i++) if (g.Children.TryGetValue(i, out var c)) ShowGroup(c, _d.StreamGroups.IndexOf(c), true);
        _t.End();
        _t.Begin(SectionId.StreamGroupStreams);
        foreach (int i in g.StreamIndexes) if ((uint)i < (uint)_streams.Count && _streams[i].Selected) ShowStream(_streams[i], s_group);
        _t.End();
        _t.End();
    }

    private void ShowComponents(StreamGroup g)
    {
        _t.Begin(SectionId.StreamGroupComponents);
        switch (g.Type)
        {
            case StreamGroupType.TileGrid when g.Grid is { } t:
                _t.Begin(SectionId.StreamGroupComponent, GroupName(g.Type));
                _t.Int("nb_tiles", t.Tiles.Length);
                _t.Int("coded_width", t.CodedWidth);
                _t.Int("coded_height", t.CodedHeight);
                _t.Int("horizontal_offset", t.HorizontalOffset);
                _t.Int("vertical_offset", t.VerticalOffset);
                _t.Int("width", t.Width);
                _t.Int("height", t.Height);
                _t.Begin(SectionId.StreamGroupSubcomponents);
                foreach (var (i, x, y) in t.Tiles)
                {
                    _t.Begin(SectionId.StreamGroupSubcomponent, "tile_offset");
                    _t.Int("stream_index", i);
                    _t.Int("tile_horizontal_offset", x);
                    _t.Int("tile_vertical_offset", y);
                    _t.End();
                }
                _t.End();
                _t.End();
                break;
            case StreamGroupType.IamfAudioElement when g.Element is { } e: ShowAudioElement(e); break;
            case StreamGroupType.IamfMixPresentation when g.Mix is { } m: ShowMix(m); break;
            case StreamGroupType.Lcevc or StreamGroupType.DolbyVision or StreamGroupType.GainMap:
                _t.Begin(SectionId.StreamGroupComponent, GroupName(g.Type));
                _t.Int("el_index", g.EnhancementIndex);
                _t.Int("width", g.Width);
                _t.Int("height", g.Height);
                _t.End();
                break;
        }
        _t.End();
    }

    /// <summary>print_gain_map_params and that part of print_pkt_side_data. The components are in the first subsection.</summary>
    private void ShowGainMap(GainMapParams p, SectionId section, bool frame)
    {
        _t.Int("version", p.Version);
        _t.Int("use_base_color_space", p.UseBaseColorSpace);
        _t.Ratio("base_hdr_headroom", p.BaseHeadroom, '/');
        _t.Ratio("alternate_hdr_headroom", p.AlternateHeadroom, '/');
        if (!frame) _t.Int("nb_channels", p.ChannelCount);
        if (p.ChannelCount is not (1 or 3)) return;
        var list = ProbeSection.All[(int)section].Children[^1];
        _t.Begin(list);
        for (int c = 0; c < p.ChannelCount; c++)
        {
            _t.Begin(ProbeSection.All[(int)list].Children[0], !frame ? "Gain Map Channel" : p.ChannelCount == 1 ? "RGB" : "RGB".Substring(c, 1));
            var q = p.Channels.AsSpan(5 * c, 5);
            _t.Ratio("gain_map_min", q[0], '/');
            _t.Ratio("gain_map_max", q[1], '/');
            _t.Ratio("gamma", q[2], '/');
            _t.Ratio("base_offset", q[3], '/');
            _t.Ratio("alternate_offset", q[4], '/');
            _t.End();
        }
        _t.End();
    }
}
