// Port of libavformat/dtsdec.c and dtshddec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Dca;
using SharpFF.Util;

namespace SharpFF.Format.MiscAudio;

internal static class DtsProbe
{
    public static int Probe(ReadOnlySpan<byte> d)
    {
        uint state = uint.MaxValue;
        Span<int> markers = stackalloc int[64];
        markers.Clear();
        int exssMarkers = 0, exssNext = 0, diffCount = 1;
        long diff = 0;
        Span<byte> tmp = stackalloc byte[32];
        for (int pos = Math.Min(4096, d.Length); pos < d.Length - 2; pos += 2)
        {
            state = state << 16 | BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
            if (pos >= 4)
            {
                short a = BinaryPrimitives.ReadInt16LittleEndian(d[pos..]), b = BinaryPrimitives.ReadInt16LittleEndian(d[(pos - 4)..]);
                if (a != 0 || b != 0)
                {
                    diff += Math.Abs(a - b);
                    diffCount++;
                }
            }
            int marker;
            if (state == DcaConst.SyncSubstream)
            {
                if (pos < exssNext) continue;
                tmp.Clear();
                d[(pos - 2)..Math.Min(d.Length, pos + 10)].CopyTo(tmp);
                var gb = new BitReader(tmp, 12);
                gb.Skip(42);
                int wide = gb.ReadBit1(), header = (int)gb.Read(8 + 4 * wide) + 1, frame = (int)gb.Read(16 + 4 * wide) + 1;
                if ((header & 3) != 0 || (frame & 3) != 0 || header < 16 || frame < header || pos - 2 + header > d.Length) continue;
                if (Crc.Crc16Ccitt.Update(0xffff, d.Slice(pos + 3, header - 5)) != 0) continue;
                exssMarkers = pos == exssNext ? exssMarkers + 1 : Math.Max(1, exssMarkers - 1);
                exssNext = pos + frame;
                continue;
            }
            if (state is not (DcaConst.SyncCoreBe or DcaConst.SyncCoreLe or DcaConst.SyncCore14BBe or DcaConst.SyncCore14BLe)) continue;
            int next = pos + 4 <= d.Length ? BinaryPrimitives.ReadUInt16BigEndian(d[(pos + 2)..]) : pos + 3 <= d.Length ? d[pos + 2] << 8 : 0;
            if (state == DcaConst.SyncCoreBe && (next & 0xFC00) == 0xFC00) marker = 0;
            else if (state == DcaConst.SyncCoreLe && (next & 0x00FC) == 0x00FC) marker = 1;
            else if (state == DcaConst.SyncCore14BBe && (next & 0xFFF0) == 0x07F0) marker = 2;
            else if (state == DcaConst.SyncCore14BLe && (next & 0xF0FF) == 0xF007) marker = 3;
            else continue;
            tmp.Clear();
            d[(pos - 2)..Math.Min(d.Length, pos + 18)].CopyTo(tmp);
            if (DcaCoreHeader.TryParse(tmp, out var h)) markers[marker + 4 * h.SrCode]++;
        }
        if (exssMarkers > 3) return 51;
        int sum = 0, max = 0;
        for (int i = 0; i < markers.Length; i++)
        {
            sum += markers[i];
            if (markers[max] < markers[i]) max = i;
        }
        return markers[max] > 3 && d.Length / markers[max] < 32 * 1024 && markers[max] * 4 > sum * 3 && diff / diffCount > 600 ? 51 : 0;
    }
}

internal sealed class DtsHdDemuxer : Demuxer
{
    private const ulong AuprHdr = 0x415550522D484452, StrmData = 0x5354524D44415441, FileInfo = 0x46494C45494E464F, DtsHdHdr = 0x4454534844484452;
    private long _dataEnd;

    public static int Probe(ReadOnlySpan<byte> d) => d.Length >= 8 && BinaryPrimitives.ReadUInt64BigEndian(d) == DtsHdHdr ? 100 : 0;
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public override void ReadHeader()
    {
        var st = NewStream();
        st.Par.CodecType = MediaType.Audio;
        st.Par.CodecId = CodecId.Dts;
        st.NeedParsing = ParseMode.FullRaw;
        long dataStart = 0;
        while (true)
        {
            ulong type = IO.ReadU64BE(), size = IO.ReadU64BE();
            if (IO.Eof) break;
            if (size is < 4 or > 1UL << 61) throw SharpFFException.InvalidData($"DTS-HD chunk size {size}");
            long next = IO.Position + (long)size;
            bool skip = true; // the chunk ends beyond the end of the file: an error only where C checks it
            switch (type)
            {
                case StrmData:
                    dataStart = IO.Position;
                    _dataEnd = next;
                    if (!IO.CanSeek) goto found;
                    break;
                case AuprHdr:
                    if (size < 21) throw SharpFFException.InvalidData("DTS-HD AUPR-HDR size");
                    IO.Skip(3);
                    st.Par.SampleRate = (int)IO.ReadU24BE();
                    if (st.Par.SampleRate == 0) throw SharpFFException.InvalidData("DTS-HD sample rate");
                    st.Duration = IO.ReadU32BE() * (long)IO.ReadU16BE();
                    long samples = (long)IO.ReadU32BE() << 8;
                    samples |= IO.ReadByte();
                    st.Par.ChannelLayout = ChannelLayout.Unspecified(DcaConst.CountChannels(IO.ReadU16BE()));
                    st.Par.InitialPadding = IO.ReadU16BE();
                    st.Par.TrailingPadding = (int)Math.Max(st.Duration - samples - st.Par.InitialPadding, 0);
                    st.StartTime = st.State.StartSkipSamples = st.Par.InitialPadding;
                    st.State.FirstDiscardSample = samples + st.Par.InitialPadding;
                    st.State.LastDiscardSample = st.Duration;
                    skip = false;
                    break;
                case FileInfo:
                    if (size > int.MaxValue) break;
                    if (IO.Remaining((long)size) < (long)size)
                    {   // C reads what there is, and then skips the size of the whole chunk
                        IO.Skip(IO.Remaining((long)size));
                        next = IO.Position + (long)size;
                        break;
                    }
                    var value = IO.ReadBytes((int)size);
                    value[^1] = 0;
                    Meta.Set(Metadata, "fileinfo", Encoding.UTF8.GetString(value.AsSpan(0, value.AsSpan().IndexOf((byte)0))));
                    break;
            }
            if (!IO.TrySkip(next - IO.Position) && skip) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
        }
        if (_dataEnd == 0) throw new SharpFFException(ErrorCode.EndOfFile, "DTS-HD file without STRMDATA");
        IO.Seek(dataStart);
    found:
        if (st.Par.SampleRate != 0) st.SetTimeBase(1, st.Par.SampleRate);
    }

    public override bool ReadPacket(Packet pkt)
    {
        int size = (int)Math.Min(_dataEnd - IO.Position, 1024);
        if (size <= 0 || !IO.ReadPacket(pkt, size)) return false;
        pkt.StreamIndex = 0;
        return true;
    }
}
