// Port of libavformat/crypto.c (LGPL-2.1-or-later).
using System.Security.Cryptography;
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>The keys of "crypto:URL": AES-128-CBC with the padding of PKCS #7.</summary>
internal static class CryptoKeys
{
    public const int Block = 16;

    /// <summary>set_aes_arg for the key and the initialization vector.</summary>
    public static (byte[] Key, byte[] Iv) Take(UrlOptions? o, string use)
    {
        if (o is null) throw SharpFFException.InvalidArgument($"{use} key not set");
        byte[] key = o.Binary("key"), iv = o.Binary("iv"), d = o.Binary("decryption_key"), di = o.Binary("decryption_iv"), e = o.Binary("encryption_key"), ei = o.Binary("encryption_iv");
        if (use == "encryption") (d, di) = (e, ei);
        return (Pick(d, key, use + " key"), Pick(di, iv, use + " IV"));
    }

    private static byte[] Pick(byte[] own, byte[] common, string what)
    {
        var k = own.Length > 0 ? own : common;
        if (k.Length == 0) throw SharpFFException.InvalidArgument($"{what} not set");
        return k.Length == Block ? k : throw SharpFFException.InvalidArgument($"invalid {what} size ({k.Length} bytes, block size is {Block})");
    }
}

internal sealed class CryptoReader : UrlStream
{
    private const int Block = CryptoKeys.Block;
    private readonly Stream _s;
    private readonly Aes _aes = Aes.Create();
    private readonly byte[] _iv, _in = new byte[Block * 2049], _out = new byte[Block * 2049];
    private ICryptoTransform _cipher;
    private int _inEnd, _outPos, _outEnd;
    private bool _eof;

    public CryptoReader(string url, ProtocolLists lists, UrlOptions? options)
    {
        (var key, _iv) = CryptoKeys.Take(options, "decryption");
        _s = UrlProtocols.Open(url, false, lists, options, out _);
        (_aes.Key, _aes.Mode, _aes.Padding) = (key, CipherMode.CBC, PaddingMode.None);
        _cipher = _aes.CreateDecryptor(key, _iv);
    }

    public override bool CanSeek => _s.CanSeek;
    /// <summary>As in C the size of the encrypted file, with the padding.</summary>
    public override long Size => UrlProtocols.Size(_s);

    public override bool TrySeek(long pos)
    {
        long block = pos / Block;
        if (!UrlProtocols.Seek(_s, Math.Max(block - 1, 0) * Block)) return false;
        (_inEnd, _outPos, _outEnd, _eof) = (0, 0, 0, false);
        var iv = _iv;
        if (block > 0)
        {   // the block before is the initialization vector
            iv = new byte[Block];
            if (_s.ReadAtLeast(iv, Block, false) < Block) return _eof = true;
        }
        _cipher.Dispose();
        _cipher = _aes.CreateDecryptor(_aes.Key, iv);
        for (int skip = (int)(pos % Block); skip > 0;)
        {
            if (_outPos == _outEnd && !Fill()) break;
            int n = Math.Min(skip, _outEnd - _outPos);
            _outPos += n;
            skip -= n;
        }
        return true;
    }

    public override int Read(Span<byte> buffer)
    {
        if (_outPos == _outEnd && !Fill()) return 0;
        int n = Math.Min(buffer.Length, _outEnd - _outPos);
        _out.AsSpan(_outPos, n).CopyTo(buffer);
        _outPos += n;
        return n;
    }

    /// <summary>One block stays back until the end of the file is known, because it has the padding.</summary>
    private bool Fill()
    {
        if (_eof) return false;
        while (_inEnd < 2 * Block)
        {
            int n = _s.Read(_in, _inEnd, _in.Length - _inEnd);
            _eof = n <= 0;
            if (_eof) break;
            _inEnd += n;
        }
        int size = (_inEnd / Block - (_eof ? 0 : 1)) * Block;
        (_outPos, _outEnd) = (0, size);
        if (size == 0) return false;
        _cipher.TransformBlock(_in, 0, size, _out, 0);
        _in.AsSpan(size, _inEnd - size).CopyTo(_in);
        _inEnd -= size;
        if (_eof) _outEnd = Math.Max(_outEnd - _out[size - 1], 0);
        return _outEnd > 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        _cipher.Dispose();
        _aes.Dispose();
        _s.Dispose();
    }
}

internal sealed class CryptoWriter : UrlStream
{
    private const int Block = CryptoKeys.Block;
    private readonly Stream _s;
    private readonly Aes _aes = Aes.Create();
    private readonly ICryptoTransform _cipher;
    private readonly byte[] _in = new byte[Block * 2048], _out = new byte[Block * 2048];
    private int _n;

    public CryptoWriter(string url, ProtocolLists lists, UrlOptions? options)
    {
        var (key, iv) = CryptoKeys.Take(options, "encryption");
        _s = UrlProtocols.Open(url, true, lists, options, out _);
        (_aes.Mode, _aes.Padding) = (CipherMode.CBC, PaddingMode.None);
        _cipher = _aes.CreateEncryptor(key, iv);
    }

    public override bool CanRead => false;
    public override bool CanWrite => true;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int n = Math.Min(buffer.Length, _in.Length - _n);
            buffer[..n].CopyTo(_in.AsSpan(_n));
            _n += n;
            buffer = buffer[n..];
            if (_n == _in.Length) Encrypt();
        }
    }

    /// <summary>What is not a whole block waits for more.</summary>
    private void Encrypt()
    {
        int size = _n / Block * Block;
        if (size == 0) return;
        _cipher.TransformBlock(_in, 0, size, _out, 0);
        _s.Write(_out, 0, size);
        _in.AsSpan(size, _n - size).CopyTo(_in);
        _n -= size;
    }

    public override void Flush()
    {
        Encrypt();
        _s.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        Encrypt();
        int padding = Block - _n;
        _in.AsSpan(_n, padding).Fill((byte)padding);
        _n = Block;
        Encrypt();
        _cipher.Dispose();
        _aes.Dispose();
        _s.Dispose();
    }
}
