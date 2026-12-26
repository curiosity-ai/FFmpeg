// Port of libavcodec/qdrw.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>Apple QuickDraw pictures: a list of drawing commands, of which the first bitmap is the picture. Its lines are packed with PackBits.</summary>
internal sealed class QuickDrawDecoder(CodecParameters par, CodecOptions options) : PictureDecoder(par, options)
{
    private enum Opcode { Clip = 1, PackBitsRect = 0x98, PackBitsRegion, DirectBitsRect, DirectBitsRegion, LongComment = 0xA1 }

    private const int MinHeader = 40, FileHeader = 512;

    /// <summary>A line of samples as they were packed.</summary>
    private byte[] _line = [];

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        ReadOnlySpan<byte> data = packet.Data;
        if (data.Length >= FileHeader + MinHeader && VersionOf(data[FileHeader..]) != 0) data = data[FileHeader..];
        if (data.Length < MinHeader) throw SharpFFException.InvalidData($"Frame is too small {data.Length}");
        int version = VersionOf(data);
        var r = new ByteReader(data);
        r.Skip(6);
        int height = r.BE16(), width = r.BE16();
        ImageUtil.SetDimensions(Par, width, height);
        if (version != 2) throw SharpFFException.NotSupported(version == 1 ? "QuickDraw version 1" : "QuickDraw version unknown");
        r.Skip(4 + 26);
        while (r.Left >= 4)
        {
            var opcode = (Opcode)r.BE16();
            switch (opcode)
            {
                case Opcode.Clip:
                    r.Skip(10);
                    break;
                case Opcode.PackBitsRect or Opcode.PackBitsRegion:
                    DecodePackBits(ref r, frame, opcode == Opcode.PackBitsRegion);
                    return true;
                case Opcode.DirectBitsRect or Opcode.DirectBitsRegion:
                    DecodeDirectBits(ref r, frame, opcode == Opcode.DirectBitsRegion);
                    return true;
                case Opcode.LongComment:
                    r.Skip(2);
                    r.Skip(r.BE16());
                    break;
            }
        }
        throw SharpFFException.InvalidData("Frame contained no usable data");
    }

    /// <returns>1 or 2, or 0 if there is no picture</returns>
    private static int VersionOf(ReadOnlySpan<byte> data)
    {
        if (data.Length < MinHeader || BinaryPrimitives.ReadUInt16BigEndian(data[6..]) == 0 || BinaryPrimitives.ReadUInt16BigEndian(data[8..]) == 0) return 0;
        uint version = BinaryPrimitives.ReadUInt32BigEndian(data[10..]);
        return version >> 16 == 0x1101 ? 1 : version == 0x001102FF ? 2 : 0;
    }

    /// <summary>Pictures with a palette, except for some of 16 bits, whose palette is not used.</summary>
    private void DecodePackBits(ref ByteReader r, Frame frame, bool region)
    {
        bool sequential = (r.BE16() & 0x8000) != 0; // the colors of a pixmap are in order, and their numbers do not count
        r.Skip(28);
        int components = r.BE16(), bits = r.BE16();
        Par.PixelFormat = (components, bits) switch
        {
            (1, 8 or 4 or 2) => PixelFormat.Pal8,
            (3, 5) => PixelFormat.Rgb555le,
            _ => throw SharpFFException.InvalidData($"Invalid pixel format (bppcnt {components} bpp {bits}) in Packbit"),
        };
        r.Skip(18);
        int colors = r.BE16() + 1;
        if (colors > 256) throw SharpFFException.InvalidData($"Error color count - {colors - 1}");
        if (r.Left < colors * 8) throw SharpFFException.InvalidData($"Palette is too small {r.Left}");
        ImageUtil.GetBuffer(frame, Par, Pictures);
        for (int i = 0; i < colors; i++)
        {
            int index = r.BE16();
            uint red = r.BE16(), green = r.BE16(), blue = r.BE16(); // the upper byte of each counts
            if (index > 255 && !sequential) continue;
            if (Par.PixelFormat != PixelFormat.Pal8) throw SharpFFException.InvalidData("Palette for direct colors");
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Row(1, 0, 1024)[(4 * (sequential ? i : index))..], 0xFF000000 | red >> 8 << 16 | green & 0xFF00 | blue >> 8);
        }
        r.Skip(region ? 18 + 10 : 18);
        if (Par.PixelFormat == PixelFormat.Rgb555le) Decode16Bit(ref r, frame);
        else if (bits == 8) DecodeComponents(ref r, frame, 1);
        else DecodeSmallPixels(ref r, frame, bits);
    }

    private void DecodeDirectBits(ref ByteReader r, Frame frame, bool region)
    {
        r.Skip(4);
        if ((r.BE16() & 0x3FFF) <= 250) throw SharpFFException.NotSupported("Short rowbytes");
        r.Skip(4);
        int height = r.BE16(), width = r.BE16();
        r.Skip(2);
        ImageUtil.SetDimensions(Par, width, height);
        int packing = r.BE16();
        r.Skip(16);
        int components = r.BE16(), bits = r.BE16();
        Par.PixelFormat = (components, bits) switch
        {
            (3, 8) => PixelFormat.Rgb24,
            (3, 5) or (2, 8) => PixelFormat.Rgb555le,
            (4, 8) => PixelFormat.Argb,
            _ => throw SharpFFException.InvalidData($"Invalid pixel format (bppcnt {components} bpp {bits}) in Directbit"),
        };
        if (packing == 0) packing = components;
        if (packing is not (3 or 4)) throw SharpFFException.NotSupported($"Pack type {packing}");
        if (r.Left < 30) throw SharpFFException.InvalidData("No picture");
        ImageUtil.GetBuffer(frame, Par, Pictures);
        r.Skip(region ? 30 + 10 : 30);
        if (Par.PixelFormat == PixelFormat.Rgb555le) Decode16Bit(ref r, frame);
        else DecodeComponents(ref r, frame, components);
    }

    private static int ReadLineSize(ref ByteReader r, bool small = false)
    {
        int size = small ? r.U8() : r.BE16();
        return size <= r.Left ? size : throw SharpFFException.InvalidData("Line is too long");
    }

    /// <summary>Components of 8 bits; if there are several, each line has all of one after the other.</summary>
    private void DecodeComponents(ref ByteReader r, Frame frame, int components)
    {
        int width = Par.Width;
        for (int y = 0; y < Par.Height; y++)
        {
            int size = ReadLineSize(ref r);
            var row = frame.Row(0, y, width * components);
            if (components == 1)
            {
                UnpackBits(ref r, size, row, -1);
                continue;
            }
            var line = GetLine(width * components);
            UnpackBits(ref r, size, line, 1);
            for (int i = 0; i < components; i++)
            {
                var plane = line.Slice(i * width, width);
                for (int x = 0, to = i; x < plane.Length; x++, to += components) row[to] = plane[x];
            }
        }
    }

    /// <summary>Pixels of 2 or 4 bits.</summary>
    private void DecodeSmallPixels(ref ByteReader r, Frame frame, int bits)
    {
        int width = Par.Width, perByte = 8 / bits, mask = (1 << bits) - 1;
        for (int y = 0; y < Par.Height; y++)
        {
            int size = ReadLineSize(ref r, bits == 2 && width / 4 <= 200);
            var line = GetLine((width + perByte - 1) / perByte);
            UnpackBits(ref r, size, line, -1);
            var row = frame.Row(0, y, width);
            for (int x = 0; x < row.Length; x++) row[x] = (byte)(line[x / perByte] >> (perByte - 1 - x % perByte) * bits & mask);
        }
    }

    private Span<byte> GetLine(int size)
    {
        if (_line.Length != size) _line = new byte[size];
        else Array.Clear(_line);
        return _line;
    }

    /// <param name="restart">
    /// Where samples go that are too many for the line: behind the last component C goes on with the second pixel of the first one. -1 to drop them
    /// </param>
    private static void UnpackBits(ref ByteReader r, int size, Span<byte> line, int restart)
    {
        int at = 0;
        while (size > 0)
        {
            int code = r.U8(), count = code < 128 ? code + 1 : 257 - code;
            if (code < 128)
            {
                size -= 1 + count;
                if (count <= line.Length - at && count <= r.Left)
                {
                    r.Copy(line.Slice(at, count));
                    at += count;
                    continue;
                }
                for (int i = 0; i < count; i++) Put(line, ref at, r.U8(), restart);
                continue;
            }
            size -= 2;
            byte value = r.U8();
            if (count <= line.Length - at)
            {
                line.Slice(at, count).Fill(value);
                at += count;
            }
            else
                for (int i = 0; i < count; i++) Put(line, ref at, value, restart);
        }
    }

    private static void Put(Span<byte> line, ref int at, byte value, int restart)
    {
        if (at == line.Length)
        {
            if (restart < 0) return;
            at = restart;
        }
        line[at++] = value;
    }

    private void Decode16Bit(ref ByteReader r, Frame frame)
    {
        for (int y = 0; y < Par.Height; y++)
        {
            int size = ReadLineSize(ref r);
            var row = frame.Row(0, y, Par.Width * 2);
            while (size > 0)
            {
                int code = r.U8();
                bool run = code >= 128;
                int count = run ? 257 - code : code + 1, written = Math.Min(count, row.Length / 2);
                size -= run ? 3 : 1 + 2 * count;
                int value = run ? r.BE16() : 0;
                for (int i = 0; i < written; i++) BinaryPrimitives.WriteUInt16LittleEndian(row[(2 * i)..], run ? (ushort)value : r.BE16());
                if (!run) r.Skip(2 * (count - written));
                row = row[(2 * written)..];
            }
        }
    }
}
