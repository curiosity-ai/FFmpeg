// Port of libavcodec/ulti.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>IBM Ultimotion: blocks of 8x8 pixels in four parts of 4x4, most of them with four shades in some direction.</summary>
internal sealed class UltiDecoder : KeptFrameDecoder
{
    /// <summary>Bytes from 0x70 to 0x77 are commands.</summary>
    private const int SetModifier = 0x70, OneChromaPerPart = 0x71, ToggleChromaMode = 0x72, EndOfPicture = 0x73, SkipBlocks = 0x74;
    /// <summary>The angle that means four squares.</summary>
    private const int Squares = 16;

    private static ReadOnlySpan<byte> Lumas =>
    [
        0x10, 0x13, 0x17, 0x1A, 0x1E, 0x21, 0x25, 0x28, 0x2C, 0x2F, 0x33, 0x36, 0x3A, 0x3D, 0x41, 0x44,
        0x48, 0x4B, 0x4F, 0x52, 0x56, 0x59, 0x5C, 0x60, 0x63, 0x67, 0x6A, 0x6E, 0x71, 0x75, 0x78, 0x7C,
        0x7F, 0x83, 0x86, 0x8A, 0x8D, 0x91, 0x94, 0x98, 0x9B, 0x9F, 0xA2, 0xA5, 0xA9, 0xAC, 0xB0, 0xB3,
        0xB7, 0xBA, 0xBE, 0xC1, 0xC5, 0xC8, 0xCC, 0xCF, 0xD3, 0xD6, 0xDA, 0xDD, 0xE1, 0xE4, 0xE8, 0xEB,
    ];
    private static ReadOnlySpan<byte> Chromas => [0x60, 0x67, 0x6D, 0x73, 0x7A, 0x80, 0x86, 0x8D, 0x93, 0x99, 0xA0, 0xA6, 0xAC, 0xB3, 0xB9, 0xC0];

    /// <summary>ulti_grad: which of the four shades each of the 16 pixels has; for the angles 0 to 7 and for <see cref="Squares"/>.</summary>
    private static ReadOnlySpan<byte> Gradients =>
    [
        0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3,
        1, 2, 3, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 0, 1, 2,
        1, 2, 3, 3, 1, 2, 2, 3, 0, 1, 1, 2, 0, 0, 1, 2,
        2, 3, 3, 3, 1, 2, 2, 3, 0, 1, 1, 2, 0, 0, 0, 1,
        3, 3, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1, 0, 0, 0, 0,
        3, 3, 3, 2, 3, 2, 2, 1, 2, 1, 1, 0, 1, 0, 0, 0,
        3, 3, 2, 2, 3, 2, 1, 1, 2, 2, 1, 0, 1, 1, 0, 0,
        3, 3, 2, 1, 3, 2, 1, 0, 3, 2, 1, 0, 2, 1, 0, 0,
        0, 0, 1, 1, 0, 0, 1, 1, 2, 2, 3, 3, 2, 2, 3, 3,
    ];

    /// <summary>The gradients of all angles. The angles from 8 to 15 have the shades in the opposite order.</summary>
    private static readonly byte[] s_gradients = CreateGradients();
    /// <summary>The four luma samples of every entry of the code book.</summary>
    private static readonly uint[] s_codebook = CreateCodebook();

    private readonly int _blocks;

    public UltiDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        _blocks = Par.Width / 8 * (Par.Height / 8);
        if (_blocks == 0) throw SharpFFException.InvalidData("no blocks");
        Par.PixelFormat = PixelFormat.Yuv410p;
    }

    private static byte[] CreateGradients()
    {
        var t = new byte[17 * 16];
        Gradients[..128].CopyTo(t);
        for (int i = 0; i < 128; i++) t[128 + i] = (byte)(3 - t[i]);
        Gradients[128..].CopyTo(t.AsSpan(Squares * 16));
        return t;
    }

    private static uint[] CreateCodebook()
    {
        var t = new uint[4096];
        for (int i = 0; i < t.Length; i++)
        {
            var c = UltiTables.Codebook.Slice(4 * i, 4);
            t[i] = Shades(c[0], c[1], c[2], c[3]);
        }
        return t;
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        Reget();
        DecodeBlocks(new(pkt.Data));
        OutputKept(pkt);
    }

    /// <summary>The bytes of the packet; behind it come zeros.</summary>
    private ref struct Input(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly int Left => _data.Length - _position;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Byte() => (uint)_position < (uint)_data.Length ? _data[_position++] : 0u;

        /// <summary>A big-endian number, or 0 if some of its bytes are missing.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Number(int bytes)
        {
            if (Left < bytes)
            {
                _position = _data.Length;
                return 0;
            }
            uint v = 0;
            foreach (byte b in _data.Slice(_position, bytes)) v = v << 8 | b;
            _position += bytes;
            return v;
        }
    }

    private void DecodeBlocks(Input input)
    {
        int width = Par.Width, height = Par.Height, x = 0, y = 0;
        bool sixBitLuma = false, chromaPerPart = false, chromaPerPartOnce = false;
        for (int blocks = 0; blocks < _blocks && y < height;)
        {
            if (input.Left < 1) throw Insufficient();
            int code = (int)input.Byte();
            switch (code)
            {
                case SetModifier: sixBitLuma = input.Byte() != 0; continue;
                case OneChromaPerPart: chromaPerPartOnce = true; continue;
                case ToggleChromaMode: chromaPerPart = !chromaPerPart; continue;
                case EndOfPicture: return;
                case SkipBlocks:
                    int skip = (int)input.Byte();
                    if (blocks + skip >= _blocks) continue;
                    blocks += skip;
                    for (x += skip * 8; x >= width; x -= width) y += 8;
                    continue;
                case > SkipBlocks and < 0x78: continue;
            }
            if (code != 0) DecodeBlock(ref input, code, x, y, sixBitLuma, chromaPerPart | chromaPerPartOnce);
            chromaPerPartOnce = false;
            blocks++;
            x += 8;
            if (x >= width) (x, y) = (0, y + 8);
        }
    }

    private static SharpFFException Insufficient() => SharpFFException.InvalidData("Insufficient data");

    /// <summary>Two bits for each part say how it is coded, 0 is for unchanged ones.</summary>
    private void DecodeBlock(ref Input input, int code, int x, int y, bool sixBitLuma, bool chromaPerPart)
    {
        var luma = Kept.Data(0);
        Span<byte> cr = Kept.Data(1), cb = Kept.Data(2);
        int stride = Kept.Stride(0), crStride = Kept.Stride(1), cbStride = Kept.Stride(2);
        uint chroma = chromaPerPart ? 0 : input.Byte();
        ReadOnlySpan<byte> lumas = Lumas, chromas = Chromas;
        for (int part = 0; part < 4; part++)
        {
            int kind = code >> 6 - 2 * part & 3;
            if (kind == 0) continue;
            if (chromaPerPart) chroma = input.Byte();
            uint shades;
            int angle = 0;
            Vector128<byte> pixels;
            if (kind == 1)
            {
                // one shade or two that differ by one
                uint v = input.Byte(), first = v & 63;
                (shades, angle) = (v >> 6) switch
                {
                    0 => (lumas[(int)first] * 0x01010101u, 0),
                    1 => (Two(lumas, first), 2),
                    2 => (Two(lumas, first), 6),
                    _ => (Two(lumas, first), 12),
                };
                pixels = Gradient(shades, angle);
            }
            else if (kind == 2)
            {
                if (sixBitLuma) pixels = Gradient(Shades(input.Number(3)), Squares);
                else
                {
                    uint v = input.Number(2);
                    pixels = Gradient(s_codebook[v & 0xFFF], (int)(v >> 12));
                }
            }
            else if (sixBitLuma)
            {
                if (input.Left < 12) throw Insufficient();
                uint first = Shades(input.Number(3)), second = Shades(input.Number(3)), third = Shades(input.Number(3));
                pixels = Vector128.Create(first, second, third, Shades(input.Number(3))).AsByte();
            }
            else
            {
                if (input.Left < 4) throw Insufficient();
                uint v = input.Number(4);
                if ((v & 0x80000000) != 0) pixels = Gradient(Shades(v >> 22 & 63, v >> 16 & 63, v >> 8 & 63, v & 63), (int)(v >> 28 & 7));
                else
                    // two shades and a bit for every pixel
                    pixels = Vector128.ConditionalSelect(Games.PixelMasks.FromHighest(v >> 24 | v >> 8 & 0xFF00), Vector128.Create(lumas[(int)v & 63]), Vector128.Create(lumas[(int)(v >> 8) & 63]));
            }
            // The parts go round the block: down on the left, up on the right.
            int px = x + (part >> 1) * 4, py = y + (part is 1 or 2 ? 4 : 0);
            cr[px / 4 + py / 4 * crStride] = chromas[(int)(chroma >> 4)];
            cb[px / 4 + py / 4 * cbStride] = chromas[(int)chroma & 15];
            var dst = luma.Slice(py * stride + px, 3 * stride + 4);
            var rows = pixels.AsUInt32();
            BinaryPrimitives.WriteUInt32LittleEndian(dst, rows.ToScalar());
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(stride, 4), rows.GetElement(1));
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2 * stride, 4), rows.GetElement(2));
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(3 * stride, 4), rows.GetElement(3));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Two(ReadOnlySpan<byte> lumas, uint first) => lumas[(int)first] * 0x0101u | lumas[Math.Min((int)first + 1, 63)] * 0x01010000u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Shades(uint sixBits) => Shades(sixBits >> 18 & 63, sixBits >> 12 & 63, sixBits >> 6 & 63, sixBits & 63);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Shades(uint a, uint b, uint c, uint d)
    {
        var t = Lumas;
        return t[(int)a] | (uint)t[(int)b] << 8 | (uint)t[(int)c] << 16 | (uint)t[(int)d] << 24;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Gradient(uint shades, int angle) =>
        Vector128.ShuffleNative(Vector128.CreateScalar(shades).AsByte(), Vector128.Create<byte>(s_gradients.AsSpan(angle * 16, 16)));
}
