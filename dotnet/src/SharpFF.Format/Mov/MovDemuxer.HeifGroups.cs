// Port of the stream groups of HEIF files of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private void ReadAuxC(IOReader pb, MovAtom atom)
    {
        if (atom.Size < 4) return;
        pb.ReadU32BE();
        var d = ReadSize(pb, atom.Size - 4).AsSpan();
        int end = d.IndexOf((byte)0);
        string type = Encoding.ASCII.GetString(end < 0 ? d : d[..end]);
        if (Item(_currentItem) is not { } item) return;
        if (type.Contains("hdrgainmap", StringComparison.OrdinalIgnoreCase)) item.IsGainMap = true;
        else if (type.Contains("urn:mpeg:hevc:2015:auxid:1", StringComparison.Ordinal) || type.Contains("urn:mpeg:mpegB:cicp:systems:auxiliary:alpha", StringComparison.Ordinal)) item.IsAlpha = true;
    }

    /// <summary>heif_read_item_data: all extents of an item that is not a stream, at most max bytes.</summary>
    private byte[] ReadItem(HeifItem item, long max = long.MaxValue)
    {
        if (item.IdatRelative && _idatOffset == 0) throw SharpFFException.InvalidData("missing idat box");
        long total = 0, origin = item.IdatRelative ? _idatOffset : 0, back = IO.Position;
        foreach (var (_, length) in item.Extents) total = length > long.MaxValue - total ? throw SharpFFException.InvalidData("invalid extent") : total + length;
        if (total > int.MaxValue) throw SharpFFException.InvalidData("item too large");
        total = Math.Min(total, max);
        foreach (var (offset, length) in item.Extents)
            if (offset > long.MaxValue - origin || Math.Min(length, total) > IO.Length) throw SharpFFException.InvalidData("item outside of the file");
        if (total > IO.Length) throw SharpFFException.InvalidData("item outside of the file");
        var d = new byte[total];
        int read = 0;
        foreach (var (offset, length) in item.Extents)
        {
            if (read >= total) break;
            int n = (int)Math.Min(length, total - read);
            IO.Seek(offset + origin);
            if (IO.ReadExact(d.AsSpan(read, n)) != n) throw SharpFFException.InvalidData("truncated item");
            read += n;
        }
        IO.Seek(back);
        return d;
    }

    /// <summary>mov_parse_heif_item_references.</summary>
    private void AddItemReferences(HeifItem item, List<SideData> list)
    {
        foreach (int id in item.DescribedBy)
        {
            if (Item(id) is not { } r || r.Type != Bytes.Tag("Exif")) continue;
            try
            {
                if (!IO.CanSeek) throw SharpFFException.NotSupported("Exif metadata with non seekable input");
                var d = ReadItem(r);
                long at = d.Length < 4 ? long.MaxValue : BinaryPrimitives.ReadUInt32BigEndian(d) + 4L;
                item.Exif = (at < d.Length ? Exif.WithoutOrientation(d.AsSpan((int)at)) : null) ?? throw SharpFFException.InvalidData("Unable to parse Exif metadata");
            }
            catch (SharpFFException e) when (!Explode) { Log.Warn(e.Message); }
        }
        ApplyItemReferences(item, list, true);
    }

    /// <summary>mov_apply_heif_item_references. Side data that is there already stays.</summary>
    private static void ApplyItemReferences(HeifItem item, List<SideData> list, bool exif)
    {
        if (exif && item.Exif is { Length: > 0 } e) Add(PacketSideDataType.Exif, e);
        if (item.Rotation != 0 || item.HFlip || item.VFlip) Add(PacketSideDataType.Displaymatrix, DisplayMatrix.Create(-item.Rotation, item.HFlip, item.VFlip));
        if (item.Icc is { Length: > 0 } icc) Add(PacketSideDataType.IccProfile, icc);

        void Add(int type, byte[] data)
        {
            if (!list.Exists(s => s.Type == type)) list.Add(new(type, data));
        }
    }

    /// <summary>mov_parse_tiles: pictures that are put together from others.</summary>
    private void ParseTiles()
    {
        foreach (var (item, ids) in _heifGroups)
        {
            if (item.Type != Bytes.Tag("grid") && item.Type != Bytes.Tag("iovl")) continue;
            var g = new StreamGroup(StreamGroupType.TileGrid, item.Id) { Grid = new() };
            var tiles = new HeifItem[ids.Length];
            var entries = new int[ids.Length];
            int n = 0;
            for (; n < ids.Length; n++)
            {
                int id = ids[n];
                if (Item(id) is not { Stream: { } st } tile)
                {
                    Log.Warn($"HEIF item id {id} referenced by grid id {item.Id} doesn't exist or doesn't reference a stream");
                    break;
                }
                tiles[n] = tile;
                entries[n] = g.StreamIndexes.IndexOf(st.Index);
                if (entries[n] < 0)
                {
                    entries[n] = g.StreamIndexes.Count;
                    g.StreamIndexes.Add(st.Index);
                }
                if (id != _primaryItem) st.Disposition |= Disposition.Dependent;
            }
            if (n < ids.Length) continue;
            if (!IO.CanSeek) throw SharpFFException.NotSupported("image grid with non seekable input");
            if (item.Type == Bytes.Tag("grid")) ReadGrid(item, tiles, entries, g.Grid);
            else ReadOverlay(item, entries, g.Grid);
            AddItemReferences(item, g.SideData);
            SetTitle(g, item);
            item.Group = g;
            StreamGroups.Add(g);
        }
    }

    private void SetTitle(StreamGroup g, HeifItem item)
    {
        if (item.Name is { } name) Meta.Set(g.Metadata, "title", name);
        if (item.Id == _primaryItem) g.Disposition |= Disposition.Default;
    }

    private ref struct GridReader(ReadOnlySpan<byte> d)
    {
        private ReadOnlySpan<byte> _d = d;
        public bool Wide;
        /// <summary>Zero after the end, like avio.</summary>
        private uint Take(int n)
        {
            uint v = 0;
            for (int i = 0; i < n; i++) v = v << 8 | (i < _d.Length ? _d[i] : 0u);
            _d = _d[Math.Min(n, _d.Length)..];
            return v;
        }
        public int U8() => (int)Take(1);
        public int U16() => (int)Take(2);
        public int Size() => (int)Take(Wide ? 4 : 2);
    }

    private void ReadGrid(HeifItem item, HeifItem[] tiles, int[] entries, TileGrid g)
    {
        var r = new GridReader(ReadItem(item, 12));
        r.U8();
        r.Wide = (r.U8() & 1) != 0;
        int rows = r.U8() + 1, columns = r.U8() + 1;
        (g.Width, g.Height) = (r.Size(), r.Size());
        if (tiles.Length != rows * columns) throw SharpFFException.InvalidData("wrong number of tiles in an image grid");
        long width = 0, height = 0;
        for (int i = 0; i < columns; i++) width += tiles[i].Width;
        for (int i = 0; i < tiles.Length; i += columns) height += tiles[i].Height;
        if (width is <= 0 or > int.MaxValue || height is <= 0 or > int.MaxValue) throw SharpFFException.InvalidData("invalid size of an image grid");
        (g.CodedWidth, g.CodedHeight) = ((int)width, (int)height);
        g.Tiles = new (int, int, int)[tiles.Length];
        int k = 0;
        long y = 0;
        while (y < height)
        {
            int left = k;
            long x = 0;
            while (x < width)
            {
                if (k == tiles.Length) throw NonUniform();
                g.Tiles[k] = (entries[k], (int)x, (int)y);
                x += tiles[k++].Width;
            }
            if (x > width) throw NonUniform();
            y += tiles[left].Height;
        }
        if (y > height || k != tiles.Length) throw NonUniform();

        static SharpFFException NonUniform() => SharpFFException.InvalidData("Non uniform HEIF tiles");
    }

    private void ReadOverlay(HeifItem item, int[] entries, TileGrid g)
    {
        var r = new GridReader(ReadItem(item, 18 + entries.Length * 8L));
        r.U8();
        r.Wide = (r.U8() & 1) != 0;
        for (int i = 0; i < 4; i++) g.Background = g.Background << 8 | (byte)r.U16(); // C keeps the low bytes
        g.Width = g.CodedWidth = r.Size();
        g.Height = g.CodedHeight = r.Size();
        g.Tiles = new (int, int, int)[entries.Length];
        for (int i = 0; i < entries.Length; i++) g.Tiles[i] = (entries[i], r.Size(), r.Size());
    }

    // ----- gain maps and alpha -----

    /// <summary>mov_parse_heif_layered_video.</summary>
    private void ParseLayeredVideo()
    {
        foreach (var (item, ids) in _heifGroups) if (item.Type == Bytes.Tag("tmap")) ParseToneMap(item, ids);
        foreach (var item in _items)
            for (int i = 0; i < item.BelongsTo.Count; i++)
            {
                var (type, id) = item.BelongsTo[i];
                if (type != Bytes.Tag("auxl") || Item(id) is not { } main) continue;
                if (item.IsAlpha) AddLayers(StreamGroupType.Alpha, main, item, true);
                else if (item.IsGainMap) ParseAppleGainMap(main, item);
            }
    }

    private static List<SideData> SideDataOf(HeifItem item) => item.Stream is { } st ? st.Par.SideData : item.Group!.SideData;

    private static void AddLayer(StreamGroup g, HeifItem item)
    {
        if (item.Stream is not { } st)
        {
            if (g.Children.ContainsValue(item.Group!)) throw SharpFFException.InvalidData("the same item twice in a stream group");
            g.Add(item.Group!);
        }
        else if (g.StreamIndexes.Contains(st.Index)) throw SharpFFException.InvalidData("the same item twice in a stream group");
        else g.StreamIndexes.Add(st.Index);
    }

    /// <summary>The group of a picture and one that belongs to it; null when one of them is not there.</summary>
    private StreamGroup? AddLayers(StreamGroupType type, HeifItem main, HeifItem extra, bool exif)
    {
        if (extra.Stream is null && extra.Group is null || main.Stream is null && main.Group is null)
        {
            Log.Warn($"HEIF item id {extra.Id} or its base doesn't reference a stream or group");
            return null;
        }
        var g = new StreamGroup(type, extra.Id) { Width = main.Width, Height = main.Height, EnhancementIndex = 1 };
        AddLayer(g, main);
        AddLayer(g, extra);
        StreamGroups.Add(g);
        ApplyItemReferences(main, g.SideData, exif);
        return g;
    }

    private static void SetSideData(List<SideData> list, SideData s)
    {
        int i = list.FindIndex(x => x.Type == s.Type);
        if (i >= 0) list[i] = s; else list.Add(s);
    }

    /// <summary>mov_parse_heif_layered_video_auxl_gmap: Apple keeps the headroom in the Exif data of the main picture.</summary>
    private void ParseAppleGainMap(HeifItem main, HeifItem map)
    {
        if (map.Stream is null && map.Group is null || main.Exif is not { Length: > 0 } exif) return;
        double headroom = Exif.AppleHeadroom(exif);
        if (!(headroom > 0) || AddLayers(StreamGroupType.GainMap, main, map, false) is null) return;
        var q = Rational.FromDouble(headroom, int.MaxValue);
        var p = new GainMapParams { UseBaseColorSpace = true, AlternateHeadroom = q };
        (p.Channels[1], p.Channels[3], p.Channels[4]) = (q, new(0, 1), new(0, 1));
        SetSideData(SideDataOf(map), new(PacketSideDataType.GainMapParams, p.ToSideData()));
    }

    /// <summary>mov_parse_heif_layered_video_tmap.</summary>
    private void ParseToneMap(HeifItem item, int[] ids)
    {
        if (!IO.CanSeek)
        {
            Log.Warn("tmap box with non seekable input");
            return;
        }
        var g = new StreamGroup(StreamGroupType.GainMap, item.Id) { Width = item.Width, Height = item.Height };
        var layers = new HeifItem[ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            if (Item(ids[i]) is not { } l || l.Stream is null && l.Group is null)
            {
                Log.Warn($"HEIF item id {ids[i]} from tmap id {item.Id} doesn't exist or doesn't reference a stream");
                return;
            }
            layers[i] = l;
            AddLayer(g, l);
            if (!l.Hidden) continue;
            if (l.Stream is { } st) st.Disposition |= Disposition.Dependent;
            else l.Group!.Disposition |= Disposition.Dependent;
        }
        var d = ReadItem(item);
        if (d.Length < 1) throw SharpFFException.InvalidData("empty tmap");
        if (GainMapParams.FromIso(d.AsSpan(1)) is not { } p)
        {
            if ((Detect & (ErrorDetection.Compliant | ErrorDetection.Explode)) != 0) throw SharpFFException.InvalidData("Invalid ISO 21496-1 gain map payload");
            Log.Error("Invalid ISO 21496-1 gain map payload");
            return;
        }
        StreamGroups.Add(g);
        for (int i = 0; i < layers.Length; i++)
        {
            var l = layers[i];
            if (!l.Hidden) continue;
            g.EnhancementIndex = i;
            SetSideData(SideDataOf(l), new(PacketSideDataType.GainMapParams, p.ToSideData()));
            // not another group for the same pair
            int k = l.BelongsTo.FindIndex(r => r.Type == Bytes.Tag("auxl") && Item(r.Id) == layers[1 - i]);
            if (k >= 0) l.BelongsTo.RemoveAt(k);
            break;
        }
        AddItemReferences(item, g.SideData);
        SetTitle(g, item);
        item.Group = g;
    }
}
