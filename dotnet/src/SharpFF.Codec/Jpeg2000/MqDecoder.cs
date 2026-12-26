// Port of libavcodec/mqcdec.c and the tables of mqc.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Jpeg2000;

/// <summary>
/// The MQ arithmetic decoder of JPEG 2000. Copy it to a local for a loop, so that its state stays in registers.
/// The low byte of <see cref="C"/> holds a marker bit that moves left with every shift: when the byte is 0, the next byte of data is due.
/// </summary>
internal struct MqDecoder
{
    /// <summary>Contexts with a meaning of their own; the others are the labels of Tier-1.</summary>
    public const int UniformContext = 17, RunContext = 18, Contexts = 19;

    /// <summary>
    /// The states of a context, with the more probable symbol in the lowest bit of the number. Of a state: Qe, the next state after the
    /// less probable symbol, and the one after the more probable symbol (16, 8 and 8 bits). A context stores this value, not the number.
    /// </summary>
    private static ReadOnlySpan<uint> States =>
    [
        0x56010302, 0x56010203, 0x34010c04, 0x34010d05, 0x18011206, 0x18011307, 0x0ac11808, 0x0ac11909,
        0x05213a0a, 0x05213b0b, 0x0221424c, 0x0221434d, 0x56010d0e, 0x56010c0f, 0x54011c10, 0x54011d11,
        0x48011c12, 0x48011d13, 0x38011c14, 0x38011d15, 0x30012216, 0x30012317, 0x24012418, 0x24012519,
        0x1c01281a, 0x1c01291b, 0x16012a3a, 0x16012b3b, 0x56011d1e, 0x56011c1f, 0x54011c20, 0x54011d21,
        0x51011e22, 0x51011f23, 0x48012024, 0x48012125, 0x38012226, 0x38012327, 0x34012428, 0x34012529,
        0x3001262a, 0x3001272b, 0x2801262c, 0x2801272d, 0x2401282e, 0x2401292f, 0x22012a30, 0x22012b31,
        0x1c012c32, 0x1c012d33, 0x18012e34, 0x18012f35, 0x16013036, 0x16013137, 0x14013238, 0x14013339,
        0x1201343a, 0x1201353b, 0x1101363c, 0x1101373d, 0x0ac1383e, 0x0ac1393f, 0x09c13a40, 0x09c13b41,
        0x08a13c42, 0x08a13d43, 0x05213e44, 0x05213f45, 0x04414046, 0x04414147, 0x02a14248, 0x02a14349,
        0x0221444a, 0x0221454b, 0x0141464c, 0x0141474d, 0x0111484e, 0x0111494f, 0x00854a50, 0x00854b51,
        0x00494c52, 0x00494d53, 0x00254e54, 0x00254f55, 0x00155056, 0x00155157, 0x00095258, 0x00095359,
        0x0005545a, 0x0005555b, 0x0001565a, 0x0001575b, 0x56015c5c, 0x56015d5d, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    private uint _a, _c;
    private int _position;

    /// <summary>ff_mqc_init_contexts.</summary>
    public static void ResetContexts(Span<uint> contexts)
    {
        contexts.Fill(States[0]);
        contexts[UniformContext] = States[2 * 46];
        contexts[RunContext] = States[2 * 3];
        contexts[0] = States[2 * 4];
    }

    /// <summary>ff_mqc_initdec without the contexts.</summary>
    public void Start(ReadOnlySpan<byte> data, int position)
    {
        _position = position;
        _c = (uint)(data[position] ^ 0xff) << 16;
        ReadByte(data);
        _c <<= 7;
        _a = 0x8000;
    }

    /// <summary>ff_mqc_decode: the next symbol of a context. The data ends with two bytes 0xff, which are never passed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Decode(ref uint context, ReadOnlySpan<byte> data)
    {
        uint state = context, qe = state >> 16, a = _a - qe, lessProbable;
        if (_c >> 16 < a)
        {
            if ((a & 0x8000) != 0)
            {
                _a = a;
                return state & 1;
            }
            lessProbable = a < qe ? 1u : 0u;
        }
        else
        {
            _c -= a << 16;
            lessProbable = a < qe ? 0u : 1u;
            a = qe;
        }
        context = States[(int)(state >> (int)(8 * lessProbable) & 127)];
        Renormalize(a, data);
        return state & 1 ^ lessProbable;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Renormalize(uint a, ReadOnlySpan<byte> data)
    {
        int shift = BitOperations.LeadingZeroCount(a) - 16;
        _a = a << shift;
        while (true)
        {
            int left = 8 - BitOperations.TrailingZeroCount(_c | 0x100);
            if (shift <= left) break;
            _c = (_c << left) - 0x100;
            shift -= left;
            ReadByte(data);
        }
        _c <<= shift;
    }

    /// <summary>mqc_decode_bypass: a bit that is not arithmetically coded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint DecodeRaw(ReadOnlySpan<byte> data)
    {
        uint bit = ~_c >> 30 & 1;
        if ((_c & 0xff) == 0)
        {
            _c -= 0x100;
            ReadByte(data);
        }
        _c <<= 1;
        return bit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReadByte(ReadOnlySpan<byte> data)
    {
        int p = _position;
        uint next = data[p + 1];
        if (data[p] != 0xff)
        {
            _c += 1 + 0xff00 - (next << 8);
            _position = p + 1;
        }
        else if (next > 0x8f) _c++; // a marker: the data ends here
        else
        {
            _c += 2 + 0xfe00 - (next << 9);
            _position = p + 1;
        }
    }
}
