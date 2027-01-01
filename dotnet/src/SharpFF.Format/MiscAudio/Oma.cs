// Port of libavformat/oma.c, omadec.c and omaenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Aac;
using SharpFF.Format.Wav;
using SharpFF.Util;

namespace SharpFF.Format.MiscAudio;

/// <summary>Sony OpenMG audio.</summary>
internal sealed class OmaDemuxer : PcmDemuxerBase
{
    public const int HeaderSize = 96;
    private const int EncHeaderSize = 16;
    private static readonly string[] s_layouts = ["mono", "stereo", "3.0", "4.0", "5.1", "6.1(back)", "7.1"];

    private readonly byte[] _r = new byte[24], _n = new byte[24], _m = new byte[8], _s = new byte[8], _sm = new byte[8], _e = new byte[8], _iv = new byte[8];
    private int _kSize, _eSize, _iSize;
    private Des? _des;
    private bool _encrypted, _blocks;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;
    public static ReadOnlySpan<ushort> Rates => [320, 441, 480, 882, 960, 0, 0, 0];

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int len = Id3.IsV2(d, "ea3"u8) ? Id3.V2TagLength(d) : 0;
        if (d.Length < len + 5) return len != 0 ? 25 : 0;
        d = d[len..];
        return d.Length > 5 && d.StartsWith("EA3"u8) && d[4] == 0 && d[5] == HeaderSize ? 100 : 0;
    }

    public override void ReadHeader()
    {
        var extra = Id3.ReadV2(IO, Metadata, "ea3"u8, true, LegacyId3);
        Id3.Apply(new Id3.Extra { }, this, NewStream);
        foreach (var c in extra.Chapters) Id3.Apply(new Id3.Extra { Chapters = { c } }, this, NewStream);
        var h = new byte[HeaderSize];
        if (IO.ReadExact(h) < HeaderSize) throw new SharpFFException(ErrorCode.Failed, "truncated EA3 header");
        if (!h.AsSpan().StartsWith("EA3"u8) || h[4] != 0 || h[5] != HeaderSize) throw SharpFFException.InvalidData("Couldn't find the EA3 header !");
        DataOffset = IO.Position;
        short eid = BinaryPrimitives.ReadInt16BigEndian(h.AsSpan(6));
        if (eid != -1 && eid != -128) InitDecryption(extra, h);

        uint p = (uint)(h[33] << 16 | h[34] << 8 | h[35]);
        int rate = Rates[(int)(p >> 13) & 7] * 100, size;
        var st = NewStream();
        var par = st.Par;
        st.StartTime = 0;
        par.CodecType = MediaType.Audio;
        par.CodecTag = h[32];
        switch (h[32])
        {
            case 0:
            {
                par.CodecId = CodecId.Atrac3;
                if (rate == 0) throw SharpFFException.InvalidData("Unsupported sample rate");
                size = (int)(p & 0x3FF) * 8;
                byte js = (byte)(p >> 17 & 1);
                par.ChannelLayout = ChannelLayout.Default(2);
                par.SampleRate = rate;
                par.BitRate = rate * size / (1024 / 8);
                var x = new byte[14];
                x[0] = 1;
                BinaryPrimitives.WriteInt32LittleEndian(x.AsSpan(2), rate);
                x[6] = x[8] = js;
                x[10] = 1;
                par.ExtraData = x;
                break;
            }
            case 1:
            {
                par.CodecId = CodecId.Atrac3p;
                int id = (int)(p >> 10) & 7;
                if (id == 0) throw SharpFFException.InvalidData("Invalid ATRAC-X channel id: 0");
                ChannelLayout.TryParse(s_layouts[id - 1], out par.ChannelLayout);
                size = (int)(p & 0x3FF) * 8 + 8;
                if (rate == 0) throw SharpFFException.InvalidData("Unsupported sample rate");
                par.SampleRate = rate;
                par.BitRate = rate * size / (2048 / 8);
                break;
            }
            case 2 or 3:
                par.CodecId = h[32] == 2 ? CodecId.Aac : CodecId.Mp3;
                st.NeedParsing = ParseMode.FullRaw;
                size = 1024;
                break;
            case 4:
                par.CodecId = CodecId.Pcm_s16be;
                par.ChannelLayout = ChannelLayout.Default(2);
                par.SampleRate = 44100;
                size = 1024;
                par.BitRate = 44100 * 32;
                par.BitsPerCodedSample = 16;
                break;
            case 33 or 34:
                par.CodecId = h[32] == 34 ? CodecId.Atrac3al : CodecId.Atrac3pal;
                par.ChannelLayout = ChannelLayout.Default(2);
                par.SampleRate = 44100;
                _blocks = true;
                size = 4096;
                break;
            default:
                throw SharpFFException.NotSupported($"Unsupported codec {h[32]}!");
        }
        if (par.SampleRate != 0) st.SetTimeBase(1, par.SampleRate);
        par.BlockAlign = size;
    }

    // ---- Decryption ----

    private static void SetKey(byte[] dst, ReadOnlySpan<byte> v)
    {
        var t = v[..Math.Min(v.Length, 16)].ToArray();
        Array.Clear(dst);
        t.CopyTo(dst, 0);
        dst.AsSpan(0, 8).CopyTo(dst.AsSpan(16));
    }

    private bool ProbeR(ReadOnlySpan<byte> h)
    {
        int pos = EncHeaderSize + _kSize + _eSize;
        if (h.Length < pos + _iSize || h.Length < 49 || h.Length < pos + _iSize + 8 || h.Length < 56) return false;
        new Des(_r).Crypt(_m, h.Slice(48, 8), 1, null, true);
        new Des(_m).Crypt(_s, default, 1, null, false);
        new Des(_s).Mac(_sm, h[pos..], _iSize >> 3);
        return h.Slice(pos + _iSize, 8).SequenceEqual(_sm);
    }

    private bool ProbeN(ReadOnlySpan<byte> h)
    {
        long pos = EncHeaderSize + _kSize;
        if (h.Length < pos + 4) return false;
        if (h[(int)pos..].StartsWith("EKB "u8)) pos += 32;
        if (h.Length < pos + 44) return false;
        uint tag = BinaryPrimitives.ReadUInt32BigEndian(h[(int)(pos + 32)..]), count = BinaryPrimitives.ReadUInt32BigEndian(h[(int)(pos + 36)..]) >> 4;
        pos += 44L + tag;
        if (pos + ((long)count << 4) > h.Length) return false;
        var des = new Des(_n);
        for (; count > 0; count--, pos += 16)
        {
            des.Crypt(_r, h.Slice((int)pos, 16), 2, null, true);
            SetKey(_r, _r);
            if (ProbeR(h)) return true;
        }
        return false;
    }

    private void InitDecryption(Id3.Extra extra, byte[] header)
    {
        _encrypted = true;
        Log.Verbose("File is encrypted");
        byte[]? found = null;
        foreach (var (name, data) in extra.Objects!)
            if (name is "OMG_LSI" or "OMG_BKLSI")
            {
                found = data;
                break;
            }
        if (found is null) throw new SharpFFException(ErrorCode.Failed, "No encryption header found");
        ReadOnlySpan<byte> g = found;
        if (g.Length < 64) throw new SharpFFException(ErrorCode.Failed, $"Invalid GEOB data size: {g.Length}");
        _kSize = BinaryPrimitives.ReadUInt16BigEndian(g[2..]);
        _eSize = BinaryPrimitives.ReadUInt16BigEndian(g[4..]);
        _iSize = BinaryPrimitives.ReadUInt16BigEndian(g[6..]);
        if (!g[EncHeaderSize..].StartsWith("KEYRING     "u8)) throw new SharpFFException(ErrorCode.Failed, "Invalid encryption header");
        if (EncHeaderSize + _kSize + _eSize + _iSize + 8 > g.Length) throw new SharpFFException(ErrorCode.Failed, "Too little GEOB data");
        header.AsSpan(0x58, 8).CopyTo(_iv);
        if (Options.TryGetValue("cryptokey", out var hex))
        {
            byte[] key;
            try { key = Convert.FromHexString(hex); }
            catch (FormatException) { throw new SharpFFException(ErrorCode.Failed, "invalid cryptokey"); }
            SetKey(_r, key);
            SetKey(_n, key);
        }
        if (_r.AsSpan(0, 8).IndexOfAnyExcept((byte)0) < 0 || !ProbeR(g) && !ProbeN(g))
        {
            ReadOnlySpan<ulong> leaf = [0xd79e8283acea4620, 0x7a9762f445afd0d8, 0x354d60a60b8c79f1, 0x584e1cde00b07aee, 0x1573cd93da7df623, 0x47f98d79620dd535];
            Span<byte> b = stackalloc byte[16];
            int i = 0;
            for (; i < leaf.Length; i += 2)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(b, leaf[i]);
                BinaryPrimitives.WriteUInt64LittleEndian(b[8..], leaf[i + 1]);
                SetKey(_r, b);
                SetKey(_n, b);
                if (ProbeR(g) || ProbeN(g)) break;
            }
            if (i >= leaf.Length) throw new SharpFFException(ErrorCode.Failed, "Invalid key");
        }
        new Des(_m).Crypt(_e, g.Slice(EncHeaderSize + 40, 8), 1, null, false);
        _des = new Des(_e);
    }

    // ---- Packets ----

    public override bool ReadPacket(Packet pkt)
    {
        if (_blocks) return ReadBlock(pkt);
        var st = Streams[0];
        int size = st.Par.BlockAlign;
        long pos = IO.Position, rate = st.Par.BitRate >> 3;
        if (!ReadChunk(pkt, size)) return false;
        if (pos >= DataOffset && rate > 0) pkt.Pts = pkt.Dts = MathUtil.Rescale(pos - DataOffset, st.TimeBase.Den, rate * st.TimeBase.Num);
        if (!_encrypted) return true;
        if (pkt.Size == size) _des!.Crypt(pkt.Data, pkt.Data, size >> 3, _iv, true);
        else Array.Clear(_iv);
        return true;
    }

    private bool ReadBlock(Packet pkt)
    {
        long pos = IO.Position;
        if (IO.Remaining(16) < 3) return false;
        uint tag = IO.ReadU24BE();
        if (tag == 0) return false;
        if (tag != 0x424C4B) throw SharpFFException.InvalidData("invalid block tag");
        IO.Skip(1);
        int size = IO.ReadU16BE();
        IO.Skip(2);
        int pts = (int)IO.ReadU32BE();
        IO.Skip(12);
        if (!ReadChunk(pkt, size)) return false;
        pkt.Position = pos;
        int samples = Streams[0].Par.CodecId == CodecId.Atrac3al ? 1024 : 2048;
        pkt.Duration = samples;
        pkt.Pts = pts * (long)samples;
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (_blocks) return false;
        bool ok = base.Seek(streamIndex, ts, flags);
        if (!_encrypted) return ok;
        if (!ok || IO.Position < DataOffset)
        {
            Array.Clear(_iv);
            return ok;
        }
        IO.Seek(IO.Position - 8);
        if (IO.ReadExact(_iv) == 8) return true;
        Array.Clear(_iv);
        return false;
    }
}

internal sealed class OmaMuxer : Muxer
{
    private static readonly Riff.CodecTag[] s_tags = [new(CodecId.Atrac3, 0), new(CodecId.Atrac3p, 1), new(CodecId.Aac, 2), new(CodecId.Mp3, 3), new(CodecId.Pcm_s16be, 4), new(CodecId.Atrac3pal, 33), new(CodecId.Atrac3al, 34)];
    internal override Riff.CodecTag[][] TagTables => [s_tags];

    public override void WriteHeader()
    {
        var par = Streams[0].Par;
        if (Streams.Count != 1 || par.CodecType != MediaType.Audio) throw SharpFFException.InvalidArgument("oma muxer supports exactly one audio stream");
        int index = 0;
        while (OmaDemuxer.Rates[index] * 100 != par.SampleRate)
            if (OmaDemuxer.Rates[++index] == 0) throw SharpFFException.InvalidArgument($"Sample rate {par.SampleRate} not supported in OpenMG audio");
        Id3Writer.WriteSimple(this, 3, "ea3");
        Span<byte> h = stackalloc byte[OmaDemuxer.HeaderSize];
        h.Clear();
        "EA3"u8.CopyTo(h);
        h[5] = OmaDemuxer.HeaderSize;
        h[6] = h[7] = 0xFF;
        IO.Write(h[..32]);
        uint p;
        if (par.CodecId == CodecId.Atrac3)
        {
            if (par.ChannelLayout.Channels != 2) throw SharpFFException.InvalidArgument("ATRAC3 in OMA is only supported with 2 channels");
            byte[] x = par.ExtraData ?? [];
            bool js = x.Length switch { 14 => x[6] != 0, 10 => x[8] == 0x12, _ => throw SharpFFException.InvalidArgument("ATRAC3: Unsupported extradata size") };
            p = (js ? 1u << 17 : 0) | (uint)index << 13 | (uint)(par.BlockAlign / 8);
        }
        else if (par.CodecId == CodecId.Atrac3p) p = 1u << 24 | (uint)index << 13 | (uint)par.ChannelLayout.Channels << 10 | (uint)(par.BlockAlign / 8 - 1);
        else throw SharpFFException.InvalidArgument("unsupported codec for write");
        BinaryPrimitives.WriteUInt32BigEndian(h[32..], p);
        IO.Write(h[32..]);
    }

    public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);
}
