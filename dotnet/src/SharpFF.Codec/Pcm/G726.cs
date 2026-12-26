// Port of libavcodec/g726.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

/// <summary>The G.726 predictor and quantizer shared by the decoder and the encoder.</summary>
internal sealed class G726State
{
    /// <summary>
    /// The 8 taps of the predictor: the last 6 differences with the coefficients b, then the last 2 samples with the coefficients a.
    /// The values are G.726 11 bit floats: 1 bit sign (here all ones for negative), 4 bits exponent, 6 bits mantissa.
    /// </summary>
    private struct Taps
    {
        private Vector256<int> _sign, _exponent, _mantissa;

        public void Reset() => _mantissa = Vector256.Create(32);

        /// <summary>1 or -1 with the sign of the value.</summary>
        public readonly Vector256<int> Direction => _sign | Vector256<int>.One;

        /// <summary>Puts a difference, whose sign is given because 0 has one here, and a sample in front of the older ones.</summary>
        public void Push(int difference, int differenceSign, int sample)
        {
            _sign = Insert(_sign, differenceSign, sample >> 31);
            int d = Math.Abs(difference), s = Math.Abs(sample);
            int dExponent = 32 - BitOperations.LeadingZeroCount((uint)d), sExponent = 32 - BitOperations.LeadingZeroCount((uint)s);
            _exponent = Insert(_exponent, dExponent, sExponent);
            _mantissa = Insert(_mantissa, d != 0 ? (d << 6 >> dExponent) & 0xFF : 32, s != 0 ? (s << 6 >> sExponent) & 0xFF : 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> Insert(Vector256<int> v, int difference, int sample)
        {
            var older = Vector256.Shuffle(v, Vector256.Create(0, 0, 1, 2, 3, 4, 6, 6));
            var newer = Vector256.Create(Vector128.CreateScalar(difference), Vector128.Create(sample));
            return Vector256.ConditionalSelect(Vector256.Create(-1, 0, 0, 0, 0, 0, -1, 0), newer, older);
        }

        /// <summary>The products with integers, which become floats, too.</summary>
        public readonly Vector256<int> Multiply(Vector256<int> v)
        {
            var size = Vector256.Abs(v);
            // The exponent of a float, 0 for 0. The numbers have less than 24 bits
            var exponent = Vector256.Max((Vector256.ConvertToSingle(size).AsInt32() >>> 23) - Vector256.Create(126), Vector256<int>.Zero);
            var mantissa = ShiftRight(size << 6, exponent) & Vector256.Create(0xFF);
            mantissa = Vector256.ConditionalSelect(Vector256.Equals(size, Vector256<int>.Zero), Vector256.Create(32), mantissa);
            var shift = exponent + _exponent - Vector256.Create(19);
            var product = mantissa * _mantissa + Vector256.Create(0x30) >> 4;
            product = ShiftRight(ShiftLeft(product, Vector256.Max(shift, Vector256<int>.Zero)), Vector256.Max(-shift, Vector256<int>.Zero));
            var negative = v >> 31 ^ _sign;
            return (product ^ negative) - negative << 16 >> 16;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> ShiftRight(Vector256<int> v, Vector256<int> count)
        {
            if (Avx2.IsSupported) return Avx2.ShiftRightLogicalVariable(v, count.AsUInt32());
            for (int i = 0; i < 8; i++) v = v.WithElement(i, v[i] >>> count[i]);
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> ShiftLeft(Vector256<int> v, Vector256<int> count)
        {
            if (Avx2.IsSupported) return Avx2.ShiftLeftLogicalVariable(v, count.AsUInt32());
            for (int i = 0; i < 8; i++) v = v.WithElement(i, v[i] << count[i]);
            return v;
        }
    }

    private static readonly int[][] s_quant =
    [
        [260, int.MaxValue], [7, 217, 330, int.MaxValue], [-125, 79, 177, 245, 299, 348, 399, int.MaxValue],
        [-122, -16, 67, 138, 197, 249, 297, 338, 377, 412, 444, 474, 501, 527, 552, int.MaxValue],
    ];
    private static readonly short[][] s_iquant =
    [
        [116, 365, 365, 116], [short.MinValue, 135, 273, 373, 373, 273, 135, short.MinValue],
        [short.MinValue, 4, 135, 213, 273, 323, 373, 425, 425, 373, 323, 273, 213, 135, 4, short.MinValue],
        [
            short.MinValue, -66, 28, 104, 169, 224, 274, 318, 358, 395, 429, 459, 488, 514, 539, 566,
            566, 539, 514, 488, 459, 429, 395, 358, 318, 274, 224, 169, 104, 28, -66, short.MinValue,
        ],
    ];
    private static readonly short[][] s_w =
    [
        [-22, 439, 439, -22], [-4, 30, 137, 582, 582, 137, 30, -4], [-12, 18, 41, 64, 112, 198, 355, 1122, 1122, 355, 198, 112, 64, 41, 18, -12],
        [14, 14, 24, 39, 40, 41, 58, 100, 141, 179, 219, 280, 358, 440, 529, 696, 696, 529, 440, 358, 280, 219, 179, 141, 100, 58, 41, 40, 39, 24, 14, 14],
    ];
    private static readonly byte[][] s_f =
    [
        [0, 7, 7, 0], [0, 1, 2, 7, 7, 2, 1, 0], [0, 0, 0, 1, 1, 1, 3, 7, 7, 3, 1, 1, 1, 0, 0, 0],
        [0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 3, 4, 5, 6, 6, 6, 6, 5, 4, 3, 2, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0],
    ];

    private readonly int _size;
    private readonly int[] _quant;
    private readonly short[] _iquant, _w;
    private readonly byte[] _f;
    private Taps _taps;
    /// <summary>b, then a.</summary>
    private Vector256<int> _coefficients;
    private int _a0, _a1, _pk0, _pk1;
    private int _ap, _yu, _yl, _dms, _dml, _se, _sez, _y;
    private bool _td;

    public G726State(int codeSize)
    {
        _size = codeSize;
        (_quant, _iquant, _w, _f) = (s_quant[codeSize - 2], s_iquant[codeSize - 2], s_w[codeSize - 2], s_f[codeSize - 2]);
        Reset();
    }

    /// <summary>g726_reset leaves the other fields alone, as the C code does after a flush.</summary>
    public void Reset()
    {
        _taps.Reset();
        (_pk0, _pk1) = (1, 1);
        (_yu, _yl, _y) = (544, 34816, 544);
    }

    /// <summary>Paragraph 4.2.2 page 18: adaptive quantizer.</summary>
    private int Quantize(int d)
    {
        bool sign = d < 0;
        if (sign) d = -d;
        int exp = BitOperations.Log2((uint)d | 1), dln = (exp << 7) + (d << 7 >> exp & 0x7F) - (_y >> 2), i = 0;
        while (_quant[i] < int.MaxValue && _quant[i] < dln) i++;
        if (sign) i = ~i;
        return _size != 2 && i == 0 ? 0xFF : i;
    }

    public int Encode(short sample)
    {
        int code = Quantize(sample / 4 - _se) & ((1 << _size) - 1);
        Decode(code);
        return code;
    }

    private static int Sign(int v) => v < 0 ? -1 : 1;

    public int Decode(int code)
    {
        // paragraph 4.2.3 page 22: inverse adaptive quantizer
        int dql = _iquant[code] + (_y >> 2);
        int dq = dql < 0 ? 0 : (short)((128 + (dql & 0x7F) << (dql >> 7 & 0xF)) >> 7);
        int sign = code >> (_size - 1);

        // transition detect
        int ylint = _yl >> 15, thr2 = ylint > 9 ? 0x1F << 10 : 0x20 + (_yl >> 10 & 0x1F) << ylint;
        bool tr = _td && dq > 3 * thr2 >> 2;
        if (sign != 0) dq = -dq;
        int signal = (short)(_se + dq);

        // second order predictor coefficients
        int pk0 = _sez + dq != 0 ? Sign(_sez + dq) : 0, dq0 = dq != 0 ? Sign(dq) : 0;
        if (tr)
        {
            (_a0, _a1) = (0, 0);
            _coefficients = default;
        }
        else
        {
            // This is a bit crazy, but it really is +255 not +256
            int fa1 = Math.Clamp(-_a0 * _pk0 * pk0 >> 5, -256, 255);
            _a1 = Math.Clamp(_a1 + 128 * pk0 * _pk1 + fa1 - (_a1 >> 7), -12288, 12288);
            _a0 = Math.Clamp(_a0 + 64 * 3 * pk0 * _pk0 - (_a0 >> 8), -(15360 - _a1), 15360 - _a1);
            var c = _coefficients;
            c += Vector256.Create(128 * dq0) * _taps.Direction - (c >> 8);
            _coefficients = Vector256.ConditionalSelect(Vector256.Create(0, 0, 0, 0, 0, 0, -1, -1), Vector256.Create(((ulong)(uint)_a1 << 32) | (uint)_a0).AsInt32(), c);
        }

        _pk1 = _pk0;
        _pk0 = pk0 != 0 ? pk0 : 1;
        _taps.Push(dq, -sign, signal); // Isn't it crazy ?!?!
        _td = _a1 < -11776;

        _dms += (_f[code] << 4) + (-_dms >> 5);
        _dml += (_f[code] << 4) + (-_dml >> 7);
        if (tr) _ap = 256;
        else
        {
            _ap += -_ap >> 4;
            if (_y <= 1535 || _td || Math.Abs((_dms << 2) - _dml) >= _dml >> 3) _ap += 0x20;
        }
        _yu = Math.Clamp(_y + _w[code] + (-_y >> 5), 544, 5120);
        _yl += _yu + (-_yl >> 6);
        int al = _ap >= 256 ? 64 : _ap >> 2;
        _y = _yl + (_yu - (_yl >> 6)) * al >> 6;

        // next iteration for SE and SEZ
        var products = _taps.Multiply(_coefficients >> 2);
        int all = Vector256.Sum(products);
        _sez = all - products.GetElement(6) - products.GetElement(7) >> 1;
        _se = all >> 1;
        return Math.Clamp(signal * 4, -0xFFFF, 0xFFFF);
    }
}

public sealed class G726Decoder : Decoder
{
    private readonly bool _le;
    private readonly int _size;
    private readonly G726State _state;

    public G726Decoder(CodecParameters par, CodecOptions o, bool littleEndian) : base(par, o)
    {
        if (Par.ChannelLayout.Channels > 1) throw SharpFFException.NotSupported("G.726 with more than one channel");
        _le = littleEndian;
        _size = Par.BitsPerCodedSample;
        if (_size is < 2 or > 5) throw SharpFFException.InvalidArgument($"Invalid number of bits {_size}");
        Par.ChannelLayout = ChannelLayout.Mono;
        Par.SampleFormat = SampleFormat.S16;
        if (Par.SampleRate == 0) Par.SampleRate = 8000;
        _state = new(_size);
    }

    protected override void ResetState() => _state.Reset();

    protected override void Decode(Packet pkt)
    {
        var src = pkt.Data;
        int n = (int)(src.Length * 8L / _size);
        if (n == 0) return;
        var f = NewFrame();
        f.AllocAudio(SampleFormat.S16, Par.ChannelLayout, n, Par.SampleRate);
        var dst = f.AudioData(0);
        uint cache = 0;
        for (int i = 0, have = 0, pos = 0, mask = (1 << _size) - 1; i < n; i++)
        {
            if (have < _size)
            {
                cache = _le ? cache | (uint)src[pos++] << have : cache << 8 | src[pos++];
                have += 8;
            }
            have -= _size;
            int code = (int)(_le ? cache : cache >> have) & mask;
            if (_le) cache >>= _size;
            BinaryPrimitives.WriteInt16LittleEndian(dst[(2 * i)..], (short)_state.Decode(code));
        }
        SetTiming(f, pkt);
        f.IsKey = true;
        Output(f);
    }
}

public sealed class G726Encoder : Encoder
{
    private readonly bool _le;
    private readonly int _size;
    private readonly G726State _state;

    public G726Encoder(CodecParameters par, Rational tb, CodecOptions o, bool littleEndian) : base(par, tb, o)
    {
        bool strict = !(o.TryGetValue("strict", out var s) && (s is "unofficial" or "experimental" || int.TryParse(s, out int level) && level < 0));
        if (strict && Par.SampleRate != 8000)
            throw SharpFFException.InvalidArgument("Sample rates other than 8kHz are not allowed when the compliance level is higher than unofficial.");
        if (Par.ChannelLayout.Channels != 1) throw SharpFFException.InvalidArgument("Only mono is supported");
        _le = littleEndian;
        _size = o.GetInt("code_size", 4);
        long rate = AudioUtil.BitRateOption(o, 0);
        if (rate > 0) _size = (int)Math.Min((rate + Par.SampleRate / 2) / Par.SampleRate, 5);
        _size = Math.Clamp(_size, 2, 5);
        Par.CodecId = littleEndian ? CodecId.Adpcm_g726le : CodecId.Adpcm_g726;
        Par.SampleFormat = SampleFormat.S16;
        Par.BitRate = _size * (long)Par.SampleRate;
        Par.BitsPerCodedSample = _size;
        // a frame size that ends on a byte boundary with a packet size of approximately 1024 bytes
        Par.FrameSize = _size switch { 2 => 4096, 3 => 2736, 4 => 2048, _ => 1640 };
        _state = new(_size);
    }

    protected override void Encode(Frame f)
    {
        var pkt = NewPacket();
        var src = f.AudioData(0);
        var dst = pkt.Alloc((f.SampleCount * _size + 7) / 8);
        uint cache = 0;
        int have = 0, pos = 0;
        for (int i = 0; i < f.SampleCount; i++)
        {
            uint code = (uint)_state.Encode(BinaryPrimitives.ReadInt16LittleEndian(src[(2 * i)..]));
            cache = _le ? cache | code << have : cache << _size | code;
            have += _size;
            if (have < 8) continue;
            have -= 8;
            dst[pos++] = (byte)(_le ? cache : cache >> have);
            if (_le) cache >>= 8;
        }
        if (have > 0) dst[pos] = (byte)(_le ? cache : cache << (8 - have));
        (pkt.Pts, pkt.Dts, pkt.Flags) = (f.Pts, f.Pts, PacketFlags.Key);
        pkt.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, Par.SampleRate), TimeBase);
        Output(pkt);
    }
}
