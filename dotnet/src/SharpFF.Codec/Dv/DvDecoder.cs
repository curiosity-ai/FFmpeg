// Port of libavcodec/dvdec.c and the 2-4-8 transform of simple_idct.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Dv;

/// <summary>DV, DVCPRO, DVCPRO50 and DVCPRO HD video.</summary>
internal sealed class DvDecoder : Decoder
{
    private const int MaxBlocks = 5 * 8, TexBits = 10;

    private struct BlockInfo
    {
        public int Factors, Position, PartialCount;
        public ulong PartialBits; // left-aligned
        public bool Is248;
    }

    /// <summary>A buffer that bits are appended to; the 8 bytes after the last bit can be read.</summary>
    private ref struct BitSink(Span<byte> data)
    {
        private readonly Span<byte> _data = data;
        public int Count;

        /// <summary>bit_copy: appends the bits [from, to) of src.</summary>
        public void Append(ReadOnlySpan<byte> src, int from, int to)
        {
            while (from < to)
            {
                int n = Math.Min(to - from, 48), at = Count >> 3, shift = Count & 7;
                ulong bits = BinaryPrimitives.ReadUInt64BigEndian(src.Slice(from >> 3, 8)) << (from & 7) & ulong.MaxValue << (64 - n);
                ulong head = (ulong)(_data[at] & 0xff00 >> shift & 0xff) << 56;
                BinaryPrimitives.WriteUInt64BigEndian(_data.Slice(at, 8), head | bits >> shift);
                Count += n;
                from += n;
            }
        }
    }

    // level << 16 | run + 1 << 8 | length; offset << 8 | -bits for longer codes
    private static readonly int[] s_vlc = MakeVlc();

    private readonly byte[] _scan88 = new byte[64];
    private readonly uint[] _factors = new uint[2 * 4 * 16 * 64];
    private readonly short[] _blocks = new short[MaxBlocks * 64];
    private readonly BlockInfo[] _info = new BlockInfo[MaxBlocks];
    private readonly byte[] _mbBits = new byte[80 + 64], _segmentBits = new byte[5 * 80 + 64];
    private DvProfile? _sys;
    private Rational _sar;

    private readonly IdctKind _idct;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutIdct(Span<short> block, Span<byte> dst, int stride)
    {
        if (_idct == IdctKind.Simple) SimpleIdct.PutTransposed(block, dst, stride);
        else DecoderIdct.Put(_idct, block, dst, stride);
    }

    public DvDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _idct = DecoderIdct.Select(options);
        DecoderIdct.PermuteScan(_idct, MpegVideo.Mpeg12Data.ZigZag, _scan88);
        Par.ChromaLocation = 3; // top left
        _sar = par.SampleAspectRatio;
    }

    private static int[] MakeVlc()
    {
        var lens = new List<sbyte>();
        var symbols = new List<int>();
        for (int i = 0; i < DvTables.VlcLen.Length; i++)
        {
            int len = DvTables.VlcLen[i], run = DvTables.VlcRun[i] + 1, level = DvTables.VlcLevel[i];
            lens.Add((sbyte)(level != 0 ? len + 1 : len));
            symbols.Add(level << 8 | run);
            if (level == 0) continue;
            lens.Add((sbyte)(len + 1));
            symbols.Add(-level << 8 | run);
        }
        return Vlc.FromLengths(TexBits, lens.ToArray(), symbols.ToArray()).Table;
    }

    private void InitFactors(DvProfile p)
    {
        int f = 0;
        if (p.IsHd)
        {
            ReadOnlySpan<byte> qstep = [1, 1, 2, 3, 4, 5, 6, 7, 8, 16, 18, 20, 22, 24, 28, 52];
            var luma = p.Height == 720 ? DvTables.Weight720Y : DvTables.Weight1080Y;
            var chroma = p.Height == 720 ? DvTables.Weight720C : DvTables.Weight1080C;
            for (int c = 0; c < 4; c++)
                for (int s = 0; s < 16; s++)
                    for (int i = 0; i < 64; i++, f++)
                    {
                        _factors[f] = (uint)((qstep[s] << (c + 9)) * luma[i]);
                        _factors[f + 4096] = (uint)((qstep[s] << (c + 9)) * chroma[i]);
                    }
            return;
        }
        for (int j = 0; j < 2; j++)
        {
            var weight = j == 0 ? DvTables.Weight88 : DvTables.Weight248;
            for (int s = 0; s < 22; s++)
                for (int i = 0; i < 64; i++, f++)
                {
                    int area = i < 6 ? 0 : i < 21 ? 1 : i < 43 ? 2 : 3;
                    _factors[f] = (uint)weight[i] << (DvTables.QuantShifts[s * 4 + area] + 1);
                    _factors[f + 2816] = _factors[f] << 1;
                }
        }
    }

    /// <summary>dv_decode_ac: reads coefficients from the bits [at, end) of data; returns the new bit position.</summary>
    private static int DecodeAc(ReadOnlySpan<byte> data, int at, int end, ref BlockInfo mb, Span<short> block, ReadOnlySpan<uint> factors, ReadOnlySpan<byte> scan)
    {
        ReadOnlySpan<int> vlc = s_vlc;
        factors = factors[..64];
        scan = scan[..64];
        block = block[..64];
        int pos = mb.Position;
        ulong cache = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(at >> 3, 8)) << (at & 7);
        int valid = 57;
        if (mb.PartialCount > 0)
        {
            // the start of a code that began in another place
            cache = cache >> mb.PartialCount | mb.PartialBits;
            at -= mb.PartialCount;
            mb.PartialCount = 0;
        }
        while (true)
        {
            int e = vlc[(int)(cache >> (64 - TexBits))];
            int len = (sbyte)e;
            if (len < 0)
            {
                e = vlc[(int)(cache << TexBits >> (64 + len)) + (e >> 8)];
                len = TexBits - len; // like C, the size of the second table, not of the code: they differ for the unused code of (0, 0)
            }
            if (at + len > end)
            {
                int n = end - at; // < 16, otherwise a code could have been parsed
                (mb.PartialCount, mb.PartialBits) = (n, n == 0 ? 0 : cache & ulong.MaxValue << (64 - n));
                at = end;
                break;
            }
            at += len;
            pos += e >> 8 & 0xff;
            if (pos >= 64) break;
            block[scan[pos] & 63] = (short)((uint)(e >> 16) * factors[pos] + (1 << 13) >> 14);
            cache <<= len;
            if ((valid -= len) >= 16) continue;
            cache = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(at >> 3, 8)) << (at & 7);
            valid = 57;
        }
        mb.Position = pos;
        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int DecodeAc(ReadOnlySpan<byte> data, int at, int end, int n)
    {
        ref var mb = ref _info[n];
        return DecodeAc(data, at, end, ref mb, _blocks.AsSpan(n * 64, 64), _factors.AsSpan(mb.Factors, 64), mb.Is248 ? DvTables.Zigzag248 : _scan88);
    }

    /// <summary>dv_decode_video_segment.</summary>
    private void DecodeSegment(ReadOnlySpan<byte> buf, in DvProfile.Chunk chunk, Frame frame)
    {
        var sys = _sys!;
        int bpm = sys.BlocksPerMb;
        bool hd = sys.IsHd, segmentDamaged = false, retried = false;
        var sizes = sys.BlockSizes;
        int fieldModes = 0, damagedMbs = 0, sta = 0;

    retry:
        _blocks.AsSpan(0, 5 * bpm * 64).Clear();
        // pass 1: read DC and AC coefficients in blocks
        int at = chunk.Offset;
        var segment = new BitSink(_segmentBits);
        for (int m = 0; m < 5; m++)
        {
            int first = m * bpm, quant = buf[at + 3] & 15, status = buf[at + 3] >> 4;
            if (status == 14) segmentDamaged = true;
            if (m == 0) sta = status;
            else if (sta != status) segmentDamaged = true;
            at += 4;
            var bits = new BitSink(_mbBits);
            fieldModes &= ~(1 << m);
            for (int j = 0; j < bpm; j++)
            {
                int n = first + j, size = sizes[j];
                var d = buf.Slice(at, (size >> 3) + 8);
                int header = BinaryPrimitives.ReadInt16BigEndian(d);
                int mode = header >> 6 & 1, class1 = header >> 4 & 3;
                ref var mb = ref _info[n];
                if (hd)
                {
                    mb.Is248 = false;
                    mb.Factors = ((j >= 4 ? 64 : 0) + class1 * 16 + quant) * 64;
                    if (j == 0) fieldModes |= mode << m;
                }
                else
                {
                    mb.Is248 = mode != 0;
                    ReadOnlySpan<byte> offsets = [6, 3, 0, 1];
                    mb.Factors = ((class1 == 3 ? 44 : 0) + mode * 22 + quant + offsets[class1]) * 64;
                }
                _blocks[n * 64] = (short)((header >> 7) * 4 + 1024); // unsigned: 128 is not added in the transform
                at += size >> 3;
                mb.Position = mb.PartialCount = 0;
                int end = DecodeAc(d, 12, size, n);
                // the remaining bits of a finished block go into a new buffer
                if (mb.Position < 64) continue;
                bits.Append(d, end, size);
                if (mb.Position < 127)
                {
                    segmentDamaged = true;
                    damagedMbs |= 1 << m;
                }
            }
            if ((damagedMbs >> m & 1) != 0) continue;

            // pass 2: the unfinished blocks continue there
            int k = 0, pos = 0;
            for (; k < bpm; k++)
            {
                ref var mb = ref _info[first + k];
                if (mb.Position >= 64 || pos >= bits.Count) continue;
                pos = DecodeAc(_mbBits, pos, bits.Count, first + k);
                if (mb.Position < 64) break; // no need to look at other blocks
                if (mb.Position < 127)
                {
                    segmentDamaged = true;
                    damagedMbs |= 1 << m;
                }
            }
            // all blocks are finished: the extra bits can be used at the video segment level
            if (k >= bpm) segment.Append(_mbBits, pos, bits.Count);
        }

        // pass 3: over the whole video segment
        int read = 0;
        for (int n = 0; n < 5 * bpm; n++)
        {
            if (_info[n].Position < 64 && read < segment.Count && !segmentDamaged) read = DecodeAc(_segmentBits, read, segment.Count, n);
            if (_info[n].Position is < 64 or >= 127) continue;
            Log.Error($"AC EOB marker is absent pos={_info[n].Position}");
            segmentDamaged = true;
        }
        if (segmentDamaged && !retried)
        {
            Log.Error("Concealing bitstream errors");
            retried = true;
            goto retry;
        }

        for (int m = 0; m < 5; m++) PutMacroblock(buf, chunk[m], m * bpm, fieldModes >> m & 1, frame);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Put(int n, Span<byte> dst, int stride)
    {
        var block = _blocks.AsSpan(n * 64, 64);
        if (_info[n].Is248) Put248(block, dst, stride);
        else PutIdct(block, dst, stride);
    }

    private void PutMacroblock(ReadOnlySpan<byte> buf, int coordinates, int n, int field, Frame frame)
    {
        var sys = _sys!;
        int x = coordinates & 0xff, y = coordinates >> 8;
        // The odd half of a 720p frame (chan == 2,3) is displaced by 72/2 macroblocks
        if (sys.Height == 720 && (buf[1] & 0x0C) == 0) y -= y > 17 ? 18 : -72;
        bool is411 = sys.PixelFormat == PixelFormat.Yuv411p, wide411 = is411 && x >= 704 / 8, lastRow = y == 134;
        int stride = frame.Stride(0);
        var dst = frame.Data(0)[((y * stride + x) << 3)..];
        if (lastRow && field != 0)
        {
            for (int i = 0; i < 4; i++) PutLastRow(n + i, dst[((i & 1) * 8 + (i >> 1) * stride)..], 16, stride);
        }
        else
        {
            int line = stride << field;
            int below = sys.PixelFormat == PixelFormat.Yuv420p || wide411 || sys.Height >= 720 && !lastRow ? stride << (field != 0 ? 0 : 3) : 16;
            Put(n, dst, line);
            if (sys.SType == 4) Put(n + 2, dst[8..], line); // SD 4:2:2
            else
            {
                Put(n + 1, dst[8..], line);
                Put(n + 2, dst[below..], line);
                Put(n + 3, dst[(below + 8)..], line);
            }
        }
        n += 4;

        Span<byte> pixels = stackalloc byte[64];
        for (int plane = 2; plane > 0; plane--)
        {
            stride = frame.Stride(plane);
            dst = frame.Data(plane)[(((y >> (sys.PixelFormat == PixelFormat.Yuv420p ? 1 : 0)) * stride + (x >> (is411 ? 2 : 1))) << 3)..];
            if (wide411)
            {
                // the block holds two 4x8 blocks, one above the other in the picture
                Put(n++, pixels, 8);
                for (int i = 0; i < 8; i++)
                {
                    pixels.Slice(i * 8, 4).CopyTo(dst[(i * stride)..]);
                    pixels.Slice(i * 8 + 4, 4).CopyTo(dst[((i + 8) * stride)..]);
                }
            }
            else if (lastRow && field != 0)
            {
                PutLastRow(n++, dst, 8, stride);
                PutLastRow(n++, dst[stride..], 8, stride);
            }
            else
            {
                Put(n++, dst, stride << field);
                if (sys.BlocksPerMb == 8) Put(n++, dst[(lastRow ? 8 : stride << (field != 0 ? 0 : 3))..], stride << field);
            }
        }
    }

    /// <summary>One block of dv100_idct_put_last_row_field_*: its halves are 8x4 blocks of one field, side by side.</summary>
    private void PutLastRow(int n, Span<byte> dst, int distance, int stride)
    {
        var block = _blocks.AsSpan(n * 64, 64);
        DecoderIdct.Transform(_idct, block);
        for (int i = 0; i < 4; i++)
        {
            var a = Vector128.Create((ReadOnlySpan<short>)block.Slice(i * 8, 8));
            var b = Vector128.Create((ReadOnlySpan<short>)block.Slice(i * 8 + 32, 8));
            var p = Vector128.NarrowWithSaturation(Vector128.Max(a, default).AsUInt16(), Vector128.Max(b, default).AsUInt16());
            p.GetLower().CopyTo(dst[(2 * i * stride)..]);
            p.GetUpper().CopyTo(dst[(2 * i * stride + distance)..]);
        }
    }

    private const int W1 = 22725, W2 = 21407, W3 = 19266, W4 = 16383, W5 = 12873, W6 = 8867, W7 = 4520;

    /// <summary>ff_simple_idct248_put.</summary>
    private static void Put248(Span<short> block, Span<byte> dst, int stride)
    {
        block = block[..64];
        for (int i = 0; i < 64; i += 16)
        {
            var a = Vector128.Create((ReadOnlySpan<short>)block.Slice(i, 8));
            var b = Vector128.Create((ReadOnlySpan<short>)block.Slice(i + 8, 8));
            (a + b).CopyTo(block.Slice(i, 8));
            (a - b).CopyTo(block.Slice(i + 8, 8));
        }
        for (int i = 0; i < 64; i += 8) Row(block.Slice(i, 8));

        const int C1 = 2676, C2 = 1108, Shift = 17; // 0.6532814824 and 0.2705980501 * 4096
        for (int f = 0; f < 2; f++)
        {
            var a0 = Vector256.WidenLower(Vector256.Create(Vector128.Create((ReadOnlySpan<short>)block.Slice(f * 8, 8)), default));
            var a1 = Vector256.WidenLower(Vector256.Create(Vector128.Create((ReadOnlySpan<short>)block.Slice(f * 8 + 16, 8)), default));
            var a2 = Vector256.WidenLower(Vector256.Create(Vector128.Create((ReadOnlySpan<short>)block.Slice(f * 8 + 32, 8)), default));
            var a3 = Vector256.WidenLower(Vector256.Create(Vector128.Create((ReadOnlySpan<short>)block.Slice(f * 8 + 48, 8)), default));
            var round = Vector256.Create(1 << (Shift - 1));
            var c0 = ((a0 + a2) << 11) + round;
            var c2 = ((a0 - a2) << 11) + round;
            var c1 = a1 * C1 + a3 * C2;
            var c3 = a1 * C2 - a3 * C1;
            var p01 = Pack((c0 + c1) >> Shift, (c2 + c3) >> Shift);
            var p23 = Pack((c2 - c3) >> Shift, (c0 - c1) >> Shift);
            p01.GetLower().CopyTo(dst[(f * stride)..]);
            p01.GetUpper().CopyTo(dst[((f + 2) * stride)..]);
            p23.GetLower().CopyTo(dst[((f + 4) * stride)..]);
            p23.GetUpper().CopyTo(dst[((f + 6) * stride)..]);
        }

        static Vector128<byte> Pack(Vector256<int> a, Vector256<int> b)
        {
            var w = Vector256.NarrowWithSaturation(a, b);
            var u = Vector256.Max(w, Vector256<short>.Zero).AsUInt16();
            return Vector128.NarrowWithSaturation(u.GetLower(), u.GetUpper());
        }
    }

    /// <summary>idctRowCondDC_int16_8bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row(Span<short> r)
    {
        r = r[..8];
        int c1 = r[1], c2 = r[2], c3 = r[3], c4 = r[4], c5 = r[5], c6 = r[6], c7 = r[7];
        if ((c1 | c2 | c3 | c4 | c5 | c6 | c7) == 0)
        {
            r.Fill((short)(r[0] << 3));
            return;
        }
        int a0 = W4 * r[0] + (1 << 10), a1 = a0, a2 = a0, a3 = a0;
        a0 += W2 * c2;
        a1 += W6 * c2;
        a2 -= W6 * c2;
        a3 -= W2 * c2;
        int b0 = W1 * c1 + W3 * c3, b1 = W3 * c1 - W7 * c3, b2 = W5 * c1 - W1 * c3, b3 = W7 * c1 - W5 * c3;
        if ((c4 | c5 | c6 | c7) != 0)
        {
            a0 += W4 * c4 + W6 * c6;
            a1 -= W4 * c4 + W2 * c6;
            a2 -= W4 * c4 - W2 * c6;
            a3 += W4 * c4 - W6 * c6;
            b0 += W5 * c5 + W7 * c7;
            b1 -= W1 * c5 + W5 * c7;
            b2 += W7 * c5 + W3 * c7;
            b3 += W3 * c5 - W1 * c7;
        }
        (r[0], r[7]) = ((short)((a0 + b0) >> 11), (short)((a0 - b0) >> 11));
        (r[1], r[6]) = ((short)((a1 + b1) >> 11), (short)((a1 - b1) >> 11));
        (r[2], r[5]) = ((short)((a2 + b2) >> 11), (short)((a2 - b2) >> 11));
        (r[3], r[4]) = ((short)((a3 + b3) >> 11), (short)((a3 - b3) >> 11));
    }

    protected override void Decode(Packet packet)
    {
        var buf = packet.PaddedData;
        var sys = DvProfile.Find(Par, _sys, buf, packet.Size);
        if (sys is null || packet.Size < sys.FrameSize) throw SharpFFException.InvalidData("could not find dv frame profile");
        if (sys != _sys)
        {
            InitFactors(sys);
            _sys = sys;
        }
        (Par.PixelFormat, Par.Width, Par.Height, Par.FrameRate, Par.BitRate) = (sys.PixelFormat, sys.Width, sys.Height, sys.FrameRate, sys.BitRate);

        var control = buf.Slice(80 * 5 + 48 + 5, 8);
        bool hasControl = control[0] == DvProfile.VideoControl;
        if (hasControl) Par.SampleAspectRatio = _sar = DvProfile.Is169(buf[4] & 7, control) ? sys.Sar169 : sys.Sar43;

        var frame = NewFrame();
        try
        {
            frame.AllocVideo(sys.PixelFormat, MathUtil.Align(sys.Width, 16), MathUtil.Align(sys.Height, 16), pool: Pictures);
            (frame.Width, frame.Height) = (sys.Width, sys.Height);
            if (hasControl && sys.Height != 720)
            {
                bool interlaced = sys.Height == 1080 ? Par.FieldOrder != FieldOrder.Progressive : (control[3] & 0x10) != 0;
                bool top = sys.Height == 1080 ? interlaced && (control[3] & 0x40) != 0 : (control[3] & 0x40) == 0;
                if (interlaced) frame.Flags |= FrameFlags.Interlaced;
                if (top) frame.Flags |= FrameFlags.TopFieldFirst;
            }
            foreach (ref readonly var chunk in sys.Chunks.AsSpan()) DecodeSegment(buf, chunk, frame);
        }
        catch
        {
            Recycle(frame);
            throw;
        }
        frame.IsKey = true;
        frame.PictureType = PictureType.I;
        frame.SampleAspectRatio = _sar;
        (frame.ColorRange, frame.ColorPrimaries, frame.ColorTransfer, frame.ColorSpace, frame.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        SetTiming(frame, packet);
        Output(frame);
    }
}
