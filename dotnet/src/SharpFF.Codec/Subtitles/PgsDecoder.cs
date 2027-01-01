// Port of libavcodec/pgssubdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Subtitles;

/// <summary>HDMV Presentation Graphic Streams of Blu-ray discs.</summary>
internal sealed class PgsDecoder(CodecParameters par, CodecOptions o) : SubtitleDecoder(par, o)
{
    private const int MaxPalettes = 8, MaxObjects = 64, MaxReferences = 2;

    private sealed class PgsObject
    {
        public int Id, W, H, Length, Remaining;
        public byte[]? Rle;
    }

    private record struct Reference(int Id, int X, int Y, bool Forced);

    private readonly bool _forcedOnly = o.GetBool("forced_subs_only", 0) != 0;
    private readonly List<PgsObject> _objects = [];
    private readonly List<(int Id, uint[] Colors)> _palettes = [];
    private readonly Reference[] _references = new Reference[MaxReferences];
    private int _paletteId, _count;
    private long _pts;

    public override void Flush() { } // like in C, nothing

    private static int U16(ReadOnlySpan<byte> p, int i) => p.At(i) << 8 | p.At(i + 1);

    /// <summary>Segments may read past their end, up to the end of the packet. Errors in one do not affect the others.</summary>
    protected override bool Decode(Packet pkt, Subtitle sub)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (d.Length < 3) throw SharpFFException.InvalidData("pgssub: packet too small");
        bool got = false;
        while (!d.IsEmpty)
        {
            int type = d[0], len = U16(d, 1);
            d = d.From(3);
            if (type != 0x80 && len > d.Length) break;
            string? error = type switch
            {
                0x14 => ParsePalette(d, len),
                0x15 => ParseObject(d[..len]),
                0x16 => ParsePresentation(d, len, sub.Pts),
                0x17 => null, // window
                0x80 => got ? "Duplicate display segment" : Display(sub, ref got),
                _ => $"Unknown subtitle segment type 0x{type:x}, length {len}",
            };
            if (error is not null) Report(error);
            d = d.From(len);
        }
        return got;
    }

    /// <summary>An error that only matters with -err_detect explode.</summary>
    private void Report(string error)
    {
        if (Explode) throw SharpFFException.InvalidData(error);
        Log.Error(error);
    }

    private string? ParsePalette(ReadOnlySpan<byte> p, int len)
    {
        int id = p.At(0), i = _palettes.FindIndex(x => x.Id == id);
        if (i < 0)
        {
            if (_palettes.Count >= MaxPalettes) return "Too many palettes in epoch";
            i = _palettes.Count;
            _palettes.Add((id, _spare.TryPop(out var old) ? old : new uint[256]));
        }
        var colors = _palettes[i].Colors;
        for (int k = 2; k < len; k += 5) colors[p.At(k)] = BitmapPalette.FromYuv(p.At(k + 1), p.At(k + 3), p.At(k + 2), p.At(k + 4), bt709: Par.Height is <= 0 or > 576);
        return null;
    }

    /// <summary>Like in C, the palettes of an epoch keep the colours of the one before in the entries they do not set.</summary>
    private readonly Stack<uint[]> _spare = new();

    private void ClearEpoch()
    {
        _objects.Clear();
        for (int i = _palettes.Count; --i >= 0;) _spare.Push(_palettes[i].Colors);
        _palettes.Clear();
    }

    private string? ParseObject(ReadOnlySpan<byte> p)
    {
        if (p.Length <= 4) return "pgssub: object segment too small";
        int id = U16(p, 0);
        var obj = _objects.Find(x => x.Id == id);
        if (obj is null)
        {
            if (_objects.Count >= MaxObjects) return "Too many objects in epoch";
            _objects.Add(obj = new() { Id = id });
        }
        bool first = (p[3] & 0x80) != 0;
        p = p[4..];
        if (!first)
        {
            if (p.Length > obj.Remaining) return "pgssub: too much object data";
            if (obj.Rle!.Length < obj.Length + p.Length) Array.Resize(ref obj.Rle, Math.Max(obj.Length + p.Length, obj.Rle.Length * 2));
            p.CopyTo(obj.Rle.AsSpan(obj.Length));
            obj.Length += p.Length;
            obj.Remaining -= p.Length;
            return null;
        }
        if (p.Length <= 7) return "pgssub: object segment too small";
        int size = (p[0] << 16 | U16(p, 1)) - 4, w = U16(p, 3), h = U16(p, 5);
        p = p[7..];
        if (p.Length > size) return $"Buffer dimension {p.Length} larger than the expected RLE data {size}";
        if (Par.Width < w || Par.Height < h || w == 0 || h == 0) return $"Bitmap dimensions ({w}x{h}) invalid.";
        (obj.W, obj.H, obj.Length, obj.Remaining) = (w, h, p.Length, size - p.Length);
        obj.Rle = p.ToArray();
        return null;
    }

    private string? ParsePresentation(ReadOnlySpan<byte> p, int len, long pts)
    {
        _pts = pts;
        int w = U16(p, 0), h = U16(p, 2);
        if (!BitmapPalette.ValidSize(w, h)) return $"pgssub: invalid dimensions {w}x{h}";
        (Par.Width, Par.Height) = (w, h);
        if (p.At(7) >> 6 != 0) ClearEpoch();
        (_paletteId, _count) = (p.At(9), p.At(10));
        if (_count > MaxReferences)
        {
            int count = _count;
            _count = MaxReferences;
            Report($"Invalid number of presentation objects {count}");
        }
        for (int i = 0, at = 11; i < _count; i++, at += 8)
        {
            if (len - at < 8)
            {
                _count = i;
                return "Insufficient space for object";
            }
            int flags = p.At(at + 3), x = U16(p, at + 4), y = U16(p, at + 6);
            if ((flags & 0x80) != 0) at += 8; // cropping is not applied
            if (x > Par.Width || y > Par.Height)
            {
                Report($"Subtitle out of video bounds. x = {x}, y = {y}, video width = {Par.Width}, video height = {Par.Height}.");
                x = y = 0;
            }
            _references[i] = new(U16(p, (flags & 0x80) != 0 ? at - 8 : at), x, y, (flags & 0x40) != 0);
        }
        return null;
    }

    private string? Display(Subtitle sub, ref bool got)
    {
        long pts = _pts != FFConst.NoPts ? _pts : sub.Pts;
        sub.Clear();
        (sub.Pts, sub.EndDisplayTime, _pts) = (pts, uint.MaxValue, FFConst.NoPts); // shown until the next one, which may be empty
        if (_count == 0)
        {
            got = true;
            return null;
        }
        if (_palettes.Find(x => x.Id == _paletteId).Colors is not { } colors)
        {
            sub.Clear();
            sub.Pts = 0;
            return $"Invalid palette id {_paletteId}";
        }
        got = true;
        foreach (var r in _references.AsSpan(0, _count))
        {
            var rect = new SubtitleRect { Type = SubtitleType.Bitmap, NbColors = 256, Palette = !_forcedOnly || r.Forced ? [.. colors] : new uint[256] };
            sub.Rects.Add(rect);
            if (_objects.Find(x => x.Id == r.Id) is not { } obj)
            {
                Report($"Invalid object id {r.Id}");
                continue;
            }
            (rect.Forced, rect.X, rect.Y) = (r.Forced, r.X, r.Y);
            if (obj.Rle is null) continue;
            if (obj.Remaining > 0) Report($"RLE data length {obj.Length} is {obj.Remaining} bytes shorter than expected");
            if (DecodeRle(obj) is { } data) (rect.W, rect.H, rect.Data) = (obj.W, obj.H, data);
        }
        return null;
    }

    private byte[]? DecodeRle(PgsObject obj)
    {
        ReadOnlySpan<byte> s = obj.Rle.AsSpan(0, obj.Length);
        int area = obj.W * obj.H, pixels = 0, lines = 0;
        if ((s.Length / 3 + 1L) * 0x3fff >= area)
        {
            var d = new byte[area];
            for (int i = 0; i < s.Length && lines < obj.H;)
            {
                byte color = s[i++];
                int run = 1;
                if (color == 0)
                {
                    int flags = s.At(i++);
                    run = flags & 0x3f;
                    if ((flags & 0x40) != 0) run = run << 8 | s.At(i++);
                    if ((flags & 0x80) != 0) color = s.At(i++);
                }
                if (run == 0)
                {
                    if (pixels % obj.W > 0) Report($"Decoded {pixels % obj.W} pixels, when line should be {obj.W} pixels");
                    lines++;
                }
                else if (pixels + run <= area)
                {
                    d.AsSpan(pixels, run).Fill(color);
                    pixels += run;
                }
            }
            if (pixels == area) return d;
        }
        Report("Insufficient RLE data for subtitle");
        return null;
    }
}
