// Port of libavformat/apvdec.c, apvenc.c and apv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Apv;
using SharpFF.Util;

namespace SharpFF.Format.MoreVideo;

internal sealed class ApvDemuxer : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoTimestamps;

    /// <summary>apv_extract_header_info.</summary>
    private static bool ValidHeader(ReadOnlySpan<byte> d)
    {
        Span<byte> h = stackalloc byte[32]; // reading past the end gives zeros
        h.Clear();
        d[..Math.Min(d.Length, 32)].CopyTo(h);
        int type = h[0], p = 4;
        if (h[3] != 0) return false;
        if (type == ApvUnit.AccessUnitInformation)
        {
            if (h[4] == 0 && h[5] == 0 || !ApvUnit.IsFrame(h[6]) || h[9] != 0) return false;
            p = 10;
        }
        else if (type != ApvUnit.PrimaryFrame) return false;
        if ((h[p + 2] & 7) != 0) return false;
        int width = h[p + 3] << 16 | h[p + 4] << 8 | h[p + 5], height = h[p + 6] << 16 | h[p + 7] << 8 | h[p + 8], depth = h[p + 9] & 15;
        return width is >= 1 and <= 65536 && height is >= 1 and <= 65536 && depth <= 8 && (depth & 1) == 0 && h[p + 11] == 0;
    }

    private static bool ValidSizes(ReadOnlySpan<byte> d) =>
        BinaryPrimitives.ReadUInt32BigEndian(d) >= 24 && BinaryPrimitives.ReadUInt32BigEndian(d[4..]) == ApvFrameHeader.Signature && BinaryPrimitives.ReadUInt32BigEndian(d[8..]) >= 16;

    public static int Probe(ReadOnlySpan<byte> d) => d.Length >= 28 && ValidSizes(d) && ValidHeader(d[12..]) ? 100 : 0;

    public override void ReadHeader()
    {
        var d = IO.Peek(12);
        if (d.Length < 12 || !ValidSizes(d)) throw SharpFFException.InvalidData("invalid APV header");
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Apv, ParseMode.Headers);
        var rate = MoreVideoOptions.FrameRate(Options, 30);
        st.AvgFrameRate = rate;
        st.SetTimeBase(rate.Den, rate.Num);
    }

    public override bool ReadPacket(Packet pkt)
    {
        uint size = IO.ReadU32BE();
        if (size == 0 && IO.Eof) return false;
        if (size is < 24 or > 1 << 26) throw SharpFFException.InvalidData($"APV AU has invalid size: {size}");
        if (!IO.ReadPacket(pkt, (int)size)) return false;
        pkt.Position -= 4;
        pkt.Flags = PacketFlags.Key;
        pkt.StreamIndex = 0;
        if (pkt.Size < 4 || BinaryPrimitives.ReadUInt32BigEndian(pkt.Data) != ApvFrameHeader.Signature) throw SharpFFException.InvalidData("APV AU has invalid signature.");
        return true;
    }
}

internal sealed class ApvMuxer : Muxer
{
    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != CodecId.Apv) throw SharpFFException.InvalidArgument("apv muxer supports only one APV stream");
    }

    public override void WritePacket(Packet pkt)
    {
        IO.WriteU32BE((uint)pkt.Size);
        IO.Write(pkt.Data);
    }
}

/// <summary>APVDecoderConfigurationRecord: the distinct frame headers of every unit type.</summary>
internal sealed class ApvConfig
{
    private readonly record struct FrameInfo(int Profile, int Level, int Band, int Width, int Height, int Format, int Depth, int CaptureTimeDistance,
        bool ColorDescription, int Primaries, int Transfer, int Matrix, bool FullRange);

    private readonly List<(int Type, List<FrameInfo> Frames)> _entries = [];
    private readonly ApvFrameHeader _header = new();

    /// <summary>ff_isom_parse_apvc.</summary>
    public void Add(ReadOnlySpan<byte> accessUnit)
    {
        if (accessUnit.Length < 8) return;
        try
        {
            var units = ApvFrameHeader.Open(accessUnit);
            // C reads all units before it uses the first
            for (var r = units; !r.IsEmpty;)
            {
                var u = ApvFrameHeader.NextUnit(ref r, out int t);
                if (ApvUnit.IsFrame(t)) _header.Read(u);
            }
            while (!units.IsEmpty)
            {
                var unit = ApvFrameHeader.NextUnit(ref units, out int type);
                if (!ApvUnit.IsFrame(type)) continue;
                var h = _header;
                h.Read(unit);
                if ((h.BitDepth & 1) != 0) break;
                bool c = h.ColorDescription;
                var info = new FrameInfo(h.Profile, h.Level, h.Band, h.Width, h.Height, h.ChromaFormat, h.BitDepth, h.CaptureTimeDistance, c,
                    c ? h.ColorPrimaries : 0, c ? h.TransferCharacteristics : 0, c ? h.MatrixCoefficients : 0, c && h.FullRange);
                int i = _entries.FindIndex(e => e.Type == type);
                if (i < 0) _entries.Add((type, [info]));
                else if (!_entries[i].Frames.Contains(info))
                {
                    if (_entries[i].Frames.Count == 255) return;
                    _entries[i].Frames.Add(info);
                }
            }
        }
        catch (SharpFFException e)
        {
            Log.Error("Failed to parse access unit: " + e.Message);
        }
    }

    /// <summary>ff_isom_write_apvc.</summary>
    public void Write(IOWriter io)
    {
        io.WriteByte(1);
        io.WriteByte((byte)_entries.Count);
        foreach (var (type, frames) in _entries)
        {
            io.WriteByte((byte)type);
            io.WriteByte((byte)frames.Count);
            foreach (var f in frames)
            {
                io.WriteByte((byte)((f.ColorDescription ? 2 : 0) | 1));
                io.WriteByte((byte)f.Profile);
                io.WriteByte((byte)f.Level);
                io.WriteByte((byte)f.Band);
                io.WriteU32BE((uint)f.Width);
                io.WriteU32BE((uint)f.Height);
                io.WriteByte((byte)(f.Format << 4 | f.Depth - 8));
                io.WriteByte((byte)f.CaptureTimeDistance);
                if (!f.ColorDescription) continue;
                io.WriteByte((byte)f.Primaries);
                io.WriteByte((byte)f.Transfer);
                io.WriteByte((byte)f.Matrix);
                io.WriteByte((byte)(f.FullRange ? 0x80 : 0));
            }
        }
    }
}
