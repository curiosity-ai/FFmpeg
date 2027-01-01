// Port of the reading part of libavformat/crypto.c (LGPL-2.1-or-later).
using System.Security.Cryptography;

namespace SharpFF.Format.Segmenting;

/// <summary>
/// AES-128 in CBC mode. Unlike CryptoStream it reads damaged files like C: an incomplete block at the end is ignored, and the last byte of the
/// last block is the number of bytes to drop, whatever it is.
/// </summary>
internal sealed class HlsCryptoReader : Stream
{
    private const int Block = 16;
    private readonly Stream _s;
    private readonly Aes _aes = Aes.Create();
    private readonly byte[] _iv = new byte[Block], _in = new byte[16384], _out = new byte[16384];
    private int _inEnd, _outPos, _outEnd;
    private bool _eof;

    /// <param name="offset">Of the first decrypted byte to return.</param>
    public HlsCryptoReader(Stream s, byte[] key, byte[] iv, long offset)
    {
        (_s, _aes.Key) = (s, key);
        iv.CopyTo(_iv, 0);
        if (offset >= Block)
        {
            s.Position = offset / Block * Block - Block;
            s.ReadAtLeast(_iv, Block, false);
        }
        if (offset % Block != 0) this.ReadAtLeast(new byte[offset % Block], (int)(offset % Block), false);
    }

    public override int Read(Span<byte> buffer)
    {
        if (_outPos == _outEnd && !Fill()) return 0;
        int n = Math.Min(buffer.Length, _outEnd - _outPos);
        _out.AsSpan(_outPos, n).CopyTo(buffer);
        _outPos += n;
        return n;
    }

    /// <summary>One block stays back until the end of the file is known.</summary>
    private bool Fill()
    {
        if (_eof) return false;
        while (_inEnd < _in.Length)
        {
            int n = _s.Read(_in, _inEnd, _in.Length - _inEnd);
            _eof = n <= 0;
            if (_eof) break;
            _inEnd += n;
        }
        int size = _inEnd / Block * Block - (_eof ? 0 : Block);
        (_outPos, _outEnd) = (0, size);
        if (size == 0) return false;
        _aes.DecryptCbc(_in.AsSpan(0, size), _iv, _out, PaddingMode.None);
        _in.AsSpan(size - Block, Block).CopyTo(_iv);
        _in.AsSpan(size, _inEnd - size).CopyTo(_in);
        _inEnd -= size;
        if (_eof) _outEnd -= Math.Min((int)_out[size - 1], Block);
        return _outEnd > 0;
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

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        _aes.Dispose();
        _s.Dispose();
    }
}
