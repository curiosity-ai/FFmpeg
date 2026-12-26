// Port of libavcodec/dpx_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.Images;

/// <summary>Finds DPX files in a stream: by the file size in their header, and by the magic number of the next one.</summary>
internal sealed class DpxParser : Parser
{
    private const uint MagicBE = 0x53445058, MagicLE = 0x58504453; // "SDPX" and "XPDS"
    private const int SizeEnd = 17;       // bytes from the last one of the magic number to the last one of the file size
    private const int HeaderSize = 1664;  // of the file, generic and industry specific

    private readonly FrameCombiner _combiner = new();
    private uint _state;      // the last 4 bytes
    private bool _inFile, _bigEndian;
    private uint _index;      // bytes after the magic number, counted until the file size is known
    private uint _remaining;  // bytes of the file that come with the next inputs

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = FindEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end == int.MaxValue) return consumed;
        // C puts the bytes of the next file that were buffered already into its state again
        foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
        _inFile = false;
        return consumed;
    }

    /// <summary>The position after the file, negative in earlier input, or int.MaxValue.</summary>
    private int FindEnd(ReadOnlySpan<byte> input)
    {
        int notFound = input.IsEmpty ? 0 : int.MaxValue, i = 0;
        if (!_inFile) i = FindStart(input);
        else if (_remaining != 0)
        {
            i = (int)Math.Min(_remaining, (uint)input.Length);
            _remaining -= (uint)i;
            if (_remaining != 0) return notFound;
        }
        if (!_inFile) return notFound;
        for (; i < input.Length; i++)
        {
            _state = _state << 8 | input[i];
            _index++;
            if (_index == SizeEnd)
            {
                SkipFile(input.Length - i);
                break;
            }
            if (_index > SizeEnd && _state is MagicBE or MagicLE) return i - 3;
        }
        return notFound;
    }

    /// <summary>The position of the last byte of the magic number, which C counts as the first one after it.</summary>
    private int FindStart(ReadOnlySpan<byte> input)
    {
        for (int i = 0; i < input.Length; i++)
        {
            _state = _state << 8 | input[i];
            if (_state is not (MagicBE or MagicLE)) continue;
            (_inFile, _bigEndian, _index) = (true, _state == MagicBE, 0);
            return i;
        }
        return input.Length;
    }

    /// <summary>At the last byte of the file size: how much of the file is still to come. The input has <paramref name="left"/> bytes from there on.</summary>
    private void SkipFile(int left)
    {
        uint size = _bigEndian ? _state : BinaryPrimitives.ReverseEndianness(_state);
        if (size <= HeaderSize) _inFile = false;
        else if (size > (uint)(left + 19)) _remaining = size - (uint)left - 19;
    }

    public override void Reset()
    {
        _combiner.Reset();
        (_state, _inFile, _index, _remaining) = (0, false, 0, 0);
    }

    public override void Close() => _combiner.Release();
}
