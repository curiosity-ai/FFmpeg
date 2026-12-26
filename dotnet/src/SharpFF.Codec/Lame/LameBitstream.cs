// Port of LAME libmp3lame/bitstream.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor, 1999-2002 Takehiro Tominaga).
namespace SharpFF.Codec.Lame;

/// <summary>
/// Writes frames. The data of a frame may begin before its header, so headers wait until the data of the frames before have filled
/// up the space in front of them.
/// </summary>
internal sealed class LameBitstream(LameConfig cfg, LameReservoir reservoir)
{
    private const int MaxHeaders = 256, MaxHeaderSize = 40;

    private readonly byte[] _headers = new byte[MaxHeaders * MaxHeaderSize];
    /// <summary>Position in the stream of each header, in bytes.</summary>
    private readonly long[] _headerPosition = new long[MaxHeaders];
    private int _firstHeader, _nextHeader;
    private long _position;
    private bool _ancillary;
    private readonly byte[] _data = new byte[4 * 4095 / 8 + 4096];

    /// <summary>Adds a frame; returns the number of bytes that are complete.</summary>
    public int Write(ReadOnlySpan<LameGranule> granules, ReadOnlySpan<bool> scfsi, bool midSide, Span<byte> output)
    {
        int frameBits = reservoir.FrameBits;
        var w = new BitWriter(_data);
        DrainInto(ref w, reservoir.DrainPrevious);
        AddHeader(granules, scfsi, midSide, frameBits);
        int start = w.Position;
        foreach (var g in granules) WriteGranule(ref w, g);
        DrainInto(ref w, reservoir.Drain);
        int bits = 8 * cfg.SideInfoLength + w.Position - start;
        w.Flush();
        reservoir.MainDataBegin += (frameBits - bits) / 8;
        reservoir.Size = reservoir.MainDataBegin * 8;
        return Emit(_data.AsSpan(0, w.BytesWritten), output);
    }

    /// <summary>Completes the last frame.</summary>
    public int Finish(Span<byte> output)
    {
        if (_firstHeader == _nextHeader && _position == 0) return 0;
        int last = (_nextHeader - 1) & (MaxHeaders - 1);
        long bytes = _headerPosition[last] - _position;
        if (bytes >= 0) bytes -= ((_nextHeader - _firstHeader) & (MaxHeaders - 1)) * cfg.SideInfoLength;
        bytes += reservoir.FrameBits / 8;
        if (bytes < 0) return 0;
        var w = new BitWriter(_data);
        DrainInto(ref w, (int)bytes * 8);
        w.Flush();
        reservoir.Size = reservoir.MainDataBegin = 0;
        return Emit(_data.AsSpan(0, w.BytesWritten), output);
    }

    /// <summary>Copies data and puts the headers where they belong. A header is only written when data follow it.</summary>
    private int Emit(ReadOnlySpan<byte> data, Span<byte> output)
    {
        int o = 0;
        while (data.Length > 0)
        {
            if (_headerPosition[_firstHeader] == _position)
            {
                _headers.AsSpan(_firstHeader * MaxHeaderSize, cfg.SideInfoLength).CopyTo(output[o..]);
                o += cfg.SideInfoLength;
                _position += cfg.SideInfoLength;
                _firstHeader = (_firstHeader + 1) & (MaxHeaders - 1);
            }
            int n = (int)Math.Min(data.Length, _headerPosition[_firstHeader] - _position);
            data[..n].CopyTo(output[o..]);
            data = data[n..];
            o += n;
            _position += n;
        }
        return o;
    }

    private void DrainInto(ref BitWriter w, int bits)
    {
        ReadOnlySpan<byte> name = "LAME"u8, version = "3.100"u8;
        for (int i = 0; i < 4 && bits >= 8; i++, bits -= 8) w.Write(8, name[i]);
        if (bits >= 32)
            for (int i = 0; i < version.Length && bits >= 8; i++, bits -= 8) w.Write(8, version[i]);
        for (; bits > 0; bits--)
        {
            w.WriteBit(_ancillary);
            _ancillary ^= !cfg.ReservoirDisabled;
        }
    }

    private void AddHeader(ReadOnlySpan<LameGranule> granules, ReadOnlySpan<bool> scfsi, bool midSide, int frameBits)
    {
        int channels = cfg.Channels;
        bool mpeg1 = cfg.Version == 1;
        var w = new BitWriter(_headers.AsSpan(_nextHeader * MaxHeaderSize, MaxHeaderSize));
        w.Write(12, cfg.SampleRate < 16000 ? 0xffeu : 0xfffu);
        w.WriteBit(mpeg1);
        w.Write(2, 1);
        w.WriteBit(true); // no checksum
        w.Write(4, (uint)reservoir.BitRateIndex);
        w.Write(2, (uint)cfg.SampleRateIndex);
        w.WriteBit(reservoir.Padding);
        w.WriteBit(false);
        w.Write(2, (uint)cfg.Stereo);
        w.Write(2, midSide ? 2u : 0);
        w.WriteBit(cfg.Settings.Copyright);
        w.WriteBit(cfg.Settings.Original);
        w.Write(2, 0);
        if (mpeg1)
        {
            w.Write(9, (uint)reservoir.MainDataBegin);
            w.Write(channels == 2 ? 3 : 5, 0);
            foreach (bool b in scfsi[..(channels * 4)]) w.WriteBit(b);
        }
        else
        {
            w.Write(8, (uint)reservoir.MainDataBegin);
            w.Write(channels, 0);
        }
        foreach (var g in granules)
        {
            ref LameSideInfo gi = ref g.Side;
            // table 14 is only a name for table 16 without values above 15
            for (int i = 0; i < 3; i++)
                if (gi.TableSelect[i] == 14) gi.TableSelect[i] = 16;
            w.Write(12, (uint)(gi.Part23Length + gi.Part2Length));
            w.Write(9, (uint)gi.BigValues / 2);
            w.Write(8, (uint)gi.GlobalGain);
            w.Write(mpeg1 ? 4 : 9, (uint)gi.ScalefacCompress);
            bool switched = g.BlockType != LameBlockType.Normal;
            w.WriteBit(switched);
            if (switched)
            {
                w.Write(2, (uint)g.BlockType);
                w.WriteBit(false);
                w.Write(5, (uint)gi.TableSelect[0]);
                w.Write(5, (uint)gi.TableSelect[1]);
                for (int i = 0; i < 3; i++) w.Write(3, (uint)gi.SubblockGain[i]);
            }
            else
            {
                for (int i = 0; i < 3; i++) w.Write(5, (uint)gi.TableSelect[i]);
                w.Write(4, (uint)gi.Region0Count);
                w.Write(3, (uint)gi.Region1Count);
            }
            if (mpeg1) w.WriteBit(gi.Preflag);
            w.WriteBit(gi.ScalefacScale);
            w.Write(1, (uint)gi.Count1TableSelect);
        }
        w.Flush();
        long position = _headerPosition[_nextHeader];
        _nextHeader = (_nextHeader + 1) & (MaxHeaders - 1);
        _headerPosition[_nextHeader] = position + frameBits / 8;
        if (_nextHeader == _firstHeader) throw new InvalidOperationException("libmp3lame: too many headers waiting");
    }

    private void WriteGranule(ref BitWriter w, LameGranule g)
    {
        ref LameSideInfo gi = ref g.Side;
        ReadOnlySpan<int> sf = gi.Scalefac;
        if (cfg.Version == 1)
        {
            int low = LameTables.SlenLow[gi.ScalefacCompress], high = LameTables.SlenHigh[gi.ScalefacCompress];
            for (int b = 0; b < g.SfbMax; b++)
                if (sf[b] != LameBitCounter.Shared) w.Write(b < g.SfbDivide ? low : high, (uint)sf[b]);
        }
        else
        {
            for (int p = 0, b = 0; p < 4; p++)
                for (int end = b + LameTables.Partitions[gi.PartitionTable + p]; b < end; b++) w.Write(gi.Slen[p], (uint)Math.Max(sf[b], 0));
        }

        int big = gi.BigValues, start1, start2 = big;
        if (g.IsShort) start1 = 3 * cfg.BandsShort[3];
        else
        {
            start1 = cfg.BandsLong[gi.Region0Count + 1];
            start2 = Math.Min(big, cfg.BandsLong[gi.Region0Count + gi.Region1Count + 2]);
        }
        start1 = Math.Min(big, start1);
        WritePairs(ref w, g, gi.TableSelect[0], 0, start1);
        WritePairs(ref w, g, gi.TableSelect[1], start1, start2);
        WritePairs(ref w, g, gi.TableSelect[2], start2, big);
        WriteQuads(ref w, g, gi.Count1TableSelect + 32, big, gi.Count1);
    }

    private static void WritePairs(ref BitWriter w, LameGranule g, int table, int start, int end)
    {
        if (table == 0 || end <= start) return;
        ref readonly var h = ref LameTables.Huffman[table];
        ReadOnlySpan<ushort> codes = h.Codes;
        ReadOnlySpan<byte> lengths = h.Lengths;
        int linBits = h.LinBits, width = h.Width;
        ReadOnlySpan<int> q = g.Quant.AsSpan(start, end - start);
        ReadOnlySpan<float> xr = g.Xr.AsSpan(start, end - start);
        for (int i = 0; i + 1 < q.Length; i += 2)
        {
            int x = q[i], y = q[i + 1], extra = 0, signs = 0;
            uint ext = 0;
            // after the code: the rest of a large value and the sign, for each of both
            if (x != 0)
            {
                if (linBits != 0 && x >= 15)
                {
                    ext = (uint)(x - 15);
                    extra = linBits;
                    x = 15;
                }
                ext = ext << 1 | (xr[i] < 0 ? 1u : 0);
                extra++;
                signs++;
            }
            if (y != 0)
            {
                if (linBits != 0 && y >= 15)
                {
                    ext = ext << linBits | (uint)(y - 15);
                    extra += linBits;
                    y = 15;
                }
                ext = ext << 1 | (xr[i + 1] < 0 ? 1u : 0);
                extra++;
                signs++;
            }
            int c = x * width + y;
            // the lengths include the signs
            w.Write(lengths[c] - signs, codes[c]);
            w.Write(extra, ext);
        }
    }

    private static void WriteQuads(ref BitWriter w, LameGranule g, int table, int start, int end)
    {
        ref readonly var h = ref LameTables.Huffman[table];
        ReadOnlySpan<int> q = g.Quant.AsSpan(start, end - start);
        ReadOnlySpan<float> xr = g.Xr.AsSpan(start, end - start);
        for (; q.Length >= 4 && xr.Length >= 4; q = q[4..], xr = xr[4..])
        {
            uint signs = 0;
            int p = 0;
            for (int k = 0; k < 4; k++)
            {
                p = p * 2 + q[k];
                if (q[k] != 0) signs = signs << 1 | (xr[k] < 0 ? 1u : 0);
            }
            // lengths with signs as well, and codes with zeros in their place
            w.Write(h.Lengths[p], h.Codes[p] + signs);
        }
    }
}
