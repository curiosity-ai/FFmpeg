// Port of the fragment writing of libavformat/movenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    private const uint TfhdBaseOffset = 1, TfhdStsdId = 2, TfhdDuration = 8, TfhdSize = 0x10, TfhdFlags = 0x20, TfhdEmpty = 0x10000, TfhdBaseIsMoof = 0x20000;
    private const uint TrunDataOffset = 1, TrunFirstFlags = 4, TrunDuration = 0x100, TrunSize = 0x200, TrunFlags = 0x400, TrunCts = 0x800;
    private const uint NonSync = 0x01000000 | 0x10000, DependsNo = 0x02000000;

    /// <summary>mov_has_local_sidx.</summary>
    private bool LocalSidx => Has(MovFlags.Dash) && !Has(MovFlags.GlobalSidx | MovFlags.SkipSidx);

    private static uint FragmentFlags(in SampleEntry e) => (e.Flags & Sync) != 0 ? DependsNo : NonSync;

    private void WriteTfhd(IOWriter pb, Track t, long moofOffset)
    {
        uint flags = TfhdSize | TfhdDuration | TfhdBaseOffset | (t.Entry == 0 ? TfhdEmpty : TfhdFlags);
        if (Has(MovFlags.OmitTfhdOffset)) flags &= ~TfhdBaseOffset;
        if (Has(MovFlags.DefaultBaseMoof)) flags = flags & ~TfhdBaseOffset | TfhdBaseIsMoof;
        if (Has(MovFlags.Cmaf)) flags |= TfhdStsdId;
        if (t.Mode == Mode.Ism) flags &= ~(TfhdSize | TfhdDuration | TfhdBaseOffset | TfhdStsdId);
        long pos = Begin(pb, "tfhd");
        pb.WriteU32BE(flags);
        pb.WriteU32BE((uint)t.TrackId);
        if ((flags & TfhdBaseOffset) != 0) pb.WriteU64BE((ulong)moofOffset);
        if ((flags & TfhdStsdId) != 0) pb.WriteU32BE(1);
        if ((flags & TfhdDuration) != 0)
        {
            t.DefaultDuration = ClusterDuration(t, 0);
            pb.WriteU32BE((uint)t.DefaultDuration);
        }
        t.DefaultSize = (flags & TfhdSize) == 0 ? -1 : t.Entry != 0 ? t.Cluster[0].Size : 1;
        if ((flags & TfhdSize) != 0) pb.WriteU32BE((uint)t.DefaultSize);
        if ((flags & TfhdFlags) != 0)
        {
            t.DefaultFlags = t.Entry > 1 ? FragmentFlags(t.Cluster[1]) : t.Par.CodecType == MediaType.Video ? NonSync : DependsNo;
            pb.WriteU32BE(t.DefaultFlags);
        }
        End(pb, pos);
    }

    private void WriteTrun(IOWriter pb, Track t, int moofSize, int first, int end)
    {
        uint flags = TrunDataOffset;
        var e = t.Entries;
        for (int i = first; i < end; i++)
        {
            if (ClusterDuration(t, i) != t.DefaultDuration) flags |= TrunDuration;
            if (e[i].Size != t.DefaultSize) flags |= TrunSize;
            if (i > first && FragmentFlags(e[i]) != t.DefaultFlags) flags |= TrunFlags;
        }
        if ((flags & TrunFlags) == 0 && t.Entry > first && FragmentFlags(e[first]) != t.DefaultFlags) flags |= TrunFirstFlags;
        if (t.Ctts) flags |= TrunCts;
        long pos = Begin(pb, "trun");
        pb.WriteU32BE(flags | (Has(MovFlags.NegativeCtsOffsets) ? 1u << 24 : 0));
        pb.WriteU32BE((uint)(end - first));
        if (Has(MovFlags.OmitTfhdOffset) && t.DataOffset != 0) pb.WriteU32BE((uint)e[first].Pos);
        else pb.WriteU32BE((uint)(moofSize + 8 + t.DataOffset + e[first].Pos));
        if ((flags & TrunFirstFlags) != 0) pb.WriteU32BE(FragmentFlags(e[first]));
        for (int i = first; i < end; i++)
        {
            if ((flags & TrunDuration) != 0) pb.WriteU32BE((uint)ClusterDuration(t, i));
            if ((flags & TrunSize) != 0) pb.WriteU32BE(e[i].Size);
            if ((flags & TrunFlags) != 0) pb.WriteU32BE(FragmentFlags(e[i]));
            if ((flags & TrunCts) != 0) pb.WriteU32BE((uint)e[i].Cts);
        }
        End(pb, pos);
    }

    /// <summary>mov_write_moof_tag_internal. A size of 0 only measures; fileOffset is where pb will be written.</summary>
    private void WriteMoof(IOWriter pb, int tracks, int moofSize, long fileOffset)
    {
        long pos = Begin(pb, "moof");
        pb.WriteU32BE(16);
        pb.WriteTag("mfhd");
        pb.WriteU32BE(0);
        pb.WriteU32BE((uint)_fragmentNumber);
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (tracks >= 0 && i != tracks || t.Entry == 0) continue;
            long traf = Begin(pb, "traf");
            WriteTfhd(pb, t, fileOffset);
            var e = t.Entries;
            if (_mode != Mode.Ism)
            {
                pb.WriteU32BE(20);
                pb.WriteTag("tfdt");
                pb.WriteU32BE(1 << 24);
                pb.WriteU64BE((ulong)(e[0].Dts - t.StartDts));
            }
            int start = 0;
            for (int k = 1; k < e.Length; k++)
                if ((e[k - 1].Flags & EndTrun) != 0 || e[k].Pos != e[k - 1].Pos + e[k - 1].Size)
                {
                    WriteTrun(pb, t, moofSize, start, k);
                    start = k;
                }
            WriteTrun(pb, t, moofSize, start, e.Length);
            if (_mode == Mode.Ism)
            {
                long time = e[0].Dts + e[0].Cts;
                pb.WriteU32BE(44);
                pb.WriteTag("uuid");
                pb.Write([0x6d, 0x1d, 0x9b, 0x05, 0x42, 0xd5, 0x44, 0xe6, 0x80, 0xe2, 0x14, 0x1d, 0xaf, 0xf7, 0x57, 0xb2, 1, 0, 0, 0]);
                pb.WriteU64BE((ulong)time);
                pb.WriteU64BE((ulong)(t.EndPts - time));
                if (_lookahead != 0)
                {
                    int size = 16 + 4 + 1 + 16 * _lookahead;
                    if (moofSize != 0 && t.Fragments.Count > 0 && t.Fragments[^1] is { TfrfOffset: 0 } info) t.Fragments[^1] = info with { TfrfOffset = fileOffset + pb.Position };
                    pb.WriteU32BE((uint)size + 8);
                    pb.WriteTag("free");
                    Fill(pb, size);
                }
            }
            t.Encryption?.WriteTables(pb, -pos, false);
            End(pb, traf);
        }
        End(pb, pos);
    }

    /// <summary>mov_write_tfrf_tags: tells the previous fragments about the one being added.</summary>
    private void WriteTfrf(Track t)
    {
        if (_lookahead == 0) return;
        long pos = IO.Position;
        for (int i = 0; i < _lookahead; i++)
        {
            int entry = t.Fragments.Count - 2 - i, n = i + 1;
            if (entry < 0) break;
            IO.Seek(t.Fragments[entry].TfrfOffset);
            IO.WriteU32BE((uint)(8 + 16 + 4 + 1 + 16 * n));
            IO.WriteTag("uuid");
            IO.Write([0xd4, 0x80, 0x7e, 0xf2, 0xca, 0x39, 0x46, 0x95, 0x8e, 0x54, 0x26, 0xcb, 0x9e, 0x46, 0xa7, 0x9f, 1, 0, 0, 0, (byte)n]);
            for (int k = 0; k < n; k++)
            {
                IO.WriteU64BE((ulong)t.Fragments[entry + 1 + k].Time);
                IO.WriteU64BE((ulong)t.Fragments[entry + 1 + k].Duration);
            }
            if (n >= _lookahead) continue;
            int free = 16 * (_lookahead - n);
            IO.WriteU32BE((uint)free);
            IO.WriteTag("free");
            Fill(IO, free - 8);
        }
        IO.Seek(pos);
    }

    /// <summary>mov_add_tfra_entries.</summary>
    private void AddFragmentInfo(int tracks, long size)
    {
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (tracks >= 0 && i != tracks || t.Entry == 0) continue;
            ref var c = ref t.Cluster[0];
            long time = c.Dts + c.Cts;
            var info = new FragmentInfo { Offset = IO.Position, Size = (int)size, Time = Math.Max(time, 0), Duration = t.EndPts - time + Math.Min(time, 0) };
            info.TfraTime = _mode != Mode.Ism && !t.HasEditList && Has(MovFlags.NegativeCtsOffsets) ? Math.Max(0, c.Dts - t.StartDts + c.Cts) : info.Time;
            t.Fragments.Add(info);
            WriteTfrf(t);
        }
    }

    /// <summary>mov_write_sidx_tags. Returns the size; only measures when there is no output.</summary>
    private int WriteSidx(IOWriter? pb, int tracks, int refSize)
    {
        int total = 0;
        for (int round = 0; round < 2; round++)
        {
            _box.Reset();
            for (int i = 0; i < _tracks.Count; i++)
            {
                var t = _tracks[i];
                if (tracks >= 0 && i != tracks || t.Entry == 0 && refSize > 0) continue;
                total -= WriteSidx(_box.IO, t, refSize, total);
            }
            if (round != 0) break;
            total = _box.Length;
            if (pb is null) return total;
        }
        pb!.Write(_box.Data);
        return _box.Length;
    }

    private static int WriteSidx(IOWriter pb, Track t, int refSize, int total)
    {
        long pos = pb.Position, time, duration = 0;
        bool sap = false;
        int entries = 1;
        if (t.Entry != 0)
        {
            time = t.Cluster[0].Dts + t.Cluster[0].Cts;
            duration = t.EndPts - time + Math.Min(time, 0);
            time = Math.Max(time, 0);
            sap = (t.Cluster[0].Flags & Sync) != 0;
        }
        else
        {
            entries = t.Fragments.Count;
            if (entries == 0) return 0;
            time = t.Fragments[0].Time;
        }
        int size = 40 + 12 * entries;
        pb.WriteU32BE((uint)size);
        pb.WriteTag("sidx");
        pb.WriteU32BE(1 << 24);
        pb.WriteU32BE((uint)t.TrackId);
        pb.WriteU32BE(t.Timescale);
        pb.WriteU64BE((ulong)time);
        pb.WriteU64BE((ulong)((long)total - size));
        pb.WriteU16BE(0);
        pb.WriteU16BE((ushort)entries);
        for (int i = 0; i < entries; i++)
        {
            if (t.Entry == 0)
            {
                var f = t.Fragments[i];
                if (i > 1 && f.Offset != t.Fragments[i - 1].Offset + t.Fragments[i - 1].Size) Log.Error("Non-consecutive fragments, writing incorrect sidx");
                (duration, refSize, sap) = (f.Duration, f.Size, true);
            }
            pb.WriteU32BE((uint)refSize & 0x7fffffff);
            pb.WriteU32BE((uint)duration);
            pb.WriteU32BE(sap ? 1u << 31 : 0);
        }
        return (int)(pb.Position - pos);
    }

    private void WritePrft(int tracks)
    {
        if (tracks > 0 || _writePrft is not (1 or 2)) return;
        var t = _tracks[0];
        if (t.Entry == 0 || t.Cluster[0].Pts == FFConst.NoPts)
        {
            Log.Warn("Unable to write PRFT, no entries in the track or first PTS is invalid");
            return;
        }
        const long NtpOffset = 2208988800L * 1000000;
        long us, now = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;
        uint flags = 24;
        if (_writePrft == 2) us = MathUtil.RescaleQ(t.Cluster[0].Pts, t.St!.TimeBase, new(1, 1000000));
        else if (t.Prft.Wallclock != 0) (us, flags) = (t.Prft.Wallclock / 1000 * 1000, (uint)t.Prft.Flags);
        else us = now / 1000 * 1000;
        us += NtpOffset;
        var pb = IO;
        pb.WriteU32BE(32);
        pb.WriteTag("prft");
        pb.WriteU32BE(1u << 24 | flags & 0xffffff);
        pb.WriteU32BE((uint)t.TrackId);
        pb.WriteU64BE((ulong)(us / 1000000) << 32 | (ulong)(us % 1000000 * 0xFFFFFFFF / 1000000));
        pb.WriteU64BE((ulong)t.Cluster[0].Pts);
    }

    /// <summary>mov_write_moof_tag.</summary>
    private void WriteMoofTo(int tracks, long mdatSize)
    {
        _box.Reset();
        WriteMoof(_box.IO, tracks, 0, 0);
        int size = _box.Length;
        long total = size + 8 + mdatSize;
        if (LocalSidx) WriteSidx(IO, tracks, (int)total);
        WritePrft(tracks);
        if (Has(MovFlags.GlobalSidx) || !Has(MovFlags.SkipTrailer) || _lookahead != 0)
        {
            AddFragmentInfo(tracks, total);
            if (!Has(MovFlags.GlobalSidx) && Has(MovFlags.SkipTrailer))
                for (int i = 0; i < _tracks.Count; i++)
                    if ((tracks < 0 || i == tracks) && _tracks[i] is { Entry: > 0 } t && t.Fragments.Count > _lookahead + 1) t.Fragments.RemoveRange(0, t.Fragments.Count - _lookahead - 1);
        }
        _box.Reset();
        WriteMoof(_box.IO, tracks, size, IO.Position);
        IO.Write(_box.Data);
    }

    private void WriteMfra()
    {
        _box.Reset();
        var pb = _box.IO;
        long pos = Begin(pb, "mfra");
        foreach (var t in _tracks)
        {
            if (t.Fragments.Count == 0) continue;
            pb.WriteU32BE((uint)(24 + 19 * t.Fragments.Count));
            pb.WriteTag("tfra");
            pb.WriteU32BE(1 << 24);
            pb.WriteU32BE((uint)t.TrackId);
            pb.WriteU32BE(0);
            pb.WriteU32BE((uint)t.Fragments.Count);
            foreach (var f in t.Fragments)
            {
                pb.WriteU64BE((ulong)f.TfraTime);
                pb.WriteU64BE((ulong)(f.Offset + t.DataOffset));
                pb.WriteU24BE(0x010101);
            }
        }
        pb.WriteU32BE(16);
        pb.WriteTag("mfro");
        pb.WriteU32BE(0);
        pb.WriteU32BE((uint)pb.Position + 4);
        End(pb, pos);
        IO.Write(_box.Data);
    }

    // Flushing

    /// <summary>mov_flush_fragment_interleaving.</summary>
    private void FlushInterleaved(Track t)
    {
        if (t.Mdat is null) return;
        _mdat ??= new();
        long offset = _mdat.IO.Position;
        _mdat.IO.Write(t.Mdat.Data);
        t.Mdat.Reset();
        for (int i = t.EntriesFlushed; i < t.Entry; i++) t.Cluster[i].Pos += offset;
        t.EntriesFlushed = t.Entry;
    }

    /// <summary>mov_finish_fragment.</summary>
    private void FinishFragment(Track t, long position)
    {
        if (t.Entry == 0) return;
        if (Has(MovFlags.HybridFragmented))
        {
            foreach (ref var e in t.Entries)
            {
                e.Pos += position + t.DataOffset;
                if (t.WrittenCount == 0) (e.ChunkNum, e.SamplesInChunk) = (0, e.Samples);
            }
            if (t.Written.Length < t.WrittenCount + t.Entry) Array.Resize(ref t.Written, Math.Max(t.Written.Length * 2, t.WrittenCount + t.Entry));
            t.Entries.CopyTo(t.Written.AsSpan(t.WrittenCount));
            t.WrittenCount += t.Entry;
        }
        t.Encryption?.Flush();
        if (t.Bounds is { } b) MeasureFragment(t, b);
        t.Entry = 0;
        t.EntriesFlushed = 0;
        t.EndReliable = false;
    }

    /// <summary>mov_shift_leading_pictures.</summary>
    private static void ShiftLeadingPictures(Track t)
    {
        if (t.Mode == Mode.Ism || t.DtsShift == FFConst.NoPts || t.DtsShiftFinal || t.Entry == 0) return;
        t.DtsShiftFinal = true;
        var es = t.Entries;
        long shift = 0, max = es[0].Cts;
        bool first = true;
        foreach (ref readonly var e in es)
        {
            if (!first) shift = Math.Min(shift, e.Dts + e.Cts - es[0].Dts);
            first = false;
            max = Math.Max(max, e.Cts);
        }
        if (t.EndPts != FFConst.NoPts) max = Math.Max(max, t.EndPts - (t.StartDts + t.TrackDuration));
        if (shift == 0 || max > int.MaxValue + shift) return;
        long offset = es[0].Dts - t.StartDts;
        if (offset != 0 || t.StartDtsExplicit)
        {
            if (offset < -shift) return;
            t.TrackDuration += shift;
        }
        else
        {
            t.StartDts += shift;
            if (t.StartCts != FFConst.NoPts) t.StartCts -= shift;
        }
        foreach (ref var e in es)
        {
            e.Dts += shift;
            e.Cts -= (int)shift;
        }
        t.DtsShift += shift;
        t.Ctts = true;
    }

    /// <summary>mov_set_initial_moov_offsets.</summary>
    private void SetInitialOffsets(long pos)
    {
        bool changed;
        do
        {
            _moovFileOffset = pos;
            int size = MoovSize();
            changed = false;
            foreach (var t in _tracks)
            {
                bool wide = Wide(t);
                t.DataOffset = pos + size + 8;
                changed |= wide != Wide(t);
            }
        } while (changed);

        static bool Wide(Track t) => t.Entry > 0 && t.Cluster[t.Entry - 1].Pos + t.DataOffset > uint.MaxValue;
    }

    internal override bool FlushPackets()
    {
        Flush(true, false);
        return !(Has(MovFlags.Fragment) && _mdatSize != 0);
    }

    /// <summary>mov_auto_flush_fragment.</summary>
    private void AutoFlush(bool force, bool trailer)
    {
        bool had = _moovWritten;
        Flush(force, trailer);
        if (!had && Has(MovFlags.DelayMoov)) Flush(force, trailer);
    }

    private void Flush(bool force, bool trailer)
    {
        if (_flushError is not null) throw _flushError;
        try { FlushFragment(force, trailer); }
        catch (SharpFFException e)
        {
            _flushError = e;
            throw;
        }
    }

    /// <summary>mov_flush_fragment_internal.</summary>
    private void FlushFragment(bool force, bool trailer)
    {
        if (!Has(MovFlags.Fragment)) return;
        // the packets waiting in the interleaving queues tell how long the last samples are
        for (int i = 0; i < Streams.Count; i++)
        {
            var t = _streamTracks[i];
            if (t.EndReliable || t.EndTrimmed || PeekQueued?.Invoke(i) is not { } next) continue;
            SetEnd(t, next.Pts, next.Dts + (t.DtsShift != FFConst.NoPts ? t.DtsShift : 0), next.Flags);
        }
        foreach (var t in _tracks)
        {
            if (t.Entry <= 1 || ClusterDuration(t, t.Entry - 1) != 0 || !trailer && t.Par.CodecId == CodecId.Mov_text && t.LastIsSubtitleEnd) continue;
            int d = ClusterDuration(t, t.Entry - 2);
            t.TrackDuration += d;
            t.EndPts += d;
            if (!_durationWarned) Log.Warn("Estimating the duration of the last packet in a fragment, consider setting the duration field in AVPacket instead.");
            _durationWarned = true;
        }

        if (!_moovWritten)
        {
            long pos = IO.Position;
            if (!force && _tracks.Exists(static t => t.Entry == 0 && !IsCover(t.St))) return;
            if (!Has(MovFlags.DelayMoov) || _useEditList != 0) foreach (var t in _tracks) ShiftLeadingPictures(t);
            if (!Has(MovFlags.EmptyMoov)) SetInitialOffsets(pos);
            if (Has(MovFlags.DelayMoov) && !Has(MovFlags.HybridFragmented))
            {
                _box.Reset();
                WriteIdentification(_box.IO);
                IO.Write(_box.Data);
            }
            WriteMoovTo(IO);
            MoovEnd = IO.Position;
            if (!Has(MovFlags.DelayMoov) && _mdat is not null)
            {
                IO.WriteU32BE((uint)_mdat.Length + 8);
                IO.WriteTag("mdat");
                IO.Write(_mdat.Data);
                _mdat.Reset();
            }
            if (Has(MovFlags.GlobalSidx)) _reservedHeaderPos = IO.Position;
            _moovWritten = true;
            if (Has(MovFlags.DelayMoov)) return;
            _mdatSize = 0;
            foreach (var t in _tracks) FinishFragment(t, 0);
            return;
        }

        foreach (var t in _tracks) ShiftLeadingPictures(t);
        long size = 0;
        if (_fragInterleave != 0)
        {
            foreach (var t in _tracks) FlushInterleaved(t);
            if (_mdat is null) return;
            size = _mdat.Length;
        }
        int first = -1;
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            t.DataOffset = Has(MovFlags.SeparateMoof) || _fragInterleave != 0 ? 0 : size;
            if (t.Entry == 0) continue;
            if (t.Mdat is not null) size += t.Mdat.Length;
            if (first < 0) first = i;
        }
        if (size == 0) return;
        long start = 0;
        for (int i = first; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (t.Entry == 0) continue;
            bool separate = Has(MovFlags.SeparateMoof);
            if (separate) size = t.Mdat!.Length;
            if (separate || i == first)
            {
                WriteMoofTo(separate ? i : -1, size);
                _fragmentNumber++;
                IO.WriteU32BE((uint)size + 8);
                IO.WriteTag("mdat");
                start = IO.Position;
            }
            FinishFragment(t, start);
            if ((_fragInterleave == 0 ? t.Mdat : _mdat) is not { } data) continue;
            IO.Write(data.Data);
            data.Reset();
        }
        _mdatSize = 0;
    }
}
