// Ports of libavcodec/gifdec.c and gif.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Images;

internal sealed class GifDecoder : Decoder
{
    private const int DisposalNone = 0, DisposalBackground = 2, DisposalRestore = 3;
    private readonly Frame _frame = new();
    private readonly LzwDecoder _lzw = new();
    private readonly uint[] _globalPalette = new uint[256], _localPalette = new uint[256];
    private readonly uint _transColor;
    private byte[] _indices = [], _stored = [];
    private int _w, _h, _transparent = -1, _prevDisposal, _disposal, _gl, _gt, _gw, _gh;
    private bool _hasGlobal, _key, _keyOk;
    private uint _bg, _storedBg;

    public GifDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = PixelFormat.Bgra;
        _transColor = o.TryGetValue("trans_color", out var s) ? (uint)long.Parse(s) : 0x00ffffff;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _frame.Dispose();
        base.Dispose(disposing);
    }

    protected override void Decode(Packet pkt)
    {
        ReadOnlySpan<byte> data = pkt.Data;
        if (data.IsEmpty) return;
        var gb = new ByteReader(data);
        _key = data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8);
        if (_key)
        {
            _keyOk = false;
            _prevDisposal = DisposalNone;
            ReadHeader(ref gb);
            ImageUtil.SetDimensions(Par, _w, _h);
            _frame.Unref();
        }
        else if (!_keyOk) throw FFmpegException.InvalidData("cannot decode frame without keyframe");
        if (!_frame.HasBuffers)
        {
            ImageUtil.GetBuffer(_frame, Par, Pictures);
            _frame.Data(0).Clear();
        }
        else _frame.MakeWritable();
        while (true)
        {
            if (gb.Left <= 0) return;
            int code = gb.U8();
            if (code == 0x2c) { ReadImage(ref gb); break; }
            if (code == 0x21) ReadExtension(ref gb);
            else if (code == 0x3b) return;
            else throw FFmpegException.InvalidData("erroneous GIF block label");
        }
        _keyOk |= _key;
        var f = NewFrame();
        f.Ref(_frame);
        f.PictureType = _key ? PictureType.I : PictureType.P;
        f.IsKey = _key;
        SetTiming(f, pkt);
        Output(f);
    }

    private static void ReadPalette(ref ByteReader gb, Span<uint> pal)
    {
        foreach (ref uint v in pal) v = 0xFF000000 | gb.BE24();
    }

    private void ReadHeader(ref ByteReader gb)
    {
        if (gb.Left < 13) throw FFmpegException.InvalidData("GIF header too short");
        gb.Skip(6);
        _transparent = -1;
        _w = gb.LE16();
        _h = gb.LE16();
        int v = gb.U8(), bgIndex = gb.U8(), n = gb.U8();
        _hasGlobal = (v & 0x80) != 0;
        if (n != 0) Par.SampleAspectRatio = new(n + 15, 64);
        if (!_hasGlobal) return;
        n = 1 << ((v & 7) + 1);
        if (gb.Left < n * 3) throw FFmpegException.InvalidData("GIF palette too short");
        ReadPalette(ref gb, _globalPalette.AsSpan(0, n));
        _bg = _globalPalette[bgIndex];
    }

    private void ReadExtension(ref ByteReader gb)
    {
        if (gb.Left < 2) throw FFmpegException.InvalidData("GIF extension too short");
        int code = gb.U8(), len = gb.U8();
        if (code == 0xf9 && len == 4)
        {
            if (gb.Left < 5) throw FFmpegException.InvalidData("GIF extension too short");
            int flags = gb.U8();
            gb.Skip(2);
            int index = gb.U8();
            _transparent = (flags & 1) != 0 ? index : -1;
            _disposal = flags >> 2 & 7;
            if (_disposal > 3) _disposal = DisposalNone;
            len = gb.U8();
        }
        while (len != 0)
        {
            if (gb.Left < len + 1) throw FFmpegException.InvalidData("GIF extension too short");
            gb.Skip(len);
            len = gb.U8();
        }
    }

    private void FillRect(uint color, int l, int t, int w, int h)
    {
        for (int y = t; y < t + h; y++)
        {
            var row = _frame.Row(0, y, (l + w) * 4)[(l * 4)..];
            if (row.IsEmpty) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(row, color);
            for (int n = 4; n < row.Length; n *= 2) row[..Math.Min(n, row.Length - n)].CopyTo(row[n..]);
        }
    }

    private void ReadImage(ref ByteReader gb)
    {
        if (gb.Left < 9) throw FFmpegException.InvalidData("GIF image descriptor too short");
        int left = gb.LE16(), top = gb.LE16(), width = gb.LE16(), height = gb.LE16(), flags = gb.U8();
        uint[] pal = _globalPalette;
        if ((flags & 0x80) != 0)
        {
            int n = 1 << ((flags & 7) + 1);
            if (gb.Left < n * 3) throw FFmpegException.InvalidData("GIF palette too short");
            pal = _localPalette;
            ReadPalette(ref gb, pal.AsSpan(0, n));
        }
        else if (!_hasGlobal) throw FFmpegException.InvalidData("picture doesn't have either global or local palette");
        if (_key) FillRect(_transparent == -1 && _hasGlobal ? _bg : _transColor, 0, 0, _w, _h);
        if (width == 0 || width > _w) width = _w;
        if (left >= _w) throw FFmpegException.InvalidData($"Invalid left position: {left}");
        if (height == 0 || height > _h) height = _h;
        if (top >= _h) throw FFmpegException.InvalidData($"Invalid top position: {top}");
        int pw = Math.Min(width, _w - left);
        height = Math.Min(height, _h - top);

        if (_prevDisposal == DisposalBackground) FillRect(_storedBg, _gl, _gt, _gw, _gh);
        else if (_prevDisposal == DisposalRestore)
            for (int y = 0; y < _gh; y++) _stored.AsSpan(y * _gw * 4, _gw * 4).CopyTo(_frame.Row(0, _gt + y, (_gl + _gw) * 4)[(_gl * 4)..]);
        _prevDisposal = _disposal;
        if (_disposal != DisposalNone)
        {
            (_gl, _gt, _gw, _gh) = (left, top, pw, height);
            if (_disposal == DisposalBackground) _storedBg = _transparent >= 0 ? _transColor : _bg;
            else if (_disposal == DisposalRestore)
            {
                if (_stored.Length < pw * height * 4) _stored = new byte[pw * height * 4];
                for (int y = 0; y < height; y++) _frame.Row(0, top + y, (left + pw) * 4)[(left * 4)..].CopyTo(_stored.AsSpan(y * pw * 4));
            }
        }
        if (gb.Left < 2) throw FFmpegException.InvalidData("GIF image data too short");
        int codeSize = gb.U8();
        int size = width * height;
        if (_indices.Length < size) _indices = new byte[size];
        int rows = _lzw.Decode(gb.Rest, codeSize, false, _indices.AsSpan(0, size)) / width;
        if (rows != height) Log.Error("LZW decode failed");

        int pass = (flags & 0x40) != 0 ? 0 : -1, y1 = 0;
        int trans = _transparent;
        for (int y = 0; y < rows; y++)
        {
            var row = _frame.Row(0, top + y1, (left + pw) * 4)[(left * 4)..];
            var idx = _indices.AsSpan(y * width, pw);
            if (trans < 0)
                for (int x = 0; x < idx.Length; x++) BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(x * 4, 4), pal[idx[x]]);
            else
                for (int x = 0; x < idx.Length; x++)
                {
                    int i = idx[x];
                    if (i != trans) BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(x * 4, 4), pal[i]);
                }
            if (pass < 0) { y1++; continue; }
            y1 += pass switch { 2 => 4, 3 => 2, _ => 8 };
            while (y1 >= height) y1 = 4 >> pass++;
        }
        _transparent = -1;
        _disposal = DisposalNone;
    }
}

internal sealed class GifEncoder : Encoder
{
    private const int DefaultTransparency = 0x1f;
    public static readonly PixelFormat[] Formats = [PixelFormat.Rgb8, PixelFormat.Bgr8, PixelFormat.Rgb4_byte, PixelFormat.Bgr4_byte, PixelFormat.Gray, PixelFormat.Pal8];

    private readonly LzwEncoder _lzw = new(false);
    private readonly Frame _last = new();
    private readonly uint[] _palette = new uint[256], _framePalette = new uint[256];
    private readonly bool _offsetting, _transdiff, _image, _useGlobal;
    private readonly byte[] _line, _buf;
    private byte[] _shrunk = [];
    private bool _paletteLoaded, _started;
    private int _transIndex = -1;

    public GifEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        if (par.Width > 65535 || par.Height > 65535) throw FFmpegException.InvalidArgument("GIF does not support resolutions above 65535x65535");
        ImageUtil.SystematicPalette(_palette, par.PixelFormat);
        string fl = o.GetValueOrDefault("gifflags", "+offsetting+transdiff");
        (_offsetting, _transdiff) = (Flag(fl, "offsetting", 1), Flag(fl, "transdiff", 2));
        _image = o.GetInt("gifimage", 0) != 0;
        _useGlobal = o.GetInt("global_palette", 1) != 0;
        _line = new byte[par.Width];
        _buf = new byte[checked(par.Width * par.Height * 2 + 1000)];
    }

    private static bool Flag(string s, string name, int bit)
    {
        if (int.TryParse(s, out int n) && s[0] is not ('+' or '-')) return (n & bit) != 0;
        int i = s.IndexOf(name, StringComparison.Ordinal);
        if (i < 0) return s[0] is '+' or '-';
        return i == 0 || s[i - 1] != '-';
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _last.Dispose();
        base.Dispose(disposing);
    }

    private static int TransparencyIndex(ReadOnlySpan<uint> pal)
    {
        uint min = 255;
        int index = -1;
        for (int i = 0; i < pal.Length; i++) if (pal[i] >> 24 < min) (min, index) = (pal[i] >> 24, i);
        return min < 128 ? index : -1;
    }

    protected override void Encode(Frame f)
    {
        int w = f.Width, h = f.Height;
        ReadOnlySpan<uint> palette = default;
        if (f.PixelFormat == PixelFormat.Pal8)
        {
            ImageUtil.ReadPalette(f.Row(1, 0, 1024), _framePalette);
            palette = _framePalette;
            if (!_paletteLoaded)
            {
                palette.CopyTo(_palette);
                _transIndex = TransparencyIndex(palette);
                _paletteLoaded = true;
                if (_useGlobal) palette = default;
            }
            else if (palette.SequenceEqual(_palette)) palette = default;
        }
        var pkt = NewPacket();
        var bs = new ByteWriter(pkt.Alloc(checked(w * h * 2 + 16384)));
        WriteImage(ref bs, f, palette);
        pkt.Shrink(bs.Position);
        (pkt.Pts, pkt.Dts, pkt.Duration) = (f.Pts, f.Pts, f.Duration);
        if (_image || !_started) pkt.Flags = PacketFlags.Key;
        _started = true;
        if (!_image) { _last.Unref(); _last.Ref(f); }
        Output(pkt);
    }

    private static bool RowIs(Frame f, int y, int w, int value) => f.Row(0, y, w).IndexOfAnyExcept((byte)value) < 0;

    private static bool ColumnIs(Frame f, int x, int y0, int y1, int value)
    {
        for (int y = y0; y < y1; y++) if (f.Row(0, y, x + 1)[x] != value) return false;
        return true;
    }

    private void WriteImage(ref ByteWriter bs, Frame f, ReadOnlySpan<uint> palette)
    {
        int w = f.Width, h = f.Height, x0 = 0, y0 = 0, x1 = w - 1, y1 = h - 1, trans = _transIndex, disposal = 1, shrunkCount = 0;
        bool honor = _transdiff && _last.HasBuffers && palette.IsEmpty;
        Span<uint> shrunk = stackalloc uint[256];
        Span<byte> map = stackalloc byte[256];
        shrunk.Fill(uint.MaxValue);
        map.Clear();
        bool translucent = false;
        if (!_image && trans >= 0)
            for (int y = 0; y < h && !translucent; y++) translucent = f.Row(0, y, w).Contains((byte)trans);
        if (translucent)
        {
            honor = false;
            disposal = 2;
            if (_offsetting)
            {
                while (y0 < y1 && RowIs(f, y0, w, trans)) y0++;
                while (y1 > y0 && RowIs(f, y1, w, trans)) y1--;
                while (x0 < x1 && ColumnIs(f, x0, y0, y1, trans)) x0++;
                while (x1 > x0 && ColumnIs(f, x1, y0, y1, trans)) x1--;
            }
        }
        else if (_offsetting && _last.HasBuffers && palette.IsEmpty)
        {
            while (y0 < y1 && f.Row(0, y0, w).SequenceEqual(_last.Row(0, y0, w))) y0++;
            while (y1 > y0 && f.Row(0, y1, w).SequenceEqual(_last.Row(0, y1, w))) y1--;
            int l = x1, r = x0;
            for (int y = y0; y <= y1; y++)
            {
                var a = f.Row(0, y, w);
                var b = _last.Row(0, y, w);
                l = Math.Min(l, a[..l].CommonPrefixLength(b[..l]));
                int x = x1;
                while (x > r && a[x] == b[x]) x--;
                r = x;
            }
            x0 = l;
            x1 = Math.Max(r, x0);
        }
        int width = x1 + 1 - x0, height = y1 + 1 - y0, bcid;
        if (_image || !_started)
        {
            var pal = palette.IsEmpty ? _palette : palette;
            var sar = Par.SampleAspectRatio;
            long aspect = 0;
            if (sar.Num > 0 && sar.Den > 0)
            {
                aspect = sar.Num * 64L / sar.Den - 15;
                if (aspect is < 0 or > 255) aspect = 0;
            }
            bs.Write("GIF89a"u8);
            bs.LE16(w);
            bs.LE16(h);
            bcid = TransparencyIndex(pal);
            bs.U8(_useGlobal ? 0xF7 : 0x70);
            bs.U8(bcid < 0 ? DefaultTransparency : bcid);
            bs.U8((int)aspect);
            if (_useGlobal) foreach (uint v in pal) bs.BE24(v);
        }
        if (honor && trans < 0) trans = UnusedEntry(f, x0, y0, width, height);
        if (trans < 0) honor = false;
        if (!palette.IsEmpty || !_useGlobal)
        {
            var pal = palette.IsEmpty ? _palette : palette;
            for (int i = 0; i < 256; i++)
            {
                if (shrunk[..shrunkCount].Contains(pal[i])) continue;
                map[i] = (byte)shrunkCount;
                shrunk[shrunkCount++] = pal[i];
            }
        }
        bcid = honor || disposal == 2 ? trans : palette.IsEmpty ? -1 : TransparencyIndex(palette);
        bs.Write([0x21, 0xf9, 4, (byte)(disposal << 2 | (bcid >= 0 ? 1 : 0)), 5, 0, (byte)(bcid < 0 ? DefaultTransparency : shrunkCount != 0 ? map[bcid] : bcid), 0, 0x2c]);
        bs.LE16(x0);
        bs.LE16(y0);
        bs.LE16(width);
        bs.LE16(height);
        if (shrunkCount != 0)
        {
            int pow2 = MathUtil.Log2((uint)shrunkCount - 1);
            bs.U8(0x80 | pow2);
            for (int i = 0; i < 1 << (pow2 + 1); i++) bs.BE24(shrunk[i]);
        }
        else bs.U8(0);
        bs.U8(8);
        _lzw.Start();
        if (shrunkCount != 0 && _shrunk.Length == 0) _shrunk = new byte[w];
        for (int y = y0; y <= y1; y++)
        {
            ReadOnlySpan<byte> src = f.Row(0, y, w).Slice(x0, width);
            if (shrunkCount != 0)
            {
                for (int x = 0; x < src.Length; x++) _shrunk[x] = map[src[x]];
                src = _shrunk.AsSpan(0, width);
            }
            if (honor)
            {
                var r = _last.Row(0, y, w).Slice(x0, width);
                for (int x = 0; x < src.Length; x++) _line[x] = r[x] == src[x] ? (byte)trans : src[x];
                src = _line.AsSpan(0, width);
            }
            _lzw.Encode(src, _buf);
        }
        int len = _lzw.Finish(_buf);
        for (int p = 0; p < len; p += 255)
        {
            int n = Math.Min(255, len - p);
            bs.U8(n);
            bs.Write(_buf.AsSpan(p, n));
        }
        bs.U8(0);
    }

    private static int UnusedEntry(Frame f, int x0, int y0, int w, int h)
    {
        Span<bool> used = stackalloc bool[256];
        used.Clear();
        for (int y = 0; y < h; y++) foreach (byte b in f.Row(0, y0 + y, x0 + w)[x0..]) used[b] = true;
        return used.IndexOf(false);
    }
}
