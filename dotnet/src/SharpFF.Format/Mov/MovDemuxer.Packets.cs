// Port of mov_read_packet and its helpers in libavformat/mov.c, and ff_mov_packet_samples of isom.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    /// <summary>mov_sample_stsd: zero based sample description of a coded sample, or -1 if unknown.</summary>
    private static int SampleStsd(MovTrack sc, long index)
    {
        if (sc.PseudoStreamId >= 0) return sc.PseudoStreamId;
        if (sc.StsdCount == 1) return 0;
        int start = 0, end = sc.StscCount;
        var t = sc.Stsc;
        if (sc.StscFragmentCount != 0 && index >= t[end].Index)
        {
            start = end;
            end += sc.StscFragmentCount;
        }
        if (start == end) return -1;
        int i = Math.Max(start, Math.Min(sc.StscIndex, end - 1));
        if (i + 1 < end && t[i + 1].Index <= index) i++; // sequential playback
        if (t[i].Index > index || i + 1 < end && t[i + 1].Index <= index)
        {
            while (end - start > 1)
            {
                int mid = start + (end - start) / 2;
                if (t[mid].Index <= index) start = mid;
                else end = mid;
            }
            i = start;
        }
        sc.StscIndex = i;
        return t[i].Index > index ? -1 : t[i].Id - 1;
    }

    private static SampleDescription? SampleDesc(MovTrack sc, long index)
    {
        int d = sc.Stsd is null ? -1 : SampleStsd(sc, index);
        return (uint)d < (uint)sc.StsdCount ? sc.Stsd![d] : null;
    }

    private static bool SameAudioConfig(SampleDescription a, SampleDescription b) =>
        a.SampleRate == b.SampleRate && a.FrameSize == b.FrameSize && a.ExtraData.Length != 0 && a.ExtraData.AsSpan().SequenceEqual(b.ExtraData);

    /// <summary>mov_rescale_probed_trims: trims were computed before the decoder established the output sample rate.</summary>
    protected override void RescaleProbedTrims(MediaStream st, int from)
    {
        var sc = Track(st);
        int to = st.Par.SampleRate;
        if (from == to) return;
        if (sc.StsdCount > 1)
        {   // a real configuration switch can itself explain the rate change
            foreach (var p in BufferedPackets()) if (p.StreamIndex == st.Index && p.GetSideData(PacketSideDataType.NewExtradata) is not null) return;
            if (sc.LastStsd is { } last)
            {
                var original = new SampleDescription { SampleRate = last.SampleRate, FrameSize = last.FrameSize, ExtraData = last.ExtraData };
                foreach (var d in sc.Stsd.AsSpan(0, sc.StsdCount))
                    if (d == last || SameAudioConfig(d, original)) (d.SampleRate, d.FrameSize) = (to, st.Par.FrameSize);
            }
        }
        foreach (var p in BufferedPackets())
        {
            if (p.StreamIndex != st.Index || p.GetSideData(PacketSideDataType.SkipSamples) is not { Length: >= 8 } s) continue;
            for (int i = 0; i < 8; i += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(i), (uint)Math.Min(MathUtil.Rescale(BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(i)), to, from), uint.MaxValue));
        }
        st.Par.InitialPadding = (int)Math.Clamp(MathUtil.Rescale(st.Par.InitialPadding, to, from), 0, int.MaxValue);
    }

    private SharpFFException Behind(string message)
    {
        DataIsBehind = true;
        return SharpFFException.InvalidData(message);
    }

    /// <summary>mov_find_next_sample: stream whose next sample is due, or null.</summary>
    private MediaStream? FindNextSample()
    {
        MediaStream? best = null;
        long bestDts = long.MaxValue, bestPos = 0;
        bool seekable = IO.CanSeek, noInterleave = !_interleavedRead || !seekable;
        foreach (var st in Streams)
        {
            var sc = Track(st);
            var index = st.PacketIndex;
            if (!sc.Readable || sc.Current.Index >= index.Count) continue;
            ref var e = ref index[sc.Current.Index];
            long dts = MathUtil.Rescale(SampleDts(sc, e.Timestamp), 1000000, sc.TimeScale);
            ulong diff = bestDts > dts ? unchecked((ulong)bestDts - (ulong)dts) : unchecked((ulong)dts - (ulong)bestDts);
            if (best is null || noInterleave && e.Pos < bestPos
                || seekable && dts != FFConst.NoPts && (diff <= 1000000 && e.Pos < bestPos || diff > 1000000 && dts < bestDts && _interleavedRead))
                (best, bestDts, bestPos) = (st, dts, e.Pos);
        }
        return best;
    }

    /// <summary>mov_switch_root: 1 for newly read headers, 0 for an indexed fragment, -1 at the end of the file.</summary>
    private int SwitchRoot(long target, int index)
    {
        if (index >= 0) target = _frags[index].MoofOffset;
        else if (target >= 0)
        {
            index = SearchMoof(target);
            if (index == _frags.Count || _frags[index].MoofOffset != target) index = -1;
        }
        long next = 0;
        if (index >= 0)
        {
            if (index + 1 < _frags.Count) next = _frags[index + 1].MoofOffset;
            var item = _frags[index];
            if (item.HeadersRead)
            {   // a sparse mfra can omit fragments after this moof
                _nextRootAtom = item.MoofEnd != 0 ? item.MoofEnd : next;
                return 0;
            }
        }
        if (target >= 0)
        {
            if (!IO.CanReach(target)) throw Behind($"root atom offset 0x{target:x}: partial file");
            IO.Seek(target);
        }
        _nextRootAtom = next;
        _foundMdat = false;
        ReadDefault(IO, new MovAtom(s_root, long.MaxValue));
        // with media before its moof, the last fragment has no following mdat to stop the root scan
        if (IO.Eof && (index < 0 || index != _fragCurrent || _frags[index].MoofEnd == 0 || _frags[index].MoofEnd > IO.Position)) return -1;
        // a sidx reference may start before the moof we just read
        if (index >= 0 && index < _fragCurrent && _moofOffset < IO.Position) _frags[index].HeadersRead = true;
        return 1;
    }

    /// <summary>get_eia608_packet: reformat the c608 payload; false if it is malformed.</summary>
    private static bool ReadEia608(IOReader pb, Packet pkt, int size)
    {
        if (size < 10) return false;
        var dst = pkt.Alloc((size - 8) / 2 * 3);
        int n = 0;
        bool ok = true;
        while (size >= 10)
        {
            uint len = pb.ReadU32BE() - 8, type = pb.ReadU32LE();
            int field = type == Bytes.Tag("cdat") ? 1 : type == Bytes.Tag("cdt2") ? 2 : 0;
            size -= 8;
            if (len < 2 || len > size || (len & 1) != 0)
            {
                ok = false;
                break;
            }
            size -= (int)len;
            if (field == 0) pb.Skip(len);
            else
                for (uint i = 0; i < len; i += 2)
                {
                    dst[n] = (byte)(0xFC | (field - 1));
                    dst[n + 1] = pb.ReadByte();
                    dst[n + 2] = pb.ReadByte();
                    n += 3;
                }
        }
        if (size > 0) pb.Skip(size);
        pkt.Shrink(n);
        return ok;
    }

    /// <summary>ff_mov_packet_samples: decoded length of an audio packet, 0 if unknown.</summary>
    private static long PacketSamples(CodecParameters par, ReadOnlySpan<byte> d, SampleDescription? desc)
    {
        long n = 0;
        switch (par.CodecId)
        {
            case CodecId.G723_1:
                int ch = Math.Max(1, par.ChannelLayout.Channels);
                for (int pos = 0; pos < d.Length; n += 240)
                {
                    int bytes = ch * ((d[pos] & 3) switch { 0 => 24, 1 => 20, 2 => 4, _ => 1 });
                    if (bytes > d.Length - pos)
                    {
                        n = 0;
                        break;
                    }
                    pos += bytes;
                }
                break;
            case CodecId.Opus:
                n = OpusPacket.Samples(d);
                n = n > 0 ? MathUtil.Rescale(n, par.SampleRate, 48000) : 0;
                break;
            case CodecId.Flac: n = FlacSamples(d); break;
            case CodecId.Alac:
                if (d.Length < 7 || par.ExtraData.Length < 16) break;
                n = BinaryPrimitives.ReadUInt32BigEndian(par.ExtraData.AsSpan(12));
                if ((d[2] & 0x10) != 0) n = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(d[3..]) >> 1 | (d[2] & 1U) << 31, n);
                break;
            case CodecId.Vorbis:
                if (desc?.Vorbis is not { } vorbis) break;
                n = vorbis.PacketDuration(d, out int header);
                if (header is 1 or 5) desc.Vorbis = null; // in-band headers can replace the setup
                break;
            case CodecId.Dts: n = par.FrameSize > 0 ? par.FrameSize : DtsSamples(par.SampleRate, d); break;
        }
        return n > 0 ? n : AudioUtil.FrameDuration(par, d.Length);
    }

    /// <summary>Core frame length for the 16 bit big endian syntax, the form stored in MP4 and Matroska.</summary>
    private static int DtsSamples(int rate, ReadOnlySpan<byte> d)
    {
        if (d.Length < 18 || BinaryPrimitives.ReadUInt32BigEndian(d) != 0x7FFE8001) return 0;
        var gb = new BitReader(d);
        gb.Skip(32 + 1);
        int deficit = (int)gb.Read(5) + 1;
        gb.Skip(1);
        int blocks = (int)gb.Read(7) + 1, size = (int)gb.Read(14) + 1;
        gb.Skip(6);
        ReadOnlySpan<int> rates = [0, 8000, 16000, 32000, 0, 0, 11025, 22050, 44100, 0, 0, 12000, 24000, 48000, 96000, 192000];
        int code = (int)gb.Read(4);
        if (deficit != 32 || (blocks & 7) != 0 || size < 96 || rates[code] == 0 || rates[code] != rate) return 0;
        return blocks * 32;
    }

    private static int FlacSamples(ReadOnlySpan<byte> d)
    {
        if (d.Length < 7) return 0;
        int code = d[2] >> 4, pos = 5;
        if (code is 6 or 7)
        {   // the block size follows the coded number
            for (int i = 0x40; (d[4] & 0x80) != 0 && (d[4] & i) != 0; i >>= 1) pos++;
            return pos + 2 > d.Length ? 0 : (code == 6 ? d[pos] : d[pos] << 8 | d[pos + 1]) + 1;
        }
        return code >= 8 ? 256 << (code - 8) : code >= 2 ? 576 << (code - 2) : code != 0 ? 192 : 0;
    }

    /// <summary>mov_audio_trim: sets the leading skip and returns the discard in the same sample clock.</summary>
    private int AudioTrim(MediaStream st, MovTrack sc, Packet pkt, int edit, int sample, SampleDescription? desc, long leadingSkip, ref int skip)
    {
        var par = st.Par;
        var index = st.PacketIndex;
        bool timed = HasTiming(sc, sample);
        // a new trun ends the preceding run or the initial sample table
        bool last = sc.Current.Index >= index.Count || sample + 1 < sc.TtsCount && sc.Tts[sample + 1].RunStart;
        bool discarded = (pkt.Flags & PacketFlags.Discard) != 0, ends = (last || edit >= 0) && !discarded;
        long keep = long.MaxValue, duration = timed ? sc.Tts[sample].Duration : 0;
        bool useDesc = desc is not null && desc.SampleRate > 0 && (sc.StsdCount > 1 || par.SampleRate <= 0);
        int rate = useDesc ? desc!.SampleRate : par.SampleRate;
        if (leadingSkip != 0 && !discarded) skip = SkipSamplesOf(sc, rate, leadingSkip);
        if (!ends && desc?.Vorbis is null) return 0; // Vorbis needs the preceding block size even for a discarded packet
        if (useDesc)
        {
            par = par.Clone();
            (par.SampleRate, par.FrameSize, par.ExtraData) = (rate, desc!.FrameSize, desc.ExtraData);
        }
        if (desc?.Vorbis is { } v && sc.VorbisNextIndex != sample) v.Reset();
        bool vorbis = desc?.Vorbis is not null;
        long full = PacketSamples(par, pkt.Data, desc);
        if (vorbis) sc.VorbisNextIndex = full > 0 ? sample + 1L : -1;
        if (!ends || rate <= 0) return 0;
        // a sample decodes to at least its duration, also when it cannot be parsed
        full = Math.Max(full, MathUtil.RescaleRnd(duration, rate, sc.TimeScale, Rounding.Down));
        if (full <= 0) return 0;
        long fullTicks = MathUtil.RescaleRnd(full, sc.TimeScale, rate, Rounding.Down);
        if (last && timed)
        {   // a duration rounded down by less than one tick is a full frame; a shorter last sample ends the media
            if (sample >= sc.StblIndexEntries && sample + 1 == index.Count) duration = Math.Max(duration, SatSub(MediaEnd(sc), index[sample].Timestamp));
            if (duration != 0 && duration < fullTicks) keep = MathUtil.RescaleRnd(duration, rate, sc.TimeScale, Rounding.Up);
        }
        if (edit >= 0)
        {
            ref var e = ref sc.Ranges[edit];
            long start = SatSub(SatSub(pkt.Pts, e.DtsOffset), e.MediaStart);
            int editScale = EditScale(sc, e.MediaStart);
            // the track clock can round a whole packet in either direction
            bool whole = duration > 0 && duration >= fullTicks && duration <= MathUtil.RescaleRnd(full, sc.TimeScale, rate, Rounding.Up)
                && (duration != fullTicks || sample != 0 || start != 0 || MathUtil.CompareTs(e.Duration, new(1, editScale), duration, new(1, sc.TimeScale)) >= 0);
            long remaining = EditSamplesToKeep(whole ? SatAdd(start, duration) : start, e.Duration, sc.TimeScale, editScale, rate);
            keep = Math.Min(keep, whole ? SatAdd(full, remaining) : remaining);
            // the samples skipped before the edit are not discarded again
            keep = Math.Max(keep, start < 0 ? SatSub(0, MathUtil.Rescale(start, rate, sc.TimeScale)) : 0);
        }
        if (full <= keep) return 0;
        pkt.Duration = MathUtil.Rescale(full, sc.TimeScale, rate);
        return unchecked((int)(full - keep));
    }

    private static void FinalizePacket(MediaStream st, MovTrack sc, in IndexEntry e, int sample, int edit, Packet pkt)
    {
        pkt.StreamIndex = sc.FfIndex;
        pkt.Dts = e.Timestamp;
        if ((e.Flags & IndexFlags.Discard) != 0) pkt.Flags |= PacketFlags.Discard;
        pkt.Duration = MediaSampleDuration(st, sc, sample, sc.TrackEnd > 0 ? MediaEnd(sc) : st.Duration);
        if (sc.SttsCount == 0 && edit >= 0 && sc.Current.Index >= st.PacketIndex.Count)
            pkt.Duration = Math.Clamp(SatSub(SatAdd(st.StartTime, st.Duration), pkt.Dts), 0, pkt.Duration);
        pkt.Pts = sc.CttsCount != 0 && HasTiming(sc, sample) ? SatAdd(pkt.Dts, SatAdd(sc.DtsShift, sc.Tts[sample].Offset)) : pkt.Dts;
        if (sc.Sdtp is { } sd && sample < sd.Length && (sd[sample] >> 2 & 3) == 2) pkt.Flags |= PacketFlags.Disposable;
        if ((e.Flags & IndexFlags.Keyframe) != 0) pkt.Flags |= PacketFlags.Key;
        pkt.Position = e.Pos;
    }

    /// <summary>mov_add_stsd_side_data: palette and extradata changes.</summary>
    private void AddStsdSideData(MovTrack sc, SampleDescription? desc, Packet pkt)
    {
        if (desc is null || pkt.Size == 0 || (pkt.Flags & PacketFlags.Corrupt) != 0 && (FormatFlags & FormatFlags.DiscardCorrupt) != 0) return;
        if (desc.Palette is { } pal && pal != sc.LastPalette && (sc.LastPalette is null || !pal.AsSpan().SequenceEqual(sc.LastPalette)))
            pkt.SetSideData(PacketSideDataType.Palette, pal.AsSpan().ToArray());
        if (desc != sc.LastStsd)
        {
            if (sc.StsdCount > 1 && desc.ExtraData.Length > 0) pkt.SetSideData(PacketSideDataType.NewExtradata, desc.ExtraData.AsSpan().ToArray());
            sc.VorbisNextIndex = -1;
            sc.LastStsd = desc;
        }
        if (desc.Palette is not null) sc.LastPalette = desc.Palette;
    }

    /// <summary>mov_disposable_avc: a sample consisting entirely of non-reference AVC slices.</summary>
    private static bool DisposableAvc(SampleDescription? desc, ReadOnlySpan<byte> d)
    {
        if (desc is null || desc.ExtraData.Length < 5 || desc.ExtraData[0] != 1 || d.IsEmpty) return false;
        int n = (desc.ExtraData[4] & 3) + 1;
        while (!d.IsEmpty)
        {
            if (d.Length < n) return false;
            long size = 0;
            for (int i = 0; i < n; i++) size = size << 8 | d[i];
            if (size == 0 || size > d.Length - n || d[n] != 1) return false; // nal_ref_idc 0, slice
            d = d[(int)(n + size)..];
        }
        return true;
    }

    public override bool ReadPacket(Packet pkt)
    {
        try { return ReadNext(pkt); }
        catch (SharpFFException e) when (e.Code == ErrorCode.EndOfFile)
        {
            pkt.Unref();
            return false;
        }
    }

    /// <summary>The caller replaced the input by other fragments of the same tracks (HLS): forget the indexes of the old ones.</summary>
    private bool RestartFragments()
    {
        _frags.Clear();
        (_fragCurrent, _fragsComplete) = (-1, false);
        foreach (var st in Streams)
        {
            var sc = Track(st);
            sc.LastEditDts = sc.LastShownDts = FFConst.NoPts;
            while (sc.EditPreroll.TryDequeue(out var p)) p.Dispose();
            SetCurrent(sc, default);
            sc.SeekPending = false;
            sc.StblIndexEntries = sc.StscCount = sc.StscFragmentCount = 0;
            st.PacketIndex.Clear();
        }
        return SwitchRoot(-1, -1) >= 0;
    }

    private bool ReadNext(Packet pkt)
    {
        if (_iamfPackets.TryDequeue(out var ready))
        {
            pkt.MoveFrom(ready);
            _iamfFree.Push(ready);
            return true;
        }
        while (true)
        {
            if (!IO.CanSeek && IO.Position == 0 && !RestartFragments()) return false;
            var st = FindNextSample();
            if (st is null || _nextRootAtom != 0 && st.PacketIndex[Track(st).Current.Index].Pos > _nextRootAtom)
            {
                if (_nextRootAtom == 0 || SwitchRoot(_nextRootAtom, -1) < 0) return false;
                continue;
            }
            var sc = Track(st);
            if (UpdateEditTimeline(st, sc)) continue;
            if (sc.Iamf is not null && sc.Elst is not null && _nextRootAtom != 0 && IO.CanSeek && sc.EditReadEnd > MediaEnd(sc))
            {
                if (SwitchRoot(_nextRootAtom, -1) < 0) return false;
                continue;
            }
            if (ReadSample(st, sc, pkt)) return true;
            pkt.Unref();
        }
    }

    /// <summary>Reads the sample at the cursor of the stream; false if it is to be skipped.</summary>
    private bool ReadSample(MediaStream st, MovTrack sc, Packet pkt)
    {
        var index = st.PacketIndex;
        var current = sc.Current;
        int decodeEdit = CurrentEdit(sc), edit = decodeEdit, trim = -1, skip = 0, discard = 0;
        long leadingSkip = 0, pts = 0, end = 0;
        bool bufferPreroll = false, audio = st.Par.CodecType == MediaType.Audio, video = st.Par.CodecType == MediaType.Video;
        // pictures of a GOP continued across a forward cut
        bool continueGop = edit >= 0 && sc.Ranges[edit].FirstDts != long.MinValue;
        var e = index[current.Index]; // projected onto the edit below
        if (edit >= 0)
        {
            long span = MediaSampleDuration(st, sc, current.Index, MediaEnd(sc));
            pts = SamplePts(sc, st, current.Index);
            // a B-frame following the next edit's first reference may still be presented by the previous edit
            if (continueGop && sc.CttsCount != 0 && edit > 0 && pts < sc.Ranges[edit - 1].MediaEnd && pts >= sc.Ranges[edit - 1].MediaStart) edit--;
            ref var r = ref sc.Ranges[edit];
            end = EditEnd(sc, edit);
            long before = SatSub(r.MediaStart, pts);
            bufferPreroll = r.BufferPreroll && pts < end && SatSub(end, pts) <= sc.TimeScale;
            // only audio and video samples can be shown in part
            if (!EditShows(pts, end, span, before, audio || video)) e.Flags |= IndexFlags.Discard;
            // the stream skip covers a single audio edit within one packet
            else if (before > 0 && (video || sc.PacketSkip != 0)) leadingSkip = before;
            if (r.Duration != 0 && pts < r.MediaEnd && SatAdd(pts, span) >= r.MediaEnd) trim = edit;
        }
        e.Timestamp = EditDts(sc, decodeEdit, e.Timestamp);
        sc.SeekPending = false;
        NextSample(sc);
        if (_nextRootAtom != 0 && sc.Extents is null)
        {
            e.Pos = Math.Min(e.Pos, _nextRootAtom);
            e.Size = (int)Math.Min(e.Size, _nextRootAtom - e.Pos);
        }
        if (st.Discard && sc.Iamf is null) return false;

        // a shared audio packet may need decoder preroll again
        bool preroll = edit > 0 && sc.Ranges[edit - 1].BufferPreroll && current.Index < sc.Ranges[edit - 1].End, have = false;
        while (preroll && sc.EditPreroll.TryPeek(out var head) && head.Dts <= current.Index)
        {
            sc.EditPreroll.Dequeue();
            if (head.Dts == current.Index)
            {
                pkt.MoveFrom(head);
                have = true;
                break;
            }
            head.Unref();
        }
        if (!have)
        {
            try
            {
                if (!IO.CanReach(e.Pos))
                {
                    if ((e.Flags & IndexFlags.Discard) != 0 && preroll) return false;
                    throw Behind($"stream {sc.FfIndex}, offset 0x{e.Pos:x}: partial file");
                }
                if (e.Pos < 0) throw SharpFFException.InvalidData("invalid sample position");
                IO.Seek(e.Pos);
                if (st.DiscardLevel == 32 && (e.Flags & IndexFlags.Keyframe) == 0) return false;
                if (st.Par.CodecId == CodecId.Eia_608 && e.Size > 8)
                {
                    if (!ReadEia608(IO, pkt, e.Size)) throw SharpFFException.InvalidData("invalid c608 sample");
                }
                else if (sc.Iamf is not null)
                {
                    FinalizePacket(st, sc, e, current.Index, trim, pkt);
                    return ReadIamfSample(sc, pkt, e.Size);
                }
                else if (sc.Extents is { } extents) ReadExtents(extents, pkt, e.Size);
                else
                {
                    int size = e.Size;
                    if (st.Par.CodecId == CodecId.Apv && size > 4) size = (int)Math.Min(IO.ReadU32BE(), (uint)size - 4);
                    if (!IO.ReadPacket(pkt, size)) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
                }
            }
            catch (SharpFFException ex) when (ex.Code != ErrorCode.EndOfFile && !IO.Eof)
            {   // should_retry: the next call tries the same sample again
                sc.Current = current;
                throw;
            }
        }
        if (bufferPreroll)
        {
            long firstPts = SatSub(end, sc.TimeScale);
            while (sc.EditPreroll.TryPeek(out var old) && old.Pts < firstPts) sc.EditPreroll.Dequeue().Unref();
            var copy = new Packet();
            copy.Ref(pkt);
            (copy.Dts, copy.Pts) = (current.Index, pts);
            sc.EditPreroll.Enqueue(copy);
            sc.EditPrerollLast = current.Index;
        }
        else if (sc.EditPreroll.Count > 0 && sc.EditPrerollLast < current.Index)
            while (sc.EditPreroll.TryDequeue(out var old)) old.Unref();
        if (st.Par.CodecId == CodecId.Mp3 && st.NeedParsing == ParseMode.None && pkt.Size > 4 && !SharpFF.Codec.MpegAudio.MpaHeader.Check(BinaryPrimitives.ReadUInt32BigEndian(pkt.Data)))
            st.NeedParsing = ParseMode.Full;

        FinalizePacket(st, sc, e, current.Index, trim, pkt);
        bool discarded = (pkt.Flags & PacketFlags.Discard) != 0;
        if (continueGop)
        {   // keep decode time increasing when pictures of the same GOP cross a forward cut
            if (edit != decodeEdit) pkt.Pts = EditDts(sc, edit, pts);
            ref var d = ref sc.Ranges[decodeEdit];
            pkt.Dts = Math.Max(pkt.Dts, SatAdd(d.FirstDts, current.Index - d.Start));
            pkt.Dts = Math.Max(pkt.Dts, SatAdd(sc.LastEditDts, 1));
            if (discarded) pkt.Pts = Math.Max(pkt.Pts, pkt.Dts);
        }
        if (edit >= 0 && video && !discarded)
        {   // a later edit can start on a picture decoded before the last one shown
            if (edit > 0 && sc.LastShownDts != FFConst.NoPts) pkt.Dts = Math.Min(Math.Max(pkt.Dts, SatAdd(sc.LastShownDts, 1)), pkt.Pts);
            sc.LastShownDts = pkt.Dts;
        }
        FilterEncrypted(sc, pkt, current.Index, bufferPreroll);
        var desc = SampleDesc(sc, current.Index);
        if (discarded && continueGop && ((pkt.Flags & PacketFlags.Disposable) != 0 || st.Par.CodecId == CodecId.H264 && sc.Encryption is null && DisposableAvc(desc, pkt.Data))) return false;
        // a different id for the same audio configuration keeps decoder and parser state
        if (audio && desc is not null && sc.LastStsd is not null && desc != sc.LastStsd && SameAudioConfig(desc, sc.LastStsd)) desc = sc.LastStsd;
        AddStsdSideData(sc, desc, pkt);

        if (audio) discard = AudioTrim(st, sc, pkt, trim, current.Index, desc, leadingSkip, ref skip);
        else if ((leadingSkip != 0 || trim >= 0) && video && !discarded)
        {
            pkt.Pts = SatAdd(pkt.Pts, leadingSkip);
            pkt.Duration = Math.Max(0, pkt.Duration - leadingSkip);
            if (trim >= 0) pkt.Duration = Math.Clamp(SatSub(sc.Ranges[trim].MediaEnd, Math.Max(pts, sc.Ranges[trim].MediaStart)), 0, pkt.Duration);
        }
        if (skip != 0 || discard != 0) pkt.SetSideData(PacketSideDataType.SkipSamples, SkipSamplesData((uint)skip, (uint)discard));
        if (decodeEdit >= 0 && video) sc.LastEditDts = pkt.Dts;
        return true;
    }
}
