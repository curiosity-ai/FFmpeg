// Port of the slice and macroblock layer of libavcodec/mpeg12dec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    private enum MvType { Mv16x16, Field, Mv16x8, Dmv }

    private MbType[] _mbType = [];
    private readonly short[] _blocks = new short[12 * 64];
    private readonly int[] _lastDc = new int[3];
    /// <summary>mv[dir][i][xy] at dir * 8 + i * 2 + xy.</summary>
    private readonly int[] _mv = new int[16];
    /// <summary>last_mv[dir][j][xy] at dir * 4 + j * 2 + xy.</summary>
    private readonly int[] _lastMv = new int[8];
    private readonly int[] _fieldSelect = new int[4];
    private int _mbX, _mbY, _resyncMbX, _resyncMbY;
    private int _qscale;
    private bool _interlacedDct, _mbIntra, _mbSkipped;
    private MbType _mvDir;                 // Forward and/or Backward
    private MvType _mvType;
    private int _codedBlocks;              // bit 11 = block 0 ... bit 0 = block 11

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadQscale(ref BitReader br)
    {
        int q = (int)br.Read(5);
        return _qScaleType ? Mpeg12Data.NonLinearQscale[q] : q << 1;
    }

    /// <summary>mpeg_decode_slice. Returns the number of bytes consumed, or -1 when the slice is damaged.</summary>
    private int DecodeSlice(ReadOnlySpan<byte> data, int size, int mbY)
    {
        int fieldPic = _pictureStructure != PictFrame ? 1 : 0;
        _resyncMbX = _resyncMbY = -1;
        var br = new BitReader(data, size);
        if (_mpeg2 && _mbHeight > 2800 / 16) br.Skip(3);
        _interlacedDct = false;
        _qscale = ReadQscale(ref br);
        if (_qscale == 0) return -1;
        // extra slice information
        if (br.BitsLeft <= 0) return -1;
        while (br.ReadBit())
        {
            br.Skip(8);
            if (br.BitsLeft <= 0) return -1;
        }

        _mbX = 0;
        if (mbY == 0 && _codecTag == TagSlif) br.Skip(1);
        else
        {
            while (br.BitsLeft > 0)
            {
                int code = br.ReadVlc(Mpeg12Vlc.MbIncr);
                if (code < 0) return -1;
                if (code >= 33)
                {
                    if (code == 33) _mbX += 33;
                }
                else
                {
                    _mbX += code;
                    break;
                }
            }
        }
        if (_mbX >= _mbWidth) return -1;

        _resyncMbX = _mbX;
        _resyncMbY = _mbY = mbY;
        InitDest();
        int dcReset = 128 << _intraDcPrecision;
        _lastDc.AsSpan().Fill(dcReset);
        _lastMv.AsSpan().Clear();

        for (int skipRun = 0; ;)
        {
            if (_mbX == 0 && _mbY >= _rowLimit)
            {
                _ranOver = true;
                return -1;
            }
            if (!DecodeMacroblock(ref br, ref skipRun)) return -1;
            if (_exportVectors || _exportQuantisers) Record();
            Reconstruct();
            _dest0 += 16;
            _dest1 += 16 >> _chromaXShift;

            if (++_mbX >= _mbWidth)
            {
                _mbX = 0;
                _mbY += 1 << fieldPic;
                int left = br.BitsLeft;
                if (_mbY >= _mbHeight)
                {
                    bool isD10 = _chromaFormat == 2 && _pictType == PictureType.I && Par.Profile == 0 && Par.Level == 5 &&
                                 _intraDcPrecision == 2 && _qScaleType && !_alternateScan && !_progressiveFrame;
                    if (left >= 32 && !isD10)
                    {
                        var gb = br;
                        gb.AlignToByte();
                        if (gb.Peek(24) == 0x060E2B) isD10 = true; // MXF data in the video stream
                        if (left > 32 && gb.Peek(32) == 0x201) break; // m704 alpha
                    }
                    if (left < 0 || left > 0 && br.Peek(Math.Min(left, 23)) != 0 && !isD10 ||
                        left > 8 && (Detect & (ErrorDetection.Bitstream | ErrorDetection.Aggressive)) != 0) return -1;
                    break;
                }
                // Some files miss the last slice when it is completely outside the visible area.
                if (_mbY >= (_codedHeight + 15) >> 4 && !_progressiveSequence && left is >= 0 and <= 25 && skipRun == -1 &&
                    (left == 0 || br.Peek(left) == 0)) break;
                InitDest();
            }

            if (skipRun == -1)
            {
                skipRun = 0;
                bool end = false;
                while (true)
                {
                    int code = br.ReadVlc(Mpeg12Vlc.MbIncr);
                    if (code < 0) return -1;
                    if (code < 33)
                    {
                        skipRun += code;
                        break;
                    }
                    if (code == 33) skipRun += 33;
                    else if (code == 35)
                    {
                        if (skipRun != 0 || br.Peek(15) != 0) return -1;
                        end = true;
                        break;
                    }
                    else if (br.BitsLeft < 0) return -1;
                }
                if (end) break;
                if (skipRun != 0)
                {
                    if (_pictType == PictureType.I) return -1; // skipped macroblock in an I-frame
                    _mbIntra = false;
                    _codedBlocks = 0;
                    _lastDc.AsSpan().Fill(dcReset);
                    _mvType = fieldPic == 0 ? MvType.Mv16x16 : MvType.Field;
                    int parity = (_pictureStructure - 1) & 1;
                    if (_pictType == PictureType.P)
                    {
                        // a zero vector is implied
                        _mvDir = MbType.Forward;
                        _mv[0] = _mv[1] = 0;
                        _lastMv.AsSpan(0, 4).Clear();
                        _fieldSelect[0] = parity;
                    }
                    else
                    {
                        // reuse the previous vectors and directions
                        for (int i = 0; i < 2; i++)
                        {
                            int s = _fullPel[i] ? 1 : 0;
                            _mv[i * 8] = _lastMv[i * 4] << s;
                            _mv[i * 8 + 1] = _lastMv[i * 4 + 1] << s;
                            _fieldSelect[i * 2] = parity;
                        }
                    }
                }
            }
        }
        return br.BitsLeft < 0 ? -1 : (br.Position - 1) / 8;
    }

    /// <summary>mpeg_decode_motion.</summary>
    private static int DecodeMv(ref BitReader br, int fcode, int pred)
    {
        int code = br.ReadVlc(Mpeg12Vlc.Mv);
        if (code == 0) return pred;
        if (code < 0) return 0xffff;
        bool sign = br.ReadBit();
        int shift = fcode - 1, val = code;
        if (shift != 0) val = ((val - 1) << shift | (int)br.Read(shift)) + 1;
        val = pred + (sign ? -val : val);
        shift = 27 - shift;
        return val << shift >> shift;
    }

    private static int ReadDmv(ref BitReader br) => br.ReadBit() ? br.ReadBit() ? -1 : 1 : 0;

    /// <summary>mpeg_decode_mb.</summary>
    private bool DecodeMacroblock(ref BitReader br, ref int skipRun)
    {
        int mbIndex = _mbX + _mbY * _mbStride;
        var types = _mbType;
        if (skipRun-- != 0)
        {
            if (_pictType == PictureType.P)
            {
                _mbSkipped = true;
                types[mbIndex] = MbType.Skip | MbType.Forward | MbType.Mv16x16;
            }
            else
            {
                int prev = _mbX != 0 ? mbIndex - 1 : _mbWidth + (_mbY - 1) * _mbStride - 1;
                var t = prev >= 0 ? types[prev] : 0;
                if ((t & MbType.Intra) != 0) return false; // skip with previntra
                types[mbIndex] = t | MbType.Skip;
            }
            return true;
        }

        MbType mbType;
        if (_pictType == PictureType.I)
        {
            if (br.ReadBit()) mbType = MbType.Intra;
            else if (br.ReadBit()) mbType = MbType.Quant | MbType.Intra;
            else return false;
        }
        else
        {
            int t = br.ReadVlc(_pictType == PictureType.P ? Mpeg12Vlc.MbPType : Mpeg12Vlc.MbBType);
            if (t < 0) return false;
            mbType = (MbType)t;
        }

        bool frame = _pictureStructure == PictFrame;
        if ((mbType & MbType.Intra) != 0)
        {
            if (frame && !_framePredFrameDct) _interlacedDct = br.ReadBit();
            if ((mbType & MbType.Quant) != 0) _qscale = ReadQscale(ref br);
            if (_concealmentMv)
            {
                if (!frame) br.Skip(1); // field select
                _mv[0] = _lastMv[0] = _lastMv[2] = DecodeMv(ref br, _fCode[0], _lastMv[0]);
                _mv[1] = _lastMv[1] = _lastMv[3] = DecodeMv(ref br, _fCode[1], _lastMv[1]);
                br.Skip(1); // marker
            }
            else _lastMv.AsSpan().Clear();
            _mbIntra = true;
            var blocks = _blocks.AsSpan();
            if (_mpeg2)
            {
                int count = 4 + (1 << _chromaFormat);
                blocks[..(count * 64)].Clear();
                for (int i = 0; i < count; i++)
                    if (!DecodeMpeg2Intra(ref br, blocks.Slice(i * 64, 64), i)) return false;
            }
            else
            {
                blocks[..(6 * 64)].Clear();
                for (int i = 0; i < 6; i++)
                    if (!Mpeg12Vlc.DecodeMpeg1Intra(ref br, _intraMatrix, _scan, _lastDc, blocks.Slice(i * 64, 64), i, _qscale)) return false;
            }
        }
        else
        {
            if ((mbType & MbType.ZeroMv) != 0)
            {
                _mvDir = MbType.Forward;
                if (frame)
                {
                    if (!_framePredFrameDct) _interlacedDct = br.ReadBit();
                    _mvType = MvType.Mv16x16;
                }
                else
                {
                    _mvType = MvType.Field;
                    mbType |= MbType.Interlaced;
                    _fieldSelect[0] = _pictureStructure - 1;
                }
                if ((mbType & MbType.Quant) != 0) _qscale = ReadQscale(ref br);
                _lastMv.AsSpan(0, 4).Clear();
                _mv[0] = _mv[1] = 0;
            }
            else if (!DecodeMotionVectors(ref br, ref mbType, frame)) return false;

            _mbIntra = false;
            _lastDc.AsSpan().Fill(128 << _intraDcPrecision);
            _codedBlocks = 0;
            if ((mbType & MbType.Cbp) != 0)
            {
                int extra = (1 << _chromaFormat) - 2; // blocks beyond the first 6
                int cbp = br.ReadVlc(Mpeg12Vlc.MbPat);
                if (extra > 0) cbp = cbp << extra | (int)br.Read(extra);
                if (cbp <= 0) return false;
                cbp <<= 6 - extra;
                _codedBlocks = cbp;
                var blocks = _blocks.AsSpan();
                for (int i = 0; cbp != 0; i++, cbp = cbp << 1 & 0xfff)
                {
                    if ((cbp & 0x800) == 0) continue;
                    var b = blocks.Slice(i * 64, 64);
                    b.Clear();
                    if (!(_mpeg2 ? DecodeMpeg2Inter(ref br, b, i) : DecodeMpeg1Inter(ref br, b))) return false;
                }
            }
        }
        types[mbIndex] = mbType;
        return true;
    }

    private bool DecodeMotionVectors(ref BitReader br, ref MbType mbType, bool frame)
    {
        const int MtField = 1, MtFrame = 2, MtDmv = 3;
        int motionType = MtFrame;
        if (!frame || !_framePredFrameDct)
        {
            motionType = (int)br.Read(2);
            if (frame && (mbType & MbType.Cbp) != 0) _interlacedDct = br.ReadBit();
        }
        if ((mbType & MbType.Quant) != 0) _qscale = ReadQscale(ref br);
        _mvDir = mbType & MbType.Bidir;
        int[] mv = _mv, last = _lastMv, fcode = _fCode;
        switch (motionType)
        {
            case MtFrame when frame:
                mbType |= MbType.Mv16x16;
                _mvType = MvType.Mv16x16;
                for (int i = 0; i < 2; i++)
                {
                    if (((int)mbType & (int)MbType.Forward << i) == 0) continue;
                    int x = last[i * 4] = last[i * 4 + 2] = DecodeMv(ref br, fcode[i * 2], last[i * 4]);
                    int y = last[i * 4 + 1] = last[i * 4 + 3] = DecodeMv(ref br, fcode[i * 2 + 1], last[i * 4 + 1]);
                    int s = _fullPel[i] ? 1 : 0; // only for MPEG-1
                    mv[i * 8] = x << s;
                    mv[i * 8 + 1] = y << s;
                }
                break;
            case MtFrame:
                mbType |= MbType.Mv16x8 | MbType.Interlaced;
                _mvType = MvType.Mv16x8;
                for (int i = 0; i < 2; i++)
                {
                    if (((int)mbType & (int)MbType.Forward << i) == 0) continue;
                    for (int j = 0; j < 2; j++)
                    {
                        _fieldSelect[i * 2 + j] = br.ReadBit1();
                        for (int k = 0; k < 2; k++)
                            mv[i * 8 + j * 2 + k] = last[i * 4 + j * 2 + k] = DecodeMv(ref br, fcode[i * 2 + k], last[i * 4 + j * 2 + k]);
                    }
                }
                break;
            case MtField when frame:
                mbType |= MbType.Mv16x8 | MbType.Interlaced;
                _mvType = MvType.Field;
                for (int i = 0; i < 2; i++)
                {
                    if (((int)mbType & (int)MbType.Forward << i) == 0) continue;
                    for (int j = 0; j < 2; j++)
                    {
                        _fieldSelect[i * 2 + j] = br.ReadBit1();
                        mv[i * 8 + j * 2] = last[i * 4 + j * 2] = DecodeMv(ref br, fcode[i * 2], last[i * 4 + j * 2]);
                        int y = DecodeMv(ref br, fcode[i * 2 + 1], last[i * 4 + j * 2 + 1] >> 1);
                        last[i * 4 + j * 2 + 1] = 2 * y;
                        mv[i * 8 + j * 2 + 1] = y;
                    }
                }
                break;
            case MtField:
                mbType |= MbType.Mv16x16 | MbType.Interlaced;
                _mvType = MvType.Field;
                for (int i = 0; i < 2; i++)
                {
                    if (((int)mbType & (int)MbType.Forward << i) == 0) continue;
                    _fieldSelect[i * 2] = br.ReadBit1();
                    for (int k = 0; k < 2; k++)
                        mv[i * 8 + k] = last[i * 4 + k] = last[i * 4 + 2 + k] = DecodeMv(ref br, fcode[i * 2 + k], last[i * 4 + k]);
                }
                break;
            case MtDmv:
                if (_progressiveSequence) return false;
                _mvType = MvType.Dmv;
                for (int i = 0; i < 2; i++)
                {
                    if (((int)mbType & (int)MbType.Forward << i) == 0) continue;
                    int shift = frame ? 1 : 0;
                    int mx = last[i * 4] = last[i * 4 + 2] = DecodeMv(ref br, fcode[i * 2], last[i * 4]);
                    int dmx = ReadDmv(ref br);
                    int my = DecodeMv(ref br, fcode[i * 2 + 1], last[i * 4 + 1] >> shift);
                    int dmy = ReadDmv(ref br);
                    last[i * 4 + 1] = last[i * 4 + 3] = my << shift;
                    var m = mv.AsSpan(i * 8, 8);
                    m[0] = m[2] = mx;
                    m[1] = m[3] = my;
                    int rx = mx > 0 ? 1 : 0, ry = my > 0 ? 1 : 0;
                    if (frame)
                    {
                        mbType |= MbType.Mv16x16 | MbType.Interlaced;
                        int f = _topFieldFirst ? 1 : 3;
                        m[4] = ((mx * f + rx) >> 1) + dmx;
                        m[5] = ((my * f + ry) >> 1) + dmy - 1;
                        f = 4 - f;
                        m[6] = ((mx * f + rx) >> 1) + dmx;
                        m[7] = ((my * f + ry) >> 1) + dmy + 1;
                    }
                    else
                    {
                        mbType |= MbType.Mv16x16;
                        m[4] = ((mx + rx) >> 1) + dmx;
                        m[5] = ((my + ry) >> 1) + dmy + (_pictureStructure == PictTop ? -1 : 1);
                    }
                }
                break;
            default:
                return false;
        }
        return true;
    }

    // One refill gives at least 56 bits. The longest code is 24 bits (escape) and 2 more are needed to see the end of block
    // code, so a new refill is only necessary when more than RefillAt bits were used.
    private const int RefillAt = 56 - 26;

    /// <summary>mpeg2_decode_block_intra.</summary>
    private bool DecodeMpeg2Intra(ref BitReader reader, Span<short> block, int n)
    {
        block = block[..64];
        int component = n < 4 ? 0 : (n & 1) + 1;
        ReadOnlySpan<ushort> matrix = (n < 4 ? _intraMatrix : _chromaIntraMatrix).AsSpan(0, 64);
        ReadOnlySpan<byte> scan = _scan.AsSpan(0, 64);
        int dc = _lastDc[component] += Mpeg12Vlc.ReadDc(ref reader, component);
        block[0] = (short)(dc << (3 - _intraDcPrecision));
        int mismatch = block[0] ^ 1;
        int qscale = _qscale;
        int[] rl = _intraVlcFormat ? Mpeg12Vlc.Rl2 : Mpeg12Vlc.Rl1;
        var br = reader;
        int i = 0, used = 0;
        ulong c = br.PeekCache();
        while (true)
        {
            int e = rl[(int)(c >> (64 - Mpeg12Vlc.TexBits))], len = (sbyte)e;
            if (len < 0)
            {
                used += Mpeg12Vlc.TexBits;
                c <<= Mpeg12Vlc.TexBits;
                e = rl[(e >> 16) + (int)(c >> (64 + len))];
                len = (sbyte)e;
            }
            c <<= len;
            used += len;
            int level = e >> 16, j;
            if (level == Mpeg12Vlc.Eob) break;
            if (level != 0)
            {
                i += (byte)(e >> 8);
                if (i > 63) return false;
                j = scan[i] & 63;
                int sign = (int)((long)c >> 63);
                c <<= 1;
                used++;
                level = (((level * qscale * matrix[j]) >> 4) ^ sign) - sign;
            }
            else
            {
                i += (int)(c >> 58) + 1;
                level = (int)((long)(c << 6) >> 52);
                c <<= 18;
                used += 18;
                if (i > 63) return false;
                j = scan[i] & 63;
                level = level < 0 ? -((-level * qscale * matrix[j]) >> 4) : (level * qscale * matrix[j]) >> 4;
            }
            mismatch ^= level;
            block[j] = (short)level;
            if (used > RefillAt)
            {
                br.SkipUnchecked(used);
                c = br.PeekCache();
                used = 0;
            }
        }
        br.SkipUnchecked(used);
        reader = br;
        block[63] ^= (short)(mismatch & 1);
        return true;
    }

    /// <summary>mpeg2_decode_block_non_intra.</summary>
    private bool DecodeMpeg2Inter(ref BitReader reader, Span<short> block, int n)
    {
        block = block[..64];
        ReadOnlySpan<ushort> matrix = (n < 4 ? _interMatrix : _chromaInterMatrix).AsSpan(0, 64);
        ReadOnlySpan<byte> scan = _scan.AsSpan(0, 64);
        int qscale = _qscale, mismatch = 1;
        int[] rl = Mpeg12Vlc.Rl1;
        var br = reader;
        int i = -1, used = 0;
        ulong c = br.PeekCache();
        if ((long)c < 0)
        {
            // the first coefficient has a shorter code for 1
            int level = (3 * qscale * matrix[0]) >> 5;
            if ((c & 1UL << 62) != 0) level = -level;
            block[0] = (short)level;
            mismatch ^= level;
            i = 0;
            c <<= 2;
            used = 2;
        }
        if (i < 0 || c >> 62 != 2)
        {
            do
            {
                if (used > RefillAt)
                {
                    br.SkipUnchecked(used);
                    c = br.PeekCache();
                    used = 0;
                }
                int e = rl[(int)(c >> (64 - Mpeg12Vlc.TexBits))], len = (sbyte)e;
                if (len < 0)
                {
                    used += Mpeg12Vlc.TexBits;
                    c <<= Mpeg12Vlc.TexBits;
                    e = rl[(e >> 16) + (int)(c >> (64 + len))];
                    len = (sbyte)e;
                }
                c <<= len;
                used += len;
                int level = e >> 16, j;
                if (level != 0)
                {
                    i += (byte)(e >> 8);
                    if (i > 63) return false;
                    j = scan[i] & 63;
                    int sign = (int)((long)c >> 63);
                    c <<= 1;
                    used++;
                    level = ((((level * 2 + 1) * qscale * matrix[j]) >> 5) ^ sign) - sign;
                }
                else
                {
                    i += (int)(c >> 58) + 1;
                    level = (int)((long)(c << 6) >> 52);
                    c <<= 18;
                    used += 18;
                    if (i > 63) return false;
                    j = scan[i] & 63;
                    level = level < 0 ? -(((-level * 2 + 1) * qscale * matrix[j]) >> 5) : ((level * 2 + 1) * qscale * matrix[j]) >> 5;
                }
                mismatch ^= level;
                block[j] = (short)level;
            }
            while (c >> 62 != 2);
        }
        br.SkipUnchecked(used + 2);
        reader = br;
        block[63] ^= (short)(mismatch & 1);
        return true;
    }

    /// <summary>mpeg1_decode_block_inter.</summary>
    private bool DecodeMpeg1Inter(ref BitReader reader, Span<short> block)
    {
        block = block[..64];
        ReadOnlySpan<ushort> matrix = _interMatrix.AsSpan(0, 64);
        ReadOnlySpan<byte> scan = _scan.AsSpan(0, 64);
        int qscale = _qscale;
        int[] rl = Mpeg12Vlc.Rl1;
        var br = reader;
        int i = -1;
        ulong c = br.PeekCache();
        if ((long)c < 0)
        {
            int level = ((3 * qscale * matrix[0]) >> 5) - 1 | 1;
            if ((c & 1UL << 62) != 0) level = -level;
            block[0] = (short)level;
            i = 0;
            br.SkipUnchecked(2);
            c <<= 2;
        }
        if (i < 0 || c >> 62 != 2)
        {
            do
            {
                c = br.PeekCache();
                int e = rl[(int)(c >> (64 - Mpeg12Vlc.TexBits))], len = (sbyte)e;
                if (len < 0)
                {
                    br.SkipUnchecked(Mpeg12Vlc.TexBits);
                    c <<= Mpeg12Vlc.TexBits;
                    e = rl[(e >> 16) + (int)(c >> (64 + len))];
                    len = (sbyte)e;
                }
                int level = e >> 16, j;
                if (level != 0)
                {
                    i += (byte)(e >> 8);
                    if (i > 63) return false;
                    c <<= len;
                    int sign = (int)((long)c >> 63);
                    br.SkipUnchecked(len + 1);
                    j = scan[i] & 63;
                    level = ((level * 2 + 1) * qscale * matrix[j]) >> 5;
                    level = ((level - 1 | 1) ^ sign) - sign;
                }
                else
                {
                    br.SkipUnchecked(len);
                    level = Mpeg12Vlc.ReadMpeg1Escape(ref br, ref i);
                    if (i > 63) return false;
                    j = scan[i] & 63;
                    level = level < 0
                        ? -((((-level * 2 + 1) * qscale * matrix[j]) >> 5) - 1 | 1)
                        : (((level * 2 + 1) * qscale * matrix[j]) >> 5) - 1 | 1;
                }
                block[j] = (short)level;
                c = br.PeekCache();
            }
            while (c >> 62 != 2);
        }
        br.SkipUnchecked(2);
        reader = br;
        return true;
    }
}
