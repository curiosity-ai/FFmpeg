// Port of libavcodec/proresenc_kostya.c and proresenc_kostya_common.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.ProRes;

/// <summary>The "prores_ks" encoder: chooses the quantisers of a macroblock row with a trellis search.</summary>
internal sealed class ProResKsEncoder : Encoder
{
    private const int TrellisWidth = 16, ScoreLimit = int.MaxValue / 2, MaxStoredQ = 16;

    private struct Node { public int Prev, Quant, Bits, Score; }

    private sealed record Profile(int MinQuant, int MaxQuant, int[] BitsPerMb, int Quant, int QuantChroma);

    private static readonly Profile[] s_profiles =
    [
        new(4, 8, [300, 242, 220, 194], 0, 1),
        new(1, 9, [720, 560, 490, 440], 2, 2),
        new(1, 6, [1050, 808, 710, 632], 3, 3),
        new(1, 6, [1566, 1216, 1070, 950], 4, 4),
        new(1, 6, [2350, 1828, 1600, 1425], 4, 4),
        new(1, 6, [3525, 2742, 2400, 2137], 4, 4),
    ];

    private readonly Profile _info;
    private readonly bool _interlaced, _chroma444, _defaultMatrix;
    private readonly int _alphaBits, _mbsPerSlice, _forceQuant, _bitsPerMb, _planeCount;
    private readonly int _mbWidth, _mbHeight, _slicesWidth, _pictures, _sliceBound;
    private readonly byte[] _vendor, _scan, _matrix, _chromaMatrix;
    private readonly short[][] _quants = new short[129][], _quantsChroma = new short[129][]; // in scan order, created on demand
    private readonly ProResPlane[] _planes = [new(), new(), new()];
    private readonly ushort[] _alpha = new ushort[8 * 256];
    private readonly byte[] _emu = new byte[16 * 16 * 2];
    private readonly Node[] _nodes;
    private readonly int[] _sliceQ;
    private readonly int[] _sizes = new int[4];
    private byte[] _buffer = new byte[1 << 16];

    public ProResKsEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        Par.BitsPerRawSample = 10;
        _interlaced = options.TryGetValue("flags", out var flags) && flags.Contains("ildct");
        _scan = (_interlaced ? ProResData.InterlacedScan : ProResData.ProgressiveScan).ToArray();
        _mbsPerSlice = options.GetInt("mbs_per_slice", 8);
        if (_mbsPerSlice is < 1 or > 8 || !BitOperations.IsPow2(_mbsPerSlice)) throw SharpFFException.InvalidArgument("there should be an integer power of two MBs per slice");
        _chroma444 = Par.PixelFormat != PixelFormat.Yuv422p10le;
        int profile = ProResPlane.ParseProfile(options.GetValueOrDefault("profile"));
        if (profile is -99 or -1) profile = _chroma444 ? 4 : 3;
        if (profile is < 0 or > 5) throw SharpFFException.InvalidArgument($"unknown ProRes profile {profile}");
        if (Par.PixelFormat == PixelFormat.Yuva444p10le)
        {
            _alphaBits = profile >= 4 ? options.GetInt("alpha_bits", 16) : 0;
            if ((_alphaBits & 7) != 0 || _alphaBits is < 0 or > 16) throw SharpFFException.InvalidArgument("alpha bits should be 0, 8 or 16");
            Par.BitsPerCodedSample = 32;
        }
        _info = s_profiles[profile];
        _planeCount = _alphaBits != 0 ? 4 : 3;
        _mbWidth = (Par.Width + 15) >> 4;
        _mbHeight = _interlaced ? (Par.Height + 31) >> 5 : (Par.Height + 15) >> 4;
        _slicesWidth = _mbWidth / _mbsPerSlice + BitOperations.PopCount((uint)(_mbWidth % _mbsPerSlice));
        _pictures = _interlaced ? 2 : 1;

        int matrix = options.GetValueOrDefault("quant_mat", "auto") switch
        {
            "auto" => -1, "proxy" => 0, "lt" => 2, "standard" => 3, "hq" => 4, "default" => 6,
            var s => int.TryParse(s, out int v) && v is >= -1 and <= 6 ? v : throw SharpFFException.InvalidArgument($"unknown quant_mat '{s}'"),
        };
        _defaultMatrix = matrix == 6;
        _matrix = ProResData.QuantMatrix(matrix < 0 ? _info.Quant : matrix).ToArray();
        _chromaMatrix = ProResData.QuantMatrix(matrix < 0 ? _info.QuantChroma : matrix).ToArray();
        _vendor = Encoding.Latin1.GetBytes(options.GetValueOrDefault("vendor", "Lavc"));
        if (_vendor.Length != 4) throw SharpFFException.InvalidArgument("vendor ID should be 4 bytes");

        _forceQuant = (int)options.GetDouble("qscale", options.GetDouble("q", 0));
        if (_forceQuant == 0)
        {
            _bitsPerMb = options.GetInt("bits_per_mb", 0);
            if (_bitsPerMb == 0)
            {
                int mbs = _mbWidth * _mbHeight * _pictures;
                _bitsPerMb = _info.BitsPerMb[mbs <= 1620 ? 0 : mbs <= 2700 ? 1 : mbs <= 6075 ? 2 : 3];
                if (_alphaBits != 0) _bitsPerMb *= 20;
            }
            else if (_bitsPerMb < 128) throw SharpFFException.InvalidArgument("too few bits per MB, please set at least 128");
        }
        else if (_forceQuant > 64) throw SharpFFException.InvalidArgument("too large quantiser, maximum is 64");
        _sliceBound = _mbsPerSlice * (_chroma444 ? 768 : 512) * 8 * 2 + _mbsPerSlice * 256 * 3;
        _nodes = new Node[(_slicesWidth + 1) * TrellisWidth];
        for (int i = 0; i < TrellisWidth; i++) _nodes[i].Prev = -1;
        _sliceQ = new int[_mbHeight * _slicesWidth];
        Par.CodecTag = ProResPlane.Tag(profile);
        Par.Profile = profile;
    }

    private short[] Quant(int q, bool chroma)
    {
        var cache = chroma ? _quantsChroma : _quants;
        if (cache[q] is { } m) return m;
        m = new short[64];
        for (int i = 0; i < 64; i++) m[i] = (short)((chroma ? _chromaMatrix : _matrix)[_scan[i]] * q);
        return cache[q] = m;
    }

    private Span<byte> Reserve(int pos, int size)
    {
        if (_buffer.Length - pos < size) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, pos + size));
        return _buffer.AsSpan(pos);
    }

    protected override void Encode(Frame f)
    {
        int pos = WriteFrameHeader(f);
        int slices = _mbHeight * _slicesWidth;
        for (int picture = 0; picture < _pictures; picture++)
        {
            int start = pos, table = pos + 8;
            var h = Reserve(pos, 8 + slices * 2);
            h[0] = 0x40;
            BinaryPrimitives.WriteUInt16BigEndian(h[5..], (ushort)slices);
            h[7] = (byte)(BitOperations.Log2((uint)_mbsPerSlice) << 4);
            pos = table + slices * 2;
            if (_forceQuant == 0)
                for (int y = 0; y < _mbHeight; y++) FindQuants(f, y, picture);
            for (int y = 0; y < _mbHeight; y++)
            {
                int count = _mbsPerSlice;
                for (int x = 0, mb = 0; x < _mbWidth; x += count, mb++)
                {
                    int q = _forceQuant != 0 ? _forceQuant : _sliceQ[mb + y * _slicesWidth];
                    while (_mbWidth - x < count) count >>= 1;
                    int size = EncodeSlice(f, Reserve(pos, _sliceBound), x, y, q, count, picture);
                    BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(table), (ushort)size);
                    table += 2;
                    pos += size;
                }
            }
            BinaryPrimitives.WriteInt32BigEndian(_buffer.AsSpan(start + 1), pos - start);
        }
        BinaryPrimitives.WriteInt32BigEndian(_buffer, pos);
        var pkt = NewPacket();
        ProResPlane.FinishPacket(pkt, f, _buffer.AsSpan(0, pos), TimeBase);
        Output(pkt);
    }

    private int WriteFrameHeader(Frame f)
    {
        var buf = Reserve(0, 256);
        "icpf"u8.CopyTo(buf[4..]);
        var h = buf[8..];
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], (ushort)(_chroma444 || _alphaBits != 0 ? 1 : 0));
        _vendor.CopyTo(h[4..]);
        BinaryPrimitives.WriteUInt16BigEndian(h[8..], (ushort)Par.Width);
        BinaryPrimitives.WriteUInt16BigEndian(h[10..], (ushort)Par.Height);
        h[12] = (byte)((_chroma444 ? 0xC0 : 0x80) | (_interlaced ? (f.Flags & FrameFlags.TopFieldFirst) != 0 ? 4 : 8 : 0));
        h[13] = 0;
        ProResPlane.WriteColour(h[14..], f);
        h[17] = (byte)(_alphaBits >> 3);
        h[18] = 0;
        int size = 20;
        h[19] = (byte)(_defaultMatrix ? 0 : 3);
        if (!_defaultMatrix)
        {
            _matrix.CopyTo(h[20..]);
            _chromaMatrix.CopyTo(h[84..]);
            size = 148;
        }
        BinaryPrimitives.WriteUInt16BigEndian(h, (ushort)size);
        return 8 + size;
    }

    /// <summary>get_slice_data for all planes.</summary>
    private void LoadSlice(Frame f, int x, int y, int mbCount, int picture)
    {
        int lineAdd = _pictures == 1 ? 0 : picture ^ ((f.Flags & FrameFlags.TopFieldFirst) != 0 ? 0 : 1);
        if ((y << 4) * _pictures + lineAdd >= Par.Height) lineAdd = 0;
        int height = (Par.Height - lineAdd + _pictures - 1) / _pictures, yp = y << 4;
        for (int p = 0; p < _planeCount; p++)
        {
            bool half = p is 1 or 2 && !_chroma444;
            int blocks = half ? 2 : 4, mbWidth = blocks * 4, width = half ? Par.Width >> 1 : Par.Width, xp = x * mbWidth;
            int stride = f.Stride(p) * _pictures;
            var src = f.Data(p)[(yp * stride + lineAdd * f.Stride(p))..];
            if (p == 3)
            {
                LoadAlpha(src[(xp * 2)..], stride, xp, yp, width, height, mbCount);
                break;
            }
            var plane = _planes[p];
            plane.SetBlockCount(mbCount, blocks);
            for (int i = 0; i < mbCount; i++, xp += mbWidth)
            {
                if (xp >= width) plane.ClearMacroblock(i, blocks);
                else if (xp + mbWidth <= width && yp + 16 <= height) plane.LoadMacroblock(src[(xp * 2)..], stride, i, blocks, p > 0, _scan);
                else
                {
                    int bw = Math.Min(width - xp, mbWidth) * 2, bh = Math.Min(height - yp, 16);
                    for (int j = 0; j < 16; j++)
                    {
                        var d = _emu.AsSpan(j * 32, 32);
                        if (j >= bh) { _emu.AsSpan((bh - 1) * 32, 32).CopyTo(d); continue; }
                        src.Slice(xp * 2 + j * stride, bw).CopyTo(d);
                        for (int k = bw; k < mbWidth * 2; k++) d[k] = d[k - 2];
                    }
                    plane.LoadMacroblock(_emu, 32, i, blocks, p > 0, _scan);
                }
            }
        }
    }

    /// <summary>get_alpha_data.</summary>
    private void LoadAlpha(ReadOnlySpan<byte> src, int stride, int x, int y, int w, int h, int mbCount)
    {
        int width = 16 * mbCount, copyW = Math.Min(w - x, width), copyH = Math.Min(h - y, 16);
        for (int i = 0; i < 16; i++)
        {
            var d = _alpha.AsSpan(i * width, width);
            if (i >= copyH) { _alpha.AsSpan((i - 1) * width, width).CopyTo(d); continue; }
            Bytes.Read(src.Slice(i * stride, copyW * 2), d[..copyW]);
            if (_alphaBits == 8) for (int j = 0; j < copyW; j++) d[j] >>= 2;
            else for (int j = 0; j < copyW; j++) d[j] = (ushort)(d[j] << 6 | d[j] >> 4);
            d[copyW..].Fill(d[copyW - 1]);
        }
    }

    private int EncodeSlice(Frame f, Span<byte> buf, int x, int y, int quant, int mbCount, int picture)
    {
        LoadSlice(f, x, y, mbCount, picture);
        int header = 2 * _planeCount, size = header;
        for (int p = 0; p < _planeCount; p++)
            size += _sizes[p] = p < 3 ? _planes[p].Encode(buf[size..], Quant(quant, p > 0))
                : ProResPlane.EncodeAlpha(buf[size..], _alpha.AsSpan(0, mbCount * 256), _alphaBits);
        buf[0] = (byte)(header << 3);
        buf[1] = (byte)quant;
        for (int p = 0; p < _planeCount - 1; p++) BinaryPrimitives.WriteUInt16BigEndian(buf[(2 + p * 2)..], (ushort)_sizes[p]);
        return size;
    }

    /// <summary>find_quant_thread: quantisers of one macroblock row.</summary>
    private void FindQuants(Frame f, int y, int picture)
    {
        int count = _mbsPerSlice, q = 0;
        for (int x = 0, mb = 0; x < _mbWidth; x += count, mb++)
        {
            while (_mbWidth - x < count) count >>= 1;
            LoadSlice(f, x, y, count, picture);
            q = FindSliceQuant((mb + 1) * TrellisWidth, x, count);
        }
        for (int x = _slicesWidth - 1; x >= 0; x--)
        {
            _sliceQ[x + y * _slicesWidth] = _nodes[q].Quant;
            q = _nodes[q].Prev;
        }
    }

    private int EstimateSlice(int q, out int error)
    {
        error = 0;
        int bits = 0;
        for (int p = 0; p < 3; p++) bits += _planes[p].Estimate(Quant(q, p > 0), ref error);
        return bits;
    }

    private int FindSliceQuant(int node, int x, int mbCount)
    {
        int min = _info.MinQuant, max = _info.MaxQuant;
        Span<int> sliceBits = stackalloc int[TrellisWidth], sliceScore = stackalloc int[TrellisWidth];
        var nodes = _nodes;
        for (int q = min; q < max + 2; q++) (nodes[node + q].Prev, nodes[node + q].Quant) = (-1, q);
        int alphaBits = _alphaBits != 0 ? ProResPlane.EstimateAlpha(_alpha.AsSpan(0, mbCount * 256), _alphaBits) : 0;
        for (int q = min; q <= max; q++)
        {
            int bits = alphaBits + EstimateSlice(q, out int error);
            (sliceBits[q], sliceScore[q]) = (bits, bits > 65000 * 8 ? ScoreLimit : error);
        }
        int over;
        if (sliceBits[max] <= _bitsPerMb * mbCount)
        {
            (sliceBits[max + 1], sliceScore[max + 1]) = (sliceBits[max], sliceScore[max] + 1);
            over = max;
        }
        else
        {
            int bits = 0, error = 0;
            for (over = max + 1; over < 128; over++)
            {
                bits = alphaBits + EstimateSlice(over, out error);
                if (bits <= _bitsPerMb * mbCount) break;
            }
            (sliceBits[max + 1], sliceScore[max + 1]) = (bits, error);
        }
        nodes[node + max + 1].Quant = over;

        int limit = (x + mbCount) * _bitsPerMb;
        for (int pq = min; pq < max + 2; pq++)
        {
            int prev = node - TrellisWidth + pq;
            for (int q = min; q < max + 2; q++)
            {
                ref var cur = ref nodes[node + q];
                int bits = nodes[prev].Bits + sliceBits[q], error = bits > limit ? ScoreLimit : sliceScore[q];
                int score = nodes[prev].Score < ScoreLimit && error < ScoreLimit ? nodes[prev].Score + error : ScoreLimit;
                if (cur.Prev == -1 || cur.Score >= score) (cur.Bits, cur.Score, cur.Prev) = (bits, score, prev);
            }
        }
        int best = node + min;
        for (int q = min + 1; q < max + 2; q++)
            if (nodes[node + q].Score <= nodes[best].Score) best = node + q;
        return best;
    }
}
