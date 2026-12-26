// Port of the mpegtsraw demuxer of libavformat/mpegts.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

internal sealed partial class MpegTsDemuxer
{
    private const int MaxPacketReadahead = 128 * 1024 / 188;
    private bool _computePcr;
    private long _curPcr, _pcrIncrement;

    /// <summary>parse_pcr: the clock reference in units of 27 MHz, or -1.</summary>
    private static long ParsePcr(ReadOnlySpan<byte> p) =>
        p.Length < 12 || (p[3] >> 4 & 3) <= 1 || p[4] < 7 || (p[5] & 0x10) == 0 ? -1 :
            ((long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(p[6..]) << 1 | (long)(p[10] >> 7)) * 300 + ((p[10] & 1) << 8 | p[11]);

    /// <summary>read_packet: finds the next packet and returns it without consuming it; false at the end.</summary>
    private bool PeekRaw(out ReadOnlySpan<byte> p)
    {
        while (true)
        {
            if (_rawSize == DvhsPacketSize) IO.Skip(4);
            p = IO.Peek(PacketSize);
            if (p.Length < PacketSize)
            {
                IO.Skip(p.Length);
                return false;
            }
            if (p[0] == Sync) return true;
            long pos = IO.Position + PacketSize;
            bool shifted = p[0] == 0x80 && p[12] == Sync;
            IO.Seek(pos);
            if (!Resync(_rawSize, shifted)) return false;
        }
    }

    private void SkipRaw() => IO.Skip(_rawSize == DvhsPacketSize ? PacketSize : _rawSize);

    private void ReadRawHeader(long start)
    {
        IO.Release();
        IO.Keep((int)Math.Clamp(ProbeSize, _resyncSize, 1 << 28));
        _computePcr = Options.GetInt("compute_pcr", 0) != 0;
        var st = NewStream();
        st.SetTimeBase(1, 27000000, 60);
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Data, CodecId.Mpegts);
        IO.Skip(IO.Peek(ProbeBuffer).Length); // C goes on behind the data that get_packet_size read
        // two clock references are enough to estimate the bit rate
        int pcrPid = -1, packets = 0;
        long first = -1, last;
        while (true)
        {
            if (!PeekRaw(out var p)) throw SharpFFException.InvalidData("no pair of clock references");
            int pid = (p[1] << 8 | p[2]) & 0x1fff;
            long pcr = pcrPid == -1 || pcrPid == pid ? ParsePcr(p) : -1;
            SkipRaw();
            if (pcr >= 0)
            {
                pcrPid = pid;
                if (first >= 0 && pcr > first) { last = pcr; break; }
                if (first >= 0) Log.Warn($"invalid pcr pair {first} >= {pcr}");
                first = pcr;
            }
            packets++;
        }
        _pcrIncrement = last - first;
        _curPcr = first - _pcrIncrement * (packets - 1);
        BitRate = st.Par.BitRate = PacketSize * 8 * 27000000L / _pcrIncrement;
        st.StartTime = _curPcr;
        IO.Release();
        try { IO.Seek(start); }
        catch (SharpFFException) when (!IO.CanSeek) { }
    }

    private bool ReadRawPacket(Packet pkt)
    {
        if (!PeekRaw(out var p)) return false;
        p.CopyTo(pkt.Alloc(PacketSize));
        (pkt.StreamIndex, pkt.Position) = (0, IO.Position + PacketSize);
        SkipRaw();
        if (!_computePcr) return true;
        long pcr = ParsePcr(pkt.Data);
        if (pcr >= 0)
        {
            long pos = IO.Position;
            for (int i = 0; i < MaxPacketReadahead && IO.CanSeek; i++)
            {
                IO.Seek(pos + (long)i * _rawSize);
                var next = IO.Peek(12);
                if (next.Length < 12) break;
                long value = ParsePcr(next[..12]);
                if (value < 0) continue;
                _pcrIncrement = (value - pcr) / (i + 1);
                break;
            }
            if (IO.CanSeek) IO.Seek(pos);
            _curPcr = pcr;
        }
        (pkt.Pts, pkt.Duration) = (_curPcr, _pcrIncrement);
        _curPcr += _pcrIncrement;
        return true;
    }
}
