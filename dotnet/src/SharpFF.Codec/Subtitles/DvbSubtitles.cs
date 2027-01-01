// Port of libavcodec/dvbsub_parser.c, dvbsubdec.c and dvbsubenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>Joins the PES packets of a display set; a new timestamp starts a new one.</summary>
internal sealed class DvbSubParser : Parser
{
    private readonly byte[] _buf = new byte[65536];
    private int _start, _index;
    private bool _inPacket;

    public override bool UsesTimestamps => true;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = input;
        var d = input;
        if (LastPts != Pts && Pts != FFConst.NoPts)
        {
            _start = _index = 0;
            if (d.Length < 2 || d[0] != 0x20 || d[1] != 0) return input.Length;
            d = d[2..];
            _inPacket = true;
        }
        else if (_start != 0)
        {
            _buf.AsSpan(_start, _index - _start).CopyTo(_buf);
            (_start, _index) = (0, _index - _start);
        }
        if (d.Length > _buf.Length - _index || !_inPacket) return input.Length;
        d.CopyTo(_buf.AsSpan(_index));
        _index += d.Length;
        int p = 0;
        while (p < _index)
        {
            if (_buf[p] != 0x0f)
            {   // 0xff ends the data
                if (_buf[p] != 0xff) Log.Error("Junk in packet");
                _index = p;
                _inPacket = false;
                break;
            }
            if (_index - p < 6) break;
            int len = BinaryPrimitives.ReadUInt16BigEndian(_buf.AsSpan(p + 4)) + 6;
            if (len > _index - p) break;
            p += len;
        }
        if (p > 0)
        {
            frame = _buf.AsSpan(0, p);
            _start = p;
        }
        if (Pts == FFConst.NoPts) Pts = LastPts;
        return input.Length;
    }

    public override void Reset() => (_start, _index, _inPacket) = (0, 0, false);
}

internal sealed class DvbSubtitleDecoder : SubtitleDecoder
{
    /// <summary>Bytes of pixel data that one packet may decode; objects can be used several times.</summary>
    private const int MaxWork = 1 << 24;

    private sealed class Clut
    {
        public int Version = -1;
        public uint[] Colors4 = [0, 0xffffffff, 0xff000000, 0xff7f7f7f], Colors16 = new uint[16], Colors256 = new uint[256];

        public Clut()
        {
            static uint Mix(int i, int low, int high, uint alpha, int add) =>
                alpha << 24 | Part(i, 1, low, high, add) << 16 | Part(i, 2, low, high, add) << 8 | Part(i, 4, low, high, add);
            static uint Part(int i, int bit, int low, int high, int add) => (uint)(add + ((i & bit) != 0 ? low : 0) + ((i & bit << 4) != 0 ? high : 0));
            for (int i = 1; i < 16; i++) Colors16[i] = Mix(i, i < 8 ? 255 : 127, 0, 255, 0);
            for (int i = 1; i < 256; i++)
                Colors256[i] = i < 8 ? Mix(i, 255, 0, 63, 0) : (i & 0x88) switch
                {
                    0 => Mix(i, 85, 170, 255, 0), 8 => Mix(i, 85, 170, 127, 0), 0x80 => Mix(i, 43, 85, 255, 127), _ => Mix(i, 43, 85, 255, 0),
                };
        }
    }

    private sealed class Display(Region region, int objectId, int x, int y)
    {
        public readonly Region Region = region;
        public readonly int ObjectId = objectId, X = x, Y = y;
    }

    private sealed class Region
    {
        public int W, H, Depth, Clut, Background;
        public byte[] Pixels = [];
        public uint[]? Computed;
        public bool ComputedValid, Dirty;
        public readonly List<Display> Displays = [];
    }

    private static readonly Clut s_default = new();
    private readonly int _composition = -1, _ancillary = -1, _computeClut;
    private readonly bool _computeEnd;
    private readonly Region?[] _regions = new Region?[256];
    private readonly Clut?[] _cluts = new Clut?[256];
    /// <summary>Where each object is shown; objects without a place do not exist.</summary>
    private readonly Dictionary<int, List<Display>> _objects = [];
    /// <summary>The regions of the page, the last one of the segment first.</summary>
    private readonly List<(int Region, int X, int Y)> _page = [];
    private int _version = -1, _timeout, _displayVersion = -1, _offsetX, _offsetY, _work;
    private long _previousStart = FFConst.NoPts;
    private int[]? _counts;

    public DvbSubtitleDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        _computeEnd = o.GetBool("compute_edt", 0) != 0;
        _computeClut = o.GetValueOrDefault("compute_clut") is "-2" ? -2 : o.GetBool("compute_clut", -1, true); // a boolean with more values
        int stream = o.GetInt("dvb_substream", -1, -1, 63);
        if (stream < 0) return;
        ReadOnlySpan<byte> x = par.ExtraData;
        if (x.Length < 4 || x.Length % 5 != 0 && x.Length != 4)
        {
            Log.Warn("Invalid DVB subtitles stream extradata!");
            return;
        }
        if (x.Length > 5 * stream + 2 + 1) x = x[(5 * stream)..];
        else Log.Warn($"Selected DVB subtitles sub-stream {stream} is not available");
        (_composition, _ancillary) = (BinaryPrimitives.ReadUInt16BigEndian(x), BinaryPrimitives.ReadUInt16BigEndian(x[2..]));
    }

    protected override bool Decode(Packet pkt, Subtitle sub)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (d.Length <= 6 || d[0] != 0x0f) throw SharpFFException.InvalidData("dvbsub: incomplete or broken packet");
        bool got = false, page = false, region = false, obj = false, end = false, ok = true;
        _work = 0;
        while (ok && d.Length >= 6 && d[0] == 0x0f)
        {
            int type = d[1], id = BinaryPrimitives.ReadUInt16BigEndian(d[2..]), len = BinaryPrimitives.ReadUInt16BigEndian(d[4..]);
            d = d[6..];
            if (len > d.Length) throw SharpFFException.InvalidData("dvbsub: incomplete or broken packet");
            if (id == _composition || id == _ancillary || _composition == -1 || _ancillary == -1)
            {
                var s = d[..len];
                switch (type)
                {
                    case 0x10: (ok, page) = (ParsePage(s, sub, ref got), true); break;
                    case 0x11: (ok, region) = (ParseRegion(s), true); break;
                    case 0x12: ParseClut(d, len); break;
                    case 0x13: (ok, obj) = (ParseObject(s), true); break;
                    case 0x14: ok = ParseDisplayDefinition(s); break;
                    case 0x80:
                        if (!_computeEnd) Save(sub, ref got);
                        end = true;
                        break;
                }
            }
            if (ok) d = d[len..];
        }
        // some streams do not send the end of the display set
        if (ok && page && region && obj && !end && !_computeEnd) Save(sub, ref got);
        if (_computeEnd) (_previousStart, sub.Pts) = (sub.Pts, _previousStart);
        return got;
    }

    /// <summary>save_subtitle_set.</summary>
    private void Save(Subtitle sub, ref bool got)
    {
        if (sub.Rects.Count > 0)
        {
            Log.Warn("dvbsub: different version of segment asked twice");
            return;
        }
        if (!_computeEnd) (sub.EndDisplayTime, got) = ((uint)(_timeout * 1000), true);
        else if (_previousStart != FFConst.NoPts)
            (sub.EndDisplayTime, got) = ((uint)(MathUtil.RescaleQ(sub.Pts - _previousStart, new(1, FFConst.TimeBase), new(1, 1000)) - 1), true);
        for (int i = _page.Count; --i >= 0;)
        {
            var (id, x, y) = _page[i];
            if (_regions[id] is not { Dirty: true } r) continue;
            var clut = _cluts[r.Clut] ?? s_default;
            var rect = new SubtitleRect
            {
                Type = SubtitleType.Bitmap, X = x + _offsetX, Y = y + _offsetY, W = r.W, H = r.H, NbColors = 1 << r.Depth, Data = [.. r.Pixels], Palette = new uint[256],
            };
            (r.Depth == 2 ? clut.Colors4 : r.Depth == 8 ? clut.Colors256 : clut.Colors16).AsSpan(0, 1 << r.Depth).CopyTo(rect.Palette);
            if (clut == s_default && _computeClut < 0 || _computeClut == 1)
            {
                if (!r.ComputedValid)
                {
                    ComputeClut(r.Computed ??= new uint[256], rect);
                    r.ComputedValid = true;
                }
                r.Computed!.CopyTo(rect.Palette, 0);
            }
            sub.Rects.Add(rect);
        }
    }

    /// <summary>compute_default_clut: guesses grey levels from which colours are next to each other.</summary>
    private void ComputeClut(uint[] clut, SubtitleRect r)
    {
        int w = r.W, h = r.H, n = 0;
        var d = r.Data;
        var pairs = _counts ??= new int[257 * 256]; // [neighbour + 1, colour]; neighbour -1 is the border
        pairs.AsSpan().Clear();
        Span<int> counts = stackalloc int[256], scores = stackalloc int[256];
        counts.Clear();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, v = d[i];
                int left = x > 0 ? d[i - 1] : -1, right = x + 1 < w ? d[i + 1] : -1, top = y > 0 ? d[i - w] : -1, bottom = y + 1 < h ? d[i + w] : -1;
                if (v != left || v != right || v != top || v != bottom) counts[v]++;
                pairs[(left + 1) * 256 + v]++;
                pairs[(right + 1) * 256 + v]++;
                pairs[(top + 1) * 256 + v]++;
                pairs[(bottom + 1) * 256 + v]++;
            }
        for (int i = 0; i < 256; i++) pairs[(i + 1) * 256 + i] = 0;
        pairs.AsSpan(0, 256).CopyTo(scores);
        Span<bool> done = stackalloc bool[256];
        Span<byte> order = stackalloc byte[256];
        done.Clear();
        for (; n < 256; n++)
        {
            int bestScore = 0, best = 0;
            for (int x = 0; x < 256; x++)
                if (!done[x] && scores[x] != 0 && (int)(1024L * scores[x] / counts[x]) is var score && score > bestScore) (bestScore, best) = (score, x);
            if (bestScore == 0) break;
            done[best] = true;
            order[n] = (byte)best;
            for (int x = 0; x < 256; x++) scores[x] += pairs[(best + 1) * 256 + x];
        }
        int count = Math.Max(n - 1, 1);
        for (int i = 0; i < n; i++)
        {
            uint v = (uint)(i * 255 / count);
            clut[order[i]] = v << 24 | v / 2 << 16 | v << 8 | v / 2;
        }
    }

    private bool ParsePage(ReadOnlySpan<byte> s, Subtitle sub, ref bool got)
    {
        if (s.Length < 1) return false;
        int info = s.At(1), version = info >> 4, state = info >> 2 & 3;
        if (_version == version) return true;
        (_timeout, _version) = (s[0], version);
        if (_computeEnd) Save(sub, ref got);
        if (state is 1 or 2)
        {
            Array.Clear(_regions);
            Array.Clear(_cluts);
            _objects.Clear();
        }
        _page.Clear();
        for (s = s.From(2); s.Length > 5; s = s[6..])
        {
            int id = s[0];
            if (_page.Exists(p => p.Region == id))
            {
                Log.Error("duplicate region");
                break;
            }
            _page.Add((id, BinaryPrimitives.ReadUInt16BigEndian(s[2..]), BinaryPrimitives.ReadUInt16BigEndian(s[4..])));
        }
        return true;
    }

    private void ClearDisplays(Region r)
    {
        for (int i = r.Displays.Count; --i >= 0;)
        {
            var d = r.Displays[i];
            if (!_objects.TryGetValue(d.ObjectId, out var places)) continue;
            int at = places.LastIndexOf(d);
            if (at < 0) continue;
            places.RemoveAt(at);
            if (places.Count == 0) _objects.Remove(d.ObjectId);
        }
        r.Displays.Clear();
    }

    private bool ParseRegion(ReadOnlySpan<byte> s)
    {
        if (s.Length < 10) return false;
        var r = _regions[s[0]] ??= new();
        bool fill = (s[1] & 8) != 0;
        (r.W, r.H) = (BinaryPrimitives.ReadUInt16BigEndian(s[2..]), BinaryPrimitives.ReadUInt16BigEndian(s[4..]));
        if (!BitmapPalette.ValidSize(r.W, r.H) || r.W * r.H > 320 * 1024 * 8 / 2)
        {
            Log.Error($"dvbsub: invalid region size {r.W}x{r.H}");
            r.W = r.H = 0;
            return false;
        }
        if (r.W * r.H != r.Pixels.Length)
        {
            r.Pixels = new byte[r.W * r.H];
            fill = true;
            r.Dirty = false;
        }
        r.Depth = 1 << (s[6] >> 2 & 7);
        if (r.Depth is < 2 or > 8)
        {
            Log.Error($"region depth {r.Depth} is invalid");
            r.Depth = 4;
        }
        r.Clut = s[7];
        r.Background = r.Depth == 8 ? s[8] : r.Depth == 4 ? s[9] >> 4 : s[9] >> 2 & 3;
        if (fill) r.Pixels.AsSpan().Fill((byte)r.Background);
        ClearDisplays(r);
        for (s = s[10..]; s.Length > 5;)
        {
            int id = BinaryPrimitives.ReadUInt16BigEndian(s), type = s[2] >> 6;
            int x = BinaryPrimitives.ReadUInt16BigEndian(s[2..]) & 0xfff, y = BinaryPrimitives.ReadUInt16BigEndian(s[4..]) & 0xfff;
            s = s[6..];
            if (!_objects.TryGetValue(id, out var places)) _objects[id] = places = [];
            if (x >= r.W || y >= r.H)
            {
                Log.Error("Object outside region");
                return false;
            }
            if (type is 1 or 2 && s.Length > 1) s = s[2..]; // foreground and background of character objects
            var d = new Display(r, id, x, y);
            r.Displays.Add(d);
            places.Add(d);
        }
        return true;
    }

    /// <summary>May read past the end of the segment, up to the end of the packet.</summary>
    private void ParseClut(ReadOnlySpan<byte> p, int len)
    {
        int id = p.At(0), version = p.At(1) >> 4;
        var clut = _cluts[id] ??= new();
        if (clut.Version == version) return;
        clut.Version = version;
        for (int i = 2; i + 4 < len;)
        {
            int entry = p[i], depth = p[i + 1] & 0xe0;
            if (depth == 0) Log.Error($"Invalid clut depth 0x{p[i + 1]:x}!");
            bool full = (p[i + 1] & 1) != 0;
            int y = p.At(i + 2), cr = p.At(i + 3), cb = p.At(i + 4), alpha = p.At(i + 5);
            i += 6;
            if (!full)
            {
                (y, cr, cb, alpha) = (y & 0xfc, ((y & 3) << 2 | cr >> 6) << 4, cr << 2 & 0xf0, cr << 6 & 0xc0);
                i -= 2;
            }
            if (y == 0) alpha = 0xff;
            uint color = BitmapPalette.FromYuv(y, cb, cr, (uint)(255 - alpha));
            if ((depth & 0x80) != 0 && entry < 4) clut.Colors4[entry] = color;
            else if ((depth & 0x40) != 0 && entry < 16) clut.Colors16[entry] = color;
            else if ((depth & 0x20) != 0) clut.Colors256[entry] = color;
        }
    }

    private bool ParseDisplayDefinition(ReadOnlySpan<byte> s)
    {
        if (s.Length < 5) return false;
        int version = s[0] >> 4;
        if (_displayVersion == version) return true;
        (_displayVersion, _offsetX, _offsetY) = (version, 0, 0);
        if ((s[0] & 8) == 0) return true;
        if (s.Length < 13) return false;
        (_offsetX, _offsetY) = (BinaryPrimitives.ReadUInt16BigEndian(s[5..]), BinaryPrimitives.ReadUInt16BigEndian(s[9..]));
        return true;
    }

    private bool ParseObject(ReadOnlySpan<byte> s)
    {
        if (s.Length < 3 || !_objects.TryGetValue(BinaryPrimitives.ReadUInt16BigEndian(s), out var places)) return false;
        int method = s[2] >> 2 & 3;
        bool nonModifying = (s[2] & 2) != 0;
        if (method != 0)
        {
            Log.Warn($"dvbsub: object coding method {method} is not supported");
            return false;
        }
        s = s[3..];
        if (s.Length < 4) return false;
        int top = BinaryPrimitives.ReadUInt16BigEndian(s), bottom = BinaryPrimitives.ReadUInt16BigEndian(s[2..]);
        s = s[4..];
        if (top + bottom > s.Length)
        {
            Log.Error($"Field data size {top}+{bottom} too large");
            return false;
        }
        for (int i = places.Count; --i >= 0;)
        {
            if ((_work += top + bottom) > MaxWork) throw SharpFFException.InvalidData("dvbsub: objects are used too often");
            ParsePixels(places[i], s[..top], 0, nonModifying);
            ParsePixels(places[i], bottom > 0 ? s.Slice(top, bottom) : s[..top], 1, nonModifying);
        }
        return true;
    }

    private void ParsePixels(Display display, ReadOnlySpan<byte> s, int field, bool nonModifying)
    {
        Span<byte> map2To4 = [0, 7, 8, 15], map2To8 = [0, 0x77, 0x88, 0xff];
        Span<byte> map4To8 = [0, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff];
        var r = display.Region;
        r.Dirty = true;
        int x = display.X, y = display.Y + field;
        while (!s.IsEmpty)
        {
            byte type = s[0];
            if (type != 0xf0 && x >= r.W || y >= r.H)
            {
                Log.Error($"Invalid object location! {x}-{r.W} {y}-{r.H} {type:x2}");
                return;
            }
            s = s[1..];
            var row = r.Pixels.AsSpan(y * r.W, r.W);
            switch (type)
            {
                case 0x10: x = Read2Bit(row, ref s, nonModifying, r.Depth == 8 ? map2To8 : r.Depth == 4 ? map2To4 : default, x); break;
                case 0x11 or 0x12 when r.Depth < (type == 0x11 ? 4 : 8):
                    Log.Error($"{(type == 0x11 ? 4 : 8)}-bit pixel string in {r.Depth}-bit region!");
                    return;
                case 0x11: x = Read4Bit(row, ref s, nonModifying, r.Depth == 8 ? map4To8 : default, x); break;
                case 0x12: x = Read8Bit(row, ref s, nonModifying, x); break;
                case 0x20:
                    (map2To4[0], map2To4[1], map2To4[2], map2To4[3]) = ((byte)(s.At(0) >> 4), (byte)(s.At(0) & 15), (byte)(s.At(1) >> 4), (byte)(s.At(1) & 15));
                    s = s.From(2);
                    break;
                case 0x21 or 0x22:
                    var map = type == 0x21 ? map2To8 : map4To8;
                    for (int i = 0; i < map.Length; i++) map[i] = s.At(i);
                    s = s.From(map.Length);
                    break;
                case 0xf0: (x, y) = (display.X, y + 2); break;
                default: Log.Verbose($"Unknown/unsupported pixel block 0x{type:x}"); break;
            }
        }
        if (_computeClut != -2) r.ComputedValid = false;
    }

    /// <summary>
    /// Writes runs. Like in C, pixels that keep their colour (non modifying) move the position but not the pointer,
    /// so the rest of the string is written too far to the left.
    /// </summary>
    private ref struct RowWriter(Span<byte> row, ReadOnlySpan<byte> map, bool nonModifying, int x)
    {
        private readonly Span<byte> _row = row;
        private readonly ReadOnlySpan<byte> _map = map;
        private int _at = x;
        public int X = x;
        public readonly bool Full => X >= _row.Length;

        /// <summary>Colour 1 is transparent in non modifying strings, except in the short codes for colour 0.</summary>
        public void Run(int length, int color)
        {
            if (nonModifying && color == 1) X += length;
            else Fill(length, color);
        }

        public void Fill(int length, int color)
        {
            length = Math.Min(length, _row.Length - X);
            if (length <= 0) return;
            _row.Slice(_at, length).Fill(_map.IsEmpty ? (byte)color : _map[color]);
            _at += length;
            X += length;
        }
    }

    private static int Finish(ref BitReader br, ref ReadOnlySpan<byte> s, int x)
    {
        s = s.From(br.Position + 7 >> 3);
        return x;
    }

    private static int Read2Bit(scoped Span<byte> row, ref ReadOnlySpan<byte> s, bool nonModifying, scoped ReadOnlySpan<byte> map, int x)
    {
        var br = new BitReader(s);
        var w = new RowWriter(row, map, nonModifying, x);
        while (br.BitsLeft > 0 && !w.Full)
        {
            int c = (int)br.Read(2);
            if (c != 0) w.Run(1, c);
            else if (br.ReadBit())
            {
                int n = (int)br.Read(3) + 3;
                w.Run(n, (int)br.Read(2));
            }
            else if (br.ReadBit()) w.Fill(1, 0);
            else
            {
                int code = (int)br.Read(2);
                if (code == 0) return Finish(ref br, ref s, w.X);
                if (code == 1) w.Fill(2, 0);
                else
                {
                    int n = code == 2 ? (int)br.Read(4) + 12 : (int)br.Read(8) + 29;
                    w.Run(n, (int)br.Read(2));
                }
            }
        }
        if (br.Read(6) != 0) Log.Error("line overflow");
        return Finish(ref br, ref s, w.X);
    }

    private static int Read4Bit(scoped Span<byte> row, ref ReadOnlySpan<byte> s, bool nonModifying, scoped ReadOnlySpan<byte> map, int x)
    {
        var br = new BitReader(s);
        var w = new RowWriter(row, map, nonModifying, x);
        while (br.BitsLeft > 0 && !w.Full)
        {
            int c = (int)br.Read(4);
            if (c != 0) w.Run(1, c);
            else if (!br.ReadBit())
            {
                int n = (int)br.Read(3);
                if (n == 0) return Finish(ref br, ref s, w.X);
                w.Fill(n + 2, 0);
            }
            else if (!br.ReadBit())
            {
                int n = (int)br.Read(2) + 4;
                w.Run(n, (int)br.Read(4));
            }
            else
            {
                int code = (int)br.Read(2);
                if (code < 2) w.Fill(code + 1, 0);
                else
                {
                    int n = code == 2 ? (int)br.Read(4) + 9 : (int)br.Read(8) + 25;
                    w.Run(n, (int)br.Read(4));
                }
            }
        }
        if (br.Read(8) != 0) Log.Error("line overflow");
        return Finish(ref br, ref s, w.X);
    }

    private static int Read8Bit(scoped Span<byte> row, ref ReadOnlySpan<byte> s, bool nonModifying, int x)
    {
        var w = new RowWriter(row, default, nonModifying, x);
        while (!s.IsEmpty && !w.Full)
        {
            int c = s[0];
            s = s[1..];
            if (c != 0)
            {
                w.Run(1, c);
                continue;
            }
            int n = s.At(0);
            s = s.From(1);
            if (n == 0) return w.X;
            int color = 0;
            if (n >= 0x80)
            {
                color = s.At(0);
                s = s.From(1);
            }
            w.Run(n & 0x7f, color);
        }
        if (s.At(0) != 0) Log.Error("line overflow");
        s = s.From(1);
        if (s.At(0) == 0) s = s.From(1);
        return w.X;
    }
}

internal sealed class DvbSubtitleEncoder : SubtitleEncoder
{
    private const int PageId = 1;
    private readonly int _minBpp;
    private readonly ByteBuilder _out = new();
    private int _version, _segment;

    public DvbSubtitleEncoder(CodecParameters par, CodecOptions o) : base(par)
    {
        _minBpp = o.GetInt("min_bpp", 4, 2, 8);
        if (_minBpp is not (2 or 4 or 8)) throw SharpFFException.InvalidArgument($"Invalid min_bpp value {_minBpp}.");
        par.ExtraData = [0, PageId, 0, PageId, 0x10]; // composition page, ancillary page, subtitling type
    }

    private void U16(int v) => BinaryPrimitives.WriteUInt16BigEndian(_out.Take(2), (ushort)v);

    private void Begin(byte type)
    {
        _out.Append([0x0f, type, 0, PageId, 0, 0]);
        _segment = _out.Length;
    }

    private void End() => BinaryPrimitives.WriteUInt16BigEndian(_out.Span[(_segment - 2)..], (ushort)(_out.Length - _segment));

    /// <summary>0, 1, 2 for 2, 4, 8 bits.</summary>
    private int BppIndex(SubtitleRect r) => Math.Max(1 << _minBpp, r.NbColors) switch { <= 4 => 0, <= 16 => 1, _ => 2 };

    public override ReadOnlySpan<byte> Encode(Subtitle sub)
    {
        var rects = sub.Rects;
        if (rects.Count >= 256 || rects.Exists(static r => r.W > 0xffff || r.H > 0xffff)) throw SharpFFException.InvalidArgument("dvbsub: too many or too large rectangles");
        _out.Clear();
        if (Par is { Width: > 0, Height: > 0 })
        {
            Begin(0x14);
            _out.Append((byte)0);
            U16(Par.Width - 1);
            U16(Par.Height - 1);
            End();
        }
        Begin(0x10);
        _out.Append([30, (byte)(_version << 4 | 2 << 2 | 3)]); // timeout in seconds, mode change
        for (int i = 0; i < rects.Count; i++)
        {
            _out.Append([(byte)i, 0xff]);
            U16(rects[i].X);
            U16(rects[i].Y);
        }
        End();
        for (int i = 0; i < rects.Count; i++)
        {
            Begin(0x12);
            _out.Append([(byte)i, 0xf]);
            for (int k = 0; k < rects[i].NbColors; k++)
            {
                uint c = rects[i].Palette[k];
                var (y, u, v) = BitmapPalette.ToYuv(c);
                _out.Append([(byte)k, (byte)(1 << (7 - BppIndex(rects[i])) | 0xf << 1 | 1), y, v, u, (byte)(255 - (c >> 24))]);
            }
            End();
        }
        for (int i = 0; i < rects.Count; i++)
        {
            int bpp = BppIndex(rects[i]);
            Begin(0x11);
            _out.Append([(byte)i, (byte)(_version << 4 | 7)]);
            U16(rects[i].W);
            U16(rects[i].H);
            _out.Append([(byte)((1 + bpp) << 5 | (1 + bpp) << 2 | 3), (byte)i, 0, 3]);
            U16(i);
            _out.Append([0, 0, 0xf0, 0]); // object type and position
            End();
        }
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            int bpp = BppIndex(r);
            Begin(0x13);
            U16(i);
            _out.Append((byte)(_version << 4 | 1));
            int lengths = _out.Length;
            _out.Append([0, 0, 0, 0]);
            for (int field = 0; field < 2; field++)
            {
                int start = _out.Length;
                for (int y = field; y < (r.H & ~1); y += 2)
                {
                    var row = r.Data.AsSpan(y * r.W, r.W);
                    if (_out.Length > MaxSize) throw TooSmall;
                    if (bpp == 0) EncodeRow2(row);
                    else if (bpp == 1) EncodeRow4(row);
                    else EncodeRow8(row);
                }
                BinaryPrimitives.WriteUInt16BigEndian(_out.Span[(lengths + field * 2)..], (ushort)(_out.Length - start));
            }
            End();
        }
        Begin(0x80);
        _version = _version + 1 & 15;
        return _out.Length <= MaxSize ? _out.Span : throw TooSmall;
    }

    private ref struct Bits(ByteBuilder o, int size)
    {
        private uint _acc;
        private int _shift = 8 - size;

        public void Put(int v)
        {
            _acc |= (uint)v << _shift;
            if ((_shift -= size) >= 0) return;
            _shift = 8 - size;
            o.Append((byte)_acc);
            _acc = 0;
        }

        public void Flush()
        {
            if (_shift != 8 - size) o.Append((byte)_acc);
        }
    }

    private static int RunLength(ReadOnlySpan<byte> row) => row.IndexOfAnyExcept(row[0]) is >= 0 and var n ? n : row.Length;

    private void EncodeRow2(ReadOnlySpan<byte> row)
    {
        _out.Append((byte)0x10);
        var b = new Bits(_out, 2);
        for (int len; !row.IsEmpty; row = row[len..])
        {
            int c = row[0], v;
            len = RunLength(row);
            if (c == 0 && len == 2)
            {
                b.Put(0);
                b.Put(0);
                b.Put(1);
            }
            else if (len is >= 3 and <= 10)
            {
                v = len - 3;
                b.Put(0);
                b.Put(v >> 2 | 2);
                b.Put(v & 3);
                b.Put(c);
            }
            else if (len is >= 12 and <= 27)
            {
                v = len - 12;
                b.Put(0);
                b.Put(0);
                b.Put(2);
                b.Put(v >> 2);
                b.Put(v & 3);
                b.Put(c);
            }
            else if (len >= 29)
            {
                len = Math.Min(len, 284);
                v = len - 29;
                b.Put(0);
                b.Put(0);
                b.Put(3);
                b.Put(v >> 6);
                b.Put(v >> 4 & 3);
                b.Put(v >> 2 & 3);
                b.Put(v & 3);
                b.Put(c);
            }
            else
            {
                b.Put(c);
                if (c == 0) b.Put(1);
                len = 1;
            }
        }
        b.Put(0);
        b.Put(0);
        b.Put(0);
        b.Flush();
        _out.Append((byte)0xf0);
    }

    private void EncodeRow4(ReadOnlySpan<byte> row)
    {
        _out.Append((byte)0x11);
        var b = new Bits(_out, 4);
        for (int len; !row.IsEmpty; row = row[len..])
        {
            int c = row[0];
            len = RunLength(row);
            if (c == 0 && len is >= 2 and <= 9)
            {
                b.Put(0);
                b.Put(len == 2 ? 0xd : len - 2);
            }
            else if (len is >= 4 and <= 7)
            {
                b.Put(0);
                b.Put(8 + len - 4);
                b.Put(c);
            }
            else if (len is >= 9 and <= 24)
            {
                b.Put(0);
                b.Put(0xe);
                b.Put(len - 9);
                b.Put(c);
            }
            else if (len >= 25)
            {
                len = Math.Min(len, 280);
                b.Put(0);
                b.Put(0xf);
                b.Put(len - 25 >> 4);
                b.Put(len - 25 & 15);
                b.Put(c);
            }
            else
            {
                b.Put(c);
                if (c == 0) b.Put(0xc);
                len = 1;
            }
        }
        b.Put(0);
        b.Put(0);
        b.Flush();
        _out.Append((byte)0xf0);
    }

    private void EncodeRow8(ReadOnlySpan<byte> row)
    {
        _out.Append((byte)0x12);
        for (int len; !row.IsEmpty; row = row[len..])
        {
            byte c = row[0];
            len = Math.Min(RunLength(row), 127);
            if (c == 0) _out.Append([0, (byte)len]);
            else if (len > 2) _out.Append([0, (byte)(0x80 + len), c]);
            else
            {
                _out.Append(c);
                if (len == 2) _out.Append(c);
            }
        }
        _out.Append([0, 0, 0xf0]);
    }
}
