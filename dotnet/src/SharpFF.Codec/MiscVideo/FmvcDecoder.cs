// Port of libavcodec/fmvc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>FM Screen Capture Codec: whole pictures or differences of blocks, packed like LZO or in a similar format.</summary>
internal sealed class FmvcDecoder : Games.GameVideoDecoder
{
    /// <summary>The usual size of the blocks, in words of 32 bits and lines.</summary>
    private const int BlockWidth = 84, BlockHeight = 112;
    /// <summary>The last blocks of a line or column are larger if fewer words or lines than these remain.</summary>
    private const int LeastWidth = 37, LeastHeight = 49;

    private readonly int _bytesPerPixel;
    /// <summary>Bytes in a line of the buffers.</summary>
    private readonly int _stride;
    private readonly int _columns, _rows, _lastWidth = BlockWidth, _lastHeight = BlockHeight;
    /// <summary>Which blocks the packet changes.</summary>
    private readonly bool[] _changed;
    /// <summary>The picture from the lowest line on, and the differences.</summary>
    private readonly byte[] _picture, _differences;

    public FmvcDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = Par.BitsPerCodedSample switch
        {
            16 => PixelFormat.Rgb555le,
            24 => PixelFormat.Bgr24,
            32 => PixelFormat.Bgra,
            _ => throw SharpFFException.InvalidData($"Unsupported bitdepth {Par.BitsPerCodedSample}"),
        };
        _bytesPerPixel = Par.BitsPerCodedSample / 8;
        int words = (Par.Width * Par.BitsPerCodedSample + 31) / 32;
        _stride = 4 * words;
        (_columns, _lastWidth) = Divide(words, BlockWidth, LeastWidth);
        (_rows, _lastHeight) = Divide(Par.Height, BlockHeight, LeastHeight);
        if (_columns * _rows == 0) throw SharpFFException.InvalidData("no blocks");
        _changed = new bool[_columns * _rows];
        _picture = new byte[Par.Width * Par.Height * 4];
        _differences = new byte[Par.Width * Par.Height * 4];
    }

    private static (int Count, int Last) Divide(int size, int block, int least)
    {
        var (count, rest) = Math.DivRem(size, block);
        return rest == 0 ? (count, block) : rest < least ? (count, block + rest) : (count + 1, rest);
    }

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.Data;
        if (data.Length < 8) throw SharpFFException.InvalidData("packet too small");
        bool key = Word(data, 2) != 0;
        int written = int.MaxValue;
        if (key)
        {
            if (Word(data, 6) > data.Length - 8) throw SharpFFException.InvalidData("data missing");
            var unpacker = new Unpacker(data[8..], _picture);
            unpacker.Unpack(Word(data, 4));
            written = unpacker.Written;
        }
        else DecodeDifferences(data);
        Allocate(f);
        (f.IsKey, f.PictureType) = (key, key ? PictureType.I : PictureType.P);
        int width = Par.Width * _bytesPerPixel;
        for (int y = 0; y < Par.Height; y++)
        {
            _picture.AsSpan(y * _stride, width).CopyTo(f.Row(0, Par.Height - 1 - y, width));
            if (written < y * _stride) break;
        }
        return true;
    }

    private static int Word(ReadOnlySpan<byte> data, int p) => BinaryPrimitives.ReadUInt16LittleEndian(data[p..]);

    private void DecodeDifferences(ReadOnlySpan<byte> data)
    {
        _changed.AsSpan().Clear();
        int blocks = Word(data, 4), type = Word(data, 6);
        if (blocks > _changed.Length) throw SharpFFException.InvalidData("too many blocks");
        var unpacker = new Unpacker(data[8..], _differences);
        for (; blocks > 0; blocks--)
        {
            int block = unpacker.ReadUInt16();
            if (block >= _changed.Length) throw SharpFFException.InvalidData("no such block");
            if (unpacker.ReadUInt16() > unpacker.Left) throw SharpFFException.InvalidData("data missing");
            int start = unpacker.Written;
            unpacker.Unpack(type);
            if (unpacker.Written - start != 4 * WidthOf(block % _columns) * HeightOf(block / _columns)) throw SharpFFException.InvalidData("block has the wrong size");
            _changed[block] = true;
        }
        ReadOnlySpan<byte> src = _differences;
        for (int block = 0; block < _changed.Length; block++)
        {
            if (!_changed[block]) continue;
            var (row, column) = Math.DivRem(block, _columns);
            int width = 4 * WidthOf(column), at = row * BlockHeight * _stride + column * BlockWidth * 4;
            for (int y = HeightOf(row); y > 0; y--, at += _stride, src = src[width..])
            {
                var line = _picture.AsSpan(at, width);
                TensorPrimitives.Xor(line, src[..width], line);
            }
        }
    }

    private int WidthOf(int column) => column == _columns - 1 ? _lastWidth : BlockWidth;
    private int HeightOf(int row) => row == _rows - 1 ? _lastHeight : BlockHeight;

    /// <summary>
    /// The two kinds of LZ77. Behind the input come zeros, what does not fit in the output is dropped, and copies from before its start take
    /// the start.
    /// </summary>
    private ref struct Unpacker(ReadOnlySpan<byte> input, Span<byte> output)
    {
        private readonly ReadOnlySpan<byte> _input = input;
        private readonly Span<byte> _output = output;
        /// <summary>Where writing has to stop.</summary>
        private int _end = output.Length;
        private int _read, _written;

        public readonly int Left => _input.Length - _read;
        public readonly int Written => _written;

        public void Unpack(int type)
        {
            switch (type)
            {
                case 1: Unpack1(); break;
                case 2: Unpack2(); break;
                default: throw SharpFFException.NotSupported($"Compression type {type}");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly int Peek() => (uint)_read < (uint)_input.Length ? _input[_read] : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ReadByte() => (uint)_read < (uint)_input.Length ? _input[_read++] : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int ReadUInt16()
        {
            if (Left < 2)
            {
                _read = _input.Length;
                return 0;
            }
            _read += 2;
            return BinaryPrimitives.ReadUInt16LittleEndian(_input[(_read - 2)..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SkipByte() => _read = Math.Min(_read + 1, _input.Length);

        /// <summary>Bytes from the input.</summary>
        /// <param name="count">How many.</param>
        /// <param name="words">So many times C copies four bytes at once, first of all: none of them, if they do not fit, and zeros, if some are missing.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Literals(int count, int words = 0)
        {
            if (count <= Left && count <= _end - _written)
            {
                ShortRuns.Copy(_input.Slice(_read, count), _output[_written..]);
                _read += count;
                _written += count;
            }
            else LiteralsAtEnd(count, words);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LiteralsAtEnd(int count, int words)
        {
            for (; count > 0; words--)
            {
                int unit = words > 0 ? 4 : 1;
                bool missing = Left < unit;
                if (_end - _written < unit) _end = _written;
                else
                {
                    if (missing) _output.Slice(_written, unit).Clear();
                    else _input.Slice(_read, unit).CopyTo(_output[_written..]);
                    _written += unit;
                }
                _read = missing ? _input.Length : _read + unit;
                count -= unit;
            }
        }

        /// <summary>Bytes that have been written before.</summary>
        /// <param name="from">Where they begin.</param>
        /// <param name="count">How many.</param>
        /// <param name="longCopy">C writes the first four bytes at once if the distance allows it; then none of them is written if they do not fit.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Copy(int from, int count, bool longCopy = false)
        {
            from = Math.Clamp(from, 0, _output.Length);
            int room = _end - _written;
            if (count > room)
            {
                if (longCopy && room < 4 && _written - from >= 4) room = _end = _written;
                count = Math.Min(count, _end - _written);
            }
            // A copy of itself changes nothing.
            if (from < _written && count > 0) BackCopy.Copy(_output, _written, _written - from, count);
            _written += count;
        }

        /// <summary>The rest of a length that does not fit in the bits of its code: every zero byte stands for 255.</summary>
        private int ReadLength()
        {
            int length = 0;
            if (Peek() == 0)
                do
                {
                    SkipByte();
                    length += 255;
                } while (Peek() == 0 && Left > 0);
            return length + ReadByte();
        }

        /// <summary>decode_type1.</summary>
        private void Unpack1()
        {
            int code = 0;
            while (Left > 0)
            {
                while (Left > 0)
                {
                    bool isCopy = ReadLiteralCount(ref code);
                    if (!isCopy)
                    {
                        // At least one byte is written.
                        int count = Math.Clamp(Left, 1, code);
                        Literals(count);
                        code -= count;
                        while (Left > 0)
                        {
                            code = ReadByte();
                            if (code >= 0x20) break;
                            Copy(_written - (code | 32 * ReadByte()) - 1, 3);
                            Literals(1);
                        }
                    }
                    if (code < 0x40) break;
                    Copy(_written - (code & 0x1F | 32 * ReadByte()) - 1, (code >> 5) + 1);
                }
                int length = code & 0x1F;
                if (length == 0) length = 31 + ReadLength();
                int from = _written - ReadByte();
                from = Math.Clamp(from - (ReadByte() << 8), 0, _output.Length);
                if (from == _written) break;
                Copy(from, length + 3, length >= 5);
            }
        }

        /// <summary>The next code. Without a copy it is the number of literals; many of them are written here.</summary>
        private bool ReadLiteralCount(ref int code)
        {
            while (Left > 0)
            {
                code = ReadByte();
                if (code != 0) return code >= 0x20;
                code = ReadByte();
                if (code < 0xF8)
                {
                    code += 32;
                    return false;
                }
                int count = code == 0xF8 ? 280 : 256 << code - 0xF8;
                count = Math.Min(count, Math.Max(Left + 7 & ~7, 8));
                Literals(count, count / 4);
            }
            return false;
        }

        /// <summary>decode_type2: LZO1X. The two lowest bits of most codes are the number of literals after a copy.</summary>
        private void Unpack2()
        {
            // Whether a run of literals can come next: at the start and after copies without literals.
            bool literalRun = false;
            int code = 0;
            if (Left <= 0) return;
            if (Peek() > 17)
            {
                int count = ReadByte() - 17;
                Literals(count);
                code = Peek();
                if (count >= 4) literalRun = code >= 0x10 || CopyFar(ref code);
            }
            else literalRun = true;
            do
            {
                while (Left > 0)
                {
                    if (literalRun)
                    {
                        literalRun = false;
                        code = Peek();
                        if (code < 0x10)
                        {
                            SkipByte();
                            if (code == 0) code = 15 + ReadLength();
                            Literals(code + 3, 1);
                            code = Peek();
                            if (code < 0x10)
                            {
                                literalRun = CopyFar(ref code);
                                continue;
                            }
                        }
                    }
                    if (code >= 0x40)
                    {
                        SkipByte();
                        Copy(_written - (code >> 2 & 7) - 1 - 8 * ReadByte(), (code >> 5) + 1);
                        literalRun = LiteralsAfterCopy(code & 3, ref code);
                        continue;
                    }
                    if (code < 0x20) break;
                    int length = code & 0x1F;
                    SkipByte();
                    if (length == 0) length = 31 + ReadLength();
                    int distance = ReadUInt16();
                    Copy(_written - (distance >> 2) - 1, length + 2, length >= 6);
                    literalRun = LiteralsAfterCopy(distance & 3, ref code);
                }
                SkipByte();
                if (code < 0x10)
                {
                    Copy(_written - (code >> 2) - 1 - 4 * ReadByte(), 2);
                    literalRun = LiteralsAfterCopy(code & 3, ref code);
                    continue;
                }
                int size = code & 7;
                if (size == 0) size = 7 + ReadLength();
                int back = ReadUInt16(), from = _written - 2048 * (code & 8) - (back >> 2);
                if (from == _written) break; // the end
                Copy(from - 0x4000, size + 2, size >= 6);
                literalRun = LiteralsAfterCopy(back & 3, ref code);
            } while (Left > 0);
        }

        private bool CopyFar(ref int code)
        {
            SkipByte();
            Copy(_written - (code >> 2) - 4 * ReadByte() - 2049, 3);
            return LiteralsAfterCopy(code & 3, ref code);
        }

        /// <summary>Returns whether there are none, so that a run of literals can follow; otherwise the next code is a copy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool LiteralsAfterCopy(int count, ref int code)
        {
            if (count == 0) return true;
            Literals(count);
            code = Peek();
            return false;
        }
    }
}
