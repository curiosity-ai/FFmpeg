// Port of the HEIF item handling of libavformat/mov.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

/// <summary>HEIFItem: a picture, or something that belongs to pictures.</summary>
internal sealed class HeifItem
{
    public int Id = -1, Width, Height, Rotation;
    public uint Type;
    public string? Name;
    public MediaStream? Stream;
    public List<(long Offset, long Length)> Extents = [];
    public bool IdatRelative, ImpliedLength, HFlip, VFlip;
    public byte[]? Icc, Exif;
    public bool Hidden, IsAlpha, IsGainMap;
    /// <summary>Items that describe this one, and (as type and id) those that this one belongs to.</summary>
    public List<int> DescribedBy = [];
    public List<(uint Type, int Id)> BelongsTo = [];
    /// <summary>The derived picture that this item stands for.</summary>
    public StreamGroup? Group;
}

internal sealed partial class MovDemuxer
{
    private const int MaxItems = 1 << 16;
    private readonly List<HeifItem> _items = [];
    /// <summary>Lists of references: the pictures that make up a derived one.</summary>
    private readonly List<(HeifItem Item, int[] Ids)> _heifGroups = [];
    /// <summary>nb_heif_item: items have to fit in the number that a box announced.</summary>
    private int _itemLimit;
    private bool _foundIloc, _foundIinf;
    private int _primaryItem = -1, _currentItem = -1;
    private long _idatOffset, _idatSize;

    private HeifItem? Item(int id) => _items.Find(x => x.Id == id);

    private HeifItem ItemOrNew(int id)
    {
        if (Item(id) is { } old) return old;
        if (_items.Count >= _itemLimit) throw SharpFFException.InvalidData("more items than announced");
        var item = new HeifItem { Id = id };
        _items.Add(item);
        return item;
    }

    private static long ReadSized(IOReader pb, int size) => size switch
    {
        0 => 0, 1 => pb.ReadByte(), 2 => pb.ReadU16BE(), 4 => pb.ReadU32BE(), 8 when (long)pb.ReadU64BE() is >= 0 and long v => v, _ => throw SharpFFException.InvalidData("invalid field size"),
    };

    private void ReadPitm(IOReader pb)
    {
        pb.ReadU32BE();
        _primaryItem = pb.ReadU16BE();
    }

    private void ReadIloc(IOReader pb, MovAtom atom)
    {
        if (_foundIloc) return;
        long start = pb.Position;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        int sizes = pb.ReadU16BE(), offsetSize = sizes >> 12, lengthSize = sizes >> 8 & 15, baseSize = sizes >> 4 & 15;
        if (version != 0 && (sizes & 15) != 0) throw SharpFFException.NotSupported("iloc: index_size != 0");
        long count = version < 2 ? pb.ReadU16BE() : pb.ReadU32BE();
        if (count > Math.Min(atom.Size, MaxItems)) throw SharpFFException.InvalidData("too many items in iloc");
        _itemLimit = Math.Max(_itemLimit, (int)count);
        for (int i = 0; i < count; i++)
        {
            int id = version < 2 ? pb.ReadU16BE() : (int)pb.ReadU32BE(), method = version > 0 ? pb.ReadU16BE() & 15 : 0;
            if (pb.Eof) throw SharpFFException.InvalidData("truncated iloc");
            if (method > 1) throw SharpFFException.NotSupported($"iloc offset type {method}");
            pb.ReadU16BE();
            long origin = ReadSized(pb, baseSize), left = atom.Size - (pb.Position + 2 - start);
            int extents = pb.ReadU16BE();
            if (extents > (offsetSize + lengthSize != 0 ? left / (offsetSize + lengthSize) : 1)) throw SharpFFException.InvalidData("too many extents in iloc");
            var item = ItemOrNew(id);
            if (method == 1) item.IdatRelative = true;
            (item.Extents, item.ImpliedLength) = ([], false);
            var list = item.Extents;
            for (int k = 0; k < extents; k++)
            {
                long offset = ReadSized(pb, offsetSize), length = ReadSized(pb, lengthSize);
                if (origin > long.MaxValue - offset) throw SharpFFException.InvalidData("invalid extent");
                offset += origin;
                if (length == 0)
                {
                    if (k != extents - 1) throw SharpFFException.InvalidData("only the last extent may have an implied length");
                    item.ImpliedLength = true;
                }
                if (list.Count > 0)
                {
                    var last = list[^1];
                    if (last.Length > long.MaxValue - last.Offset) throw SharpFFException.InvalidData("invalid extent");
                    if (last.Offset + last.Length == offset)
                    {
                        if (length > long.MaxValue - last.Length) throw SharpFFException.InvalidData("invalid extent");
                        list[^1] = (last.Offset, last.Length + length);
                        continue;
                    }
                }
                list.Add((offset, length));
            }
            if (list.Count == 0) list.Add((origin, 0));
        }
        _foundIloc = true;
    }

    private void ReadIinf(IOReader pb, MovAtom atom)
    {
        if (_foundIinf) return;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        long count = version != 0 ? pb.ReadU32BE() : pb.ReadU16BE(), size = atom.Size - (version != 0 ? 8 : 6);
        if (count > Math.Min(atom.Size, MaxItems) || size < 0) throw SharpFFException.InvalidData("too many items in iinf");
        _itemLimit = Math.Max(_itemLimit, (int)count);
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            long n = pb.ReadU32BE();
            uint type = pb.ReadU32LE();
            if (pb.Eof || n < 8 || n > size || type != Bytes.Tag("infe")) throw SharpFFException.InvalidData("invalid item information");
            size -= n;
            found |= ReadInfe(pb, n - 8);
        }
        _foundIinf = found;
    }

    private bool ReadInfe(IOReader pb, long size)
    {
        if (size < 4) throw SharpFFException.InvalidData("infe too small");
        int version = pb.ReadByte();
        bool hidden = (pb.ReadU24BE() & 1) != 0;
        size -= 4;
        if (version < 2)
        {
            pb.Skip(size);
            return false;
        }
        int id = version > 2 ? (int)pb.ReadU32BE() : pb.ReadU16BE();
        pb.ReadU16BE();
        uint type = pb.ReadU32LE();
        size -= 8;
        if (size < 1) throw SharpFFException.InvalidData("infe too small");
        // the name ends with a zero, or with the box
        var name = new MemoryStream();
        for (; size > 0; size--)
        {
            int c = pb.ReadByte();
            if (pb.Eof) throw SharpFFException.InvalidData("truncated infe");
            if (c != 0) name.WriteByte((byte)c);
            else
            {
                size--;
                break;
            }
        }
        if (size > 0) pb.Skip(size);
        var item = ItemOrNew(id);
        (item.Name, item.Type) = (name.Length > 0 ? Encoding.UTF8.GetString(name.GetBuffer(), 0, (int)name.Length) : null, type);
        item.Hidden = hidden;
        if (type == Bytes.Tag("av01") || type == Bytes.Tag("jpeg") || type == Bytes.Tag("hvc1")) AddItemStream(item);
        return true;
    }

    /// <summary>heif_add_stream: a track with one sample.</summary>
    private void AddItemStream(HeifItem item)
    {
        var st = NewStream();
        item.Stream = st;
        st.Id = item.Id;
        var sc = new MovTrack { FfIndex = st.Index, Id = item.Id, LastEditDts = FFConst.NoPts, LastShownDts = FFConst.NoPts, Current = new(-1, 0), TimeScale = 1, Readable = true };
        st.Tag = sc;
        st.Par.CodecType = MediaType.Video;
        st.Par.CodecId = FindCodecId(st, item.Type);
        st.AvgFrameRate = st.TimeBase = new(1, 1);
        st.FrameCount = 1;
        (sc.Stsc, sc.StscCount) = ([new() { First = 1, Count = 1, Id = 1 }], 1);
        (sc.ChunkOffsets, sc.ChunkCount) = (new long[1], 1);
        (sc.Stts, sc.SttsCount) = ([new(1, 0)], 1);
    }

    private void ReadIref(IOReader pb, MovAtom atom)
    {
        int version = pb.ReadByte();
        pb.ReadU24BE();
        if (version > 1) return;
        for (long size = atom.Size - 4; size != 0;)
        {
            long next = pb.Position, n = pb.ReadU32BE();
            if (n < 14 || n > size) throw SharpFFException.InvalidData("invalid item reference");
            next += n;
            uint type = pb.ReadU32LE();
            int id = Id(), width = version != 0 ? 4 : 2;
            if (type == Bytes.Tag("dimg")) ReadDimg(id, n - 8 - width - 2, width);
            else if (type == Bytes.Tag("cdsc")) ReadDescription(id, n - 8 - width - 2, width);
            else if (type == Bytes.Tag("auxl") || type == Bytes.Tag("thmb")) ReadAuxiliary(type, id);
            size -= n;
            pb.Seek(next);
        }

        int Id() => version != 0 ? (int)pb.ReadU32BE() : pb.ReadU16BE();

        void ReadDescription(int from, long bytes, int width)
        {
            if (Item(from) is null) throw SharpFFException.InvalidData("reference from a missing item");
            int entries = pb.ReadU16BE();
            if (entries * (long)width > bytes) throw SharpFFException.InvalidData("invalid cdsc reference");
            for (int i = 0; i < entries; i++)
            {
                var item = Item(Id());
                if (pb.Eof) throw SharpFFException.InvalidData("truncated cdsc reference");
                item?.DescribedBy.Add(from);
            }
        }

        void ReadAuxiliary(uint type, int from)
        {
            var item = Item(from) ?? throw SharpFFException.InvalidData("reference from a missing item");
            if (pb.ReadU16BE() != 1) return;
            int to = Id();
            if (pb.Eof) throw SharpFFException.InvalidData("truncated item reference");
            if (Item(to) is not null) item.BelongsTo.Add((type, to));
        }

        void ReadDimg(int from, long bytes, int width)
        {
            if (_heifGroups.Exists(g => g.Item.Id == from)) throw SharpFFException.InvalidData("more than one dimg reference box");
            var item = Item(from) ?? throw SharpFFException.InvalidData("dimg reference from a missing item");
            bool map = item.Type == Bytes.Tag("tmap");
            if (!map && item.Type != Bytes.Tag("grid") && item.Type != Bytes.Tag("iovl")) return;
            int entries = pb.ReadU16BE();
            if (entries == 0 || entries * (long)width > bytes) throw SharpFFException.InvalidData("invalid dimg reference");
            if (map && entries != 2) return;
            var ids = new int[entries];
            for (int i = 0; i < entries; i++) ids[i] = Id();
            if (pb.Eof) throw SharpFFException.InvalidData("truncated dimg reference");
            _heifGroups.Add((item, ids));
        }
    }

    /// <summary>mov_read_iprp: a list of property boxes, and their association with items.</summary>
    private void ReadIprp(IOReader pb, MovAtom atom)
    {
        var props = new List<(uint Type, byte[] Data)>();
        long size = Box("ipco");
        while (size >= 8)
        {
            long n = pb.ReadU32BE();
            uint type = pb.ReadU32LE();
            if (n > size || n < 8) break;
            props.Add((type, ReadSize(pb, n - 8)));
            size -= n;
        }
        if (size != 0) throw SharpFFException.InvalidData("invalid ipco");

        size = Box("ipma");
        int version = pb.ReadByte();
        uint flags = pb.ReadU24BE(), count = pb.ReadU32BE();
        size -= 8;
        try
        {
            for (uint i = 0; i < count; i++)
            {
                int id = version != 0 ? (int)pb.ReadU32BE() : pb.ReadU16BE(), n = pb.ReadByte();
                size -= (version != 0 ? 5 : 3) + n * (1 + (flags & 1));
                if (pb.Eof || size < 0) throw SharpFFException.InvalidData("invalid ipma");
                for (; n > 0; n--)
                {
                    int index = pb.ReadByte() & 0x7f;
                    if ((flags & 1) != 0) index = index << 8 | pb.ReadByte();
                    if (index == 0) continue;
                    if (index > props.Count) throw SharpFFException.InvalidData("association with a missing property");
                    var (type, data) = props[index - 1];
                    _currentItem = id;
                    using var sub = new IOReader(new MemoryStream(data));
                    Parse(sub, new(type, data.Length));
                }
            }
        }
        finally { _currentItem = -1; }
        if (size != 0) throw SharpFFException.InvalidData("invalid ipma");

        long Box(string name)
        {
            long n = pb.ReadU32BE();
            uint type = pb.ReadU32LE();
            if (n <= 8 || n > atom.Size || type != Bytes.Tag(name)) throw SharpFFException.InvalidData($"expected {name}");
            atom.Size -= n;
            return n - 8;
        }
    }

    private void ReadIspe(IOReader pb)
    {
        pb.ReadU32BE();
        uint w = pb.ReadU32BE(), h = pb.ReadU32BE();
        if (w is 0 or > int.MaxValue || h is 0 or > int.MaxValue) throw SharpFFException.InvalidData("invalid item dimensions");
        if (Item(_currentItem) is { } item) (item.Width, item.Height) = ((int)w, (int)h);
    }

    private void ReadIrot(IOReader pb)
    {
        int angle = pb.ReadByte() & 3;
        if (Item(_currentItem) is { } item) item.Rotation = angle * 90;
    }

    private void ReadImir(IOReader pb)
    {
        bool axis = (pb.ReadByte() & 1) != 0;
        if (Item(_currentItem) is { } item) (item.HFlip, item.VFlip) = (axis, !axis);
    }

    /// <summary>mov_parse_heif_items: the samples of the item tracks.</summary>
    private void ParseHeifItems()
    {
        foreach (var item in _items)
        {
            if (!item.ImpliedLength) continue;
            if (item.IdatRelative && _idatOffset == 0) throw SharpFFException.InvalidData("missing idat box");
            long container = item.IdatRelative ? _idatSize : IO.Length, offset = item.Extents[^1].Offset;
            if (container < 0 || offset > container) throw SharpFFException.InvalidData("item outside of the file");
            item.Extents[^1] = (offset, container - offset);
        }
        foreach (var item in _items)
        {
            if (item.Stream is not { } st) continue;
            if (item.IdatRelative && _idatOffset == 0) throw SharpFFException.InvalidData("missing idat box");
            if (item.Extents.Count == 0) throw SharpFFException.InvalidData("item without a location");
            var sc = Track(st);
            long origin = item.IdatRelative ? _idatOffset : 0, total = 0;
            (st.Par.Width, st.Par.Height) = (item.Width, item.Height);
            for (int i = 0; i < item.Extents.Count; i++)
            {
                var (offset, length) = item.Extents[i];
                if (length > 0x1FFFFFFF - total || origin > long.MaxValue - offset) throw SharpFFException.InvalidData("item too large");
                total += length;
                item.Extents[i] = (offset + origin, length);
            }
            if (total == 0) throw SharpFFException.InvalidData("empty item");
            sc.SampleSize = sc.StszSampleSize = (uint)total;
            sc.SampleCount = 1;
            if (item.Extents.Count > 1) sc.Extents = item.Extents;
            sc.ChunkOffsets[0] = item.Extents[0].Offset;
            AddItemReferences(item, st.Par.SideData);
            if (item.Name is { } name) Meta.Set(st.Metadata, "title", name);
            if (item.Id == _primaryItem) st.Disposition |= Disposition.Default;
            if (st.Par.CodecId == CodecId.Av1 && st.Par.ExtraData.Length >= 4) SetAv1Format(st.Par);
            BuildIndex(st, sc);
        }
        ParseTiles();
        ParseLayeredVideo();
    }

    /// <summary>What C learns from its AV1 decoder: these streams are not parsed.</summary>
    private static void SetAv1Format(CodecParameters par)
    {
        byte[] d = par.ExtraData;
        if (d[0] != 0x81) return;
        (par.Profile, par.Level) = (d[1] >> 5, d[1] & 31);
        int depth = 8 + (d[2] >> 5 & 2) + (d[2] >> 4 & 2);
        string bits = depth == 8 ? "" : $"{depth}";
        par.PixelFormat = PixelFormats.FromName((d[2] & 0x10) != 0 ? $"gray{bits}" : $"yuv4{((d[2] & 8) == 0 ? "44" : (d[2] & 4) == 0 ? "22" : "20")}p{bits}");
    }

    /// <summary>Reads a sample that is stored in several places.</summary>
    private void ReadExtents(List<(long Offset, long Length)> extents, Packet pkt, int size)
    {
        long total = 0;
        foreach (var (offset, length) in extents) if (offset < 0 || length > IO.Remaining(0) + IO.Position - offset) throw SharpFFException.InvalidData("item outside of the file");
        var d = pkt.Alloc(size);
        pkt.Position = extents[0].Offset;
        foreach (var (offset, length) in extents)
        {
            int n = (int)Math.Min(length, size - total);
            if (n <= 0) break;
            IO.Seek(offset);
            if (IO.ReadExact(d.Slice((int)total, n)) != n) throw SharpFFException.InvalidData("truncated item");
            total += n;
        }
    }
}
