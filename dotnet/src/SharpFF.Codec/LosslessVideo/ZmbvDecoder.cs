// Port of libavcodec/zmbv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>Zip Motion Blocks Video decoder (DOSBox captures).</summary>
public sealed class ZmbvDecoder : Decoder
{
    private const int KeyFrame = 1, DeltaPalette = 2;
    private const int Fmt8 = 4, Fmt15 = 5, Fmt16 = 6, Fmt32 = 8;

    private readonly byte[] _buf, _pal = new byte[768];
    private readonly PacketStream _input = new();
    private readonly Frame _prev = new();
    private ZLibStream? _inflate;
    private bool _gotKey, _hasPrev, _paletteDirty;
    private int _comp, _fmt, _bpp, _bw, _bh, _bx, _by;

    /// <summary>The zlib stream runs on from packet to packet; the end of a packet is a read of 0 bytes, after which reading may continue.</summary>
    private sealed class PacketStream : Stream
    {
        public Packet? Packet;
        public int Pos;

        public override int Read(Span<byte> buffer)
        {
            if (Packet is null) return 0;
            int n = Math.Min(buffer.Length, Packet.Data.Length - Pos);
            Packet.Data.Slice(Pos, n).CopyTo(buffer);
            Pos += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public ZmbvDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        int w = Par.Width, h = Par.Height;
        if (w <= 0 || h <= 0 || (w + 255L) * (h + 64L) > int.MaxValue / 4) throw SharpFFException.InvalidData("Internal buffer (decomp_size) too large");
        _buf = new byte[(w + 255) * 4 * (h + 64)];
    }

    protected override void ResetState()
    {
        _prev.Unref();
        _hasPrev = _gotKey = false;
    }

    protected override void Decode(Packet pkt)
    {
        var data = pkt.Data;
        int w = Par.Width, h = Par.Height, pos = 1;
        if (data.Length < 1) throw SharpFFException.InvalidData("zmbv: empty packet");
        int flags = data[0];
        bool key = (flags & KeyFrame) != 0;
        if (key)
        {
            _gotKey = false;
            if (data.Length < 7) throw SharpFFException.InvalidData("zmbv: packet too small");
            if (data[1] != 0 || data[2] != 1) throw SharpFFException.NotSupported($"Version {data[1]}.{data[2]}");
            (_comp, _fmt, _bw, _bh) = (data[3], data[4], data[5], data[6]);
            pos = 7;
            if (_bw == 0 || _bh == 0) throw SharpFFException.NotSupported($"Block size {_bw}x{_bh}");
            if (_comp > 1) throw SharpFFException.NotSupported($"Compression type {_comp}");
            (Par.PixelFormat, _bpp) = _fmt switch
            {
                Fmt8 => (PixelFormat.Pal8, 1),
                Fmt15 => (PixelFormat.Rgb555le, 2),
                Fmt16 => (PixelFormat.Rgb565le, 2),
                Fmt32 => (PixelFormat.Bgr0, 4),
                _ => throw SharpFFException.NotSupported($"Format {_fmt}"),
            };
            _inflate?.Dispose();
            _inflate = _comp == 1 ? new ZLibStream(_input, CompressionMode.Decompress, true) : null;
            (_bx, _by) = ((w + _bw - 1) / _bw, (h + _bh - 1) / _bh);
            _prev.Unref();
            _hasPrev = false;
            _gotKey = true;
        }
        if (!_gotKey) throw SharpFFException.InvalidData("Error! Got no format or no keyframe!");
        if (!key && !_hasPrev) throw SharpFFException.InvalidData("Missing reference frame.");
        int vectors = _bx * _by * 2 + 3 & ~3, expected = key ? w * h * _bpp : vectors;
        if (_fmt == Fmt8 && (flags & (DeltaPalette | KeyFrame)) != 0) expected += 768;

        int len = 0;
        if (_comp == 0)
        {
            len = data.Length - pos;
            if (_buf.Length < len) throw SharpFFException.InvalidData("Buffer too small");
            data[pos..].CopyTo(_buf);
        }
        else
        {
            (_input.Packet, _input.Pos) = (pkt, pos);
            try
            {
                for (int n; len < _buf.Length && (n = _inflate!.Read(_buf, len, _buf.Length - len)) > 0;) len += n;
            }
            catch (Exception e) when (e is InvalidDataException or IOException) { throw SharpFFException.InvalidData("inflate error: " + e.Message); }
            finally { _input.Packet = null; }
        }
        if (expected > len || key && expected < len) throw SharpFFException.InvalidData($"decompressed size {len} is incorrect, expected {expected}");

        var f = NewFrame();
        try
        {
            if ((flags & (KeyFrame | DeltaPalette)) == 0 && !_paletteDirty && len == expected && !_buf.AsSpan(0, _bx * _by * 2).ContainsAnyExcept((byte)0))
                f.Ref(_prev); // nothing moved
            else
            {
                f.AllocVideo(Par.PixelFormat, w, h, pool: Pictures);
                if (key)
                {
                    int src = 0;
                    if (_fmt == Fmt8)
                    {
                        _buf.AsSpan(0, 768).CopyTo(_pal);
                        src = 768;
                    }
                    for (int y = 0; y < h; y++) _buf.AsSpan(src + y * w * _bpp, w * _bpp).CopyTo(f.Row(0, y, w * _bpp));
                }
                else DecodeBlocks(f, _buf.AsSpan(0, len), flags);
                if (_fmt == Fmt8)
                    for (int i = 0; i < 256; i++)
                        BinaryPrimitives.WriteUInt32LittleEndian(f.Data(1)[(4 * i)..], 0xFF000000u | (uint)(_pal[3 * i] << 16 | _pal[3 * i + 1] << 8 | _pal[3 * i + 2]));
                _prev.Unref();
                _prev.Ref(f);
                _hasPrev = true;
                _paletteDirty = false;
            }
        }
        catch
        {
            Recycle(f);
            throw;
        }
        f.IsKey = key;
        f.PictureType = key ? PictureType.I : PictureType.P;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
            (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        f.SampleAspectRatio = Par.SampleAspectRatio;
        SetTiming(f, pkt);
        Output(f);
    }

    /// <summary>zmbv_decode_xor_*: motion compensated blocks with an optional difference; the vectors are in pixels.</summary>
    private void DecodeBlocks(Frame f, ReadOnlySpan<byte> src, int flags)
    {
        int w = Par.Width, h = Par.Height, bpp = _bpp, block = 0;
        if (_fmt == Fmt8 && (flags & DeltaPalette) != 0)
        {
            for (int i = 0; i < 768; i++) _pal[i] ^= src[i];
            src = src[768..];
            _paletteDirty = true;
        }
        if (src.Length < (_bx * _by * 2 + 3 & ~3)) throw SharpFFException.InvalidData("zmbv: vectors missing");
        var mv = src;
        src = src[(_bx * _by * 2 + 3 & ~3)..];
        for (int y = 0; y < h; y += _bh)
        {
            int bh = Math.Min(_bh, h - y);
            for (int x = 0; x < w; x += _bw, block += 2)
            {
                int bw = Math.Min(_bw, w - x);
                bool delta = (mv[block] & 1) != 0;
                int mx = x + ((sbyte)mv[block] >> 1), my = y + ((sbyte)mv[block + 1] >> 1);
                // pixels outside the picture are zero
                int from = Math.Clamp(-mx, 0, bw), to = Math.Clamp(w - mx, from, bw);
                if (delta && src.Length < bw * bh * bpp) throw SharpFFException.InvalidData("zmbv: block data missing");
                for (int j = 0; j < bh; j++)
                {
                    var dst = f.Row(0, y + j, w * bpp).Slice(x * bpp, bw * bpp);
                    if ((uint)(my + j) >= (uint)h) dst.Clear();
                    else
                    {
                        dst[..(from * bpp)].Clear();
                        dst[(to * bpp)..].Clear();
                        if (to > from) _prev.Row(0, my + j, w * bpp).Slice((mx + from) * bpp, (to - from) * bpp).CopyTo(dst[(from * bpp)..]);
                    }
                    if (!delta) continue;
                    Xor(dst, src);
                    src = src[dst.Length..];
                }
            }
        }
    }

    private static void Xor(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        int i = 0;
        src = src[..dst.Length];
        for (; i + 16 <= dst.Length; i += 16) (Vector128.Create(dst.Slice(i, 16)) ^ Vector128.Create(src.Slice(i, 16))).CopyTo(dst.Slice(i, 16));
        for (; i < dst.Length; i++) dst[i] ^= src[i];
    }
}
