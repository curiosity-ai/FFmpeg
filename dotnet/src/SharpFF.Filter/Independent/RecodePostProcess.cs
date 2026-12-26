// uspp: deblocking by coding shifted pictures again. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi and "ffmpeg -h filter=uspp"; A. Nosratinia, "Enhancement of JPEG-compressed images by re-application of JPEG", J. VLSI
// Signal Processing 27 (2001), for the principle; the snow encoder of SharpFF.Codec (LGPL). Which shifts belong to a quality, the size of the coded
// pictures, the options of the encoder and the dither were measured (dotnet/licences/independent-filters.md).
using System.Runtime.Intrinsics;
using SharpFF.Codec;
using SharpFF.Codec.Snow;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>
/// Codes the picture 2^quality times, each time shifted by another distance, and averages what decoders would show. Each shift has a
/// coder of its own, which sees all pictures, so that the later ones are predicted with motion compensation.
/// </summary>
internal sealed class RecodePostProcess : VideoFilter
{
    private const int Shifts = 16, MaxLevel = 8, Qp2Lambda = 118;

    /// <summary>One shift: the part of the padded picture that is coded, and its coder.</summary>
    private sealed class Pass
    {
        public int X, Y;
        public SnowEncoder? Snow;
        public Encoder? Encoder;
        public Decoder? Decoder;
    }

    private Pass[] _passes = [];
    private readonly ushort[][] _sums = new ushort[3][];
    private readonly Packet _packet = new();
    private Frame _padded = null!, _window = null!, _decoded = null!;
    private PixelFormat _coded;
    private QuantiserMap _quantisers = null!;
    private int _quality, _fixed;
    private long _count;
    private bool _bFrames;

    protected internal override void Init() => (_quality, _fixed, _bFrames) = (Options.I("quality"), Options.I("qp"), Options.B("use_bframe_qp"));

    /// <summary>The shifts of a quality. Each is spread evenly over 16x16 samples; the first four are special.</summary>
    private static List<(int X, int Y)> Grid(int quality)
    {
        var r = new List<(int, int)>();
        for (int y = 0; y < Shifts; y++)
            for (int x = 0; x < Shifts; x++)
                if (quality switch
                {
                    0 => x + y == 0,
                    1 => x == y && x % 8 == 0,
                    2 => (x, y) is (0, 0) or (8, 12) or (12, 8) or (4, 4),
                    3 => y % 2 == 0 && x == 5 * y % 16,
                    4 => x == 5 * y % 16,
                    5 => x % 8 == 5 * y % 8,
                    6 => x % 4 == ((y ^ y >> 1) & 3),
                    7 => (x + y) % 2 == 0,
                    _ => true,
                }) r.Add((x, y));
        return r;
    }

    protected internal override void ConfigureInput(Link l)
    {
        _quantisers = new(l.Width, l.Height);
        if (_quality == 0) return;
        _coded = l.PixelFormat switch { PixelFormat.Yuvj420p => PixelFormat.Yuv420p, PixelFormat.Yuvj444p => PixelFormat.Yuv444p, var f => f };
        int w = l.Width + Shifts, h = l.Height + Shifts;
        _padded = new Frame();
        _padded.AllocVideo(l.PixelFormat, w + Shifts, h + Shifts);
        _window = new Frame();
        _window.AllocVideo(_coded, w, h);
        _decoded = new Frame();
        for (int p = 0; p < l.Desc.PlaneCount; p++) _sums[p] = new ushort[PlaneW(l, p) * PlaneH(l, p)];

        string name = Options.Get("codec") ?? "snow";
        var info = CodecRegistry.FindEncoder(name) ?? throw Invalid($"uspp: encoder {name} not found");
        if (info.PixelFormats is { } known && !known.Contains(_coded)) throw Invalid($"uspp: the encoder {name} does not take {_coded}");
        var grid = Grid(_quality);
        _passes = new Pass[grid.Count];
        for (int i = 0; i < _passes.Length; i++)
        {
            // the only key frame is the first one, like in a decoder that runs on
            var options = new CodecOptions { ["g"] = "2147483647", ["qscale"] = "1", ["strict"] = "-2", ["flags"] = "+low_delay" };
            var par = new CodecParameters { CodecType = MediaType.Video, CodecId = info.Id, Width = w, Height = h, PixelFormat = _coded };
            var pass = _passes[i] = new() { X = grid[i].X, Y = grid[i].Y };
            if (name == "snow")
            {
                options["no_bitstream"] = "1";
                pass.Snow = new(par, new(1, 25), options);
                continue;
            }
            pass.Encoder = info.Create(par, new(1, 25), options);
            pass.Decoder = CodecRegistry.CreateDecoder(pass.Encoder.Par);
        }
    }

    public override void Dispose()
    {
        foreach (var p in _passes)
        {
            p.Snow?.Dispose();
            p.Encoder?.Dispose();
            p.Decoder?.Dispose();
        }
        base.Dispose();
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int quality = _fixed > 0 ? _fixed * Qp2Lambda : _quantisers.Update(f, _bFrames) ? _quantisers.Average() * Qp2Lambda : 0;
        if (quality == 0 || _quality == 0)
        {
            Send(0, f);
            return;
        }
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            Pad(f, p);
            Array.Clear(_sums[p]);
        }
        foreach (var pass in _passes) Run(pass, quality);
        _count++;
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++) Store(o, p);
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>The samples on each side of a plane of the padded picture.</summary>
    private (int W, int H) Border(int plane) => plane == 0 ? (Shifts, Shifts) : (Shifts >> In.Desc.Log2ChromaW, Shifts >> In.Desc.Log2ChromaH);

    /// <summary>Copies a plane into the padded picture, which has it mirrored on all sides.</summary>
    private void Pad(Frame f, int p)
    {
        int w = PlaneW(In, p), h = PlaneH(In, p);
        var (bw, bh) = Border(p);
        for (int y = 0; y < h; y++)
        {
            var d = _padded.Row(p, y + bh, w + 2 * bw);
            f.Row(p, y, w).CopyTo(d[bw..]);
            for (int x = 0; x < bw; x++)
            {
                d[bw - 1 - x] = d[bw + ShiftedTransform.Mirror(-1 - x, w)];
                d[bw + w + x] = d[bw + ShiftedTransform.Mirror(w + x, w)];
            }
        }
        for (int y = 1; y <= bh; y++)
        {
            _padded.Row(p, bh + ShiftedTransform.Mirror(-y, h), w + 2 * bw).CopyTo(_padded.Row(p, bh - y, w + 2 * bw));
            _padded.Row(p, bh + ShiftedTransform.Mirror(h - 1 + y, h), w + 2 * bw).CopyTo(_padded.Row(p, bh + h - 1 + y, w + 2 * bw));
        }
    }

    private void Run(Pass pass, int quality)
    {
        if (pass.Snow is { } snow)
        {
            var r = snow.Reconstruct(_padded, quality, pass.X, pass.Y);
            for (int p = 0; p < In.Desc.PlaneCount; p++) AddTo(p, pass, r.B, r.Plane(p), r.Stride(p));
            return;
        }
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = p == 0 ? _window.Width : -(-_window.Width >> In.Desc.Log2ChromaW), h = p == 0 ? _window.Height : -(-_window.Height >> In.Desc.Log2ChromaH), x = p == 0 ? pass.X : pass.X >> In.Desc.Log2ChromaW, y = p == 0 ? pass.Y : pass.Y >> In.Desc.Log2ChromaH;
            for (int i = 0; i < h; i++) _padded.Row(p, y + i, x + w)[x..].CopyTo(_window.Row(p, i, w));
        }
        _window.Pts = _count;
        pass.Encoder!.FrameQuality = quality;
        pass.Encoder.Send(_window);
        while (pass.Encoder.TryReceive(_packet)) pass.Decoder!.Send(_packet);
        if (!pass.Decoder!.TryReceive(_decoded)) throw Invalid("uspp: the codec does not return each picture at once");
        for (int p = 0; p < In.Desc.PlaneCount; p++) AddTo(p, pass, _decoded.Planes[p].Buffer!.Array, _decoded.Planes[p].Offset, _decoded.Planes[p].Stride);
    }

    /// <summary>Adds the part of a coded plane that shows the picture.</summary>
    private void AddTo(int p, Pass pass, byte[] coded, int offset, int stride)
    {
        int w = PlaneW(In, p), h = PlaneH(In, p);
        var (bw, bh) = Border(p);
        int x = bw - (p == 0 ? pass.X : pass.X >> In.Desc.Log2ChromaW), y = bh - (p == 0 ? pass.Y : pass.Y >> In.Desc.Log2ChromaH);
        for (int i = 0; i < h; i++)
        {
            ReadOnlySpan<byte> s = coded.AsSpan(offset + (y + i) * stride + x, w);
            var d = _sums[p].AsSpan(i * w, w);
            int k = 0;
            for (; k <= w - 16; k += 16)
            {
                var e = d.Slice(k, 16);
                (Vector256.Create((ReadOnlySpan<ushort>)e) + Vector256.WidenLower(Vector128.Create(s.Slice(k, 16)).ToVector256())).CopyTo(e);
            }
            for (; k < w; k++) d[k] += s[k];
        }
    }

    private void Store(Frame f, int p)
    {
        int w = PlaneW(In, p), h = PlaneH(In, p), shift = MaxLevel - _quality;
        Span<ushort> dither = stackalloc ushort[16];
        for (int y = 0; y < h; y++)
        {
            for (int k = 0; k < 16; k++) dither[k] = (ushort)(4 * ShiftedTransform.Dither[(y & 7) * 8 + (k & 7)]);
            var v = Vector256.Create((ReadOnlySpan<ushort>)dither);
            ReadOnlySpan<ushort> s = _sums[p].AsSpan(y * w, w);
            var d = f.Row(p, y, w);
            int x = 0;
            // at most 255 * 256 + 252, so 16 bits are enough
            for (; x <= w - 16; x += 16)
            {
                var r = (Vector256.Create(s.Slice(x, 16)) << shift) + v >> MaxLevel;
                Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(d[x..]);
            }
            for (; x < w; x++) d[x] = (byte)((s[x] << shift) + dither[x & 7] >> MaxLevel);
        }
    }
}
