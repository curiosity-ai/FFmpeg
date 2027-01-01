// Port of the scan decoding of libavcodec/mjpegdec.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Buffers;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

internal sealed partial class MjpegDecoder
{
    // current scan
    private int _scanComponents, _ss, _se, _ah, _al, _mbWidth, _mbHeight, _restartCount;
    private readonly int[] _compIndex = new int[Max], _hScan = new int[Max], _vScan = new int[Max], _dcIndex = new int[Max], _acIndex = new int[Max], _lastDc = new int[Max];
    private byte[] _scanData = [];
    private int _scanSize;
    private readonly int[] _dequant = new int[64 * Max];

    // progressive coefficients
    private readonly short[]?[] _blocks = new short[Max][];
    private readonly byte[]?[] _lastNnz = new byte[Max][];
    private readonly int[] _blockStride = new int[Max];

    private void ReturnBuffers()
    {
        for (int i = 0; i < Max; i++)
        {
            if (_blocks[i] is { } b) ArrayPool<short>.Shared.Return(b);
            if (_lastNnz[i] is { } n) ArrayPool<byte>.Shared.Return(n);
            (_blocks[i], _lastNnz[i]) = (null, null);
        }
    }

    private void AllocCoefficients(int width, int height)
    {
        int bw = (width + _hMax * 8 - 1) / (_hMax * 8), bh = (height + _vMax * 8 - 1) / (_vMax * 8);
        for (int i = 0; i < _components; i++)
        {
            long size = (long)bw * bh * _h[i] * _v[i];
            if (size * 64 > 1 << 30) throw SharpFFException.InvalidData("progressive JPEG too large");
            if (_blocks[i] is null || _blocks[i]!.Length < size * 64)
            {
                if (_blocks[i] is { } b) ArrayPool<short>.Shared.Return(b);
                if (_lastNnz[i] is { } n) ArrayPool<byte>.Shared.Return(n);
                _blocks[i] = ArrayPool<short>.Shared.Rent((int)size * 64);
                _lastNnz[i] = ArrayPool<byte>.Shared.Rent((int)size);
            }
            _blocks[i].AsSpan(0, (int)size * 64).Clear();
            _lastNnz[i].AsSpan(0, (int)size).Clear();
            _blockStride[i] = bw * _h[i];
        }
    }

    private void DecodeSos()
    {
        if (!_gotPicture) throw SharpFFException.InvalidData("Can not process SOS before SOF, skipping");
        var d = Segment("sos");
        int n = d.Length < 1 ? 0 : d[0];
        if (n is 0 or > Max || n > _components || d.Length != 4 + 2 * n) throw SharpFFException.InvalidData("invalid sos");
        _scanComponents = n;
        for (int i = 0; i < n; i++)
        {
            int index = _id.AsSpan(0, _components).IndexOf(d[1 + 2 * i]);
            if (index < 0) throw SharpFFException.InvalidData("decode_sos: index out of components");
            if (Par.CodecTag == Tag("MTSJ"u8) && n == 3 && _components == 3 && i != 0) index = 3 - i; // Metasoft swaps Cb and Cr
            (_compIndex[i], _hScan[i], _vScan[i]) = (index, _h[index], _v[index]);
            (_dcIndex[i], _acIndex[i]) = (d[2 + 2 * i] >> 4, d[2 + 2 * i] & 15);
            if (_dcIndex[i] >= 4 || _acIndex[i] >= 4 || !_dc[_dcIndex[i]].Valid || !_ac[_acIndex[_progressive ? 0 : i]].Valid)
                throw SharpFFException.InvalidData("decode_sos: ac/dc index out of range");
        }
        d = d[(1 + 2 * n)..];
        (_ss, _se, _ah, _al) = (d[0], d[1], d[2] >> 4, d[2] & 15);
        if (_skipToSod > 0) _pos = Math.Min(_pos + _skipToSod, _packet.Length);
        int size = _lossless ? 1 : 8;
        int hs = _hMax * size, vs = _vMax * size;
        if (n == 1)
        {
            (hs, vs) = (_hMax / _hScan[0] * size, _vMax / _vScan[0] * size);
            _hScan[0] = _vScan[0] = 1;
        }
        (_mbWidth, _mbHeight) = ((_width + hs - 1) / hs, (_height + vs - 1) / vs);
        if (!_progressive && !_lossless && !_mxPeg)
        {
            _seqScans += n;
            if (_seqScans > _components) throw SharpFFException.InvalidData("too many scans for a sequential image");
        }
        if (_lossless)
        {
            if (_ls) LsScan(); else if (_rgb || Bayer) LosslessRgbScan(); else LosslessYuvScan();
        }
        else if (_progressive)
        {
            if (_ss != 0) ProgressiveAcScan();
            else
            {
                try { ProgressiveDcScan(); }
                finally { for (int i = 0; i < n; i++) _seen |= 1 << _compIndex[i]; }
            }
        }
        else BaselineScan();
    }

    /// <summary>ff_mjpeg_unescape_sos: removes the byte stuffing up to the next marker (restart markers are consumed).</summary>
    private JpegBits Unescape()
    {
        var src = Rest;
        if (_unescaped) return new JpegBits(Raw(src), _scanSize = src.Length);
        if (_scanData.Length < src.Length + 32) _scanData = new byte[src.Length + src.Length / 8 + 64];
        Span<byte> dst = _scanData;
        int from = 0, p = 0, w = 0;
        while (true)
        {
            int i = p < src.Length ? src[p..].IndexOf((byte)0xFF) : -1;
            if (i < 0) { p = src.Length; break; }
            p += i + 1;
            if (p >= src.Length) break;
            int n = p - 1 - from;
            if (n <= 32 && src.Length - from >= 32) // spans between stuffed bytes are short
                src.Slice(from, 32).CopyTo(dst.Slice(w, 32));
            else src.Slice(from, n).CopyTo(dst[w..]);
            w += n;
            int x = src[p++];
            while (x == 0xFF && p < src.Length) x = src[p++];
            from = p;
            if (x == 0) dst[w++] = 0xFF;
            else
            {
                if (x is < 0xD0 or > 0xD7) p -= 2;
                goto found;
            }
        }
        if (p > from)
        {
            src[from..p].CopyTo(dst[w..]);
            w += p - from;
        }
    found:
        dst.Slice(w, 32).Clear();
        _pos += p;
        _scanSize = w;
        return new JpegBits(_scanData, w);
    }

    /// <summary>ff_mjpeg_should_restart.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldRestart()
    {
        if (_restartInterval == 0)
        {
            if (_restartCount >= 0) return false;
            _restartCount = 0;
            return true;
        }
        bool restart = _restartCount <= 0;
        if (restart) _restartCount = _restartInterval;
        _restartCount--;
        return restart;
    }

    private void SetDequant()
    {
        for (int i = 0; i < _scanComponents; i++)
        {
            var q = _quant[_quantIndex[_compIndex[i]]];
            for (int k = 0; k < 64; k++) _dequant[64 * i + k] = q[k] << 8 | _scan[k];
        }
    }

    // ---------------------------------------------------------------- sequential DCT

    /// <summary>decode_block; block must be zero. Returns 0 on error, 1 when there is only a DC coefficient, else 2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeBlock(ref JpegBits b, Span<short> block, JpegHuffman dc, JpegHuffman ac, ReadOnlySpan<int> dequant, ref int lastDc)
    {
        if (!b.Dc(dc, out int val)) return 0;
        block = block[..64];
        dequant = dequant[..64];
        lastDc = unchecked(val * (dequant[0] >> 8) + lastDc);
        block[0] = MathUtil.ClipInt16(lastDc);
        int i = 0, result = 1;
        var fast = ac.Fast.AsSpan(0, 1 << JpegHuffman.FastBits);
        do
        {
            b.Refill();
            int e = fast[(int)(b.Cache >> (64 - JpegHuffman.FastBits))];
            if ((byte)e == 0)
            {
                e = AcSlow(ref b, ac);
                if (e == 0) return 0;
            }
            else b.Skip((byte)e);
            i += (byte)(e >> 8);
            int level = e >> 16;
            if (level != 0)
            {
                if (i > 63) return 0;
                int q = dequant[i & 63];
                block[q & 63] = (short)(level * (q >> 8));
                result = 2;
            }
        }
        while (i < 63);
        return result;
    }

    /// <summary>Codes that do not fit the table together with their extra bits; same layout as the table, 0 for an invalid code.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AcSlow(ref JpegBits b, JpegHuffman ac)
    {
        int sym = ac.DecodeSlow(b.Cache, out int len);
        if (sym < 0) return 0;
        b.Skip(len);
        int size = sym & 15, inc = sym == 0 ? 64 : (sym >> 4) + 1;
        return (size == 0 ? 0 : b.TakeSigned(size)) << 16 | inc << 8 | 1;
    }

    private void BaselineScan()
    {
        SetDequant();
        var desc = PixelFormats.Get(Par.PixelFormat);
        int cw = MathUtil.CeilRShift(_width, desc.Log2ChromaW), ch = MathUtil.CeilRShift(_height, desc.Log2ChromaH), shift = _bits > 8 ? 1 : 0;
        var pic = _pic!;
        if (_mxUseMask && _mxMask.Length != (_mbWidth * _mbHeight + 7) >> 3) throw SharpFFException.InvalidData("mb_bitmask_size mismatches");
        Span<short> block = stackalloc short[64];
        block.Clear();
        for (int i = 0; i < _scanComponents; i++) _seen |= 1 << _compIndex[i];
        while (true)
        {
            _restartCount = -1;
            var bits = default(JpegBits);
            for (int mbY = 0; mbY < _mbHeight; mbY++)
            {
                for (int mbX = 0; mbX < _mbWidth; mbX++)
                {
                    if (ShouldRestart())
                    {
                        bits = Unescape();
                        _lastDc.AsSpan().Fill(4 << _bits);
                    }
                    bool ok = bits.BitsLeft >= 0;
                    int mb = mbY * _mbWidth + mbX;
                    if (ok && _mxUseMask && (_mxMask[mb >> 3] << (mb & 7) & 0x80) == 0) { CopyMacroblock(mbX, mbY, cw, ch); continue; }
                    int done = 0; // blocks of this macroblock
                    for (int i = 0; ok && i < _scanComponents; i++)
                    {
                        int c = _compIndex[i], plane = _plane[c], h = _hScan[i], v = _vScan[i], stride = _stride[plane];
                        int limitX = c is 1 or 2 ? cw : _width, limitY = c is 1 or 2 ? ch : _height;
                        var data = pic.Data(plane);
                        JpegHuffman dc = _dc[_dcIndex[i]], ac = _ac[_acIndex[i]];
                        ReadOnlySpan<int> dequant = _dequant.AsSpan(64 * i, 64);
                        ref int lastDc = ref _lastDc[i];
                        for (int y = v * mbY; ok && y < v * mbY + v; y++)
                            for (int x = h * mbX; x < h * mbX + h; x++)
                            {
                                int kind = DecodeBlock(ref bits, block, dc, ac, dequant, ref lastDc);
                                if (kind == 0) { ok = false; break; }
                                if (8 * x < limitX && 8 * y < limitY)
                                {
                                    var dst = data[(stride * y * 8 + (x * 8 << shift) + (_interlaced && _bottomField ? stride >> 1 : 0))..];
                                    if (shift != 0) JpegIdct.Put(block, dst, stride, _bits);
                                    else if (kind == 1 && _bits == 8 && _idct == IdctKind.Simple) FillBlock(dst, stride, block[0]);
                                    else
                                    {
                                        PutIdct(block, dst, stride);
                                        if (_bits < 8) ShiftBlock(dst, stride);
                                    }
                                }
                                if (kind == 1 && _bits == 8 && _idct == IdctKind.Simple) block[0] = 0; else block.Clear(); // the IDCT works in place
                                done++;
                            }
                    }
                    if (!ok)
                    {
                        ClearRest(mbX, mbY, done, shift);
                        throw SharpFFException.InvalidData($"error y={mbY} x={mbX}");
                    }
                }
            }
            if (_unescaped) { _pos += (int)((_scanSize * 8L - bits.BitsLeft + 7) / 8); break; }
            // AVRn: the second field follows without headers
            var all = _packet.Span;
            if (!_interlaced || all.Length - _pos <= 2 || _pos <= 2 || all[_pos - 2] != 0xFF || all[_pos - 1] != 0xD1 || _fieldPos == _pos) break;
            _fieldPos = _pos;
            _bottomField = !_bottomField;
        }
        _fieldPos = -1;
    }

    private int _fieldPos = -1;

    /// <summary>MxPEG: a macroblock that did not change.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CopyMacroblock(int mbX, int mbY, int cw, int ch)
    {
        for (int i = 0; i < _scanComponents; i++)
        {
            int c = _compIndex[i], plane = _plane[c], h = _hScan[i], v = _vScan[i], stride = _stride[plane];
            int limitX = c is 1 or 2 ? cw : _width, limitY = c is 1 or 2 ? ch : _height;
            var data = _pic!.Data(plane);
            var from = _mxReference is null ? default : _mxReference.Data(plane);
            for (int y = v * mbY; y < v * mbY + v; y++)
                for (int x = h * mbX; x < h * mbX + h; x++)
                {
                    int at = stride * y * 8 + x * 8;
                    if (8 * x >= limitX || 8 * y >= limitY) continue;
                    if (from.IsEmpty) for (int r = 0; r < 8; r++) data.Slice(at + r * stride, 8).Clear();
                    else CopyBlock(data[at..], from[at..], stride);
                }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillBlock(Span<byte> dst, int stride, int dc)
    {
        ulong v = MathUtil.ClipUInt8(SimpleIdct.DcValue(dc)) * 0x0101010101010101UL;
        for (int y = 0; y < 8; y++) System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(y * stride, 8), v);
    }

    /// <summary>shift_output for less than 8 bits.</summary>
    private void ShiftBlock(Span<byte> dst, int stride)
    {
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++) dst[y * stride + x] <<= 8 - _bits;
    }

    /// <summary>Blanks what a damaged scan did not reach (C leaves what the buffer held before).</summary>
    private void ClearRest(int mbX, int mbY, int done, int shift)
    {
        for (int i = 0; i < _scanComponents; i++)
        {
            int plane = _plane[_compIndex[i]], stride = _stride[plane], h = _hScan[i], bh = 8 * _vScan[i], n = _pic!.Stride(plane);
            int good = Math.Clamp(done, 0, h * _vScan[i]);
            done -= good;
            var data = _pic.Data(plane);
            for (int y = mbY * bh; y < _mbHeight * bh; y++)
            {
                int row = y - mbY * bh, blocks = row < bh ? h * mbX + Math.Clamp(good - (row >> 3) * h, 0, h) : 0;
                int from = Math.Min(8 * blocks << shift, n), at = y * stride + from + (_interlaced && _bottomField ? stride >> 1 : 0);
                if (at + n - from > data.Length) break;
                data.Slice(at, n - from).Clear();
            }
        }
    }

    // ---------------------------------------------------------------- progressive DCT

    private void ProgressiveDcScan()
    {
        _restartCount = -1;
        var bits = default(JpegBits);
        for (int mbY = 0; mbY < _mbHeight; mbY++)
            for (int mbX = 0; mbX < _mbWidth; mbX++)
            {
                if (ShouldRestart())
                {
                    bits = Unescape();
                    _lastDc.AsSpan().Fill(4 << _bits);
                }
                if (bits.BitsLeft < 0) throw SharpFFException.InvalidData($"overread {-bits.BitsLeft}");
                for (int i = 0; i < _scanComponents; i++)
                {
                    int c = _compIndex[i], h = _hScan[i], v = _vScan[i], q = _quant[_quantIndex[c]][0];
                    var dc = _dc[_dcIndex[i]];
                    bool repeated = (_seen >> c & 1) != 0; // C clears the block here; it still is unless scans precede this one
                    for (int y = v * mbY; y < v * mbY + v; y++)
                        for (int x = h * mbX; x < h * mbX + h; x++)
                        {
                            ref short coef = ref _blocks[c]![64 * (_blockStride[c] * y + x)];
                            if (_ah != 0)
                            {
                                bits.Refill();
                                coef += (short)(bits.Take(1) * q << _al);
                                continue;
                            }
                            coef = 0;
                            if (!bits.Dc(dc, out int val)) throw SharpFFException.InvalidData($"error y={mbY} x={mbX}");
                            _lastDc[i] = unchecked(val * (q << _al) + _lastDc[i]);
                            coef = (short)_lastDc[i];
                            if (repeated) _blocks[c].AsSpan(64 * (_blockStride[c] * y + x) + 1, 63).Clear();
                        }
                }
            }
    }

    private void ProgressiveAcScan()
    {
        if (_se < _ss || _se > 63) throw SharpFFException.InvalidData($"SS/SE {_ss}/{_se} is invalid");
        int c = _compIndex[0], eobRun = 0;
        _seen |= 1 << c;
        var ac = _ac[_acIndex[0]];
        Span<int> dequant = stackalloc int[64];
        var q = _quant[_quantIndex[c]];
        for (int k = 0; k < 64; k++) dequant[k] = q[k] << _al;
        _restartCount = -1;
        var bits = default(JpegBits);
        for (int mbY = 0; mbY < _mbHeight; mbY++)
        {
            var blocks = _blocks[c].AsSpan(64 * mbY * _blockStride[c], 64 * _mbWidth);
            var nnz = _lastNnz[c].AsSpan(mbY * _blockStride[c], _mbWidth);
            for (int mbX = 0; mbX < _mbWidth; mbX++)
            {
                if (ShouldRestart())
                {
                    bits = Unescape();
                    eobRun = 0;
                }
                bool ok = _ah != 0 ? Refine(ref bits, blocks.Slice(64 * mbX, 64), ref nnz[mbX], ac, dequant, ref eobRun)
                    : FirstPass(ref bits, blocks.Slice(64 * mbX, 64), ref nnz[mbX], ac, dequant, ref eobRun);
                if (!ok || bits.BitsLeft < 0) throw SharpFFException.InvalidData($"error y={mbY} x={mbX}");
            }
        }
    }

    /// <summary>decode_block_progressive.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool FirstPass(ref JpegBits b, Span<short> block, ref byte lastNnz, JpegHuffman ac, ReadOnlySpan<int> dequant, ref int eobRun)
    {
        if (eobRun != 0)
        {
            eobRun--;
            return true;
        }
        return FirstPassCoded(ref b, block, ref lastNnz, ac, dequant, ref eobRun);
    }

    private bool FirstPassCoded(ref JpegBits b, Span<short> block, ref byte lastNnz, JpegHuffman ac, ReadOnlySpan<int> dequant, ref int eobRun)
    {
        int i, se = _se;
        ReadOnlySpan<byte> scan = _scan;
        for (i = _ss; ; i++)
        {
            int code = b.Symbol(ac);
            if (code < 0) return false; // C: run beyond the block
            int run = code >> 4;
            code &= 15;
            if (code != 0)
            {
                i += run;
                int level = b.TakeSigned(code);
                if (i >= se)
                {
                    if (i != se) return false;
                    block[scan[se]] = (short)(level * dequant[se]);
                    break;
                }
                block[scan[i]] = (short)(level * dequant[i]);
            }
            else if (run == 15)
            {
                i += 15;
                if (i >= se) return false;
            }
            else
            {
                eobRun = (1 << run) + b.Take(run) - 1;
                break;
            }
        }
        if (i > lastNnz) lastNnz = (byte)i;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RefineBit(ref JpegBits b, ref short coef, int q)
    {
        b.Refill();
        int sign = coef >> 15;
        if (b.Take(1) != 0) coef += (short)((q ^ sign) - sign);
    }

    /// <summary>ZERO_RUN: skips <paramref name="run"/> zero coefficients, refining the others; false on overflow.</summary>
    private static bool ZeroRun(ref JpegBits b, Span<short> block, ReadOnlySpan<byte> scan, ReadOnlySpan<int> dequant, ref int i, int run, int last, int se)
    {
        for (; ; i++)
        {
            if (i > last)
            {
                i += run;
                return i <= se;
            }
            ref short coef = ref block[scan[i]];
            if (coef != 0) RefineBit(ref b, ref coef, dequant[i]);
            else if (run-- == 0) return true;
        }
    }

    /// <summary>decode_block_refinement.</summary>
    private bool Refine(ref JpegBits b, Span<short> block, ref byte lastNnz, JpegHuffman ac, ReadOnlySpan<int> dequant, ref int eobRun)
    {
        int i = _ss, se = _se, last = Math.Min(se, (int)lastNnz);
        ReadOnlySpan<byte> scan = _scan;
        if (eobRun != 0) eobRun--;
        else
        {
            for (; ; i++)
            {
                int code = b.Symbol(ac), run = code >> 4;
                if (code < 0) return false;
                if ((code & 15) != 0)
                {
                    int val = b.Take(1);
                    if (!ZeroRun(ref b, block, scan, dequant, ref i, run, last, se)) return false;
                    val--;
                    block[scan[i]] = (short)((dequant[i] ^ val) - val);
                    if (i == se)
                    {
                        if (i > lastNnz) lastNnz = (byte)i;
                        return true;
                    }
                }
                else if (run == 15)
                {
                    if (!ZeroRun(ref b, block, scan, dequant, ref i, run, last, se)) return false;
                }
                else
                {
                    eobRun = (1 << run) + b.Take(run) - 1;
                    break;
                }
            }
            if (i > lastNnz) lastNnz = (byte)i;
        }
        for (; i <= last; i++)
        {
            ref short coef = ref block[scan[i]];
            if (coef != 0) RefineBit(ref b, ref coef, dequant[i]);
        }
        return true;
    }

    /// <summary>mjpeg_idct_scan_progressive_ac.</summary>
    private void IdctProgressive()
    {
        int shift = _bits > 8 ? 1 : 0;
        for (int c = 0; c < _components; c++)
        {
            int plane = _plane[c], stride = _stride[plane], h = _hMax / _h[c], v = _vMax / _v[c];
            int mbw = (_width + h * 8 - 1) / (h * 8), mbh = (_height + v * 8 - 1) / (v * 8);
            var data = _pic!.Data(plane);
            for (int y = 0; y < mbh; y++)
            {
                var row = data[(y * stride * 8)..];
                var blocks = _blocks[c].AsSpan(64 * y * _blockStride[c], 64 * mbw);
                for (int x = 0; x < mbw; x++)
                {
                    var block = blocks.Slice(64 * x, 64);
                    var dst = row[(x * 8 << shift)..];
                    if (shift != 0) JpegIdct.Put(block, dst, stride, _bits);
                    else
                    {
                        PutIdct(block, dst, stride);
                        if (_bits < 8) ShiftBlock(dst, stride);
                    }
                }
            }
        }
    }
}
