// Port of libavformat/avidec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Dv;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Avi;

public sealed class AviDemuxer : Demuxer
{
    private const int PacketSideDataPalette = 0;
    private const int MustUseIndex = 0x20, IndexKeyFrame = 0x10;
    private const long HalfMax = long.MaxValue / 2;

    /// <summary>AVIStream.</summary>
    private sealed class AviStream(MediaStream st)
    {
        public readonly StreamIndex Index = st.PacketIndex;
        public long FrameOffset;    // current frame (video) or byte (audio) counter, used to compute the pts
        public int Remaining, PacketSize;
        public uint Handler, Scale, Rate;
        public int SampleSize;
        public long CumLen;
        public int Prefix, PrefixCount;
        public uint[]? Pal;
        public bool HasPal;
        public int DshowBlockAlign;
        public long SeekPos;
        /// <summary>A subtitle file in the first packet of the stream (GAB2), and its next event.</summary>
        public Demuxer? Sub;
        public Packet? SubPacket;
        public bool HasSubPacket;

        public int GetDuration(int len) =>
            SampleSize != 0 ? len : DshowBlockAlign != 0 ? (int)((len + (long)DshowBlockAlign - 1) / DshowBlockAlign) : 1;
    }

    private static readonly (string Native, string Generic)[] s_conv =
    [
        ("strn", "title"), ("isbj", "subject"), ("inam", "title"), ("iart", "artist"), ("icop", "copyright"),
        ("icmt", "comment"), ("ignr", "genre"), ("iprd", "product"), ("isft", "software"),
    ];

    private readonly List<AviStream> _ast = [];
    private long _riffEnd, _moviEnd, _fsize, _ioFsize, _moviList, _lastPktPos;
    private int _indexLoaded;
    private bool _nonInterleaved;
    private int _streamIndex = -1;
    private int _odmlDepth;
    /// <summary>DV type 1: the only stream of the file holds DV frames with audio.</summary>
    private DvPacketizer? _dv;
    private readonly Packet _dvFrame = new();
    private long _odmlRead, _odmlMaxPos, _dtsMax;

    private static uint T(string s) => Bytes.Tag(s);

    internal static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length < 12) return 0;
        return IsAviHeader(d[..4], d.Slice(8, 4)) ? 100 : 0;
    }

    private static bool IsAviHeader(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        a.SequenceEqual("RIFF"u8) && (b.SequenceEqual("AVI "u8) || b.SequenceEqual("AVIX"u8) || b.SequenceEqual("AVI\x19"u8) || b.SequenceEqual("AMV "u8)) ||
        a.SequenceEqual("ON2 "u8) && b.SequenceEqual("ON2f"u8);

    private bool TrySeek(long pos)
    {
        if (pos < 0) return false;
        try { IO.Seek(pos); }
        catch (Exception e) when (e is IOException or ArgumentException or SharpFFException) { return false; }
        return !IO.Eof; // a short seek behind the end fails
    }

    public override DemuxerFlags Flags => _dv is null ? DemuxerFlags.None : DemuxerFlags.NoHeader;

    public override void Dispose()
    {
        foreach (var ast in _ast)
        {
            ast.Sub?.Dispose();
            ast.SubPacket?.Dispose();
        }
        _dvFrame.Dispose();
        base.Dispose();
    }

    // ------------------------------------------------------------------ header

    public override void ReadHeader()
    {
        var pb = IO;
        Span<byte> hdr = stackalloc byte[8];
        hdr.Clear();
        pb.ReadExact(hdr[..4]);
        _riffEnd = pb.ReadU32LE();
        _riffEnd += pb.Position;
        pb.ReadExact(hdr[4..]);
        if (!IsAviHeader(hdr[..4], hdr[4..])) throw SharpFFException.InvalidData("not an AVI file");

        _ioFsize = _fsize = pb.Length;
        if (_fsize <= 0 || _fsize < _riffEnd) _fsize = _riffEnd == 8 ? long.MaxValue : _riffEnd;

        int streamIndex = -1, codecType = -1, avihWidth = 0, avihHeight = 0;
        uint framePeriod = 0;
        bool amv = false;
        long listEnd = 0;
        for (bool done = false; !done;)
        {
            if (pb.Eof) throw SharpFFException.InvalidData("AVI header truncated");
            uint tag = pb.ReadU32LE(), size = pb.ReadU32LE();
            switch (TagName(tag))
            {
                case "LIST":
                    listEnd = pb.Position + size;
                    uint list = pb.ReadU32LE();
                    if (list == T("movi"))
                    {
                        _moviList = pb.Position - 4;
                        _moviEnd = size != 0 ? _moviList + size + (size & 1) : _fsize;
                        done = true;
                    }
                    else if (list == T("INFO"))
                    {
                        if (size < 4) throw SharpFFException.InvalidData("invalid INFO list");
                        RiffReader.ReadInfo(pb, Metadata, size - 4);
                    }
                    else if (list == T("ncdt")) ReadNikon(listEnd);
                    break;
                case "IDIT":
                    size += size & 1;
                    var date = new byte[Math.Min(size, 63)];
                    size -= (uint)pb.ReadExact(date);
                    pb.Skip(size);
                    SetCreationTime(RiffReader.CString(date));
                    break;
                case "dmlh":
                    pb.Skip(size + (size & 1));
                    break;
                case "amvh":
                case "avih":
                    if (tag == T("amvh")) amv = true;
                    framePeriod = pb.ReadU32LE();
                    pb.Skip(8);
                    _nonInterleaved |= (pb.ReadU32LE() & MustUseIndex) != 0;
                    pb.Skip(16);
                    avihWidth = (int)pb.ReadU32LE();
                    avihHeight = (int)pb.ReadU32LE();
                    pb.Skip(size - 40);
                    break;
                case "strh":
                    ReadStreamHeader(size, amv, framePeriod, ref streamIndex, ref codecType);
                    break;
                case "strf":
                    if (size == 0 && codecType is (int)MediaType.Audio or (int)MediaType.Video && size == 0) break;
                    if (_dv is not null) pb.Skip(size);
                    else ReadStreamFormat(size, amv, listEnd, streamIndex, codecType, avihWidth, avihHeight);
                    break;
                case "strd":
                    if ((uint)streamIndex >= (uint)Streams.Count || Streams[streamIndex].Par.ExtraData.Length > 0 || Streams[streamIndex].Par.CodecTag == T("H264"))
                    {
                        pb.Skip(size);
                        break;
                    }
                    if (pb.Position < listEnd) size = (uint)Math.Min(size, listEnd - pb.Position);
                    if (size < 1 << 30) Streams[streamIndex].Par.ExtraData = RiffReader.ReadExtraData(pb, (int)size);
                    if ((Streams[streamIndex].Par.ExtraData.Length & 1) != 0) pb.ReadByte();
                    ReadStreamMetadata(Streams[streamIndex]);
                    break;
                case "indx":
                    long pos = pb.Position;
                    if (pb.CanSeek && (FormatFlags & FormatFlags.IgnoreIndex) == 0 && Options.GetInt("use_odml", 1) != 0 && !ReadOdmlIndex(0) && Explode) throw SharpFFException.InvalidData("invalid OpenDML index");
                    TrySeek(pos + size);
                    break;
                case "vprp":
                    if ((uint)streamIndex < (uint)Streams.Count && size > 36)
                    {
                        pb.Skip(20);
                        int aden = pb.ReadU16LE(), anum = pb.ReadU16LE();
                        var active = new Rational((int)pb.ReadU32LE(), (int)pb.ReadU32LE());
                        pb.ReadU32LE(); // nbFieldsPerFrame
                        if (anum != 0 && aden != 0 && active.Num != 0 && active.Den != 0)
                            Streams[streamIndex].SampleAspectRatio = new Rational(anum, aden) / active;
                        size -= 36;
                    }
                    pb.Skip(size);
                    break;
                case "strn" or "isbj" or "inam" or "iart" or "icop" or "icmt" or "ignr" or "ipod" or "isof" when Streams.Count > 0:
                    ReadTag(Streams[^1].Metadata, tag, size);
                    break;
                default:
                    if (size > 1000000 && tag != T("idx1"))
                    {
                        Log.Error($"Something went wrong during header parsing, tag {TagName(tag)} has size {size}, I will ignore it and try to continue anyway.");
                        if (Explode) throw SharpFFException.InvalidData("AVI header parsing failed");
                        _moviList = pb.Position - 4;
                        _moviEnd = _fsize;
                        done = true;
                        break;
                    }
                    pb.Skip(size + (size & 1));
                    break;
            }
        }

        if (streamIndex != Streams.Count - 1) throw SharpFFException.InvalidData("AVI stream count mismatch");
        if (_indexLoaded == 0 && pb.CanSeek) LoadIndex();
        CalculateBitRate();
        _indexLoaded |= 1;
        _nonInterleaved |= GuessNonInterleaved() | (FormatFlags & FormatFlags.SortDts) != 0;

        if (Meta.Get(Metadata, "ISFT") is { } isft && isft == "PotEncoder")
            foreach (var st in Streams)
                if (st.Par.CodecId is CodecId.Mpeg1video or CodecId.Mpeg2video) st.NeedParsing = ParseMode.Full;

        if (_dv is not null) _nonInterleaved = false; // a wrong detection
        if (_nonInterleaved && !_ast.Exists(static a => a.Index.Count > 0))
        {
            Log.Warn("Non-interleaved AVI without index, switching to interleaved");
            _nonInterleaved = false;
        }
        if (_nonInterleaved) CleanIndex();
        RiffTags.ToGeneric(Metadata, s_conv);
        RiffTags.ToGeneric(Metadata, RiffTags.InfoConv);
        foreach (var st in Streams)
        {
            RiffTags.ToGeneric(st.Metadata, s_conv);
            RiffTags.ToGeneric(st.Metadata, RiffTags.InfoConv);
            if (st.SampleAspectRatio.Num != 0) st.Par.SampleAspectRatio = st.SampleAspectRatio;
        }
    }

    private static string TagName(uint t) => string.Create(4, t, static (s, v) => { for (int i = 0; i < 4; i++) s[i] = (char)(byte)(v >> (8 * i)); });

    private void ReadStreamHeader(uint size, bool amv, uint framePeriod, ref int streamIndex, ref int codecType)
    {
        var pb = IO;
        uint type = pb.ReadU32LE(), handler = pb.ReadU32LE();
        if (type == T("pads"))
        {
            pb.Skip(size - 8);
            return;
        }
        streamIndex++;
        var st = NewStream();
        st.Id = streamIndex;
        var ast = new AviStream(st) { Handler = handler };
        _ast.Add(ast);
        if (amv) type = streamIndex != 0 ? T("auds") : T("vids");
        if (type == T("iavs") || type == T("ivas"))
        {
            ReadDvHeader(size, handler);
            streamIndex = 0;
            return;
        }

        pb.Skip(12); // flags, priority, language, initial frames
        ast.Scale = pb.ReadU32LE();
        ast.Rate = pb.ReadU32LE();
        if (ast.Scale == 0 || ast.Rate == 0)
        {
            Log.Warn($"scale/rate is {ast.Scale}/{ast.Rate} which is invalid. (This file has been generated by broken software.)");
            (ast.Rate, ast.Scale) = framePeriod != 0 ? (1000000u, framePeriod) : (25u, 1u);
        }
        st.SetTimeBase(ast.Scale, ast.Rate);
        ast.CumLen = pb.ReadU32LE();
        st.FrameCount = pb.ReadU32LE();
        st.StartTime = 0;
        pb.Skip(8); // buffer size, quality
        if (ast.CumLen > 3600L * ast.Rate / ast.Scale) ast.CumLen = 0;
        ast.SampleSize = (int)pb.ReadU32LE();
        ast.CumLen *= Math.Max(1, ast.SampleSize);

        if (type == T("vids"))
        {
            codecType = (int)MediaType.Video;
            ast.SampleSize = 0;
            st.AvgFrameRate = st.Par.FrameRate = st.TimeBase.Invert();
        }
        else if (type == T("auds")) codecType = (int)MediaType.Audio;
        else if (type == T("txts")) codecType = (int)MediaType.Subtitle;
        else if (type == T("dats")) codecType = (int)MediaType.Data;
        if (ast.SampleSize < 0)
        {
            if (Explode) throw SharpFFException.InvalidData($"Invalid sample_size {ast.SampleSize}");
            ast.SampleSize = 0;
        }
        if (ast.SampleSize == 0)
        {
            st.Duration = st.FrameCount;
            if (st.Duration > 0 && _ioFsize > 0 && _riffEnd > _ioFsize) st.Duration = MathUtil.Rescale(st.Duration, _ioFsize, _riffEnd);
        }
        ast.FrameOffset = ast.CumLen;
        pb.Skip(size - 48);
    }

    /// <summary>The stream header of a DV type 1 file.</summary>
    private void ReadDvHeader(uint size, uint handler)
    {
        if (Streams.Count != 1 || handler != T("dvsd") && handler != T("dvhd") && handler != T("dvsl")) throw SharpFFException.InvalidData("invalid DV type 1 AVI");
        var pb = IO;
        Streams.Clear();
        _ast.Clear();
        _dv = new(NewStream);
        var ast = new AviStream(_dv.Video);
        _ast.Add(ast);
        pb.Skip(12); // flags, priority, language, initial frames
        ast.Scale = pb.ReadU32LE();
        ast.Rate = pb.ReadU32LE();
        pb.Skip(4);  // start time
        long duration = pb.ReadU32LE();
        if ((int)ast.Scale > 0 && (int)ast.Rate > 0 && duration > 0) Duration = MathUtil.Rescale(duration * FFConst.TimeBase, ast.Scale, ast.Rate);
        pb.Skip(size - 36);
    }

    private void ReadStreamFormat(uint size, bool amv, long listEnd, int streamIndex, int codecType, int avihWidth, int avihHeight)
    {
        var pb = IO;
        if ((uint)streamIndex >= (uint)Streams.Count) { pb.Skip(size); return; }
        if (pb.Position < listEnd) size = (uint)Math.Min(size, listEnd - pb.Position);
        var st = Streams[streamIndex];
        var ast = _ast[streamIndex];
        var par = st.Par;
        if (par.CodecType != MediaType.Unknown) { pb.Skip(size); return; }
        switch ((MediaType)codecType)
        {
            case MediaType.Video:
                if (amv)
                {
                    (par.Width, par.Height, par.CodecType, par.CodecId) = (avihWidth, avihHeight, MediaType.Video, CodecId.Amv);
                    pb.Skip(size);
                    break;
                }
                ReadVideoFormat(st, ast, size);
                break;
            case MediaType.Audio:
                RiffReader.ReadWavHeader(pb, par, size);
                ast.DshowBlockAlign = par.BlockAlign;
                if (ast.SampleSize != 0 && par.BlockAlign != 0 && ast.SampleSize != par.BlockAlign)
                {
                    Log.Warn($"sample size ({ast.SampleSize}) != block align ({par.BlockAlign})");
                    ast.SampleSize = par.BlockAlign;
                }
                if ((size & 1) != 0) pb.Skip(1);
                // several audio frames can be in one packet and timestamps refer to the packet start
                st.NeedParsing = ParseMode.Timestamps;
                if (par.CodecId == CodecId.Aac && par.ExtraData.Length > 0 || par.CodecId == CodecId.Flac) st.NeedParsing = ParseMode.None;
                if (ast.Handler == T("Axan"))
                {
                    (par.CodecId, par.CodecTag) = (CodecId.Xan_dpcm, 0);
                    ast.DshowBlockAlign = 0;
                }
                if (amv)
                {
                    par.CodecId = CodecId.Adpcm_ima_amv;
                    ast.DshowBlockAlign = 0;
                }
                if (par.CodecId is CodecId.Aac or CodecId.Ftr or CodecId.Flac or CodecId.Mp2 && ast.DshowBlockAlign is <= 4 and not 0) ast.DshowBlockAlign = 0;
                if (par.CodecId == CodecId.Aac && ast.DshowBlockAlign == ast.SampleSize && ast.SampleSize is 1024 or 4096 && par.CodecId == CodecId.Aac ||
                    par.CodecId == CodecId.Mp3 && ast.DshowBlockAlign == 1152 && ast.SampleSize == 1152)
                    ast.SampleSize = 0;
                break;
            case MediaType.Subtitle:
                par.CodecType = MediaType.Subtitle;
                RequestCodecProbe(Streams[^1]);
                pb.Skip(size);
                break;
            default:
                (par.CodecType, par.CodecId, par.CodecTag) = (MediaType.Data, CodecId.None, 0);
                pb.Skip(size);
                break;
        }
    }

    private void ReadVideoFormat(MediaStream st, AviStream ast, uint size)
    {
        var pb = IO;
        var par = st.Par;
        uint tag = RiffReader.ReadBmpHeader(pb, par, out uint esize);
        if (tag == T("DXSB") || tag == T("DXSA"))
        {
            (par.CodecType, par.CodecTag, par.CodecId) = (MediaType.Subtitle, tag, CodecId.Xsub);
            return;
        }
        if (size > 40 && size < 1 << 30 && size < _fsize)
            par.ExtraData = RiffReader.ReadExtraData(pb, (int)(esize == size - 1 && (esize & 1) != 0 ? esize - 40 : size - 40));
        if ((par.ExtraData.Length & 1) != 0) pb.ReadByte();

        // extradata of paletted codecs contains only the palette
        if (par.ExtraData.Length > 0 && par.BitsPerCodedSample <= 8)
        {
            ReadOnlySpan<byte> ed = par.ExtraData;
            int palSize = Math.Min((1 << par.BitsPerCodedSample) << 2, ed.Length), src = ed.Length - palSize;
            if (src >= 9 && ed[^9..].SequenceEqual("BottomUp\0"u8)) src -= 9;
            ast.Pal ??= new uint[256];
            for (int i = 0; i < palSize / 4; i++) ast.Pal[i] = 0xFFu << 24 | BinaryPrimitives.ReadUInt32LittleEndian(ed[(src + 4 * i)..]);
            ast.HasPal = true;
        }

        (par.CodecType, par.CodecTag, par.CodecId) = (MediaType.Video, tag, RiffTags.GetId(RiffTags.Video, tag));
        if (par.CodecId == CodecId.None) par.CodecId = AviTags.MovOrUnofficial(tag);
        st.NeedParsing = ParseMode.Headers;
        if (par.CodecId == CodecId.Mpeg4 && ast.Handler == T("XVID")) par.CodecTag = T("XVID");
        if (par.CodecTag == T("VSSH")) st.NeedParsing = ParseMode.Full;
        if (par.CodecId == CodecId.Rv40) st.NeedParsing = ParseMode.None;
        if (par.CodecId == CodecId.Hevc && par.CodecTag == T("H265")) st.NeedParsing = ParseMode.Full;
        if (par.CodecId == CodecId.Avrn && par.CodecTag == T("AVRn") && (par.ExtraData.Length < 31 || !par.ExtraData.AsSpan(28, 3).SequenceEqual("1:1"u8)))
            par.CodecId = CodecId.Mjpeg;
        if (par.CodecTag == 0 && par.Height > 0 && par.ExtraData.Length < 1 << 30) par.ExtraData = [.. par.ExtraData, .. "BottomUp\0"u8];
        if (par.Height == int.MinValue) throw SharpFFException.InvalidData("invalid height");
        par.Height = Math.Abs(par.Height);
    }

    private void ReadTag(Dictionary<string, string> meta, uint tag, uint size)
    {
        size += size & 1;
        if (size == uint.MaxValue || IO.Length >= 0 && size > IO.Length - IO.Position || size > 1 << 28) throw SharpFFException.InvalidData("truncated AVI tag");
        var b = new byte[size];
        if (IO.ReadExact(b) != b.Length) throw SharpFFException.InvalidData("truncated AVI tag");
        meta[RiffReader.TagString(tag)] = RiffReader.CString(b);
    }

    private void SetCreationTime(string date)
    {
        // "Mon Mar 10 15:04:43 2003"
        var f = date.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length >= 5 && int.TryParse(f[2], out int day) && int.TryParse(f[4].TrimEnd('\n', '\r'), out int year))
        {
            int m = Array.FindIndex(s_months, x => x.Equals(f[1], StringComparison.OrdinalIgnoreCase));
            if (m >= 0) Meta.Set(Metadata, "creation_time", $"{year:D4}-{m + 1:D2}-{day:D2} {f[3]}");
        }
        else if (date.Length > 7 && date[4] == '/' && date[7] == '/') Meta.Set(Metadata, "creation_time", $"{date[..4]}-{date[5..7]}-{date[8..]}");
    }
    private static readonly string[] s_months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private void ReadNikon(long end)
    {
        var pb = IO;
        while (pb.Position < end && !pb.Eof)
        {
            uint tag = pb.ReadU32LE(), size = pb.ReadU32LE();
            if (tag != T("nctg")) { pb.Skip(size); continue; }
            long tagEnd = pb.Position + size;
            while (pb.Position < tagEnd && !pb.Eof)
            {
                int tag2 = pb.ReadU16LE(), size2 = pb.ReadU16LE();
                size2 = (ushort)Math.Min(size2, Math.Max(tagEnd - pb.Position, 0));
                var buf = new byte[Math.Min(size2, 63)];
                size2 -= pb.ReadExact(buf);
                if (tag2 == 0x13 && buf.Length > 7 && buf[4] == ':' && buf[7] == ':') buf[4] = buf[7] = (byte)'-';
                if (tag2 switch { 3 => "maker", 4 => "model", 0x13 => "creation_time", _ => null } is { } name) Meta.Set(Metadata, name, RiffReader.CString(buf));
                pb.Skip(size2);
            }
        }
    }

    // ------------------------------------------------------------------ indexes

    private bool ReadOdmlIndex(long frameNum)
    {
        var pb = IO;
        int longs = pb.ReadU16LE(), subType = pb.ReadByte(), type = pb.ReadByte();
        int entries = (int)pb.ReadU32LE();
        uint chunkId = pb.ReadU32LE();
        long pbase = (long)pb.ReadU64LE();
        int id = (int)((chunkId & 0xFF) - '0') * 10 + (int)((chunkId >> 8 & 0xFF) - '0');
        long lastPos = -1;
        if (id >= Streams.Count || id < 0 || subType != 0 || entries < 0) return false;
        var ast = _ast[id];
        pb.ReadU32LE();
        if (type != 0 && longs != 2 || type > 1) return false;
        if (_fsize > 0 && pbase >= _fsize)
        {
            Log.Error("ODML index invalid");
            if (pbase >> 32 == (pbase & 0xFFFFFFFF) && (pbase & 0xFFFFFFFF) < _fsize && _fsize <= 0xFFFFFFFF) pbase &= 0xFFFFFFFF;
            else return false;
        }
        for (int i = 0; i < entries; i++)
        {
            _odmlMaxPos = Math.Max(_odmlMaxPos, pb.Position);
            if (_odmlRead > _odmlMaxPos) return false; // something is being read twice
            if (type != 0)
            {
                long pos = pb.ReadU32LE() + pbase - 8;
                int len = (int)pb.ReadU32LE();
                bool key = len >= 0;
                len &= 0x7FFFFFFF;
                _odmlRead += 8;
                if (pb.Eof) return false;
                if (lastPos == pos || pos == pbase - 8) _nonInterleaved = true;
                if (lastPos != pos && len != 0) ast.Index.Add(pos, ast.CumLen, len, 0, key ? IndexFlags.Keyframe : 0);
                ast.CumLen += ast.GetDuration(len);
                lastPos = pos;
            }
            else
            {
                _odmlRead += 16;
                long offset = (long)pb.ReadU64LE();
                pb.ReadU32LE(); // size
                int duration = (int)pb.ReadU32LE();
                if (pb.Eof || offset > long.MaxValue - 8) return false;
                long pos = pb.Position;
                if (_odmlDepth > 1000)
                {
                    Log.Error("Too deeply nested ODML indexes");
                    return false;
                }
                if (!TrySeek(offset + 8)) return false;
                _odmlDepth++;
                bool ok = ReadOdmlIndex(frameNum);
                _odmlDepth--;
                frameNum += duration;
                if (!TrySeek(pos) || !ok) return false;
            }
        }
        _indexLoaded = 2;
        return true;
    }

    private void CleanIndex()
    {
        foreach (var ast in _ast)
        {
            int max = ast.SampleSize;
            if (ast.Index.Count != 1 || max == 0) continue;
            while (max < 1024) max += max;
            var (pos, size, ts) = (ast.Index[0].Pos, ast.Index[0].Size, ast.Index[0].Timestamp);
            for (long j = 0; j < size; j += max) ast.Index.Add(pos + j, ts + j, (int)Math.Min(max, size - j), 0, IndexFlags.Keyframe);
        }
    }

    private void CalculateBitRate()
    {
        long lensum = 0, maxpos = 0;
        foreach (var ast in _ast)
        {
            for (int j = 0; j < ast.Index.Count; j++) lensum += ast.Index[j].Size;
            if (ast.Index.Count > 0) maxpos = Math.Max(maxpos, ast.Index[ast.Index.Count - 1].Pos);
        }
        if (maxpos < MathUtil.Rescale(_ioFsize, 9, 10)) return;             // index does not cover the whole file
        if (lensum * 9 / 10 > maxpos || lensum < maxpos * 9 / 10) return;   // frame sum and filesize mismatch
        for (int i = 0; i < Streams.Count; i++)
        {
            var (st, idx) = (Streams[i], _ast[i].Index);
            if (idx.Count < 2 || st.Par.BitRate > 0) continue;
            long len = 0;
            for (int j = 0; j < idx.Count; j++) len += idx[j].Size;
            BigInteger den = (BigInteger)(idx[idx.Count - 1].Timestamp - idx[0].Timestamp) * st.TimeBase.Num;
            if (den.IsZero) continue;
            var rate = ((BigInteger)(8 * len) * st.TimeBase.Den + (den >> 1)) / den;
            if (rate <= long.MaxValue && rate > 0) st.Par.BitRate = (long)rate;
        }
    }

    private bool ReadIdx1(uint size)
    {
        var pb = IO;
        int entries = (int)size / 16;
        if (entries <= 0) return false;
        long idx1Pos = pb.Position, firstPacketPos = 0, dataOffset = 0, lastPos = -1;
        uint lastIdx = uint.MaxValue;
        bool first = true;
        uint anyKey = 0;
        TrySeek(_moviList + 4);
        if (Sync(true)) firstPacketPos = pb.Position - 8;
        _streamIndex = -1;
        TrySeek(idx1Pos);
        if (Streams.Count == 1 && Streams[0].Par.CodecTag == T("MMES"))
        {
            firstPacketPos = 0;
            dataOffset = _moviList;
        }
        for (int i = 0; i < entries; i++)
        {
            if (pb.Eof) return false;
            uint tag = pb.ReadU32LE(), flags = pb.ReadU32LE();
            long pos = pb.ReadU32LE();
            uint len = pb.ReadU32LE();
            uint index = ((tag & 0xff) - '0') * 10 + (tag >> 8 & 0xff) - '0';
            if (index >= Streams.Count) continue;
            var ast = _ast[(int)index];
            if ((tag >> 16 & 0xff) == 'p' && (tag >> 24 & 0xff) == 'c') continue; // palette change
            if (first && firstPacketPos != 0)
            {
                if (_moviList + 4 != pos || pos + 500 > firstPacketPos) dataOffset = firstPacketPos - pos;
                first = false;
            }
            pos += dataOffset;
            if (lastPos == pos) _nonInterleaved = true;
            if (lastIdx != pos && len != 0)
            {
                ast.Index.Add(pos, ast.CumLen, (int)len, 0, (flags & IndexKeyFrame) != 0 ? IndexFlags.Keyframe : 0);
                lastIdx = (uint)pos;
            }
            ast.CumLen += ast.GetDuration((int)len);
            lastPos = pos;
            anyKey |= flags & IndexKeyFrame;
        }
        if (anyKey == 0)
            foreach (var ast in _ast)
                if (ast.Index.Count > 0) ast.Index[0].Flags |= IndexFlags.Keyframe;
        return true;
    }

    private void LoadIndex()
    {
        var pb = IO;
        long pos = pb.Position;
        bool found = false;
        if (TrySeek(_moviEnd))
            while (true)
            {
                uint tag = pb.ReadU32LE(), size = pb.ReadU32LE();
                if (pb.Eof) break;
                long next = pb.Position + size + (size & 1);
                if (tag == T("idx1") && ReadIdx1(size))
                {
                    _indexLoaded = 2;
                    found = true;
                }
                else if (tag == T("LIST"))
                {
                    if (size < 4) break;
                    if (pb.ReadU32LE() == T("INFO")) RiffReader.ReadInfo(pb, Metadata, size - 4);
                }
                else if (found) break;
                if (!TrySeek(next)) break;
            }
        TrySeek(pos);
    }

    /// <summary>Considers any file with streams more than 2 seconds or 64 MB apart non-interleaved.</summary>
    private bool StreamsDrift()
    {
        var idx = new int[Streams.Count];
        for (long minPos = 0, pos = 0; minPos != long.MaxValue; pos = minPos + 1)
        {
            long maxDts = long.MinValue / 2, minDts = HalfMax, maxBuffer = 0;
            minPos = long.MaxValue;
            for (int i = 0; i < idx.Length; i++)
            {
                var ast = _ast[i];
                while (idx[i] < ast.Index.Count && ast.Index[idx[i]].Pos < pos) idx[i]++;
                if (idx[i] >= ast.Index.Count) continue;
                minDts = Math.Min(minDts, EntryDts(i, idx[i]));
                minPos = Math.Min(minPos, ast.Index[idx[i]].Pos);
            }
            for (int i = 0; i < idx.Length; i++)
            {
                if (idx[i] == 0 || minDts == HalfMax) continue;
                long dts = EntryDts(i, idx[i] - 1);
                maxDts = Math.Max(maxDts, dts);
                maxBuffer = Math.Max(maxBuffer, MathUtil.Rescale(SatSub(dts, minDts), Streams[i].Par.BitRate, FFConst.TimeBase));
            }
            if (SatSub(maxDts, minDts) > 2 * FFConst.TimeBase || maxBuffer > 1024 * 1024 * 8 * 8) return true;
            if (minPos == long.MaxValue) break;
        }
        return false;
    }

    private long EntryDts(int stream, int entry) =>
        MathUtil.RescaleQ(_ast[stream].Index[entry].Timestamp / Math.Max(_ast[stream].SampleSize, 1), Streams[stream].TimeBase, Rational.TimeBaseQ);

    private bool GuessNonInterleaved()
    {
        long lastStart = 0, firstEnd = long.MaxValue, old = IO.Position;
        for (int i = 0; i < Streams.Count; i++)
        {
            var idx = _ast[i].Index;
            if (idx.Count <= 0) continue;
            if (idx.Count >= 2)
            {
                long pos = idx[0].Pos;
                TrySeek(pos);
                int n = StreamId(IO.ReadByte(), IO.ReadByte());
                IO.ReadU16LE();
                uint size = IO.ReadU32LE();
                if (n == i && (pos + size > idx[1].Pos || size == (uint)idx[0].Size + 8)) lastStart = long.MaxValue;
            }
            lastStart = Math.Max(lastStart, idx[0].Pos);
            firstEnd = Math.Min(firstEnd, idx[idx.Count - 1].Pos);
        }
        TrySeek(old);
        return lastStart > firstEnd || StreamsDrift();
    }

    // ------------------------------------------------------------------ packets

    private static int StreamId(uint a, uint b) => a - '0' <= 9 && b - '0' <= 9 ? (int)((a - '0') * 10 + (b - '0')) : 100;

    /// <summary>
    /// avi_sync: finds the next stream chunk. <paramref name="exitEarly"/> only determines the packet position. False at end of file.
    /// </summary>
    private bool Sync(bool exitEarly)
    {
        var pb = IO;
        int count = Streams.Count;
        Span<uint> d = stackalloc uint[8];
    start:
        d.Fill(uint.MaxValue);
        long sync = pb.Position;
        for (long i = sync; !pb.Eof; i++)
        {
            for (int j = 0; j < 7; j++) d[j] = d[j + 1];
            d[7] = pb.ReadByte();
            uint size = d[4] + (d[5] << 8) + (d[6] << 16) + (d[7] << 24);
            int n = StreamId(d[2], d[3]);
            if ((ulong)(_ioFsize > 0 ? i : 0) + size > (ulong)_fsize || d[0] > 127) continue;
            uint tag = d[0] | d[1] << 8 | d[2] << 16 | d[3] << 24;

            if (d[0] == 'i' && d[1] == 'x' && n < count || tag == T("JUNK") || tag == T("idx1") || tag == T("indx"))
            {
                pb.Skip(size);
                goto start;
            }
            if (tag == T("LIST"))
            {
                pb.Skip(4);
                goto start;
            }
            n = StreamId(d[0], d[1]);
            if (((i - _lastPktPos) & 1) == 0 && StreamId(d[1], d[2]) < count) continue;
            if (d[2] == 'i' && d[3] == 'x' && n < count)
            {
                pb.Skip(size);
                goto start;
            }
            if (d[2] == 'w' && d[3] == 'c' && n < count)
            {
                pb.Skip(16 * 3 + 8);
                goto start;
            }
            if (n >= count || _dv is not null && n != 0) continue;

            var (st, ast) = (Streams[n], _ast[n]);
            int prefix = (int)(d[2] * 256 + d[3]);
            if (_ast.Count >= 2)
            {   // workaround for broken small-file-bug402.avi
                var (st1, ast1) = (Streams[1], _ast[1]);
                if (d[2] == 'w' && d[3] == 'b' && n == 0 && st.Par.CodecType == MediaType.Video && st1.Par.CodecType == MediaType.Audio &&
                    ast.Prefix == 'd' * 256 + 'c' && (prefix == ast1.Prefix || ast1.PrefixCount == 0))
                {
                    (n, st, ast) = (1, st1, ast1);
                    Log.Warn("Invalid stream + prefix combination, assuming audio.");
                }
            }
            if (d[2] == 'p' && d[3] == 'c' && size <= 4 * 256 + 4)
            {
                int k = pb.ReadByte(), last = (k + pb.ReadByte() - 1) & 0xFF;
                pb.ReadU16LE(); // flags
                ast.Pal ??= new uint[256];
                for (; k <= last; k++) ast.Pal[k] = 0xFFu << 24 | pb.ReadU32BE() >> 8;
                ast.HasPal = true;
                goto start;
            }
            if ((ast.PrefixCount < 5 || sync + 9 > i) && d[2] < 128 && d[3] < 128 || prefix == ast.Prefix)
            {
                if (exitEarly) return true;
                if (prefix == ast.Prefix) ast.PrefixCount++;
                else (ast.Prefix, ast.PrefixCount) = (prefix, 0);
                if (_dv is null && (Probing && size == 0 || st.Discard))
                {
                    ast.FrameOffset += ast.GetDuration((int)size);
                    pb.Skip(size);
                    goto start;
                }
                _streamIndex = n;
                (ast.PacketSize, ast.Remaining) = ((int)size + 8, (int)size);
                long pos = pb.Position - 8;
                if (size != 0 && (ast.Index.Count == 0 || (ulong)ast.Index[ast.Index.Count - 1].Pos < (ulong)pos)) ast.Index.Add(pos, ast.FrameOffset, (int)size, 0, IndexFlags.Keyframe);
                return true;
            }
        }
        return false;
    }

    private bool PrepareNonInterleaved()
    {
        int best = -1;
        long bestTs = long.MaxValue;
        for (int i = 0; i < Streams.Count; i++)
        {
            var a = _ast[i];
            long ts = a.FrameOffset;
            if (a.Index.Count == 0 || a.Remaining == 0 && ts > a.Index[a.Index.Count - 1].Timestamp) continue;
            ts = MathUtil.RescaleQ(ts, Streams[i].TimeBase, new(Math.Max(1, a.SampleSize), FFConst.TimeBase));
            if (ts < bestTs) (bestTs, best) = (ts, i);
        }
        if (best < 0) return false;
        var ast = _ast[best];
        int e;
        if (ast.Remaining != 0) e = ast.Index.Search(ast.FrameOffset, SeekFlags.Any | SeekFlags.Backward);
        else
        {
            e = ast.Index.Search(ast.FrameOffset, SeekFlags.Any);
            if (e >= 0) ast.FrameOffset = ast.Index[e].Timestamp;
        }
        if (e < 0 || !TrySeek(ast.Index[e].Pos + ast.PacketSize - ast.Remaining + 8)) return false;
        _streamIndex = best;
        if (ast.Remaining == 0) ast.PacketSize = ast.Remaining = ast.Index[e].Size;
        return true;
    }

    // ------------------------------------------------------------------ GAB2 subtitles

    /// <summary>read_gab2_sub: opens the SRT or ASS file in a packet. False when the packet holds something else.</summary>
    private bool ReadGab2(MediaStream st, AviStream ast, Packet pkt)
    {
        var d = pkt.Data;
        if (d.Length < 7 || !d.StartsWith("GAB2\0"u8) || BinaryPrimitives.ReadUInt16LittleEndian(d[5..]) != 2 || ast.Sub is not null) return false;
        d = d[7..];
        if (d.Length < 4) return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(d);
        if (length > d.Length - 4) return false;
        string title = Encoding.Unicode.GetString(d.Slice(4, (int)length & ~1));
        int end = title.IndexOf('\0');
        if (end >= 0) title = title[..end];
        if (title.Length > 0) Meta.Set(st.Metadata, "title", title);
        int at = 4 + (int)length + 6; // flags, data size
        if (at > d.Length) return false;
        var (info, score) = FormatRegistry.ProbeData(d[at..]);
        if (info is null || score <= 50 || info.Name is not ("srt" or "ass")) return false;
        ast.SubPacket ??= new();
        var io = new IOReader(new MemoryStream(d.ToArray(), false));
        io.Skip(at);
        try { ast.Sub = FormatRegistry.OpenNested(io, "", info, [], false); }
        catch (SharpFFException) { return true; }
        if (ast.Sub.Streams.Count != 1)
        {
            ast.Sub.Dispose();
            ast.Sub = null;
            return false;
        }
        ReadSubtitle(ast);
        st.Par = ast.Sub.Streams[0].Par.Clone();
        var tb = ast.Sub.Streams[0].TimeBase;
        st.SetTimeBase(tb.Num, tb.Den);
        return true;
    }

    private static void ReadSubtitle(AviStream ast)
    {
        ast.SubPacket!.Unref();
        ast.HasSubPacket = ast.Sub!.ReadPacket(ast.SubPacket);
    }

    /// <summary>get_subtitle_pkt: the earliest event that is due before the next packet of a stream.</summary>
    private bool GetSubtitle(MediaStream next, AviStream nextAst, Packet pkt)
    {
        int best = -1;
        long bestTs = long.MaxValue, limit = MathUtil.RescaleQ(nextAst.FrameOffset, next.TimeBase, Rational.TimeBaseQ);
        for (int i = 0; i < _ast.Count; i++)
        {
            if (Streams[i].Discard || !_ast[i].HasSubPacket) continue;
            long ts = MathUtil.RescaleQ(_ast[i].SubPacket!.Dts, Streams[i].TimeBase, Rational.TimeBaseQ);
            if (ts <= limit && ts < bestTs) (best, bestTs) = (i, ts);
        }
        if (best < 0) return false;
        pkt.MoveFrom(_ast[best].SubPacket!);
        pkt.StreamIndex = best;
        ReadSubtitle(_ast[best]);
        return true;
    }

    /// <summary>Takes the next part of the chunk that belongs to the DV stream.</summary>
    private bool ReadDv(Packet pkt)
    {
        var ast = _ast[0];
        _lastPktPos = IO.Position;
        _dvFrame.Unref();
        if (!IO.ReadPacket(_dvFrame, ast.Remaining)) return false;
        try { _dv!.Produce(pkt, _dvFrame.Data, _lastPktPos); }
        catch (SharpFFException) { pkt.Unref(); pkt.Alloc(0); }
        ast.Remaining -= _dvFrame.Size;
        if (ast.Remaining == 0)
        {
            _streamIndex = -1;
            ast.PacketSize = 0;
        }
        return true;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_dv is not null)
        {
            if (_dv.GetAudio(pkt)) return true;
            while (_streamIndex < 0)
                if (!Sync(false)) return false;
            return ReadDv(pkt);
        }
        if (_nonInterleaved && !PrepareNonInterleaved()) return false;
        while (true)
        {
            if (_streamIndex < 0)
            {
                if (!Sync(false)) return false;
                continue;
            }
            var (st, ast) = (Streams[_streamIndex], _ast[_streamIndex]);
            if (GetSubtitle(st, ast, pkt)) return true;
            int size = ast.SampleSize <= 1 ? int.MaxValue : ast.SampleSize < 32 ? 1024 * ast.SampleSize : ast.SampleSize;
            size = Math.Min(size, ast.Remaining);
            if (size < 0) return false;
            _lastPktPos = IO.Position;
            if (size == 0)
            {
                pkt.Alloc(0);
                pkt.Position = -1; // av_get_packet resets an empty packet: after a seek it is not dropped
            }
            else if (!IO.ReadPacket(pkt, size)) { pkt.Unref(); return false; }
            if (pkt.Size < size) pkt.Flags |= PacketFlags.Corrupt;
            if (ast.HasPal)
            {
                var pal = new byte[1024];
                for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(pal.AsSpan(4 * i), ast.Pal![i]);
                (pkt.SideData ??= []).Add(new(PacketSideDataPalette, pal));
                ast.HasPal = false;
            }
            if (st.Par.CodecType == MediaType.Subtitle && st.Par.CodecTag == 0 && ReadGab2(st, ast, pkt))
            {
                pkt.Unref();
                ast.FrameOffset++;
                ast.Remaining = 0;
                _streamIndex = -1;
                continue;
            }
            pkt.Dts = ast.FrameOffset;
            if (ast.SampleSize != 0) pkt.Dts /= ast.SampleSize;
            pkt.StreamIndex = _streamIndex;
            if (st.Par.CodecType == MediaType.Video && ast.Index.Count > 0)
            {
                int index = ast.Index.Search(ast.FrameOffset, SeekFlags.Any);
                if (index >= 0 && ast.Index[index].Timestamp == ast.FrameOffset)
                {
                    if (index == ast.Index.Count - 1 && st.Par.CodecId == CodecId.Mpeg4 && !IsMpeg4Key(pkt.Data)) ast.Index[index].Flags &= ~IndexFlags.Keyframe;
                    if ((ast.Index[index].Flags & IndexFlags.Keyframe) != 0) pkt.Flags |= PacketFlags.Key;
                }
            }
            else pkt.Flags |= PacketFlags.Key;
            ast.FrameOffset += ast.GetDuration(pkt.Size);
            ast.Remaining -= pkt.Size;
            if (ast.Remaining == 0)
            {
                _streamIndex = -1;
                ast.PacketSize = 0;
            }
            if (!_nonInterleaved && pkt.Position >= 0 && ast.SeekPos > pkt.Position)
            {
                pkt.Unref();
                continue;
            }
            ast.SeekPos = 0;
            if (!_nonInterleaved && ast.Index.Count > 1 && _indexLoaded > 1)
            {
                long dts = MathUtil.RescaleQ(pkt.Dts, st.TimeBase, Rational.TimeBaseQ);
                if (_dtsMax < dts) _dtsMax = dts;
                else if ((ulong)(_dtsMax - dts) > 2 * FFConst.TimeBase)
                {
                    _nonInterleaved = true;
                    Log.Write(LogLevel.Info, "Switching to NI mode, due to poor interleaving");
                }
            }
            return true;
        }
    }

    /// <summary>Whether the first VOP start code in the first 256 bytes is an I-VOP (true when there is none).</summary>
    private static bool IsMpeg4Key(ReadOnlySpan<byte> d)
    {
        d = d[..Math.Min(d.Length, 256)];
        int i = d.IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xB6]);
        return i < 0 || i + 4 >= d.Length || (d[i + 4] & 0xC0) == 0;
    }

    public override bool Seek(int streamIndex, long timestamp, SeekFlags flags)
    {
        if (_indexLoaded == 0)
        {
            LoadIndex();
            _indexLoaded |= 1;
        }
        if (_dv is not null) return SeekDv(timestamp, flags);
        var st = Streams[streamIndex];
        var ast = _ast[streamIndex];
        timestamp *= Math.Max(ast.SampleSize, 1);
        int index = ast.Index.Search(timestamp, flags);
        if (index < 0) return false;
        long posMin = ast.Index[index].Pos;
        timestamp = ast.Index[index].Timestamp / Math.Max(ast.SampleSize, 1);

        int Find(int i)
        {
            var (s2, a2) = (Streams[i], _ast[i]);
            var f = flags | SeekFlags.Backward | (s2.Par.CodecType != MediaType.Video ? SeekFlags.Any : 0);
            return Math.Max(0, a2.Index.Search(MathUtil.RescaleQ(timestamp, st.TimeBase, s2.TimeBase) * Math.Max(a2.SampleSize, 1), f));
        }
        for (int i = 0; i < Streams.Count; i++)
        {
            var a2 = _ast[i];
            a2.PacketSize = a2.Remaining = 0;
            if (a2.Sub is { } sub)
            {
                long ts = MathUtil.RescaleQ(timestamp, st.TimeBase, Streams[i].TimeBase);
                a2.SubPacket!.Unref();
                a2.HasSubPacket = false;
                if (sub.SeekFile(0, long.MinValue, ts, ts, 0) || sub.SeekFile(0, ts, ts, long.MaxValue, 0)) ReadSubtitle(a2);
                continue;
            }
            if (a2.Index.Count == 0) continue;
            a2.SeekPos = a2.Index[Find(i)].Pos;
            posMin = Math.Min(posMin, a2.SeekPos);
        }
        for (int i = 0; i < Streams.Count; i++)
        {
            var a2 = _ast[i];
            if (a2.Sub is not null || a2.Index.Count == 0) continue;
            int k = Find(i);
            while (!_nonInterleaved && k > 0 && a2.Index[k - 1].Pos >= posMin) k--;
            a2.FrameOffset = a2.Index[k].Timestamp;
        }
        if (!TrySeek(posMin)) return false;
        _streamIndex = -1;
        _dtsMax = int.MinValue;
        return true;
    }

    /// <summary>The index of a DV type 1 file has the times of the AVI header.</summary>
    private bool SeekDv(long timestamp, SeekFlags flags)
    {
        var (video, ast) = (_dv!.Video.TimeBase, _ast[0]);
        var avi = new Rational((int)ast.Scale, (int)ast.Rate);
        int index = ast.Index.Search(MathUtil.RescaleQ(timestamp, video, avi), flags);
        if (index < 0 || !TrySeek(ast.Index[index].Pos)) return false;
        _dv.Reset(MathUtil.RescaleQ(ast.Index[index].Timestamp, avi, video));
        _streamIndex = -1;
        return true;
    }

    /// <summary>avi_extract_stream_metadata: EXIF tags of a camera.</summary>
    private static void ReadStreamMetadata(MediaStream st)
    {
        var d = st.Par.ExtraData;
        if (d.Length < 8 || d.AsSpan().StartsWith("AVIF"u8) && !Codec.Images.Exif.ReadTags(d.AsSpan(8), st.Metadata)) Log.Warn("could not decoding EXIF data in stream header.");
    }
}
