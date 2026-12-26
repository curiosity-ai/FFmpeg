// Port of libavformat/iamf_reader.c and iamfdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Iamf;

/// <summary>IAMFDemuxContext: reads audio frames and the parameters that apply to them.</summary>
internal sealed class IamfReader
{
    public readonly IamfContext Context = new();
    private byte[]? _mix, _demix, _recon;
    private byte[] _block = [];

    /// <summary>ff_iamf_read_packet: reads OBUs up to the next audio frame. Returns the number of bytes read, or -1 at the end of the file; the packet may stay empty.</summary>
    public int ReadPacket(IOReader io, Packet pkt, long max, List<MediaStream> streams, int idOffset = 0)
    {
        for (int read = 0; ; )
        {
            int want = (int)Math.Min(IamfContext.MaxHeaderSize, max);
            var head = io.Peek(want);
            if (head.IsEmpty) return -1;
            if (head.Length < want)
            {
                io.Skip(head.Length);
                throw SharpFFException.InvalidData("truncated IAMF data");
            }
            int len = IamfParser.ParseHeader(head, out var h);
            if (len < 0 || h.Size > max || len > int.MaxValue - read) throw SharpFFException.InvalidData("Failed to read obu");
            io.Skip(h.Start);
            read += len;
            if (h.Type is >= IamfContext.AudioFrameObu and <= IamfContext.AudioFrameId17Obu)
            {
                ReadFrame(io, pkt, h, streams, idOffset);
                return read;
            }
            if (h.Type == IamfContext.ParameterBlockObu)
            {
                if (_block.Length < h.Size)
                {
                    if (io.Remaining(h.Size) < h.Size) throw SharpFFException.InvalidData("truncated IAMF parameter block");
                    _block = new byte[h.Size + h.Size / 2];
                }
                var d = _block.AsSpan(0, h.Size);
                if (io.ReadExact(d) != d.Length) throw SharpFFException.InvalidData("truncated IAMF parameter block");
                ParseBlock(d);
            }
            else
            {
                if (h.Type == IamfContext.TemporalDelimiterObu) _mix = _demix = _recon = null;
                io.Skip(h.Size);
            }
            max -= len;
            if (max < 0) throw SharpFFException.InvalidData("IAMF data exceeds its sample");
            if (max == 0) return read;
        }
    }

    /// <summary>audio_frame_obu.</summary>
    private void ReadFrame(IOReader io, Packet pkt, in IamfParser.Header h, List<MediaStream> streams, int idOffset)
    {
        int size = h.Size;
        uint id = (uint)(h.Type - IamfContext.AudioFrameId0Obu);
        if (h.Type == IamfContext.AudioFrameObu)
        {
            var d = io.Peek(8);
            var r = new ObuReader(d);
            id = r.Leb();
            io.Skip(r.Position);
            size -= r.Position;
        }
        MediaStream? st = null;
        foreach (var s in streams) if (s.Id == unchecked((int)id + idOffset)) { st = s; break; }
        if (st is null) throw SharpFFException.InvalidData($"Invalid stream id {id}");
        if (size < 0 || !io.ReadPacket(pkt, size) && size > 0 || pkt.Size != size) throw SharpFFException.InvalidData("truncated IAMF audio frame");
        if (h.Skip != 0 || h.Discard != 0)
        {
            var side = new byte[10];
            BinaryPrimitives.WriteUInt32LittleEndian(side, h.Skip);
            BinaryPrimitives.WriteUInt32LittleEndian(side.AsSpan(4), h.Discard);
            pkt.SetSideData(PacketSideDataType.SkipSamples, side);
        }
        if (_mix is not null) pkt.SetSideData(PacketSideDataType.IamfMixGainParam, _mix);
        if (_demix is not null) pkt.SetSideData(PacketSideDataType.IamfDemixingInfoParam, _demix);
        if (_recon is not null) pkt.SetSideData(PacketSideDataType.IamfReconGainInfoParam, _recon);
        pkt.StreamIndex = st.Index;
    }

    /// <summary>parameter_block_obu.</summary>
    private void ParseBlock(ReadOnlySpan<byte> d)
    {
        var r = new ObuReader(d);
        uint id = r.Leb();
        if (Context.Parameter(id) is not { } def) return;
        var param = def.Param;
        uint duration = param.Duration, constant = param.ConstantDuration, total = 0, count = (uint)param.Subblocks.Length;
        if (!def.Fixed)
        {
            long limit = uint.MaxValue;
            if (def.Element is { } e && Context.Config(e.Config) is { } config) limit = MathUtil.Rescale(config.Samples, config.SampleRate, param.Rate);
            count = IamfParser.Durations(ref r, limit, out duration, out constant, out total);
        }
        if (count > duration || count > d.Length) throw SharpFFException.InvalidData($"Invalid duration or subblock count in parameter_id {id}");
        var p = new IamfParam(param.Type, (int)count) { Id = id, Rate = param.Rate, Duration = duration, ConstantDuration = constant };
        for (int i = 0; i < p.Subblocks.Length; i++)
        {
            ref var s = ref p.Subblocks[i];
            uint length = constant;
            if (!def.Fixed && constant == 0)
            {
                length = r.Leb();
                if (length > duration - total) throw SharpFFException.InvalidData($"Invalid subblock durations in parameter_id {id}");
                total += length;
            }
            else if (i == p.Subblocks.Length - 1) length = duration - (uint)i * constant;
            s.Duration = length;
            switch (param.Type)
            {
                case IamfParamType.MixGain:
                    s.Animation = r.Leb();
                    if (s.Animation > 2) return;
                    s.Start = r.Q8();
                    if (s.Animation >= 1) s.End = r.Q8();
                    if (s.Animation == 2)
                    {
                        s.Control = r.Q8();
                        s.ControlTime = new(r.U8(), 256);
                    }
                    break;
                case IamfParamType.Demixing: s.Mode = (uint)r.U8() >> 5; break;
                default:
                    s.Gain = new byte[72];
                    var layers = def.Element!.Info.Layers;
                    for (int l = 0; l < layers.Count; l++)
                    {
                        if ((layers[l].Flags & 1) == 0) continue;
                        uint flags = r.Leb();
                        int bits = (flags & 0x80) != 0 ? 12 : 7;
                        flags = flags & 0x7f | (flags & 0xff00) >> 1;
                        for (int j = 0; j < bits; j++) if ((flags >> j & 1) != 0) s.Gain[l * 12 + j] = (byte)r.U8();
                    }
                    break;
            }
        }
        if (!def.Fixed && constant == 0 && total != duration) throw SharpFFException.InvalidData("Invalid duration in parameter block");
        var data = p.ToSideData();
        if (param.Type == IamfParamType.MixGain) _mix = data;
        else if (param.Type == IamfParamType.Demixing) _demix = data;
        else _recon = data;
    }

    /// <summary>Adds the streams and groups of the descriptors. <paramref name="add"/> creates a stream.</summary>
    public void AddGroups(List<StreamGroup> groups, Func<MediaStream> add, Action<MediaStream, IamfContext.Element, int> prepare)
    {
        var elements = new List<StreamGroup>();
        for (int i = 0; i < Context.Elements.Count; i++)
        {
            var e = Context.Elements[i];
            var g = new StreamGroup(StreamGroupType.IamfAudioElement, (int)e.Id) { Element = e.Info };
            groups.Add(g);
            elements.Add(g);
            for (int j = 0; j < e.Substreams.Length; j++)
            {
                var st = add();
                g.StreamIndexes.Add(st.Index);
                st.Par = e.Substreams[j].Par;
                if (i == 0 && j == 0 && e.Layers[0].Substreams == 1) st.Disposition |= Disposition.Default;
                else if (e.Info.Layers.Count > 1 || e.Layers[0].Substreams > 1) st.Disposition |= Disposition.Dependent;
                st.Id = (int)e.Substreams[j].Id;
                prepare(st, e, j);
            }
        }
        foreach (var (id, mix) in Context.Mixes)
        {
            var g = new StreamGroup(StreamGroupType.IamfMixPresentation, (int)id) { Mix = mix };
            groups.Add(g);
            foreach (var s in mix.Submixes)
                foreach (var se in s.Elements)
                    foreach (int index in elements.Find(x => x.Id == (int)se.AudioElementId)!.StreamIndexes)
                        if (!g.StreamIndexes.Contains(index)) g.StreamIndexes.Add(index);
        }
    }
}

/// <summary>Raw IAMF bitstreams.</summary>
internal sealed class IamfDemuxer : Demuxer
{
    private readonly IamfReader _reader = new();

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoByteSeek | DemuxerFlags.NoTimestamps | DemuxerFlags.ShowIds;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        bool sequence = false;
        while (true)
        {
            int size = IamfParser.ParseHeader(d, out var h);
            if (size < 0) return 0;
            if (h.Type == IamfContext.SequenceHeaderObu)
            {
                var c = d[Math.Min(h.Start, d.Length)..];
                if (!c.StartsWith("iamf"u8)) return 0;
                sequence = true;
            }
            else if (h.Type <= IamfContext.AudioFrameId17Obu)
            {
                if (!sequence) return 0;
                if (h.Type >= IamfContext.AudioFrameObu) return 51;
            }
            else return 0;
            d = d[Math.Min(size, d.Length)..];
        }
    }

    public override void ReadHeader()
    {
        IamfParser.ReadDescriptors(_reader.Context, IO, int.MaxValue);
        _reader.AddGroups(StreamGroups, NewStream, static (st, _, _) => st.SetTimeBase(1, st.Par.SampleRate));
        if (Streams.Count == 0) throw SharpFFException.InvalidData("no audio elements");
    }

    public override bool ReadPacket(Packet pkt) => _reader.ReadPacket(IO, pkt, int.MaxValue, Streams) >= 0;
}

