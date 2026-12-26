// Port of libavcodec/bsf/aac_adtstoasc.c and libavcodec/mpeg4audio_copy_pce.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>
/// The aac_adtstoasc bitstream filter: strips the ADTS header of each packet and attaches the AudioSpecificConfig built from the
/// first one as <see cref="PacketSideDataType.NewExtradata"/>. Muxers of formats that carry raw AAC (MOV, Matroska, FLV) keep one
/// instance per stream and call <see cref="Filter"/> on every packet.
/// </summary>
public sealed class AdtsToAsc
{
    /// <summary>MAX_PCE_SIZE.</summary>
    internal const int MaxPceSize = 320;
    private readonly bool _hasExtraData;
    private bool _firstFrameDone;

    /// <param name="extraData">Extradata of the input stream; empty for ADTS. Invalid configurations throw.</param>
    public AdtsToAsc(ReadOnlySpan<byte> extraData)
    {
        _hasExtraData = !extraData.IsEmpty;
        if (_hasExtraData && !Mpeg4AudioConfig.TryParse(extraData, true, out _)) throw SharpFFException.InvalidData("Error parsing AudioSpecificConfig extradata!");
    }

    /// <summary>True when the packet starts with an ADTS sync word, i.e. a stream without extradata needs this filter.</summary>
    public static bool IsAdts(ReadOnlySpan<byte> data) => data.Length > 2 && data[0] == 0xff && data[1] >> 4 == 0xf;

    /// <summary>Converts the packet in place (no copy).</summary>
    public void Filter(Packet pkt)
    {
        ReadOnlySpan<byte> d = pkt.Data;
        if (_hasExtraData && d.Length >= 2 && !(d[0] == 0xff && d[1] >> 4 == 0xf)) return;
        if (d.Length < AdtsHeader.Size) throw SharpFFException.InvalidData("Input packet too small");
        if (!AdtsHeader.TryParse(d, out var hdr)) throw SharpFFException.InvalidData("Error parsing ADTS frame header!");
        if (hdr.HasCrc && hdr.FrameCount > 1) throw SharpFFException.NotSupported("Multiple RDBs per frame with CRC");
        int strip = AdtsHeader.Size + (hdr.HasCrc ? 2 : 0);
        if (d.Length <= strip) throw SharpFFException.InvalidData("Input packet too small");
        pkt.TrimStart(strip);
        if (_firstFrameDone) return;

        Span<byte> pce = stackalloc byte[MaxPceSize];
        int pceSize = 0;
        if (hdr.ChannelConfig == 0)
        {
            if (pkt.Data[0] >> 5 != 5) throw SharpFFException.NotSupported("PCE-based channel configuration without PCE as first syntax element");
            pceSize = CopyPce(pkt.Data, 3, pce, false, out int end) / 8;
            if (end > pkt.Size * 8) throw SharpFFException.InvalidData("Truncated program configuration element");
            pkt.TrimStart(end / 8);
        }
        var extra = new byte[2 + pceSize];
        var bw = new BitWriter(extra);
        bw.Write(5, (uint)hdr.ObjectType);
        bw.Write(4, (uint)hdr.SamplingIndex);
        bw.Write(4, (uint)hdr.ChannelConfig);
        bw.Write(3, 0); // 1024 samples, no core coder, no extension
        bw.Flush();
        pce[..pceSize].CopyTo(extra.AsSpan(2));
        pkt.SetSideData(PacketSideDataType.NewExtradata, extra);
        _firstFrameDone = true;
    }

    private static uint Copy(ref BitWriter w, ref BitReader r, int bits)
    {
        uint v = r.Read(bits);
        w.Write(bits, v);
        return v;
    }

    /// <summary>ff_copy_pce_data: copies a program_config_element after its 3-bit id; returns the number of bits written behind the prefix.</summary>
    /// <param name="src">Data that contains the element.</param>
    /// <param name="position">Bit position in src behind the element's id.</param>
    /// <param name="dst">Receives the element, at least 320 bytes.</param>
    /// <param name="writeId">Start dst with the 3-bit ID_PCE.</param>
    /// <param name="end">Bit position in src behind the element; may exceed the data when it is truncated.</param>
    public static int CopyPce(ReadOnlySpan<byte> src, int position, Span<byte> dst, bool writeId, out int end)
    {
        var r = new BitReader(src);
        var w = new BitWriter(dst);
        r.Skip(position);
        if (writeId) w.Write(3, 5);
        int offset = w.Position;
        CopyPce(ref w, ref r);
        end = r.Position;
        w.Flush();
        return w.Position - offset;
    }

    /// <summary>ff_copy_pce_data on open bit streams: the comment is byte-aligned separately in source and destination.</summary>
    public static void CopyPce(ref BitWriter w, ref BitReader r)
    {
        Copy(ref w, ref r, 10); // tag, object type, frequency
        uint five = Copy(ref w, ref r, 4) + Copy(ref w, ref r, 4) + Copy(ref w, ref r, 4); // front, side, back
        uint four = Copy(ref w, ref r, 2) + Copy(ref w, ref r, 3); // LFE, data
        five += Copy(ref w, ref r, 4); // coupling
        if (Copy(ref w, ref r, 1) != 0) Copy(ref w, ref r, 4); // mono mixdown
        if (Copy(ref w, ref r, 1) != 0) Copy(ref w, ref r, 4); // stereo mixdown
        if (Copy(ref w, ref r, 1) != 0) Copy(ref w, ref r, 3); // matrix mixdown
        int bits = (int)(five * 5 + four * 4);
        for (; bits > 16; bits -= 16) Copy(ref w, ref r, 16);
        if (bits != 0) Copy(ref w, ref r, bits);
        w.AlignToByte();
        r.AlignToByte();
        for (uint comment = Copy(ref w, ref r, 8); comment > 0; comment--) Copy(ref w, ref r, 8);
    }
}
