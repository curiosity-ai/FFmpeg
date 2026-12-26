// Port of the header metadata readers of libavformat/mxfdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

public sealed partial class MxfDemuxer
{
    private static UInt128 K(ulong hi, ulong lo) => new(hi, lo);

    private static readonly UInt128 s_ffv1ExtraData = K(0x060e2b340101010e, 0x0401060c01000000), s_sonyExtraData = K(0x060e2b3404010101, 0x0e06060202010000),
        s_avidProject = K(0xa5fb7b25f61594b9, 0x62fc3717492d42bf), s_appleLight = K(0x060e2b340101010e, 0x0e20040105030100), s_mastering = K(0x060e2b340101010e, 0x0420040101000000),
        s_mcaLabel = K(0x060e2b340101010e, 0x0103070101000000), s_groupLink = K(0x060e2b340101010e, 0x0103070104000000), s_mcaLink = K(0x060e2b340101010e, 0x0103070105000000),
        s_mcaChannel = K(0x060e2b340101010e, 0x0103040a00000000), s_soundfieldLink = K(0x060e2b340101010e, 0x0103070106000000), s_spokenLanguage = K(0x060e2b340101010d, 0x0301010203150000),
        s_rsiz = K(0x060e2b340101010a, 0x0401060301000000), s_componentSizing = K(0x060e2b340101010a, 0x040106030b000000), s_csiz = K(0x060e2b340101010a, 0x040106030a000000),
        s_layout = K(0x060e2b340101010e, 0x040106030e000000), s_subDescriptor = K(0x060e2b3401010109, 0x0601010406100000), s_cryptoSource = K(0x060e2b3401010109, 0x0601010202000000);

    private static ReadOnlySpan<byte> Utf16Le => [0x4c, 0x00, 0x02, 0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x06, 0x0e, 0x2b, 0x34, 0x01, 0x04, 0x01, 0x01];
    private static ReadOnlySpan<byte> Utf16Be => [0x42, 0x01, 0x10, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x0e, 0x2b, 0x34, 0x01, 0x04, 0x01, 0x01];

    private static SharpFFException Bad(string what) => SharpFFException.InvalidData(what);

    /// <summary>mxf_metadata_read_table.</summary>
    private void ReadMetadataKlv(in Klv klv)
    {
        const ulong Sets = 0x060e2b3402530101;
        ulong hi = (ulong)(klv.Key >> 64), lo = (ulong)klv.Key;
        SetType type;
        MetaSet? set = null;
        if (hi == 0x060e2b3402050101)
        {
            if (lo == 0x0d01020101050100)
            {
                ReadPack(klv, partition: false);
                return;
            }
            if (lo is 0x0d01020101020100 or 0x0d01020101020200 or 0x0d01020101020300 or 0x0d01020101020400 or 0x0d01020101030100 or 0x0d01020101030200
                or 0x0d01020101030300 or 0x0d01020101030400 or 0x0d01020101040200 or 0x0d01020101040400)
            {
                ReadPack(klv, partition: true);
                return;
            }
        }
        if (hi != Sets)
        {
            IO.Skip(klv.Length);
            return;
        }
        switch (lo)
        {
            case 0x0d01010101012f00: type = SetType.Preface; break;
            case 0x0d01010101013000: type = SetType.Identification; break;
            case 0x0d01010101011800: type = SetType.ContentStorage; break;
            case 0x0d01010101013700: (type, set) = (SetType.SourcePackage, new MxfPackage()); break;
            case 0x0d01010101013600: (type, set) = (SetType.MaterialPackage, new MxfPackage()); break;
            case 0x0d01010101010f00: (type, set) = (SetType.Sequence, new MxfSequence()); break;
            case 0x0d01010101010500: (type, set) = (SetType.EssenceGroup, new EssenceGroup()); break;
            case 0x0d01010101011100: (type, set) = (SetType.SourceClip, new SourceClip()); break;
            case 0x0d01010101013f00: (type, set) = (SetType.TaggedValue, new TaggedValue()); break;
            case 0x0d01010101014400: (type, set) = (SetType.MultipleDescriptor, new MxfDescriptor()); break;
            case 0x0d01010101014200 or 0x0d01010101012800 or 0x0d01010101012900 or 0x0d01010101014800 or 0x0d01010101014700 or 0x0d01010101015100
                or 0x0d01010101015b00 or 0x0d01010101015c00 or 0x0d01010101015e00 or 0x0d01010101016400:
                (type, set) = (SetType.Descriptor, new MxfDescriptor()); break;
            case 0x0d01010101015a00: (type, set) = (SetType.Jpeg2000SubDescriptor, new Jpeg2000SubDescriptor()); break;
            case 0x0d01010101016b00: (type, set) = (SetType.AudioChannelLabel, new McaSubDescriptor()); break;
            case 0x0d01010101016c00: (type, set) = (SetType.SoundfieldGroupLabel, new McaSubDescriptor()); break;
            case 0x0d01010101016d00: (type, set) = (SetType.GroupOfSoundfieldGroupsLabel, new McaSubDescriptor()); break;
            case 0x0d01010101018103: (type, set) = (SetType.Ffv1SubDescriptor, new Ffv1SubDescriptor()); break;
            case 0x0d01010101013A00 or 0x0d01010101013B00: (type, set) = (SetType.Track, new MxfTrack()); break;
            case 0x0d01010101011400: (type, set) = (SetType.TimecodeComponent, new TimecodeComponent()); break;
            case 0x0d01010101010c00: (type, set) = (SetType.PulldownComponent, new PulldownComponent()); break;
            case 0x0d01040102020000: (type, set) = (SetType.CryptoContext, new CryptoContext()); break;
            case 0x0d01020101100100: (type, set) = (SetType.IndexTableSegment, new IndexSegment()); break;
            case 0x0d01010101012300: (type, set) = (SetType.EssenceContainerData, new EssenceContainerData()); break;
            default: IO.Skip(klv.Length); return;
        }
        if (set is not null)
        {
            set.Key = klv.Key;
            set.Score = _current?.Score ?? 0;
        }
        // mxf_read_local_tags
        long end = IO.Position + klv.Length;
        while ((ulong)IO.Position + 4 < (ulong)end && !IO.Eof)
        {
            int tag = IO.ReadU16BE(), size = IO.ReadU16BE();
            long next = IO.Position;
            if (next > long.MaxValue - size) throw Bad("MXF tag position out of range");
            next += size;
            if (size == 0) continue;
            UInt128 uid = tag > 0x7FFF && _localTags.TryGetValue(tag, out var u) ? u : 0;
            if (set is not null && tag == 0x3C0A) set.Uid = IO.ReadUid();
            else ReadTag(type, set, tag, size, uid);
            long pos = IO.Position;
            if (pos > end) throw Bad("MXF local tag extends beyond its set");
            if (pos <= next) IO.Seek(next);
        }
        if (set is not null) AddSet(type, set);
    }

    private void ReadPack(in Klv klv, bool partition)
    {
        long next = IO.Position + klv.Length;
        if (partition) ReadPartitionPack(klv);
        else ReadPrimerPack();
        if ((ulong)IO.Position > (ulong)next) throw Bad("MXF pack is larger than its KLV packet");
        IO.Seek(next);
    }

    private void ReadPrimerPack()
    {
        int count = (int)IO.ReadU32BE(), size = (int)IO.ReadU32BE();
        if (size != 18) throw new SharpFFException(ErrorCode.NotSupported, "unsupported primer pack item length");
        if (count is > 65536 or < 0) throw Bad($"item_num {count} is too large");
        _localTags.Clear();
        for (int i = 0; i < count && !IO.Eof; i++)
        {
            int tag = IO.ReadU16BE();
            _localTags[tag] = IO.ReadUid();
        }
    }

    private void ReadPartitionPack(in Klv klv)
    {
        var p = new MxfPartition { PackOffset = klv.Offset };
        if (_parsingBackward) _partitions.Insert(_lastForwardPartition, p);
        else
        {
            _lastForwardPartition++;
            _partitions.Add(p);
        }
        _current = p;
        p.Type = MxfTables.At(klv.Key, 13);
        int status = MxfTables.At(klv.Key, 14);
        p.Closed = p.Type == 4 || (status & 1) == 0;
        p.Complete = status > 2;
        IO.Skip(4);
        p.KagSize = (int)IO.ReadU32BE();
        long self = (long)IO.ReadU64BE();
        if (self != klv.Offset - _runIn) throw Bad("this_partition does not match the position of the partition pack");
        p.Previous = (long)IO.ReadU64BE();
        long footer = (long)IO.ReadU64BE();
        IO.Skip(16);
        p.IndexSid = (int)IO.ReadU32BE();
        p.BodyOffset = (long)IO.ReadU64BE();
        p.BodySid = (int)IO.ReadU32BE();
        if (p.BodyOffset < 0) throw Bad("negative body offset");
        Span<byte> op = stackalloc byte[16];
        IO.ReadExact(op);
        uint containers = IO.ReadU32BE();
        if (p.Type == 2)
            Meta.Set(Metadata, "operational_pattern_ul", string.Create(CultureInfo.InvariantCulture,
                $"{BinaryPrimitives.ReadUInt32BigEndian(op):x8}.{BinaryPrimitives.ReadUInt32BigEndian(op[4..]):x8}.{BinaryPrimitives.ReadUInt32BigEndian(op[8..]):x8}.{BinaryPrimitives.ReadUInt32BigEndian(op[12..]):x8}")[..35]);
        if (self != 0 && p.Previous == self)
        {
            // some files are missing the previous partition
            if (!_parsingBackward && _lastForwardPartition > 1) p.Previous = _partitions[_lastForwardPartition - 2].PackOffset - _runIn;
            if (p.Previous == self) p.Previous = 0;
        }
        if (footer != 0 && (_footer == 0 || _footer == footer)) _footer = footer;
        if (p.Previous != 0 && (ulong)(_runIn + p.Previous) >= (ulong)klv.Offset) throw Bad("previous partition is not before this one");
        _op = (op[12], op[13]) switch
        {
            (1, 1) => MxfOp.Op1a, (1, 2) => MxfOp.Op1b, (1, 3) => MxfOp.Op1c, (2, 1) => MxfOp.Op2a, (2, 2) => MxfOp.Op2b, (2, 3) => MxfOp.Op2c,
            (3, 1) => MxfOp.Op3a, (3, 2) => MxfOp.Op3b, (3, 3) => MxfOp.Op3c, (64, 1) => MxfOp.OpSonyOpt,
            (0x10, _) => containers > 1 ? MxfOp.Op1a : MxfOp.OpAtom,
            _ => MxfOp.Op1a,
        };
        if (p.KagSize is <= 0 or > 1 << 20) p.KagSize = _op == MxfOp.OpSonyOpt ? 512 : 1;
    }

    private void AddSet(SetType type, MetaSet set)
    {
        ref var g = ref _sets[(int)type];
        g.List ??= [];
        g.ByUid ??= [];
        if (type != SetType.IndexTableSegment && g.ByUid.TryGetValue(set.Uid, out var old) && old.Score > set.Score) return;
        g.List.Add(set);
        g.ByUid[set.Uid] = set;
    }

    private T? Resolve<T>(UInt128 uid, SetType type) where T : MetaSet => _sets[(int)type].ByUid is { } d && d.TryGetValue(uid, out var s) ? (T)s : null;

    private UInt128[] ReadRefs()
    {
        uint count = IO.ReadU32BE();
        if (count > int.MaxValue / 16) throw new SharpFFException(ErrorCode.NotSupported, "strong reference array is too large");
        IO.Skip(4);
        if (IO.Remaining((int)count * 16) < count * 16L) throw Bad("truncated strong reference array");
        var refs = new UInt128[count];
        foreach (ref var r in refs.AsSpan()) r = IO.ReadUid();
        return refs;
    }

    private string ReadUtf16(int size, bool be = true)
    {
        string s;
        if (be) IO.ReadStr16BE(size, size + size / 2 + 1, out s);
        else IO.ReadStr16LE(size, size + size / 2 + 1, out s);
        return s;
    }

    private byte[] ReadBytesPadded(int size)
    {
        var b = new byte[size];
        int n = IO.Limit(size);
        IO.ReadExact(b.AsSpan(0, n));
        return b;
    }

    private Rational ReadRational()
    {
        int num = (int)IO.ReadU32BE();
        return new(num, (int)IO.ReadU32BE());
    }

    private void ReadTag(SetType type, MetaSet? set, int tag, int size, UInt128 uid)
    {
        switch (type)
        {
            case SetType.Preface:
                if (tag >= 0x8000 && uid == s_avidProject) Meta.Set(Metadata, "project_name", ReadUtf16(size));
                break;
            case SetType.Identification: ReadIdentification(tag, size); break;
            case SetType.ContentStorage:
                if (tag == 0x1901) _packages = ReadRefs();
                else if (tag == 0x1902) _containerData = ReadRefs();
                break;
            case SetType.SourcePackage or SetType.MaterialPackage:
                var p = (MxfPackage)set!;
                if (tag == 0x4403) p.Tracks = ReadRefs();
                else if (tag == 0x4401) (p.PackageUl, p.PackageUid) = (IO.ReadUid(), IO.ReadUid());
                else if (tag == 0x4701) p.Descriptor = IO.ReadUid();
                else if (tag == 0x4402) p.Name = ReadUtf16(size);
                else if (tag == 0x4406) p.Comments = ReadRefs();
                break;
            case SetType.Sequence:
                var sq = (MxfSequence)set!;
                if (tag == 0x0201) sq.DataDefinition = IO.ReadUid();
                else if (tag == 0x1001) sq.Components = ReadRefs();
                break;
            case SetType.EssenceGroup:
                if (tag == 0x0501) ((EssenceGroup)set!).Components = ReadRefs();
                break;
            case SetType.SourceClip:
                var c = (SourceClip)set!;
                if (tag == 0x0202) c.Duration = (long)IO.ReadU64BE();
                else if (tag == 0x1201) c.Start = (long)IO.ReadU64BE();
                else if (tag == 0x1101) (c.PackageUl, c.PackageUid) = (IO.ReadUid(), IO.ReadUid());
                else if (tag == 0x1102) c.TrackId = (int)IO.ReadU32BE();
                break;
            case SetType.TaggedValue:
                var tv = (TaggedValue)set!;
                if (tag == 0x5001) tv.Name = ReadUtf16(size);
                else if (tag == 0x5003 && size > 17)
                {
                    Span<byte> key = stackalloc byte[17];
                    IO.ReadExact(key);
                    if (key.SequenceEqual(Utf16Le)) tv.Value = ReadUtf16(size - 17, false);
                    else if (key.SequenceEqual(Utf16Be)) tv.Value = ReadUtf16(size - 17);
                }
                break;
            case SetType.MultipleDescriptor or SetType.Descriptor: ReadDescriptor((MxfDescriptor)set!, tag, size, uid); break;
            case SetType.Jpeg2000SubDescriptor: ReadJpeg2000((Jpeg2000SubDescriptor)set!, size, uid); break;
            case SetType.AudioChannelLabel or SetType.SoundfieldGroupLabel or SetType.GroupOfSoundfieldGroupsLabel:
                var m = (McaSubDescriptor)set!;
                if (uid == s_mcaLabel) m.Label = IO.ReadUid();
                else if (uid == s_mcaLink) m.LinkId = IO.ReadUid();
                else if (uid == s_soundfieldLink) m.SoundfieldGroup = IO.ReadUid();
                else if (uid == s_groupLink) m.Groups = ReadRefs();
                else if (uid == s_mcaChannel) m.Channel = (int)IO.ReadU32BE();
                else if (uid == s_spokenLanguage) m.Language = IO.ReadStr(size);
                break;
            case SetType.Ffv1SubDescriptor:
                if (uid == s_ffv1ExtraData) ((Ffv1SubDescriptor)set!).ExtraData = ReadBytesPadded(size);
                break;
            case SetType.Track:
                var t = (MxfTrack)set!;
                if (tag == 0x4801) t.Id = (int)IO.ReadU32BE();
                else if (tag == 0x4804) t.Number = IO.ReadU32BE();
                else if (tag == 0x4802) t.Name = ReadUtf16(size);
                else if (tag == 0x4b01) t.EditRate = ReadRational();
                else if (tag == 0x4b02) t.Origin = (long)IO.ReadU64BE();
                else if (tag == 0x4803) t.SequenceRef = IO.ReadUid();
                break;
            case SetType.TimecodeComponent:
                var tc = (TimecodeComponent)set!;
                if (tag == 0x1501) tc.Start = (int)IO.ReadU64BE();
                else if (tag == 0x1502) tc.Rate = new(IO.ReadU16BE(), 1);
                else if (tag == 0x1503) tc.Drop = IO.ReadByte() == 1;
                break;
            case SetType.PulldownComponent:
                if (tag == 0x0d01) ((PulldownComponent)set!).Input = IO.ReadUid();
                break;
            case SetType.CryptoContext:
                if (size != 16) throw Bad("bad cryptographic context tag");
                if (uid == s_cryptoSource) ((CryptoContext)set!).SourceContainer = IO.ReadUid();
                break;
            case SetType.EssenceContainerData:
                var e = (EssenceContainerData)set!;
                if (tag == 0x2701) (e.PackageUl, e.PackageUid) = (IO.ReadUid(), IO.ReadUid());
                else if (tag == 0x3f06) e.IndexSid = (int)IO.ReadU32BE();
                else if (tag == 0x3f07) e.BodySid = (int)IO.ReadU32BE();
                break;
            case SetType.IndexTableSegment:
                var x = (IndexSegment)set!;
                switch (tag)
                {
                    case 0x3F05: x.EditUnitBytes = IO.ReadU32BE(); break;
                    case 0x3F06: x.IndexSid = (int)IO.ReadU32BE(); break;
                    case 0x3F07: x.BodySid = (int)IO.ReadU32BE(); break;
                    case 0x3F0A: ReadIndexEntries(x); break;
                    case 0x3F0B:
                        x.EditRate = ReadRational();
                        if (x.EditRate.Num <= 0 || x.EditRate.Den <= 0) throw Bad("invalid index edit rate");
                        break;
                    case 0x3F0C: x.Start = (long)IO.ReadU64BE(); break;
                    case 0x3F0D: x.Duration = (long)IO.ReadU64BE(); break;
                }
                break;
        }
    }

    private void ReadIndexEntries(IndexSegment s)
    {
        if (s.TemporalOffsets is not null) throw Bad("two index entry arrays in a segment");
        uint n = IO.ReadU32BE();
        if (n > int.MaxValue) throw Bad("too many index entries");
        int length = (int)IO.ReadU32BE();
        if (n != 0 && length < 11) throw Bad("index entries are too small");
        if (n != 0 && IO.Remaining((int)Math.Min(int.MaxValue, n * (long)length - length + 1)) < Math.Min(int.MaxValue, n * (long)length - length + 1)) throw Bad("truncated index entry array");
        s.Count = (int)n;
        s.TemporalOffsets = new sbyte[n];
        s.Flags = new byte[n];
        s.StreamOffsets = new long[n];
        for (int i = 0; i < s.Count; i++)
        {
            s.TemporalOffsets[i] = (sbyte)IO.ReadByte();
            IO.ReadByte();
            s.Flags[i] = (byte)IO.ReadByte();
            s.StreamOffsets[i] = (long)IO.ReadU64BE();
            IO.Skip(length - 11);
        }
    }

    private void ReadJpeg2000(Jpeg2000SubDescriptor d, int size, UInt128 uid)
    {
        if (uid == s_csiz) d.Csiz = IO.ReadU16BE();
        else if (uid == s_rsiz) d.Rsiz = IO.ReadU16BE();
        else if (size >= 11 && uid == s_componentSizing)
        {
            uint count = IO.ReadU32BE(), item = IO.ReadU32BE();
            if (item != 3 || (size - 8) % 3 != 0 || count != (size - 8) / 3) return;
            int depth = 0;
            for (uint i = 0; i < count; i++)
            {
                depth = Math.Max(depth, (IO.ReadByte() & 0x7f) + 1);
                IO.Skip(2);
            }
            (d.Components, d.Depth) = ((int)count, depth);
        }
        else if (MxfTables.Match(uid, s_layout, 16)) d.Layout = IO.ReadUid();
    }

    private void ReadPixelLayout(MxfDescriptor d, int size)
    {
        int r = 0, g = 0, b = 0, xyz = 0;
        var layout = d.PixelLayout;
        Array.Clear(layout);
        for (int i = 0; i < 16 && i + 1 < size; i += 2)
        {
            int code = IO.ReadByte(), value = IO.ReadByte();
            layout[i] = (byte)code;
            layout[i + 1] = (byte)value;
            switch (code)
            {
                case 'R' or 'r': r += value; break;
                case 'G' or 'g': g += value; break;
                case 'B' or 'b': b += value; break;
                case 0xD8 or 0xD9 or 0xDA: xyz = Math.Max(xyz, value); break;
            }
            if (code == 0) break;
        }
        d.RgbDepth = (uint)Math.Max(xyz, Math.Max(r, Math.Max(g, b)));
        if (MxfTables.PixelLayout(layout) is not PixelFormat.None and var f) d.Format = f;
    }

    private void ReadDescriptor(MxfDescriptor d, int tag, int size, UInt128 uid)
    {
        var io = IO;
        switch (tag)
        {
            case 0x3F01: d.Files = ReadRefs(); break;
            case 0x3002: d.Duration = (long)io.ReadU64BE(); break;
            case 0x3004: d.Container = io.ReadUid(); break;
            case 0x3005: d.Codec = io.ReadUid(); break;
            case 0x3006: d.LinkedTrack = (int)io.ReadU32BE(); break;
            case 0x3201 or 0x3D06: d.EssenceCodec = io.ReadUid(); break;
            case 0x3203: d.Width = (int)io.ReadU32BE(); break;
            case 0x3202: d.Height = (int)io.ReadU32BE(); break;
            case 0x320C: d.FrameLayout = io.ReadByte(); break;
            case 0x320E: d.Aspect = ReadRational(); break;
            case 0x3210: d.Trc = io.ReadUid(); break;
            case 0x3212: (d.FieldDominance, d.HasFieldDominance) = (io.ReadByte(), true); break;
            case 0x3217: (d.DisplayF2Offset, d.HasDisplayF2Offset) = ((int)io.ReadU32BE(), true); break;
            case 0x3219: d.Primaries = io.ReadUid(); break;
            case 0x321A: d.Space = io.ReadUid(); break;
            case 0x3301: d.Depth = io.ReadU32BE(); break;
            case 0x3302: d.HorizSub = io.ReadU32BE(); break;
            case 0x3304: (d.Black, d.RangeItems) = (io.ReadU32BE(), d.RangeItems | RangeItems.Black); break;
            case 0x3305: (d.White, d.RangeItems) = (io.ReadU32BE(), d.RangeItems | RangeItems.White); break;
            case 0x3306: (d.Range, d.RangeItems) = (io.ReadU32BE(), d.RangeItems | RangeItems.Range); break;
            case 0x3215: d.SignalStandard = io.ReadByte(); break;
            case 0x3308: d.VertSub = io.ReadU32BE(); break;
            case 0x3D03: d.SampleRate = ReadRational(); break;
            case 0x3D07: d.Channels = (int)io.ReadU32BE(); break;
            case 0x3D01: d.BitsPerSample = (int)io.ReadU32BE(); break;
            case 0x3401: ReadPixelLayout(d, size); break;
            case 0x3406: if (size == 4) (d.MaxRef, d.RangeItems) = (io.ReadU32BE(), d.RangeItems | RangeItems.MaxRef); break;
            case 0x3407: if (size == 4) (d.MinRef, d.RangeItems) = (io.ReadU32BE(), d.RangeItems | RangeItems.MinRef); break;
            default:
                if (uid == s_sonyExtraData) d.ExtraData = ReadBytesPadded(size);
                else if (MxfTables.Prefix(uid, s_mastering, 13)) ReadMastering(d, uid);
                else if (MxfTables.Prefix(uid, s_appleLight, 15))
                {
                    d.Light ??= new byte[8];
                    int item = (int)uid & 255;
                    if (item is 1 or 2) BinaryPrimitives.WriteInt32LittleEndian(d.Light.AsSpan(4 * (item - 1)), io.ReadU16BE());
                }
                else if (uid == s_subDescriptor) d.Subs = ReadRefs();
                break;
        }
    }

    /// <summary>AVMasteringDisplayMetadata: primaries[3][2], white point[2], min and max luminance, two flags.</summary>
    private void ReadMastering(MxfDescriptor d, UInt128 uid)
    {
        if (d.Mastering is null)
        {
            d.Mastering = new byte[88];
            for (int i = 0; i < 10; i++) d.Mastering[8 * i + 4] = 1; // av_mastering_display_metadata_alloc_size: 0/1
        }
        var m = d.Mastering.AsSpan();
        switch ((uint)uid)
        {
            case 0x01010000:
                for (int i = 0; i < 6; i++) Put(m, i, IO.ReadU16BE(), 50000);
                if (m[7 * 8 - 8 + 4] != 0) m[80] = 1;
                break;
            case 0x01020000:
                Put(m, 6, IO.ReadU16BE(), 50000);
                Put(m, 7, IO.ReadU16BE(), 50000);
                m[80] = 1;
                break;
            case 0x01030000:
                Put(m, 9, (int)IO.ReadU32BE(), 10000);
                m[84] = 1;
                break;
            case 0x01040000:
                Put(m, 8, (int)IO.ReadU32BE(), 10000);
                m[84] = 1;
                break;
        }

        static void Put(Span<byte> m, int i, int num, int den)
        {
            BinaryPrimitives.WriteInt32LittleEndian(m[(8 * i)..], num);
            BinaryPrimitives.WriteInt32LittleEndian(m[(8 * i + 4)..], den);
        }
    }

    private void ReadIdentification(int tag, int size)
    {
        switch (tag)
        {
            case 0x3C01: Meta.Set(Metadata, "company_name", ReadUtf16(size)); break;
            case 0x3C02: Meta.Set(Metadata, "product_name", ReadUtf16(size)); break;
            case 0x3C03: Version("product_version_num"); break;
            case 0x3C04: Meta.Set(Metadata, "product_version", ReadUtf16(size)); break;
            case 0x3C05: Uuid("product_uid"); break;
            case 0x3C06:
                if (IO.ReadU64BE() is not 0 and var ts) FormatUtil.SetTimestamp(Metadata, "modification_date", Timestamp(ts));
                break;
            case 0x3C07: Version("toolkit_version_num"); break;
            case 0x3C08: Meta.Set(Metadata, "application_platform", ReadUtf16(size)); break;
            case 0x3C09: Uuid("generation_uid"); break;
            case 0x3C0A: Uuid("uid"); break;
        }

        void Version(string name) => Meta.Set(Metadata, name, string.Create(CultureInfo.InvariantCulture, $"{IO.ReadU16BE()}.{IO.ReadU16BE()}.{IO.ReadU16BE()}.{IO.ReadU16BE()}.{IO.ReadU16BE()}"));

        void Uuid(string name)
        {
            string s = IO.ReadUid().ToString("x32", CultureInfo.InvariantCulture);
            Meta.Set(Metadata, name, $"{s[..8]}-{s[8..12]}-{s[12..16]}-{s[16..20]}-{s[20..]}");
        }
    }

    /// <summary>mxf_timestamp_to_int64.</summary>
    private static long Timestamp(ulong t)
    {
        int year = Math.Clamp((int)(t >> 48), 1, 9999), month = Math.Clamp((int)(t >> 40 & 255) - 1, 0, 11) + 1, day = Math.Clamp((int)(t >> 32 & 255), 1, 31);
        int hour = Math.Clamp((int)(t >> 24 & 255), 0, 23), min = Math.Clamp((int)(t >> 16 & 255), 0, 59), sec = Math.Clamp((int)(t >> 8 & 255), 0, 59), ms = Math.Clamp((int)(t & 255) * 4, 0, 999);
        long days = (new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc) - DateTime.UnixEpoch).Days + day - 1;
        return ((days * 24 + hour) * 60 + min) * 60_000_000 + sec * 1_000_000L + ms * 1000;
    }
}
