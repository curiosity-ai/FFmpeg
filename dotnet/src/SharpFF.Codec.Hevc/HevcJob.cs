// Port of the picture level control flow of libavcodec/hevc/hevcdec.c: decode_slice_data, hls_slice_data_wpp (LGPL-2.1-or-later).
using SharpFF.Codec.Threading;

namespace SharpFF.Codec.Hevc;

/// <summary>
/// Decodes the slices of one packet, after all of its headers have been parsed. With frame threads this happens on a worker, else at
/// the end of <see cref="HevcDecoder.Decode"/>. The packet may have a picture of each layer; the second one can refer to the first.
/// </summary>
internal sealed class HevcJob(HevcDecoder owner, SliceThreads? slices, bool threaded) : FrameJob
{
    public readonly HevcPacket Packet = new();
    private readonly HevcPicture?[] _pictures = new HevcPicture?[2];

    public bool HasPicture => _pictures[0] is { Active: true } || _pictures[1] is { Active: true };

    /// <summary>The work for the picture of a layer.</summary>
    public HevcPicture this[int layer] => _pictures[layer] ??= new(owner, Packet, slices, threaded);

    protected internal override void Run()
    {
        foreach (var p in _pictures)
            if (p is { Active: true }) p.Run();
    }

    protected internal override void Finish()
    {
        foreach (var p in _pictures)
            if (p is { Active: true }) p.Finish();
    }
}

/// <summary>The slices of one picture. Everything the reconstruction changes belongs to this object or to the current picture.</summary>
internal sealed class HevcPicture(HevcDecoder owner, HevcPacket packet, SliceThreads? slices, bool threaded)
{
    private sealed class Slice
    {
        public readonly HevcSliceHeader Sh = new();
        public HevcPps Pps = null!;
        public RefPicLists? Rpl;
        public HevcFrame? Collocated;
        public int DataEnd;
        /// <summary>See <see cref="HevcNal.Tail"/>.</summary>
        public ulong Tail;
        /// <summary>Index of the reference lists to enter for the rest of the picture, or -1.</summary>
        public int ListIndex;
        public bool HasData;
        /// <summary>RBSP positions of the substreams after the first, if they shall be decoded in parallel.</summary>
        public int[] Entries = [];
        public int EntryCount;
    }

    private readonly List<Slice> _slices = [];
    private readonly List<HevcFrame> _held = [];
    private int _count, _done, _next;
    private bool _started, _complete;
    private HevcFrame? _cur;
    private int _bitDepth;
    private PicArrays? _pic;
    private readonly HevcSlice _slice = new();
    private HevcSubstreams? _substreams;

    public bool Active => _cur is not null;

    public void Begin(HevcFrame cur, int bitDepth)
    {
        _count = _done = _next = 0;
        _started = _complete = false;
        (_cur, _bitDepth) = (cur, bitDepth);
        Hold(cur);
    }

    /// <summary>Keeps a picture (current or reference) alive until the job has ended.</summary>
    public void Hold(HevcFrame f)
    {
        f.AddRef();
        _held.Add(f);
    }

    private Slice Next()
    {
        if (_count == _slices.Count) _slices.Add(new());
        return _slices[_count++];
    }

    public void AddListIndex(HevcPps pps, HevcSliceHeader sh, int index)
    {
        var s = Next();
        (s.Pps, s.ListIndex, s.HasData) = (pps, index, false);
        s.Sh.SegmentAddr = sh.SegmentAddr;
    }

    public void AddSlice(HevcPps pps, HevcSliceHeader sh, RefPicLists? rpl, HevcFrame? collocated, in HevcNal nal, ReadOnlySpan<byte> data)
    {
        var s = Next();
        (s.Pps, s.Rpl, s.Collocated, s.DataEnd, s.Tail, s.ListIndex, s.HasData) = (pps, rpl, collocated, nal.End, nal.Tail, -1, true);
        s.Sh.CopyFrom(sh);
        HevcPacket.FillTail(packet.Rbsp, nal.End, nal.Tail, 0);
        s.EntryCount = 0;
        if (slices is null || !HevcSubstreams.Supports(pps, sh)) return;
        if (s.Entries.Length < sh.NumEntryPoints) s.Entries = new int[sh.NumEntryPoints];
        if (HevcSubstreams.Locate(data.Slice(nal.RawOffset, nal.RawSize), nal, sh, s.Entries)) s.EntryCount = sh.NumEntryPoints;
    }

    public void Run()
    {
        if (_complete) return;
        DecodePending();
        var cur = _cur!;
        var pps = cur.Pps!;
        if (_next < pps.Sps.CtbCount) Conceal(pps, 0, pps.Sps.CtbCount);
        _complete = true;
        cur.Progress.Complete(); // the second layer may wait for the first
        cur.Grain?.Apply(cur.GrainFrame, cur.F, cur.Poc);
    }

    private void Start(HevcFrame cur, HevcSps sps)
    {
        _started = true;
        if (_pic?.Sps != sps) _pic = new(sps);
        _pic.StartPicture();
        _slice.SetDepth(_bitDepth);
        _slice.StartPicture(cur.Pps!);
        _slice.NextTs = 0;
    }

    /// <summary>Decodes the slices added since the last call; false if one of them is damaged.</summary>
    public bool DecodePending()
    {
        var cur = _cur!;
        var sps = cur.Pps!.Sps;
        if (!_started) Start(cur, sps);
        bool ok = true;
        int size = 1 << sps.Log2CtbSize;
        while (_done < _count)
        {
            int i = _done++;
            var s = _slices[i];
            if (s.ListIndex >= 0) cur.Motion!.RplTab.AsSpan(s.Pps.CtbAddrRsToTs[s.Sh.SegmentAddr]).Fill(s.ListIndex);
            if (!s.HasData) continue;
            // Slices of damaged streams may overlap. No row may be reported that a later slice can still change.
            int limit = int.MaxValue;
            for (int j = i + 1; j < _count; j++)
                if (_slices[j].HasData) limit = Math.Min(limit, (_slices[j].Sh.SegmentAddr / sps.CtbWidth - 1) * size - 8);
            _slice.ReportLimit = limit;
            int start = s.Pps.CtbAddrRsToTs[s.Sh.SegmentAddr];
            if (start > _next) Conceal(s.Pps, _next, start);
            try
            {
                ok &= DecodeSlice(s, cur);
            }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                _slice.DropCurrentCtb(); // damaged slice data
                ok = false;
            }
            _next = Math.Max(_next, _slice.NextTs);
        }
        return ok;
    }

    /// <summary>
    /// Damaged streams only. C leaves the CTBs of lost slices as they are in the frame buffer: zero in a new one, anything in a
    /// recycled one. Without threads the port does the same. With threads it depends on timing which buffer is recycled and what a
    /// failed parallel attempt has written, so they are zero then.
    /// </summary>
    private void Conceal(HevcPps pps, int from, int to)
    {
        if (!threaded) return;
        var (cur, pic, sps) = (_cur!, _pic!, pps.Sps);
        for (int ts = from; ts < to; ts++)
        {
            int rs = pps.CtbAddrTsToRs[ts];
            if (pic.SliceAddress[rs] >= 0) continue;
            int size = 1 << sps.Log2CtbSize, x = rs % sps.CtbWidth * size, y = rs / sps.CtbWidth * size;
            int w = Math.Min(size, sps.Width - x), h = Math.Min(size, sps.Height - y);
            pic.ForgetCtb(rs, x, y, w, h);
            int log2 = sps.Log2MinPuSize;
            for (int j = y >> log2; j < (y + h) >> log2; j++) cur.Motion!.Info.AsSpan(j * sps.MinPuWidth + (x >> log2), w >> log2).Clear();
            for (int c = 0; c < (sps.ChromaFormatIdc != 0 ? 3 : 1); c++)
            {
                int hs = c > 0 ? sps.HShift : 0, vs = c > 0 ? sps.VShift : 0, bytes = w >> hs << sps.PixelShift;
                for (int j = 0; j < h >> vs; j++)
                {
                    int o = ((y >> vs) + j) * cur.Stride[c] + (x >> hs << sps.PixelShift);
                    cur.Buf[c].AsSpan(cur.Off[c] + o, bytes).Clear();
                }
            }
        }
    }

    private bool DecodeSlice(Slice s, HevcFrame cur)
    {
        var (pps, sh, pic) = (s.Pps, s.Sh, _pic!);
        if (sh.Dependent && pic.SliceAddress[pps.CtbAddrTsToRs[pps.CtbAddrRsToTs[sh.SegmentAddr] - 1]] != sh.SliceAddr) return false;
        _slice.Bind(pps, sh, pic, cur, s.Collocated, s.Rpl);
        // Damaged slices may overlap. The order of decoding and filtering matters then.
        // What follows the data depends on where the reader of the last substream starts, so the one before must not start there too.
        if (s.EntryCount > 0 && (s.EntryCount == 1 || s.Entries[s.EntryCount - 2] + 3 <= s.DataEnd) && pic.IsEmptyFrom(pps, pps.CtbAddrRsToTs[sh.SegmentAddr]))
        {
            _substreams ??= new(slices!);
            if (_substreams.Decode(_slice, packet.Rbsp, s.Entries, s.EntryCount, s.DataEnd, s.Tail, _bitDepth)) return true;
            HevcPacket.FillTail(packet.Rbsp, s.DataEnd, s.Tail, 0);
        }
        return _slice.Decode(packet.Rbsp, s.DataEnd, s.Tail) >= 0;
    }

    public void Finish()
    {
        _cur?.Progress.Complete();
        _cur = null;
        foreach (var f in _held) owner.Release(f);
        _held.Clear();
        _count = 0;
    }
}

/// <summary>Decodes the rows (wavefront) or tiles of a slice in parallel, then runs the loop filters as a second wavefront.</summary>
internal sealed class HevcSubstreams(SliceThreads threads) : ISliceWork
{
    private readonly HevcSlice[] _lanes = new HevcSlice[threads.Count];
    private readonly List<RowProgress> _rows = [];
    private readonly List<CabacSnapshot> _snapshots = [];
    private HevcSlice _main = null!, _last = null!;
    private byte[] _rbsp = [];
    private int[] _entries = [];
    private int _count, _dataEnd, _startTs, _firstRow, _endTs;
    private ulong _tail;
    private bool _wpp, _filter;
    private volatile bool _failed;

    /// <summary>Whether all substreams of a slice start in a defined state. The rest is left to the sequential code.</summary>
    public static bool Supports(HevcPps pps, HevcSliceHeader sh)
    {
        if (sh.NumEntryPoints == 0 || sh.CuChromaQpOffsetEnabled || pps.EntropyCodingSync == pps.TilesEnabled) return false;
        var sps = pps.Sps;
        if (pps.TilesEnabled) return sh.SegmentAddr == 0 && sh.NumEntryPoints + 1 == pps.TileId[sps.CtbCount - 1] + 1;
        return sps.CtbWidth > 1 && sh.SegmentAddr % sps.CtbWidth == 0 && sh.SegmentAddr / sps.CtbWidth + sh.NumEntryPoints < sps.CtbHeight;
    }

    /// <summary>Converts the entry points, which count emulation prevention bytes, to positions in the unescaped NAL unit.</summary>
    public static bool Locate(ReadOnlySpan<byte> raw, in HevcNal nal, HevcSliceHeader sh, int[] entries)
    {
        int start = sh.DataOffset - nal.Offset, n = 0, outPos = 0, zeros = 0;
        long target = -1;
        for (int i = 0; i < raw.Length; i++)
        {
            bool skip = zeros >= 2 && raw[i] == 3;
            if (!skip && outPos == start && target < 0) target = i + (long)sh.EntryPointOffset[0];
            if (i == target)
            {
                entries[n++] = nal.Offset + outPos;
                if (n == sh.NumEntryPoints) return true;
                target += sh.EntryPointOffset[n];
            }
            if (skip) zeros = 0;
            else
            {
                zeros = raw[i] == 0 ? zeros + 1 : 0;
                outPos++;
            }
        }
        return false;
    }

    /// <summary>False if the entry points do not agree with the data; the slice then has to be decoded sequentially.</summary>
    public bool Decode(HevcSlice main, byte[] rbsp, int[] entries, int count, int dataEnd, ulong tail, int bitDepth)
    {
        (_main, _rbsp, _entries, _count, _dataEnd, _tail) = (main, rbsp, entries, count + 1, dataEnd, tail);
        var (pps, sps, sh) = (main.Pps, main.Sps, main.Sh);
        _wpp = pps.EntropyCodingSync;
        _startTs = pps.CtbAddrRsToTs[sh.SegmentAddr];
        _firstRow = sh.SegmentAddr / sps.CtbWidth;
        _failed = false;
        for (int i = 0; i < _lanes.Length; i++)
        {
            var lane = _lanes[i] ??= new();
            lane.SetDepth(bitDepth);
            lane.ParallelTiles = !_wpp;
            lane.Bind(pps, sh, main.Pic, main.Cur, main.CollocatedRef, main.Rpl);
        }
        int rows = Math.Max(_count, sps.CtbHeight);
        while (_rows.Count < rows)
        {
            _rows.Add(new());
            _snapshots.Add(new());
        }
        // neighbouring tiles look at each other's addresses
        if (!_wpp) main.Pic.SliceAddress.AsSpan().Fill(sh.SliceAddr);
        for (int i = 0; i < _count; i++) _rows[i].Reset(0);
        _filter = false;
        threads.Execute(this, _count);
        if (_failed)
        {
            main.Pic.ClearFrom(pps, _startTs);
            return false;
        }
        main.CopyStateFrom(_last);
        main.NextTs = _endTs;
        if (!_wpp) main.TileEdgeStrengths();
        _filter = true;
        int lastRow = _wpp ? pps.CtbAddrTsToRs[_endTs - 1] / sps.CtbWidth : sps.CtbHeight - 1;
        for (int i = 0; i <= lastRow - _firstRow; i++) _rows[i].Reset(0);
        threads.Execute(this, lastRow - _firstRow + 1);
        return true;
    }

    void ISliceWork.RunSlice(int index, int thread)
    {
        var lane = _lanes[thread];
        try
        {
            if (_filter) Filter(lane, index);
            else if (!DecodeOne(lane, index)) _failed = true;
        }
        catch (Exception e) when (!_filter && e is IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            _failed = true;
        }
        finally
        {
            _rows[index].Complete();
        }
    }

    private bool DecodeOne(HevcSlice lane, int index)
    {
        var (pps, sps) = (_main.Pps, _main.Sps);
        int w = sps.CtbWidth, ts;
        lane.StartSubstream(_rbsp, index == 0 ? _main.Sh.DataOffset : _entries[index - 1], _dataEnd, _tail, index == 0 ? _main : null);
        if (_wpp)
        {
            ts = _startTs + index * w;
            lane.Snapshot = _snapshots[index];
            if (index == 0) lane.Snapshot.CopyFrom(_main.Snapshot);
        }
        else
        {
            ts = 0;
            while (pps.TileId[ts] != index) ts++;
        }
        var above = _wpp && index > 0 ? _rows[index - 1] : null;
        var progress = _rows[index];
        int more = 1, done = 0;
        while (true)
        {
            if (above is not null)
            {
                above.Await(Math.Min(done + 2, w));
                if (_failed) return false;
                if (done == 0) lane.Snapshot.CopyFrom(_snapshots[index - 1]);
            }
            else if (_failed) return false;
            more = lane.DecodeCtbAt(ts);
            if (more < 0) return false;
            ts++;
            progress.Report(++done);
            if (ts == sps.CtbCount) break;
            if (_wpp ? ts % w == 0 : pps.TileId[ts] != pps.TileId[ts - 1]) break;
            if (more == 0) break;
        }
        if (index < _count - 1) return more != 0 && ts < sps.CtbCount && (!_wpp || done == w) && lane.EndOfSubstream() == _entries[index];
        if (more != 0 && ts < sps.CtbCount) return false;
        if (!_wpp && ts < sps.CtbCount) return false;
        _endTs = ts;
        _last = lane;
        return true;
    }

    private void Filter(HevcSlice lane, int index)
    {
        var sps = _main.Sps;
        int w = sps.CtbWidth, rs = (_firstRow + index) * w, end = _wpp ? Math.Min(w, _endTs - rs) : w;
        var above = index > 0 ? _rows[index - 1] : null;
        var progress = _rows[index];
        for (int x = 0; x < end; x++)
        {
            above?.Await(Math.Min(x + 3, w));
            lane.FilterCtbAt(rs + x);
            progress.Report(x + 1);
        }
    }
}
