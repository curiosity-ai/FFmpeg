// Port of ff_ac3_parse_header (libavcodec/ac3_parser.c, ac3tab.c) (LGPL-2.1-or-later).
using SharpFF.Codec;

namespace SharpFF.Format.Mov;

/// <summary>The fields of an AC-3 or E-AC-3 frame header that containers need.</summary>
internal struct Ac3Header
{
    public const int Independent = 0, Dependent = 1, Ac3Convert = 2, Reserved = 3;
    private static ReadOnlySpan<byte> Channels => [2, 1, 2, 3, 3, 4, 4, 5];
    private static ReadOnlySpan<int> SampleRates => [48000, 44100, 32000];
    private static ReadOnlySpan<short> BitRates => [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640];

    public int BitstreamId, NumBlocks, BitRateCode, SrCode, BitstreamMode, ChannelMode, FrameSize, FrameType, SubstreamId, SampleRate, ChannelMap, ComplexityIndex;
    public long BitRate;
    public bool Lfe, ChannelMapPresent;

    /// <summary>False when the data is not a valid header.</summary>
    public static bool TryParse(ReadOnlySpan<byte> d, out Ac3Header h)
    {
        h = default;
        if (d.Length < 8) return false;
        var b = new BitReader(d);
        if (b.Read(16) != 0x0B77) return false;
        h.BitstreamId = d[5] >> 3;
        if (h.BitstreamId > 16) return false;
        h.NumBlocks = 6;
        h.BitRateCode = -1;
        if (h.BitstreamId <= 10)
        {
            b.Skip(16);
            h.SrCode = (int)b.Read(2);
            int code = (int)b.Read(6);
            if (h.SrCode == 3 || code > 37) return false;
            h.BitRateCode = code >> 1;
            b.Skip(5);
            h.BitstreamMode = (int)b.Read(3);
            h.ChannelMode = (int)b.Read(3);
            if (h.ChannelMode == 2) b.Skip(2);
            else
            {
                if ((h.ChannelMode & 1) != 0 && h.ChannelMode != 1) b.Skip(2);
                if ((h.ChannelMode & 4) != 0) b.Skip(2);
            }
            h.Lfe = b.ReadBit();
            int shift = Math.Max(h.BitstreamId, 8) - 8;
            h.SampleRate = SampleRates[h.SrCode] >> shift;
            h.BitRate = BitRates[h.BitRateCode] * 1000 >> shift;
            h.FrameSize = 2 * h.SrCode switch
            {
                0 => BitRates[h.BitRateCode] * 2,
                1 => BitRates[h.BitRateCode] * 96000 / 44100 + (code & 1),
                _ => BitRates[h.BitRateCode] * 3,
            };
            h.FrameType = Ac3Convert;
            return true;
        }
        h.FrameType = (int)b.Read(2);
        if (h.FrameType == Reserved) return false;
        h.SubstreamId = (int)b.Read(3);
        h.FrameSize = (int)(b.Read(11) + 1) << 1;
        if (h.FrameSize < 7) return false;
        h.SrCode = (int)b.Read(2);
        if (h.SrCode == 3)
        {
            int code = (int)b.Read(2);
            if (code == 3) return false;
            h.SampleRate = SampleRates[code] / 2;
        }
        else
        {
            h.NumBlocks = b.Read(2) switch { 0 => 1, 1 => 2, 2 => 3, _ => 6 };
            h.SampleRate = SampleRates[h.SrCode];
        }
        h.ChannelMode = (int)b.Read(3);
        h.Lfe = b.ReadBit();
        h.BitRate = 8L * h.FrameSize * h.SampleRate / (h.NumBlocks * 256);
        return h.ParseExtended(ref b);
    }

    /// <summary>eac3_parse_header.</summary>
    private bool ParseExtended(ref BitReader b)
    {
        if (SubstreamId != 0) return false;
        b.Skip(5);
        int programs = ChannelMode != 0 ? 1 : 2;
        for (int i = 0; i < programs; i++)
        {
            b.Skip(5);
            if (b.ReadBit()) b.Skip(8);
        }
        if (FrameType == Dependent && (ChannelMapPresent = b.ReadBit()))
        {
            ChannelMap = (int)b.Read(16);
            int n = 0; // the locations that stand for a channel pair: Lc/Rc, Lrs/Rrs, Lsd/Rsd, Lw/Rw, Lvh/Rvh, Lts/Rts
            for (int i = 0; i < 16; i++)
                if ((ChannelMap >> (15 - i) & 1) != 0) n += i is 5 or 6 or 9 or 10 or 11 or 13 ? 2 : 1;
            if (n > 16) return false;
        }
        if (b.ReadBit()) // mixing metadata
        {
            if (ChannelMode > 2)
            {
                b.Skip(2);
                if ((ChannelMode & 1) != 0) b.Skip(6);
                if ((ChannelMode & 4) != 0) b.Skip(6);
            }
            if (Lfe && b.ReadBit()) b.Skip(5);
            if (FrameType == Independent)
            {
                for (int i = 0; i < programs; i++) if (b.ReadBit()) b.Skip(6);
                if (b.ReadBit()) b.Skip(6);
                switch (b.Read(2))
                {
                    case 1: b.Skip(5); break;
                    case 2: b.Skip(12); break;
                    case 3: b.Skip((int)(b.Read(5) + 2) << 3); break;
                }
                if (ChannelMode < 2) for (int i = 0; i < programs; i++) if (b.ReadBit()) b.Skip(14);
                if (b.ReadBit()) for (int i = 0; i < NumBlocks; i++) if (NumBlocks == 1 || b.ReadBit()) b.Skip(5);
            }
        }
        if (b.ReadBit()) // informational metadata
        {
            BitstreamMode = (int)b.Read(3);
            b.Skip(2);
            if (ChannelMode == 2) b.Skip(4);
            if (ChannelMode >= 6) b.Skip(2);
            for (int i = 0; i < programs; i++) if (b.ReadBit()) b.Skip(8);
            if (SrCode != 3) b.Skip(1);
        }
        if (FrameType == Independent && NumBlocks != 6) b.Skip(1);
        if (FrameType == Ac3Convert && (NumBlocks == 6 || b.ReadBit())) b.Skip(6);
        if (b.ReadBit())
        {
            b.Skip(6 + 7);
            if (b.ReadBit() && b.BitsLeft >= 8) ComplexityIndex = (int)b.Read(8);
        }
        return true;
    }
}
