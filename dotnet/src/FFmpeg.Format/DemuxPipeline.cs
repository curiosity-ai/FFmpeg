// Port of the generic layer of libavformat/demux.c (read_frame_internal, parse_packet, compute_pkt_fields,
// avformat_find_stream_info) (LGPL-2.1-or-later).
// STATUS: first cut. Parsing/splitting works; timestamp generation is the simple audio/intra subset and
// FindStreamInfo only probes with parsers and decoders. Owner of exact C behaviour: the MOV/Matroska work item.
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format;

internal sealed class StreamState
{
    public Parser? Parser;
    public bool ParserChecked;
    public long NextTs = FFConst.NoPts;
    public long PendingPts = FFConst.NoPts, PendingDts = FFConst.NoPts, PendingPos = -1;
}

public abstract partial class Demuxer
{
    private readonly Queue<Packet> _parsed = new();   // split frames waiting to be returned
    private readonly Queue<Packet> _probed = new();   // packets consumed by FindStreamInfo
    private readonly Packet _raw = new();
    private bool _eof;
    /// <summary>Bytes of input FindStreamInfo may consume.</summary>
    protected virtual int ProbeSize => 5_000_000;

    /// <summary>av_read_frame: like ReadPacket, but splits streams that need parsing into frames and completes timestamps.</summary>
    public bool ReadFrame(Packet pkt)
    {
        if (_probed.TryDequeue(out var q)) { pkt.MoveFrom(q); return true; }
        return ReadFrameInternal(pkt);
    }

    private bool ReadFrameInternal(Packet pkt)
    {
        while (true)
        {
            if (_parsed.TryDequeue(out var q)) { pkt.MoveFrom(q); return true; }
            if (_eof) return false;
            if (!ReadPacket(_raw))
            {
                _eof = true;
                foreach (var s in Streams)
                    if (s.State?.Parser is { } fp && s.NeedParsing != ParseMode.Headers) Split(s, fp, default, null);
                continue;
            }
            var st = Streams[_raw.StreamIndex];
            var state = st.State ??= new();
            if (!state.ParserChecked && st.NeedParsing != ParseMode.None)
            {
                state.ParserChecked = true;
                state.Parser = ParserRegistry.Create(st.Par.CodecId);
                if (state.Parser is null) Log.Verbose($"parser not found for codec {CodecDescriptors.GetName(st.Par.CodecId)}, packets or times may be invalid.");
                else if (st.Par.ExtraData.Length > 0) state.Parser.SetExtraData(st.Par.ExtraData);
            }
            if (state.Parser is { } parser && st.NeedParsing is not (ParseMode.None or ParseMode.Headers))
            {
                Split(st, parser, _raw.Data, _raw);
                _raw.Unref();
                continue;
            }
            if (state.Parser is { } hp)
            {
                hp.ParseComplete(_raw.Data);
                ApplyParserInfo(st, hp, _raw);
            }
            CompleteTimestamps(st, state, _raw);
            pkt.MoveFrom(_raw);
            return true;
        }
    }

    private void Split(MediaStream st, Parser parser, ReadOnlySpan<byte> data, Packet? src)
    {
        var state = st.State!;
        if (src is not null && (src.Pts != FFConst.NoPts || src.Dts != FFConst.NoPts || state.PendingPos < 0))
            (state.PendingPts, state.PendingDts, state.PendingPos) = (src.Pts, src.Dts, src.Position);
        while (true)
        {
            int used = parser.Parse(data, out var frame);
            if (!frame.IsEmpty)
            {
                var q = new Packet();
                q.CopyFrom(frame);
                (q.StreamIndex, q.Pts, q.Dts, q.Position) = (st.Index, state.PendingPts, state.PendingDts, state.PendingPos);
                state.PendingPts = state.PendingDts = FFConst.NoPts;
                ApplyParserInfo(st, parser, q);
                CompleteTimestamps(st, state, q);
                _parsed.Enqueue(q);
            }
            data = data[used..];
            if (data.IsEmpty && (src is not null || frame.IsEmpty)) break;
            if (used == 0 && frame.IsEmpty) throw FFmpegException.InvalidData("parser made no progress");
        }
    }

    private static void ApplyParserInfo(MediaStream st, Parser p, Packet pkt)
    {
        bool key = p.IsKey ?? (p.PictureType == PictureType.I || st.Par.CodecType == MediaType.Audio ||
            (CodecDescriptors.TryGet(st.Par.CodecId)?.Props & CodecProps.IntraOnly) != 0);
        if (key) pkt.Flags |= PacketFlags.Key;
        if (p.Par is { } n) MergeParameters(st.Par, n);
        if (p.Duration > 0 && st.Par.SampleRate > 0 && pkt.Duration == 0)
            pkt.Duration = MathUtil.RescaleQ(p.Duration, new(1, st.Par.SampleRate), st.TimeBase);
    }

    /// <summary>Fills parameters that are still unknown.</summary>
    internal static void MergeParameters(CodecParameters d, CodecParameters s)
    {
        if (d.Width == 0) (d.Width, d.Height) = (s.Width, s.Height);
        if (d.PixelFormat == PixelFormat.None) d.PixelFormat = s.PixelFormat;
        if (d.SampleFormat == SampleFormat.None) d.SampleFormat = s.SampleFormat;
        if (d.SampleRate == 0) d.SampleRate = s.SampleRate;
        if (d.ChannelLayout.Channels == 0) d.ChannelLayout = s.ChannelLayout;
        if (d.FrameSize == 0) d.FrameSize = s.FrameSize;
        if (d.FrameRate.Num == 0) d.FrameRate = s.FrameRate;
        if (d.Profile == -99) d.Profile = s.Profile;
        if (d.Level == -99) d.Level = s.Level;
        if (d.BitRate == 0) d.BitRate = s.BitRate;
        if (d.SampleAspectRatio.Num == 0) d.SampleAspectRatio = s.SampleAspectRatio;
        if (d.BitsPerRawSample == 0) d.BitsPerRawSample = s.BitsPerRawSample;
    }

    private static void CompleteTimestamps(MediaStream st, StreamState state, Packet p)
    {
        bool reorder = (CodecDescriptors.TryGet(st.Par.CodecId)?.Props & CodecProps.Reorder) != 0;
        if (reorder) return;
        if (p.Duration == 0 && st.Par.CodecType == MediaType.Video && st.AvgFrameRate.Num > 0)
            p.Duration = MathUtil.RescaleQ(1, st.AvgFrameRate.Invert(), st.TimeBase);
        if (p.Dts == FFConst.NoPts) p.Dts = p.Pts != FFConst.NoPts ? p.Pts : state.NextTs;
        if (p.Pts == FFConst.NoPts) p.Pts = p.Dts;
        if (p.Dts != FFConst.NoPts) state.NextTs = p.Dts + p.Duration;
    }

    private static bool HasParameters(MediaStream s) => s.Par.CodecType switch
    {
        MediaType.Video => s.Par.Width > 0 && s.Par.PixelFormat != PixelFormat.None,
        MediaType.Audio => s.Par.SampleRate > 0 && s.Par.ChannelLayout.Channels > 0 && s.Par.SampleFormat != SampleFormat.None,
        _ => true,
    };

    /// <summary>avformat_find_stream_info (minimal): reads ahead and decodes until all streams have usable parameters.</summary>
    internal void FindStreamInfo()
    {
        var decoders = new Dictionary<int, Decoder?>();
        using var frame = new Frame();
        long bytes = 0;
        while (bytes < ProbeSize && (Streams.Count == 0 || Streams.Exists(s => !HasParameters(s) && !(decoders.TryGetValue(s.Index, out var d) && d is null))))
        {
            var p = new Packet();
            if (!ReadFrameInternal(p)) break;
            bytes += p.Size;
            _probed.Enqueue(p);
            var st = Streams[p.StreamIndex];
            if (HasParameters(st)) continue;
            if (!decoders.TryGetValue(st.Index, out var dec))
                decoders[st.Index] = dec = CodecRegistry.FindDecoder(st.Par.CodecId) is null ? null : CodecRegistry.CreateDecoder(st.Par);
            if (dec is null) continue;
            try { dec.Send(p); } catch (FFmpegException) { continue; }
            while (dec.TryReceive(frame)) { }
            MergeParameters(st.Par, dec.Par);
        }
        foreach (var d in decoders.Values) d?.Dispose();
    }
}

/// <summary>ff_raw_*_read_header + ff_raw_read_partial_packet: reads an elementary stream in chunks and relies on the codec parser.</summary>
public class RawEsDemuxer(MediaType type, CodecId id, int chunk = 1024) : Demuxer
{
    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (type, id, ParseMode.FullRaw);
        if (type == MediaType.Video)
        {
            var fr = Options.TryGetValue("framerate", out var s) ? Rational.FromDouble(double.Parse(s), 1001000) : new Rational(25, 1);
            st.Par.FrameRate = st.AvgFrameRate = fr;
            st.SetTimeBase(1, 1200000);
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, chunk)) return false;
        pkt.StreamIndex = 0;
        return true;
    }
}
