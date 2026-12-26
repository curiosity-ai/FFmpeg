// Port of libavcodec/ac3_parser.c (header parsing) and ac3_parser_internal.h (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Ac3;

/// <summary>EAC3FrameType.</summary>
public enum Eac3FrameType { Independent, Dependent, Ac3Convert, Reserved }

/// <summary>AC3ParseError; Unsupported and Invalid stand for AVERROR_PATCHWELCOME and AVERROR_INVALIDDATA.</summary>
internal enum Ac3Error { None, Sync, BitstreamId, SampleRate, FrameSize, FrameType, Crc, ChannelMap, Unsupported, Invalid }

[InlineArray(2)]
public struct IntPair { private int _e; }

/// <summary>AC3HeaderInfo.</summary>
public struct Ac3Header
{
    internal const int Size = 7;
    internal const int SrCodeReduced = 3;

    public int SrCode, BitstreamId, BitstreamMode, ChannelMode, SubstreamId;
    public bool LfeOn;
    public Eac3FrameType FrameType;
    public int CenterMixLevel, SurroundMixLevel, ChannelMap, NumBlocks, DolbySurroundMode;
    public int SrShift, SampleRate, BitRate, Channels, FrameSize, Ac3BitRateCode;
    public ulong ChannelLayout;
    public IntPair DialogNormalization, CompressionExists, HeavyDynamicRange;
    public int CenterMixLevelLtRt, SurroundMixLevelLtRt, DolbyHeadphoneMode, DolbySurroundExMode, LfeMixLevel, PreferredDownmix, ExtensionTypeA, ComplexityIndexTypeA;
    public bool LfeMixLevelExists;

    /// <summary>ff_ac3_channel_layout_tab.</summary>
    public static ReadOnlySpan<ushort> LayoutMasks => [0x3, 0x4, 0x3, 0x7, 0x103, 0x107, 0x603, 0x607];
    private static ReadOnlySpan<int> Rates => [48000, 44100, 32000];

    /// <summary>ff_ac3_find_syncword: offset of the first sync word, or -1. data must be padded by one byte.</summary>
    internal static int FindSyncWord(ReadOnlySpan<byte> data, int size)
    {
        for (int i = 1; i < size; i += 2)
        {
            if (data[i] is not (0x77 or 0x0B)) continue;
            if ((data[i] ^ data[i - 1]) == (0x77 ^ 0x0B)) return i - 1;
            if (i + 1 < data.Length && (data[i] ^ data[i + 1]) == (0x77 ^ 0x0B)) return i;
        }
        return -1;
    }

    /// <summary>avpriv_ac3_parse_header.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out Ac3Header h)
    {
        var br = new BitReader(data);
        return Parse(ref br, out h) == Ac3Error.None;
    }

    /// <summary>ff_ac3_parse_header; leaves the reader after the bit stream information.</summary>
    internal static Ac3Error Parse(ref BitReader br, out Ac3Header h)
    {
        h = default;
        if (br.Read(16) != 0x0B77) return Ac3Error.Sync;
        h.BitstreamId = (int)br.Peek(29) & 0x1F; // distinguishes AC-3 and E-AC-3
        if (h.BitstreamId > 16) return Ac3Error.BitstreamId;
        h.NumBlocks = 6;
        h.Ac3BitRateCode = -1;
        h.CenterMixLevel = 5;   // -4.5 dB
        h.SurroundMixLevel = 6; // -6.0 dB

        if (h.BitstreamId <= 10)
        {
            br.Skip(16); // crc1
            h.SrCode = (int)br.Read(2);
            if (h.SrCode == 3) return Ac3Error.SampleRate;
            int code = (int)br.Read(6);
            if (code > 37) return Ac3Error.FrameSize;
            h.Ac3BitRateCode = code >> 1;
            br.Skip(5);
            h.BitstreamMode = (int)br.Read(3);
            h.ChannelMode = (int)br.Read(3);
            if (h.ChannelMode == 2) h.DolbySurroundMode = (int)br.Read(2);
            else
            {
                if ((h.ChannelMode & 1) != 0 && h.ChannelMode != 1) h.CenterMixLevel = ((ReadOnlySpan<byte>)[4, 5, 6, 5])[(int)br.Read(2)];
                if ((h.ChannelMode & 4) != 0) h.SurroundMixLevel = ((ReadOnlySpan<byte>)[4, 6, 7, 6])[(int)br.Read(2)];
            }
            h.LfeOn = br.ReadBit();
            h.SrShift = Math.Max(h.BitstreamId, 8) - 8;
            h.SampleRate = Rates[h.SrCode] >> h.SrShift;
            h.BitRate = Ac3Tables.BitRate[h.Ac3BitRateCode] * 1000 >> h.SrShift;
            h.Channels = Ac3Tables.Channels[h.ChannelMode] + (h.LfeOn ? 1 : 0);
            h.FrameSize = Ac3Tables.FrameSize[code * 3 + h.SrCode] * 2;
            h.FrameType = Eac3FrameType.Ac3Convert;
            h.ParseAc3(ref br);
        }
        else
        {
            h.FrameType = (Eac3FrameType)br.Read(2);
            if (h.FrameType == Eac3FrameType.Reserved) return Ac3Error.FrameType;
            h.SubstreamId = (int)br.Read(3);
            h.FrameSize = (int)(br.Read(11) + 1) << 1;
            if (h.FrameSize < Size) return Ac3Error.FrameSize;
            h.SrCode = (int)br.Read(2);
            if (h.SrCode == 3)
            {
                int code2 = (int)br.Read(2);
                if (code2 == 3) return Ac3Error.SampleRate;
                h.SampleRate = Rates[code2] / 2;
                h.SrShift = 1;
            }
            else
            {
                h.NumBlocks = ((ReadOnlySpan<byte>)[1, 2, 3, 6])[(int)br.Read(2)];
                h.SampleRate = Rates[h.SrCode];
            }
            h.ChannelMode = (int)br.Read(3);
            h.LfeOn = br.ReadBit();
            h.BitRate = (int)(8L * h.FrameSize * h.SampleRate / (h.NumBlocks * 256));
            h.Channels = Ac3Tables.Channels[h.ChannelMode] + (h.LfeOn ? 1 : 0);
            var err = h.ParseEac3(ref br);
            if (err != Ac3Error.None) return err;
        }
        h.ChannelLayout = LayoutMasks[h.ChannelMode] | (h.LfeOn ? 0x8UL : 0);
        return Ac3Error.None;
    }

    private void ParseVolume(ref BitReader br, int i)
    {
        DialogNormalization[i] = -(int)br.Read(5);
        CompressionExists[i] = br.ReadBit1();
        if (CompressionExists[i] != 0) HeavyDynamicRange[i] = (int)br.Read(8);
    }

    private static void SkipIf(ref BitReader br, int n) { if (br.ReadBit()) br.Skip(n); }

    /// <summary>ac3_parse_header: the rest of the bsi, twice for dual mono.</summary>
    private void ParseAc3(ref BitReader br)
    {
        for (int i = 0; i < (ChannelMode != 0 ? 1 : 2); i++)
        {
            ParseVolume(ref br, i);
            SkipIf(ref br, 8); // language code
            SkipIf(ref br, 7); // audio production information
        }
        br.Skip(2); // copyright, original bitstream
        if (BitstreamId != 6)
        {
            SkipIf(ref br, 14); // timecode1
            SkipIf(ref br, 14); // timecode2
        }
        else
        {
            if (br.ReadBit())
            {
                PreferredDownmix = (int)br.Read(2);
                CenterMixLevelLtRt = (int)br.Read(3);
                SurroundMixLevelLtRt = Math.Clamp((int)br.Read(3), 3, 7);
                CenterMixLevel = (int)br.Read(3);
                SurroundMixLevel = Math.Clamp((int)br.Read(3), 3, 7);
            }
            if (br.ReadBit())
            {
                DolbySurroundExMode = (int)br.Read(2);
                DolbyHeadphoneMode = (int)br.Read(2);
                br.Skip(10); // adconvtyp, xbsi2, encinfo
            }
        }
        if (br.ReadBit()) br.Skip(8 * ((int)br.Read(6) + 1)); // additional bitstream info
    }

    /// <summary>eac3_parse_header.</summary>
    private Ac3Error ParseEac3(ref BitReader br)
    {
        if (SubstreamId != 0) return Ac3Error.FrameType;
        br.Skip(5); // bitstream id
        int programs = ChannelMode != 0 ? 1 : 2;
        for (int i = 0; i < programs; i++) ParseVolume(ref br, i);

        if (FrameType == Eac3FrameType.Dependent && br.ReadBit())
        {
            ulong layout = 0;
            int map = (int)br.Read(16);
            for (int i = 0; i < 16; i++)
                if ((map & 1 << (15 - i)) != 0) layout |= Ac3Tables.ChannelMapLocations[2 * i + 1];
            if (BitOperations.PopCount(layout) > 16) return Ac3Error.ChannelMap;
            ChannelMap = map;
        }

        if (br.ReadBit()) // mixing metadata
        {
            if (ChannelMode > 2)
            {
                PreferredDownmix = (int)br.Read(2);
                if ((ChannelMode & 1) != 0)
                {
                    CenterMixLevelLtRt = (int)br.Read(3);
                    CenterMixLevel = (int)br.Read(3);
                }
                if ((ChannelMode & 4) != 0)
                {
                    SurroundMixLevelLtRt = Math.Clamp((int)br.Read(3), 3, 7);
                    SurroundMixLevel = Math.Clamp((int)br.Read(3), 3, 7);
                }
            }
            if (LfeOn && (LfeMixLevelExists = br.ReadBit())) LfeMixLevel = (int)br.Read(5);
            if (FrameType == Eac3FrameType.Independent) // info for mixing with other streams and substreams
            {
                for (int i = 0; i < programs; i++) SkipIf(ref br, 6); // program scale factor
                SkipIf(ref br, 6); // external program scale factor
                switch (br.Read(2)) // mixing parameter data
                {
                    case 1: br.Skip(5); break;
                    case 2: br.Skip(12); break;
                    case 3: br.Skip(((int)br.Read(5) + 2) << 3); break;
                }
                if (ChannelMode < 2)
                    for (int i = 0; i < programs; i++) SkipIf(ref br, 14); // pan information
                if (br.ReadBit()) // mixing configuration information
                    for (int i = 0; i < NumBlocks; i++)
                        if (NumBlocks == 1 || br.ReadBit()) br.Skip(5);
            }
        }

        if (br.ReadBit()) // informational metadata
        {
            BitstreamMode = (int)br.Read(3);
            br.Skip(2); // copyright, original bitstream
            if (ChannelMode == 2)
            {
                DolbySurroundMode = (int)br.Read(2);
                DolbyHeadphoneMode = (int)br.Read(2);
            }
            if (ChannelMode >= 6) DolbySurroundExMode = (int)br.Read(2);
            for (int i = 0; i < programs; i++) SkipIf(ref br, 8); // mix level, room type, A/D converter type
            if (SrCode != SrCodeReduced) br.Skip(1); // source sample rate code
        }
        if (FrameType == Eac3FrameType.Independent && NumBlocks != 6) br.Skip(1); // converter synchronization flag
        if (FrameType == Eac3FrameType.Ac3Convert && (NumBlocks == 6 || br.ReadBit())) br.Skip(6); // original frame size code

        if (br.ReadBit()) // additional bitstream info
        {
            int count = (int)br.Read(6) + 1;
            for (int i = 0; i < count; i++)
            {
                if (i != 0) { br.Skip(8); continue; }
                br.Skip(7);
                ExtensionTypeA = br.ReadBit1(); // flag_ec3_extension_type_a: Atmos
                if (ExtensionTypeA == 0) continue;
                ComplexityIndexTypeA = (int)br.Read(8);
                i++;
            }
        }
        return Ac3Error.None;
    }
}
