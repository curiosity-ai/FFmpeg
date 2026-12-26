// Port of kvazaar src/bitstream.c, src/nal.c and the hashes of src/strategies/generic/nal-generic.c (BSD-3-Clause; Copyright (c) 2021,
// Tampere University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;

namespace SharpFF.Codec.Kvazaar;

/// <summary>A growing buffer of NAL units; the payload gets emulation prevention bytes as it is written.</summary>
internal sealed class BitStream
{
    private byte[] _data = new byte[4096];
    private int _length, _zeros, _bitCount;
    private uint _bits;

    public ReadOnlySpan<byte> Written => _data.AsSpan(0, _length);
    public long Bits => _length * 8L + _bitCount;
    public bool IsAligned => _bitCount == 0;

    public void Clear() => (_length, _zeros, _bitCount) = (0, 0, 0);

    /// <summary>Adds a byte that is not part of a payload (start codes, NAL headers).</summary>
    public void WriteRaw(byte value)
    {
        if (_length == _data.Length) Array.Resize(ref _data, _length * 2);
        _data[_length++] = value;
    }

    public void PutByte(uint value)
    {
        if (_zeros == 2 && value < 4)
        {
            WriteRaw(3);
            _zeros = 0;
        }
        _zeros = value == 0 ? _zeros + 1 : 0;
        WriteRaw((byte)value);
    }

    public void Put(uint value, int bits)
    {
        while (bits > 0)
        {
            int n = Math.Min(bits, 8 - _bitCount);
            bits -= n;
            _bits = _bits << n | value >> bits & (1u << n) - 1;
            _bitCount += n;
            if (_bitCount != 8) continue;
            _bitCount = 0;
            PutByte(_bits & 0xff);
        }
    }

    public void Put(bool value) => Put(value ? 1u : 0, 1);

    public void PutUe(uint value)
    {
        int log2 = BitOperations.Log2(value + 1);
        Put(value + 1, log2 * 2 + 1);
    }

    public void PutSe(int value) => PutUe((uint)(value <= 0 ? -value << 1 : (value << 1) - 1));

    public void TrailingBits()
    {
        Put(1, 1);
        AlignZero();
    }

    public void AlignZero()
    {
        if (_bitCount != 0) Put(0, 8 - _bitCount);
    }

    /// <summary>Appends another stream, with its unfinished byte, and empties it.</summary>
    public void Move(BitStream source)
    {
        if (_length + source._length > _data.Length) Array.Resize(ref _data, Math.Max(_length + source._length, _length * 2));
        source.Written.CopyTo(_data.AsSpan(_length));
        _length += source._length;
        (_bits, _bitCount, _zeros) = (source._bits, source._bitCount, source._zeros);
        source.Clear();
    }

    public void StartNal(NalType type, int temporalId, bool longStartCode)
    {
        if (longStartCode) WriteRaw(0);
        WriteRaw(0);
        WriteRaw(0);
        WriteRaw(1);
        WriteRaw((byte)((int)type << 1));
        WriteRaw((byte)(temporalId + 1 & 7));
    }
}

internal enum NalType : byte
{
    TrailN = 0, TrailR = 1, TsaN = 2, TsaR = 3, StsaN = 4, StsaR = 5, RadlN = 6, RadlR = 7, RaslN = 8, RaslR = 9,
    BlaWLp = 16, BlaWRadl = 17, BlaNLp = 18, IdrWRadl = 19, IdrNLp = 20, Cra = 21,
    Vps = 32, Sps = 33, Pps = 34, AccessUnitDelimiter = 35, PrefixSei = 39, SuffixSei = 40,
}
