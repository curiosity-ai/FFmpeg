// Port of libavcodec/bmvvideo.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>
/// Discworld II BMV video: a screen of 640x429 pixels with a palette. It consists of runs of bytes that come from another place of the
/// screen, from the packet, or repeat the last byte; from the top to the bottom or the other way.
/// </summary>
internal sealed class BmvVideoDecoder : GameVideoDecoder
{
    private const int Width = 640, Height = 429;
    /// <summary>BMVFlags of the first byte.</summary>
    private const int Intra = 3, Scroll = 4, HasPalette = 8, Command = 0x10, Audio = 0x20, Print = 0x80;
    /// <summary>The kinds of runs. They take turns; a bit of each code says whether to leave one out.</summary>
    private const int CopyRun = 1, NewRun = 2, FillRun = 3;

    /// <summary>The screen after a line for scrolling.</summary>
    private readonly byte[] _screen = new byte[Width * (Height + 1)];

    public BmvVideoDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = PixelFormat.Pal8;
        if (Par.Width != Width || Par.Height != Height) throw SharpFFException.InvalidData($"Invalid dimension {Par.Width}x{Par.Height}");
    }

    protected override bool DecodePicture(Packet pkt, Frame f)
    {
        var data = pkt.PaddedData;
        int type = data[0], start = 1, size = pkt.Size;
        if ((type & Audio) != 0)
        {
            int blobs = data[start++];
            if (size < blobs * 65 + 2) throw SharpFFException.InvalidData("Audio data doesn't fit in frame");
            start += blobs * 65;
        }
        if ((type & Command) != 0)
        {
            start += (type & Print) != 0 ? 8 : 10;
            if (start > size) throw SharpFFException.InvalidData("Command data doesn't fit in frame");
        }
        if ((type & HasPalette) != 0)
        {
            if (start > size - 768) throw SharpFFException.InvalidData("Palette data doesn't fit in frame");
            for (int i = 0; i < 256; i++, start += 3) BinaryPrimitives.WriteUInt32LittleEndian(Palette.AsSpan(4 * i), 0xFF000000 | (uint)(data[start] << 16 | data[start + 1] << 8 | data[start + 2]));
        }
        int offset = (type & Intra) == Intra ? -Width : 0;
        if ((type & Scroll) != 0)
        {
            if (start > size - 2) throw SharpFFException.InvalidData("Screen offset data doesn't fit in frame");
            offset = BinaryPrimitives.ReadInt16LittleEndian(data[start..]);
            start += 2;
        }
        Allocate(f);
        if (start >= size || !DecodeRuns(data[start..size], _screen, offset)) throw SharpFFException.InvalidData("Error decoding frame data");
        Palette.CopyTo(f.Data(1));
        for (int y = 0; y < Height; y++) _screen.AsSpan((y + 1) * Width, Width).CopyTo(f.Row(0, y));
        return true;
    }

    /// <summary>decode_bmv_frame. False: the data is damaged.</summary>
    private static bool DecodeRuns(ReadOnlySpan<byte> src, Span<byte> screen, int offset) =>
        offset is <= -Width or >= 0 ? DecodeRuns<Forward>(src, screen, offset) : DecodeRuns<Backward>(src, screen, offset);

    private interface IDirection
    {
        static abstract int Step { get; }
    }
    private readonly struct Forward : IDirection { public static int Step => 1; }
    private readonly struct Backward : IDirection { public static int Step => -1; }

    private static bool DecodeRuns<TDirection>(ReadOnlySpan<byte> src, Span<byte> screen, int offset) where TDirection : struct, IDirection
    {
        int step = TDirection.Step;
        bool forward = step > 0;
        // Positions in the screen include its extra line.
        int s = forward ? 0 : src.Length - 1, d = forward ? Width : screen.Length - 1, end = forward ? screen.Length : Width - 1;
        // Codes consist of nibbles, the last of which has one of its higher bits set. A byte can end with the start of the next code.
        uint waiting = 0;
        bool hasWaiting = false;
        for (int kind = 0; ;)
        {
            uint v = waiting;
            if (hasWaiting) hasWaiting = false;
            else
            {
                if ((uint)s >= (uint)src.Length) return false;
                v = src[s];
                s += step;
                waiting = v >> 4;
                v &= 15;
                hasWaiting = true;
            }
            if (v < 4)
            {
                // Two bits of each nibble but the last one, which has four.
                for (int shift = 2; ; shift += 2)
                {
                    uint nibble = waiting;
                    if (hasWaiting) hasWaiting = false;
                    else
                    {
                        if (shift > 24 || (uint)s >= (uint)src.Length) return false;
                        nibble = src[s];
                        s += step;
                        waiting = nibble >> 4;
                        nibble &= 15;
                        hasWaiting = true;
                    }
                    v |= nibble << shift;
                    if (nibble >= 4) break;
                }
            }
            kind += 1 + (int)(v & 1);
            if (kind > FillRun) kind -= FillRun;
            int length = (int)(v >> 1) - 1;
            if (length <= 0 || (forward ? end - d : d - end) < length) return false;
            // the lowest position of the run
            int to = forward ? d : d - length;
            if (kind == NewRun)
            {
                if (!forward) s -= length;
                if (s < 0 || src.Length - s < length) return false;
                ShortRuns.Copy(src.Slice(s, length), screen[to..]);
                if (forward) s += length;
            }
            else if (kind == FillRun) ShortRuns.Fill(screen.Slice(to, length), screen[d - step]);
            else
            {
                if (to < offset || to + offset < 0 || screen.Length - to < offset + length || screen.Length - to < length) return false;
                // Backwards, no byte is read that has been written.
                if (forward && offset < 0) BackCopy.Copy(screen, to, -offset, length);
                else if (offset != 0) ShortRuns.Copy(screen.Slice(to + offset, length), screen[to..]);
            }
            d += step * length;
            if (d == end) return true;
        }
    }
}
