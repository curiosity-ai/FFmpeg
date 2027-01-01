// Port of libavformat/nutenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Core;
using SharpFF.Format.Mux;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Nut;

public sealed class NutMuxer : Muxer
{
    private const int MaxDistance = 1024 * 32 - 1;
    private static readonly byte[][] s_headers = [[], [0, 0, 1], [0, 0, 1, 0xB6], [0xFF, 0xFA], [0xFF, 0xFB], [0xFF, 0xFC], [0xFF, 0xFD], []];
    internal override CodecTag[][] TagTables => s_tags;
    private static readonly CodecTag[][] s_tags = [NutTables.Video, NutTables.Audio, NutTables.Subtitle, RiffTags.Video, RiffTags.Audio, NutTables.AudioExtra, NutTables.Data];

    /// <summary>ff_mpa_bitrate_tab without layer 1.</summary>
    private static ReadOnlySpan<ushort> MpaBitRates =>
    [
        0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320,
        0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160,
    ];

    private readonly FrameCode[] _codes = new FrameCode[256];
    private NutStream[] _st = [];
    private int[] _chapterTb = [];
    private readonly List<Rational> _timeBases = [];
    private readonly DynBuffer _dyn = new(), _items = new();
    private int _headerCount = 7, _flags, _version, _spCount;
    private bool _writeIndex;
    private long _lastSync, _maxPts;
    private int _maxPtsTb = -1;
    private readonly List<long> _syncPos = [];

    public override bool TsNegative => false;

    // ---------------------------------------------------------------- frame codes

    private static Rational ChooseTimeBase(Rational q, int minPrecision)
    {
        long num = q.Num, den = q.Den;
        for (int j = 2; j < 14; j += 1 + (j > 2 ? 1 : 0))
            while (den / num < minPrecision && num % j == 0) num /= j;
        while (den / num < minPrecision && den < 1 << 24) den <<= 1;
        return new((int)num, (int)den);
    }

    /// <summary>find_expected_header and find_header_idx.</summary>
    private static byte FindHeader(CodecParameters p, int size, bool key)
    {
        Span<byte> o = stackalloc byte[4];
        int len = 0;
        if (size > 4096) return 0;
        BinaryPrimitives.WriteUInt32BigEndian(o, 0x1B6);
        switch (p.CodecId)
        {
            case CodecId.Mpeg4: len = key ? 3 : 4; break;
            case CodecId.Mpeg1video or CodecId.Mpeg2video or CodecId.H264: len = 3; break;
            case CodecId.Mp3 or CodecId.Mp2:
            {
                int layer = p.CodecId == CodecId.Mp3 ? 3 : 2, rate = p.SampleRate;
                int lsf = rate < (24000 + 32000) / 2 ? 1 : 0, mpeg25 = rate < (12000 + 16000) / 2 ? 1 : 0;
                rate <<= lsf + mpeg25;
                int rateIndex = rate < (32000 + 44100) / 2 ? 2 : rate < (44100 + 48000) / 2 ? 0 : 1;
                rate = (rateIndex switch { 0 => 44100, 1 => 48000, _ => 32000 }) >> (lsf + mpeg25);
                int bi = 2;
                for (; bi < 30; bi++)
                    if (MpaBitRates[(lsf * 2 + layer - 2) * 15 + (bi >> 1)] * 144000 / (rate << lsf) + (bi & 1) == size) break;
                uint h = 0xFFF00000 | (lsf == 0 ? 1u : 0) << 19 | (uint)(4 - layer) << 17 | 1 << 16;
                BinaryPrimitives.WriteUInt32BigEndian(o, h);
                if (size > 0 && bi == 30) return 0;
                len = 2;
                break;
            }
        }
        for (int i = 1; i < 7; i++) if (len == s_headers[i].Length && o[..len].SequenceEqual(s_headers[i])) return (byte)i;
        return 0;
    }

    private void BuildFrameCodes()
    {
        int start = 1, end = 254, count = Streams.Count;
        bool keyframe0Esc = count > 2;
        _codes[start++] = new() { Flags = Nut.Coded, SizeMul = 1, PtsDelta = 1 };
        if (keyframe0Esc) _codes[start++] = new() { Flags = Nut.StreamId | Nut.SizeMsb | Nut.CodedPts, SizeMul = 1 };
        int coded = Math.Min(count, (end - start) / 6);
        Span<int> pred = stackalloc int[5];
        for (int id = 0; id < coded; id++)
        {
            int start2 = start + (end - start) * id / coded, end2 = start + (end - start) * (id + 1) / coded;
            var par = Streams[id].Par;
            bool audio = par.CodecType == MediaType.Audio;
            int frameSize = 0;
            if (audio)
            {
                frameSize = AudioUtil.FrameDuration(par, 0);
                if (par.CodecId == CodecId.Vorbis && frameSize == 0) frameSize = 64;
            }
            else if (Streams[id].AvgFrameRate is { Num: not 0, Den: not 0 } fr)
            {
                var tb = _st[id].TimeBase;
                var f = Rational.Reduce((long)fr.Den * tb.Den, (long)fr.Num * tb.Num);
                if (f.Den == 1 && f.Num > 0) frameSize = f.Num;
            }
            if (frameSize == 0) frameSize = 1;
            for (int key = 0; key < 2; key++)
                if (!audio || !keyframe0Esc || key != 0)
                    _codes[start2++] = new() { Flags = (ushort)(key | Nut.SizeMsb | Nut.CodedPts), StreamId = id, SizeMul = 1, HeaderIdx = audio ? FindHeader(par, -1, key != 0) : (byte)0 };
            ushort keyFlag = audio ? (ushort)Nut.Key : (ushort)0;
            if (audio)
            {
                if (par.BlockAlign <= 0 && par.SampleRate <= 0) throw SharpFFException.InvalidArgument("audio stream without a sample rate");
                int bytes = par.BlockAlign > 0 ? par.BlockAlign : (int)(AudioUtil.FrameDuration(par, 0) * par.BitRate / (8L * par.SampleRate));
                for (int pts = 0; pts < 2; pts++)
                    for (int p = 0; p < 2; p++)
                        _codes[start2++] = new() { Flags = keyFlag, StreamId = id, SizeMul = (ushort)(bytes + 2), SizeLsb = (ushort)(bytes + p), PtsDelta = (short)(pts * frameSize), HeaderIdx = FindHeader(par, bytes + p, true) };
            }
            else _codes[start2++] = new() { Flags = Nut.Key | Nut.SizeMsb, StreamId = id, SizeMul = 1, PtsDelta = (short)frameSize };
            ReadOnlySpan<int> table = par.VideoDelay != 0 ? [-2, -1, 1, 3, 4] : par.CodecId == CodecId.Vorbis ? [2, 9, 16] : [1];
            for (int p = 0; p < table.Length; p++)
            {
                int start3 = start2 + (end2 - start2) * p / table.Length, end3 = start2 + (end2 - start2) * (p + 1) / table.Length;
                for (int i = start3; i < end3; i++)
                    _codes[i] = new() { Flags = (ushort)(keyFlag | Nut.SizeMsb), StreamId = id, SizeMul = (ushort)(end3 - start3), SizeLsb = (ushort)(i - start3), PtsDelta = (short)(table[p] * frameSize), HeaderIdx = audio ? FindHeader(par, -1, true) : (byte)0 };
            }
        }
        Array.Copy(_codes, 'N', _codes, 'N' + 1, 255 - 'N');
        _codes[0].Flags = _codes[255].Flags = _codes['N'].Flags = Nut.Invalid;
    }

    // ---------------------------------------------------------------- basic types

    private static int VLength(ulong v) => (70 - BitOperations.LeadingZeroCount(v | 1)) / 7;

    private static int PutV(Span<byte> d, ulong v)
    {
        int n = VLength(v);
        for (int i = n - 1; i > 0; i--) d[n - 1 - i] = (byte)(128 | v >> (7 * i));
        d[n - 1] = (byte)(v & 127);
        return n;
    }

    private static void PutV(IOWriter io, ulong v)
    {
        Span<byte> b = stackalloc byte[10];
        io.Write(b[..PutV(b, v)]);
    }

    private static void PutV(IOWriter io, long v) => PutV(io, (ulong)v);
    private static void PutS(IOWriter io, long v) => PutV(io, (ulong)(2 * Math.Abs(v) - (v > 0 ? 1 : 0)));
    private void PutTime(IOWriter io, int tb, long v) => PutV(io, unchecked((ulong)v * (ulong)_timeBases.Count + (ulong)tb));

    private static void PutStr(IOWriter io, string s)
    {
        var b = Utf8Text.Encode(s);
        PutV(io, b.Length);
        io.Write(b);
    }

    /// <summary>put_packet: start code, size, header checksum of large packets, data, checksum.</summary>
    private void PutPacket(ulong startCode)
    {
        var data = _dyn.Data;
        Span<byte> h = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64BigEndian(h, startCode);
        int size = data.Length + 4, n = 8 + PutV(h[8..], (ulong)size);
        if (size > 4096)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[n..], Crc.Crc32Ieee.Update(0, h[..n]));
            n += 4;
        }
        IO.Write(h[..n]);
        IO.Write(data);
        IO.WriteU32LE(Crc.Crc32Ieee.Update(0, data));
        _dyn.Reset();
    }

    // ---------------------------------------------------------------- headers

    private void WriteMainHeader(IOWriter io)
    {
        PutV(io, _version);
        if (_version > 3) PutV(io, 1);
        PutV(io, Streams.Count);
        PutV(io, MaxDistance);
        PutV(io, _timeBases.Count);
        foreach (var tb in _timeBases)
        {
            PutV(io, tb.Num);
            PutV(io, tb.Den);
        }
        int pts = 0, mul = 1, stream = 0, headIdx = 0;
        for (int i = 0; i < 256;)
        {
            ref readonly var c = ref _codes[i];
            int fields = headIdx != c.HeaderIdx ? 8 : c.SizeLsb != 0 ? 4 : stream != c.StreamId ? 3 : mul != c.SizeMul ? 2 : pts != c.PtsDelta ? 1 : 0;
            int flags = c.Flags, size = c.SizeLsb, j = 0;
            (pts, stream, mul, headIdx) = (c.PtsDelta, c.StreamId, c.SizeMul, c.HeaderIdx);
            for (; i < 256; j++, i++)
            {
                if (i == 'N')
                {
                    j--;
                    continue;
                }
                ref readonly var d = ref _codes[i];
                if (d.PtsDelta != pts || d.Flags != flags || d.StreamId != stream || d.SizeMul != mul || d.SizeLsb != size + j || d.HeaderIdx != headIdx) break;
            }
            if (j != mul - size) fields = 6;
            PutV(io, flags);
            PutV(io, fields);
            if (fields > 0) PutS(io, pts);
            if (fields > 1) PutV(io, mul);
            if (fields > 2) PutV(io, stream);
            if (fields > 3) PutV(io, size);
            if (fields > 4) PutV(io, 0);
            if (fields > 5) PutV(io, j);
            if (fields > 6) PutV(io, 1 - (1L << 62)); // match time
            if (fields > 7) PutV(io, headIdx);
        }
        PutV(io, _headerCount - 1);
        for (int i = 1; i < _headerCount; i++)
        {
            PutV(io, s_headers[i].Length);
            io.Write(s_headers[i]);
        }
        if (_version > 3) PutV(io, _flags);
    }

    private void WriteStreamHeader(IOWriter io, int i)
    {
        var (st, s) = (Streams[i], _st[i]);
        var par = st.Par;
        PutV(io, i);
        PutV(io, par.CodecType switch { MediaType.Video => 0, MediaType.Audio => 1, MediaType.Subtitle => 2, _ => 3 });
        PutV(io, 4);
        if (par.CodecTag == 0) throw SharpFFException.InvalidArgument($"No codec tag defined for stream {i}");
        io.WriteU32LE(par.CodecTag);
        PutV(io, s.TimeBaseId);
        PutV(io, s.MsbPtsShift);
        PutV(io, s.MaxPtsDistance);
        PutV(io, par.VideoDelay);
        io.WriteByte(0);
        PutV(io, par.ExtraData.Length);
        io.Write(par.ExtraData);
        if (par.CodecType == MediaType.Audio)
        {
            PutV(io, par.SampleRate);
            PutV(io, 1);
            PutV(io, par.ChannelLayout.Channels);
        }
        else if (par.CodecType == MediaType.Video)
        {
            PutV(io, par.Width);
            PutV(io, par.Height);
            bool sar = st.SampleAspectRatio is { Num: > 0, Den: > 0 };
            PutV(io, sar ? st.SampleAspectRatio.Num : 0);
            PutV(io, sar ? st.SampleAspectRatio.Den : 0);
            PutV(io, 0);
        }
    }

    private int AddInfo(string type, string value)
    {
        PutStr(_items.IO, type);
        PutS(_items.IO, -1);
        PutStr(_items.IO, value);
        return 1;
    }

    private int AddInfo(Dictionary<string, string> m)
    {
        _items.Reset();
        foreach (var (k, v) in m) AddInfo(k, v);
        return m.Count;
    }

    private void WriteHeaders()
    {
        var io = _dyn.IO;
        _dyn.Reset();
        Nut.Convert(Metadata, Streams, Chapters, true);
        WriteMainHeader(io);
        PutPacket(Nut.Main);
        for (int i = 0; i < Streams.Count; i++)
        {
            WriteStreamHeader(io, i);
            PutPacket(Nut.Stream);
        }
        if (FormatUtil.CreationTime(Metadata) is { } time) FormatUtil.SetTimestamp(Metadata, "creation_time", time);
        int count = AddInfo(Metadata);
        io.WriteU32LE(0);
        PutV(io, count);
        io.Write(_items.Data);
        PutPacket(Nut.Info);
        foreach (var st in Streams)
        {
            count = AddInfo(st.Metadata);
            foreach (var (name, flag) in Nut.Dispositions) if ((st.Disposition & flag) != 0) count += AddInfo("Disposition", name);
            if (st.Par.CodecType == MediaType.Video)
            {
                var r = st.RealFrameRate is { Num: > 0, Den: > 0 } ? st.RealFrameRate : st.AvgFrameRate;
                count += AddInfo("r_frame_rate", $"{r.Num}/{r.Den}");
            }
            if (count == 0) continue;
            PutV(io, st.Index + 1);
            io.WriteU24LE(0);
            PutV(io, count);
            io.Write(_items.Data);
            PutPacket(Nut.Info);
        }
        for (int i = 0; i < Chapters.Count; i++)
        {
            var ch = Chapters[i];
            PutV(io, 0);
            PutS(io, i + 1);
            PutTime(io, _chapterTb[i], ch.Start);
            PutV(io, ch.End - ch.Start);
            PutV(io, AddInfo(ch.Metadata));
            io.Write(_items.Data);
            PutPacket(Nut.Info);
        }
        _lastSync = int.MinValue;
        _headerCount++;
    }

    private int AddTimeBase(Rational tb)
    {
        int j = _timeBases.FindIndex(x => x.Num == tb.Num && x.Den == tb.Den);
        if (j >= 0) return j;
        _timeBases.Add(tb);
        return _timeBases.Count - 1;
    }

    public override void WriteHeader()
    {
        if (Options.GetValueOrDefault("syncpoints") is "") throw SharpFFException.InvalidArgument("Unable to parse \"syncpoints\" option value \"\"");
        foreach (string f in Options.GetValueOrDefault("syncpoints", "").Split('+', StringSplitOptions.RemoveEmptyEntries))
            _flags |= f switch { "default" => 0, "none" => Nut.Pipe, "timestamped" => Nut.Broadcast, _ => new CodecOptions { ["syncpoints"] = f }.GetInt("syncpoints", 0) };
        _writeIndex = Options.GetBool("write_index", 1) != 0;
        _version = _flags != 0 ? 4 : 3;
        string strict = Options.GetValueOrDefault("strict", "0");
        if (_version > 3 && strict != "experimental" && !(int.TryParse(strict, out int level) && level <= -2))
            throw new SharpFFException(ErrorCode.Experimental, $"The additional syncpoint modes require version {_version}, that is currently not finalized, please add '-f_strict experimental' in order to enable it.");
        _st = new NutStream[Streams.Count];
        for (int i = 0; i < _st.Length; i++)
        {
            var st = Streams[i];
            st.Par.CodecTag = RiffTags.ResolveMuxTag(s_tags, st.Par);
            var tb = st.Par.CodecType == MediaType.Audio && st.Par.SampleRate != 0 ? new Rational(1, st.Par.SampleRate) : ChooseTimeBase(st.TimeBase, 48000);
            st.SetTimeBase(tb.Num, tb.Den);
            _st[i] = new() { TimeBase = tb, TimeBaseId = AddTimeBase(tb), MsbPtsShift = 1000L * tb.Num >= tb.Den ? 7 : 14, MaxPtsDistance = Math.Max(tb.Den, tb.Num) / tb.Num };
        }
        _chapterTb = [.. Chapters.Select(c => AddTimeBase(c.TimeBase))];
        BuildFrameCodes();
        IO.WriteTag("nut/multimedia container");
        IO.WriteByte(0);
        WriteHeaders();
        if (AvoidNegativeTs < 0) AvoidNegativeTs = 1;
    }

    // ---------------------------------------------------------------- packets

    /// <summary>write_sm_data.</summary>
    private void WriteSideData(IOWriter io, List<SideData> list, bool meta)
    {
        int count = 0;
        var o = _items.IO;
        _items.Reset();
        foreach (var sd in list)
        {
            ReadOnlySpan<byte> d = sd.Data;
            bool isMeta = sd.Type is PacketSideDataType.MetadataUpdate or PacketSideDataType.StringsMetadata;
            if (meta)
            {
                if (!isMeta) continue;
                if (d.IsEmpty || d[^1] != 0) throw SharpFFException.InvalidArgument("invalid metadata side data");
                while (!d.IsEmpty)
                {
                    string key = RiffReader.CString(d);
                    d = d[(d.IndexOf((byte)0) + 1)..];
                    if (d.IsEmpty) throw SharpFFException.InvalidArgument("invalid metadata side data");
                    PutStr(o, key);
                    PutS(o, -1);
                    PutStr(o, RiffReader.CString(d));
                    d = d[(d.IndexOf((byte)0) + 1)..];
                    count++;
                }
                continue;
            }
            switch (sd.Type)
            {
                case PacketSideDataType.ParamChange:
                    int flags = BinaryPrimitives.ReadInt32LittleEndian(d);
                    d = d[4..];
                    if ((flags & 4) != 0)
                    {
                        Number("SampleRate", d);
                        d = d[4..];
                    }
                    if ((flags & 8) != 0)
                    {
                        Number("Width", d);
                        Number("Height", d[4..]);
                    }
                    break;
                case PacketSideDataType.SkipSamples:
                    if (BinaryPrimitives.ReadInt32LittleEndian(d) != 0) Number("SkipStart", d);
                    if (BinaryPrimitives.ReadInt32LittleEndian(d[4..]) != 0) Number("SkipEnd", d[4..]);
                    break;
                case PacketSideDataType.MetadataUpdate or PacketSideDataType.StringsMetadata or PacketSideDataType.QualityStats or (>= 32 and <= 34): break;
                default:
                    if (sd.Type == PacketSideDataType.Palette) PutStr(o, "Palette");
                    else if (sd.Type == PacketSideDataType.NewExtradata) PutStr(o, "Extradata");
                    else if (sd.Type == PacketSideDataType.MatroskaBlockadditional)
                    {
                        PutStr(o, $"CodecSpecificSide{BinaryPrimitives.ReadInt64BigEndian(d)}");
                        d = d[8..];
                    }
                    else PutStr(o, $"UserData{(BitExact ? "Lavf" : "SharpFF")}-SD-{sd.Type}");
                    PutS(o, -2);
                    PutStr(o, "bin");
                    PutV(o, d.Length);
                    o.Write(d);
                    count++;
                    break;
            }
        }
        PutV(io, count);
        io.Write(_items.Data);

        void Number(string name, ReadOnlySpan<byte> v)
        {
            PutStr(o, name);
            PutS(o, name[0] == 'S' && name[1] == 'k' ? BinaryPrimitives.ReadUInt32LittleEndian(v) : BinaryPrimitives.ReadInt32LittleEndian(v));
            count++;
        }
    }

    private void WriteSyncpoint(Packet pkt, NutStream s)
    {
        long spPos = long.MaxValue;
        NutStream.Reset(_st, s.TimeBase, pkt.Dts);
        for (int i = 0; i < _st.Length; i++)
        {
            long dts = MathUtil.RescaleRnd(pkt.Dts, s.TimeBase.Num * (long)_st[i].TimeBase.Den, s.TimeBase.Den * (long)_st[i].TimeBase.Num, Rounding.Down);
            var ix = Streams[i].PacketIndex;
            int k = ix.Search(dts, SeekFlags.Backward);
            if (k >= 0) spPos = Math.Min(spPos, ix[k].Pos);
        }
        _lastSync = IO.Position;
        PutTime(_dyn.IO, s.TimeBaseId, pkt.Dts);
        PutV(_dyn.IO, spPos != long.MaxValue ? (_lastSync - spPos) >> 4 : 0);
        if ((_flags & Nut.Broadcast) != 0) PutTime(_dyn.IO, s.TimeBaseId, MathUtil.RescaleQ((DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10, Rational.TimeBaseQ, s.TimeBase));
        PutPacket(Nut.Sync);
        if (!_writeIndex) return;
        _syncPos.Add(_lastSync);
        _spCount++;
        if (!BitOperations.IsPow2(_spCount)) return;
        foreach (var o in _st)
        {
            int old = _spCount == 1 ? 0 : _spCount;
            Array.Resize(ref o.KeyframePts, 2 * _spCount);
            o.KeyframePts.AsSpan(old).Fill(FFConst.NoPts);
        }
    }

    public override void WritePacket(Packet pkt)
    {
        var s = _st[pkt.StreamIndex];
        bool key = pkt.IsKey;
        if (pkt.Pts < 0) throw SharpFFException.InvalidArgument(pkt.Pts == FFConst.NoPts ? "Timestamps are unset" : $"Invalid negative packet pts {pkt.Pts} in input");
        ReadOnlySpan<byte> data = pkt.Data, side = default;
        int size = data.Length;
        bool hasSide = pkt.SideData is { Count: > 0 } && _version > 3;
        DynBuffer? sideBuf = null;
        if (hasSide)
        {
            sideBuf = new();
            WriteSideData(sideBuf.IO, pkt.SideData!, false);
            WriteSideData(sideBuf.IO, pkt.SideData!, true);
            side = sideBuf.Data;
            size += side.Length;
        }
        if (20 + 3 * _headerCount < 63 && 1L << (20 + 3 * _headerCount) <= IO.Position) WriteHeaders();

        bool sync = key && (s.LastFlags & Nut.Key) == 0 || size + 30 + IO.Position >= _lastSync + MaxDistance;
        if (sync && ((_flags & Nut.Pipe) == 0 || _lastSync == int.MinValue)) WriteSyncpoint(pkt, s);

        long coded = pkt.Pts & ((1 << s.MsbPtsShift) - 1);
        if (s.Lsb2Full(coded) != pkt.Pts) coded = pkt.Pts + (1 << s.MsbPtsShift);

        // the elision headers this packet starts with
        uint match = 0;
        int bestHeader = 0, bestLen = 0;
        if (data.Length <= 4096)
            for (int i = 1; i < 7; i++)
                if (data.StartsWith(s_headers[i]))
                {
                    match |= 1u << i;
                    if (s_headers[i].Length > bestLen) (bestHeader, bestLen) = (i, s_headers[i].Length);
                }

        // get_needed_flags: what does not depend on the frame code
        long delta = pkt.Pts - s.LastPts;
        int common = (key ? Nut.Key : 0) | (hasSide ? Nut.SmData : 0) | (data.Length > 2 * MaxDistance || Math.Abs(delta) > s.MaxPtsDistance ? Nut.Checksum : 0);
        int best = int.MaxValue, code = -1, needed = 0;
        int idLen = VLength((ulong)pkt.StreamIndex), ptsLen = VLength((ulong)coded);
        for (int i = 0; i < 256; i++)
        {
            ref readonly var c = ref _codes[i];
            int flags = c.Flags;
            if ((flags & Nut.Invalid) != 0) continue;
            int need = common | (flags & Nut.Coded);
            if (pkt.StreamIndex != c.StreamId) need |= Nut.StreamId;
            if (data.Length >= c.SizeMul) need |= Nut.SizeMsb;
            if (delta != c.PtsDelta) need |= Nut.CodedPts;
            if (c.HeaderIdx != 0 && (match >> c.HeaderIdx & 1) == 0) need |= Nut.HeaderIdx;
            int length = 0;
            if ((flags & Nut.Coded) != 0)
            {
                length++;
                flags = need;
            }
            if ((flags & need) != need || ((flags ^ need) & Nut.Key) != 0) continue;
            if ((flags & Nut.StreamId) != 0) length += idLen;
            if (size % c.SizeMul != c.SizeLsb) continue;
            if ((flags & Nut.SizeMsb) != 0) length += VLength((ulong)(size / c.SizeMul));
            if ((flags & Nut.Checksum) != 0) length += 4;
            if ((flags & Nut.CodedPts) != 0) length += ptsLen;
            if ((flags & Nut.Coded) != 0 && bestLen > s_headers[c.HeaderIdx].Length + 1) flags |= Nut.HeaderIdx;
            length += (flags & Nut.HeaderIdx) != 0 ? 1 - bestLen : -s_headers[c.HeaderIdx].Length;
            length = length * 4 + ((flags & Nut.CodedPts) == 0 ? 1 : 0) + ((flags & Nut.Checksum) == 0 ? 1 : 0);
            if (length < best) (best, code, needed) = (length, i, need);
        }
        ref readonly var fc = ref _codes[code];
        int f = fc.Flags, header = fc.HeaderIdx;
        Span<byte> h = stackalloc byte[64];
        int n = 1;
        h[0] = (byte)code;
        if ((f & Nut.Coded) != 0)
        {
            n += PutV(h[n..], (ulong)((f ^ needed) & ~Nut.Coded));
            f = needed;
        }
        if ((f & Nut.StreamId) != 0) n += PutV(h[n..], (ulong)pkt.StreamIndex);
        if ((f & Nut.CodedPts) != 0) n += PutV(h[n..], (ulong)coded);
        if ((f & Nut.SizeMsb) != 0) n += PutV(h[n..], (ulong)(size / fc.SizeMul));
        if ((f & Nut.HeaderIdx) != 0) n += PutV(h[n..], (ulong)(header = bestHeader));
        if ((f & Nut.Checksum) != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(h[n..], Crc.Crc32Ieee.Update(0, h[..n]));
            n += 4;
        }
        IO.Write(h[..n]);
        if ((f & Nut.SmData) != 0) IO.Write(side);
        IO.Write(data[s_headers[header].Length..]);
        sideBuf?.Dispose();
        s.LastFlags = f;
        s.LastPts = pkt.Pts;

        if ((f & Nut.Key) != 0 && (_flags & Nut.Pipe) == 0)
        {
            Streams[pkt.StreamIndex].PacketIndex.Add(_lastSync, pkt.Pts, 0, 0, IndexFlags.Keyframe);
            if (s.KeyframePts.Length > 0 && s.KeyframePts[_spCount] == FFConst.NoPts) s.KeyframePts[_spCount] = pkt.Pts;
        }
        if (_maxPtsTb < 0 || MathUtil.CompareTs(_maxPts, _timeBases[_maxPtsTb], pkt.Pts, s.TimeBase) < 0) (_maxPts, _maxPtsTb) = (pkt.Pts, s.TimeBaseId);
    }

    public override void WriteTrailer()
    {
        if (_spCount == 0) return;
        var io = _dyn.IO;
        PutTime(io, _maxPtsTb, _maxPts);
        PutV(io, _spCount);
        long prev = 0;
        foreach (long pos in _syncPos)
        {
            PutV(io, (pos >> 4) - (prev >> 4));
            prev = pos;
        }
        foreach (var s in _st)
        {
            long last = -1;
            var k = s.KeyframePts;
            for (int j = 0; j < _spCount; j++)
            {
                int n = 0;
                if (j > 0 && k[j] == k[j - 1]) k[j] = FFConst.NoPts;
                bool flag = k[j] != FFConst.NoPts ^ j + 1 == _spCount;
                for (; j < _spCount && k[j] != FFConst.NoPts == flag; j++) n++;
                PutV(io, 1 + 2 * (flag ? 1 : 0) + 4 * n);
                for (int i = j - n; i <= j && i < _spCount; i++)
                {
                    if (k[i] == FFConst.NoPts) continue;
                    PutV(io, k[i] - last);
                    last = k[i];
                }
            }
        }
        long payload = _dyn.Length + 8 + 4;
        io.WriteU64BE((ulong)(8 + payload + BitOperations.Log2((uint)payload) / 7 + 1 + (payload > 4096 ? 4 : 0)));
        PutPacket(Nut.Index);
    }

    public override void Dispose()
    {
        _dyn.Dispose();
        _items.Dispose();
        base.Dispose();
    }
}
