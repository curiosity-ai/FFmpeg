// Port of the sample tables, the track and movie boxes and ftyp of libavformat/movenc.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    private static uint Fcc(ReadOnlySpan<char> s) => s[0] | (uint)s[1] << 8 | (uint)s[2] << 16 | (uint)s[3] << 24;

    private static long Begin(IOWriter pb, string tag)
    {
        long pos = pb.Position;
        pb.WriteU32BE(0);
        pb.WriteTag(tag);
        return pos;
    }

    /// <summary>update_size.</summary>
    private static void End(IOWriter pb, long pos)
    {
        long end = pb.Position;
        pb.Seek(pos);
        pb.WriteU32BE((uint)(end - pos));
        pb.Seek(end);
    }

    private static void Fill(IOWriter pb, int n)
    {
        for (; n >= 8; n -= 8) pb.WriteU64BE(0);
        for (; n > 0; n--) pb.WriteByte(0);
    }

    /// <summary>For the boxes whose errors the C code ignores. The action must not write before it fails.</summary>
    private static void Attempt(Action a)
    {
        try { a(); }
        catch (SharpFFException e) when (e.Code != ErrorCode.NotSupported) { Log.Error(e.Message); }
    }

    private static byte[]? SideOf(Track t, int type) => Matroska.MatroskaMuxer.Side(t.St!.Par, type);

    private static bool IsClcp(Track t) => t.Tag == Fcc("c708") || t.Tag == Fcc("c608");
    private static bool IsCover(MediaStream? st) => st?.Disposition == Disposition.AttachedPic;

    // Sample tables

    /// <summary>get_cluster_duration.</summary>
    private static int ClusterDuration(Track t, int i)
    {
        if (i >= t.Entry) return 0;
        long next = i + 1 == t.Entry ? t.TrackDuration + t.StartDts : t.Cluster[i + 1].Dts, d = next - t.Cluster[i].Dts;
        return d is >= 0 and <= int.MaxValue ? (int)d : throw SharpFFException.InvalidData("invalid sample duration");
    }

    /// <summary>build_chunks.</summary>
    private static void BuildChunks(Track t)
    {
        var e = t.Entries;
        int c = 0;
        ulong size = e[0].Size;
        e[0].ChunkNum = 1;
        if (t.ChunkCount != 0) return;
        t.ChunkCount = 1;
        for (int i = 1; i < e.Length; i++)
        {
            if ((ulong)e[c].Pos + size == (ulong)e[i].Pos && e[c].StsdIndex == e[i].StsdIndex && size + e[i].Size < 1 << 20)
            {
                size += e[i].Size;
                e[c].SamplesInChunk += e[i].Samples;
            }
            else
            {
                e[i].ChunkNum = e[c].ChunkNum + 1;
                c = i;
                size = e[i].Size;
                t.ChunkCount++;
            }
        }
    }

    private void WriteStts(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "stts");
        pb.WriteU64BE(0);
        uint n = 0;
        if (t.Par.CodecType == MediaType.Audio && !t.AudioVbr)
        {
            n = 1;
            pb.WriteU32BE((uint)t.SampleCount);
            pb.WriteU32BE(1);
        }
        else
            for (int i = 0; i < t.Entry;)
            {
                int d = ClusterDuration(t, i), first = i;
                while (++i < t.Entry && ClusterDuration(t, i) == d) { }
                pb.WriteU32BE((uint)(i - first));
                pb.WriteU32BE((uint)(t.Iamf is not null && t.Par.CodecId == CodecId.Opus ? MathUtil.Rescale(d, 48000, t.Par.SampleRate) : d));
                n++;
            }
        EndCounted(pb, pos, n);
    }

    /// <summary>Patches the entry count after version and flags, and the size.</summary>
    private static void EndCounted(IOWriter pb, long pos, uint count)
    {
        long end = pb.Position;
        pb.Seek(pos);
        pb.WriteU32BE((uint)(end - pos));
        pb.Seek(pos + 12);
        pb.WriteU32BE(count);
        pb.Seek(end);
    }

    private void WriteCtts(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "ctts");
        pb.WriteU32BE(Has(MovFlags.NegativeCtsOffsets) ? 1u << 24 : 0);
        pb.WriteU32BE(0);
        uint n = 0;
        var e = t.Entries;
        for (int i = 0; i < e.Length; n++)
        {
            int cts = e[i].Cts, first = i;
            while (++i < e.Length && e[i].Cts == cts) { }
            pb.WriteU32BE((uint)(i - first));
            pb.WriteU32BE((uint)cts);
        }
        EndCounted(pb, pos, n);
    }

    private static void WriteStss(IOWriter pb, Track t, uint flag)
    {
        long pos = Begin(pb, flag == Sync ? "stss" : "stps");
        pb.WriteU64BE(0);
        uint n = 0;
        var e = t.Entries;
        for (int i = 0; i < e.Length; i++)
        {
            if ((e[i].Flags & flag) == 0) continue;
            pb.WriteU32BE((uint)i + 1);
            n++;
        }
        EndCounted(pb, pos, n);
    }

    private static void WriteSdtp(IOWriter pb, Track t)
    {
        pb.WriteU32BE((uint)(12 + t.Entry));
        pb.WriteTag("sdtp");
        pb.WriteU32BE(0);
        foreach (ref readonly var e in t.Entries)
            pb.WriteByte((byte)(((e.Flags & Sync) != 0 ? 2 : 1) << 4 | ((e.Flags & Disposable) != 0 ? 2 : 0) << 2));
    }

    private static void WriteStsc(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "stsc");
        pb.WriteU64BE(0);
        uint n = 0;
        int val = -1, idx = -1;
        foreach (ref readonly var e in t.Entries)
        {
            if (e.ChunkNum == 0 || val == e.SamplesInChunk && idx == e.StsdIndex) continue;
            pb.WriteU32BE((uint)e.ChunkNum);
            pb.WriteU32BE((uint)e.SamplesInChunk);
            pb.WriteU32BE((uint)e.StsdIndex + 1);
            (val, idx) = (e.SamplesInChunk, e.StsdIndex);
            n++;
        }
        EndCounted(pb, pos, n);
    }

    private static void WriteStsz(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "stsz");
        pb.WriteU32BE(0);
        bool equal = true;
        uint n = 0;
        var es = t.Entries;
        uint first = es.IsEmpty ? 0 : es[0].Size / (uint)es[0].Samples;
        foreach (ref readonly var e in es)
        {
            equal &= e.Size / (uint)e.Samples == first;
            n += (uint)e.Samples;
        }
        equal &= !es.IsEmpty;
        pb.WriteU32BE(equal ? Math.Max(1, first) : 0);
        pb.WriteU32BE(n);
        if (!equal)
            foreach (ref readonly var e in es)
            {
                uint size = e.Size / (uint)e.Samples;
                for (int j = 0; j < e.Samples; j++) pb.WriteU32BE(size);
            }
        End(pb, pos);
    }

    private static void WriteStco(IOWriter pb, Track t)
    {
        var es = t.Entries;
        bool wide = !es.IsEmpty && es[^1].Pos + t.DataOffset > uint.MaxValue;
        long pos = Begin(pb, wide ? "co64" : "stco");
        pb.WriteU32BE(0);
        pb.WriteU32BE((uint)t.ChunkCount);
        foreach (ref readonly var e in es)
        {
            if (e.ChunkNum == 0) continue;
            if (wide) pb.WriteU64BE((ulong)(e.Pos + t.DataOffset));
            else pb.WriteU32BE((uint)(e.Pos + t.DataOffset));
        }
        End(pb, pos);
    }

    /// <summary>mov_preroll_write_stbl_atoms.</summary>
    private static void WritePreroll(IOWriter pb, Track t)
    {
        if (t.Entry == 0) return;
        var groups = new List<(int Count, int Distance, int Index)>();
        int group = 0;
        if (t.Par.CodecId == CodecId.Opus)
        {
            for (int i = 0; i < t.Entry; i++)
            {
                int left = 3840, distance = 0;
                for (int j = i - 1; j >= 0; j--)
                {
                    left -= ClusterDuration(t, j);
                    distance++;
                    if (left <= 0) break;
                }
                if (left > 0) distance = 0;
                if (distance > 32) return;
                if (i != 0 && distance == groups[^1].Distance) groups[^1] = groups[^1] with { Count = groups[^1].Count + 1 };
                else groups.Add((1, distance, distance != 0 ? ++group : 0));
            }
        }
        else groups.Add(((int)t.SampleCount, 1, ++group));
        if (group == 0) return;
        pb.WriteU32BE((uint)(24 + group * 2));
        pb.WriteTag("sgpd");
        pb.WriteU32BE(1 << 24);
        pb.WriteTag("roll");
        pb.WriteU32BE(2);
        pb.WriteU32BE((uint)group);
        foreach (var g in groups) if (g.Index != 0) pb.WriteU16BE((ushort)-g.Distance);
        pb.WriteU32BE((uint)(20 + groups.Count * 8));
        pb.WriteTag("sbgp");
        pb.WriteU32BE(0);
        pb.WriteTag("roll");
        pb.WriteU32BE((uint)groups.Count);
        foreach (var g in groups)
        {
            pb.WriteU32BE((uint)g.Count);
            pb.WriteU32BE((uint)g.Index);
        }
    }

    private void WriteStbl(IOWriter pb, Track t)
    {
        var par = t.Par;
        bool video = par.CodecType == MediaType.Video;
        long pos = Begin(pb, "stbl");
        WriteStsd(pb, t);
        WriteStts(pb, t);
        if ((video || par.CodecId is CodecId.Truehd or CodecId.Mpegh_3d_audio || par.CodecId == CodecId.Aac && par.Profile == 41)
            && t.HasKeyframes != 0 && t.HasKeyframes < t.Entry) WriteStss(pb, t, Sync);
        if (video && t.HasDisposable && t.Entry != 0) WriteSdtp(pb, t);
        if (t.Mode == Mode.Mov && t.Stps) WriteStss(pb, t, PartialSync);
        if (video && t.Ctts && t.Entry != 0) WriteCtts(pb, t);
        WriteStsc(pb, t);
        WriteStsz(pb, t);
        WriteStco(pb, t);
        if (t.Encryption is { } c && t.Entry != 0)
        {
            c.WriteTables(pb, _moovFileOffset, true);
            if (!Has(MovFlags.HybridFragmented)) c.TotalNeeded = false;
        }
        if (par.CodecId is CodecId.Opus or CodecId.Aac) WritePreroll(pb, t);
        End(pb, pos);
    }

    // Media boxes

    private static void WriteGmhd(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "gmhd");
        pb.WriteU32BE(0x18);
        pb.WriteTag("gmin");
        pb.WriteU32BE(0);
        pb.WriteU16BE(0x40);
        for (int i = 0; i < 3; i++) pb.WriteU16BE(0x8000);
        pb.WriteU32BE(0);
        if (t.Tag != Fcc("c608"))
        {
            pb.WriteU32BE(0x2C);
            pb.WriteTag("text");
            pb.WriteU16BE(1);
            Fill(pb, 12);
            pb.WriteU32BE(1);
            Fill(pb, 12);
            pb.WriteU32BE(0x4000);
            pb.WriteU16BE(0);
        }
        if (t.Par.CodecTag == Fcc("tmcd"))
        {
            long p = Begin(pb, "tmcd"), q = Begin(pb, "tcmi");
            pb.WriteU64BE(0);
            pb.WriteU32BE(12 << 16);
            Fill(pb, 6);
            pb.WriteU16BE(0xffff);
            pb.WriteU32BE(0xffffffff);
            pb.Write("\x0dLucida Grande"u8);
            End(pb, q);
            End(pb, p);
        }
        else if (t.Par.CodecTag == Fcc("gpmd") || t.Tag == Fcc("dbgi"))
        {
            pb.WriteU32BE(12);
            pb.WriteTag(t.Par.CodecTag == Fcc("gpmd") ? "gpmd" : "dbgi");
            pb.WriteU32BE(0);
        }
        else if (t.Tag == Fcc("djmd"))
        {
            pb.WriteU32BE(8);
            pb.WriteTag("djmd");
        }
        End(pb, pos);
    }

    private void WriteHdlr(IOWriter pb, Track? t)
    {
        string type = "url ", descr = "DataHandler";
        if (t is not null)
        {
            uint ctag = t.Par.CodecTag;
            (type, descr) = t.Par.CodecType switch
            {
                MediaType.Video when _mode == Mode.Avif => (t == _tracks[0] ? "pict" : "auxv", "PictureHandler"),
                MediaType.Video => ("vide", "VideoHandler"),
                MediaType.Audio => ("soun", "SoundHandler"),
                MediaType.Subtitle when IsClcp(t) => ("clcp", "ClosedCaptionHandler"),
                MediaType.Subtitle => (t.Tag == Fcc("tx3g") ? "sbtl" : t.Tag == Fcc("mp4s") ? "subp" : t.Tag == Fcc("stpp") ? "subt" : "text", "SubtitleHandler"),
                _ when ctag == Fcc("tmcd") => ("tmcd", "TimeCodeHandler"),
                _ when ctag == Fcc("gpmd") => ("meta", "GoPro MET"),
                _ when t.Tag == Fcc("djmd") => ("meta", "CAM meta"),
                _ when t.Tag == Fcc("dbgi") => ("meta", "CAM dbgi"),
                _ => ("url ", "DataHandler"),
            };
            if (t.St is not null && Meta.Get(t.St.Metadata, "handler_name") is { Length: > 0 } name) descr = name;
        }
        if (Options.GetInt("empty_hdlr_name", 0) != 0) descr = "";
        long pos = Begin(pb, "hdlr");
        pb.WriteU32BE(0);
        if (t is null) pb.WriteTag("dhlr");
        else if (t.Mode == Mode.Mov) pb.WriteTag("mhlr");
        else pb.WriteU32BE(0);
        pb.WriteTag(type);
        Fill(pb, 12);
        var b = Utf8Text.Encode(descr);
        if (t is null || t.Mode == Mode.Mov) pb.WriteByte((byte)b.Length);
        pb.Write(b);
        if (t is not null && t.Mode != Mode.Mov) pb.WriteByte(0);
        End(pb, pos);
    }

    private void WriteMinf(IOWriter pb, Track t)
    {
        long pos = Begin(pb, "minf");
        if (t.Par.CodecType == MediaType.Video)
        {
            pb.WriteU32BE(20);
            pb.WriteTag("vmhd");
            pb.WriteU32BE(1);
            pb.WriteU16BE((ushort)(t.Mode == Mode.Mov ? t.Par.AlphaMode switch { 1 => 0x102, 2 => 0x100, _ => 0 } : 0)); // mov_graphics_mode
            pb.WriteU16BE(0);
            pb.WriteU32BE(0);
        }
        else if (t.Par.CodecType == MediaType.Audio)
        {
            pb.WriteU32BE(16);
            pb.WriteTag("smhd");
            pb.WriteU64BE(0);
        }
        else if (t.Par.CodecType == MediaType.Subtitle)
        {
            if (t.Tag == Fcc("text") || IsClcp(t)) WriteGmhd(pb, t);
            else Empty(t.Tag == Fcc("stpp") ? "sthd" : "nmhd");
        }
        else if (t.Tag == Fcc("tmcd"))
        {
            if (t.Mode != Mode.Mov) Empty("nmhd");
            else WriteGmhd(pb, t);
        }
        else if (t.Tag == Fcc("gpmd") || t.Tag == Fcc("djmd") || t.Tag == Fcc("dbgi")) WriteGmhd(pb, t);
        if (t.Mode == Mode.Mov) WriteHdlr(pb, null);
        pb.WriteU32BE(36);
        pb.WriteTag("dinf");
        pb.WriteU32BE(28);
        pb.WriteTag("dref");
        pb.WriteU32BE(0);
        pb.WriteU32BE(1);
        pb.WriteU32BE(12);
        pb.WriteTag("url ");
        pb.WriteU32BE(1);
        WriteStbl(pb, t);
        End(pb, pos);

        void Empty(string tag)
        {
            pb.WriteU32BE(12);
            pb.WriteTag(tag);
            pb.WriteU32BE(0);
        }
    }

    // Durations

    /// <summary>get_pts_range.</summary>
    private (long Start, long End) PtsRange(Track t, bool elst, bool mdhd)
    {
        if (t.Tag == Fcc("tmcd") && _metaTimecodes != 0 && t.Sources.Count != 0)
        {
            var src = _tracks[t.Sources[0]];
            var (s, e) = PtsRange(src, elst, mdhd);
            return (MathUtil.Rescale(s, t.Timescale, src.Timescale), MathUtil.Rescale(e, t.Timescale, src.Timescale));
        }
        if (!mdhd && t.EndPts != FFConst.NoPts && t.StartDts != FFConst.NoPts && t.StartCts != FFConst.NoPts)
            return (t.StartDts + t.StartCts - t.StartDelay, elst ? t.ElstEndPts : t.EndPts);
        return (0, t.TrackDuration != 0 ? t.TrackDuration + t.StartDelay : 0);
    }

    /// <summary>calc_pts_duration.</summary>
    private long PtsDuration(Track t)
    {
        var (s, e) = PtsRange(t, false, false);
        return _useEditList != 0 ? e : e - s;
    }

    private static int BoxVersion(Track? t, long duration) => t?.Mode == Mode.Ism || duration >= int.MaxValue ? 1 : 0;

    private static void WriteTimes(IOWriter pb, int version, long value)
    {
        if (version == 1) pb.WriteU64BE((ulong)value);
        else pb.WriteU32BE((uint)value);
    }

    private void WriteMdhd(IOWriter pb, Track t)
    {
        var (s, e) = PtsRange(t, false, true);
        long duration = e - s;
        int v = BoxVersion(t, duration);
        pb.WriteU32BE(v == 1 ? 44u : 32);
        pb.WriteTag("mdhd");
        pb.WriteU32BE((uint)v << 24);
        WriteTimes(pb, v, t.Time);
        WriteTimes(pb, v, t.Time);
        pb.WriteU32BE(t.Timescale);
        WriteTimes(pb, v, t.Entry != 0 ? duration : _mode == Mode.Ism ? -1 : 0);
        pb.WriteU16BE((ushort)t.Language);
        pb.WriteU16BE(0);
        if (v != 0 && t.Mode == Mode.Mov) Log.Error("FATAL error, file duration too long for timebase, this file will not be playable with QuickTime.");
    }

    private static void WriteUnitMatrix(IOWriter pb)
    {
        foreach (uint v in (ReadOnlySpan<uint>)[0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000]) pb.WriteU32BE(v);
    }

    private void WriteTkhd(IOWriter pb, Track t, MediaStream? st)
    {
        long duration = MathUtil.RescaleRnd(PtsDuration(t), _movieTimescale, t.Timescale, Rounding.Up);
        if (_mode == Mode.Avif) duration = _loop == 0 ? long.MaxValue : duration * _loop;
        int group = st is null ? 0 : _perStreamGrouping ? st.Index : _mode != Mode.Mp4 || _streamTrackCount > 1 ? (int)st.Par.CodecType : 0;
        uint flags = (_mode == Mode.Avif && t != _tracks[0] ? 0u : 6) | (_mode == Mode.Mov ? 8u : 0) | (t.Enabled ? 1u : 0);
        int v = BoxVersion(t, duration);
        pb.WriteU32BE(v == 1 ? 104u : 92);
        pb.WriteTag("tkhd");
        pb.WriteU32BE((uint)v << 24 | flags);
        WriteTimes(pb, v, t.Time);
        WriteTimes(pb, v, t.Time);
        pb.WriteU32BE((uint)t.TrackId);
        pb.WriteU32BE(0);
        WriteTimes(pb, v, t.Entry != 0 ? duration : _mode == Mode.Ism ? -1 : 0);
        pb.WriteU64BE(0);
        pb.WriteU16BE(0);
        pb.WriteU16BE((ushort)group);
        pb.WriteU16BE((ushort)(t.Par.CodecType == MediaType.Audio ? 0x100 : 0));
        pb.WriteU16BE(0);
        if (st is not null && Matroska.MatroskaMuxer.Side(st.Par, PacketSideDataType.Displaymatrix) is { Length: 36 } m)
            for (int i = 0; i < 9; i++) pb.WriteU32BE((uint)I32(m, i));
        else WriteUnitMatrix(pb);
        if (st is not null && t.Par.CodecType is MediaType.Video or MediaType.Subtitle)
        {
            long full = t.Par.Width * 0x10000L, w = full;
            if (t.Mode is not (Mode.Mov or Mode.Avif))
            {
                var sar = st!.SampleAspectRatio;
                w = sar.Den == 0 ? 1L << 32 : MathUtil.Rescale(sar.Num, full, sar.Den);
                if (w == 0 || t.Height != t.Par.Height || w > uint.MaxValue) w = full;
            }
            pb.WriteU32BE(w > uint.MaxValue ? 0 : (uint)w);
            pb.WriteU32BE(t.Height > 0xffff ? 0 : (uint)t.Height * 0x10000);
        }
        else pb.WriteU64BE(0);
    }

    private static void WriteTapt(IOWriter pb, Track t)
    {
        var par = t.Par;
        var sar = par.SampleAspectRatio;
        int width = sar.Den == 0 ? 0 : (int)MathUtil.Rescale(sar.Num, par.Width, sar.Den);
        pb.WriteU32BE(68);
        pb.WriteTag("tapt");
        foreach (var (tag, w) in (ReadOnlySpan<(string, int)>)[("clef", width), ("prof", width), ("enof", par.Width)])
        {
            pb.WriteU32BE(20);
            pb.WriteTag(tag);
            pb.WriteU32BE(0);
            pb.WriteU32BE((uint)w << 16);
            pb.WriteU32BE((uint)par.Height << 16);
        }
    }

    private void WriteEdts(IOWriter pb, Track t)
    {
        var (s, e) = PtsRange(t, true, false);
        long duration = MathUtil.RescaleRnd(e - s, _movieTimescale, t.Timescale, Rounding.Up);
        int version = duration < int.MaxValue ? 0 : 1;
        long dts = t.StartDts, ct = t.StartCts;
        if (t.Entry != 0)
        {
            ref var c = ref t.Cluster[0];
            if (dts != c.Dts || ct != c.Cts && c.Dts >= 0) (dts, ct) = (c.Dts, c.Cts);
        }
        long delay = MathUtil.RescaleRnd(dts + ct, _movieTimescale, t.Timescale, Rounding.Down);
        bool avif = _mode == Mode.Avif;
        if (avif) (delay, ct) = (0, 0);
        if (delay >= int.MaxValue) version = 1;
        int size = 24 + (delay > 0 ? 2 : 1) * (version == 1 ? 20 : 12);
        pb.WriteU32BE((uint)size);
        pb.WriteTag("edts");
        pb.WriteU32BE((uint)size - 8);
        pb.WriteTag("elst");
        pb.WriteU32BE((uint)version << 24 | (avif && _loop != 1 ? 1u : 0));
        pb.WriteU32BE(delay > 0 ? 2u : 1);
        if (delay > 0)
        {
            WriteTimes(pb, version, delay);
            WriteTimes(pb, version, -1);
            pb.WriteU32BE(0x10000);
        }
        else if (!avif)
        {
            ct = -Math.Min(dts, 0);
            if (t.Iamf is not null && t.Par.CodecId == CodecId.Opus) ct = MathUtil.Rescale(ct, 48000, t.Par.SampleRate);
            duration += delay;
        }
        if (Has(MovFlags.Fragment) && !(Has(MovFlags.HybridFragmented) && _moovWritten)) duration = 0;
        WriteTimes(pb, version, duration);
        WriteTimes(pb, version, ct);
        pb.WriteU32BE(0x10000);
        t.HasEditList = true;
    }

    // Tracks

    private void WriteTrak(IOWriter pb, Track t, MediaStream? st)
    {
        var backup = (t.Entry, t.ChunkCount, t.SampleCount);
        if (Has(MovFlags.EmptyMoov)) (t.Entry, t.ChunkCount, t.SampleCount) = (0, 0, 0);
        long pos = Begin(pb, "trak");
        WriteTkhd(pb, t, st);
        if (t.StartDts != FFConst.NoPts)
        {
            if (_useEditList != 0) WriteEdts(pb, t);
            else if (t.Entry != 0 && t.Cluster[0].Dts != 0 || t.Mode == Mode.Psp || IsClcp(t)) Log.Warn("Not writing any edit list even though one would have been required");
        }
        if (_animated) WriteEdts(pb, t);
        if (t.References.Count != 0)
        {
            long p = Begin(pb, "tref");
            foreach (var (tag, ids) in t.References)
            {
                pb.WriteU32BE((uint)(8 + ids.Count * 4));
                pb.WriteU32LE(tag);
                foreach (int id in ids) pb.WriteU32BE((uint)id);
            }
            End(pb, p);
        }
        long mdia = Begin(pb, "mdia");
        WriteMdhd(pb, t);
        WriteHdlr(pb, t);
        WriteMinf(pb, t);
        End(pb, mdia);
        if (t.Mode == Mode.Psp)
        {
            pb.WriteU32BE(0x34);
            pb.Write("uuidUSMT"u8);
            foreach (uint v in (ReadOnlySpan<uint>)[0x21d24fce, 0xbb88695c, 0xfac9c740, 0x1c]) pb.WriteU32BE(v);
            pb.WriteTag("MTDT");
            foreach (uint v in (ReadOnlySpan<uint>)[0x00010012, 0x0a, 0x55c40000, 1, 0]) pb.WriteU32BE(v);
        }
        if (t.Mode == Mode.Mov && st is not null)
        {
            var sar = st.SampleAspectRatio;
            if (t.Par.CodecType == MediaType.Video && sar.Num != 0 && sar.Num != sar.Den) WriteTapt(pb, t);
            if (IsClcp(t) && sar.Num != 0) WriteTapt(pb, t);
        }
        WriteTrackUdta(pb, st);
        (t.Entry, t.ChunkCount, t.SampleCount) = backup;
        End(pb, pos);
    }

    private static readonly (Disposition Disposition, string Value)[] s_kinds =
    [
        (Disposition.HearingImpaired | Disposition.Captions, "caption"), (Disposition.Comment, "commentary"),
        (Disposition.VisualImpaired | Disposition.Descriptions, "description"), (Disposition.Dub, "dub"), (Disposition.Forced, "forced-subtitle"),
    ];

    private void WriteTrackUdta(IOWriter pb, MediaStream? st)
    {
        if (st is null || _mode is not (Mode.Mp4 or Mode.Mov or Mode.Tgp or Mode.Tg2) || _mode is Mode.Tgp or Mode.Tg2 && Meta.Get(st.Metadata, "title") is null) return;
        using var buf = new DynBuffer();
        Write3gpString(buf.IO, st.Metadata, _mode == Mode.Mov ? "tnam" : "titl", "title");
        if (_mode == Mode.Mp4)
            foreach (var (d, value) in s_kinds)
            {
                if ((st.Disposition & d) == 0) continue;
                long pos = Begin(buf.IO, "kind");
                buf.IO.WriteU32BE(0);
                buf.IO.Write("urn:mpeg:dash:role:2011\0"u8);
                buf.IO.WriteUtf8(value);
                buf.IO.WriteByte(0);
                End(buf.IO, pos);
            }
        WriteUdta(pb, buf);
    }

    private static void WriteUdta(IOWriter pb, DynBuffer buf)
    {
        if (buf.Length == 0) return;
        pb.WriteU32BE((uint)buf.Length + 8);
        pb.WriteTag("udta");
        pb.Write(buf.Data);
    }

    // moov

    /// <summary>mov_setup_track_ids.</summary>
    private void SetupTrackIds()
    {
        if (_trackIdsOk) return;
        bool streamIds = Options.GetInt("use_stream_ids_as_track_ids", 0) != 0;
        int next = 0;
        if (streamIds) foreach (var st in Streams) next = Math.Max(next, st.Id);
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (t.Entry <= 0 && !Has(MovFlags.Fragment)) continue;
            if (streamIds) t.TrackId = i >= _streamTrackCount ? ++next : t.St!.Id;
            else next = t.TrackId = Math.Max(t.St?.Index ?? i, next) + 1;
        }
        _trackIdsOk = true;
    }

    private static void AddReference(Track t, uint tag, int id)
    {
        int i = t.References.FindIndex(r => r.Tag == tag);
        if (i < 0)
        {
            i = t.References.Count;
            t.References.Add((tag, []));
        }
        if (!t.References[i].Ids.Contains(id)) t.References[i].Ids.Add(id);
    }

    private void WriteMoov(IOWriter pb)
    {
        long pos = Begin(pb, "moov");
        SetupTrackIds();
        foreach (var t in _tracks)
        {
            if (t.Entry <= 0 && !Has(MovFlags.Fragment)) continue;
            t.Time = _time;
            if (t.Entry != 0) BuildChunks(t);
        }
        if (_chapterTrack != 0)
            for (int i = 0; i < _streamTrackCount; i++) AddReference(_tracks[i], Fcc("chap"), _tracks[_chapterTrack].TrackId);
        foreach (var t in _tracks)
        {
            if (t.Tag == Fcc("lvc1") && t.Sources.Count != 0)
            {
                AddReference(t, Fcc("sbas"), _tracks[t.Sources[0]].TrackId);
                continue;
            }
            if (t.Par.CodecType == MediaType.Audio && SideOf(t, PacketSideDataType.FallbackTrack) is { Length: 4 } fb && I32(fb, 0) is >= 0 and var n && n < _tracks.Count)
                AddReference(t, Fcc("fall"), _tracks[n].TrackId);
            foreach (int src in t.Sources) AddReference(_tracks[src], t.Tag, t.TrackId);
            if (_metaTimecodes != 0 && t.Sources.Count != 0)
            {
                var src = _tracks[t.Sources[0]];
                t.TrackDuration = MathUtil.Rescale(src.TrackDuration, t.Timescale, src.Timescale);
            }
        }
        WriteMvhd(pb);
        if (_mode is not (Mode.Mov or Mode.Avif) && Options.GetInt("skip_iods", 1) == 0) WriteIods(pb);
        for (int i = 0; i < _tracks.Count; i++)
            if (_tracks[i].Entry > 0 || Has(MovFlags.Fragment)) WriteTrak(pb, _tracks[i], i < _streamTrackCount ? _tracks[i].St : null);
        if (Has(MovFlags.Fragment) && !(Has(MovFlags.HybridFragmented) && _moovWritten))
        {
            pb.WriteU32BE((uint)(8 + 32 * _tracks.Count));
            pb.WriteTag("mvex");
            foreach (var t in _tracks)
            {
                pb.WriteU32BE(32);
                pb.WriteTag("trex");
                pb.WriteU32BE(0);
                pb.WriteU32BE((uint)t.TrackId);
                pb.WriteU32BE(1);
                Fill(pb, 12);
            }
        }
        if (_mode == Mode.Psp) WriteUuidUsmt(pb);
        else if (_mode != Mode.Avif) WriteMovieUdta(pb);
        foreach (var st in Streams) WritePssh(pb, st);
        End(pb, pos);
    }

    /// <summary>mov_write_pssh_tag: the AV_PKT_DATA_ENCRYPTION_INIT_INFO side data, a count followed by blocks of four sizes and their data.</summary>
    private static void WritePssh(IOWriter pb, MediaStream st)
    {
        int index = st.Par.SideData.FindIndex(static s => s.Type == (int)PacketSideDataType.EncryptionInitInfo);
        if (index < 0) return;
        var d = st.Par.SideData[index].Data.AsSpan();
        int count = d.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(d) : 0;
        d = d[Math.Min(4, d.Length)..];
        for (; count > 0 && d.Length >= 16; count--)
        {
            int system = BinaryPrimitives.ReadInt32BigEndian(d), keys = BinaryPrimitives.ReadInt32BigEndian(d[4..]), key = BinaryPrimitives.ReadInt32BigEndian(d[8..]),
                size = BinaryPrimitives.ReadInt32BigEndian(d[12..]);
            d = d[16..];
            long total = (long)system + (long)keys * key + size;
            if ((system | keys | key | size) < 0 || total > d.Length) return;
            var info = d[..(int)total];
            d = d[(int)total..];
            if (size == 0 && keys == 0) continue;
            long pos = Begin(pb, "pssh");
            pb.WriteU32BE(1 << 24);
            pb.Write(info[..system]);
            pb.WriteU32BE((uint)keys);
            pb.Write(info[system..^size]);
            pb.WriteU32BE((uint)size);
            pb.Write(info[^size..]);
            End(pb, pos);
        }
    }

    private void WriteIods(IOWriter pb)
    {
        bool audio = false, video = false;
        foreach (var t in _tracks)
        {
            if (t.Entry <= 0 && !Has(MovFlags.EmptyMoov)) continue;
            audio |= t.Par.CodecType == MediaType.Audio;
            video |= t.Par.CodecType == MediaType.Video;
        }
        int a = Options.GetInt("iods_audio_profile", -1), v = Options.GetInt("iods_video_profile", -1);
        pb.WriteU32BE(24);
        pb.WriteTag("iods");
        pb.WriteU32BE(0);
        PutDescriptor(pb, 0x10, 7);
        pb.WriteU32BE(0x004fffff);
        pb.WriteByte((byte)(a >= 0 ? a : audio ? 0xfe : 0xff));
        pb.WriteByte((byte)(v >= 0 ? v : video ? 0xfe : 0xff));
        pb.WriteByte(0xff);
    }

    private void WriteMvhd(IOWriter pb)
    {
        int id = 1;
        long length = 0;
        if (!Has(MovFlags.EmptyMoov))
            foreach (var t in _tracks)
            {
                if (t.Entry <= 0 || t.Timescale == 0) continue;
                length = Math.Max(length, MathUtil.RescaleRnd(PtsDuration(t), _movieTimescale, t.Timescale, Rounding.Up));
                id = Math.Max(id, t.TrackId);
            }
        int v = BoxVersion(null, length);
        pb.WriteU32BE(v == 1 ? 120u : 108);
        pb.WriteTag("mvhd");
        pb.WriteU32BE((uint)v << 24);
        WriteTimes(pb, v, _time);
        WriteTimes(pb, v, _time);
        pb.WriteU32BE((uint)_movieTimescale);
        WriteTimes(pb, v, length);
        pb.WriteU32BE(0x10000);
        pb.WriteU16BE(0x100);
        Fill(pb, 10);
        WriteUnitMatrix(pb);
        Fill(pb, 24);
        pb.WriteU32BE((uint)id + 1);
    }

    /// <summary>mov_write_moov_tag into the file, or into any other writer.</summary>
    private void WriteMoovTo(IOWriter pb)
    {
        _box.Reset();
        _moovFileOffset = pb.Position;
        WriteMoov(_box.IO);
        pb.Write(_box.Data);
    }

    // ftyp

    private void WriteFtyp(IOWriter pb)
    {
        bool h264 = false, av1 = false, video = false, dolby = false;
        foreach (var st in Streams)
        {
            if (IsCover(st)) continue;
            video |= st.Par.CodecType == MediaType.Video;
            h264 |= st.Par.CodecId == CodecId.H264;
            av1 |= st.Par.CodecId == CodecId.Av1;
            dolby |= st.Par.CodecId is CodecId.Ac3 or CodecId.Eac3 or CodecId.Truehd || Matroska.MatroskaMuxer.Side(st.Par, PacketSideDataType.DoviConf) is not null;
        }
        bool mp4 = _mode == Mode.Mp4, fragment = Has(MovFlags.Fragment), negative = Has(MovFlags.NegativeCtsOffsets), baseMoof = Has(MovFlags.DefaultBaseMoof);
        uint minor = 0x200;
        string major;
        if (Options.TryGetValue("brand", out var brand) && brand.Length >= 4) major = brand[..4];
        else
            (major, minor) = _mode switch
            {
                Mode.Tgp => h264 ? ("3gp6", 0x100u) : ("3gp4", 0x200u),
                Mode.Tg2 => h264 ? ("3g2b", 0x20000u) : ("3g2a", 0x10000u),
                Mode.Psp => ("MSNV", minor),
                Mode.Mp4 => (fragment && negative ? "iso6" : baseMoof ? "iso5" : negative ? "iso4" : "isom", minor),
                Mode.Ipod => (video ? "M4V " : "M4A ", minor),
                Mode.Ism => ("isml", minor),
                Mode.F4v => ("f4v ", minor),
                Mode.Avif => (_animated ? "avis" : "avif", 0u),
                _ => ("qt  ", minor),
            };
        long pos = Begin(pb, "ftyp");
        pb.WriteTag(major);
        pb.WriteU32BE(minor);
        pb.WriteTag(major);
        if (_mode == Mode.Ism) pb.WriteTag("piff");
        else if (_mode == Mode.Avif) WriteAvifBrands(pb);
        else if (_mode != Mode.Mov)
        {
            if (mp4)
            {
                if (Has(MovFlags.Cmaf)) pb.WriteTag("cmfc");
                if (fragment && !negative) pb.WriteTag("iso6");
                if (av1) pb.WriteTag("av01");
                if (dolby) pb.WriteTag("dby1");
                if (StreamGroups.Exists(static g => g.Type is StreamGroupType.IamfAudioElement or StreamGroupType.IamfMixPresentation)) pb.WriteTag("iamf");
            }
            else
            {
                if (fragment) pb.WriteTag("iso6");
                if (baseMoof) pb.WriteTag("iso5");
                else if (negative) pb.WriteTag("iso4");
            }
            if (!baseMoof)
            {
                if (!mp4 || negative) pb.WriteTag("isom");
                pb.WriteTag("iso2");
                if (h264) pb.WriteTag("avc1");
            }
        }
        if (mp4 && !(fragment && baseMoof)) pb.WriteTag("mp41");
        if (Has(MovFlags.Dash) && Has(MovFlags.GlobalSidx)) pb.WriteTag("dash");
        // C also has the brand aid3, for files with timed ID3, but looks for it in the tracks, where such streams never are
        End(pb, pos);
    }

    /// <summary>mov_write_identification.</summary>
    private void WriteIdentification(IOWriter pb)
    {
        WriteFtyp(pb);
        if (_mode != Mode.Psp) return;
        int video = 0, audio = 0, other = 0;
        foreach (var st in Streams)
        {
            if (IsCover(st)) continue;
            if (st.Par.CodecType == MediaType.Video) video++;
            else if (st.Par.CodecType == MediaType.Audio) audio++;
            else other++;
        }
        if (video != 1 || audio != 1 || other != 0) throw SharpFFException.InvalidArgument("PSP mode need one video and one audio stream");
        CodecParameters v = Streams[0].Par, a = Streams[1].Par;
        var r = Streams[0].AvgFrameRate;
        long rate = r.Den != 0 ? r.Num * 0x10000L / r.Den : 0;
        if (rate is < 0 or > int.MaxValue) throw SharpFFException.InvalidArgument("Frame rate outside supported range");
        uint ka = (uint)(a.BitRate / 1000), kv = (uint)Math.Min(v.BitRate / 1000, 800 - (int)ka);
        pb.WriteU32BE(0x94);
        pb.Write("uuidPROF"u8);
        Put(0x21d24fce, 0xbb88695c, 0xfac9c740, 0, 3, 0x14);
        pb.WriteTag("FPRF");
        Put(0, 0, 0, 0x2c);
        pb.WriteTag("APRF");
        Put(0, 2);
        pb.WriteTag("mp4a");
        Put(0x20f, 0, ka, ka, (uint)a.SampleRate, (uint)a.ChannelLayout.Channels, 0x34);
        pb.WriteTag("VPRF");
        Put(0, 1);
        bool h264 = v.CodecId == CodecId.H264;
        pb.WriteTag(h264 ? "avc1" : "mp4v");
        Put(h264 ? 0x014D0015u : 0x0103, 0, kv, kv, (uint)rate, (uint)rate, (uint)(ushort)v.Width << 16 | (ushort)v.Height, 0x010001);

        void Put(params ReadOnlySpan<uint> values)
        {
            foreach (uint x in values) pb.WriteU32BE(x);
        }
    }
}
