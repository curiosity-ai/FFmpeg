// Port of libavcodec/proresdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.ProRes;

/// <summary>Apple ProRes: all profiles, 4:2:2 and 4:4:4, 10 or 12 bit (chosen by the codec tag), alpha, progressive and interlaced.</summary>
internal sealed class ProResDecoder : Decoder
{
    private struct Slice
    {
        public int Offset, Size, MbX, MbY, MbCount;
    }

    private readonly int _depth;
    private readonly bool _gray, _skipAlpha;
    private readonly int _primaries, _transfer, _matrix; // of the container
    private readonly byte[] _progressiveScan = new byte[64], _interlacedScan = new byte[64];
    private readonly byte[] _qmatLuma = new byte[64], _qmatChroma = new byte[64];
    private readonly short[] _lumaScaled = new short[64], _chromaScaled = new short[64];
    private readonly short[] _blocks = new short[8 * 4 * 64];
    private readonly ushort[] _alpha = new ushort[8 * 4 * 64];
    private Slice[] _slices = [];
    private int _sliceCount;
    private byte[] _scan;
    private int _frameType, _alphaInfo;
    private bool _firstField, _topFieldFirst, _chroma444;

    public ProResDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        (_depth, Par.Profile) = par.CodecTag switch
        {
            0x6f637061 => (10, 0), // apco
            0x73637061 => (10, 1), // apcs
            0x6e637061 => (10, 2), // apcn
            0x68637061 => (10, 3), // apch
            0x68347061 => (12, 4), // ap4h
            0x78347061 => (12, 5), // ap4x
            _ => (10, -99),
        };
        if (Par.Profile < 0) Log.Warn($"Unknown prores profile {par.CodecTag}");
        Par.BitsPerRawSample = _depth;
        (_primaries, _transfer, _matrix) = (par.ColorPrimaries, par.ColorTransfer, par.ColorSpace);
        _gray = options.Gray;
        _skipAlpha = options.GetInt("skip_alpha", 0) != 0;
        SimpleIdct.TransposeScan(ProResData.ProgressiveScan, _progressiveScan);
        SimpleIdct.TransposeScan(ProResData.InterlacedScan, _interlacedScan);
        _scan = _progressiveScan;
    }

    protected override bool HandlesSkipFrame => true;

    protected override void Decode(Packet packet)
    {
        var data = packet.PaddedData;
        int size = packet.Size;
        if (size < 28 || !data.Slice(4, 4).SequenceEqual("icpf"u8)) throw SharpFFException.InvalidData("invalid frame header");
        int pos = 8 + DecodeFrameHeader(data[8..size]);
        if (SkipFrame == CodecOptions.DiscardAll) return;

        var frame = NewFrame();
        try
        {
            frame.AllocVideo(Par.PixelFormat, MathUtil.Align(Par.Width, 16), MathUtil.Align(Par.Height, _frameType != 0 ? 32 : 16), pool: Pictures);
            (frame.Width, frame.Height) = (Par.Width, Par.Height);
            _firstField = true;
            while (true)
            {
                int pictureSize = DecodePictureHeader(data, pos, size - pos);
                DecodePicture(data, frame);
                pos += pictureSize;
                if (_frameType == 0 || pos >= size || !_firstField) break;
                _firstField = false;
            }
        }
        catch
        {
            Recycle(frame);
            throw;
        }
        if (_frameType != 0) frame.Flags |= FrameFlags.Interlaced | (_topFieldFirst ? FrameFlags.TopFieldFirst : 0);
        frame.IsKey = true;
        frame.PictureType = PictureType.I;
        frame.SampleAspectRatio = Par.SampleAspectRatio;
        (frame.ColorRange, frame.ColorPrimaries, frame.ColorTransfer, frame.ColorSpace, frame.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        SetTiming(frame, packet);
        Output(frame);
    }

    private int DecodeFrameHeader(ReadOnlySpan<byte> buf)
    {
        int headerSize = BinaryPrimitives.ReadUInt16BigEndian(buf);
        if (headerSize > buf.Length) throw SharpFFException.InvalidData("wrong header size");
        if (BinaryPrimitives.ReadUInt16BigEndian(buf[2..]) > 1) throw SharpFFException.NotSupported("unsupported ProRes version");
        int width = BinaryPrimitives.ReadUInt16BigEndian(buf[8..]), height = BinaryPrimitives.ReadUInt16BigEndian(buf[10..]);
        if (width != Par.Width || height != Par.Height)
        {
            Log.Warn($"picture resolution change: {Par.Width}x{Par.Height} -> {width}x{height}");
            if (width == 0 || height == 0) throw SharpFFException.InvalidData("invalid picture size");
            (Par.Width, Par.Height) = (width, height);
        }
        _frameType = buf[12] >> 2 & 3;
        _alphaInfo = buf[17] & 0xf;
        if (_alphaInfo > 2) throw SharpFFException.InvalidData($"Invalid alpha mode {_alphaInfo}");
        if (_skipAlpha) _alphaInfo = 0;
        _scan = _frameType == 0 ? _progressiveScan : _interlacedScan;
        _topFieldFirst = _frameType == 1;
        _chroma444 = (buf[12] & 0xC0) == 0xC0;
        Par.PixelFormat = (_alphaInfo != 0, _depth == 10, _chroma444) switch
        {
            (true, true, true) => PixelFormat.Yuva444p10le,
            (true, true, false) => PixelFormat.Yuva422p10le,
            (true, false, true) => PixelFormat.Yuva444p12le,
            (true, false, false) => PixelFormat.Yuva422p12le,
            (false, true, true) => PixelFormat.Yuv444p10le,
            (false, true, false) => PixelFormat.Yuv422p10le,
            (false, false, true) => PixelFormat.Yuv444p12le,
            (false, false, false) => PixelFormat.Yuv422p12le,
        };
        // 0 and 2 both mean unknown, 3 is reserved; the container's values win over unknown ones
        Par.ColorPrimaries = buf[14] is 1 or (>= 4 and <= 12) or 22 ? buf[14] : _primaries;
        Par.ColorTransfer = buf[15] is 1 or (>= 4 and <= 18) ? buf[15] : _transfer;
        Par.ColorSpace = buf[16] is 1 or (>= 4 and <= 17) ? buf[16] : _matrix;
        Par.ColorRange = ColorRange.Mpeg;

        int pos = 20, flags = buf[19];
        if ((flags & 2) != 0)
        {
            LoadMatrix(buf, pos, _qmatLuma);
            pos += 64;
        }
        else _qmatLuma.AsSpan().Fill(4);
        if ((flags & 1) != 0) LoadMatrix(buf, pos, _qmatChroma);
        else _qmatLuma.CopyTo(_qmatChroma, 0);
        return headerSize;

        static void LoadMatrix(ReadOnlySpan<byte> buf, int pos, byte[] m)
        {
            if (buf.Length - pos < 64) throw SharpFFException.InvalidData("Header truncated");
            for (int i = 0; i < 64; i++) m[i >> 3 | (i & 7) << 3] = buf[pos + i];
        }
    }

    /// <summary>Fills the slice table; returns the size of the picture.</summary>
    private int DecodePictureHeader(ReadOnlySpan<byte> data, int start, int size)
    {
        var buf = data[start..];
        int headerSize = buf[0] >> 3;
        if (headerSize < 8 || headerSize > size) throw SharpFFException.InvalidData("wrong picture header size");
        uint pictureSize = BinaryPrimitives.ReadUInt32BigEndian(buf[1..]);
        if (pictureSize > (uint)size) throw SharpFFException.InvalidData("wrong picture data size");
        int log2Width = buf[7] >> 4;
        if (log2Width > 3 || (buf[7] & 0xF) != 0) throw SharpFFException.InvalidData("unsupported slice resolution");
        int sliceWidth = 1 << log2Width;
        int mbWidth = (Par.Width + 15) >> 4, mbHeight = _frameType != 0 ? (Par.Height + 31) >> 5 : (Par.Height + 15) >> 4;
        // QuickTime ignores the written slice count
        int count = mbHeight * ((mbWidth >> log2Width) + BitOperations.PopCount((uint)(mbWidth & (sliceWidth - 1))));
        if (headerSize + count * 2 > size) throw SharpFFException.InvalidData("wrong slice count");
        if (_slices.Length < count) _slices = new Slice[count];
        _sliceCount = count;

        int index = start + headerSize, pos = index + count * 2, mbX = 0, mbY = 0, mbCount = sliceWidth;
        for (int i = 0; i < count; i++)
        {
            int sliceSize = BinaryPrimitives.ReadUInt16BigEndian(data[(index + i * 2)..]);
            while (mbWidth - mbX < mbCount) mbCount >>= 1;
            _slices[i] = new() { Offset = pos, Size = sliceSize, MbX = mbX, MbY = mbY, MbCount = mbCount };
            pos += sliceSize;
            if (sliceSize < 6) throw SharpFFException.InvalidData("wrong slice data size");
            mbX += mbCount;
            if (mbX == mbWidth)
            {
                mbCount = sliceWidth;
                mbX = 0;
                mbY++;
            }
            if (pos > start + size) throw SharpFFException.InvalidData("slice out of bounds");
        }
        return (int)pictureSize;
    }

    private void DecodePicture(ReadOnlySpan<byte> data, Frame frame)
    {
        int errors = 0;
        bool firstOk = false;
        for (int i = 0; i < _sliceCount; i++)
        {
            bool ok = DecodeSlice(data, in _slices[i], frame);
            if (!ok) errors++;
            if (i == 0) firstOk = ok;
        }
        if (errors > 0) frame.Flags |= FrameFlags.Corrupt;
        if (errors >= _sliceCount && !firstOk) throw SharpFFException.InvalidData("error decoding picture");
    }

    private bool DecodeSlice(ReadOnlySpan<byte> data, in Slice slice, Frame frame)
    {
        var buf = data[slice.Offset..];
        int headerSize = buf[0] >> 3;
        int qscale = Math.Clamp((int)buf[1], 1, 224);
        if (qscale > 128) qscale = (qscale - 96) << 2;
        int ySize = BinaryPrimitives.ReadUInt16BigEndian(buf[2..]), uSize = BinaryPrimitives.ReadUInt16BigEndian(buf[4..]);
        int vSize = slice.Size - ySize - uSize - headerSize;
        if (headerSize > 7) vSize = BinaryPrimitives.ReadUInt16BigEndian(buf[6..]);
        int aSize = slice.Size - ySize - uSize - vSize - headerSize;
        if (vSize < 0 || headerSize + ySize + uSize + vSize > slice.Size)
        {
            Log.Error("invalid plane data size");
            ClearSlice(slice, frame, 0);
            return false;
        }
        buf = buf[headerSize..];
        short[] luma = _lumaScaled, chroma = _chromaScaled;
        for (int i = 0; i < 64; i++)
        {
            luma[i] = (short)(_qmatLuma[i] * qscale);
            chroma[i] = (short)(_qmatChroma[i] * qscale);
        }

        int field = _frameType != 0 ? 1 : 0;
        int lumaStride = frame.Stride(0) << field, chromaStride = frame.Stride(1) << field;
        int lumaPos = (slice.MbY << 4) * lumaStride + (slice.MbX << 5);
        int chromaPos = (slice.MbY << 4) * chromaStride + (slice.MbX << (_chroma444 ? 5 : 4));
        if (field != 0 && _firstField != _topFieldFirst)
        {
            lumaPos += frame.Stride(0);
            chromaPos += frame.Stride(1);
        }

        if (!DecodePlane(buf, ySize, slice.MbCount, 2, true, luma, frame.Data(0)[lumaPos..], lumaStride)) return ClearSlice(slice, frame, 0);
        int log2Blocks = _chroma444 ? 2 : 1;
        if (_gray) ClearSlice(slice, frame, 1, 3);
        // some encodes have empty chroma scans to simulate grayscale
        else if (!DecodePlane(buf[ySize..], uSize, slice.MbCount, log2Blocks, false, chroma, frame.Data(1)[chromaPos..], chromaStride)) return ClearSlice(slice, frame, 1);
        else if (!DecodePlane(buf[(ySize + uSize)..], vSize, slice.MbCount, log2Blocks, false, chroma, frame.Data(2)[chromaPos..], chromaStride)) return ClearSlice(slice, frame, 2);
        if (_alphaInfo != 0 && aSize != 0) DecodeAlpha(buf[(ySize + uSize + vSize)..], aSize, slice.MbCount, frame.Data(3)[lumaPos..], lumaStride);
        else if (_alphaInfo != 0) ClearSlice(slice, frame, 3);
        return true;
    }

    /// <summary>
    /// The planes of a damaged slice from <paramref name="plane"/> on. C leaves them as they are in the buffer: zero in a new one,
    /// anything in a recycled one. Always zero here, so that the output is reproducible.
    /// </summary>
    private bool ClearSlice(in Slice slice, Frame frame, int plane, int end = 4)
    {
        var d = PixelFormats.Get(frame.PixelFormat);
        int field = _frameType != 0 ? 1 : 0, first = field != 0 && _firstField != _topFieldFirst ? 1 : 0;
        for (int p = plane; p < Math.Min(frame.PlaneCount, end); p++)
        {
            int stride = frame.Stride(p), line = d.LineSize(p, slice.MbCount * 16), pos = d.LineSize(p, slice.MbX * 16);
            for (int y = 0; y < 16; y++) frame.Data(p).Slice((((slice.MbY * 16 + y) << field) + first) * stride + pos, line).Clear();
        }
        return false;
    }

    /// <summary>decode_slice_luma and decode_slice_chroma, which differ in the order of the blocks.</summary>
    private bool DecodePlane(ReadOnlySpan<byte> buf, int size, int mbCount, int log2BlocksPerMb, bool luma, short[] qmat, Span<byte> dst, int stride)
    {
        int count = mbCount << log2BlocksPerMb;
        var blocks = _blocks.AsSpan(0, count * 64);
        blocks.Clear();
        if ((size > 0 || luma) && !DecodeCoefficients(buf, size, blocks, count)) return false;
        for (int i = 0; i < count; i++)
        {
            int inMb = i & 3;
            int pos = log2BlocksPerMb == 1 ? (i >> 1) * 16 + (i & 1) * 8 * stride
                : luma ? (i >> 2) * 32 + (inMb & 1) * 16 + (inMb >> 1) * 8 * stride
                : (i >> 2) * 32 + (inMb >> 1) * 16 + (inMb & 1) * 8 * stride;
            ProResIdct.Put(blocks.Slice(i * 64, 64), qmat, dst[pos..], stride, _depth);
        }
        return true;
    }

    /// <summary>
    /// DECODE_CODEWORD: codeword at the top of the cache. Rice code up to switch_bits leading zeros, then exponential Golomb.
    /// Sets bits > 31 for invalid codes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Codeword(ulong cache, int codebook, out int bits)
    {
        uint buf = (uint)(cache >> 32);
        int switchBits = codebook & 3, riceOrder = codebook >> 5, expOrder = codebook >> 2 & 7;
        int q = BitOperations.LeadingZeroCount(buf | 1);
        if (q > switchBits)
        {
            bits = expOrder - switchBits + (q << 1);
            return (buf >> (32 - bits)) - (1u << expOrder) + ((uint)(switchBits + 1) << riceOrder);
        }
        bits = q + 1 + riceOrder;
        return ((uint)q << riceOrder) + (buf >> (32 - bits) & ((1u << riceOrder) - 1));
    }

    /// <summary>64 bits from bit position pos, of which at least 57 are valid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load(ReadOnlySpan<byte> buf, int pos) => BinaryPrimitives.ReadUInt64BigEndian(buf[(pos >> 3)..]) << (pos & 7);

    /// <summary>decode_dc_coeffs and decode_ac_coeffs. buf is followed by at least 64 more bytes.</summary>
    private bool DecodeCoefficients(ReadOnlySpan<byte> buf, int size, Span<short> blocks, int count)
    {
        int end = size * 8, pos = 0;
        uint code = Codeword(Load(buf, pos), 0xB8, out int bits);
        if (bits > 31) return false;
        pos += bits;
        short dc = (short)((code >> 1) ^ (uint)-(int)(code & 1));
        blocks[0] = dc;
        code = 5;
        int sign = 0;
        ReadOnlySpan<byte> dcCodebook = ProResData.DcCodebook;
        for (int i = 1; i < count; i++)
        {
            if (pos > end) pos = end; // the C reader stops at the end of the data
            code = Codeword(Load(buf, pos), dcCodebook[(int)Math.Min(code, 6)], out bits);
            if (bits > 31) return false;
            pos += bits;
            if (code != 0) sign ^= -(int)(code & 1); else sign = 0;
            dc += (short)((((int)(code + 1) >> 1) ^ sign) - sign);
            blocks[i * 64] = dc;
        }

        ReadOnlySpan<byte> runToCb = ProResData.RunToCb, levelToCb = ProResData.LevelToCb, scan = _scan.AsSpan(0, 64);
        int log2Count = BitOperations.Log2((uint)count), max = 64 << log2Count, mask = count - 1;
        uint run = 4, level = 2, p = (uint)mask;
        while (true)
        {
            int left = end - pos;
            if (left <= 0) break;
            ulong c = Load(buf, pos);
            if (left < 32 && c >> (64 - left) == 0) break;
            run = Codeword(c, runToCb[(int)Math.Min(run, 15)], out bits);
            if (bits > 31) return false;
            p += run + 1;
            if (p >= (uint)max) return false;
            pos += bits;
            if (bits > 24)
            {
                if (pos > end) pos = end;
                c = Load(buf, pos);
            }
            else c <<= bits;
            level = Codeword(c, levelToCb[(int)Math.Min(level, 9)], out bits);
            if (bits > 31) return false;
            level++;
            int s = (int)((long)(c << bits) >> 63);
            pos += bits + 1;
            blocks[(int)((p & (uint)mask) << 6) + scan[(int)(p >> log2Count) & 63]] = (short)(((int)level ^ s) - s);
        }
        return true;
    }

    /// <summary>decode_slice_alpha with unpack_alpha.</summary>
    private void DecodeAlpha(ReadOnlySpan<byte> buf, int size, int mbCount, Span<byte> dst, int stride)
    {
        int count = mbCount * 256, i = 0;
        bool wide = _alphaInfo == 2;
        int bits = wide ? 16 : 8, mask = (1 << bits) - 1, alpha = mask;
        int down = wide ? 16 - _depth : 0, up = _depth - 8;
        var samples = _alpha.AsSpan(0, count);
        var br = new BitReader(buf, size);
        do
        {
            do
            {
                int v;
                if (br.ReadBit()) v = (int)br.Read(bits);
                else
                {
                    v = (int)br.Read(wide ? 7 : 4);
                    int sign = v & 1;
                    v = (v + 2) >> 1;
                    if (sign != 0) v = -v;
                }
                alpha = (alpha + v) & mask;
                samples[i++] = (ushort)(wide ? alpha >> down : alpha << up | alpha >> (8 - up));
            }
            while (i < count && br.BitsLeft > 0 && br.ReadBit());
            int run = (int)br.Read(4);
            if (run == 0) run = (int)br.Read(11);
            run = Math.Min(run, count - i);
            samples.Slice(i, run).Fill((ushort)(wide ? alpha >> down : alpha << up | alpha >> (8 - up)));
            i += run;
        }
        while (i < count);
        for (int y = 0; y < 16; y++) Bytes.Write((ReadOnlySpan<ushort>)samples.Slice(y * mbCount * 16, mbCount * 16), dst[(y * stride)..]);
    }
}
