// Port of libavcodec/dolby_e_parse.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.DolbyE;

/// <summary>
/// Header of a Dolby E frame and access to its parts. A frame is a sequence of words of 16, 20 or 24 bits (in 2 or 3 bytes); each
/// part is scrambled by XOR with a key, the word before it.
/// </summary>
internal sealed class DolbyEReader
{
    public const int FrameSamples = 1792;

    public int Configuration, Channels, Programs, FrameRate, SampleRate, ExtensionSize, MeterSize;
    /// <summary>Per channel: words of its data in each half of the frame, encoder revision, and gains.</summary>
    public readonly int[] Size = new int[8], Revision = new int[8], StartGain = new int[8], EndGain = new int[8];

    private int _wordBits, _wordBytes;
    /// <summary>Position in the packet, and words from there on.</summary>
    private int _at, _left;
    public bool HasKey { get; private set; }

    /// <summary>
    /// The words of the current part without the key, packed. Large enough for all that damaged data can make the decoder read, so
    /// that it only has to check in the end whether it went too far.
    /// </summary>
    private readonly byte[] _words = new byte[1024 * 3 + 6 * 1024];
    /// <summary>Bits of the current part.</summary>
    public int BitCount { get; private set; }
    public ReadOnlySpan<byte> Words => _words;

    private static ReadOnlySpan<ushort> SampleRates => [0, 42965, 43008, 44800, 53706, 53760, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    public ChannelLayout Layout => Channels switch
    {
        4 => ChannelLayout.FromMask(0x107), 6 => ChannelLayout.FromMask(0x60F), 8 => ChannelLayout.FromMask(0x63F), _ => ChannelLayout.Unspecified(Channels),
    };

    /// <summary>Moves on by some words; false if there are fewer.</summary>
    public bool Skip(int words)
    {
        if (words > _left) return false;
        _at += words * _wordBytes;
        _left -= words;
        return true;
    }

    /// <summary>parse_key: the key of the next part, 0 without one, or -1 at the end.</summary>
    public int ReadKey(ReadOnlySpan<byte> packet)
    {
        if (!HasKey) return 0;
        int at = _at;
        return Skip(1) ? Word(packet, at) : -1;
    }

    private int Word(ReadOnlySpan<byte> packet, int at) => _wordBits switch
    {
        16 => BinaryPrimitives.ReadUInt16BigEndian(packet[at..]),
        20 => Word24(packet, at) >> 4,
        _ => Word24(packet, at),
    };

    private static int Word24(ReadOnlySpan<byte> s, int at) => s[at] << 16 | s[at + 1] << 8 | s[at + 2];

    /// <summary>ff_dolby_e_convert_input: puts the next words, which stay the next ones, into <see cref="Words"/>.</summary>
    public bool Unscramble(ReadOnlySpan<byte> packet, int words, int key)
    {
        if (words > _left) return false;
        BitCount = words * _wordBits;
        var s = packet.Slice(_at, words * _wordBytes);
        var d = _words.AsSpan();
        if (_wordBits == 20)
        {
            ulong keys = (ulong)key << 20 | (uint)key;
            for (; s.Length >= 6; s = s[6..], d = d[5..])
            {
                // two words
                ulong v = ((ulong)(Word24(s, 0) >> 4) << 20 | (uint)(Word24(s, 3) >> 4)) ^ keys;
                BinaryPrimitives.WriteUInt32BigEndian(d, (uint)(v >> 8));
                d[4] = (byte)v;
            }
            if (s.Length >= 3) BinaryPrimitives.WriteUInt32BigEndian(d, (uint)(Word24(s, 0) >> 4 ^ key) << 12);
            return true;
        }
        // 48 bytes are a number of words in both cases
        Span<byte> pattern = stackalloc byte[48];
        for (int i = 0; i < pattern.Length; i++) pattern[i] = (byte)(key >> _wordBits - 8 - 8 * (i % _wordBytes));
        Vector128<byte> p0 = Vector128.Create((ReadOnlySpan<byte>)pattern), p1 = Vector128.Create((ReadOnlySpan<byte>)pattern[16..]), p2 = Vector128.Create((ReadOnlySpan<byte>)pattern[32..]);
        for (; s.Length >= 48; s = s[48..], d = d[48..])
        {
            (Vector128.Create(s) ^ p0).CopyTo(d);
            (Vector128.Create(s[16..]) ^ p1).CopyTo(d[16..]);
            (Vector128.Create(s[32..]) ^ p2).CopyTo(d[32..]);
        }
        for (int i = 0; i < s.Length; i++) d[i] = (byte)(s[i] ^ pattern[i]);
        return true;
    }

    /// <summary>ff_dolby_e_parse_header. Null if it is valid, else the error; what was read before that is kept.</summary>
    public string? ReadHeader(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 3) return "packet too short";
        int sync = Word24(packet, 0);
        if ((sync & 0xfffffe) == 0x7888e) _wordBits = 24;
        else if ((sync & 0xffffe0) == 0x788e0) _wordBits = 20;
        else if ((sync & 0xfffe00) == 0x78e00) _wordBits = 16;
        else return "invalid frame header";
        _wordBytes = _wordBits + 7 >> 3;
        _at = _wordBytes;
        _left = packet.Length / _wordBytes - 1;
        HasKey = (sync >> 24 - _wordBits & 1) != 0;

        int key = ReadKey(packet);
        if (key < 0 || !Unscramble(packet, 1, key)) return "packet too short";
        int size = (int)(BinaryPrimitives.ReadUInt16BigEndian(_words) >> 2 & 1023);
        if (size == 0) return "invalid metadata size";
        if (!Unscramble(packet, size, key)) return "packet too short";

        var br = new BitReader(_words);
        br.Skip(14);
        Configuration = (int)br.Read(6);
        if (Configuration >= DolbyETables.Channels.Length) return "invalid program configuration";
        Channels = DolbyETables.Channels[Configuration];
        Programs = DolbyETables.Programs[Configuration];
        FrameRate = (int)br.Read(4);
        SampleRate = SampleRates[FrameRate];
        if (SampleRate == 0 || SampleRates[(int)br.Read(4)] == 0) return "invalid frame rate code";
        br.Skip(88);
        for (int i = 0; i < Channels; i++) Size[i] = (int)br.Read(10);
        ExtensionSize = (int)br.Read(8);
        MeterSize = (int)br.Read(8);
        br.Skip(10 * Programs);
        for (int i = 0; i < Channels; i++)
        {
            Revision[i] = (int)br.Read(4);
            br.Skip(1);
            StartGain[i] = (int)br.Read(10);
            EndGain[i] = (int)br.Read(10);
        }
        if (br.Position > BitCount) return "read past end of metadata";
        return Skip(size + 1) ? null : "packet too short";
    }
}
