// Port of libavcodec/h261dec.c, h261.c and h261_parser.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.LegacyVideo;

internal sealed class H261Decoder : Decoder
{
    private const int Intra = 1, Quant = 2, Cbp = 4, Motion = 8, Filter = 16;
    private const int MbaStuffing = 33, MbaStartCode = 34, SliceOk = 0, SliceError = -1, SliceEnd = -2;

    private static readonly Vlc s_mba = Codes(8, H261Data.MbaCode, H261Data.MbaBits), s_mtype = Codes(6, [1, 1, 1, 1, 1, 1, 1, 1, 1, 1], H261Data.MtypeBits,
        [Intra, Intra | Quant, Cbp, Cbp | Quant, Motion, Motion | Cbp, Motion | Cbp | Quant, Motion | Filter, Motion | Filter | Cbp, Motion | Filter | Cbp | Quant]);
    private static readonly Vlc s_mv = H263Vlc.Pairs(7, H261Data.MvTab), s_cbp = H263Vlc.Pairs(9, H261Data.CbpTab);
    private static readonly RlTable s_coefficients = new(H261Data.TcoeffVlc, H261Data.TcoeffRun, H261Data.TcoeffLevel, 64);

    private readonly byte[] _scan = new byte[64];
    private readonly short[] _block = new short[6 * 64];
    private readonly int[] _last = new int[6];
    private readonly byte[] _edge = new byte[16 * 16 + 16];
    private readonly bool[] _done = new bool[22 * 18];
    private Frame? _ref, _cur;
    private int _width, _height, _mbWidth, _mbHeight, _qscale, _currentMba, _mbaDiff, _mvX, _mvY, _gob, _mbX, _mbY, _mtype;
    private bool _startCodeSkipped;
    private Vlc _rl = null!;

    private readonly IdctKind _idct;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutIdct(Span<short> block, Span<byte> dst, int stride)
    {
        if (_idct == IdctKind.Simple) SimpleIdct.PutTransposed(block, dst, stride);
        else DecoderIdct.Put(_idct, block, dst, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddIdct(Span<short> block, Span<byte> dst, int stride)
    {
        if (_idct == IdctKind.Simple) SimpleIdct.AddTransposed(block, dst, stride);
        else DecoderIdct.Add(_idct, block, dst, stride);
    }

    protected override bool HandlesSkipFrame => true;
    private readonly int _skipIdct;

    public H261Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _skipIdct = options.Discard("skip_idct");
        _idct = DecoderIdct.Select(options);
        DecoderIdct.PermuteScan(_idct, Mpeg12Data.ZigZag, _scan);
        Par.PixelFormat = PixelFormat.Yuv420p;
        Par.FrameRate = new(30000, 1001);
    }

    private static Vlc Codes(int bits, ReadOnlySpan<byte> codes, ReadOnlySpan<byte> lengths, ReadOnlySpan<int> symbols = default)
    {
        Span<uint> c = stackalloc uint[codes.Length];
        for (int i = 0; i < c.Length; i++) c[i] = codes[i];
        return Vlc.Create(bits, lengths, c, symbols);
    }

    protected override void ResetState()
    {
        if (_ref is not null) Recycle(_ref);
        _ref = null;
    }

    protected override void Dispose(bool disposing)
    {
        ResetState();
        base.Dispose(disposing);
    }

    private static bool SkipExtra(ref BitReader br)
    {
        if (br.BitsLeft <= 0) return false;
        while (br.ReadBit())
        {
            br.Skip(8);
            if (br.BitsLeft <= 0) return false;
        }
        return true;
    }

    protected override void Decode(Packet packet)
    {
        if (packet.Size == 0) return;
        var br = new BitReader(packet.PaddedData, packet.Size);
        _startCodeSkipped = false;
        uint code = 0;
        for (int i = br.BitsLeft; i > 24 && code != 0x10; i--) code = (code << 1 | br.Read(1)) & 0xFFFFF;
        if (code != 0x10) throw SharpFFException.InvalidData("Bad picture start code");
        br.Skip(5 + 2); // temporal reference, split screen, document camera
        bool key = br.ReadBit(), cif = br.ReadBit();
        br.Skip(2);
        if (!SkipExtra(ref br)) throw SharpFFException.InvalidData("truncated picture header");
        _gob = 0;
        var (width, height) = cif ? (352, 288) : (176, 144);
        if (width != _width) ResetState();
        (Par.Width, Par.Height, _width, _height, _mbWidth, _mbHeight) = (width, height, width, height, width / 16, height / 16);

        if (SkipFrame >= CodecOptions.DiscardNonIntra && !key || SkipFrame >= CodecOptions.DiscardAll) return;
        _ref ??= Allocate(gray: true);
        _cur = Allocate(gray: false);
        Array.Clear(_done);
        try
        {
            while (_gob < (cif ? 12 : 5))
            {
                if (!DecodeGobHeader(ref br)) break;
                DecodeGob(ref br);
            }
            Conceal();
        }
        catch
        {
            Recycle(_cur);
            throw;
        }
        Recycle(_ref);
        _ref = _cur;
        _ref.IsKey = key;
        _ref.PictureType = key ? PictureType.I : PictureType.P;
        var f = NewFrame();
        f.Ref(_ref);
        SetTiming(f, packet);
        Output(f);
    }

    private Frame Allocate(bool gray)
    {
        var f = NewFrame();
        f.AllocVideo(PixelFormat.Yuv420p, _width, _height, pool: Pictures);
        Images.ImageUtil.SetProps(f, Par);
        if (gray)
            foreach (var p in f.Planes) p.Buffer!.Span.Fill(0x80);
        return f;
    }

    /// <summary>C leaves macroblocks of damaged groups with the old contents of the buffer; repeat the reference instead.</summary>
    private void Conceal()
    {
        for (int i = 0; i < _mbWidth * _mbHeight; i++)
        {
            if (_done[i]) continue;
            for (int p = 0; p < 3; p++)
            {
                int size = p == 0 ? 16 : 8;
                ref var s = ref _ref!.Planes[p];
                ref var d = ref _cur!.Planes[p];
                int x = i % _mbWidth * size, y = i / _mbWidth * size;
                for (int k = 0; k < size; k++) s.Buffer!.Array.AsSpan(s.Offset + (y + k) * s.Stride + x, size).CopyTo(d.Buffer!.Array.AsSpan(d.Offset + (y + k) * d.Stride + x));
            }
        }
    }

    private bool DecodeGobHeader(ref BitReader br)
    {
        if (!_startCodeSkipped)
        {
            if (br.Peek(15) != 0) return false;
            br.Skip(16);
        }
        _startCodeSkipped = false;
        _gob = (int)br.Read(4);
        _qscale = (int)br.Read(5);
        if (_mbHeight == 18 ? _gob is 0 or > 12 : _gob is not (1 or 3 or 5)) return false;
        if (!SkipExtra(ref br)) return false;
        if (_qscale == 0)
        {
            if ((Detect & (ErrorDetection.Bitstream | ErrorDetection.Compliant)) != 0) return false;
            _qscale = 1;
        }
        _currentMba = _mbaDiff = 0;
        return true;
    }

    private void DecodeGob(ref BitReader br)
    {
        while (_currentMba <= MbaStuffing)
        {
            int ret = DecodeMacroblock(ref br);
            if (ret == SliceEnd) Skipped(_currentMba, 33);
            if (ret != SliceOk) return;
            Skipped(_currentMba - _mbaDiff, _currentMba - 1);
        }
    }

    private void SetPosition(int mba) => (_mbX, _mbY) = ((_gob - 1) % 2 * 11 + mba % 11, (_gob - 1) / 2 * 3 + mba / 11);

    private void Skipped(int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            SetPosition(i);
            _mtype &= ~Filter;
            _last.AsSpan().Fill(-1);
            Reconstruct(false, 0, 0);
        }
    }

    private static int ReadVector(ref BitReader br, int v)
    {
        int d = br.ReadVlc(s_mv);
        if (d < 0) return v;
        if (d != 0 && br.ReadBit()) d = -d;
        v += d;
        return v <= -16 ? v + 32 : v >= 16 ? v - 32 : v;
    }

    private int DecodeMacroblock(ref BitReader br)
    {
        do
        {
            _mbaDiff = br.ReadVlc(s_mba);
            if (_mbaDiff == MbaStartCode)
            {
                _startCodeSkipped = true;
                return SliceEnd;
            }
        } while (_mbaDiff == MbaStuffing);
        if (_mbaDiff < 0) return br.BitsLeft <= 7 ? SliceEnd : SliceError;
        _mbaDiff++;
        _currentMba += _mbaDiff;
        if (_currentMba > MbaStuffing) return SliceError;
        SetPosition(_currentMba - 1);
        _mtype = br.ReadVlc(s_mtype);
        if (_mtype < 0) return SliceError;
        if ((_mtype & Quant) != 0) _qscale = Math.Max((int)br.Read(5), 1);
        bool intra = (_mtype & Intra) != 0;
        if ((_mtype & Motion) != 0)
        {
            if (_currentMba is 1 or 12 or 23 || _mbaDiff != 1) _mvX = _mvY = 0;
            _mvX = ReadVector(ref br, _mvX);
            _mvY = ReadVector(ref br, _mvY);
        }
        else _mvX = _mvY = 0;
        int cbp = (_mtype & Cbp) != 0 ? br.ReadVlc(s_cbp) + 1 : 63;
        if ((_mtype & (Intra | Cbp)) != 0)
        {
            _block.AsSpan().Clear();
            _rl = s_coefficients.Scaled(_qscale);
            for (int i = 0; i < 6; i++, cbp <<= 1)
                if (!DecodeBlock(ref br, _block.AsSpan(i * 64, 64), i, intra, (cbp & 32) != 0)) return SliceError;
        }
        else _last.AsSpan().Fill(-1);
        Reconstruct(intra, _mvX, _mvY);
        return SliceOk;
    }

    private bool DecodeBlock(ref BitReader reader, Span<short> block, int n, bool intra, bool coded)
    {
        var br = reader;
        int mul = _qscale << 1, add = _qscale - 1 | 1, i = 0;
        if (intra)
        {
            int level = (int)br.Read(8);
            if ((level & 0x7F) == 0) return false;
            block[0] = (short)((level == 255 ? 128 : level) * 8);
            i = 1;
        }
        else if (coded)
        {
            uint check = br.Peek(2);
            if ((check & 2) != 0)
            {
                br.Skip(2);
                block[0] = (short)((check & 1) != 0 ? -(mul + add) : mul + add);
                i = 1;
            }
        }
        i--;
        if (coded)
            while (true)
            {
                int v = br.ReadVlc(_rl), run = v & 255, level = v >> 8;
                if (v < 0) return false;
                if (run == RlTable.Escape)
                {
                    run = (int)br.Read(6) + 1;
                    level = br.ReadSigned(8);
                    level = level > 0 ? level * mul + add : level < 0 ? level * mul - add : 0;
                }
                else if (level == add) break;
                else if (br.ReadBit()) level = -level;
                i += run;
                if (i >= 64) return false;
                block[_scan[i] & 63] = (short)level;
            }
        _last[n] = i;
        reader = br;
        return true;
    }

    /// <summary>ff_mpv_reconstruct_mb for H.261.</summary>
    private void Reconstruct(bool intra, int mvX, int mvY)
    {
        _done[_mbY * _mbWidth + _mbX] = true;
        for (int n = 0; n < 6; n++)
        {
            int p = Math.Max(n - 3, 0), size = n < 4 ? 16 : 8;
            ref var d = ref _cur!.Planes[p];
            int stride = d.Stride, o = d.Offset + size * (_mbY * stride + _mbX);
            byte[] dst = d.Buffer!.Array;
            if (!intra && (n == 0 || n >= 4))
            {
                ref var s = ref _ref!.Planes[p];
                byte[] src = s.Buffer!.Array;
                int x = _mbX * size, y = _mbY * size, w = _width >> (p > 0 ? 1 : 0), h = _height >> (p > 0 ? 1 : 0), ss = s.Stride;
                (x, y) = n == 0 ? (x + mvX, y + mvY) : (x + mvX / 2, y + mvY / 2);
                int so = s.Offset + y * ss + x;
                if (x < 0 || y < 0 || x + size > w || y + size > h)
                {
                    EmulatedEdge.Copy(_edge, 0, 16, src, s.Offset, ss, size, size, x, y, w, h, 1);
                    (src, so, ss) = (_edge, 0, 16);
                }
                for (int i = 0; i < size; i++) src.AsSpan(so + i * ss, size).CopyTo(dst.AsSpan(o + i * stride));
                if ((_mtype & Filter) != 0)
                    for (int i = 0; i < size * size; i += 64) LoopFilter(dst.AsSpan(o + (i & 64) / 8 + (i >> 7) * 8 * stride), stride);
            }
            if (n < 4) o += (n & 1) * 8 + (n >> 1) * 8 * stride;
            var block = _block.AsSpan(n * 64, 64);
            if (intra) PutIdct(block, dst.AsSpan(o), stride);
            else if (_last[n] >= 0 && _skipIdct < CodecOptions.DiscardNonKey) AddIdct(block, dst.AsSpan(o), stride);
        }
    }

    private static void LoopFilter(Span<byte> src, int stride)
    {
        Span<int> temp = stackalloc int[64];
        for (int x = 0; x < 8; x++) (temp[x], temp[x + 56]) = (4 * src[x], 4 * src[x + 7 * stride]);
        for (int y = 1; y < 7; y++)
        {
            var row = src.Slice((y - 1) * stride, 2 * stride + 8);
            for (int x = 0; x < 8; x++) temp[y * 8 + x] = row[x] + 2 * row[x + stride] + row[x + 2 * stride];
        }
        for (int y = 0; y < 8; y++)
        {
            var d = src.Slice(y * stride, 8);
            var t = temp.Slice(y * 8, 8);
            d[0] = (byte)(t[0] + 2 >> 2);
            d[7] = (byte)(t[7] + 2 >> 2);
            for (int x = 1; x < 7; x++) d[x] = (byte)(t[x - 1] + 2 * t[x] + t[x + 1] + 8 >> 4);
        }
    }
}

internal sealed class H261Parser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private bool _found;
    private uint _state;

    public override void Reset()
    {
        _combiner.Reset();
        _found = false;
        _state = 0;
    }

    private static bool IsStart(uint state)
    {
        for (int j = 0; j < 8; j++)
            if ((state >> j & 0xFFFFF0) == 0x100) return true;
        return false;
    }

    private int FindEnd(ReadOnlySpan<byte> buf)
    {
        int i = 0;
        for (; i < buf.Length && !_found; i++)
        {
            _state = _state << 8 | buf[i];
            _found = IsStart(_state);
        }
        if (_found)
            for (; i < buf.Length; i++)
            {
                _state = _state << 8 | buf[i];
                if (!IsStart(_state)) continue;
                _found = false;
                _state = (_state >> 24) + 0xFF00;
                return i - 2;
            }
        return int.MaxValue;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = input.IsEmpty ? 0 : FindEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end < 0) // the bytes of the next frame that were already buffered; the input is searched again
            foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
        return consumed;
    }
}
