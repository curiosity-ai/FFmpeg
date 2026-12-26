// Port of libavformat/hls_sample_encryption.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Codec.Ac3;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>HLSAudioSetupInfo: what the com.apple.streaming.audioDescription tag of encrypted packed audio says.</summary>
internal sealed class HlsAudioSetup
{
    private const int MaxSetupData = 10;
    private static ReadOnlySpan<int> Eac3Rates => [48000, 44100, 32000, 0];

    public readonly CodecId Codec;
    private readonly uint _tag;
    private readonly byte[] _data = [];

    /// <summary>ff_hls_senc_read_audio_setup_info; the data holds at least 8 bytes.</summary>
    public HlsAudioSetup(ReadOnlySpan<byte> d)
    {
        _tag = BinaryPrimitives.ReadUInt32LittleEndian(d);
        Codec = d[..4].SequenceEqual("zaac"u8) ? CodecId.Aac : d[..4].SequenceEqual("zac3"u8) ? CodecId.Ac3 : d[..4].SequenceEqual("zec3"u8) ? CodecId.Eac3 : CodecId.None;
        int length = Math.Min((int)d[7], d.Length - 8);
        HasData = length > 0;
        if (length > MaxSetupData) return;
        _data = new byte[length + FFConst.InputPadding];
        d.Slice(8, length).CopyTo(_data);
    }

    public bool HasData { get; }
    public string Format => Codec == CodecId.Aac ? "aac" : Codec == CodecId.Ac3 ? "ac3" : "eac3";

    /// <summary>ff_hls_senc_parse_audio_setup_info.</summary>
    public void Apply(MediaStream st)
    {
        var par = st.Par;
        par.CodecTag = _tag;
        if (par.CodecId == CodecId.Aac) return;
        if (par.CodecId == CodecId.Ac3)
        {
            if (!Ac3Header.TryParse(_data, out var h)) throw SharpFFException.InvalidData("Invalid AC-3 audio setup information");
            (par.SampleRate, par.ChannelLayout, par.BitRate) = (h.SampleRate, ChannelLayout.FromMask(h.ChannelLayout), h.BitRate);
            return;
        }
        if (par.CodecId != CodecId.Eac3) throw SharpFFException.InvalidData("Audio setup information for another codec");
        var gb = new BitReader(_data);
        int rate = (int)gb.Read(13);
        gb.Skip(3);
        par.SampleRate = Eac3Rates[(int)gb.Read(2)];
        gb.Skip(10);
        ulong mask = Ac3Header.LayoutMasks[(int)gb.Read(3)];
        if (gb.Read(1) != 0) mask |= 8;
        (par.ChannelLayout, par.BitRate) = (ChannelLayout.FromMask(mask), rate * 1000);
    }
}

/// <summary>Decrypts the packets of a SAMPLE-AES playlist in place (HLSCryptoContext).</summary>
internal sealed class HlsSampleDecryptor : IDisposable
{
    private readonly Aes _aes = Aes.Create();
    private byte[] _key = [], _blocks = [];

    public void Dispose() => _aes.Dispose();

    /// <summary>ff_hls_senc_decrypt_frame. A packet that cannot be parsed keeps what was decrypted up to there, as in C.</summary>
    public void Decrypt(CodecId codec, Packet pkt, byte[] key, ReadOnlySpan<byte> iv)
    {
        if (_key != key) _aes.Key = _key = key;
        if (codec == CodecId.H264) DecryptVideo(pkt, iv);
        else if (codec is CodecId.Aac or CodecId.Ac3 or CodecId.Eac3) DecryptAudio(codec, pkt.Data, iv);
    }

    private static int StartCode(ReadOnlySpan<byte> d) => d.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 1]) ? 4 : d.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) ? 3 : 0;

    private void DecryptVideo(Packet pkt, ReadOnlySpan<byte> iv)
    {
        var d = pkt.Data;
        int pos = 0, dst = 0;
        bool move = false;
        while (pos < d.Length)
        {
            int code = StartCode(d[pos..]);
            if (code == 0) return;
            int start = pos + code, next = d[start..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            pos = next < 0 ? d.Length : start + next;
            if (next > 0 && d[pos - 1] == 0) pos--;
            int length = pos - start;
            if (length > 48 && (d[start] & 0x1f) is 1 or 5)
            {
                int plain = RemoveEscapes(d.Slice(start, length));
                DecryptUnit(d.Slice(start, plain), iv);
                move = plain != length;
                length = plain;
            }
            if (move) d.Slice(start - code, code + length).CopyTo(d[dst..]);
            dst += code + length;
        }
        pkt.Shrink(dst);
    }

    /// <summary>remove_scep_3_bytes.</summary>
    private static int RemoveEscapes(Span<byte> d)
    {
        int src = 0, dst = 0;
        while (true)
        {
            var rest = d[src..];
            int n = rest.IndexOf((ReadOnlySpan<byte>)[0, 0, 3]);
            if (n < 0 || rest.Length - n <= 3) // one at the very end stays
            {
                if (dst != src) rest.CopyTo(d[dst..]);
                return dst + rest.Length;
            }
            if (dst != src) rest[..(n + 2)].CopyTo(d[dst..]);
            dst += n + 2;
            src += n + 3;
        }
    }

    /// <summary>decrypt_nal_unit: after 32 clear bytes one block of ten is encrypted, and the last 16 bytes never are.</summary>
    private void DecryptUnit(Span<byte> d, ReadOnlySpan<byte> iv)
    {
        const int Period = 160;
        int count = 0;
        for (int i = 32; d.Length - i > 16; i += Period) count++;
        if (count == 0) return;
        var b = Reserve(count);
        for (int i = 0; i < count; i++) d.Slice(32 + i * Period, 16).CopyTo(b[(i * 16)..]);
        _aes.DecryptEcb(b[..(count * 16)], b[(count * 16)..], PaddingMode.None);
        for (int i = 0; i < count; i++) Xor(b.Slice((count + i) * 16, 16), i == 0 ? iv : b.Slice((i - 1) * 16, 16), d.Slice(32 + i * Period, 16));
    }

    private void DecryptAudio(CodecId codec, Span<byte> d, ReadOnlySpan<byte> packetIv)
    {
        Span<byte> iv = stackalloc byte[16];
        packetIv[..16].CopyTo(iv);
        while (d.Length > 0)
        {
            int header = 0, length, start = 0;
            if (codec == CodecId.Aac)
            {
                while (start < d.Length - 1 && !(d[start] == 0xff && (d[start + 1] & 0xf0) == 0xf0)) start++;
                if (start >= d.Length - 1 || !AdtsHeader.TryParse(d[start..], out var h)) return;
                (header, length) = (h.HasCrc ? AdtsHeader.Size + 2 : AdtsHeader.Size, h.FrameLength);
            }
            else
            {
                start = d.IndexOf((ReadOnlySpan<byte>)[0x0b, 0x77]);
                if (start < 0 || !Ac3Header.TryParse(d[start..], out var h)) return;
                length = h.FrameSize;
            }
            d = d[start..];
            if (length < header || length > d.Length)
            {
                Log.Error($"Sample-AES: declared frame length {length} exceeds packet data");
                return;
            }
            if (length - header > 31) DecryptBlocks(d[(header + 16)..length], iv);
            d = d[length..];
        }
    }

    /// <summary>The whole blocks of one frame; the last one becomes the IV of the next frame in the packet.</summary>
    private void DecryptBlocks(Span<byte> d, Span<byte> iv)
    {
        int count = d.Length / 16;
        d = d[..(count * 16)];
        var b = Reserve(count);
        d.CopyTo(b);
        _aes.DecryptEcb(b[..d.Length], b[d.Length..], PaddingMode.None);
        for (int i = 0; i < count; i++) Xor(b.Slice(d.Length + i * 16, 16), i == 0 ? iv : b.Slice((i - 1) * 16, 16), d.Slice(i * 16, 16));
        b.Slice(d.Length - 16, 16).CopyTo(iv);
    }

    private Span<byte> Reserve(int blocks)
    {
        if (_blocks.Length < blocks * 32) _blocks = new byte[blocks * 40];
        return _blocks.AsSpan(0, blocks * 32);
    }

    private static void Xor(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> dst) =>
        (Vector128.Create(a) ^ Vector128.Create(b)).CopyTo(dst);
}
