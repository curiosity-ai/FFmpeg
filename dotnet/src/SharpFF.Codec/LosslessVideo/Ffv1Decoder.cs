// Port of libavcodec/ffv1dec.c and ffv1dec_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

public sealed class Ffv1Decoder : Decoder, ISliceWork
{
    private sealed class Slice : Ffv1Slice
    {
        public RacDecoder C;
        public int BufStart, BufEnd;    // slice data inside the packet
        public bool ResetContexts, Damaged, HeaderValid;
        public int PictureStructure;
        public Rational Sar;
        public int[] Mul = [];
    }

    private readonly Ffv1Context _f = new();
    private readonly Slice[] _slices;
    private readonly bool _initOk;
    private bool _keyFrameOk;
    private bool[] _sliceDamaged = [];  // survives until the next keyframe
    private readonly Frame _picture = new(), _last = new();
    private readonly SliceThreads _threads;
    private ReadOnlyMemory<byte> _data;

    public Ffv1Decoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        if (Par.Width <= 0 || Par.Height <= 0 || (long)Par.Width * Par.Height > int.MaxValue / 8) throw SharpFFException.InvalidData("ffv1: invalid picture size");
        (_f.Width, _f.Height, _f.BitsPerRawSample) = (Par.Width, Par.Height, Par.BitsPerRawSample);
        if (_f.Width <= 0 || _f.Height <= 0) throw SharpFFException.InvalidData("ffv1: missing picture size");
        if (Par.ExtraData.Length > 0) _f.ReadExtraHeader(Par.ExtraData);
        _f.MaxSliceCount = _f.NumHSlices * _f.NumVSlices;
        _slices = new Slice[_f.MaxSliceCount];
        for (int i = 0; i < _slices.Length; i++) _f.InitSlice(_slices[i] = new(), i);
        _threads = new(o.Threads);
        _initOk = true;
    }

    protected override void ResetState()
    {
        _picture.Unref();
        _last.Unref();
        _keyFrameOk = false;
    }

    protected override void Dispose(bool disposing)
    {
        _threads.Dispose();
        _picture.Dispose();
        _last.Dispose();
        base.Dispose(disposing);
    }

    protected override void Decode(Packet pkt)
    {
        if (!_initOk) return;
        _last.Unref();
        _last.MoveFrom(_picture);

        ReadOnlySpan<byte> data = pkt.Data;
        var c = new RacDecoder();
        c.Init(data);
        ReadFrameHeader(ref c, data);

        var p = _picture;
        p.AllocVideo(_f.PixFmt, _f.Width, _f.Height, pool: Pictures);
        p.PictureType = PictureType.I;
        p.IsKey = _f.KeyFrame;
        if (_f.Version < 3 && Par.FieldOrder > FieldOrder.Progressive)
        {
            p.Flags |= FrameFlags.Interlaced;
            if (Par.FieldOrder is FieldOrder.TT or FieldOrder.TB) p.Flags |= FrameFlags.TopFieldFirst;
        }
        (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        SetTiming(p, pkt);

        DecodeSlices(c, pkt);
        _last.Unref();
        if (p.SampleAspectRatio.Num == 0) p.SampleAspectRatio = Par.SampleAspectRatio;

        var f = NewFrame();
        f.Ref(p);
        Output(f);
    }

    private void ReadFrameHeader(ref RacDecoder c, ReadOnlySpan<byte> data)
    {
        byte key = 128;
        if (c.GetBit(ref key, data, RacTables.Default))
        {
            _f.KeyFrame = true;
            _keyFrameOk = false;
            ReadHeader(ref c, data);
            _keyFrameOk = true;
        }
        else
        {
            if (!_keyFrameOk) throw SharpFFException.InvalidData("Cannot decode non-keyframe without valid keyframe");
            _f.KeyFrame = false;
        }

        if (_f.Ac != Ffv1Context.AcGolombRice)
        {
            if (data.Length < _f.Width * _f.Height / (128 * 8)) throw SharpFFException.InvalidData("ffv1: packet too small");
        }
        else
        {
            int w = _f.Width, s = 1 + w / (1 << 23), i;
            w /= s;
            for (i = 0; w > 1 << Ffv1Context.Log2Run[i]; i++) w -= Ffv1Context.Log2Run[i];
            if (data.Length < (_f.Height + i + 6) / 8 * s) throw SharpFFException.InvalidData("ffv1: packet too small");
        }
    }

    private void ReadHeader(ref RacDecoder c, ReadOnlySpan<byte> data)
    {
        var f = _f;
        var t = RacTables.Default;
        Span<byte> state = stackalloc byte[Ffv1Context.ContextSize];
        state.Fill(128);
        f.ParseHeader(ref c, data, state);
        if (f.Bayer && f.CombinedVersion <= 0x40002) throw SharpFFException.InvalidData("Bayer requires aligned slice coordinates");
        (Par.PixelFormat, Par.BitsPerRawSample) = (f.PixFmt, f.BitsPerRawSample);
        if (f.Version < 2)
        {
            f.Quant[0] = Ffv1Context.ReadQuantTables(ref c, data, t);
            f.SliceCount = f.MaxSliceCount;
        }
        else if (f.Version < 3) f.SliceCount = c.GetSymbol(state, data, t);
        else
        {
            int p = c.End, trailer = 3 + (f.Ec != 0 ? 5 : 0);
            for (f.SliceCount = 0; f.SliceCount < Ffv1Context.MaxSlices && trailer < p; f.SliceCount++)
            {
                int size = Rb24(data, p - trailer);
                if (size + trailer > p) break;
                p -= size + trailer;
            }
        }
        if (f.SliceCount > Ffv1Context.MaxSlices || f.SliceCount <= 0 || f.SliceCount > f.MaxSliceCount)
            throw SharpFFException.InvalidData($"slice count {f.SliceCount} is invalid (max={f.MaxSliceCount})");
        if (_sliceDamaged.Length != f.SliceCount) _sliceDamaged = new bool[f.SliceCount];
        else Array.Clear(_sliceDamaged);

        for (int j = 0; j < f.SliceCount; j++)
        {
            var sc = _slices[j];
            if (f.Version == 2)
            {
                int sx = c.GetSymbol(state, data, t), sy = c.GetSymbol(state, data, t);
                int sw = c.GetSymbol(state, data, t) + 1, sh = c.GetSymbol(state, data, t) + 1;
                if (sx < 0 || sy < 0 || sw <= 0 || sh <= 0 || sx > f.NumHSlices - sw || sy > f.NumVSlices - sh)
                    throw SharpFFException.InvalidData("invalid slice position");
                sc.X = (int)(sx * (long)f.Width / f.NumHSlices);
                sc.Y = (int)(sy * (long)f.Height / f.NumVSlices);
                sc.Width = (int)((sx + sw) * (long)f.Width / f.NumHSlices) - sc.X;
                sc.Height = (int)((sy + sh) * (long)f.Height / f.NumVSlices) - sc.Y;
            }
            for (int i = 0; i < 4; i++) sc.Planes[i].Invalidate();
            for (int i = 0; i < f.PlaneCount && f.Version <= 2; i++)
            {
                int idx = 0;
                if (f.Version == 2)
                {
                    idx = c.GetSymbol(state, data, t);
                    if ((uint)idx >= (uint)f.QuantTableCount) throw SharpFFException.InvalidData("quant_table_index out of range");
                }
                (sc.Planes[i].QuantTableIndex, sc.Planes[i].ContextCount) = (idx, f.Quant[idx].ContextCount);
            }
        }
    }

    private static int Rb24(ReadOnlySpan<byte> d, int pos) => (uint)pos + 3 <= (uint)d.Length ? d[pos] << 16 | d[pos + 1] << 8 | d[pos + 2] : 0;

    private void DecodeSlices(RacDecoder first, Packet pkt)
    {
        var f = _f;
        ReadOnlySpan<byte> data = pkt.Data;
        int end = data.Length;
        bool damaged = false;
        for (int i = f.SliceCount - 1; i >= 0; i--)
        {
            var sc = _slices[i];
            long len = end;
            if (i != 0 || f.Version > 2)
            {
                int trailer = 3 + (f.Ec != 0 ? 5 : 0);
                len = trailer > end ? int.MaxValue : Rb24(data, end - trailer) + trailer;
            }
            if (end < len)
            {
                ClearPicture(); // damaged slices of the next picture are copied from it
                throw SharpFFException.InvalidData("Slice pointer chain broken");
            }
            int pos = i != 0 ? end - (int)len : 0;
            end -= (int)len;
            sc.Damaged = sc.HeaderValid = false;
            damaged |= _sliceDamaged[i];
            if (f.Ec != 0 && Crc.Crc32Ieee.Update(f.CrcRef, data.Slice(pos, (int)len)) != f.CrcRef)
            {
                Log.Error("slice CRC mismatch!");
                sc.Damaged = damaged = true;
            }
            (sc.BufStart, sc.BufEnd) = (pos, pos + (int)len);
            if (i != 0) sc.C.Init(data[pos..sc.BufEnd]);
            else
            {
                sc.C = first;
                sc.C.End = (int)len;
            }
        }

        _data = pkt.Memory;
        if (damaged)
        {
            // Damaged slices may miss their place or be on top of others (chroma of odd slices always is): start with zeros like C with a new buffer, and keep the order.
            // Without checksums this is not known here, but the last picture still replaces slices that turn out to be damaged.
            ClearPicture();
            for (int i = 0; i < f.SliceCount; i++) ((ISliceWork)this).RunSlice(i, 0);
        }
        else _threads.Execute(this, f.SliceCount);
        _data = default;

        Slice? header = null;
        for (int i = f.SliceCount - 1; i >= 0; i--)
        {
            var sc = _slices[i];
            if (sc.HeaderValid && (header is null || !sc.Damaged)) header = sc;
            if (sc.Damaged && _last.HasBuffers && _last.PixelFormat == _picture.PixelFormat)
            {
                CopyFromLast(sc);
                _sliceDamaged[i] = true;
            }
        }
        if (header is null) return;
        var p = _picture;
        if (header.PictureStructure == 1) p.Flags |= FrameFlags.Interlaced | FrameFlags.TopFieldFirst;
        else if (header.PictureStructure == 2) p.Flags = (p.Flags | FrameFlags.Interlaced) & ~FrameFlags.TopFieldFirst;
        else if (header.PictureStructure == 3) p.Flags &= ~FrameFlags.Interlaced;
        p.SampleAspectRatio = CheckSar(f.Width, f.Height, header.Sar) ? header.Sar : new(0, 1);
    }

    /// <summary>av_image_check_sar.</summary>
    internal static bool CheckSar(int w, int h, Rational sar)
    {
        if (sar.Den <= 0 || sar.Num < 0) return false;
        if (sar.Num == 0 || sar.Num == sar.Den) return true;
        return (sar.Num < sar.Den ? MathUtil.RescaleRnd(w, sar.Num, sar.Den, Rounding.Zero) : MathUtil.RescaleRnd(h, sar.Den, sar.Num, Rounding.Zero)) > 0;
    }

    private void ClearPicture()
    {
        var d = PixelFormats.Get(_picture.PixelFormat);
        for (int p = 0; p < _picture.PlaneCount; p++)
            for (int y = 0; y < d.PlaneHeight(p, _picture.Height); y++) _picture.Row(p, y, d.LineSize(p, _picture.Width)).Clear();
    }

    /// <summary>The rows of an RGB or Bayer slice from <paramref name="first"/> on, which have no data.</summary>
    private static void ClearRows(Frame pic, Slice sc, int first)
    {
        var d = PixelFormats.Get(pic.PixelFormat);
        for (int p = 0; p < pic.PlaneCount; p++)
        {
            int x = d.LineSize(p, sc.X), end = d.LineSize(p, sc.X + sc.Width);
            for (int y = sc.Y + first; y < sc.Y + sc.Height; y++) pic.Row(p, y, end)[x..].Clear();
        }
    }

    private void CopyFromLast(Slice sc)
    {
        var d = PixelFormats.Get(_picture.PixelFormat);
        for (int p = 0; p < _picture.PlaneCount; p++)
        {
            int sh = p is 1 or 2 ? _f.ChromaHShift : 0, sv = p is 1 or 2 ? _f.ChromaVShift : 0;
            int step = d.LineSize(p, 1 << sh);
            int x = (sc.X >> sh) * step, line = d.LineSize(p, sc.Width), rows = d.PlaneHeight(p, sc.Height);
            // C offsets every component by at most 2 bytes per pixel, even for packed RGB
            if (d.PlaneCount == 1) x = sc.X << (d.Comp[0].Depth > 8 ? 1 : 0);
            for (int y = 0; y < rows && sc.Width > 0; y++)
                _last.Row(p, (sc.Y >> sv) + y, x + line)[x..].CopyTo(_picture.Row(p, (sc.Y >> sv) + y, x + line)[x..]);
        }
    }

    void ISliceWork.RunSlice(int i, int thread)
    {
        var sc = _slices[i];
        try
        {
            DecodeSlice(sc, _sliceDamaged[i]);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {   // corrupt data made a table index leave its range
            sc.Damaged = true;
        }
    }

    private void DecodeSlice(Slice sc, bool wasDamaged)
    {
        var f = _f;
        bool rice = f.Ac == Ffv1Context.AcGolombRice;
        ReadOnlySpan<byte> buf = _data.Span[sc.BufStart..sc.BufEnd];
        if (wasDamaged) sc.Damaged = true;
        sc.RctBy = sc.RctRy = 1;
        if (f.Version > 2 && !DecodeSliceHeader(sc, buf))
        {
            sc.X = sc.Y = sc.Width = sc.Height = 0;
            sc.Damaged = true;
            return;
        }
        for (int i = 0; i < f.PlaneCount; i++) sc.Planes[i].Ensure(rice);
        if (f.KeyFrame || sc.ResetContexts) f.ClearSliceState(sc);
        else if (sc.Damaged) return;

        if (sc.Remap != 0 && !DecodeRemap(sc, buf))
        {
            sc.Damaged = true;
            return;
        }
        bool ac = !rice || sc.CodingMode == 1;
        BitReader gb = default;
        if (!ac)
        {
            byte s129 = 129;
            if (f.CombinedVersion >= 0x30002) sc.C.GetBit(ref s129, buf, f.Tables);
            int start = f.Version > 2 || sc.X == 0 && sc.Y == 0 ? sc.C.Pos - 1 : 0;
            if (start > sc.C.End) throw new IndexOutOfRangeException();
            gb = new BitReader(_data.Span[(sc.BufStart + start)..], sc.C.End - start);
        }

        var d = PixelFormats.Get(f.PixFmt);
        int ps = d.Comp[0].Step, w = sc.Width, h = sc.Height;
        var pic = _picture;
        if (f.Colorspace == 0 && (f.ChromaPlanes || !f.Transparency))
        {
            int cw = d.ChromaWidth(w), ch = d.ChromaHeight(h);
            if (f.ChromaPlanes) (cw, ch) = (MathUtil.CeilRShift(w, f.ChromaHShift), MathUtil.CeilRShift(h, f.ChromaVShift));
            int cx = sc.X >> f.ChromaHShift, cy = sc.Y >> f.ChromaVShift;
            DecodePlane(sc, ref gb, buf, 0, ps * sc.X, sc.Y, w, h, 0, 0, 1, ac);
            if (f.ChromaPlanes)
            {
                DecodePlane(sc, ref gb, buf, 1, ps * cx, cy, cw, ch, 1, 1, 1, ac);
                DecodePlane(sc, ref gb, buf, 2, ps * cx, cy, cw, ch, 1, 2, 1, ac);
            }
            if (f.Transparency)
            {
                bool v4gray = f.Version >= 4 && !f.ChromaPlanes;
                DecodePlane(sc, ref gb, buf, 3, ps * sc.X, sc.Y, w, h, v4gray ? 1 : 2, v4gray ? 1 : 3, 1, ac);
            }
        }
        else if (f.Colorspace == 0)
        {
            DecodePlane(sc, ref gb, buf, 0, ps * sc.X, sc.Y, w, h, 0, 0, 2, ac);
            DecodePlane(sc, ref gb, buf, 0, ps * sc.X + (ps >> 1), sc.Y, w, h, 1, 1, 2, ac);
        }
        else if (f.Bayer) DecodeBayer(sc, ref gb, buf, pic, w >> 1, h, ac);
        else DecodeRgb(sc, ref gb, buf, pic, ps, w, h, ac);

        if (ac && f.Version > 2)
        {
            byte s129 = 129;
            sc.C.GetBit(ref s129, buf, f.Tables);
            int v = sc.C.End - sc.C.Pos - 2 - (f.Ec != 0 ? 5 : 0);
            if (v != 0)
            {
                Log.Error($"bytestream end mismatching by {v}");
                sc.Damaged = true;
            }
        }
    }

    private bool DecodeSliceHeader(Slice sc, ReadOnlySpan<byte> buf)
    {
        var f = _f;
        var t = f.Tables;
        ref var c = ref sc.C;
        Span<byte> state = stackalloc byte[Ffv1Context.ContextSize];
        state.Fill(128);
        int sx = c.GetSymbol(state, buf, t), sy = c.GetSymbol(state, buf, t);
        int sw = c.GetSymbol(state, buf, t) + 1, sh = c.GetSymbol(state, buf, t) + 1;
        if (sx < 0 || sy < 0 || sw <= 0 || sh <= 0) return false;
        if (sx > f.NumHSlices - sw || sy > f.NumVSlices - sh) return false;
        sc.X = f.SliceCoord(f.Width, sx, f.NumHSlices, f.ChromaHShift);
        sc.Y = f.SliceCoord(f.Height, sy, f.NumVSlices, f.ChromaVShift);
        sc.Width = f.SliceCoord(f.Width, sx + sw, f.NumHSlices, f.ChromaHShift) - sc.X;
        sc.Height = f.SliceCoord(f.Height, sy + sh, f.NumVSlices, f.ChromaVShift) - sc.Y;
        if (f.Ac == Ffv1Context.AcGolombRice && sc.Width >= 1 << 23) return false;
        for (int i = 0; i < f.PlaneCount; i++)
        {
            var p = sc.Planes[i];
            int idx = c.GetSymbol(state, buf, t);
            if ((uint)idx >= (uint)f.QuantTableCount) return false;
            p.QuantTableIndex = idx;
            int count = f.Quant[idx].ContextCount;
            if (p.ContextCount < count) p.InvalidateState();
            p.ContextCount = count;
        }
        sc.PictureStructure = c.GetSymbol(state, buf, t);
        int num = c.GetSymbol(state, buf, t);
        sc.Sar = new(num, c.GetSymbol(state, buf, t));
        if (f.Version > 3)
        {
            sc.ResetContexts = c.GetBit(ref state[0], buf, t);
            sc.CodingMode = c.GetSymbol(state, buf, t);
            if (sc.CodingMode != 1 && f.Colorspace != 0)
            {
                sc.RctBy = c.GetSymbol(state, buf, t);
                sc.RctRy = c.GetSymbol(state, buf, t);
                if ((ulong)(long)sc.RctBy + (ulong)(long)sc.RctRy > 4) return false;
            }
            if (f.CombinedVersion >= 0x40004)
            {
                sc.Remap = c.GetSymbol(state, buf, t);
                if ((uint)sc.Remap > 2 || sc.Remap != 0 && !f.Flt) return false;
            }
        }
        if (f.BitsPerRawSample == 32 && sc.Remap == 0) return false;
        sc.HeaderValid = true;
        return true;
    }

    private bool DecodeRemap(Slice sc, ReadOnlySpan<byte> buf)
    {
        var f = _f;
        ref readonly var t = ref f.Tables.T;
        uint end = (uint)((1L << f.BitsPerRawSample) - 1);
        uint flip = sc.Remap == 2 ? end >> 1 : 0;
        if (sc.Mul.Length == 0) sc.Mul = new int[4097];
        var mul = sc.Mul;
        Span<byte> state = stackalloc byte[2 * 3 * 32];
        var c = sc.C;
        for (int p = 0; p < 1 + (f.ChromaPlanes ? 2 : 0) + (f.Transparency ? 1 : 0); p++)
        {
            int j = 0, lu = 0;
            bool chroma = p is 1 or 2 && f.ChromaPlanes;
            int pw = MathUtil.CeilRShift(sc.Width, chroma ? f.ChromaHShift : 0), ph = MathUtil.CeilRShift(sc.Height, chroma ? f.ChromaVShift : 0);
            int pixels = (int)Math.Min((long)pw * ph, end + 1L);
            int cap = 1 << Ffv1Context.PlaneCeilLog2(pixels);
            if (sc.FltMap[p] is null || sc.FltMap[p]!.Length < cap) sc.FltMap[p] = new int[cap];
            var map = sc.FltMap[p]!;
            state.Fill(128);
            int mulCount = c.GetSymbolInline(state, false, buf, in t);
            if ((uint)mulCount > 4096) return false;
            mul.AsSpan(0, mulCount).Fill(-1);
            mul[mulCount] = 1;
            state.Fill(128);
            int currentMul = 1;
            for (long i = 0; i <= end;)
            {
                uint run = (uint)c.GetSymbolInline(state.Slice(lu * 96, 32), false, buf, in t);
                uint run1 = lu != 0 ? run : 1;
                if (lu == 0) i += run * (uint)currentMul;
                while (run1-- != 0)
                {
                    if (currentMul > 1)
                    {
                        int delta = c.GetSymbolInline(state.Slice(lu * 96 + 32, 32), true, buf, in t);
                        if (delta <= -currentMul || delta > currentMul / 2) return false;
                        i += currentMul - 1 + delta;
                    }
                    if (i - 1 >= end) break;
                    if (j >= pixels) return false;
                    map[j++] = end <= 0xFFFF ? (ushort)(i ^ ((i & 0x8000) != 0 ? 0 : flip)) : (int)(i ^ ((i & 0x80000000) != 0 ? 0 : flip));
                    i++;
                    int ndx = (int)((i * mulCount) >> 32);
                    if (mul[ndx] < 0) mul[ndx] = c.GetSymbolInline(state.Slice(64, 32), false, buf, in t) & 0x3FFFFFFF;
                    currentMul = mul[ndx];
                }
                if (lu != 0) i += currentMul;
                if (run == 0) lu ^= 1;
            }
            if (j == 0) return false;
            sc.RemapCount[p] = j;
        }
        sc.C = c;
        return true;
    }

    // ------------------------------------------------------------------ planes

    private const int Pad = 3;

    /// <summary>decode_line; the current row starts at cur, the previous one at last (both inside sc.Samples, with 3 samples of padding).</summary>
    private bool DecodeLine(Slice sc, ref BitReader gb, ReadOnlySpan<byte> buf, int w, int cur, int last, int plane, int bits, bool wrap16, bool ac)
    {
        var s = sc.Samples;
        s[cur - 1] = s[last];
        s[last + w] = s[last + w - 1];
        // one extra leading and trailing entry in both rows
        var line = s.AsSpan(cur - 1, w + 1);
        var prev = s.AsSpan(last - 1, w + 2);
        if (bits == 0)
        {
            line[1..].Clear();
            return true;
        }
        if (ac ? sc.C.Overread > RacDecoder.MaxOverread : gb.BitsLeft < 1) return false;
        if (sc.CodingMode == 1)
        {
            DecodePcmLine(ref sc.C, buf, in _f.Tables.T, line[1..], bits, wrap16);
            return true;
        }
        var p = sc.Planes[plane];
        var q = _f.Quant[p.QuantTableIndex];
        if (ac)
            return q.FiveInputs
                ? LineRange<True>(ref sc.C, buf, in _f.Tables.T, in q.Q, p.State, line, prev, bits, wrap16 ? 16 : 0)
                : LineRange<False>(ref sc.C, buf, in _f.Tables.T, in q.Q, p.State, line, prev, bits, wrap16 ? 16 : 0);
        return q.FiveInputs
            ? LineRice<True>(sc, ref gb, in q.Q, p.Vlc!, line, prev, bits, wrap16 ? 16 : 0)
            : LineRice<False>(sc, ref gb, in q.Q, p.Vlc!, line, prev, bits, wrap16 ? 16 : 0);
    }

    private static void DecodePcmLine(ref RacDecoder rc, ReadOnlySpan<byte> buf, ref readonly RacTransitions t, Span<int> line, int bits, bool wrap16)
    {
        var c = rc;
        for (int x = 0; x < line.Length; x++)
        {
            int v = 0;
            for (int i = 0; i < bits; i++)
            {
                byte state = 128;
                v += v + c.Get(ref state, buf, in t);
            }
            line[x] = wrap16 ? (short)v : v;
        }
        rc = c;
    }

    /// <summary>get_context. d* are the sample differences in C's order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Context<TFive>(ref readonly QuantTables q, int l, int lt, int t, int rt, int ll, int tt) where TFive : struct, IFlag
    {
        int c = q[(l - lt) & 255] + q[((lt - t) & 255) + 256] + q[((t - rt) & 255) + 512];
        if (TFive.Value) c += q[((ll - l) & 255) + 768] + q[((tt - t) & 255) + 1024];
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool LineRange<TFive>(ref RacDecoder rc, ReadOnlySpan<byte> buf, ref readonly RacTransitions t, ref readonly QuantTables q,
        byte[]? states, Span<int> line, ReadOnlySpan<int> prev, int bits, int wrap) where TFive : struct, IFlag
    {
        var c = rc;
        var st = states.AsSpan();
        int mask = bits >= 32 ? -1 : (1 << bits) - 1;
        int ll = 0, l = line[0], lt = prev[0], top = prev[1];
        prev = prev[2..];
        line = line[1..];
        prev = prev[..line.Length];
        for (int x = 0; x < line.Length; x++)
        {
            if ((x & 1023) == 0 && c.Overread > RacDecoder.MaxOverread) return false;
            int rt = prev[x];
            int ctx = Context<TFive>(in q, l, lt, top, rt, ll, TFive.Value ? line[x] : 0);
            int sign = ctx >> 31;
            int diff = c.GetSymbolInline(st.Slice(((ctx ^ sign) - sign) * 32, 32), true, buf, in t);
            int v = (Ffv1Context.Median(l, top, lt) + ((diff ^ sign) - sign)) & mask;
            v = (v << wrap) >> wrap;
            line[x] = v;
            (ll, l, lt, top) = (l, v, top, rt);
        }
        rc = c;
        return true;
    }

    /// <summary>At least 57 bits from a bit position on, zeros after the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Bits(ReadOnlySpan<byte> buf, int pos)
    {
        int i = pos >> 3;
        return (i + 8 <= buf.Length ? BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(i, 8)) : LastBits(buf, i)) << (pos & 7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LastBits(ReadOnlySpan<byte> buf, int i)
    {
        ulong v = 0;
        for (int k = 0; k < 8; k++) v = v << 8 | (i + k < buf.Length ? buf[i + k] : 0u);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetVlcSymbol(ReadOnlySpan<byte> buf, ref int pos, ref VlcState s, int bits)
    {
        int k = s.GolombK();
        if (k > 20) k = 20;
        ulong cache = Bits(buf, pos);
        uint b = (uint)(cache >> 32);
        int log = MathUtil.Log2(b);
        if (log > 31 - 12)
        {
            b = (b >> (log - k)) + (uint)((30 - log) << k);
            pos += 32 + k - log;
        }
        else
        {
            b = (uint)(cache << 12 >> 1 >> (63 - bits)) + 11;
            pos += 12 + bits;
        }
        int v = (int)(b >> 1) ^ -(int)(b & 1);
        v ^= (2 * s.Drift + s.Count) >> 31;
        int ret = MathUtil.SignExtend(v + s.Bias, bits);
        s.Update(v);
        return ret;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // otherwise it is inlined for every plane, too much for one method
    private static bool LineRice<TFive>(Slice sc, ref BitReader gb, ref readonly QuantTables q, VlcState[] vlc,
        Span<int> line, ReadOnlySpan<int> prev, int bits, int wrap) where TFive : struct, IFlag
    {
        var buf = gb.Buffer;
        int pos = gb.Position, end = gb.SizeInBits, mask = bits >= 32 ? -1 : (1 << bits) - 1;
        // line[x + 1] / prev[x + 1] are sample[1][x] / sample[0][x]
        int w = line.Length - 1;
        prev = prev[..(w + 2)];
        int runCount = 0, runMode = 0, ll = 0, l = line[0], lt = prev[0], top = prev[1];
        for (int x = 0; ; x++)
        {
            // samples outside of runs
            int ctx = 0, sign = 0, rt = 0;
            if (runMode == 0)
            {
                for (; x < w; x++)
                {
                    if ((x & 1023) == 0 && pos >= end) return false;
                    rt = prev[x + 2];
                    ctx = Context<TFive>(in q, l, lt, top, rt, ll, TFive.Value ? line[x + 1] : 0);
                    if (ctx == 0) break;
                    sign = ctx >> 31;
                    int symbol = GetVlcSymbol(buf, ref pos, ref vlc[(ctx ^ sign) - sign], bits);
                    int s = (Ffv1Context.MedianMasked(l, top, lt) + ((symbol ^ sign) - sign)) & mask;
                    s = (s << wrap) >> wrap;
                    line[x + 1] = s;
                    (ll, l, lt, top) = (l, s, top, rt);
                }
                if (x >= w) break;
                (runMode, sign) = (1, 0);
            }
            else
            {
                if (x >= w) break;
                if ((x & 1023) == 0 && pos >= end) return false;
                rt = prev[x + 2];
                ctx = Context<TFive>(in q, l, lt, top, rt, ll, TFive.Value ? line[x + 1] : 0);
                sign = ctx >> 31;
                ctx = (ctx ^ sign) - sign;
            }

            if (runCount == 0 && runMode == 1)
            {
                int lr = Ffv1Context.Log2Run[sc.RunIndex];
                ulong cache = Bits(buf, pos++);
                if ((long)cache < 0)
                {
                    runCount = 1 << lr;
                    if (x + runCount <= w) sc.RunIndex++;
                }
                else
                {
                    runCount = (int)(cache << 1 >> 1 >> (63 - lr));
                    pos += lr;
                    if (sc.RunIndex != 0) sc.RunIndex--;
                    runMode = 2;
                }
            }
            int n = Math.Min(runCount, w - x) - 1;
            if (n > 0)
            {
                if (l == lt) prev.Slice(x + 1, n).CopyTo(line[(x + 1)..]);
                else
                    for (int i = x + 1; i <= x + n; i++)
                    {
                        int up = prev[i];
                        l = Ffv1Context.Median(l, up, prev[i - 1]);
                        l = (l << wrap) >> wrap;
                        line[i] = l;
                    }
                x += n;
                runCount -= n;
                ll = line[x - 1];
                l = line[x];
                lt = prev[x];
                top = prev[x + 1];
                rt = prev[x + 2];
            }
            int diff = 0;
            if (--runCount < 0)
            {
                runMode = 0;
                runCount = 0;
                diff = GetVlcSymbol(buf, ref pos, ref vlc[ctx], bits);
                if (diff >= 0) diff++;
            }
            int v = (Ffv1Context.Median(l, top, lt) + ((diff ^ sign) - sign)) & mask;
            v = (v << wrap) >> wrap;
            line[x + 1] = v;
            (ll, l, lt, top) = (l, v, top, rt);
        }
        gb.Seek(pos);
        return true;
    }

    private void DecodePlane(Slice sc, ref BitReader gb, ReadOnlySpan<byte> buf, int dataPlane, int xBytes, int yStart, int w, int h,
        int planeIndex, int remapIndex, int pixelStride, bool ac)
    {
        var f = _f;
        int raw = f.BitsPerRawSample, bits = raw, mask = 0;
        bool byteOut = raw <= 8;
        if (sc.Remap != 0)
        {
            bits = Ffv1Context.PlaneCeilLog2(sc.RemapCount[remapIndex]);
            mask = (1 << bits) - 1;
        }
        if (byteOut) bits = 8;
        bool wrap16 = bits >= 16;
        int cur = Pad, last = w + 6 + Pad;
        // Slices with an odd size share a column or row of chroma with the next one, which has the last word without threads.
        int outW = w, outH = h;
        if (dataPlane is 1 or 2)
        {
            int right = sc.X + sc.Width, below = sc.Y + sc.Height;
            if (right < f.Width && (right & ((1 << f.ChromaHShift) - 1)) != 0) outW--;
            if (below < f.Height && (below & ((1 << f.ChromaVShift) - 1)) != 0) outH--;
        }
        bool ended = false;
        sc.RunIndex = 0;
        sc.Samples.AsSpan(0, 2 * (w + 6)).Clear();
        int shift = f.PackedAtLsb || raw == 16 ? 0 : 16 - raw;
        for (int y = 0; y < h; y++)
        {
            (cur, last) = (last, cur);
            Span<int> row = sc.Samples.AsSpan(cur, w);
            if (ended) row.Clear();
            else if (!DecodeLine(sc, ref gb, buf, w, cur, last, planeIndex, bits, wrap16, ac))
            {
                // C leaves the rest as it is in the buffer; here it is defined
                ended = true;
                row.Clear();
            }
            if (y >= outH) continue;
            var dst = _picture.Data(dataPlane)[((yStart + y) * _picture.Stride(dataPlane) + xBytes)..];
            Span<int> src = row;
            if (sc.Remap != 0)
            {   // the prediction uses the coded value except for 8-bit output, where C remaps in place
                var map = sc.FltMap[remapIndex].AsSpan(0, mask + 1);
                src = byteOut ? row : sc.Samples.AsSpan(2 * (w + 6), w);
                for (int x = 0; x < w; x++) src[x] = map[row[x] & mask];
            }
            src = src[..outW];
            if (byteOut) PixelIO.StoreBytes(src, dst, pixelStride);
            else
            {
                if (shift != 0)
                {
                    var tmp = sc.Samples.AsSpan(2 * (w + 6), w);
                    for (int x = 0; x < src.Length; x++) tmp[x] = src[x] << shift | (ushort)src[x] >> (2 * raw - 16);
                    src = tmp[..outW];
                }
                PixelIO.StoreU16(src, dst, pixelStride);
            }
        }
    }

    private void DecodeRgb(Slice sc, ref BitReader gb, ReadOnlySpan<byte> buf, Frame pic, int ps, int w, int h, bool ac)
    {
        var f = _f;
        int raw = f.BitsPerRawSample, planes = f.Transparency ? 4 : 3;
        Span<int> bits = stackalloc int[4], mask = stackalloc int[4];
        f.ComputeBitsPerPlane(sc, bits, out int offset, mask);
        var s = sc.Samples;
        int step = w + 6;
        sc.RunIndex = 0;
        s.AsSpan(0, 8 * step).Clear();
        bool rct = sc.CodingMode != 1, wrap = !f.Use32Bit;
        // colour conversion writes to a third group of rows because the coded values predict the next row
        for (int y = 0; y < h; y++)
        {
            int cur = (y & 1) != 0 ? 0 : 1, last = cur ^ 1;
            for (int p = 0; p < planes; p++)
                if (!DecodeLine(sc, ref gb, buf, w, (p * 2 + cur) * step + Pad, (p * 2 + last) * step + Pad, (p + 1) / 2, bits[p], wrap && bits[p] >= 16, ac))
                {
                    ClearRows(pic, sc, y);
                    return;
                }
            ReadOnlySpan<int> g = s.AsSpan(cur * step + Pad, w), b = s.AsSpan((2 + cur) * step + Pad, w), r = s.AsSpan((4 + cur) * step + Pad, w), a = s.AsSpan((6 + cur) * step + Pad, w);
            int yy = sc.Y + y, xb = ps * sc.X;
            if (raw <= 8 && sc.Remap == 0)
            {
                PixelIO.RctToBgra(g, b, r, a, offset, sc.RctBy, sc.RctRy, rct, pic.Data(0)[(yy * pic.Stride(0) + xb)..]);
                continue;
            }
            Span<int> og = s.AsSpan(8 * step, w), ob = s.AsSpan(9 * step, w), or = s.AsSpan(10 * step, w), oa = s.AsSpan(11 * step, w);
            if (rct) PixelIO.InverseRct(g, b, r, offset, sc.RctBy, sc.RctRy, og, ob, or);
            else { g.CopyTo(og); b.CopyTo(ob); r.CopyTo(or); }
            a.CopyTo(oa);
            if (sc.Remap != 0)
            {
                Remap(og, sc.FltMap[0], mask[0]);
                Remap(ob, sc.FltMap[1], mask[1]);
                Remap(or, sc.FltMap[2], mask[2]);
                if (f.Transparency) Remap(oa, sc.FltMap[3], mask[3]);
            }
            Span<byte> D(int p) => pic.Data(p)[(yy * pic.Stride(p) + xb)..];
            if (raw <= 8) PixelIO.RctToBgra(og, ob, or, oa, 0, 0, 0, false, D(0));
            else if (raw == 32)
            {
                Bytes.Write(og, D(0));
                Bytes.Write(ob, D(1));
                Bytes.Write(or, D(2));
                if (f.Transparency) Bytes.Write(oa, D(3));
            }
            else
            {
                bool gFirst = f.Use32Bit || f.Transparency;
                PixelIO.StoreU16(gFirst ? og : ob, D(0), 1);
                PixelIO.StoreU16(gFirst ? ob : og, D(1), 1);
                PixelIO.StoreU16(or, D(2), 1);
                if (f.Transparency) PixelIO.StoreU16(oa, D(3), 1);
            }
        }
    }

    private static void Remap(Span<int> v, int[]? map, int mask)
    {
        var m = map.AsSpan(0, mask + 1);
        for (int x = 0; x < v.Length; x++) v[x] = m[v[x] & mask];
    }

    private void DecodeBayer(Slice sc, ref BitReader gb, ReadOnlySpan<byte> buf, Frame pic, int w, int h, bool ac)
    {
        var f = _f;
        Span<int> bits = stackalloc int[4], mask = stackalloc int[4];
        f.ComputeBitsPerPlane(sc, bits, out int offset, mask);
        var s = sc.Samples;
        int step = w + 6;
        sc.RunIndex = 0;
        s.AsSpan(0, 8 * step).Clear();
        for (int y = 0; y < h; y += 2)
        {
            int cur = (y & 2) != 0 ? 0 : 1, last = cur ^ 1;
            for (int p = 0; p < 4; p++)
                if (!DecodeLine(sc, ref gb, buf, w, (p * 2 + cur) * step + Pad, (p * 2 + last) * step + Pad, p == 1 ? 2 : p > 1 ? 1 : 0, bits[p], false, ac))
                {
                    ClearRows(pic, sc, y);
                    return;
                }
            ReadOnlySpan<int> r0 = s.AsSpan(cur * step + Pad, w), r1 = s.AsSpan((2 + cur) * step + Pad, w), r2 = s.AsSpan((4 + cur) * step + Pad, w), r3 = s.AsSpan((6 + cur) * step + Pad, w);
            var l0 = pic.Row(0, sc.Y + y, (sc.X + 2 * w) * 2)[(sc.X * 2)..];
            var l1 = pic.Row(0, sc.Y + y + 1, (sc.X + 2 * w) * 2)[(sc.X * 2)..];
            for (int x = 0; x < w; x++)
            {
                int gr = r0[x], gbv = r1[x], b = r2[x], r = r3[x];
                if (sc.CodingMode != 1)
                {
                    b -= offset;
                    r -= offset;
                    gr -= (b * sc.RctBy + r * sc.RctRy) >> 2;
                    b += gr;
                    r += gr;
                    int gd = gbv - offset;
                    gbv = gr - (gd >> 1);
                    gr = gbv + gd;
                }
                BinaryPrimitives.WriteUInt32LittleEndian(l0[(x * 4)..], (ushort)r | (uint)gr << 16);
                BinaryPrimitives.WriteUInt32LittleEndian(l1[(x * 4)..], (ushort)gbv | (uint)b << 16);
            }
        }
    }
}

/// <summary>Conversions between rows of int samples and frame bytes.</summary>
internal static class PixelIO
{
    public static void StoreBytes(ReadOnlySpan<int> src, Span<byte> dst, int stride)
    {
        if (stride == 1)
        {
            dst = dst[..src.Length];
            while (src.Length >= 32)
            {
                var m = Vector256.Create(255);
                var a = Vector256.Narrow((Vector256.Create(src) & m).AsUInt32(), (Vector256.Create(src[8..]) & m).AsUInt32());
                var b = Vector256.Narrow((Vector256.Create(src[16..]) & m).AsUInt32(), (Vector256.Create(src[24..]) & m).AsUInt32());
                Vector256.Narrow(a, b).CopyTo(dst);
                src = src[32..];
                dst = dst[32..];
            }
            for (int i = 0; i < src.Length; i++) dst[i] = (byte)src[i];
            return;
        }
        for (int i = 0; i < src.Length; i++) dst[i * stride] = (byte)src[i];
    }

    public static void StoreU16(ReadOnlySpan<int> src, Span<byte> dst, int stride)
    {
        if (stride == 1)
        {
            dst = dst[..(src.Length * 2)];
            while (src.Length >= 16)
            {
                var m = Vector256.Create(0xFFFF);
                Vector256.Narrow((Vector256.Create(src) & m).AsUInt32(), (Vector256.Create(src[8..]) & m).AsUInt32()).AsByte().CopyTo(dst);
                src = src[16..];
                dst = dst[32..];
            }
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(dst[(i * stride * 2)..], (ushort)src[i]);
    }

    public static void InverseRct(ReadOnlySpan<int> g, ReadOnlySpan<int> b, ReadOnlySpan<int> r, int offset, int by, int ry, Span<int> og, Span<int> ob, Span<int> or)
    {
        int n = g.Length, x = 0;
        b = b[..n]; r = r[..n]; og = og[..n]; ob = ob[..n]; or = or[..n];
        for (; x + 8 <= n; x += 8)
        {
            var vb = Vector256.Create(b.Slice(x, 8)) - Vector256.Create(offset);
            var vr = Vector256.Create(r.Slice(x, 8)) - Vector256.Create(offset);
            var vg = Vector256.Create(g.Slice(x, 8)) - ((vb * by + vr * ry) >> 2);
            vg.CopyTo(og[x..]);
            (vb + vg).CopyTo(ob[x..]);
            (vr + vg).CopyTo(or[x..]);
        }
        for (; x < n; x++)
        {
            int vb = b[x] - offset, vr = r[x] - offset, vg = g[x] - ((vb * by + vr * ry) >> 2);
            (og[x], ob[x], or[x]) = (vg, vb + vg, vr + vg);
        }
    }

    public static void RctToBgra(ReadOnlySpan<int> g, ReadOnlySpan<int> b, ReadOnlySpan<int> r, ReadOnlySpan<int> a, int offset, int by, int ry, bool rct, Span<byte> dst)
    {
        int n = g.Length, x = 0;
        b = b[..n]; r = r[..n]; a = a[..n]; dst = dst[..(n * 4)];
        if (!rct) offset = by = ry = 0;
        var keep = Vector256.Create(rct ? -1 : 0);
        for (; x + 8 <= n; x += 8)
        {
            var vb = Vector256.Create(b.Slice(x, 8)) - Vector256.Create(offset);
            var vr = Vector256.Create(r.Slice(x, 8)) - Vector256.Create(offset);
            var vg = Vector256.Create(g.Slice(x, 8)) - ((vb * by + vr * ry) >> 2);
            vb += vg & keep;
            vr += vg & keep;
            (vb + (vg << 8) + (vr << 16) + (Vector256.Create(a.Slice(x, 8)) << 24)).AsByte().CopyTo(dst.Slice(x * 4, 32));
        }
        for (; x < n; x++)
        {
            int vb = b[x] - offset, vr = r[x] - offset, vg = g[x] - ((vb * by + vr * ry) >> 2);
            if (rct) (vb, vr) = (vb + vg, vr + vg);
            BinaryPrimitives.WriteInt32LittleEndian(dst[(x * 4)..], vb + (vg << 8) + (vr << 16) + (a[x] << 24));
        }
    }

    /// <summary>Widens every step-th byte.</summary>
    public static void LoadBytes(ReadOnlySpan<byte> src, Span<int> dst, int step)
    {
        int x = 0;
        if (step == 1)
        {
            src = src[..dst.Length];
            for (; x + 32 <= dst.Length; x += 32)
            {
                var (lo, hi) = Vector256.Widen(Vector256.Create(src.Slice(x, 32)));
                var d = dst.Slice(x, 32);
                Vector256.WidenLower(lo).AsInt32().CopyTo(d);
                Vector256.WidenUpper(lo).AsInt32().CopyTo(d[8..]);
                Vector256.WidenLower(hi).AsInt32().CopyTo(d[16..]);
                Vector256.WidenUpper(hi).AsInt32().CopyTo(d[24..]);
            }
        }
        for (; x < dst.Length; x++) dst[x] = src[x * step];
    }

    /// <summary>Widens every step-th little-endian 16 bit word and shifts it right.</summary>
    public static void LoadU16(ReadOnlySpan<byte> src, Span<int> dst, int step, int shift)
    {
        int x = 0;
        if (step == 1)
            for (; x + 16 <= dst.Length; x += 16)
            {
                var v = Vector256.Create(src.Slice(x * 2, 32)).AsUInt16() >> shift;
                Vector256.WidenLower(v).AsInt32().CopyTo(dst[x..]);
                Vector256.WidenUpper(v).AsInt32().CopyTo(dst[(x + 8)..]);
            }
        for (; x < dst.Length; x++) dst[x] = BinaryPrimitives.ReadUInt16LittleEndian(src[(x * step * 2)..]) >> shift;
    }

    public static void SplitBgra(ReadOnlySpan<byte> src, Span<int> g, Span<int> b, Span<int> r, Span<int> a)
    {
        int n = g.Length, x = 0;
        b = b[..n]; r = r[..n]; a = a[..n]; src = src[..(n * 4)];
        var m = Vector256.Create(0xFFu);
        for (; x + 8 <= n; x += 8)
        {
            var v = Vector256.Create(src.Slice(x * 4, 32)).AsUInt32();
            (v & m).AsInt32().CopyTo(b[x..]);
            ((v >> 8) & m).AsInt32().CopyTo(g[x..]);
            ((v >> 16) & m).AsInt32().CopyTo(r[x..]);
            (v >> 24).AsInt32().CopyTo(a[x..]);
        }
        for (; x < n; x++) (b[x], g[x], r[x], a[x]) = (src[x * 4], src[x * 4 + 1], src[x * 4 + 2], src[x * 4 + 3]);
    }

    /// <summary>The forward RCT (or a copy when rct is false); wrap truncates to int16 like the C sample type.</summary>
    public static void ForwardRct(ReadOnlySpan<int> g, ReadOnlySpan<int> b, ReadOnlySpan<int> r, bool rct, int offset, int by, int ry, bool wrap,
        Span<int> og, Span<int> ob, Span<int> or)
    {
        int n = g.Length, x = 0, sh = wrap ? 16 : 0, m = rct ? -1 : 0;
        b = b[..n]; r = r[..n]; og = og[..n]; ob = ob[..n]; or = or[..n];
        for (; x + 8 <= n; x += 8)
        {
            var vg = Vector256.Create(g.Slice(x, 8));
            var sub = vg & Vector256.Create(m);
            var vb = Vector256.Create(b.Slice(x, 8)) - sub;
            var vr = Vector256.Create(r.Slice(x, 8)) - sub;
            vg += (vb * by + vr * ry) >> 2;
            (vg << sh >> sh).CopyTo(og[x..]);
            ((vb + Vector256.Create(offset)) << sh >> sh).CopyTo(ob[x..]);
            ((vr + Vector256.Create(offset)) << sh >> sh).CopyTo(or[x..]);
        }
        for (; x < n; x++)
        {
            int vg = g[x], vb = b[x] - (vg & m), vr = r[x] - (vg & m);
            vg += (vb * by + vr * ry) >> 2;
            (og[x], ob[x], or[x]) = (vg << sh >> sh, (vb + offset) << sh >> sh, (vr + offset) << sh >> sh);
        }
    }

    /// <summary>The forward 2x2 Bayer RCT: gm, gd, b, r.</summary>
    public static void BayerRct(ReadOnlySpan<int> r, ReadOnlySpan<int> gr, ReadOnlySpan<int> gb, ReadOnlySpan<int> b, int offset, int by, int ry,
        Span<int> ogm, Span<int> ogd, Span<int> ob, Span<int> or)
    {
        for (int x = 0; x < r.Length; x++)
        {
            int gd = gr[x] - gb[x], gm = gb[x] + (gd >> 1), vb = b[x] - gm, vr = r[x] - gm;
            (ogm[x], ogd[x], ob[x], or[x]) = (gm + ((vb * by + vr * ry) >> 2), gd + offset, vb + offset, vr + offset);
        }
    }
}
