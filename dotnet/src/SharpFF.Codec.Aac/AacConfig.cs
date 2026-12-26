// Port of the configuration parts of libavcodec/aac/aacdec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal sealed partial class AacDecoder
{
    private ref ChannelElement? Che(ElementType type, int id) => ref _che[(int)type * AacCommon.MaxElementId + id];
    private ref ChannelElement? TagChe(ElementType type, int id) => ref _tagChe[(int)type * AacCommon.MaxElementId + id];

    /// <summary>push_output_configuration: saves the current configuration if it has been locked.</summary>
    private bool PushConfig()
    {
        bool pushed = _oc.Status == ConfigStatus.Locked || _savedOc.Status == ConfigStatus.None;
        if (pushed) _savedOc.CopyFrom(_oc);
        _oc.Status = ConfigStatus.None;
        return pushed;
    }

    /// <summary>pop_output_configuration: restores the previous configuration if the current one is unlocked.</summary>
    private void PopConfig()
    {
        if (_oc.Status == ConfigStatus.Locked || _savedOc.Status == ConfigStatus.None) return;
        _oc.CopyFrom(_savedOc);
        try { ConfigureOutput(_oc.Tags, _oc.Status); }
        catch (SharpFFException) { }
    }

    /// <summary>ff_aac_output_configure: configures the output channel order for a program configuration.</summary>
    private void ConfigureOutput(ReadOnlySpan<LayoutTag> layoutMap, ConfigStatus status)
    {
        if (!(layoutMap.Length == _oc.TagCount && layoutMap.Overlaps(_oc.Map)))
        {
            layoutMap.CopyTo(_oc.Map);
            _oc.TagCount = layoutMap.Length;
        }
        Span<LayoutTag> map = stackalloc LayoutTag[layoutMap.Length];
        layoutMap.CopyTo(map);
        Span<byte> idMap = stackalloc byte[4 * AacCommon.MaxElementId], counts = stackalloc byte[4];
        idMap.Clear();
        counts.Clear();
        foreach (var t in map)
        {
            byte id = counts[(int)t.Type]++;
            if (id >= AacCommon.MaxElementId) throw SharpFFException.NotSupported("Too large remapped id");
            idMap[(int)t.Type * AacCommon.MaxElementId + t.Id] = id;
        }
        // Try to derive a channel order, otherwise output the channels in the order the PCE declared them.
        ulong layout = _codedOrder ? 0 : AacLayout.Sniff(map);
        int channels = 0;
        foreach (var t in map)
        {
            int id = idMap[(int)t.Type * AacCommon.MaxElementId + t.Id];
            ConfigureElement(t.Position, t.Type, id, ref channels);
            TagChe(t.Type, t.Id) = Che(t.Type, id);
        }
        if (_oc.M4.Ps == 1 && channels == 2) layout = layout == 4 ? 3u : 0; // FC becomes FL + FR
        var l = layout != 0 ? ChannelLayout.FromMask(layout) : ChannelLayout.Unspecified(channels);
        _oc.Layout = Par.ChannelLayout = l;
        _oc.Status = status;
    }

    /// <summary>che_configure: allocates or frees an element depending on whether it is in the current program.</summary>
    private void ConfigureElement(ChannelPosition position, ElementType type, int id, ref int channels)
    {
        if (channels >= AacCommon.MaxChannels) throw SharpFFException.InvalidData("Too many channels");
        ref var che = ref Che(type, id);
        if (position != ChannelPosition.Off)
        {
            che ??= new(type);
            if (type == ElementType.Cce) return;
            bool two = type == ElementType.Cpe || type == ElementType.Sce && _oc.M4.Ps == 1;
            if (channels >= AacCommon.MaxChannels - (two ? 1 : 0)) throw SharpFFException.InvalidData("Too many channels");
            _outputs[channels++] = che.Ch0;
            if (two) _outputs[channels++] = che.Ch1;
            return;
        }
        if (che is not null)
            foreach (ref var t in _tagChe.AsSpan())
                if (t == che) t = null;
        che = null;
        Array.Clear(_outputs);
    }

    /// <summary>ff_aac_get_che.</summary>
    private ChannelElement? GetElement(ElementType type, int id)
    {
        // For PCE based channel configurations map the channels solely based on tags.
        if (_oc.M4.ChannelConfig == 0) return TagChe(type, id);
        if (_tagsMapped == 0 && type == ElementType.Cpe && _oc.M4.ChannelConfig == 1)
        {   // allow single CPE stereo files to be signalled with mono configuration
            PushConfig();
            Span<LayoutTag> map = stackalloc LayoutTag[16];
            int tags = AacLayout.DefaultConfig(map, 2, _strict);
            ConfigureOutput(map[..tags], ConfigStatus.TrialFrame);
            _oc.M4.ChannelConfig = 2;
            _oc.M4.Ps = 0;
        }
        if (_tagsMapped == 0 && type == ElementType.Sce && _oc.M4.ChannelConfig == 2)
        {   // and vice versa
            PushConfig();
            ConfigureOutput([new(ElementType.Sce, 0, ChannelPosition.Front), new(ElementType.Sce, 1, ChannelPosition.Front)], ConfigStatus.TrialFrame);
            if (_oc.M4.Sbr != 0) _oc.M4.Ps = -1;
        }

        // For indexed channel configurations map the channels solely based on position.
        int config = _oc.M4.ChannelConfig, mapped = _tagsMapped, last = AacTables.TagsPerConfig[config] - 1;
        if (config == 14 && mapped > 2 && (type == ElementType.Cpe && id < 3 || type == ElementType.Lfe && id < 1)) return Map(type, id);
        if (config is 13 or 14 && mapped > 3 && (type == ElementType.Cpe && id < 8 || type == ElementType.Sce && id < 6 || type == ElementType.Lfe && id < 2)) return Map(type, id);
        if (config is 7 or >= 12 && mapped == 3 && type == ElementType.Cpe) return Map(ElementType.Cpe, 2);
        if (config is 7 or >= 11 && mapped == 3 && type == ElementType.Sce) return Map(ElementType.Sce, 1);
        bool single = type is ElementType.Lfe or ElementType.Sce;
        if (config >= 6 && mapped == last && single)
        {   // some streams incorrectly code 5.1 audio as SCE[0] CPE[0] CPE[1] SCE[1]: map the last element to LFE[0]
            WarnRemap(type != ElementType.Lfe || id != 0, type, id, "LFE[0]");
            return Map(ElementType.Lfe, 0);
        }
        if (config >= 5 && mapped == 2 && type == ElementType.Cpe) return Map(ElementType.Cpe, 1);
        if (config >= 4)
        {
            // some streams incorrectly code 4.0 audio as SCE[0] CPE[0] LFE[0]
            if (mapped == last && single)
            {
                WarnRemap(type != ElementType.Sce || id != 1, type, id, "SCE[1]");
                return Map(ElementType.Sce, 1);
            }
            if (mapped == 2 && config == 4 && type == ElementType.Sce) return Map(ElementType.Sce, 1);
        }
        if (config >= 2)
        {
            if (mapped == (config != 2 ? 1 : 0) && type == ElementType.Cpe) return Map(ElementType.Cpe, 0);
            if (mapped == 1 && config == 2 && type == ElementType.Sce) return Map(ElementType.Sce, 1);
        }
        return config >= 1 && mapped == 0 && type == ElementType.Sce ? Map(ElementType.Sce, 0) : null;

        ChannelElement? Map(ElementType t, int i)
        {
            _tagsMapped++;
            return TagChe(type, id) = Che(t, i);
        }
    }

    private void WarnRemap(bool unexpected, ElementType type, int id, string target)
    {
        if (_warnedRemap || !unexpected) return;
        _warnedRemap = true;
        Log.Warn($"This stream seems to incorrectly report its last channel as {type}[{id}], mapping to {target}");
    }

    private static void ReadChannelMap(scoped Span<LayoutTag> map, ChannelPosition position, ref BitReader br)
    {
        foreach (ref var t in map)
        {
            var type = ElementType.Lfe;
            if (position == ChannelPosition.Coupling)
            {
                br.Skip(1);
                type = ElementType.Cce;
            }
            else if (position != ChannelPosition.Lfe) type = (ElementType)br.ReadBit1();
            t = new(type, (byte)br.Read(4), position);
        }
    }

    /// <summary>decode_pce: program configuration element; returns the number of tags.</summary>
    private static int ReadProgramConfig(in Mpeg4AudioConfig m4, scoped Span<LayoutTag> map, ref BitReader br, int alignReference)
    {
        br.Skip(2); // object type
        int index = (int)br.Read(4);
        if (m4.SamplingIndex != index) Log.Warn($"Sample rate index ({index}) in program config element does not match the sample rate index ({m4.SamplingIndex}) configured by the container.");
        int front = (int)br.Read(4), side = (int)br.Read(4), back = (int)br.Read(4), lfe = (int)br.Read(2), assoc = (int)br.Read(3), cc = (int)br.Read(4);
        if (br.ReadBit()) br.Skip(4); // mono_mixdown_tag
        if (br.ReadBit()) br.Skip(4); // stereo_mixdown_tag
        if (br.ReadBit()) br.Skip(3); // mixdown_coeff_index and pseudo_surround
        if (br.BitsLeft < 5 * (front + side + back + cc) + 4 * (lfe + assoc + cc)) throw Overread();
        int tags = 0;
        Add(map, ref br, front, ChannelPosition.Front);
        Add(map, ref br, side, ChannelPosition.Side);
        Add(map, ref br, back, ChannelPosition.Back);
        Add(map, ref br, lfe, ChannelPosition.Lfe);
        br.Skip(4 * assoc);
        Add(map, ref br, cc, ChannelPosition.Coupling);
        br.Skip(alignReference - br.Position & 7);

        int comment = (int)br.Read(8) * 8;
        if (br.BitsLeft < comment) throw Overread();
        int heights = front + side + back;
        if (comment >= 16 + heights * 2 && br.Peek(8) == 0xAC)
        {   // height extension: 0 = base, 1 = top, 2 = bottom
            br.Skip(8);
            Span<byte> height = stackalloc byte[heights];
            bool invalid = false;
            foreach (ref byte h in height)
            {
                h = (byte)br.Read(2);
                invalid |= h > 2;
            }
            if (!invalid)
            {
                Span<LayoutTag> old = stackalloc LayoutTag[tags];
                map[..tags].CopyTo(old);
                int n = 0;
                for (int layer = 0; layer < 3; layer++)
                {
                    for (int i = 0; i < heights; i++)
                        if (height[i] == layer) map[n++] = old[i];
                    if (layer != 0) continue;
                    // LFE and CC elements belong to the base layer
                    for (int i = heights; i < tags; i++) map[n++] = old[i];
                }
            }
            comment -= 8 + heights * 2;
        }
        br.Skip(comment);
        return tags;

        void Add(scoped Span<LayoutTag> map, ref BitReader br, int count, ChannelPosition position)
        {
            ReadChannelMap(map.Slice(tags, count), position, ref br);
            tags += count;
        }
    }

    private static SharpFFException Overread() => SharpFFException.InvalidData("Input buffer exhausted before END element found");

    /// <summary>decode_audio_specific_config_gb. With live = false only oc is filled (validation of a new configuration).</summary>
    private void DecodeSpecificConfig(bool live, OutputConfiguration oc, ref BitReader br, int alignReference, bool syncExtension)
    {
        ref var m4 = ref oc.M4;
        var backup = m4;
        var probe = br;
        int bits = m4.Read(ref probe, syncExtension);
        if (bits < 0 || m4.SamplingIndex > 12 || m4.ObjectType == AudioObjectType.ErAacLd && (m4.SamplingIndex is < 3 or > 7))
        {
            m4 = backup;
            throw SharpFFException.InvalidData("invalid AudioSpecificConfig");
        }
        br.Skip(bits);
        Span<LayoutTag> map = stackalloc LayoutTag[AacCommon.MaxElementId];
        int tags;
        switch (m4.ObjectType)
        {
            case AudioObjectType.AacMain or AudioObjectType.AacLc or AudioObjectType.AacSsr or AudioObjectType.AacLtp or AudioObjectType.ErAacLc or AudioObjectType.ErAacLd:
                m4.FrameLengthShort = br.ReadBit();
                if (br.ReadBit()) br.Skip(14); // dependsOnCoreCoder: coreCoderDelay
                bool extension = br.ReadBit();
                if (m4.ChannelConfig == 0)
                {
                    br.Skip(4); // element_instance_tag
                    tags = ReadProgramConfig(m4, map, ref br, alignReference);
                }
                else if ((tags = AacLayout.DefaultConfig(map, m4.ChannelConfig, _strict)) < 0) throw SharpFFException.InvalidData("invalid default channel configuration");
                map = map[..tags];
                if (!live)
                {
                    map.CopyTo(oc.Map);
                    oc.TagCount = tags;
                }
                if (AacLayout.CountChannels(map) > 1) m4.Ps = 0;
                else if (m4.Sbr == 1 && m4.Ps == -1) m4.Ps = 1;
                if (live) ConfigureOutput(map, ConfigStatus.GlobalHeader);
                bool resilient = m4.ObjectType is AudioObjectType.ErAacLc or AudioObjectType.ErAacLd;
                if (extension)
                {
                    if (resilient && br.Read(3) != 0) throw SharpFFException.NotSupported("AAC data resilience");
                    br.Skip(1); // extensionFlag3
                }
                if (resilient && br.Read(2) != 0) throw SharpFFException.NotSupported("AAC error protection");
                break;
            case AudioObjectType.ErAacEld:
                m4.Ps = m4.Sbr = 0;
                m4.FrameLengthShort = br.ReadBit();
                if (br.Read(3) != 0) throw SharpFFException.NotSupported("AAC data resilience");
                if (br.ReadBit()) throw SharpFFException.NotSupported("Low Delay SBR");
                while (br.Read(4) != 0)
                {
                    int len = (int)br.Read(4);
                    if (len == 15) len += (int)br.Read(8);
                    if (len == 15 + 255) len += (int)br.Read(16);
                    if (br.BitsLeft < len * 8 + 4) throw Overread();
                    br.Skip(8 * len);
                }
                if ((tags = AacLayout.DefaultConfig(map, m4.ChannelConfig, _strict)) < 0) throw SharpFFException.InvalidData("invalid default channel configuration");
                if (live) ConfigureOutput(map[..tags], ConfigStatus.GlobalHeader);
                if (br.Read(2) != 0) throw SharpFFException.NotSupported("AAC error protection");
                break;
            case AudioObjectType.Usac when live:
                ReadUsacConfig(oc, ref br);
                break;
            default:
                throw SharpFFException.NotSupported($"Audio object type {m4.ObjectType}");
        }
    }
}
