// Port of the structural metadata resolver of libavformat/mxfdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Mov;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

public sealed partial class MxfDemuxer
{
    private static MxfTrack? Track(MediaStream st) => (MxfTrack?)st.Tag;

    private static Wrapping WrappingKind(UInt128 container)
    {
        ref readonly var ul = ref MxfTables.Find(MxfTables.PictureContainer, container);
        if (ul.Uid == 0) ul = ref MxfTables.Find(MxfTables.SoundContainer, container);
        if (ul.Uid == 0) ul = ref MxfTables.Find(MxfTables.DataContainer, container);
        if (ul.Uid == 0 || ul.WrapPos == 0) return Wrapping.Unknown;
        int val = MxfTables.At(container, ul.WrapPos);
        switch (ul.WrapType)
        {
            case 1: if (val == 2) val = 1; break; // D-10, D-11
            case 2: if (val is 3 or 4) val -= 2; break; // raw audio
            case 3: val %= 4; break; // raw video
            case 4: if (val != 2) val = 1; break; // JPEG 2000
        }
        return val == 1 ? Wrapping.Frame : val == 2 ? Wrapping.Clip : Wrapping.Unknown;
    }

    private static void AddUmid(Dictionary<string, string> d, string key, UInt128 ul, UInt128 uid) =>
        Meta.Set(d, key, string.Create(CultureInfo.InvariantCulture, $"0x{ul:X32}{uid:X32}"));

    private TimecodeComponent? ResolveTimecode(UInt128 uid) => Resolve<TimecodeComponent>(uid, SetType.TimecodeComponent)
        ?? (Resolve<PulldownComponent>(uid, SetType.PulldownComponent) is { } p ? Resolve<TimecodeComponent>(p.Input, SetType.TimecodeComponent) : null);

    private MxfPackage? ResolveSourcePackage(UInt128 ul, UInt128 uid)
    {
        if (_sourcePackages is null)
        {
            _sourcePackages = [];
            foreach (var r in _packages) if (Resolve<MxfPackage>(r, SetType.SourcePackage) is { } p) _sourcePackages.TryAdd((p.PackageUl, p.PackageUid), p);
        }
        return _sourcePackages.GetValueOrDefault((ul, uid));
    }

    private MxfDescriptor? ResolveDescriptor(UInt128 uid, int track)
    {
        if (Resolve<MxfDescriptor>(uid, SetType.Descriptor) is { } d) return d;
        if (Resolve<MxfDescriptor>(uid, SetType.MultipleDescriptor) is { } multi)
            foreach (var f in multi.Files) if (Resolve<MxfDescriptor>(f, SetType.Descriptor) is { } fd && fd.LinkedTrack == track) return fd;
        return null;
    }

    private SourceClip? ResolveSourceClip(UInt128 uid)
    {
        if (Resolve<SourceClip>(uid, SetType.SourceClip) is { } c) return c;
        if (Resolve<EssenceGroup>(uid, SetType.EssenceGroup) is not { } g) return null;
        foreach (var r in g.Components)
            if (Resolve<SourceClip>(r, SetType.SourceClip) is { } clip && ResolveSourcePackage(clip.PackageUl, clip.PackageUid) is { } p
                && Resolve<MxfDescriptor>(p.Descriptor, SetType.Descriptor) is not null) return clip;
        return null;
    }

    private void ParsePhysicalSourcePackage(MxfTrack source, MediaStream st)
    {
        foreach (var r in source.Sequence!.Components)
        {
            if (Resolve<SourceClip>(r, SetType.SourceClip) is not { } clip) continue;
            if (ResolveSourcePackage(clip.PackageUl, clip.PackageUid) is not { } p) break;
            AddUmid(st.Metadata, "reel_umid", p.PackageUl, p.PackageUid);
            if (!string.IsNullOrEmpty(p.Name)) Meta.Set(st.Metadata, "reel_name", p.Name);
            foreach (var tr in p.Tracks)
            {
                if (Resolve<MxfTrack>(tr, SetType.Track) is not { } track) continue;
                if ((track.Sequence = Resolve<MxfSequence>(track.SequenceRef, SetType.Sequence)) is null) continue;
                if (track.EditRate.Num <= 0 || track.EditRate.Den <= 0) track.EditRate = new(25, 1);
                foreach (var cr in track.Sequence.Components)
                {
                    if (ResolveTimecode(cr) is not { } tc) continue;
                    long start = MathUtil.RescaleQ(clip.Start, track.EditRate, source.EditRate);
                    if ((Int128)start + tc.Start != unchecked(start + tc.Start)) return;
                    if (MovDemuxer.Timecode(tc.Rate, (int)(start + tc.Start), tc.Drop, false, false) is not { } text) continue;
                    Meta.Set(st.Metadata, "timecode", text);
                    return;
                }
            }
        }
    }

    private void AddMetadataStream(MxfTrack track)
    {
        SourceClip? clip = null;
        foreach (var r in track.Sequence!.Components) if ((clip = ResolveSourceClip(r)) is not null) break;
        if (clip is null) return;
        var st = NewStream();
        (st.Par.CodecType, st.Id) = (MediaType.Data, track.Id);
        AddUmid(st.Metadata, "file_package_umid", clip.PackageUl, clip.PackageUid);
        if (!string.IsNullOrEmpty(track.Name)) Meta.Set(st.Metadata, "track_name", track.Name);
        Meta.Set(st.Metadata, "data_type", (MediaType)MxfTables.Find(MxfTables.DataDefinition, track.Sequence.DataDefinition).Id switch { MediaType.Video => "video", MediaType.Audio => "audio", _ => "data" });
    }

    private static ColorRange GetColorRange(MxfDescriptor d, CodecId id, in MxfUl ul)
    {
        uint depth = d.Depth, black = d.Black, white = d.White, range = d.Range;
        var items = d.RangeItems;
        bool hasRef = (items & (RangeItems.MaxRef | RangeItems.MinRef)) != 0;
        if (d.RgbDepth != 0 || hasRef)
        {
            uint rgb = d.RgbDepth, max = (items & RangeItems.MaxRef) != 0 ? d.MaxRef : 255, min = d.MinRef;
            if (rgb is 0 or >= 31) return ColorRange.Unspecified;
            // FFV1 files of old versions have these values whatever the range is
            if (rgb == 16 && id == CodecId.Ffv1 && !(ul.Id == (int)CodecId.Ffv1 && MxfTables.At(ul.Uid, 14) <= 4) && min == 0 && max == 65535) return ColorRange.Unspecified;
            if (!hasRef && rgb != 8) return ColorRange.Unspecified;
            if (min == 0 && max == (1u << (int)rgb) - 1) return ColorRange.Jpeg;
            if (rgb >= 8 && min == 16u << (int)(rgb - 8) && max == 235u << (int)(rgb - 8)) return ColorRange.Mpeg;
            if (id == CodecId.Dnxhd && (rgb == 10 && min == 4 && max == 1019 || rgb == 12 && min == 16 && max == 4079)) return ColorRange.Mpeg;
            return ColorRange.Unspecified;
        }
        if (items == 0 || depth is 0 or >= 31) return ColorRange.Unspecified;
        int n = (int)depth;
        uint defBlack, defWhite, defRange;
        if (d.SignalStandard is >= 1 and <= 6 && depth >= 8) (defBlack, defWhite, defRange) = (16u << (n - 8), 235u << (n - 8), (224u << (n - 8)) + 1);
        else (defBlack, defWhite, defRange) = (depth == 8 ? 16u : depth == 10 ? 64u : 0, depth == 8 ? 235 : depth == 10 ? 940 : (1u << n) - 1, (1u << n) - 1);
        if ((items & RangeItems.Black) == 0) black = defBlack;
        if ((items & RangeItems.White) == 0) white = defWhite;
        if ((items & RangeItems.Range) == 0) range = defRange;
        if (black == 0 && white == (1u << n) - 1 && (range == 1u << n || range == (1u << n) - 1)) return ColorRange.Jpeg;
        if (depth >= 8 && black == 16u << (n - 8) && white == 235u << (n - 8) && range == (224u << (n - 8)) + 1) return ColorRange.Mpeg;
        return ColorRange.Unspecified;
    }

    private McaSubDescriptor? FindMcaLink(SetType type, UInt128 link)
    {
        if (_sets[(int)type].List is { } l) foreach (var s in l) if (((McaSubDescriptor)s).LinkId == link) return (McaSubDescriptor)s;
        return null;
    }

    private void ParseMcaLabels(MxfDescriptor d, MediaStream st)
    {
        string? language = null;
        bool ambiguousLanguage = false, ambiguousService = false;
        int service = -1;
        int[]? map = null;
        foreach (var r in d.Subs)
        {
            if (Resolve<McaSubDescriptor>(r, SetType.AudioChannelLabel) is not { } label) continue;
            if (map is null)
            {
                map = new int[d.Channels];
                Array.Fill(map, ChannelLayout.ChanUnknown);
            }
            foreach (var (uid, channel, type) in MxfTables.Channels)
            {
                if (uid != label.Label) continue;
                int target = label.Channel;
                if (target == 0 && d.Channels == 1) target = 1;
                if (target <= 0 || target > d.Channels) throw Bad($"AudioChannelLabelSubDescriptor has invalid MCA channel ID {target}");
                map[target - 1] = channel;
                if (service < 0) service = type;
                else if (service != type) ambiguousService = true;
                break;
            }
            string? lang = label.Language;
            if (lang is null && FindMcaLink(SetType.SoundfieldGroupLabel, label.SoundfieldGroup) is { } group)
            {
                lang = group.Language;
                if (lang is null && group.Groups.Length != 0) lang = FindMcaLink(SetType.GroupOfSoundfieldGroupsLabel, group.Groups[0])?.Language;
            }
            if (lang is null) continue;
            if (language is not null && language != lang) ambiguousLanguage = true;
            else language = lang;
        }
        if (language is { Length: > 1 } && !ambiguousLanguage)
        {
            string tag = language.Length > 2 && language[2] != '-' ? language[..3] : language[..2];
            if (Languages.ToBibliographic(tag) is { } iso) Meta.Set(st.Metadata, "language", iso);
        }
        if (service > 0 && !ambiguousService) st.Par.AudioServiceType = service;
        if (map is not null) st.Par.ChannelLayout = MovChannels.Canonical(map);
    }

    private static FieldOrder GetFieldOrder(MxfDescriptor d, CodecId id, int height)
    {
        int first = d.HasFieldDominance ? d.FieldDominance : 1;
        if (id == CodecId.Prores && d.FrameLayout == 1 && d.HasDisplayF2Offset && d.DisplayF2Offset is 0 or -1)
            return d.DisplayF2Offset != 0 ? FieldOrder.BB : FieldOrder.TT;
        if (first is not (1 or 2)) return FieldOrder.Unknown;
        bool firstIsTop = !(id == CodecId.Dvvideo && height is 480 or 576);
        return first == 1 == firstIsTop ? FieldOrder.TT : FieldOrder.BB;
    }

    private static PixelFormat FullResolutionFormat(MxfDescriptor d, Jpeg2000SubDescriptor? sub)
    {
        int cls = MxfTables.At(d.Key, 14), depth = 0;
        if (cls == 0x29)
        {
            Span<byte> c = stackalloc byte[3];
            int n = 0;
            for (int i = 0; i < 16 && d.PixelLayout[i] != 0; i += 2)
            {
                if (d.PixelLayout[i] == 'F') continue;
                if (n == 3 || d.PixelLayout[i + 1] == 0) return PixelFormat.None;
                depth = Math.Max(depth, d.PixelLayout[i + 1]);
                c[n++] = d.PixelLayout[i];
            }
            if (n != 3) return PixelFormat.None;
            if (c[0] == 0xD8 && c[1] == 0xD9 && c[2] == 0xDA && depth <= 12) return PixelFormat.Xyz12le;
            if (c.SequenceEqual("RGB"u8) && depth <= 16) return depth <= 8 ? PixelFormat.Rgb24 : PixelFormat.Rgb48le;
            if (c.SequenceEqual("BGR"u8) && depth <= 16) return depth <= 8 ? PixelFormat.Bgr24 : PixelFormat.Bgr48le;
            return PixelFormat.None;
        }
        if (cls != 0x28 || d.HorizSub != 1 || d.VertSub > 1 || sub is null) return PixelFormat.None;
        int L(int i) => MxfTables.At(sub.Layout, i);
        if (L(0) != 'Y' || L(2) != 'U' || L(4) != 'V' || L(6) != 0 || L(1) == 0 || L(3) == 0 || L(5) == 0) return PixelFormat.None;
        return Math.Max(L(1), Math.Max(L(3), L(5))) switch
        {
            7 or 8 => PixelFormat.Yuv444p,
            9 => PixelFormat.Yuv444p9le,
            10 => PixelFormat.Yuv444p10le,
            11 or 12 => PixelFormat.Yuv444p12le,
            13 or 14 => PixelFormat.Yuv444p14le,
            15 or 16 => PixelFormat.Yuv444p16le,
            _ => PixelFormat.None,
        };
    }

    private bool SetTimecode(TimecodeComponent tc)
    {
        if (MovDemuxer.Timecode(tc.Rate, tc.Start, tc.Drop, false, false) is not { } text) return false;
        Meta.Set(Metadata, "timecode", text);
        return true;
    }

    /// <summary>mxf_parse_structural_metadata.</summary>
    private void ParseStructuralMetadata()
    {
        MxfPackage? material = null;
        foreach (var r in _packages) if ((material = Resolve<MxfPackage>(r, SetType.MaterialPackage)) is not null) break;
        if (material is null) throw Bad("no material package found");
        AddUmid(Metadata, "material_package_umid", material.PackageUl, material.PackageUid);
        if (!string.IsNullOrEmpty(material.Name)) Meta.Set(Metadata, "material_package_name", material.Name);
        foreach (var r in material.Comments)
            if (Resolve<TaggedValue>(r, SetType.TaggedValue) is { Name: { } name, Value: { } value }) Meta.Set(Metadata, "comment_" + name, value);
        foreach (var r in material.Tracks) if (Resolve<MxfTrack>(r, SetType.Track) is { } t) ParseMaterialTrack(t);

        // tracks of one container without a known wrapping take over that of the others
        var known = new Dictionary<int, Wrapping>();
        foreach (var st in Streams)
        {
            if (Track(st) is not { BodySid: not 0 } t) continue;
            if (t.Wrapping != Wrapping.Unknown) known.TryAdd(t.BodySid, t.Wrapping);
        }
        foreach (var st in Streams) if (Track(st) is { BodySid: not 0, Wrapping: Wrapping.Unknown } t && known.TryGetValue(t.BodySid, out var w)) t.Wrapping = w;
    }

    private void ParseMaterialTrack(MxfTrack material)
    {
        if (Resolve<TimecodeComponent>(material.SequenceRef, SetType.TimecodeComponent) is { } direct) SetTimecode(direct);
        if ((material.Sequence = Resolve<MxfSequence>(material.SequenceRef, SetType.Sequence)) is null) return;
        foreach (var r in material.Sequence.Components) if (Resolve<TimecodeComponent>(r, SetType.TimecodeComponent) is { } tc && SetTimecode(tc)) break;

        SourceClip? clip = null;
        MxfPackage? package = null;
        MxfTrack? source = null;
        foreach (var r in material.Sequence.Components)
        {
            if ((clip = ResolveSourceClip(r)) is null) continue;
            if ((package = ResolveSourcePackage(clip.PackageUl, clip.PackageUid)) is null) continue;
            foreach (var tr in package.Tracks)
            {
                if (Resolve<MxfTrack>(tr, SetType.Track) is not { } t) throw Bad("could not resolve source track strong ref");
                if (t.Id != clip.TrackId) continue;
                source = t;
                break;
            }
            if (source is null) break;
            foreach (var cr in _containerData)
            {
                if (Resolve<EssenceContainerData>(cr, SetType.EssenceContainerData) is not { } data || data.PackageUl != clip.PackageUl || data.PackageUid != clip.PackageUid) continue;
                (source.BodySid, source.IndexSid) = (data.BodySid, data.IndexSid);
                break;
            }
            break;
        }
        if (source is null || clip is null || package is null)
        {
            AddMetadataStream(material);
            return;
        }
        if ((source.Sequence = Resolve<MxfSequence>(source.SequenceRef, SetType.Sequence)) is null) throw Bad("could not resolve source track sequence strong ref");
        if (material.Sequence.DataDefinition != source.Sequence.DataDefinition) return;

        var st = NewStream();
        var par = st.Par;
        st.Id = material.Id;
        st.Tag = source;
        var d = ResolveDescriptor(package.Descriptor, source.Id);
        source.Duration = st.Duration = d is not null && d.Duration != FFConst.NoPts ? Math.Min(d.Duration, clip.Duration) : clip.Duration;
        if (st.Duration == -1) st.Duration = FFConst.NoPts;
        st.StartTime = clip.Start;
        if (material.EditRate.Num <= 0 || material.EditRate.Den <= 0) material.EditRate = new(25, 1);
        st.SetTimeBase(material.EditRate.Den, material.EditRate.Num);
        source.EditRate = material.EditRate;
        par.CodecType = (MediaType)MxfTables.Find(MxfTables.DataDefinition, source.Sequence.DataDefinition).Id;
        if (d is null) return;

        var container = d.Container;
        source.Wrapping = _op == MxfOp.OpAtom ? Wrapping.Clip : WrappingKind(container);
        if (container == new UInt128(0x060e2b3404010107, 0x0d010301020b0100) && _sets[(int)SetType.CryptoContext].List is { Count: > 0 } crypto) container = ((CryptoContext)crypto[0]).SourceContainer;
        ref readonly var codec = ref MxfTables.Find(MxfTables.Codec, d.EssenceCodec);
        if (codec.Id == 0) codec = ref MxfTables.Find(MxfTables.Codec, d.Codec);
        par.CodecId = (CodecId)codec.Id;
        AddUmid(st.Metadata, "file_package_umid", package.PackageUl, package.PackageUid);
        if (!string.IsNullOrEmpty(package.Name)) Meta.Set(st.Metadata, "file_package_name", package.Name);
        if (!string.IsNullOrEmpty(material.Name)) Meta.Set(st.Metadata, "track_name", material.Name);
        ParsePhysicalSourcePackage(source, st);
        if (par.CodecType == MediaType.Video) SetUpVideo(st, d, source, material, container, codec);
        else if (par.CodecType == MediaType.Audio) SetUpAudio(st, d, material, container);
        else if (par.CodecType == MediaType.Data)
        {
            ref readonly var data = ref MxfTables.Find(MxfTables.DataContainer, container);
            if (par.CodecId == CodecId.None) par.CodecId = (CodecId)data.Id;
            if (CodecDescriptors.TryGet(par.CodecId)?.Type == MediaType.Subtitle) par.CodecType = MediaType.Subtitle;
            if (data.Desc is not null) Meta.Set(st.Metadata, "data_type", data.Desc);
            if (_eia608 && par.CodecId == CodecId.Smpte_436m_anc) (par.CodecType, par.CodecId) = (MediaType.Subtitle, CodecId.Eia_608);
        }
        if (d.ExtraData is null)
            foreach (var r in d.Subs)
                if (Resolve<Ffv1SubDescriptor>(r, SetType.Ffv1SubDescriptor) is { } f)
                {
                    (d.ExtraData, f.ExtraData) = (f.ExtraData, null);
                    break;
                }
        if (d.ExtraData is not null) par.ExtraData = d.ExtraData;
        else if (par.CodecId == CodecId.H264 && source.IntraOnly)
        {
            if (MxfTables.Find(MxfTables.IntraWidth, d.EssenceCodec).Id is not 0 and var width) par.Width = width;
            if (QtPalette.AvciExtraData(par.Width, par.FieldOrder) is { Length: > 0 } avci) par.ExtraData = avci;
        }
        if (par.CodecType != MediaType.Data && source.Wrapping != Wrapping.Frame) st.NeedParsing = ParseMode.Timestamps;
    }

    private void SetUpVideo(MediaStream st, MxfDescriptor d, MxfTrack source, MxfTrack material, UInt128 container, in MxfUl codec)
    {
        var par = st.Par;
        source.IntraOnly = MxfTables.Find(MxfTables.IntraContainer, d.Container).Id != 0 || MxfTables.Find(MxfTables.IntraCoding, d.EssenceCodec).Id != 0;
        if (par.CodecId == CodecId.None) par.CodecId = (CodecId)MxfTables.Find(MxfTables.PictureContainer, container).Id;
        (par.Width, par.Height) = (d.Width, d.Height);
        switch (d.FrameLayout)
        {
            case 0 or 4: par.FieldOrder = FieldOrder.Progressive; break;
            case 1:
                par.Height *= 2;
                goto case 3;
            case 3: par.FieldOrder = GetFieldOrder(d, par.CodecId, par.Height); break;
        }
        if (MxfTables.Match(container, new(0x060e2b3404010107, 0x0d010301020c0000), 14))
        {
            int kind = MxfTables.At(container, 14);
            if (kind is 2 or 3 or 4 or 6) st.AvgFrameRate = st.RealFrameRate = source.EditRate;
            else if (kind == 5) st.AvgFrameRate = st.RealFrameRate = new Rational(2, 1) * source.EditRate;
        }
        if (par.CodecId == CodecId.Prores && MxfTables.At(d.EssenceCodec, 14) is >= 1 and <= 6 and var p)
            par.CodecTag = BinaryPrimitives.ReadUInt32LittleEndian("apcoapcsapcnapchap4hap4x"u8[((p - 1) * 4)..]);
        if (par.CodecId == CodecId.Jpeg2000)
        {
            Jpeg2000SubDescriptor? sub = null;
            foreach (var r in d.Subs) if ((sub = Resolve<Jpeg2000SubDescriptor>(r, SetType.Jpeg2000SubDescriptor)) is not null) break;
            par.PixelFormat = FullResolutionFormat(d, sub);
            if (sub is { Rsiz: >= 0 }) par.Profile = sub.Rsiz;
            if (sub is not null && sub.Csiz != 0 && sub.Components == sub.Csiz) par.BitsPerRawSample = sub.Depth;
        }
        else if (par.CodecId == CodecId.Rawvideo)
        {
            par.PixelFormat = d.Format;
            if (par.PixelFormat == PixelFormat.None)
            {
                par.PixelFormat = (PixelFormat)MxfTables.Find(MxfTables.PixelFormats, d.EssenceCodec).Id;
                if (par.PixelFormat == PixelFormat.None)
                {
                    par.CodecTag = (uint)MxfTables.Find(MxfTables.CodecTags, d.EssenceCodec).Id;
                    if (par.CodecTag == 0 && d.HorizSub == 2 && d.VertSub == 1 && d.Depth == 8) par.PixelFormat = PixelFormat.Uyvy422;
                }
            }
        }
        st.NeedParsing = ParseMode.Headers;
        if (material.Origin != 0) Meta.Set(st.Metadata, "material_track_origin", material.Origin.ToString(CultureInfo.InvariantCulture));
        if (source.Origin != 0) Meta.Set(st.Metadata, "source_track_origin", source.Origin.ToString(CultureInfo.InvariantCulture));
        if (d.Aspect.Num != 0 && d.Aspect.Den != 0) st.State.DisplayAspectRatio = d.Aspect;
        par.ColorRange = GetColorRange(d, par.CodecId, codec);
        par.ColorPrimaries = MxfTables.Find(MxfTables.ColorPrimaries, d.Primaries).Id;
        par.ColorTransfer = MxfTables.Find(MxfTables.ColorTrc, d.Trc).Id;
        par.ColorSpace = MxfTables.Find(MxfTables.ColorSpace, d.Space).Id;
        if (d.Mastering is not null) par.SideData.Add(new(PacketSideDataType.MasteringDisplayMetadata, d.Mastering));
        if (d.Light is not null) par.SideData.Add(new(PacketSideDataType.ContentLightLevel, d.Light));
        d.Mastering = d.Light = null;
    }

    private void SetUpAudio(MediaStream st, MxfDescriptor d, MxfTrack material, UInt128 container)
    {
        var par = st.Par;
        ref readonly var ul = ref MxfTables.Find(MxfTables.SoundContainer, container);
        if (par.CodecId == CodecId.None || par.CodecId == CodecId.Pcm_alaw && ul.Id != 0) par.CodecId = (CodecId)ul.Id;
        if (d.SampleRate.Den > 0)
        {
            par.SampleRate = d.SampleRate.Num / d.SampleRate.Den;
            st.SetTimeBase(d.SampleRate.Den, d.SampleRate.Num);
        }
        else st.SetTimeBase(1, 48000);
        if (st.Duration != FFConst.NoPts) st.Duration = MathUtil.RescaleQ(st.Duration, material.EditRate.Invert(), st.TimeBase);
        if (par.CodecId is CodecId.Pcm_s16le or CodecId.Pcm_s16be)
        {
            bool le = par.CodecId == CodecId.Pcm_s16le;
            if (d.BitsPerSample is > 16 and <= 24) par.CodecId = le ? CodecId.Pcm_s24le : CodecId.Pcm_s24be;
            else if (d.BitsPerSample == 32) par.CodecId = le ? CodecId.Pcm_s32le : CodecId.Pcm_s32be;
        }
        else if (par.CodecId is CodecId.Mp2 or CodecId.Aac) st.NeedParsing = ParseMode.Full;
        par.BitsPerCodedSample = AudioUtil.BitsPerSample(par.CodecId);
        if (d.Channels is <= 0 or >= 512) throw Bad($"invalid number of channels {d.Channels}, must be less than 512");
        par.ChannelLayout = ChannelLayout.Unspecified(d.Channels);
        ParseMcaLabels(d, st);
    }
}
