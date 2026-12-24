// Port of libavformat/movenccenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Security.Cryptography;
using FFmpeg.Codec;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;

namespace FFmpeg.Format.Mov;

/// <summary>
/// The sample encryption state of one track (MOVMuxCencContext): cenc-aes-ctr, and cenc-aes-cbc ("cbcs").
/// </summary>
internal sealed class TrackEncryption : IDisposable
{
    private const int CtrIvSize = 8, CbcIvSize = 16;

    /// <summary>The auxiliary information of a fragment, or of the whole file.</summary>
    private sealed class Info
    {
        public byte[] Data = new byte[256], Sizes = new byte[64];
        public int Length, Start, Entries;

        public void Add(ReadOnlySpan<byte> d)
        {
            if (Length + d.Length > Data.Length) Array.Resize(ref Data, Math.Max(Length + d.Length, Data.Length * 2));
            d.CopyTo(Data.AsSpan(Length));
            Length += d.Length;
        }

        public void End(bool subsamples, int count, int ivSize)
        {
            if (subsamples)
            {
                if (Entries == Sizes.Length) Array.Resize(ref Sizes, Sizes.Length * 2);
                Sizes[Entries] = (byte)(Length - Start);
                BinaryPrimitives.WriteUInt16BigEndian(Data.AsSpan(Start + ivSize), (ushort)count);
            }
            Entries++;
        }
    }

    private readonly AesCtr? _ctr;
    private readonly Aes? _cbc;
    private readonly byte[] _iv = new byte[CbcIvSize];
    private readonly Info _info = new(), _total = new();
    private readonly bool _subsamples;
    private readonly int _infoIvSize;
    private byte[] _scratch = [];
    private int _count;
    private readonly Cbs.CencUnits? _units;
    /// <summary>cbcs of video encrypts one block of ten.</summary>
    private readonly int _skip;

    /// <summary>total_info_needed: the sample table of the whole file needs the information, too.</summary>
    public bool TotalNeeded;

    /// <summary>ff_mov_cenc_init.</summary>
    public TrackEncryption(bool cbc, byte[] key, byte[] iv, CodecParameters par, bool bitExact, bool totalNeeded)
    {
        var id = par.CodecId;
        bool video = id is CodecId.H264 or CodecId.Hevc or CodecId.Vvc or CodecId.Av1 or CodecId.Vp9;
        TotalNeeded = totalNeeded;
        // only a part of the slices is encrypted, so their headers are parsed
        if (id is CodecId.Av1 or CodecId.Vp9 || cbc && id is CodecId.H264 or CodecId.Hevc) _units = new(par, !cbc);
        else if (cbc && par.CodecType == MediaType.Video) throw FFmpegException.InvalidArgument($"no cbcs encryption of {CodecDescriptors.GetName(id)}");
        _skip = cbc && par.CodecType == MediaType.Video ? 144 : 0;
        if (cbc)
        {
            _cbc = AesCtr.CreateAes(key);
            _subsamples = true;
            if (iv.Length > 0) iv.CopyTo(_iv, 0);
            else if (!bitExact) RandomNumberGenerator.Fill(_iv);
            return;
        }
        _ctr = new(key);
        if (!bitExact) RandomNumberGenerator.Fill(_iv.AsSpan(0, CtrIvSize));
        _ctr.SetIv(_iv.AsSpan(0, CtrIvSize));
        _infoIvSize = CtrIvSize;
        _subsamples = video;
    }

    private void Add(ReadOnlySpan<byte> d)
    {
        _info.Add(d);
        if (TotalNeeded) _total.Add(d);
    }

    /// <summary>mov_cenc_start_packet.</summary>
    private void Start()
    {
        _info.Start = _info.Length;
        _total.Start = _total.Length;
        if (_ctr is not null) Add(_ctr.Iv);
        _count = 0;
        if (_subsamples) Add([0, 0]);
    }

    /// <summary>auxiliary_info_add_subsample. A long clear part takes several entries.</summary>
    private void Subsample(int clear, int encrypted)
    {
        for (; clear > ushort.MaxValue; clear -= ushort.MaxValue) AddSubsample(ushort.MaxValue, 0);
        AddSubsample(clear, encrypted);
    }

    private void AddSubsample(int clear, int encrypted)
    {
        if (!_subsamples) return;
        if (_info.Length - _info.Start + 6 > 255)
        {
            Reset();
            throw FFmpegException.InvalidData("A version 0 saiz entry can't exceed 255. Ensure the encoder is configured accordingly.");
        }
        Span<byte> d = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)clear);
        BinaryPrimitives.WriteInt32BigEndian(d[2..], encrypted);
        Add(d);
        _count++;
    }

    /// <summary>mov_cenc_end_packet.</summary>
    private void End()
    {
        _ctr?.NextIv();
        _info.End(_subsamples, _count, _infoIvSize);
        if (TotalNeeded) _total.End(_subsamples, _count, _infoIvSize);
        else _total.Entries++;
    }

    private void WriteEncrypted(IOWriter pb, ReadOnlySpan<byte> data)
    {
        if (_scratch.Length < data.Length) _scratch = new byte[data.Length + data.Length / 4];
        var d = _scratch.AsSpan(0, data.Length);
        data.CopyTo(d);
        if (_ctr is not null) _ctr.Crypt(d);
        else
        {
            // the incomplete block at the end stays clear
            int n = data.Length & ~15;
            if (_skip == 0 && n > 0) _cbc!.EncryptCbc(data[..n], _iv, d, PaddingMode.None);
            else if (n > 0)
            {
                Span<byte> chain = stackalloc byte[16];
                _iv.CopyTo(chain);
                for (int i = 0; i < n; i += 16 + _skip)
                {
                    _cbc!.EncryptCbc(data.Slice(i, 16), chain, d.Slice(i, 16), PaddingMode.None);
                    d.Slice(i, 16).CopyTo(chain);
                }
            }
        }
        pb.Write(d);
    }

    /// <summary>ff_mov_cenc_write_packet.</summary>
    public void WritePacket(IOWriter pb, ReadOnlySpan<byte> data)
    {
        Start();
        Subsample(0, data.Length);
        WriteEncrypted(pb, data);
        End();
    }

    /// <summary>ff_mov_cenc_avc_parse_nal_units and ff_mov_cenc_write_units for what needs parsed headers. Returns the size, 0 if there was nothing to write.</summary>
    public int WriteParsed(IOWriter pb, Packet pkt, bool filterPs)
    {
        int size;
        Start();
        try
        {
            size = _units!.Split(pkt, filterPs);
            foreach (var (clear, encrypted) in _units.Subsamples) Subsample((int)clear, (int)encrypted);
        }
        catch (FFmpegException)
        {
            Reset();
            throw;
        }
        if (size == 0)
        {
            Reset();
            return 0;
        }
        foreach (var p in _units.Pieces)
        {
            if (p.Array is null) pb.WriteU32BE((uint)p.Length);
            else if (p.Encrypt) WriteEncrypted(pb, p.Span);
            else pb.Write(p.Span);
        }
        End();
        return size;
    }

    /// <summary>Whether the packets go to <see cref="WriteParsed"/>.</summary>
    public bool Parses => _units is not null;

    /// <summary>auxiliary_info_reset.</summary>
    private void Reset()
    {
        _info.Length = _info.Start;
        _total.Length = _total.Start;
    }

    /// <summary>ff_mov_cenc_avc_parse_nal_units, for the units of an Annex B packet.</summary>
    public void WriteAnnexB(IOWriter pb, ReadOnlySpan<byte> data, List<Range> units)
    {
        Start();
        foreach (var r in units) Subsample(5, data[r].Length - 1);
        foreach (var r in units)
        {
            var nal = data[r];
            pb.WriteU32BE((uint)nal.Length);
            pb.WriteByte(nal[0]);
            WriteEncrypted(pb, nal[1..]);
        }
        End();
    }

    /// <summary>ff_mov_cenc_write_units, for units with a length prefix.</summary>
    public void WriteUnits(IOWriter pb, ReadOnlySpan<byte> data, int lengthSize)
    {
        Start();
        for (int pass = 0; pass < 2; pass++)
            for (var d = data; !d.IsEmpty;)
            {
                long size = 0;
                if (d.Length > lengthSize) foreach (byte b in d[..lengthSize]) size = size << 8 | b;
                if (size == 0 || size > d.Length - lengthSize)
                {
                    Reset();
                    throw FFmpegException.InvalidData($"CENC-AVC: nal size {size} remaining {d.Length}");
                }
                int n = (int)size;
                if (pass == 0) Subsample(lengthSize + 1, n - 1);
                else
                {
                    pb.Write(d[..(lengthSize + 1)]);
                    WriteEncrypted(pb, d.Slice(lengthSize + 1, n - 1));
                }
                d = d[(lengthSize + n)..];
            }
        End();
    }

    /// <summary>ff_mov_cenc_flush.</summary>
    public void Flush() => _info.Entries = _info.Length = 0;

    /// <summary>ff_mov_cenc_write_stbl_atoms.</summary>
    public void WriteTables(IOWriter pb, long offset, bool total)
    {
        var info = total ? _total : _info;
        pb.WriteU32BE((uint)(16 + info.Length));
        pb.WriteTag("senc");
        pb.WriteU32BE(_subsamples ? 2u : 0);
        pb.WriteU32BE((uint)info.Entries);
        long pos = pb.Position + offset;
        pb.Write(info.Data.AsSpan(0, info.Length));

        bool wide = pos > uint.MaxValue;
        pb.WriteU32BE(wide ? 24u : 20);
        pb.WriteTag("saio");
        pb.WriteU32BE(wide ? 1u << 24 : 0);
        pb.WriteU32BE(1);
        if (wide) pb.WriteU64BE((ulong)pos);
        else pb.WriteU32BE((uint)pos);

        pb.WriteU32BE((uint)(17 + (_subsamples ? info.Entries : 0)));
        pb.WriteTag("saiz");
        pb.WriteU32BE(0);
        pb.WriteByte((byte)(_subsamples ? 0 : CtrIvSize));
        pb.WriteU32BE((uint)info.Entries);
        if (_subsamples) pb.Write(info.Sizes.AsSpan(0, info.Entries));
    }

    /// <summary>ff_mov_cenc_write_sinf_tag.</summary>
    public void WriteSinf(IOWriter pb, uint tag, byte[] kid)
    {
        bool cbc = _cbc is not null;
        uint tenc = cbc ? 49u : 32;
        pb.WriteU32BE(48 + tenc);
        pb.WriteTag("sinf");
        pb.WriteU32BE(12);
        pb.WriteTag("frma");
        pb.WriteU32LE(tag);
        pb.WriteU32BE(20);
        pb.WriteTag("schm");
        pb.WriteU32BE(0);
        pb.WriteTag(cbc ? "cbcs" : "cenc");
        pb.WriteU32BE(0x10000);
        pb.WriteU32BE(8 + tenc);
        pb.WriteTag("schi");
        pb.WriteU32BE(tenc);
        pb.WriteTag("tenc");
        pb.WriteU32BE(cbc ? 1u << 24 : 0);
        pb.WriteU24BE(!cbc ? 1u : _skip != 0 ? 0x001901u : 0x001001);
        pb.WriteByte((byte)(cbc ? 0 : CtrIvSize));
        pb.Write(kid);
        if (!cbc) return;
        pb.WriteByte(CbcIvSize);
        pb.Write(_iv);
    }

    public void Dispose()
    {
        _ctr?.Dispose();
        _cbc?.Dispose();
        _units?.Dispose();
    }
}

internal sealed partial class MovMuxer
{
    private byte[] _encryptionKey = [], _encryptionKid = [], _encryptionIv = [];
    private bool _encrypt, _encryptCbc;
    private long _moovFileOffset;

    /// <summary>The checks of the encryption options in mov_init.</summary>
    private void InitEncryption()
    {
        string scheme = Options.GetValueOrDefault("encryption_scheme", "none");
        if (scheme == "none") return;
        _encrypt = true;
        _encryptCbc = scheme == "cenc-aes-cbc";
        if (!_encryptCbc && scheme != "cenc-aes-ctr") throw FFmpegException.InvalidArgument($"unsupported encryption scheme {scheme}");
        if (_encryptCbc && _mode != Mode.Mp4) throw FFmpegException.InvalidArgument("CBCS encryption is only compatible with MP4");
        if (_mode == Mode.Mov) throw FFmpegException.InvalidArgument("Common encryption is not supported in QuickTime MOV");
        _encryptionKey = Hex("encryption_key");
        _encryptionKid = Hex("encryption_kid");
        _encryptionIv = _encryptCbc ? Hex("encryption_iv") : [];
        if (_encryptionKey.Length != 16) throw FFmpegException.InvalidArgument($"Invalid encryption key len {_encryptionKey.Length} expected 16");
        if (_encryptionIv.Length is not (0 or 16)) throw FFmpegException.InvalidArgument($"Invalid iv len {_encryptionIv.Length} expected 16");
        if (_encryptionKid.Length != 16) throw FFmpegException.InvalidArgument($"Invalid encryption kid len {_encryptionKid.Length} expected 16");

        byte[] Hex(string name)
        {
            try { return Convert.FromHexString(Options.GetValueOrDefault(name, "")); }
            catch (FormatException) { throw FFmpegException.InvalidArgument($"Invalid hexadecimal value of {name}"); }
        }
    }

    private void InitEncryption(Track t)
    {
        if (!_encrypt) return;
        var par = t.Par;
        if (_encryptCbc && t.Iamf is not null) throw new FFmpegException(ErrorCode.NotImplemented, "CBCS encryption is unsupported for IAMF tracks");
        if (_encryptCbc && (par.CodecType is not (MediaType.Audio or MediaType.Video) || par.CodecType == MediaType.Audio && par.CodecId is >= CodecId.Pcm_s16le and <= CodecId.Pcm_f64le))
            throw new FFmpegException(ErrorCode.NotImplemented, $"CBCS encryption is unsupported for {CodecDescriptors.GetName(par.CodecId)} tracks");
        t.Encryption = new(_encryptCbc, _encryptionKey, _encryptionIv, par, BitExact, !Has(MovFlags.Fragment) || Has(MovFlags.HybridFragmented) || !Has(MovFlags.EmptyMoov));
    }

    /// <summary>The last branch of ff_mov_write_packet.</summary>
    private static void WriteEncrypted(IOWriter pb, Track t, TrackEncryption e, Packet pkt, ref int size)
    {
        var extra = t.Vos;
        var id = t.Par.CodecId;
        if (id == CodecId.Vvc) throw FFmpegException.NotSupported("encryption of VVC");
        if (e.Parses)
        {
            int n = e.WriteParsed(pb, pkt, false);
            if (id is CodecId.Av1 or CodecId.Vp9) size = n;
            return;
        }
        if (id == CodecId.H264 && extra.Length > 4) e.WriteUnits(pb, pkt.Data, (extra[4] & 3) + 1);
        else if (id == CodecId.Hevc && extra.Length > 21) e.WriteUnits(pb, pkt.Data, (extra[21] & 3) + 1);
        else e.WritePacket(pb, pkt.Data);
    }
}
