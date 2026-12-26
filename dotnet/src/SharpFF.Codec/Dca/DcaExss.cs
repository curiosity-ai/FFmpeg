// Port of libavcodec/dca_exss.c (LGPL-2.1-or-later).
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

/// <summary>DCAExssParser with its single supported asset.</summary>
internal sealed class DcaExss
{
    public struct Asset
    {
        public int Offset, Size, MaxSampleRate, ChannelsTotal, RepresentationType, ExtensionMask, HdStreamId;
        public bool OneToOneMap, EmbeddedStereo, Embedded6Ch, XllSyncPresent;
        public int CoreOffset, CoreSize, XbrOffset, XbrSize, XxchOffset, XxchSize, X96Offset, X96Size, LbrOffset, LbrSize, XllOffset, XllSize, XllDelayFrames, XllSyncOffset;
    }

    public Asset A;
    private int _sizeBits, _exssSize, _mixConfigs;
    private bool _staticFields, _mixMetadata;
    private readonly int[] _mixChannels = new int[4];

    /// <summary>ff_dca_exss_parse.</summary>
    public void Parse(ReadOnlySpan<byte> data, int size, ErrorDetection detection = default)
    {
        var gb = new BitReader(data, size);
        gb.Skip(40);
        int index = (int)gb.Read(2);
        int wide = gb.ReadBit1();
        int headerSize = (int)gb.Read(8 + 4 * wide) + 1;
        CheckCrc(detection, gb, 40, headerSize * 8, "EXSS header");
        _sizeBits = 16 + 4 * wide;
        _exssSize = (int)gb.Read(_sizeBits) + 1;
        if (_exssSize > size) throw Bad("EXSS size");
        if (_staticFields = gb.ReadBit())
        {
            gb.Skip(5);
            if (gb.ReadBit()) gb.Skip(36);
            if (gb.Read(3) != 0) throw Unsupported("multiple audio presentations");
            if (gb.Read(3) != 0) throw Unsupported("multiple audio assets");
            gb.Skip(PopCount((int)gb.Read(index + 1)) * 8);
            if (_mixMetadata = gb.ReadBit())
            {
                gb.Skip(2);
                int bits = ((int)gb.Read(2) + 1) << 2;
                _mixConfigs = (int)gb.Read(2) + 1;
                for (int i = 0; i < _mixConfigs; i++) _mixChannels[i] = CountChannels(gb.Read(bits));
            }
        }
        A.Offset = headerSize;
        A.Size = (int)gb.Read(_sizeBits) + 1;
        if (A.Offset + A.Size > _exssSize) throw Bad("EXSS asset");
        ParseDescriptor(ref gb);
        SetOffsets();
        SeekTo(ref gb, headerSize * 8, "end of EXSS header");
    }

    private void ParseXll(ref BitReader gb)
    {
        A.XllSize = (int)gb.Read(_sizeBits) + 1;
        (A.XllDelayFrames, A.XllSyncOffset) = (0, 0);
        if (A.XllSyncPresent = gb.ReadBit())
        {
            gb.Skip(4);
            int bits = (int)gb.Read(5) + 1;
            A.XllDelayFrames = (int)gb.Read(bits);
            A.XllSyncOffset = (int)gb.Read(_sizeBits);
        }
    }

    private void ParseLbr(ref BitReader gb)
    {
        A.LbrSize = (int)gb.Read(14) + 1;
        if (gb.ReadBit()) gb.Skip(2);
    }

    private void ParseDescriptor(ref BitReader gb)
    {
        int pos = gb.Position, size = (int)gb.Read(9) + 1;
        gb.Skip(3);
        if (_staticFields)
        {
            if (gb.ReadBit()) gb.Skip(4);
            if (gb.ReadBit()) gb.Skip(24);
            if (gb.ReadBit())
            {
                int text = ((int)gb.Read(10) + 1) * 8;
                if (gb.BitsLeft < text) throw Bad("asset descriptor text");
                gb.Skip(text);
            }
            gb.Skip(5);
            A.MaxSampleRate = (int)DcaTables.DcaSamplingFreqs[(int)gb.Read(4)];
            A.ChannelsTotal = (int)gb.Read(8) + 1;
            if (A.OneToOneMap = gb.ReadBit())
            {
                A.EmbeddedStereo = A.ChannelsTotal > 2 && gb.ReadBit();
                A.Embedded6Ch = A.ChannelsTotal > 6 && gb.ReadBit();
                int maskBits = 0;
                if (gb.ReadBit())
                {
                    maskBits = ((int)gb.Read(2) + 1) << 2;
                    gb.Skip(maskBits);
                }
                int sets = (int)gb.Read(3);
                if (sets != 0 && maskBits == 0) throw Bad("speaker layout mask");
                Span<int> speakers = stackalloc int[8];
                for (int i = 0; i < sets; i++) speakers[i] = CountChannels(gb.Read(maskBits));
                for (int i = 0; i < sets; i++)
                {
                    int n = (int)gb.Read(5) + 1;
                    for (int j = 0; j < speakers[i]; j++) gb.Skip(PopCount((int)gb.Read(n)) * 5);
                }
            }
            else
            {
                (A.EmbeddedStereo, A.Embedded6Ch) = (false, false);
                A.RepresentationType = (int)gb.Read(3);
            }
        }
        bool drc = gb.ReadBit();
        if (drc) gb.Skip(8);
        if (gb.ReadBit()) gb.Skip(5);
        if (drc && A.EmbeddedStereo) gb.Skip(8);
        if (_mixMetadata && gb.ReadBit())
        {
            gb.Skip(7);
            gb.Skip(gb.Read(2) == 3 ? 8 : 3);
            if (gb.ReadBit())
                for (int i = 0; i < _mixConfigs; i++) gb.Skip(6 * _mixChannels[i]);
            else gb.Skip(6 * _mixConfigs);
            int nch = A.ChannelsTotal + (A.Embedded6Ch ? 6 : 0) + (A.EmbeddedStereo ? 2 : 0);
            for (int i = 0; i < _mixConfigs; i++)
            {
                if (_mixChannels[i] == 0) throw Bad("speaker layout mask for mixing configuration");
                for (int j = 0; j < nch; j++) gb.Skip(PopCount((int)gb.Read(_mixChannels[i])) * 6);
            }
        }
        switch (gb.Read(2))
        {
            case 0:
                A.ExtensionMask = (int)gb.Read(12);
                if (Has(ExssCore))
                {
                    A.CoreSize = (int)gb.Read(14) + 1;
                    if (gb.ReadBit()) gb.Skip(2);
                }
                if (Has(ExssXbr)) A.XbrSize = (int)gb.Read(14) + 1;
                if (Has(ExssXxch)) A.XxchSize = (int)gb.Read(14) + 1;
                if (Has(ExssX96)) A.X96Size = (int)gb.Read(12) + 1;
                if (Has(ExssLbr)) ParseLbr(ref gb);
                if (Has(ExssXll)) ParseXll(ref gb);
                if (Has(ExssRsv1)) gb.Skip(16);
                if (Has(ExssRsv2)) gb.Skip(16);
                break;
            case 1:
                A.ExtensionMask = ExssXll;
                ParseXll(ref gb);
                break;
            case 2:
                A.ExtensionMask = ExssLbr;
                ParseLbr(ref gb);
                break;
            default:
                A.ExtensionMask = 0;
                gb.Skip(22);
                if (gb.ReadBit()) gb.Skip(3);
                break;
        }
        if (Has(ExssXll)) A.HdStreamId = (int)gb.Read(3);
        SeekTo(ref gb, pos + size * 8, "end of EXSS asset descriptor");
    }

    private bool Has(int bit) => (A.ExtensionMask & bit) != 0;

    private void SetOffsets()
    {
        int offs = A.Offset, left = A.Size;
        Set(ExssCore, ref A.CoreOffset, A.CoreSize);
        Set(ExssXbr, ref A.XbrOffset, A.XbrSize);
        Set(ExssXxch, ref A.XxchOffset, A.XxchSize);
        Set(ExssX96, ref A.X96Offset, A.X96Size);
        Set(ExssLbr, ref A.LbrOffset, A.LbrSize);
        Set(ExssXll, ref A.XllOffset, A.XllSize);

        void Set(int bit, ref int offset, int size)
        {
            if (!Has(bit)) return;
            offset = offs;
            if (size > left) throw Bad("extension size in EXSS asset descriptor");
            offs += size;
            left -= size;
        }
    }
}
