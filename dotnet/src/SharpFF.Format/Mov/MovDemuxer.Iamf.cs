// Port of the IAMF parts of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Iamf;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    /// <summary>The substreams of the last IAMF sample that were not returned yet, and packets to reuse.</summary>
    private readonly Queue<Packet> _iamfPackets = new();
    private readonly Stack<Packet> _iamfFree = new();

    /// <summary>mov_read_iacb: the descriptors of an IAMF track, whose substreams become streams.</summary>
    private void ReadIacb(IOReader pb, MovAtom atom)
    {
        if (_trakIndex < 0 || LastStream is not { } st) return;
        if (atom.Size < 5) throw SharpFFException.InvalidData("iacb too small");
        int version = pb.ReadByte();
        if (version != 1) throw SharpFFException.InvalidData($"iacb configurationVersion {version}");
        ulong size = 0;
        for (int i = 0; i < 8; i++)
        {
            int b = pb.ReadByte();
            size |= (ulong)(b & 127) << i * 7;
            if ((b & 128) == 0) break;
        }
        if ((uint)size is 0 or > int.MaxValue) throw SharpFFException.InvalidData("invalid iacb size");
        if (st.Par.ExtraData.Length > 0)
        {
            Log.Warn("ignoring iacb");
            return;
        }
        var sc = Track(st);
        var reader = sc.Iamf = new();
        var data = ReadSize(pb, (uint)size);
        using (var io = new IOReader(new MemoryStream(data))) IamfParser.ReadDescriptors(reader.Context, io, data.Length);

        var metadata = st.Metadata;
        st.Metadata = [];
        var (start, frames, duration, disposition) = (st.StartTime, st.FrameCount, st.Duration, st.Disposition);
        bool first = true;
        if (reader.Context.Elements is [var e0, ..] && e0.Layers[0].Substreams != 1) disposition &= ~Disposition.Default;
        int groups = StreamGroups.Count;
        reader.AddGroups(StreamGroups, () => first ? st : NewStream(), (s, e, _) =>
        {
            (s.StartTime, s.FrameCount, s.Duration, s.Disposition, s.Tag) = (start, frames, duration, disposition, sc);
            if (e.Info.Type == 1 /* scene */) s.Disposition |= Disposition.Dependent;
            if (!first)
            {
                s.Disposition |= Disposition.Dependent;
                if (e.Layers[0].Substreams == 1) s.Disposition &= ~Disposition.Default;
            }
            first = false;
        });
        st.SetTimeBase(1, sc.TimeScale);
        for (int i = groups; i < StreamGroups.Count; i++) foreach (var (k, v) in metadata) Meta.Set(StreamGroups[i].Metadata, k, v);
    }

    /// <summary>mov_update_iamf_streams.</summary>
    private void UpdateIamfStreams(MediaStream st, MovTrack sc)
    {
        foreach (var s in Streams)
        {
            if (s.Tag != sc) continue;
            s.Par.BitRate = 0;
            if (s == st) continue;
            (s.TimeBase, s.PtsWrapBits, s.StartTime, s.Duration, s.FrameCount, s.Discard) = (st.TimeBase, st.PtsWrapBits, st.StartTime, st.Duration, st.FrameCount, st.Discard);
            s.PacketIndex.Set(st.PacketIndex.Span.ToArray(), st.PacketIndex.Count);
            s.State.SkipSamples = st.State.SkipSamples;
        }
    }

    /// <summary>fix_stream_ids: IAMF substream ids must not collide with track ids.</summary>
    private void FixStreamIds()
    {
        int highest = 0, lowest = int.MaxValue;
        foreach (var st in Streams)
            if (Track(st).Iamf is null) highest = Math.Max(highest, st.Id);
            else lowest = Math.Min(lowest, st.Id);
        if (highest < lowest) return;
        if (lowest == 0) highest++;
        if (highest <= 1) return;
        foreach (var st in Streams)
        {
            if (Track(st) is not { Iamf: not null } sc) continue;
            st.Id += highest;
            sc.StreamIdOffset = highest;
        }
    }

    /// <summary>Splits a sample into the packets of the substreams; the first one is returned in <paramref name="pkt"/>, which has the properties of the sample.</summary>
    private bool ReadIamfSample(MovTrack sc, Packet pkt, int size)
    {
        var (pts, dts, pos, flags, duration) = (pkt.Pts, pkt.Dts, pkt.Position, pkt.Flags, pkt.Duration);
        int waiting = _iamfPackets.Count;
        while (size > 0)
        {
            if (!_iamfFree.TryPop(out var p)) p = new();
            _iamfPackets.Enqueue(p);
            int read = sc.Iamf!.ReadPacket(IO, p, size, Streams, sc.StreamIdOffset);
            if (read < 0) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
            size -= read;
            (p.Pts, p.Dts, p.Position, p.Duration) = (pts, dts, pos, duration);
            p.Flags |= flags;
        }
        if (_iamfPackets.Count == waiting) return false;
        var first = _iamfPackets.Dequeue();
        pkt.Unref();
        pkt.MoveFrom(first);
        _iamfFree.Push(first);
        return true;
    }
}
