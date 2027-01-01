// Port of libavcodec/dvdsub.c, dvdsubdec.c and dvdsubenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>DVD (and HD-DVD) subpicture units.</summary>
internal sealed class DvdSubtitleDecoder : SubtitleDecoder
{
    /// <summary>Decoded pixels of one packet; real ones decode one picture.</summary>
    private const long MaxPixels = 1 << 26;
    private enum Status { Failed, Picture, Menu, Incomplete }

    private readonly uint[] _palette = new uint[16];
    private bool _hasPalette;
    private readonly bool _forcedOnly;
    private readonly byte[] _colormap = new byte[4], _alpha = new byte[256], _cache = new byte[0x10000];
    private readonly bool[] _used = new bool[256];
    private int _cached;

    public DvdSubtitleDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        _forcedOnly = o.GetBool("forced_subs_only", 0) != 0;
        Span<long> size = stackalloc long[2];
        foreach (var range in par.ExtraData.AsSpan().CString().SplitAny((byte)'\n', (byte)'\r'))
        {
            ReadOnlySpan<byte> line = par.ExtraData.AsSpan(range);
            if (line.StartsWith("palette:"u8)) SetPalette(line[8..]);
            else if (line.StartsWith("size:"u8) && CScan.Scan(line[5..], "%dx%d"u8, size) == 2)
            {
                (Par.Width, Par.Height) = ((int)size[0], (int)size[1]);
                if (!BitmapPalette.ValidSize(Par.Width, Par.Height)) throw SharpFFException.InvalidArgument($"dvdsub: invalid dimensions {size[0]}x{size[1]}");
            }
        }
        if (o.TryGetValue("ifo_palette", out var ifo)) ReadIfo(ifo);
        if (o.TryGetValue("palette", out var p)) SetPalette(System.Text.Encoding.UTF8.GetBytes(p));
    }

    private void SetPalette(ReadOnlySpan<byte> s)
    {
        _hasPalette = true;
        ParsePalette(_palette, s);
    }

    /// <summary>ff_dvdsub_parse_palette.</summary>
    public static void ParsePalette(Span<uint> palette, ReadOnlySpan<byte> s)
    {
        foreach (ref uint c in palette)
        {
            c = (uint)CScan.Strtol(s, 16, out int used);
            s = s[used..].TrimStart(", \t\n\v\f\r"u8);
        }
    }

    /// <summary>parse_ifo_palette: from the first program chain of a VTS_xx_0.IFO.</summary>
    private void ReadIfo(string path)
    {
        _hasPalette = false;
        byte[] d;
        try { d = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Unable to open IFO file \"{path}\": {e.Message}");
            return;
        }
        long U32(long at) => at + 4 <= d.Length ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)at)) : int.MaxValue;
        long pgci = d.AsSpan().StartsWith("DVDVIDEO-VTS"u8) ? U32(0xCC) * 2048 : int.MaxValue, yuv = pgci + U32(pgci + 0xC) + 0xA4;
        if (yuv + 64 > d.Length)
        {
            Log.Warn($"Failed to read palette from IFO file \"{path}\"");
            return;
        }
        for (int i = 0; i < 16; i++) _palette[i] = BitmapPalette.FromYuv(d[yuv + i * 4 + 1], d[yuv + i * 4 + 3], d[yuv + i * 4 + 2], 0);
        _hasPalette = true;
    }

    public override void Flush() => _cached = 0;

    protected override bool Decode(Packet pkt, Subtitle sub)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        bool appended = _cached > 0;
        if (appended)
        {
            Append(d);
            d = _cache.AsSpan(0, _cached);
        }
        var status = DecodeUnit(d, sub);
        if (status == Status.Incomplete)
        {
            if (!appended) Append(d);
            return false;
        }
        if (status == Status.Failed) _cached = 0;
        if (status == Status.Failed || status != Status.Menu && !Crop(sub) || _forcedOnly && !sub.Rects[0].Forced)
        {
            sub.Rects.Clear();
            return false;
        }
        _cached = 0;
        return true;
    }

    private void Append(ReadOnlySpan<byte> d)
    {
        if (d.Length >= _cache.Length - _cached)
        {
            _cached = 0;
            throw SharpFFException.InvalidData("Attempt to reconstruct too large SPU packets aborted.");
        }
        d.CopyTo(_cache.AsSpan(_cached));
        _cached += d.Length;
    }

    private Status DecodeUnit(ReadOnlySpan<byte> d, Subtitle sub)
    {
        if (d.Length < 10) return Status.Failed;
        bool big = d[0] == 0 && d[1] == 0; // HD-DVD
        int offsetSize = big ? 4 : 2;
        long budget = MaxPixels;
        int ReadOffset(ReadOnlySpan<byte> p) => big ? BinaryPrimitives.ReadInt32BigEndian(p) : BinaryPrimitives.ReadUInt16BigEndian(p);
        uint size = (uint)ReadOffset(d[(big ? 2 : 0)..]);
        int cmdPos = ReadOffset(d[(big ? 6 : 2)..]);
        if (cmdPos < 0 || cmdPos > d.Length - 2 - offsetSize)
        {
            if ((uint)cmdPos <= size) return Status.Incomplete;
            Log.Error("Discarding invalid packet");
            return Status.Picture; // without a picture
        }
        bool menu = false, is8Bit = false;
        ReadOnlySpan<byte> yuv = default;
        while (cmdPos > 0 && cmdPos < d.Length - 2 - offsetSize)
        {
            int date = BinaryPrimitives.ReadUInt16BigEndian(d[cmdPos..]), next = ReadOffset(d[(cmdPos + 2)..]);
            var p = d[(cmdPos + 2 + offsetSize)..];
            long offset1 = -1, offset2 = -1;
            int x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            while (!p.IsEmpty)
            {
                byte cmd = p[0];
                p = p[1..];
                int n = cmd switch { 0 or 1 or 2 => 0, 3 or 4 => 2, 5 or 0x85 => 6, 6 => 4, 0x86 => 8, 0x83 => 768, 0x84 => 256, _ => -1 };
                if (n < 0) break; // 0xff or unknown
                if (p.Length < n) return Status.Failed;
                switch (cmd)
                {
                    case 0: menu = true; break;
                    case 1: sub.StartDisplayTime = (uint)((date << 10) / 90); break;
                    case 2: sub.EndDisplayTime = (uint)((date << 10) / 90); break;
                    case 3: (_colormap[3], _colormap[2], _colormap[1], _colormap[0]) = Nibbles(p); break;
                    case 4: (_alpha[3], _alpha[2], _alpha[1], _alpha[0]) = Nibbles(p); break;
                    case 5 or 0x85:
                        (x1, x2) = (p[0] << 4 | p[1] >> 4, (p[1] & 15) << 8 | p[2]);
                        (y1, y2) = (p[3] << 4 | p[4] >> 4, (p[4] & 15) << 8 | p[5]);
                        is8Bit |= cmd == 0x85;
                        break;
                    case 6: (offset1, offset2) = (BinaryPrimitives.ReadUInt16BigEndian(p), BinaryPrimitives.ReadUInt16BigEndian(p[2..])); break;
                    case 0x86: (offset1, offset2) = (BinaryPrimitives.ReadUInt32BigEndian(p), BinaryPrimitives.ReadUInt32BigEndian(p[4..])); break;
                    case 0x83: yuv = p[..768]; break;
                    case 0x84: for (int i = 0; i < 256; i++) _alpha[i] = (byte)(0xff - p[i]); break;
                }
                p = p[n..];
            }
            if (offset1 >= d.Length || offset2 >= d.Length) return Status.Failed;
            int w = x2 - x1 + 1, h = y2 - y1 + 1;
            if (offset1 >= 0 && offset2 >= 0 && w > 0 && h > 1)
            {
                if ((budget -= (long)w * h) < 0) return Status.Failed;
                sub.Rects.Clear();
                _used.AsSpan().Clear();
                var r = new SubtitleRect { Type = SubtitleType.Bitmap, X = x1, Y = y1, W = w, H = h, Forced = menu, Data = new byte[w * h], Palette = new uint[256], NbColors = is8Bit ? 256 : 4 };
                if (!DecodeRle(r.Data, 0, w, (h + 1) / 2, d[(int)offset1..], is8Bit) || !DecodeRle(r.Data, w, w, h / 2, d[(int)offset2..], is8Bit)) return Status.Failed;
                if (!is8Bit) GuessPalette(r.Palette, 0xffffff);
                else if (yuv.IsEmpty) return Status.Failed;
                else for (int i = 0; i < 256; i++) r.Palette[i] = BitmapPalette.FromYuv(yuv[i * 3], yuv[i * 3 + 2], yuv[i * 3 + 1], _alpha[i]);
                sub.Rects.Add(r);
            }
            if (next < cmdPos) Log.Error("Invalid command offset");
            if (next <= cmdPos) break;
            cmdPos = next;
        }
        return sub.Rects.Count == 0 ? Status.Failed : menu ? Status.Menu : Status.Picture;
    }

    private static (byte, byte, byte, byte) Nibbles(ReadOnlySpan<byte> p) => ((byte)(p[0] >> 4), (byte)(p[0] & 15), (byte)(p[1] >> 4), (byte)(p[1] & 15));

    private bool DecodeRle(Span<byte> dst, int start, int w, int h, ReadOnlySpan<byte> src, bool is8Bit)
    {
        var br = new BitReader(src);
        for (int y = 0; y < h; y++)
        {
            var row = dst.Slice(start + y * 2 * w, w);
            for (int x = 0; x < w;)
            {
                if (br.BitsLeft < 0) return false;
                int color, len;
                if (is8Bit)
                {
                    bool run = br.ReadBit();
                    color = (int)br.Read(br.ReadBit() ? 8 : 2);
                    len = !run ? 1 : !br.ReadBit() ? (int)br.Read(3) + 2 : (int)br.Read(7) is not 0 and var n ? n + 9 : int.MaxValue;
                }
                else
                {
                    uint v = 0;
                    for (uint t = 1; v < t && t <= 0x40; t <<= 2) v = v << 4 | br.Read(4);
                    color = (int)(v & 3);
                    len = v < 4 ? int.MaxValue : (int)(v >> 2);
                }
                if (len == int.MaxValue) len = w - x; // to the end of the line
                else if (len > w - x) return false;
                row.Slice(x, len).Fill((byte)color);
                _used[color] = true;
                x += len;
            }
            br.AlignToByte();
        }
        return true;
    }

    private void GuessPalette(uint[] rgba, uint color)
    {
        if (_hasPalette)
        {
            for (int i = 0; i < 4; i++) rgba[i] = _palette[_colormap[i]] & 0xffffff | _alpha[i] * 17u << 24;
            return;
        }
        ReadOnlySpan<byte> levels = [0xff, 0, 0, 0, 0, 0xff, 0, 0, 0, 0x80, 0xff, 0, 0, 0x55, 0xaa, 0xff];
        Span<byte> seen = stackalloc byte[16];
        seen.Clear();
        int opaque = 0;
        for (int i = 0; i < 4; i++)
            if (_alpha[i] != 0 && seen[_colormap[i]] == 0)
            {
                seen[_colormap[i]] = 1;
                opaque++;
            }
        seen.Clear();
        for (int i = 0, j = 0; i < 4; i++)
        {
            if (_alpha[i] == 0) continue;
            ref byte first = ref seen[_colormap[i]];
            if (first == 0)
            {
                uint level = levels[(opaque - 1) * 4 + j++];
                rgba[i] = (color & 0xff) * level >> 8 | ((color >> 8 & 0xff) * level >> 8) << 8 | ((color >> 16 & 0xff) * level >> 8) << 16 | _alpha[i] * 17u << 24;
                first = (byte)(i + 1);
            }
            else rgba[i] = rgba[first - 1] & 0xffffff | _alpha[i] * 17u << 24;
        }
    }

    /// <summary>find_smallest_bounding_rectangle: false when nothing is visible.</summary>
    private bool Crop(Subtitle sub)
    {
        if (sub.Rects.Count == 0) return false;
        var r = sub.Rects[0];
        Span<bool> clear = stackalloc bool[256];
        clear.Clear();
        bool visible = false;
        for (int i = 0; i < r.NbColors; i++)
        {
            clear[i] = r.Palette[i] >> 24 == 0;
            visible |= !clear[i] && _used[i];
        }
        if (!visible) return false;
        int x1 = r.W, x2 = -1, y1 = r.H, y2 = -1;
        for (int y = 0; y < r.H; y++)
        {
            var row = r.Data.AsSpan(y * r.W, r.W);
            int a = 0, b = row.Length - 1;
            while (a < row.Length && clear[row[a]]) a++;
            if (a == row.Length) continue;
            while (clear[row[b]]) b--;
            (x1, x2, y1, y2) = (Math.Min(x1, a), Math.Max(x2, b), Math.Min(y1, y), y);
        }
        if (y2 < 0) return false;
        int w = x2 - x1 + 1, h = y2 - y1 + 1;
        var d = new byte[w * h];
        for (int y = 0; y < h; y++) r.Data.AsSpan((y1 + y) * r.W + x1, w).CopyTo(d.AsSpan(y * w));
        (r.Data, r.W, r.H, r.X, r.Y) = (d, w, h, r.X + x1, r.Y + y1);
        return true;
    }
}

internal sealed class DvdSubtitleEncoder : SubtitleEncoder
{
    private readonly uint[] _palette = [0x000000, 0x0000FF, 0x00FF00, 0xFF0000, 0xFFFF00, 0xFF00FF, 0x00FFFF, 0xFFFFFF, 0x808000, 0x8080FF, 0x800080, 0x80FF80, 0x008080, 0xFF8080, 0x555555, 0xAAAAAA];
    private readonly bool _evenRows;
    private readonly ByteBuilder _out = new();

    public DvdSubtitleEncoder(CodecParameters par, CodecOptions o) : base(par)
    {
        _evenRows = o.GetBool("even_rows_fix", 0) != 0;
        if (o.TryGetValue("palette", out var p)) DvdSubtitleDecoder.ParsePalette(_palette, System.Text.Encoding.UTF8.GetBytes(p));
        var b = new ByteBuilder(256);
        if (par.Width != 0 && par.Height != 0) b.Append($"size: {par.Width}x{par.Height}\n");
        b.Append("palette:"u8);
        for (int i = 0; i < 16; i++) b.Append($" {_palette[i] & 0xffffff:x6}").Append(i < 15 ? ","u8 : "\n"u8);
        par.ExtraData = b.ToArray();
    }

    private static int Distance(uint a, uint b)
    {
        int r = 0, alphaA = 8, alphaB = 8;
        for (int i = 24; i >= 0; i -= 8)
        {
            int d = alphaA * (int)(a >> i & 0xff) - alphaB * (int)(b >> i & 0xff);
            r += d * d;
            (alphaA, alphaB) = ((int)(a >> 28), (int)(b >> 28));
        }
        return r;
    }

    /// <summary>hits: 0 is transparent, 1..16 the palette half opaque and 17..32 the palette opaque.</summary>
    private void CountColors(Span<uint> hits, SubtitleRect r)
    {
        Span<uint> count = stackalloc uint[256];
        count.Clear();
        foreach (byte c in r.Data.AsSpan(0, r.W * r.H)) count[c]++;
        for (int i = 0; i < 256; i++)
        {
            if (count[i] == 0) continue;
            uint color = r.Palette[i];
            int match = color < 0x33000000 ? 0 : color < 0xCC000000 ? 1 : 17;
            if (match != 0)
            {
                int best = 0, bestDistance = int.MaxValue;
                for (int j = 0; j < 16; j++)
                    if (Distance(0xFF000000 | color, 0xFF000000 | _palette[j]) is var d && d < bestDistance) (best, bestDistance) = (j, d);
                match += best;
            }
            hits[match] += count[i];
        }
    }

    private void SelectPalette(Span<int> palette, Span<uint> alpha, Span<uint> hits)
    {
        Span<int> selected = [0, 0, 0, 0];
        Span<uint> pseudo = stackalloc uint[33];
        pseudo[0] = 0;
        hits[0] *= 16; // transparent is important
        for (int i = 0; i < 16; i++)
        {
            (pseudo[1 + i], pseudo[17 + i]) = (0x80000000 | _palette[i], 0xFF000000 | _palette[i]);
            if (hits[1 + i] + hits[17 + i] == 0) continue;
            uint color = _palette[i];
            int bright = 0;
            for (int j = 0; j < 3; j++, color >>= 8) if ((color & 0xff) is < 0x40 or >= 0xC0) bright++;
            uint mult = 2 + (uint)Math.Min(bright, 2);
            hits[1 + i] *= mult;
            hits[17 + i] *= mult;
        }
        foreach (ref int s in selected)
        {
            for (int j = 0; j < 33; j++) if (hits[j] > hits[s]) s = j;
            hits[s] = 0;
        }
        // the order that most players expect: transparent, white, black
        ReadOnlySpan<uint> reference = [0x00000000, 0xFFFFFFFF, 0xFF000000];
        for (int i = 0; i < 3; i++)
        {
            int best = Distance(reference[i], pseudo[selected[i]]);
            for (int j = i + 1; j < 4; j++)
                if (Distance(reference[i], pseudo[selected[j]]) is var d && d < best)
                {
                    (selected[i], selected[j]) = (selected[j], selected[i]);
                    best = d;
                }
        }
        for (int i = 0; i < 4; i++)
        {
            int s = selected[i];
            (palette[i], alpha[i]) = (s != 0 ? (s - 1) & 15 : 0, s == 0 ? 0u : s < 17 ? 0x80u : 0xFF);
        }
    }

    private void BuildColorMap(Span<byte> map, ReadOnlySpan<uint> colors, ReadOnlySpan<int> palette, ReadOnlySpan<uint> alpha)
    {
        for (int i = 0; i < 256; i++)
        {
            int best = int.MaxValue;
            for (int j = 0; j < 4; j++)
                if (Distance(alpha[j] << 24 | _palette[palette[j]], colors[i]) is var d && d < best) (map[i], best) = ((byte)j, d);
        }
    }

    private void EncodeRle(ReadOnlySpan<byte> bitmap, int w, int h, ReadOnlySpan<byte> map)
    {
        for (int y = 0; y < h; y++)
        {
            var row = bitmap.Slice(y * 2 * w, w);
            int pending = -1;
            void Nibble(ByteBuilder o, int v)
            {
                if (pending >= 0) (_, pending) = (o.Append((byte)(pending | v & 15)), -1);
                else pending = v << 4 & 0xff;
            }
            for (int x = 0, len; x < w; x += len)
            {
                len = row[x..].IndexOfAnyExcept(row[x]);
                bool last = len < 0;
                if (last) len = w - x;
                int color = map[row[x]];
                if (len >= 0x40 && last)
                {
                    Nibble(_out, 0);
                    Nibble(_out, 0);
                    Nibble(_out, 0);
                    Nibble(_out, color);
                    continue;
                }
                len = Math.Min(len, 0xff);
                if (len >= 0x10) Nibble(_out, 0);
                if (len >= 0x40) Nibble(_out, len >> 6);
                if (len >= 0x04) Nibble(_out, len >> 2);
                Nibble(_out, len << 2 | color);
            }
            if (pending >= 0) Nibble(_out, 0);
        }
    }

    private void U16(long v) => BinaryPrimitives.WriteUInt16BigEndian(_out.Take(2), (ushort)v);

    public override ReadOnlySpan<byte> Encode(Subtitle sub)
    {
        var rects = sub.Rects;
        if (rects.Count == 0) throw SharpFFException.InvalidArgument("dvdsub: nothing to encode");
        if (rects.Exists(static r => r.Type != SubtitleType.Bitmap)) throw SharpFFException.InvalidArgument("Bitmap subtitle required");
        Span<uint> hits = stackalloc uint[33], alpha = stackalloc uint[4];
        Span<int> palette = stackalloc int[4];
        Span<byte> map = stackalloc byte[256];
        hits.Clear();
        int x = rects[0].X, y = rects[0].Y, w = rects[0].W, h = rects[0].H;
        if (rects.Count > 1)
        {   // one picture that covers all of them
            (x, y) = (rects.Min(static r => r.X), rects.Min(static r => r.Y));
            (w, h) = (rects.Max(static r => r.X + r.W) - x, rects.Max(static r => r.Y + r.H) - y);
            if (!BitmapPalette.ValidSize(w, h)) throw SharpFFException.InvalidArgument($"dvdsub: invalid picture size {w}x{h}");
            hits[0] = (uint)(w * h);
            foreach (var r in rects) hits[0] -= (uint)(r.W * r.H);
        }
        foreach (var r in rects) CountColors(hits, r);
        SelectPalette(palette, alpha, hits);
        if (4L + h * (long)((w + 1) / 2) + 17 + 21 > MaxSize) throw TooSmall;
        byte[] bitmap = rects[0].Data;
        if (rects.Count > 1)
        {
            bitmap = new byte[w * h];
            foreach (var r in rects)
            {
                BuildColorMap(map, r.Palette, palette, alpha);
                for (int i = 0; i < r.H; i++)
                {
                    var src = r.Data.AsSpan(i * r.W, r.W);
                    var dst = bitmap.AsSpan((r.Y - y + i) * w + r.X - x, r.W);
                    for (int j = 0; j < src.Length; j++) dst[j] = map[src[j]];
                }
            }
            for (int i = 0; i < 4; i++) map[i] = (byte)i;
        }
        else BuildColorMap(map, rects[0].Palette, palette, alpha);

        _out.Clear();
        _out.Append([0, 0, 0, 0]);
        int offset1 = _out.Length;
        EncodeRle(bitmap, w, (h + 1) >> 1, map);
        int offset2 = _out.Length;
        EncodeRle(h > 1 ? bitmap.AsSpan(w) : default, w, h >> 1, map);
        if (_evenRows && (h & 1) != 0)
        {
            h++;
            _out.Append([0, 0]);
        }
        BinaryPrimitives.WriteUInt16BigEndian(_out.Span[2..], (ushort)_out.Length);
        U16(sub.StartDisplayTime * 90 >> 10);
        U16(_out.Length + 8 + 12 + 2);
        _out.Append([3, (byte)(palette[3] << 4 | palette[2]), (byte)(palette[1] << 4 | palette[0])]);
        _out.Append([4, (byte)(alpha[3] & 0xF0 | alpha[2] >> 4), (byte)(alpha[1] & 0xF0 | alpha[0] >> 4)]);
        int x2 = x + w - 1, y2 = y + h - 1;
        if (Par.Width > 0 && x2 > Par.Width || Par.Height > 0 && y2 > Par.Height)
            throw SharpFFException.InvalidArgument($"canvas_size({Par.Width}:{Par.Height}) is too small({x2}:{y2}) for render");
        _out.Append([5, (byte)(x >> 4), (byte)(x << 4 | x2 >> 8 & 15), (byte)x2, (byte)(y >> 4), (byte)(y << 4 | y2 >> 8 & 15), (byte)y2, 6]);
        U16(offset1);
        U16(offset2);
        _out.Append([(byte)(rects.Exists(static r => r.Forced) ? 0 : 1), 0xff]);
        U16(sub.EndDisplayTime * 90 >> 10);
        U16(_out.Length - 2);
        _out.Append([2, 0xff]);
        BinaryPrimitives.WriteUInt16BigEndian(_out.Span, (ushort)_out.Length);
        return _out.Span;
    }
}
