// Port of the EBML syntax tables of libavformat/matroskadec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal enum EbmlType : byte { None, UInt, SInt, Float, Str, Bin, Packet, Nest, Level1, Stop }

/// <summary>EbmlSyntax: one element allowed in a master element. Setters receive the object that Enter of the parent returned.</summary>
internal sealed class EbmlSyntax(uint id, EbmlType type)
{
    public readonly uint Id = id;
    public readonly EbmlType Type = type;
    public ulong DefU;
    public double DefF;
    public string? DefS;
    public Action<object, ulong>? SetU;
    public Action<object, double>? SetF;
    public Action<object, string>? SetS;
    public Action<object, byte[]>? SetB;
    public Func<object, Packet>? Target;
    /// <summary>Object of the nested element; null: the same object as the parent's.</summary>
    public Func<object, object>? Enter;
    /// <summary>Counted elements: called once per element present in the file.</summary>
    public Action<object>? Count;
    public EbmlTable? Children;
}

internal sealed class EbmlTable
{
    public EbmlSyntax[] Items = [];
    /// <summary>Syntax of the enclosing level; used to end masters of unknown length.</summary>
    public EbmlTable? Parent;

    /// <summary>ebml_parse_id.</summary>
    public EbmlSyntax? Find(uint id)
    {
        foreach (var s in Items) if (s.Id == id) return s;
        return null;
    }
}

internal static class MkvSyntax
{
    private static EbmlSyntax U<T>(uint id, Action<T, ulong> set, ulong def = 0) where T : class => new(id, EbmlType.UInt) { DefU = def, SetU = (o, v) => set((T)o, v) };
    private static EbmlSyntax F<T>(uint id, Action<T, double> set, double def = 0) where T : class => new(id, EbmlType.Float) { DefF = def, SetF = (o, v) => set((T)o, v) };
    private static EbmlSyntax S<T>(uint id, Action<T, string> set, string? def = null) where T : class => new(id, EbmlType.Str) { DefS = def, SetS = (o, v) => set((T)o, v) };
    private static EbmlSyntax B<T>(uint id, Action<T, byte[]> set) where T : class => new(id, EbmlType.Bin) { SetB = (o, v) => set((T)o, v) };
    private static EbmlSyntax N(uint id, EbmlTable children) => new(id, EbmlType.Nest) { Children = children };
    private static EbmlSyntax N<T>(uint id, EbmlTable children, Func<T, object> enter) where T : class =>
        new(id, EbmlType.Nest) { Children = children, Enter = o => enter((T)o) };
    private static EbmlSyntax L1(uint id, EbmlTable children) => new(id, EbmlType.Level1) { Children = children };
    private static EbmlSyntax Skip(uint id) => new(id, EbmlType.None);
    private static EbmlSyntax Stop(uint id) => new(id, EbmlType.Stop);

    private static T Add<T>(List<T> list, T item)
    {
        list.Add(item);
        return item;
    }

    internal static readonly EbmlTable Ebml = new(), Segments = new(), Segment = new(), ClusterEnter = new(), ClusterParsing = new();

    static MkvSyntax()
    {
        EbmlTable header = new(), info = new(), tracks = new(), track = new(), video = new(), color = new(), mastering = new(), projection = new(), audio = new(),
            encodings = new(), encoding = new(), compression = new(), encryption = new(), operation = new(), combine = new(), plane = new(), mapping = new(),
            attachments = new(), attachment = new(), chapters = new(), edition = new(), chapter = new(), display = new(), index = new(), indexEntry = new(),
            indexPos = new(), tags = new(), tag = new(), targets = new(), simpleTag = new(), seekHead = new(), seekEntry = new(), blockGroup = new(),
            additions = new(), more = new(), clusterEntered = new();

        Ebml.Items = [N(MkvId.EbmlHeader, header), Stop(MkvId.Segment)];
        Fill(header, Ebml,
            U<EbmlHeader>(MkvId.EbmlEbmlreadversion, static (h, v) => h.Version = v, 1),
            U<EbmlHeader>(MkvId.EbmlEbmlmaxsizelength, static (h, v) => h.MaxSize = v, 8),
            U<EbmlHeader>(MkvId.EbmlEbmlmaxidlength, static (h, v) => h.IdLength = v, 4),
            S<EbmlHeader>(MkvId.EbmlDoctype, static (h, v) => h.DocType = v, "(none)"),
            U<EbmlHeader>(MkvId.EbmlDoctypereadversion, static (h, v) => h.DocTypeVersion = v, 1),
            Skip(MkvId.EbmlEbmlversion), Skip(MkvId.EbmlDoctypeversion));

        Segments.Items = [N(MkvId.Segment, Segment)];
        // no parent: the parser never goes back to level 0
        Segment.Items =
        [
            Stop(MkvId.Cluster), L1(MkvId.Info, info), L1(MkvId.Tracks, tracks), L1(MkvId.Attachments, attachments), L1(MkvId.Chapters, chapters),
            L1(MkvId.Cues, index), L1(MkvId.Tags, tags), L1(MkvId.Seekhead, seekHead),
        ];

        Fill(info, Segment,
            U<MatroskaDemuxer>(MkvId.Timecodescale, static (m, v) => m.TimeScale = v, 1000000),
            F<MatroskaDemuxer>(MkvId.Duration, static (m, v) => m.SegmentDuration = v),
            S<MatroskaDemuxer>(MkvId.Title, static (m, v) => m.Title = v),
            Skip(MkvId.Writingapp),
            S<MatroskaDemuxer>(MkvId.Muxingapp, static (m, v) => m.MuxingApp = v),
            B<MatroskaDemuxer>(MkvId.Dateutc, static (m, v) => m.DateUtc = v),
            Skip(MkvId.Segmentuid));

        Fill(tracks, Segment, N<MatroskaDemuxer>(MkvId.Trackentry, track, static m => Add(m.Tracks, new MkvTrack())));
        Fill(track, tracks,
            U<MkvTrack>(MkvId.Tracknumber, static (t, v) => t.Num = v),
            S<MkvTrack>(MkvId.Trackname, static (t, v) => t.Name = v),
            U<MkvTrack>(MkvId.Trackuid, static (t, v) => t.Uid = v),
            U<MkvTrack>(MkvId.Tracktype, static (t, v) => t.Type = v),
            S<MkvTrack>(MkvId.Codecid, static (t, v) => t.CodecId = v),
            B<MkvTrack>(MkvId.Codecprivate, static (t, v) => (t.CodecPrivate, t.PrivateSize) = (v, v.Length)),
            U<MkvTrack>(MkvId.Codecdelay, static (t, v) => t.CodecDelay = v),
            S<MkvTrack>(MkvId.Tracklanguage, static (t, v) => t.Language = v, "eng"),
            U<MkvTrack>(MkvId.Trackdefaultduration, static (t, v) => t.DefaultDuration = v),
            F<MkvTrack>(MkvId.Tracktimecodescale, static (t, v) => t.TimeScale = v, 1.0),
            U<MkvTrack>(MkvId.Trackflagcommentary, static (t, v) => t.FlagComment = v),
            U<MkvTrack>(MkvId.Trackflagdefault, static (t, v) => t.FlagDefault = v, 1),
            U<MkvTrack>(MkvId.Trackflagforced, static (t, v) => t.FlagForced = v),
            U<MkvTrack>(MkvId.Trackflaghearingimpaired, static (t, v) => t.FlagHearingImpaired = v),
            U<MkvTrack>(MkvId.Trackflagvisualimpaired, static (t, v) => t.FlagVisualImpaired = v),
            U<MkvTrack>(MkvId.Trackflagtextdescriptions, static (t, v) => t.FlagTextDescriptions = v),
            Counted(U<MkvTrack>(MkvId.Trackflagoriginal, static (t, v) => t.FlagOriginal = v), static o => ((MkvTrack)o).HasFlagOriginal = true),
            N<MkvTrack>(MkvId.Trackvideo, video, static t => t.Video),
            N<MkvTrack>(MkvId.Trackaudio, audio, static t => t.Audio),
            N(MkvId.Trackoperation, operation),
            N(MkvId.Trackcontentencodings, encodings),
            U<MkvTrack>(MkvId.Trackmaxblkaddid, static (t, v) => t.MaxBlockAdditionalId = v),
            N<MkvTrack>(MkvId.Trackblkaddmapping, mapping, static t => Add(t.Mappings, new())),
            U<MkvTrack>(MkvId.Seekpreroll, static (t, v) => t.SeekPreroll = v),
            Skip(MkvId.Trackflagenabled), Skip(MkvId.Trackflaglacing), Skip(MkvId.Codecname), Skip(MkvId.Codecdecodeall), Skip(MkvId.Codecinfourl),
            Skip(MkvId.Codecdownloadurl), Skip(MkvId.Trackmincache), Skip(MkvId.Trackmaxcache));
        Fill(video, track,
            F<MkvVideo>(MkvId.Videoframerate, static (t, v) => t.FrameRate = v),
            U<MkvVideo>(MkvId.Videodisplaywidth, static (t, v) => t.DisplayWidth = v, ulong.MaxValue),
            U<MkvVideo>(MkvId.Videodisplayheight, static (t, v) => t.DisplayHeight = v, ulong.MaxValue),
            U<MkvVideo>(MkvId.Videopixelwidth, static (t, v) => t.PixelWidth = v),
            U<MkvVideo>(MkvId.Videopixelheight, static (t, v) => t.PixelHeight = v),
            B<MkvVideo>(MkvId.Videocolorspace, static (t, v) => t.ColorSpace = v),
            U<MkvVideo>(MkvId.Videoalphamode, static (t, v) => t.AlphaMode = v),
            // a list in C of which only the first element is used
            N<MkvVideo>(MkvId.Videocolor, color, static t => t.Color is null ? t.Color = new() : new MkvColor()),
            N(MkvId.Videoprojection, projection),
            U<MkvVideo>(MkvId.Videopixelcropb, static (t, v) => t.CropB = v),
            U<MkvVideo>(MkvId.Videopixelcropt, static (t, v) => t.CropT = v),
            U<MkvVideo>(MkvId.Videopixelcropl, static (t, v) => t.CropL = v),
            U<MkvVideo>(MkvId.Videopixelcropr, static (t, v) => t.CropR = v),
            U<MkvVideo>(MkvId.Videodisplayunit, static (t, v) => t.DisplayUnit = v),
            U<MkvVideo>(MkvId.Videoflaginterlaced, static (t, v) => t.Interlaced = v),
            U<MkvVideo>(MkvId.Videofieldorder, static (t, v) => t.FieldOrder = v, 2),
            U<MkvVideo>(MkvId.Videostereomode, static (t, v) => t.StereoMode = v, 15),
            Skip(MkvId.Videoaspectratio));
        Fill(color, video,
            U<MkvColor>(MkvId.Videocolormatrixcoeff, static (t, v) => t.Matrix = v, 2),
            U<MkvColor>(MkvId.Videocolorbitsperchannel, static (_, _) => { }),
            U<MkvColor>(MkvId.Videocolorchromasubhorz, static (_, _) => { }),
            U<MkvColor>(MkvId.Videocolorchromasubvert, static (_, _) => { }),
            U<MkvColor>(MkvId.Videocolorcbsubhorz, static (_, _) => { }),
            U<MkvColor>(MkvId.Videocolorcbsubvert, static (_, _) => { }),
            U<MkvColor>(MkvId.Videocolorchromasitinghorz, static (t, v) => t.SitingHorz = v),
            U<MkvColor>(MkvId.Videocolorchromasitingvert, static (t, v) => t.SitingVert = v),
            U<MkvColor>(MkvId.Videocolorrange, static (t, v) => t.Range = v),
            U<MkvColor>(MkvId.Videocolortransfercharacteristics, static (t, v) => t.Transfer = v, 2),
            U<MkvColor>(MkvId.Videocolorprimaries, static (t, v) => t.Primaries = v, 2),
            U<MkvColor>(MkvId.Videocolormaxcll, static (t, v) => t.MaxCll = v),
            U<MkvColor>(MkvId.Videocolormaxfall, static (t, v) => t.MaxFall = v),
            N(MkvId.Videocolormasteringmeta, mastering));
        ReadOnlySpan<uint> chroma = [MkvId.VideocolorRx, MkvId.VideocolorRy, MkvId.VideocolorGx, MkvId.VideocolorGy, MkvId.VideocolorBx, MkvId.VideocolorBy,
            MkvId.VideocolorWhitex, MkvId.VideocolorWhitey];
        var m = new EbmlSyntax[10];
        for (int i = 0; i < 8; i++)
        {
            int k = i;
            m[i] = F<MkvColor>(chroma[i], (t, v) => t.Chroma[k] = v);
        }
        m[8] = Counted(F<MkvColor>(MkvId.VideocolorLuminancemin, static (t, v) => t.MinLuminance = v), static o => ((MkvColor)o).HasMinLuminance = true);
        m[9] = F<MkvColor>(MkvId.VideocolorLuminancemax, static (t, v) => t.MaxLuminance = v);
        Fill(mastering, color, m);
        Fill(projection, video,
            U<MkvVideo>(MkvId.Videoprojectiontype, static (t, v) => t.ProjectionType = v),
            B<MkvVideo>(MkvId.Videoprojectionprivate, static (t, v) => t.ProjectionPrivate = v),
            F<MkvVideo>(MkvId.Videoprojectionposeyaw, static (t, v) => t.Yaw = v),
            F<MkvVideo>(MkvId.Videoprojectionposepitch, static (t, v) => t.Pitch = v),
            F<MkvVideo>(MkvId.Videoprojectionposeroll, static (t, v) => t.Roll = v));
        Fill(audio, track,
            F<MkvAudio>(MkvId.Audiosamplingfreq, static (t, v) => t.SampleRate = v, 8000.0),
            F<MkvAudio>(MkvId.Audiooutsamplingfreq, static (t, v) => t.OutSampleRate = v),
            U<MkvAudio>(MkvId.Audiobitdepth, static (t, v) => t.BitDepth = v),
            U<MkvAudio>(MkvId.Audiochannels, static (t, v) => t.Channels = v, 1));
        Fill(encodings, track, N<MkvTrack>(MkvId.Trackcontentencoding, encoding, static t => Add(t.Encodings, new())));
        Fill(encoding, encodings,
            U<MkvEncoding>(MkvId.Encodingscope, static (t, v) => t.Scope = v, 1),
            U<MkvEncoding>(MkvId.Encodingtype, static (t, v) => t.Type = v),
            N(MkvId.Encodingcompression, compression),
            N(MkvId.Encodingencryption, encryption),
            Skip(MkvId.Encodingorder));
        Fill(compression, encoding,
            U<MkvEncoding>(MkvId.Encodingcompalgo, static (t, v) => t.Algo = v),
            B<MkvEncoding>(MkvId.Encodingcompsettings, static (t, v) => t.Settings = v));
        Fill(encryption, encoding,
            U<MkvEncoding>(MkvId.Encodingencalgo, static (t, v) => t.EncryptionAlgo = v),
            B<MkvEncoding>(MkvId.Encodingenckeyid, static (t, v) => t.KeyId = v),
            Skip(MkvId.Encodingencaessettings), Skip(MkvId.Encodingsigalgo), Skip(MkvId.Encodingsighashalgo), Skip(MkvId.Encodingsigkeyid),
            Skip(MkvId.Encodingsignature));
        Fill(operation, track, N(MkvId.Trackcombineplanes, combine));
        Fill(combine, operation, N<MkvTrack>(MkvId.Trackplane, plane, static t => Add(t.Planes, new())));
        Fill(plane, combine,
            U<MkvPlane>(MkvId.Trackplaneuid, static (t, v) => t.Uid = v),
            U<MkvPlane>(MkvId.Trackplanetype, static (t, v) => t.Type = v));
        Fill(mapping, track,
            U<MkvBlockAddMapping>(MkvId.Blkaddidvalue, static (t, v) => t.Value = v),
            S<MkvBlockAddMapping>(MkvId.Blkaddidname, static (t, v) => t.Name = v),
            U<MkvBlockAddMapping>(MkvId.Blkaddidtype, static (t, v) => t.Type = v),
            B<MkvBlockAddMapping>(MkvId.Blkaddidextradata, static (t, v) => t.ExtraData = v));

        Fill(attachments, Segment, N<MatroskaDemuxer>(MkvId.Attachedfile, attachment, static m => Add(m.Attachments, new())));
        Fill(attachment, attachments,
            U<MkvAttachment>(MkvId.Fileuid, static (t, v) => t.Uid = v),
            S<MkvAttachment>(MkvId.Filename, static (t, v) => t.FileName = v),
            S<MkvAttachment>(MkvId.Filemimetype, static (t, v) => t.Mime = v),
            B<MkvAttachment>(MkvId.Filedata, static (t, v) => t.Data = v),
            S<MkvAttachment>(MkvId.Filedesc, static (t, v) => t.Description = v));

        Fill(chapters, Segment, N<MatroskaDemuxer>(MkvId.Editionentry, edition, static m => Add(m.Editions, new())));
        Fill(edition, chapters,
            N<MkvEdition>(MkvId.Chapteratom, chapter, static t => Add(t.Chapters, new())),
            Skip(MkvId.Editionuid),
            U<MkvEdition>(MkvId.Editionflaghidden, static (t, v) => t.FlagHidden = v),
            U<MkvEdition>(MkvId.Editionflagdefault, static (t, v) => t.FlagDefault = v),
            U<MkvEdition>(MkvId.Editionflagordered, static (t, v) => t.FlagOrdered = v));
        Fill(chapter, edition,
            U<MkvChapter>(MkvId.Chaptertimestart, static (t, v) => t.Start = v, 1UL << 63),
            U<MkvChapter>(MkvId.Chaptertimeend, static (t, v) => t.End = v, 1UL << 63),
            U<MkvChapter>(MkvId.Chapteruid, static (t, v) => t.Uid = v),
            N(MkvId.Chapterdisplay, display),
            U<MkvChapter>(MkvId.Chapterflaghidden, static (t, v) => t.FlagHidden = v),
            Skip(MkvId.Chapterflagenabled), Skip(MkvId.Chapterphysequiv), Skip(MkvId.Chapteratom));
        Fill(display, chapter, S<MkvChapter>(MkvId.Chapstring, static (t, v) => t.Title = v), Skip(MkvId.Chaplang), Skip(MkvId.Chapcountry));

        Fill(index, Segment, N<MatroskaDemuxer>(MkvId.Pointentry, indexEntry, static m => { m.Cues.AddCue(); return m.Cues; }));
        Fill(indexEntry, index,
            U<MkvCues>(MkvId.Cuetime, static (t, v) => t.Times[t.Count - 1] = v),
            N<MkvCues>(MkvId.Cuetrackposition, indexPos, static t => { t.AddPosition(); return t; }));
        Fill(indexPos, indexEntry,
            U<MkvCues>(MkvId.Cuetrack, static (t, v) => t.Positions[t.PositionCount - 1].Track = v),
            U<MkvCues>(MkvId.Cueclusterposition, static (t, v) => t.Positions[t.PositionCount - 1].Pos = v),
            Skip(MkvId.Cuerelativeposition), Skip(MkvId.Cueduration), Skip(MkvId.Cueblocknumber));

        Fill(tags, Segment, N<MatroskaDemuxer>(MkvId.Tag, tag, static m => Add(m.TagSets, new())));
        Fill(tag, tags,
            N<MkvTags>(MkvId.Simpletag, simpleTag, static t => Add(t.Tags, new())),
            N(MkvId.Tagtargets, targets));
        Fill(targets, tag,
            S<MkvTags>(MkvId.TagtargetsType, static (t, v) => t.TargetType = v),
            U<MkvTags>(MkvId.TagtargetsTypevalue, static (t, v) => t.TargetTypeValue = v, 50),
            U<MkvTags>(MkvId.TagtargetsTrackuid, static (t, v) => t.TrackUid = v),
            U<MkvTags>(MkvId.TagtargetsChapteruid, static (t, v) => t.ChapterUid = v),
            U<MkvTags>(MkvId.TagtargetsAttachuid, static (t, v) => t.AttachUid = v));
        Fill(simpleTag, tag,
            S<MkvTag>(MkvId.Tagname, static (t, v) => t.Name = v),
            S<MkvTag>(MkvId.Tagstring, static (t, v) => t.String = v),
            S<MkvTag>(MkvId.Taglang, static (t, v) => t.Lang = v, "und"),
            U<MkvTag>(MkvId.Tagdefault, static (t, v) => t.Default = v),
            U<MkvTag>(MkvId.TagdefaultBug, static (t, v) => t.Default = v),
            N<MkvTag>(MkvId.Simpletag, simpleTag, static t => Add(t.Sub, new())));

        Fill(seekHead, Segment, N<MatroskaDemuxer>(MkvId.Seekentry, seekEntry, static m => Add(m.SeekHeads, new())));
        Fill(seekEntry, seekHead,
            U<MkvSeekHead>(MkvId.Seekid, static (t, v) => t.Id = v),
            U<MkvSeekHead>(MkvId.Seekposition, static (t, v) => t.Pos = v, ulong.MaxValue));

        Fill(more, additions,
            U<MkvBlockMore>(MkvId.Blockaddid, static (t, v) => t.Id = v, 1),
            B<MkvBlockMore>(MkvId.Blockadditional, static (t, v) => t.Data = v));
        Fill(additions, blockGroup, N<MkvCluster>(MkvId.Blockmore, more, static t => Add(t.BlockMore, new())));
        Fill(blockGroup, ClusterParsing,
            new EbmlSyntax(MkvId.Block, EbmlType.Packet) { Target = static o => ((MkvCluster)o).Bin },
            N(MkvId.Blockadditions, additions),
            U<MkvCluster>(MkvId.Blockduration, static (t, v) => t.Duration = v),
            new EbmlSyntax(MkvId.Discardpadding, EbmlType.SInt) { SetU = static (o, v) => ((MkvCluster)o).DiscardPadding = (long)v },
            Counted(new EbmlSyntax(MkvId.Blockreference, EbmlType.SInt) { SetU = static (o, v) => ((MkvCluster)o).Reference = (long)v },
                static o => ((MkvCluster)o).ReferenceCount++),
            Skip(MkvId.Codecstate),
            U<MkvCluster>(1, static (t, v) => t.NonSimple = v, 1));
        var time = U<MkvCluster>(MkvId.Clustertimecode, static (t, v) => t.Timecode = v);
        Fill(ClusterParsing, Segment,
            new EbmlSyntax(MkvId.Simpleblock, EbmlType.Packet) { Target = static o => ((MkvCluster)o).Bin },
            N(MkvId.Blockgroup, blockGroup), time, Skip(MkvId.Clusterposition), Skip(MkvId.Clusterprevsize));
        // entering a cluster stops at its first block
        Fill(clusterEntered, Segment, time, Stop(MkvId.Simpleblock), Stop(MkvId.Blockgroup), Skip(MkvId.Clusterposition), Skip(MkvId.Clusterprevsize));
        ClusterEnter.Items = [N(MkvId.Cluster, clusterEntered)];
    }

    private static void Fill(EbmlTable table, EbmlTable parent, params EbmlSyntax[] items) => (table.Items, table.Parent) = (items, parent);

    private static EbmlSyntax Counted(EbmlSyntax s, Action<object> count)
    {
        s.Count = count;
        return s;
    }
}
