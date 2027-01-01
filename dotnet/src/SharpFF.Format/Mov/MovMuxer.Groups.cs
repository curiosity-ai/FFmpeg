// Port of the stream group parts of libavformat/movenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Iamf;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    /// <summary>The track that holds all substreams of an IAMF presentation. A sample has one frame of each.</summary>
    private sealed class IamfTrack : IDisposable
    {
        public readonly IamfWriter Writer = new();
        public int First = int.MaxValue, Last;
        private readonly DynBuffer _buffer = new();
        private readonly Packet _pkt = new();

        /// <summary>mov_build_iamf_packet; null until the sample is complete.</summary>
        public Packet? Add(Packet pkt, MediaStream st)
        {
            if (pkt.StreamIndex == First) Writer.WriteParameterBlocks(_buffer.IO, pkt);
            Writer.WriteFrame(_buffer.IO, (uint)st.Id, pkt, st.TimeBase);
            if (pkt.StreamIndex != Last) return null;
            if (_buffer.Length == 0 && pkt.Size != 0) throw SharpFFException.InvalidData($"Unexpected packet from stream #{pkt.StreamIndex}");
            _pkt.Unref();
            _buffer.Data.CopyTo(_pkt.Alloc(_buffer.Length));
            _pkt.CopyProps(pkt);
            _pkt.StreamIndex = First;
            _buffer.Reset();
            return _pkt;
        }

        public void Dispose()
        {
            _pkt.Dispose();
            _buffer.Dispose();
        }
    }

    /// <summary>The part of mov_init that gives every stream a track, and mov_init_iamf_track.</summary>
    private void CreateStreamTracks()
    {
        _streamTracks = new Track[Streams.Count];
        IamfTrack? iamf = null;
        foreach (var g in StreamGroups)
        {
            if (g.Children.Count != 0) throw SharpFFException.InvalidArgument($"Unsupported Stream Group entry in Stream Group id {g.Id}");
            if (g.Type == StreamGroupType.Lcevc)
            {
                if (g.StreamIndexes.Count != 2) throw SharpFFException.InvalidArgument("Exactly two Streams are supported for Stream Groups of type LCEVC");
                if (g.EnhancementIndex > 1 || Streams[g.StreamIndexes[g.EnhancementIndex]].Par.CodecId != CodecId.Lcevc) throw SharpFFException.InvalidArgument($"Stream #{g.EnhancementIndex} is not an LCEVC stream");
            }
            if (g.Type != StreamGroupType.IamfAudioElement) continue;
            iamf ??= new();
            foreach (int i in g.StreamIndexes)
            {
                if (_streamTracks[i] is not null) throw SharpFFException.InvalidArgument($"Stream {i} is present in more than one Stream Group of type IAMF Audio Element");
                (iamf.First, iamf.Last) = (Math.Min(iamf.First, i), Math.Max(iamf.Last, i));
                _streamTracks[i] = s_iamfPlaceholder;
                Streams[i].Par.CodecTag = Riff.RiffTags.ResolveMuxTag(Tags, Streams[i].Par);
            }
        }
        if (iamf is not null) IamfMuxer.AddGroups(iamf.Writer, this);
        else if (StreamGroups.Exists(static g => g.Type == StreamGroupType.IamfMixPresentation))
            throw SharpFFException.InvalidArgument("There must be >= 1 and <= 2 IAMF_AUDIO_ELEMENT and at least one IAMF_MIX_PRESENTATION stream groups to write a IMAF track");
        Track? shared = null;
        for (int i = 0; i < Streams.Count; i++)
        {
            bool grouped = _streamTracks[i] is not null;
            if (grouped && shared is not null)
            {
                _streamTracks[i] = shared;
                continue;
            }
            var t = _streamTracks[i] = new() { St = Streams[i], Par = Streams[i].Par };
            if (!grouped && t.Par.CodecId == CodecId.Timed_id3) continue; // written as event messages, without a track in the file
            _tracks.Add(t);
            if (grouped) (shared, t.Iamf, t.Tag) = (t, iamf, Fcc("iamf"));
        }
        _streamTrackCount = _tracks.Count;
    }

    private static readonly Track s_iamfPlaceholder = new();

    /// <summary>The references between the tracks of a group.</summary>
    private void LinkGroups()
    {
        foreach (var g in StreamGroups)
        {
            if (g.Type == StreamGroupType.Lcevc)
            {
                var t = _streamTracks[g.StreamIndexes[g.EnhancementIndex]];
                t.Sources.Clear();
                t.Sources.Add(_tracks.IndexOf(_streamTracks[g.StreamIndexes[1 - g.EnhancementIndex]]));
                (t.Par.Width, t.Par.Height, t.Height) = (g.Width, g.Height, g.Height);
            }
            else if (g.Type == StreamGroupType.TrackReference)
            {
                if (g.MetadataIndex >= g.StreamIndexes.Count) throw SharpFFException.InvalidArgument("invalid metadata_index of a track reference group");
                var t = _streamTracks[g.StreamIndexes[(int)g.MetadataIndex]];
                for (int j = 0; j < g.StreamIndexes.Count; j++)
                {
                    if (j == g.MetadataIndex) continue;
                    var o = _streamTracks[g.StreamIndexes[j]];
                    if (o.St != Streams[g.StreamIndexes[j]] || !_tracks.Contains(o)) throw SharpFFException.InvalidArgument("a track reference group has a stream without a track");
                    t.Sources.Add(_tracks.IndexOf(o));
                }
            }
        }
    }

    /// <summary>mov_write_iacb_tag.</summary>
    private void WriteIacb(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "iacb");
        pb.WriteByte(1);
        _units.Reset();
        t.Iamf!.Writer.WriteDescriptors(_units.IO);
        for (uint v = (uint)_units.Length; ; v >>= 7)
        {
            pb.WriteByte((byte)(v & 127 | (v > 127 ? 128u : 0)));
            if (v <= 127) break;
        }
        pb.Write(_units.Data);
        End(pb, pos);
    }
}
