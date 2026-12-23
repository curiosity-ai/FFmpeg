// Port of libavcodec/dca.c and dca_exss.c, as far as the parser and the raw demuxer need them (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using FFmpeg.Util;

namespace FFmpeg.Codec.Parsers;

/// <summary>DCACoreFrameHeader.</summary>
public struct DcaCoreHeader
{
    public const int Size = 18;
    public const uint CoreBe = 0x7FFE8001, CoreLe = 0xFE7F0180, Core14Be = 0x1FFFE800, Core14Le = 0xFF1F00E8, Substream = 0x64582025;
    public static ReadOnlySpan<int> SampleRates => [0, 8000, 16000, 32000, 0, 0, 11025, 22050, 44100, 0, 0, 12000, 24000, 48000, 96000, 192000];

    public int PcmBlocks, FrameSize, SampleRateCode, ExtAudioType;
    public bool ExtAudio;

    /// <summary>avpriv_dca_convert_bitstream + avpriv_dca_parse_core_frame_header of the first 18 bytes in any of the four packings.</summary>
    public static bool TryParse(ReadOnlySpan<byte> d, out DcaCoreHeader h)
    {
        h = default;
        if (d.Length < Size) return false;
        Span<byte> hdr = stackalloc byte[Size + 8];
        hdr.Clear();
        uint sync = BinaryPrimitives.ReadUInt32BigEndian(d);
        int length = Size;
        switch (sync)
        {
            case CoreBe or Substream:
                d[..Size].CopyTo(hdr);
                break;
            case CoreLe:
                for (int i = 0; i < Size; i += 2) (hdr[i], hdr[i + 1]) = (d[i + 1], d[i]);
                break;
            case Core14Be or Core14Le:
                ulong acc = 0;
                int bits = 0, at = 0;
                for (int i = 0; i < Size; i += 2)
                {
                    int v = (sync == Core14Be ? d[i] << 8 | d[i + 1] : d[i + 1] << 8 | d[i]) & 0x3FFF;
                    acc = acc << 14 | (uint)v;
                    for (bits += 14; bits >= 8; bits -= 8) hdr[at++] = (byte)(acc >> (bits - 8));
                }
                if (bits > 0) hdr[at++] = (byte)(acc << (8 - bits));
                length = at;
                break;
            default: return false;
        }
        var r = new BitReader(hdr[..length]);
        if (r.Read(32) != CoreBe) return false;
        r.Skip(1);
        if (r.Read(5) != 31) return false;
        bool crc = r.ReadBit();
        h.PcmBlocks = (int)r.Read(7) + 1;
        if ((h.PcmBlocks & 7) != 0) return false;
        h.FrameSize = (int)r.Read(14) + 1;
        if (h.FrameSize < 96 || r.Read(6) >= 10) return false;
        h.SampleRateCode = (int)r.Read(4);
        if (SampleRates[h.SampleRateCode] == 0) return false;
        r.Skip(5);
        if (r.ReadBit()) return false;
        r.Skip(4);
        h.ExtAudioType = (int)r.Read(3);
        h.ExtAudio = r.ReadBit();
        r.Skip(1);
        if (r.Read(2) == 3) return false;
        r.Skip(1);
        if (crc) r.Skip(16);
        r.Skip(7);
        return r.Read(3) is not (4 or 7);
    }
}

/// <summary>DCAExssParser: the header of an extension substream with its single asset.</summary>
internal sealed class DcaExssHeader
{
    public const int Core = 0x10, Xbr = 0x20, Xxch = 0x40, X96 = 0x80, Lbr = 0x100, Xll = 0x200, Rsv1 = 0x400, Rsv2 = 0x800;
    public static ReadOnlySpan<int> SamplingFrequencies =>
        [8000, 16000, 32000, 64000, 128000, 22050, 44100, 88200, 176400, 352800, 12000, 24000, 48000, 96000, 192000, 384000];

    public int ExtensionMask, MaxSampleRate, LbrOffset, LbrSize, XllOffset, XllSize;

    private readonly int[] _mixChannels = new int[4];
    private int _sizeBits, _mixConfigs, _channels;
    private int _coreSize, _xbrSize, _xxchSize, _x96Size;
    private bool _staticFields, _mixMetadata, _embeddedStereo, _embedded6;

    private static int CountChannels(uint mask) => BitOperations.PopCount((mask & 0xffff) | (mask & 0xae66) << 16);

    /// <summary>ff_dca_exss_parse (without the CRC check, which needs a decoder context).</summary>
    public bool Parse(ReadOnlySpan<byte> d)
    {
        var r = new BitReader(d);
        r.Skip(40);
        int index = (int)r.Read(2);
        bool wide = r.ReadBit();
        int headerSize = (int)r.Read(wide ? 12 : 8) + 1;
        _sizeBits = wide ? 20 : 16;
        int exssSize = (int)r.Read(_sizeBits) + 1;
        if (exssSize > d.Length) return false;
        _staticFields = r.ReadBit();
        if (_staticFields)
        {
            r.Skip(5);
            if (r.ReadBit()) r.Skip(36);
            if (r.Read(3) != 0 || r.Read(3) != 0) return false; // several presentations or assets
            r.Skip(BitOperations.PopCount(r.Read(index + 1)) * 8);
            _mixMetadata = r.ReadBit();
            if (_mixMetadata)
            {
                r.Skip(2);
                int maskBits = ((int)r.Read(2) + 1) << 2;
                _mixConfigs = (int)r.Read(2) + 1;
                for (int i = 0; i < _mixConfigs; i++) _mixChannels[i] = CountChannels(r.Read(maskBits));
            }
        }
        int assetSize = (int)r.Read(_sizeBits) + 1;
        if (headerSize + assetSize > exssSize) return false;
        if (!ParseDescriptor(ref r) || !SetOffsets(headerSize, assetSize)) return false;
        return r.Position <= headerSize * 8;
    }

    private bool ParseDescriptor(ref BitReader r)
    {
        int start = r.Position;
        int size = (int)r.Read(9) + 1;
        r.Skip(3);
        if (_staticFields)
        {
            if (r.ReadBit()) r.Skip(4);
            if (r.ReadBit()) r.Skip(24);
            if (r.ReadBit())
            {
                int text = (int)r.Read(10) + 1;
                if (r.BitsLeft < text * 8) return false;
                r.Skip(text * 8);
            }
            r.Skip(5);
            MaxSampleRate = SamplingFrequencies[(int)r.Read(4)];
            _channels = (int)r.Read(8) + 1;
            if (r.ReadBit())
            {
                int maskBits = 0;
                _embeddedStereo = _channels > 2 && r.ReadBit();
                _embedded6 = _channels > 6 && r.ReadBit();
                if (r.ReadBit())
                {
                    maskBits = ((int)r.Read(2) + 1) << 2;
                    r.Skip(maskBits);
                }
                int sets = (int)r.Read(3);
                if (sets != 0 && maskBits == 0) return false;
                Span<int> speakers = stackalloc int[8];
                for (int i = 0; i < sets; i++) speakers[i] = CountChannels(r.Read(maskBits));
                for (int i = 0; i < sets; i++)
                {
                    int n = (int)r.Read(5) + 1;
                    for (int j = 0; j < speakers[i]; j++) r.Skip(BitOperations.PopCount(r.Read(n)) * 5);
                }
            }
            else
            {
                _embeddedStereo = _embedded6 = false;
                r.Skip(3);
            }
        }
        bool drc = r.ReadBit();
        if (drc) r.Skip(8);
        if (r.ReadBit()) r.Skip(5);
        if (drc && _embeddedStereo) r.Skip(8);
        if (_mixMetadata && r.ReadBit())
        {
            r.Skip(7);
            r.Skip(r.Read(2) == 3 ? 8 : 3);
            if (r.ReadBit())
                for (int i = 0; i < _mixConfigs; i++) r.Skip(6 * _mixChannels[i]);
            else r.Skip(6 * _mixConfigs);
            int channels = _channels + (_embedded6 ? 6 : 0) + (_embeddedStereo ? 2 : 0);
            for (int i = 0; i < _mixConfigs; i++)
            {
                if (_mixChannels[i] == 0) return false;
                for (int j = 0; j < channels; j++) r.Skip(BitOperations.PopCount(r.Read(_mixChannels[i])) * 6);
            }
        }
        switch (r.Read(2))
        {
            case 0:
                int mask = ExtensionMask = (int)r.Read(12);
                if ((mask & Core) != 0)
                {
                    _coreSize = (int)r.Read(14) + 1;
                    if (r.ReadBit()) r.Skip(2);
                }
                if ((mask & Xbr) != 0) _xbrSize = (int)r.Read(14) + 1;
                if ((mask & Xxch) != 0) _xxchSize = (int)r.Read(14) + 1;
                if ((mask & X96) != 0) _x96Size = (int)r.Read(12) + 1;
                if ((mask & Lbr) != 0) ReadLbr(ref r);
                if ((mask & Xll) != 0) ReadXll(ref r);
                if ((mask & Rsv1) != 0) r.Skip(16);
                if ((mask & Rsv2) != 0) r.Skip(16);
                break;
            case 1:
                ExtensionMask = Xll;
                ReadXll(ref r);
                break;
            case 2:
                ExtensionMask = Lbr;
                ReadLbr(ref r);
                break;
            default:
                ExtensionMask = 0;
                r.Skip(22);
                if (r.ReadBit()) r.Skip(3);
                break;
        }
        if ((ExtensionMask & Xll) != 0) r.Skip(3);
        int end = start + size * 8;
        if (r.Position > end || end > r.SizeInBits) return false;
        r.Seek(end);
        return true;
    }

    private void ReadLbr(ref BitReader r)
    {
        LbrSize = (int)r.Read(14) + 1;
        if (r.ReadBit()) r.Skip(2);
    }

    private void ReadXll(ref BitReader r)
    {
        XllSize = (int)r.Read(_sizeBits) + 1;
        if (!r.ReadBit()) return;
        r.Skip(4);
        r.Skip((int)r.Read(5) + 1);
        r.Skip(_sizeBits);
    }

    private bool SetOffsets(int offset, int size)
    {
        int unused = 0;
        return Take(Core, _coreSize, ref unused) && Take(Xbr, _xbrSize, ref unused) && Take(Xxch, _xxchSize, ref unused) &&
            Take(X96, _x96Size, ref unused) && Take(Lbr, LbrSize, ref LbrOffset) && Take(Xll, XllSize, ref XllOffset);

        bool Take(int component, int bytes, ref int at)
        {
            if ((ExtensionMask & component) == 0) return true;
            at = offset;
            if (bytes > size) return false;
            offset += bytes;
            size -= bytes;
            return true;
        }
    }
}
