// Ports of libavcodec/{parser,png_parser,mjpeg_parser,bmp_parser,pnm_parser,qoi_parser,gif_parser}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>ParseContext + ff_combine_frame, with the overread/state bookkeeping of C.</summary>
internal sealed class ParseContext
{
    public const int EndNotFound = -100;
    public byte[] Buffer = [];
    public int Index, Overread, OverreadIndex, FrameStartFound;
    private int _lastIndex;
    public uint State = uint.MaxValue;
    public ulong State64;

    private void Reserve(int size)
    {
        if (Buffer.Length < size) Array.Resize(ref Buffer, Math.Max(size, Buffer.Length + (Buffer.Length >> 1) + 4096));
    }

    public void MoveOverread()
    {
        if (Overread <= 0) return;
        Buffer.AsSpan(OverreadIndex, Overread).CopyTo(Buffer.AsSpan(Index));
        Index += Overread;
        OverreadIndex += Overread;
        Overread = 0;
    }

    /// <summary>False when no complete frame is available (all input has been consumed).</summary>
    public bool Combine(int next, ReadOnlySpan<byte> buf, out ReadOnlySpan<byte> frame)
    {
        frame = default;
        MoveOverread();
        if (next > buf.Length) return false;
        if (buf.IsEmpty && next == EndNotFound) next = 0;
        _lastIndex = Index;
        if (next == EndNotFound)
        {
            Reserve(checked(buf.Length + Index));
            buf.CopyTo(Buffer.AsSpan(Index));
            Index += buf.Length;
            return false;
        }
        int size = OverreadIndex = Index + next;
        if (size < 0) { Index = OverreadIndex = 0; return false; }
        if (Index != 0)
        {
            Reserve(Math.Max(size, Index));
            if (next > 0) buf[..next].CopyTo(Buffer.AsSpan(Index));
            Index = 0;
            frame = Buffer.AsSpan(0, size);
        }
        else frame = buf[..size];
        if (next < -8)
        {
            Overread += -8 - next;
            next = -8;
        }
        for (; next < 0; next++)
        {
            byte b = Buffer[_lastIndex + next];
            State = State << 8 | b;
            State64 = State64 << 8 | b;
            Overread++;
        }
        return true;
    }

    public void Reset()
    {
        Index = Overread = OverreadIndex = FrameStartFound = _lastIndex = 0;
        State = uint.MaxValue;
        State64 = 0;
    }
}

internal abstract class ImageParser : Parser
{
    protected readonly ParseContext Pc = new();

    public override void Reset() => Pc.Reset();

    /// <summary>ff_combine_frame + the common tail of the C parse functions.</summary>
    protected int Finish(int next, ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame) =>
        Pc.Combine(next, input, out frame) ? Math.Max(next == ParseContext.EndNotFound ? 0 : next, 0) : input.Length;
}

internal sealed class PngParser : ImageParser
{
    public override bool IgnoresCompleteFrames => true;
    private const ulong PngSig = 0x89504e470d0a1a0a, MngSig = 0x8a4d4e470d0a1a0a;
    private const uint Iend = 0x49454E44;
    private uint _chunkPos, _chunkLength, _remaining;

    public override void Reset() { base.Reset(); _chunkPos = _chunkLength = _remaining = 0; }

    public override int Parse(ReadOnlySpan<byte> buf, out ReadOnlySpan<byte> frame)
    {
        PictureType = PictureType.None;
        int next = ParseContext.EndNotFound, i = 0;
        uint size = (uint)buf.Length;
        bool flush = false;
        if (Pc.FrameStartFound == 0)
        {
            ulong st = Pc.State64;
            for (; i < buf.Length; i++)
            {
                st = st << 8 | buf[i];
                if (st is PngSig or MngSig) { i++; Pc.FrameStartFound = 1; break; }
            }
            Pc.State64 = st;
        }
        else if (_remaining != 0)
        {
            i = (int)Math.Min(_remaining, size);
            _remaining -= (uint)i;
            if (_remaining != 0) flush = true;
            else if (_chunkPos == uint.MaxValue) { next = i; flush = true; }
        }
        for (; !flush && Pc.FrameStartFound != 0 && i < buf.Length; i++)
        {
            Pc.State = Pc.State << 8 | buf[i];
            if (_chunkPos == 3)
            {
                _chunkLength = Pc.State;
                if (_chunkLength > 0x7fffffff)
                {
                    _chunkPos = 0;
                    Pc.FrameStartFound = 0;
                    break;
                }
                _chunkLength += 4;
            }
            else if (_chunkPos == 7)
            {
                if (_chunkLength >= size - (uint)i) _remaining = _chunkLength - size + (uint)i + 1;
                if (Pc.State == Iend)
                {
                    if (_remaining != 0) _chunkPos = uint.MaxValue;
                    else next = (int)(_chunkLength + (uint)i + 1);
                    break;
                }
                _chunkPos = 0;
                if (_remaining != 0) break;
                i += (int)_chunkLength;
                continue;
            }
            _chunkPos++;
        }
        int used = Finish(next, buf, out frame);
        if (!frame.IsEmpty) { _chunkPos = 0; Pc.FrameStartFound = 0; }
        return used;
    }
}

internal sealed class MjpegParser : ImageParser
{
    private int _size;

    public override void Reset() { base.Reset(); _size = 0; }

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        bool vop = Pc.FrameStartFound != 0;
        uint state = Pc.State;
        int i = 0;
        if (!vop)
            while (i < buf.Length)
            {
                state = state << 8 | buf[i];
                if (state is >= 0xFFC00000 and <= 0xFFFEFFFF)
                {
                    if (state is >= 0xFFD8FFC0 and <= 0xFFD8FFFF) { i++; vop = true; break; }
                    if (state is < 0xFFD00000 or > 0xFFD9FFFF) _size = (int)(state & 0xFFFF) - 1;
                }
                if (_size > 0) { Skip(buf, ref i); state = 0; } else i++;
            }
        if (vop)
        {
            if (buf.IsEmpty) return 0;
            while (i < buf.Length)
            {
                // entropy coded data: nothing can match before the next 0xFF
                if (_size <= 0 && (state & 0xFFFFFF) < 0xFF0000 && (byte)state != 0xFF && (state >> 8 & 0xFF) != 0xFF && buf[i] != 0xFF)
                {
                    int skip = buf[i..].IndexOf((byte)0xFF);
                    if (skip < 0) skip = buf.Length - i;
                    if (skip >= 4) { i += skip; state = 0; continue; }
                }
                state = state << 8 | buf[i];
                if (state is >= 0xFFC00000 and <= 0xFFFEFFFF)
                {
                    if (state is >= 0xFFD8FFC0 and <= 0xFFD8FFFF)
                    {
                        Pc.FrameStartFound = 0;
                        Pc.State = 0;
                        return i - 3;
                    }
                    if (state >> 16 == 0xFFD9 && (state & 0xFFFF) != 0xFFD8) state = 0xFFD900 | state & 0xFF;
                    else if (state is < 0xFFD00000 or > 0xFFD9FFFF) _size = (int)(state & 0xFFFF) - 1;
                }
                if (_size > 0) { Skip(buf, ref i); state = 0; } else i++;
            }
        }
        Pc.FrameStartFound = vop ? 1 : 0;
        Pc.State = state;
        return ParseContext.EndNotFound;
    }

    private void Skip(ReadOnlySpan<byte> buf, ref int i)
    {
        int n = Math.Min(buf.Length - i, _size);
        i += n;
        _size -= n;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame) => Finish(FindFrameEnd(input), input, out frame);
}

internal sealed class BmpParser : ImageParser
{
    public override bool IgnoresCompleteFrames => true;
    private uint _fsize, _remaining;

    public override void Reset() { base.Reset(); _fsize = _remaining = 0; }

    public override int Parse(ReadOnlySpan<byte> buf, out ReadOnlySpan<byte> frame)
    {
        ulong state = Pc.State64;
        int next = ParseContext.EndNotFound, i = 0;
        while (true)
        {
            bool restart = false;
            if (Pc.FrameStartFound <= 2 + 4 + 4)
            {
                for (; i < buf.Length; i++)
                {
                    state = state << 8 | buf[i];
                    if (Pc.FrameStartFound == 0)
                    {
                        if (state >> 48 == ('B' << 8 | 'M'))
                        {
                            _fsize = BinaryPrimitives.ReverseEndianness((uint)(state >> 16));
                            if (_fsize > 17) Pc.FrameStartFound = 1;
                        }
                    }
                    else if (Pc.FrameStartFound == 2 + 4 + 4)
                    {
                        uint ihsize = BinaryPrimitives.ReverseEndianness((uint)state);
                        if (ihsize is < 12 or > 200) { Pc.FrameStartFound = 0; continue; }
                        Pc.FrameStartFound++;
                        _remaining = _fsize + (uint)i - 17;
                        if (Pc.Index + i > 17) { next = i - 17; state = 0; break; }
                        Pc.State64 = 0;
                        restart = true;
                        break;
                    }
                    else if (Pc.FrameStartFound != 0) Pc.FrameStartFound++;
                }
                if (restart) continue;
                Pc.State64 = state;
            }
            else if (_remaining != 0)
            {
                i = (int)Math.Min(_remaining, (uint)buf.Length);
                _remaining -= (uint)i;
                if (_remaining != 0) break;
                Pc.FrameStartFound = 0;
                continue;
            }
            break;
        }
        int used = Pc.Combine(next, buf, out frame) ? -1 : buf.Length;
        if (used >= 0) return used;
        Pc.FrameStartFound = next != ParseContext.EndNotFound && next < 0 ? Math.Max(Pc.FrameStartFound - i - 1, 0) : 0;
        return Math.Max(next == ParseContext.EndNotFound ? 0 : next, 0);
    }
}

internal sealed class QoiParser : ImageParser
{
    public override int Parse(ReadOnlySpan<byte> buf, out ReadOnlySpan<byte> frame)
    {
        PictureType = PictureType.None;
        ulong state = Pc.State64;
        int next = ParseContext.EndNotFound;
        Duration = 1;
        for (int i = 0; i < buf.Length; i++)
        {
            state = state << 8 | buf[i];
            if (state == 1) { next = i + 1; break; }
        }
        Pc.State64 = state;
        return Finish(next, buf, out frame);
    }
}

internal sealed class PnmParser(CodecId id) : ImageParser
{
    public override bool IgnoresCompleteFrames => true;
    private readonly CodecParameters _par = new() { CodecId = id };
    private int _remaining, _asciiScan;

    public override void Reset() { base.Reset(); _remaining = _asciiScan = 0; }

    public override int Parse(ReadOnlySpan<byte> buf, out ReadOnlySpan<byte> frame)
    {
        int next = ParseContext.EndNotFound, skip = 0;
        Pc.MoveOverread();
        if (_remaining != 0)
        {
            int inc = Math.Min(_remaining, buf.Length);
            skip += inc;
            _remaining -= inc;
            if (_remaining == 0) next = skip;
            return Finish(next, buf, out frame);
        }
        while (true)
        {
            bool buffered = Pc.Index != 0;
            ReadOnlySpan<byte> src = buffered ? Pc.Buffer.AsSpan(0, Pc.Index) : skip <= buf.Length - skip ? buf[skip..(buf.Length - skip)] : default;
            var h = new PnmHeader(src);
            if (!h.TryParse(_par))
            {
                if (h.Position < src.Length)
                {
                    if (buffered) { Pc.Index = 0; _asciiScan = 0; }
                    else skip += Math.Max(1, h.Position);
                    continue;
                }
            }
            else if (h.Type < 4)
            {
                int bs = h.Position, sync = bs;
                if (buffered) bs += _asciiScan;
                while (bs < src.Length)
                {
                    sync = bs;
                    int c = src[bs++];
                    if (c == '#')
                    {
                        int m = src[bs..].IndexOf((byte)'\n');
                        if (m < 0) break;
                        bs += m + 1;
                    }
                    else if (c == 'P')
                    {
                        next = bs + skip - 1;
                        _asciiScan = 0;
                        break;
                    }
                }
                if (next == ParseContext.EndNotFound) _asciiScan = sync - h.Position + skip;
            }
            else
            {
                next = h.Position + skip;
                long ret = BufferSize(_par);
                if (h.Half) ret >>= 1;
                if (ret >= 0 && next + ret <= int.MaxValue) next += (int)ret;
            }
            if (next != ParseContext.EndNotFound && buffered) next -= Pc.Index;
            if (next > buf.Length)
            {
                _remaining = next - buf.Length;
                next = ParseContext.EndNotFound;
            }
            return Finish(next, buf, out frame);
        }
    }

    private static long BufferSize(CodecParameters p)
    {
        try { return PixelFormats.GetBufferSize(p.PixelFormat, p.Width, p.Height); }
        catch (OverflowException) { return -1; }
    }
}

internal sealed class GifParser : ImageParser
{
    private enum S { None, Header, Extension, ExtensionBlock, Image, ImageBlock }
    private bool _foundSig, _foundStart, _foundEnd, _key;
    private int _index, _gctFlag, _gctSize, _blockSize, _etype, _delay;
    private S _state;

    public override void Reset()
    {
        base.Reset();
        _foundSig = _foundStart = _foundEnd = _key = false;
        _index = _gctFlag = _gctSize = _blockSize = _etype = _delay = 0;
        _state = S.None;
    }

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        for (int i = 0; i < buf.Length; i++)
        {
            byte b = buf[i];
            if (_state == S.None)
            {
                if (buf[i..].StartsWith("GIF87a"u8) || buf[i..].StartsWith("GIF89a"u8))
                {
                    _state = S.Header;
                    _foundSig = true;
                    _key = true;
                }
                else if (b == 0x21)
                {
                    _state = S.Extension;
                    _foundStart = true;
                    Pc.FrameStartFound = 1;
                }
                else if (b == 0x2c)
                {
                    if (_foundStart && _foundEnd && _foundSig)
                    {
                        _foundStart = true;
                        Pc.FrameStartFound = 1;
                        _foundEnd = false;
                        _index = _gctFlag = _gctSize = 0;
                        _state = S.Image;
                        return i;
                    }
                    _state = S.Image;
                }
                else if (b == 0x3b)
                {
                    _foundEnd = true;
                    _foundSig = false;
                }
                else _foundSig = false;
            }
            switch (_state)
            {
                case S.Header:
                    if (_index == 10) SetGct(b);
                    if (_index >= 12 + _gctFlag * _gctSize) { _state = S.None; _index = _gctFlag = _gctSize = 0; continue; }
                    _index++;
                    break;
                case S.Extension:
                    if (_foundStart && _foundEnd && _foundSig)
                    {
                        _foundStart = _foundEnd = false;
                        Pc.FrameStartFound = 0;
                        _index = _gctFlag = _gctSize = 0;
                        _state = S.None;
                        return i;
                    }
                    if (_index == 1) _etype = b;
                    if (_index >= 2) { _blockSize = b; _index = 0; _state = S.ExtensionBlock; continue; }
                    _index++;
                    break;
                case S.ImageBlock:
                    if (_index == 0) _blockSize = b;
                    if (_index >= _blockSize)
                    {
                        _index = 0;
                        if (_blockSize == 0) { _state = S.None; _foundEnd = true; }
                        continue;
                    }
                    _index++;
                    break;
                case S.ExtensionBlock:
                    if (_etype == 0xf9)
                    {
                        if (_index == 0) _delay = 0;
                        if (_index is 1 or 2) _delay |= b << (8 * (_index - 1));
                    }
                    if (_index >= _blockSize)
                    {
                        _blockSize = b;
                        _index = 0;
                        if (_blockSize == 0) _state = S.None;
                        continue;
                    }
                    _index++;
                    break;
                case S.Image:
                    if (_index == 9) SetGct(b);
                    if (_index >= 10 + _gctFlag * _gctSize) { _state = S.ImageBlock; _index = _gctFlag = _gctSize = 0; continue; }
                    _index++;
                    break;
            }
        }
        return ParseContext.EndNotFound;
    }

    private void SetGct(byte b)
    {
        _gctFlag = b >> 7;
        _gctSize = 3 * (1 << ((b & 7) + 1));
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int next = FindFrameEnd(input);
        int used = Finish(next, input, out frame);
        if (!frame.IsEmpty) SetProps();
        return used;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame) => SetProps();

    private void SetProps()
    {
        Duration = _delay != 0 ? _delay : 10;
        IsKey = _key;
        PictureType = _key ? PictureType.I : PictureType.P;
        _key = false;
    }
}

/// <summary>Port of libavcodec/webp_parser.c.</summary>
internal sealed class WebpParser : ImageParser
{
    private uint _size, _remaining;
    private int _found;

    public override void Reset() { base.Reset(); _size = _remaining = 0; _found = 0; }

    public override int Parse(ReadOnlySpan<byte> buf, out ReadOnlySpan<byte> frame)
    {
        PictureType = PictureType.None;
        ulong state = Pc.State64;
        int next = ParseContext.EndNotFound, i = 0;
        while (true)
        {
            bool restart = false;
            if (_found <= 8)
            {
                for (; i < buf.Length; i++)
                {
                    state = state << 8 | buf[i];
                    if (_found == 0)
                    {
                        if (state >> 32 == 0x52494646) // RIFF
                        {
                            _size = BinaryPrimitives.ReverseEndianness((uint)state);
                            if (_size is > 15 and <= uint.MaxValue - 10) { _found = 1; _size += 8; }
                        }
                    }
                    else if (_found == 8)
                    {
                        if (state >> 32 != 0x57454250) { _found = 0; continue; } // WEBP
                        _found++;
                        _remaining = _size + (uint)i - 15;
                        if (Pc.Index + i > 15) { next = i - 15; state = 0; }
                        else { Pc.State64 = 0; restart = true; }
                        break;
                    }
                    else _found++;
                }
                if (restart) continue;
                Pc.State64 = state;
            }
            else if (_remaining != 0)
            {
                i = (int)Math.Min(_remaining, (uint)buf.Length);
                _remaining -= (uint)i;
                if (_remaining == 0) { _found = 0; continue; }
            }
            break;
        }
        if (!Pc.Combine(next, buf, out frame)) return buf.Length;
        _found = next != ParseContext.EndNotFound && next < 0 ? Math.Max(_found - i - 1, 0) : 0;
        return next == ParseContext.EndNotFound ? 0 : Math.Max(next, 0);
    }
}
