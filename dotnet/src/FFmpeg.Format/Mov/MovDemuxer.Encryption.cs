// Port of the common encryption handling of libavformat/mov.c, libavutil/encryption_info.c and libavutil/aes_ctr.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Mov;

/// <summary>AVEncryptionInfo with 16 byte key id and iv.</summary>
internal sealed class EncryptionInfo
{
    public uint Scheme;
    public int CryptBlocks, SkipBlocks;
    public byte[] KeyId = new byte[16], Iv = new byte[16];
    /// <summary>Numbers of clear and protected bytes, in turn.</summary>
    public uint[] Subsamples = [];

    public EncryptionInfo Clone() => new() { Scheme = Scheme, CryptBlocks = CryptBlocks, SkipBlocks = SkipBlocks, KeyId = KeyId, Iv = Iv.AsSpan().ToArray(), Subsamples = Subsamples };

    /// <summary>av_encryption_info_add_side_data.</summary>
    public byte[] ToSideData()
    {
        var d = new byte[24 + 32 + Subsamples.Length * 4];
        ReadOnlySpan<uint> head = [Scheme, (uint)CryptBlocks, (uint)SkipBlocks, 16, 16, (uint)Subsamples.Length / 2];
        for (int i = 0; i < head.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4 * i), head[i]);
        KeyId.CopyTo(d, 24);
        Iv.CopyTo(d, 40);
        for (int i = 0; i < Subsamples.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(56 + 4 * i), Subsamples[i]);
        return d;
    }
}

/// <summary>MOVEncryptionIndex.</summary>
internal sealed class EncryptionIndex
{
    /// <summary>One entry per sample; null for samples that use the defaults of the track.</summary>
    public List<EncryptionInfo?> Samples = [];
    public byte[] Sizes = [];
    public byte DefaultSize;
    public uint SampleCount;
    public List<long> Offsets = [];
}

/// <summary>av_aes_ctr: 128 bit key, 64 bit counter in the second half of the block.</summary>
internal sealed class AesCtr(byte[] key) : IDisposable
{
    private readonly Aes _aes = CreateAes(key);
    private readonly byte[] _counter = new byte[16], _counters = new byte[4096], _stream = new byte[4096];
    private int _pos, _end;

    public static Aes CreateAes(byte[] key)
    {
        var a = Aes.Create();
        a.Key = key;
        return a;
    }

    public ReadOnlySpan<byte> Iv => _counter.AsSpan(0, 8);

    public void SetIv(ReadOnlySpan<byte> iv)
    {
        _counter.AsSpan().Clear();
        iv.CopyTo(_counter);
        _pos = _end = 0;
    }

    /// <summary>av_aes_ctr_increment_iv.</summary>
    public void NextIv()
    {
        BinaryPrimitives.WriteUInt64BigEndian(_counter, BinaryPrimitives.ReadUInt64BigEndian(_counter) + 1);
        _counter.AsSpan(8).Clear();
        _pos = _end = 0;
    }

    public void Crypt(Span<byte> d)
    {
        while (!d.IsEmpty)
        {
            if (_pos == _end)
            {
                int blocks = Math.Min((d.Length + 15) / 16, _stream.Length / 16);
                ulong high = BinaryPrimitives.ReadUInt64LittleEndian(_counter), low = BinaryPrimitives.ReadUInt64BigEndian(_counter.AsSpan(8));
                for (int i = 0; i < blocks; i++)
                {
                    var c = _counters.AsSpan(16 * i, 16);
                    BinaryPrimitives.WriteUInt64LittleEndian(c, high);
                    BinaryPrimitives.WriteUInt64BigEndian(c[8..], low++);
                }
                BinaryPrimitives.WriteUInt64BigEndian(_counter.AsSpan(8), low);
                _end = _aes.EncryptEcb(_counters.AsSpan(0, blocks * 16), _stream, PaddingMode.None);
                _pos = 0;
            }
            int n = Math.Min(d.Length, _end - _pos);
            var s = _stream.AsSpan(_pos, n);
            int k = 0;
            for (; k <= n - Vector<byte>.Count; k += Vector<byte>.Count) (new Vector<byte>(d.Slice(k)) ^ new Vector<byte>(s.Slice(k))).CopyTo(d.Slice(k));
            for (; k < n; k++) d[k] ^= s[k];
            _pos += n;
            d = d[n..];
        }
    }

    public void Dispose() => _aes.Dispose();
}

internal sealed partial class MovDemuxer
{
    private const uint Cenc = 0x63656e63, Cens = 0x63656e73, Cbc1 = 0x63626331, Cbcs = 0x63626373;
    private byte[]? _defaultKey;
    private CodecOptions? _keys;

    private void InitEncryption()
    {
        if (Options.GetValueOrDefault("decryption_key") is { } k) _defaultKey = Hex(k);
        if (Options.GetValueOrDefault("decryption_keys") is { } d) _keys = OptionText.Dictionary(d);
    }

    private static byte[] Hex(string s)
    {
        try { return Convert.FromHexString(s); }
        catch (FormatException) { throw FFmpegException.InvalidArgument($"invalid key '{s}'"); }
    }

    public override void Dispose()
    {
        foreach (var st in Streams)
        {
            if (st.Tag is not MovTrack sc) continue;
            sc.Ctr?.Dispose();
            sc.Cbc?.Dispose();
        }
        base.Dispose();
    }

    private void ReadFrma(IOReader pb)
    {
        uint format = pb.ReadU32LE();
        if (CurrentStream is not { } st) return;
        var sc = Track(st);
        if (sc.Format != Bytes.Tag("encv") && sc.Format != Bytes.Tag("enca")) return;
        var id = FindCodecId(st, format);
        if (st.Par.CodecId != CodecId.None && st.Par.CodecId != id) return;
        st.Par.CodecId = id;
        sc.Format = format;
    }

    /// <summary>get_current_encryption_info: where the samples of the box that is being read belong.</summary>
    private bool CurrentEncryption(out MovTrack sc, out EncryptionIndex index)
    {
        (sc, index) = (null!, null!);
        if (HasFragStream)
        {
            ref var f = ref FragStream;
            if (FindTrack((uint)f.Id) is not { } st) return false;
            sc = Track(st);
            if (f.Encryption is null && sc.Encryption is null) return false;
            index = f.Encryption ??= new();
            return true;
        }
        if (Streams.Count < 1) return false;
        sc = Track(Streams[^1]);
        if (sc.EncryptionIndex is null && sc.Encryption is null) return false;
        index = sc.EncryptionIndex ??= new();
        return true;
    }

    private static EncryptionInfo? ReadSampleEncryption(IOReader pb, MovTrack sc, bool subsamples)
    {
        if (sc.Encryption is null) throw FFmpegException.InvalidData("Missing schm or tenc");
        if (sc.IvSize == 0 && !subsamples) return null;
        var e = sc.Encryption.Clone();
        if (sc.IvSize != 0 && pb.ReadExact(e.Iv.AsSpan(0, sc.IvSize)) != sc.IvSize) throw FFmpegException.InvalidData("failed to read the initialization vector");
        if (subsamples)
        {
            int n = pb.ReadU16BE();
            var s = new uint[2 * n];
            for (int i = 0; i < n && !pb.Eof; i++) (s[2 * i], s[2 * i + 1]) = (pb.ReadU16BE(), pb.ReadU32BE());
            if (pb.Eof) throw FFmpegException.InvalidData("hit EOF while reading sub-sample encryption info");
            e.Subsamples = s;
        }
        return e;
    }

    private void ReadSenc(IOReader pb)
    {
        if (!CurrentEncryption(out var sc, out var index) || index.Samples.Count != 0) return;
        pb.ReadByte();
        bool subsamples = (pb.ReadU24BE() & 2) != 0;
        uint count = pb.ReadU32BE();
        ReadSamples(pb, sc, index, count, _ => subsamples);
    }

    private static void ReadSamples(IOReader pb, MovTrack sc, EncryptionIndex index, uint count, Func<int, bool> subsamples)
    {
        if (count >= int.MaxValue / 8) throw FFmpegException.InvalidData("too many encrypted samples");
        var list = new List<EncryptionInfo?>();
        for (int i = 0; i < count; i++)
        {
            bool sub = subsamples(i);
            if (sc.Encryption is not null && sc.IvSize == 0 && !sub)
            {   // nothing is stored for the samples
                if (list.Count >= 1 << 24) throw FFmpegException.InvalidData("too many encrypted samples");
                list.Add(null);
                continue;
            }
            list.Add(ReadSampleEncryption(pb, sc, sub));
            if (pb.Eof) throw FFmpegException.InvalidData("hit EOF while reading encryption info");
        }
        index.Samples = list;
    }

    /// <summary>mov_parse_auxiliary_info.</summary>
    private static void ReadAuxiliaryInfo(IOReader pb, MovTrack sc, EncryptionIndex index)
    {
        if (index.Samples.Count != 0) return;
        if (index.Offsets.Count != 1) throw FFmpegException.NotSupported("Multiple auxiliary info chunks");
        if (!pb.CanSeek) return; // only an error when an encrypted sample is used
        long back = pb.Position, at = index.Offsets[0];
        if (at < 0 || at > pb.Length) return;
        pb.Seek(at);
        try { ReadSamples(pb, sc, index, index.SampleCount, i => (index.DefaultSize != 0 ? index.DefaultSize : index.Sizes[i]) > sc.IvSize); }
        finally { pb.Seek(back); }
    }

    /// <summary>The optional type of saiz and saio boxes; false for boxes with another purpose.</summary>
    private static bool IsEncryptionInfo(IOReader pb, MovTrack sc)
    {
        if ((pb.ReadU24BE() & 1) == 0) return sc.Encryption is not null;
        uint type = pb.ReadU32BE(), param = pb.ReadU32BE();
        if (sc.Encryption is { } e) return type == e.Scheme && param == 0;
        if (type is Cenc or Cens or Cbc1 or Cbcs && param == 0) throw FFmpegException.InvalidData("encryption info without schm or tenc");
        return false;
    }

    private void ReadSaiz(IOReader pb)
    {
        if (!CurrentEncryption(out var sc, out var index) || index.Samples.Count != 0) return;
        if (index.SampleCount != 0) throw FFmpegException.InvalidData("Duplicate saiz atom");
        pb.ReadByte();
        if (!IsEncryptionInfo(pb, sc)) return;
        index.DefaultSize = pb.ReadByte();
        uint count = pb.ReadU32BE();
        if (index.DefaultSize == 0)
        {
            if (count == 0) throw FFmpegException.InvalidData("empty saiz");
            index.Sizes = ReadSize(pb, count);
        }
        index.SampleCount = count;
        if (index.Offsets.Count != 0) ReadAuxiliaryInfo(pb, sc, index);
    }

    private void ReadSaio(IOReader pb)
    {
        if (!CurrentEncryption(out var sc, out var index) || index.Samples.Count != 0) return;
        if (index.Offsets.Count != 0) throw FFmpegException.InvalidData("Duplicate saio atom");
        int version = pb.ReadByte();
        if (!IsEncryptionInfo(pb, sc)) return;
        uint count = pb.ReadU32BE();
        if (count >= int.MaxValue / 8) throw FFmpegException.InvalidData("too many offsets");
        var list = new List<long>();
        for (uint i = 0; i < count && !pb.Eof; i++) list.Add(unchecked((version == 0 ? pb.ReadU32BE() : (long)pb.ReadU64BE()) + (_fragCurrent >= 0 ? _fragBase : 0)));
        if (pb.Eof) throw FFmpegException.InvalidData("Hit EOF while reading saio");
        index.Offsets = list;
        if (index.SampleCount != 0) ReadAuxiliaryInfo(pb, sc, index);
    }

    /// <summary>mov_read_pssh: AV_PKT_DATA_ENCRYPTION_INIT_INFO of the last stream.</summary>
    private void ReadPssh(IOReader pb)
    {
        if (Streams.Count < 1) return;
        var side = Streams[^1].Par.SideData;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        var system = ReadSize(pb, 16);
        uint keys = 0;
        byte[] ids = [];
        if (version > 0)
        {
            keys = pb.ReadU32BE();
            if (keys >= int.MaxValue / 16) throw FFmpegException.InvalidData("too many key ids");
            ids = ReadSize(pb, keys * 16);
            if (pb.Eof) throw FFmpegException.InvalidData("truncated pssh");
        }
        uint size = pb.ReadU32BE();
        if (size > int.MaxValue) throw FFmpegException.InvalidData("invalid pssh size");
        var data = ReadSize(pb, size);
        int old = side.FindIndex(static s => s.Type == (int)PacketSideDataType.EncryptionInitInfo);
        var before = old >= 0 ? side[old].Data : new byte[4];
        if (before.Length + 32L + ids.Length + data.Length > Array.MaxLength) throw FFmpegException.InvalidData("too much encryption info");
        var d = new byte[before.Length + 32 + ids.Length + data.Length];
        before.CopyTo(d, 0);
        BinaryPrimitives.WriteUInt32BigEndian(d, BinaryPrimitives.ReadUInt32BigEndian(d) + 1);
        var w = d.AsSpan(before.Length);
        BinaryPrimitives.WriteUInt32BigEndian(w, 16);
        BinaryPrimitives.WriteUInt32BigEndian(w[4..], keys);
        BinaryPrimitives.WriteUInt32BigEndian(w[8..], 16);
        BinaryPrimitives.WriteUInt32BigEndian(w[12..], size);
        system.CopyTo(w[16..]);
        ids.CopyTo(w[32..]);
        data.CopyTo(w[(32 + ids.Length)..]);
        if (old >= 0) side[old] = new((int)PacketSideDataType.EncryptionInitInfo, d);
        else side.Add(new((int)PacketSideDataType.EncryptionInitInfo, d));
    }

    private void ReadSchm(IOReader pb, MovAtom atom)
    {
        if (Streams.Count < 1) return;
        var sc = Track(Streams[^1]);
        if (sc.PseudoStreamId != 0) throw FFmpegException.NotSupported("schm boxes with multiple sample descriptions");
        if (atom.Size < 8) throw FFmpegException.InvalidData("invalid schm");
        pb.ReadU32BE();
        (sc.Encryption ??= new()).Scheme = pb.ReadU32BE();
    }

    private void ReadTenc(IOReader pb, MovAtom atom)
    {
        if (Streams.Count < 1) return;
        var sc = Track(Streams[^1]);
        if (sc.PseudoStreamId != 0) throw FFmpegException.NotSupported("tenc atom with multiple sample descriptions");
        var e = sc.Encryption ??= new();
        if (atom.Size < 24) throw FFmpegException.InvalidData("invalid tenc");
        int version = pb.ReadByte();
        pb.ReadU24BE();
        pb.ReadByte();
        int pattern = pb.ReadByte();
        sc.IsProtected = pb.ReadByte() != 0;
        int iv = pb.ReadByte();
        if (version > 0) (e.CryptBlocks, e.SkipBlocks) = (pattern >> 4, pattern & 15);
        if (iv is not (0 or 8 or 16)) throw FFmpegException.InvalidData("invalid per-sample IV size value");
        sc.IvSize = iv;
        e.KeyId = ReadSize(pb, 16);
        if (!sc.IsProtected || iv != 0) return;
        if (atom.Size < 25) throw FFmpegException.InvalidData("invalid tenc");
        int size = pb.ReadByte();
        if (size is not (8 or 16) || atom.Size < 25 + size || pb.ReadExact(e.Iv.AsSpan(0, size)) != size) throw FFmpegException.InvalidData("failed to read the default initialization vector");
    }

    /// <summary>The encryption index of the fragment a sample belongs to.</summary>
    private EncryptionIndex? FragmentEncryption(MovTrack sc, int sample, out int first, out bool clear)
    {
        (first, clear) = (0, false);
        // fragments are sorted by position, and so are their samples; those of a moof that was read again are not
        for (int n = _frags.Count, i = Math.Min(sc.EncryptionFragment, n - 1), k = 0; k < n; k++, i = i + 1 < n ? i + 1 : 0)
        {
            int s = FindFragStream(i, sc.Id);
            if (s < 0) continue;
            ref var f = ref _frags[i].Streams[s];
            if (f.IndexBase < 0 || sample < f.IndexBase || sample - f.IndexBase >= f.Samples) continue;
            (sc.EncryptionFragment, first, clear) = (i, f.IndexBase, f.StsdId != 1);
            return f.Encryption;
        }
        return null;
    }

    /// <summary>cenc_filter: decrypts the packet, or describes the encryption in its side data.</summary>
    private void FilterEncrypted(MovTrack sc, Packet pkt, int sample, bool shared)
    {
        if (sc.Encryption is null) return;
        int first = 0;
        var index = sc.EncryptionIndex;
        if (sample >= sc.StblIndexEntries)
        {
            index = FragmentEncryption(sc, sample, out first, out bool clear);
            if (clear) return;
        }
        EncryptionInfo? info = null;
        if (index is { Samples.Count: > 0 }) info = (uint)(sample - first) < (uint)index.Samples.Count ? index.Samples[sample - first] : throw FFmpegException.InvalidData("Incorrect number of samples in encryption info");
        else if (index is not null && (index.SampleCount != 0 || index.Offsets.Count != 0)) throw FFmpegException.InvalidData("incomplete auxiliary encryption info");
        if (info is null)
        {
            if (!sc.IsProtected) return;
            if (sc.IvSize != 0) throw FFmpegException.InvalidData("Missing encryption info");
            info = sc.Encryption;
        }
        if (_defaultKey is null && _keys is null)
        {
            pkt.SetSideData(PacketSideDataType.EncryptionInfo, info.ToSideData());
            return;
        }
        if (shared)
        {   // the packet waits in a queue for a second use, still encrypted
            using var t = new Packet();
            t.Ref(pkt);
            t.Data.CopyTo(pkt.Alloc(t.Size));
        }
        Decrypt(sc, info, pkt.Data);
    }

    private byte[] Key(EncryptionInfo e)
    {
        if (_defaultKey is { Length: not 16 }) throw FFmpegException.InvalidArgument("the decryption key needs 16 bytes");
        if (_keys is null) return _defaultKey!;
        if (_keys.GetValueOrDefault(Convert.ToHexStringLower(e.KeyId)) is not { } hex) return _defaultKey ?? throw FFmpegException.InvalidArgument("Unable to find the decryption key");
        return hex.Length == 32 ? Hex(hex) : throw FFmpegException.InvalidArgument("the decryption key needs 16 bytes");
    }

    private void Decrypt(MovTrack sc, EncryptionInfo e, Span<byte> d)
    {
        bool pattern = e.CryptBlocks != 0 || e.SkipBlocks != 0, ctr = e.Scheme is Cenc or Cens;
        if (e.Scheme is not (Cenc or Cens or Cbc1 or Cbcs) || pattern && e.Scheme is Cenc or Cbc1) throw FFmpegException.InvalidData("invalid encryption scheme");
        if (ctr) (sc.Ctr ??= new(Key(e))).SetIv(e.Iv);
        else sc.Cbc ??= AesCtr.CreateAes(Key(e));
        Span<byte> iv = stackalloc byte[16];
        e.Iv.CopyTo(iv);
        if (e.Subsamples.Length == 0)
        {
            if (ctr) sc.Ctr!.Crypt(d);
            else if (e.Scheme == Cbc1) Cbc(sc.Cbc!, d[..(d.Length & ~15)], iv);
            else CbcPattern(sc.Cbc!, e, d);
            return;
        }
        if (e.Scheme == Cens && !pattern) throw FFmpegException.InvalidData("pattern encryption is not present in 'cens' scheme");
        for (int i = 0; i < e.Subsamples.Length; i += 2)
        {
            uint clear = e.Subsamples[i], size = e.Subsamples[i + 1];
            if ((long)clear + size > d.Length) throw FFmpegException.InvalidData("subsample size exceeds the packet size left");
            var s = d.Slice((int)clear, (int)size);
            switch (e.Scheme)
            {
                case Cenc: sc.Ctr!.Crypt(s); break;
                case Cens:
                    int crypt = 16 * e.CryptBlocks, skip = 16 * e.SkipBlocks;
                    while (!s.IsEmpty && s.Length >= crypt)
                    {
                        sc.Ctr!.Crypt(s[..crypt]);
                        s = s[crypt..];
                        s = s[Math.Min(skip, s.Length)..];
                    }
                    break;
                case Cbc1:
                    if (size % 16 != 0) throw FFmpegException.InvalidData("subsample BytesOfProtectedData is not a multiple of 16");
                    Cbc(sc.Cbc!, s, iv);
                    break;
                default: CbcPattern(sc.Cbc!, e, s); break;
            }
            d = d[(int)(clear + size)..];
        }
        if (!d.IsEmpty) throw FFmpegException.InvalidData("leftover packet bytes after subsample processing");
    }

    private static void Cbc(Aes aes, Span<byte> d, Span<byte> iv)
    {
        if (d.IsEmpty) return;
        Span<byte> next = stackalloc byte[16];
        d[^16..].CopyTo(next);
        aes.DecryptCbc(d, iv, d, PaddingMode.None);
        next.CopyTo(iv);
    }

    /// <summary>cbcs_decrypt_range.</summary>
    private static void CbcPattern(Aes aes, EncryptionInfo e, Span<byte> d)
    {
        Span<byte> iv = stackalloc byte[16];
        e.Iv.CopyTo(iv);
        if (e.SkipBlocks == 0) Cbc(aes, d[..(d.Length & ~15)], iv);
        else if (e.CryptBlocks != 0)
            while (d.Length >= 16)
            {
                int n = 16 * Math.Min(e.CryptBlocks, d.Length / 16);
                Cbc(aes, d[..n], iv);
                d = d[n..];
                d = d[Math.Min(16 * e.SkipBlocks, d.Length)..];
            }
    }
}
