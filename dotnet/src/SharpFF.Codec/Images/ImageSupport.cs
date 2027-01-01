// Helpers for the image codecs: replacements for libavcodec/bytestream.h and parts of libavutil/imgutils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>GetByteContext: reads past the end return zeros.</summary>
internal ref struct ByteReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _d = data;
    public int Position;

    public readonly int Left { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _d.Length - Position; }
    public readonly ReadOnlySpan<byte> Rest => _d[Position..];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte U8()
    {
        int p = Position;
        if ((uint)p >= (uint)_d.Length) return 0;
        Position = p + 1;
        return _d[p];
    }

    private ReadOnlySpan<byte> Take(int n)
    {
        if (Left < n) { Position = _d.Length; return "\0\0\0\0\0\0\0\0"u8[..n]; }
        var s = _d.Slice(Position, n);
        Position += n;
        return s;
    }

    public ushort LE16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public ushort BE16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public uint LE24() { var s = Take(3); return (uint)(s[0] | s[1] << 8 | s[2] << 16); }
    public uint BE24() { var s = Take(3); return (uint)(s[2] | s[1] << 8 | s[0] << 16); }
    public uint LE32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public uint BE32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public ulong LE64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public ulong BE64() => BinaryPrimitives.ReadUInt64BigEndian(Take(8));
    /// <summary>bytestream2_seek: positions outside of the data move to its start or end.</summary>
    public void Seek(int position) => Position = Math.Clamp(position, 0, _d.Length);
    public void Skip(int n) => Position = Math.Min(Position + Math.Max(n, 0), _d.Length);

    /// <summary>bytestream2_get_buffer: copies what is available and returns the count.</summary>
    public int Copy(scoped Span<byte> dst)
    {
        int n = Math.Min(dst.Length, Left);
        _d.Slice(Position, n).CopyTo(dst);
        Position += n;
        return n;
    }
}

/// <summary>bytestream_put_*: overflow throws.</summary>
internal ref struct ByteWriter(Span<byte> data)
{
    private readonly Span<byte> _d = data;
    public int Position;

    public readonly Span<byte> Rest => _d[Position..];
    public readonly Span<byte> Written => _d[..Position];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void U8(int v) => _d[Position++] = (byte)v;
    public void LE16(int v) { BinaryPrimitives.WriteUInt16LittleEndian(_d[Position..], (ushort)v); Position += 2; }
    public void BE16(int v) { BinaryPrimitives.WriteUInt16BigEndian(_d[Position..], (ushort)v); Position += 2; }
    public void BE24(uint v) { U8((int)(v >> 16)); U8((int)(v >> 8)); U8((int)v); }
    public void LE24(uint v) { U8((int)v); U8((int)(v >> 8)); U8((int)(v >> 16)); }
    public void LE32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(_d[Position..], v); Position += 4; }
    public void BE32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(_d[Position..], v); Position += 4; }
    public void Write(scoped ReadOnlySpan<byte> s) { s.CopyTo(_d[Position..]); Position += s.Length; }
    public void Fill(byte v, int n) { _d.Slice(Position, n).Fill(v); Position += n; }
}

internal static class ImageUtil
{
    /// <summary>av_image_check_size with an unknown pixel format.</summary>
    public static bool SizeOk(long w, long h) =>
        w > 0 && h > 0 && w <= int.MaxValue && h <= int.MaxValue && 8 * w + 1024 < int.MaxValue && (8 * w + 1024) * (h + 128) < int.MaxValue;

    /// <summary>ff_set_dimensions.</summary>
    public static void SetDimensions(CodecParameters par, long w, long h)
    {
        bool ok = SizeOk(w, h);
        (par.Width, par.Height) = ok ? ((int)w, (int)h) : (0, 0);
        if (!ok) throw SharpFFException.InvalidData($"Picture size {w}x{h} is invalid");
    }

    /// <summary>ff_get_buffer: allocates the frame described by the decoder parameters and copies the picture properties.</summary>
    public static void GetBuffer(Frame f, CodecParameters par, PicturePool pool)
    {
        if ((long)(par.Width + 64) * PixelFormats.Get(par.PixelFormat).Comp[0].Step * par.Height > int.MaxValue - 65536)
            throw SharpFFException.InvalidData("picture too large");
        f.AllocVideo(par.PixelFormat, par.Width, par.Height, pool: pool);
        SetProps(f, par);
    }

    public static void SetProps(Frame f, CodecParameters par)
    {
        f.SampleAspectRatio = par.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (par.ColorRange, par.ColorPrimaries, par.ColorTransfer, par.ColorSpace, par.ChromaLocation);
    }

    public static void SetIntra(Frame f)
    {
        f.PictureType = PictureType.I;
        f.IsKey = true;
    }

    /// <summary>avpriv_set_systematic_pal2; false when the format has no systematic palette.</summary>
    public static bool SystematicPalette(Span<uint> pal, PixelFormat fmt)
    {
        for (int i = 0; i < 256; i++)
        {
            int r, g, b;
            switch (fmt)
            {
                case PixelFormat.Rgb8: (r, g, b) = ((i >> 5) * 36, (i >> 2 & 7) * 36, (i & 3) * 85); break;
                case PixelFormat.Bgr8: (b, g, r) = ((i >> 6) * 85, (i >> 3 & 7) * 36, (i & 7) * 36); break;
                case PixelFormat.Rgb4_byte: (r, g, b) = ((i >> 3) * 255, (i >> 1 & 3) * 85, (i & 1) * 255); break;
                case PixelFormat.Bgr4_byte: (b, g, r) = ((i >> 3) * 255, (i >> 1 & 3) * 85, (i & 1) * 255); break;
                case PixelFormat.Gray: r = g = b = i; break;
                default: return false;
            }
            pal[i] = (uint)(b + (g << 8) + (r << 16)) + 0xFF000000u;
        }
        return true;
    }

    public static void ReadPalette(ReadOnlySpan<byte> src, Span<uint> pal)
    {
        for (int i = 0; i < pal.Length; i++) pal[i] = BinaryPrimitives.ReadUInt32LittleEndian(src[(4 * i)..]);
    }

    public static void WritePalette(ReadOnlySpan<uint> pal, Span<byte> dst)
    {
        for (int i = 0; i < pal.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(dst[(4 * i)..], pal[i]);
    }

    public static void Swap16(ReadOnlySpan<byte> src, Span<byte> dst, int samples)
    {
        src = src[..(samples * 2)];
        dst = dst[..(samples * 2)];
        for (int i = 0; i + 1 < src.Length; i += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(i, 2), BinaryPrimitives.ReadUInt16BigEndian(src.Slice(i, 2)));
    }
}

/// <summary>Common base of the intra-only single picture decoders: one packet, one frame.</summary>
internal abstract class ImageDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    /// <summary>Fills the frame; returns false when the packet holds no picture.</summary>
    protected abstract bool DecodeImage(Packet pkt, Frame f);

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        var f = NewFrame();
        bool ok = false;
        try { ok = DecodeImage(pkt, f); }
        finally { if (!ok) Recycle(f); }
        if (!ok) return;
        SetTiming(f, pkt);
        if (f.PictureType == PictureType.None) SetIntraFlags(f);
        Output(f);
    }

    private static void SetIntraFlags(Frame f) => ImageUtil.SetIntra(f);
}
