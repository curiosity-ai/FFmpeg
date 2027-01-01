// Port of libavformat/nutdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Mov;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Nut;

public sealed class NutDemuxer : Demuxer
{
    private readonly FrameCode[] _codes = new FrameCode[256];
    private readonly byte[][] _headers = new byte[128][];
    private NutStream[] _st = [];
    private Rational[] _timeBases = [];
    private readonly Syncpoints _sync = new();
    private ulong _nextStartCode;
    private uint _maxDistance;
    private long _lastSync, _lastResync;
    private int _headerCount, _flags;
    private uint _crc;

    public override DemuxerFlags Flags => DemuxerFlags.SeekToPts;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        ReadOnlySpan<byte> code = [0x4E, 0x4D, 0x7A, 0x56, 0x1F, 0x5F, 0x04, 0xAD];
        int i = d.IndexOf(code);
        return i >= 0 && i < d.Length - 8 ? 100 : 0;
    }

    // ---------------------------------------------------------------- reading with a running checksum

    private byte R8()
    {
        byte b = IO.ReadByte();
        if (!IO.Eof) _crc = Crc.Crc32Ieee.Update(_crc, [b]);
        return b;
    }

    private void RBytes(Span<byte> dst) => _crc = Crc.Crc32Ieee.Update(_crc, dst[..IO.ReadExact(dst)]);

    private ulong V()
    {
        ulong v = 0;
        byte b;
        do
        {
            b = R8();
            v = (v << 7) + (ulong)(b & 127);
        }
        while ((b & 128) != 0);
        return v;
    }

    private long S()
    {
        long v = unchecked((long)V() + 1);
        return (v & 1) != 0 ? -(v >> 1) : v >> 1;
    }

    private static SharpFFException Bad(string what) => SharpFFException.InvalidData($"NUT: invalid {what}");

    /// <summary>GET_V: a value with a limit (inclusive).</summary>
    private int V(ulong min, ulong max, string name) => V() is var v && v >= min && v <= max ? (int)v : throw Bad(name);

    /// <summary>get_str; false when it was cut off or the file ended.</summary>
    private bool Str(int max, out string s)
    {
        s = "";
        uint len = (uint)V();
        Span<byte> b = stackalloc byte[max];
        b.Clear();
        if (len > 0) RBytes(b[..(int)Math.Min(len, max)]);
        for (; len > max; len--)
        {
            R8();
            if (IO.Eof) len = (uint)max + 1;
        }
        if (IO.Eof || len == max) return false;
        s = RiffReader.CString(b[..(int)len]);
        return true;
    }

    /// <summary>get_packetheader: the size, or -1.</summary>
    private long PacketHeader(ulong startCode)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, startCode);
        _crc = Crc.Crc32Ieee.Update(0, b);
        long size = (long)V();
        if (size > 4096)
        {
            for (int i = 0; i < 4; i++) R8();
            if (_crc != 0) return -1;
        }
        _crc = 0;
        return size;
    }

    /// <summary>skip_reserved, then the checksum of the packet.</summary>
    private bool Finish(long end)
    {
        long left = end - IO.Position;
        if (left < 0)
        {
            IO.Seek(Math.Max(end, 0));
            return false;
        }
        while (left-- > 0)
        {
            if (IO.Eof) return false;
            R8();
        }
        return _crc == 0;
    }

    private static bool IsStartCode(ulong s) => s is Nut.Main or Nut.Stream or Nut.Sync or Nut.Info or Nut.Index;

    private ulong FindAnyStartCode(long pos)
    {
        ulong state = 0;
        if (pos >= 0) IO.Seek(pos);
        while (!IO.Eof)
        {
            byte c = IO.ReadByte();
            if (IO.Eof) break;
            state = state << 8 | c;
            if (state >> 56 == 'N' && IsStartCode(state)) return state;
        }
        return 0;
    }

    private long FindStartCode(ulong code, long pos)
    {
        while (true)
        {
            ulong c = FindAnyStartCode(pos);
            if (c == code) return IO.Position - 8;
            if (c == 0) return -1;
            pos = -1;
        }
    }

    // ---------------------------------------------------------------- headers

    private void ReadMainHeader()
    {
        long length = PacketHeader(Nut.Main);
        if (length < 0) throw Bad("main header");
        long end = length + IO.Position;
        long version = (long)V();
        if (version is < 2 or > 4) throw SharpFFException.NotSupported($"NUT version {version} not supported");
        if (version > 3) V(); // minor version
        int streams = V(1, 1000, "stream_count");
        _maxDistance = Math.Min((uint)V(), 65536);
        int tbs = V(1, (ulong)Math.Max(0, length / 2 - 1), "time_base_count");
        var timeBases = new List<Rational>();
        for (int i = 0; i < tbs; i++)
        {
            int num = V(1, int.MaxValue, "time base"), den = V(1, int.MaxValue, "time base");
            if (MathUtil.Gcd(num, den) != 1) throw Bad("time base (not in lowest terms)");
            timeBases.Add(new(num, den));
        }
        int pts = 0, mul = 1, stream = 0, headIdx = 0;
        for (int i = 0; i < 256;)
        {
            int flags = (int)V(), fields = (int)V();
            if (fields < 0) throw Bad("field count");
            if (fields > 0) pts = (int)S();
            if (fields > 1) mul = (int)V();
            if (fields > 2) stream = (int)V();
            int size = fields > 3 ? (int)V() : 0, res = fields > 4 ? (int)V() : 0, count = fields > 5 ? (int)V() : mul - size;
            if (fields > 6) S();
            if (fields > 7) headIdx = (int)V();
            for (; fields > 8; fields--)
            {
                if (IO.Eof) throw Bad("reserved fields");
                V();
            }
            if (count <= 0 || count > 256 - (i <= 'N' ? 1 : 0) - i) throw Bad($"count {count}");
            if ((uint)stream >= streams) throw Bad("stream number");
            if (size < 0 || size > int.MaxValue - count) throw Bad("size");
            for (int j = 0; j < count; j++, i++)
            {
                if (i == 'N')
                {
                    _codes[i].Flags = Nut.Invalid;
                    j--;
                    continue;
                }
                _codes[i] = new() { Flags = (ushort)flags, PtsDelta = (short)pts, StreamId = stream, SizeMul = (ushort)mul, SizeLsb = (ushort)(size + j), ReservedCount = (byte)res, HeaderIdx = (byte)headIdx };
            }
        }
        _headers[0] = [];
        _headerCount = 0;
        if (end > IO.Position + 4)
        {
            int rem = 1024;
            _headerCount = V(0, 127, "header_count") + 1;
            for (int i = 1; i < _headerCount; i++)
            {
                int len = V(1, 255, "header_len");
                if (rem < len) throw Bad($"elision header {i}");
                rem -= len;
                RBytes(_headers[i] = new byte[len]);
            }
        }
        if (version > 3 && end > IO.Position + 4) _flags = (int)V();
        if (!Finish(end)) throw Bad("main header checksum");
        _timeBases = [.. timeBases];
        _st = new NutStream[streams];
        for (int i = 0; i < streams; i++)
        {
            _st[i] = new();
            NewStream();
        }
    }

    private void ReadStreamHeader()
    {
        long end = PacketHeader(Nut.Stream) + IO.Position;
        ulong id = V();
        if (id >= (ulong)Streams.Count || _st[(int)id].HasTimeBase) throw Bad("stream_id");
        var (st, s) = (Streams[(int)id], _st[(int)id]);
        var par = st.Par;
        int cls = (int)V();
        uint tag = (int)V() switch { 2 => IO2(), 4 => (uint)(R8() | R8() << 8 | R8() << 16 | R8() << 24), _ => uint.MaxValue };
        par.CodecTag = tag;
        (par.CodecType, par.CodecId) = cls switch
        {
            0 => (MediaType.Video, RiffTags.GetId([NutTables.Video, RiffTags.Video, IsomTables.VideoTags], tag)),
            1 => (MediaType.Audio, RiffTags.GetId([NutTables.Audio, RiffTags.Audio, NutTables.AudioExtra], tag)),
            2 => (MediaType.Subtitle, RiffTags.GetId(NutTables.Subtitle, tag)),
            3 => (MediaType.Data, RiffTags.GetId(NutTables.Data, tag)),
            _ => throw SharpFFException.NotSupported($"unknown stream class ({cls})"),
        };
        s.TimeBaseId = V(0, (ulong)_timeBases.Length - 1, "time_base_id");
        s.MsbPtsShift = V(0, 15, "msb_pts_shift");
        s.MaxPtsDistance = (int)V();
        par.VideoDelay = V(0, 999, "decode_delay");
        V(); // stream flags
        int extra = V(0, (1 << 30) - 1, "extradata_size");
        if (extra > 0)
        {
            if (IO.Remaining(extra) < extra) throw Bad("extradata size");
            var e = new byte[extra];
            RBytes(e);
            par.ExtraData = e;
        }
        try
        {
            if (par.CodecType == MediaType.Video)
            {
                par.Width = V(1, ulong.MaxValue, "width");
                par.Height = V(1, ulong.MaxValue, "height");
                st.SampleAspectRatio = new((int)V(), (int)V());
                if (st.SampleAspectRatio.Num == 0 != (st.SampleAspectRatio.Den == 0)) throw Bad("aspect ratio");
                V(); // csp type
            }
            else if (par.CodecType == MediaType.Audio)
            {
                par.SampleRate = V(1, ulong.MaxValue, "samplerate");
                V(); // samplerate den
                par.ChannelLayout = ChannelLayout.Unspecified(V(1, ulong.MaxValue, "channels"));
            }
            if (!Finish(end)) throw Bad($"stream header {id} checksum");
        }
        catch (SharpFFException)
        {
            par.ExtraData = [];
            throw;
        }
        s.TimeBase = _timeBases[s.TimeBaseId];
        s.HasTimeBase = true;
        st.SetTimeBase(s.TimeBase.Num, s.TimeBase.Den, 63);
    }

    private uint IO2() => (uint)(R8() | R8() << 8);

    private static Rational ParseRate(string s, Rational old)
    {
        int slash = s.IndexOf('/');
        if (!int.TryParse(slash < 0 ? s : s[..slash], out int num)) return old;
        return new(num, slash >= 0 && int.TryParse(s[(slash + 1)..], out int den) ? den : old.Den);
    }

    /// <summary>decode_info_header.</summary>
    private bool ReadInfo()
    {
        long end = PacketHeader(Nut.Info) + IO.Position;
        ulong plus1 = V();
        if (plus1 > (ulong)Streams.Count) return false;
        long chapterId = S();
        ulong start = V(), len = V();
        uint count = (uint)V();
        Dictionary<string, string>? metadata;
        MediaStream? st = null;
        if (chapterId != 0 && plus1 == 0)
        {
            long s = (long)(start / (ulong)_timeBases.Length);
            if (NewChapter(chapterId, _timeBases[(int)(start % (ulong)_timeBases.Length)], s, unchecked(s + (long)len), null) is not { } ch) return false;
            metadata = ch.Metadata;
        }
        else if (plus1 != 0) metadata = (st = Streams[(int)plus1 - 1]).Metadata;
        else metadata = Metadata;
        for (uint i = 0; i < count; i++)
        {
            if (!Str(256, out string name)) return false;
            long value = S();
            string type = "", text = "";
            bool ok = true;
            if (value == -1) (type, ok) = ("UTF-8", Str(1024, out text));
            else if (value == -2)
            {
                if (!Str(256, out type)) return false;
                ok = Str(1024, out text);
            }
            else if (value == -3) S();
            else if (value == -4) V();
            else if (value < -4) S();
            if (!ok) return false;
            if (type != "UTF-8") continue;
            if (chapterId == 0 && name == "Disposition")
            {
                foreach (var (n, flag) in Nut.Dispositions)
                    if (n == text) foreach (var o in Streams) if (plus1 == 0 || o.Index == (int)plus1 - 1) o.Disposition |= flag;
            }
            else if (st is not null && name == "r_frame_rate")
            {
                var r = ParseRate(text, st.RealFrameRate);
                st.RealFrameRate = r.Num >= 1000L * r.Den || r.Num < 0 || r.Den < 0 ? new(0, 0) : r;
            }
            else if (!name.Equals("Uses", StringComparison.OrdinalIgnoreCase) && !name.Equals("Depends", StringComparison.OrdinalIgnoreCase) && !name.Equals("Replaces", StringComparison.OrdinalIgnoreCase))
                Meta.Set(metadata, name, text);
        }
        return Finish(end);
    }

    /// <summary>decode_syncpoint.</summary>
    private bool ReadSyncpoint(out long ts, out long backPtr)
    {
        ts = 0;
        _lastSync = IO.Position - 8;
        long end = PacketHeader(Nut.Sync) + IO.Position;
        ulong t = V();
        backPtr = unchecked(_lastSync - 16 * (long)V());
        if (backPtr < 0) return false;
        ulong n = (ulong)_timeBases.Length;
        NutStream.Reset(_st, _timeBases[(int)(t % n)], (long)(t / n));
        if ((_flags & Nut.Broadcast) != 0) t = V();
        if (!Finish(end)) return false;
        var tb = _timeBases[(int)(t % n)];
        ts = (long)(t / n * (tb.Num / (double)tb.Den) * 1000000);
        _sync.Add(_lastSync, backPtr, ts);
        return true;
    }

    /// <summary>find_and_decode_index; errors only mean that there is no index.</summary>
    private void ReadIndex()
    {
        long size = IO.Length;
        if (size <= 0) return;
        if (size >= 12) IO.Seek(size - 12);
        long back = (long)IO.ReadU64BE();
        if (back >= 0 && back <= size) IO.Seek(size - back);
        if (IO.ReadU64BE() != Nut.Index)
        {
            if (Duration <= 0) Duration = FindLastTimestamp(-1, out long d, out _) ? d : 0;
            return;
        }
        long end = PacketHeader(Nut.Index) + IO.Position;
        ulong max = V();
        Duration = MathUtil.RescaleQ((long)(max / (ulong)_timeBases.Length), _timeBases[(int)(max % (ulong)_timeBases.Length)], Rational.TimeBaseQ);
        ulong c = V();
        if (c is 0 or >= int.MaxValue / 8 || c > (ulong)size) return;
        int count = (int)c;
        var points = new long[count];
        for (int i = 0; i < count; i++)
        {
            points[i] = (long)V();
            if (points[i] <= 0) return;
            if (i > 0) points[i] += points[i - 1];
        }
        var key = new bool[count + 1];
        foreach (var st in Streams)
        {
            long last = -1;
            for (int j = 0; j < count;)
            {
                ulong x = V();
                int n = j;
                bool run = (x & 1) != 0;
                x >>= 1;
                if (run)
                {
                    bool flag = (x & 1) != 0;
                    x >>= 1;
                    if (x >= (ulong)(count + 1 - n)) return;
                    key.AsSpan(n, (int)x).Fill(flag);
                    n += (int)x;
                    key[n++] = !flag;
                }
                else
                {
                    if (x <= 1) return;
                    for (; x != 1; x >>= 1)
                    {
                        if (n >= count + 1) return;
                        key[n++] = (x & 1) != 0;
                    }
                }
                if (key[0]) return;
                for (; j < n && j < count; j++)
                {
                    if (!key[j]) continue;
                    ulong a = V(), b = 0;
                    if (a == 0) (a, b) = (V(), V());
                    AddIndexEntry(st, 16 * points[j - 1], unchecked(last + (long)a), 0, 0, IndexFlags.Keyframe);
                    last = unchecked(last + (long)(a + b));
                }
            }
        }
        Finish(end);
    }

    public override void ReadHeader()
    {
        long pos = 0;
        while (true)
        {
            pos = FindStartCode(Nut.Main, pos) + 1;
            if (pos < 1) throw Bad("file: no main startcode found");
            try
            {
                ReadMainHeader();
                break;
            }
            catch (SharpFFException) { } // the next one may be good
        }
        pos = 0;
        for (int n = 0; n < Streams.Count;)
        {
            pos = FindStartCode(Nut.Stream, pos) + 1;
            if (pos < 1) throw Bad("file: not all stream headers found");
            try
            {
                ReadStreamHeader();
                n++;
            }
            catch (SharpFFException e) { Log.Error(e.Message); }
        }
        pos = 0;
        while (true)
        {
            ulong c = FindAnyStartCode(pos);
            pos = IO.Position;
            if (c == 0) throw Bad("file: EOF before video frames");
            if (c == Nut.Sync) break;
            if (c == Nut.Info) ReadInfo();
        }
        _nextStartCode = Nut.Sync;
        DataOffset = pos - 8;
        if (IO.CanSeek)
        {
            ReadIndex();
            IO.Seek(pos);
        }
        Nut.Convert(Metadata, Streams, Chapters, false);
    }

    // ---------------------------------------------------------------- frames

    /// <summary>read_sm_data.</summary>
    private bool ReadSideData(Packet pkt, long maxPos)
    {
        int count = (int)V(), skipStart = 0, skipEnd = 0, rate = 0, width = 0, height = 0;
        for (int i = 0; i < count; i++)
        {
            if (IO.Position >= maxPos || !Str(256, out string name)) return false;
            int value = (int)S();
            if (value == -1)
            {
                if (!Str(256, out _)) return false;
            }
            else if (value == -2)
            {
                if (!Str(256, out _)) return false;
                long len = (long)V();
                if (len < 0 || len >= maxPos - IO.Position || IO.Remaining(len) < len) return false;
                int type = -1, head = 0;
                long id = 0;
                if (name == "Palette") type = PacketSideDataType.Palette;
                else if (name == "Extradata") type = PacketSideDataType.NewExtradata;
                else if (name.StartsWith("CodecSpecificSide", StringComparison.Ordinal) && ParseLeadingLong(name.AsSpan(17), out id)) (type, head) = (PacketSideDataType.MatroskaBlockadditional, 8);
                else if (name == "ChannelLayout" && len == 8) continue;
                if (type < 0)
                {
                    IO.Skip(len);
                    continue;
                }
                var d = new byte[len + head];
                if (head > 0) BinaryPrimitives.WriteInt64BigEndian(d, id);
                IO.ReadExact(d.AsSpan(head));
                pkt.SetSideData(type, d);
            }
            else if (value == -3) S();
            else if (value == -4) V();
            else if (value < -4) S();
            else if (name == "SkipStart") skipStart = value;
            else if (name == "SkipEnd") skipEnd = value;
            else if (name == "SampleRate") rate = value;
            else if (name == "Width") width = value;
            else if (name == "Height") height = value;
        }
        if (rate != 0 || width != 0 || height != 0)
        {
            var d = new byte[16];
            int n = 4;
            BinaryPrimitives.WriteInt32LittleEndian(d, (rate != 0 ? 4 : 0) + ((width | height) != 0 ? 8 : 0));
            if (rate != 0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(n), rate);
                n += 4;
            }
            if (width != 0 || height != 0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(n), width);
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(n + 4), height);
            }
            pkt.SetSideData(PacketSideDataType.ParamChange, d);
        }
        if (skipStart != 0 || skipEnd != 0)
        {
            var d = new byte[10];
            BinaryPrimitives.WriteInt32LittleEndian(d, skipStart);
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), skipEnd);
            pkt.SetSideData(PacketSideDataType.SkipSamples, d);
        }
        return IO.Position < maxPos;
    }

    private static bool ParseLeadingLong(ReadOnlySpan<char> s, out long v)
    {
        s = s.TrimStart();
        int n = s.Length > 0 && s[0] is '-' or '+' ? 1 : 0;
        while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
        return long.TryParse(s[..n], out v);
    }

    /// <summary>decode_frame_header: the size of the frame, or -1.</summary>
    private int ReadFrameHeader(int code, out long pts, out int stream, out int header)
    {
        ref readonly var fc = ref _codes[code];
        pts = 0;
        (stream, header) = (fc.StreamId, fc.HeaderIdx);
        if ((_flags & Nut.Pipe) == 0 && IO.Position > _lastSync + _maxDistance) return -1;
        int flags = fc.Flags, size = fc.SizeLsb;
        if ((flags & Nut.Invalid) != 0) return -1;
        if ((flags & Nut.Coded) != 0) flags ^= (int)V();
        if ((flags & Nut.StreamId) != 0)
        {
            ulong id = V();
            if (id >= (ulong)_st.Length) return -1;
            stream = (int)id;
        }
        var s = _st[stream];
        if ((flags & Nut.CodedPts) != 0)
        {
            long coded = (long)V();
            pts = coded < 1L << s.MsbPtsShift ? s.Lsb2Full(coded) : coded - (1L << s.MsbPtsShift);
        }
        else pts = s.LastPts + fc.PtsDelta;
        if ((flags & Nut.SizeMsb) != 0) size = unchecked(size + (int)(fc.SizeMul * V()));
        if ((flags & Nut.MatchTime) != 0) S();
        if ((flags & Nut.HeaderIdx) != 0) header = (byte)V();
        int reserved = (flags & Nut.Reserved) != 0 ? (byte)V() : fc.ReservedCount;
        for (int i = 0; i < reserved; i++)
        {
            if (IO.Eof) return -1;
            V();
        }
        if (header >= _headerCount) return -1;
        if (size > 4096) header = 0;
        size -= _headers[header].Length;
        if ((flags & Nut.Checksum) != 0) IO.ReadU32BE();
        else if ((_flags & Nut.Pipe) == 0 && (uint)size > 2 * _maxDistance || Math.Abs(unchecked(s.LastPts - pts)) > s.MaxPtsDistance) return -1;
        s.LastPts = pts;
        s.LastFlags = flags;
        return size;
    }

    private enum Result { Packet, Skipped, Damaged }

    private Result ReadFrame(Packet pkt, int code)
    {
        int size = ReadFrameHeader(code, out long pts, out int stream, out int header);
        if (size < 0) return Result.Damaged;
        var s = _st[stream];
        if ((s.LastFlags & Nut.Key) != 0) s.SkipUntilKeyFrame = false;
        int discard = Streams[stream].DiscardLevel;
        long last = Streams[stream].State.LastIpPts;
        if (Streams[stream].Discard || s.SkipUntilKeyFrame || discard >= 32 && (s.LastFlags & Nut.Key) == 0 || discard >= 16 && last != FFConst.NoPts && last > pts)
        {
            IO.Skip(size);
            return Result.Skipped;
        }
        var head = _headers[header];
        long pos = IO.Position;
        if ((s.LastFlags & Nut.SmData) != 0)
        {
            if (!ReadSideData(pkt, pos + size) || !ReadSideData(pkt, pos + size))
            {
                pkt.Unref();
                return Result.Damaged;
            }
            size -= (int)(IO.Position - pos);
        }
        int left = (int)Math.Min(size, IO.Remaining(size));
        var d = pkt.Alloc(head.Length + Math.Max(left, 0));
        head.CopyTo(d);
        int got = IO.ReadExact(d[head.Length..]);
        if (got <= 0 && size > 0)
        {
            pkt.Unref();
            return Result.Damaged;
        }
        pkt.Position = pos;
        pkt.StreamIndex = stream;
        if ((s.LastFlags & Nut.Key) != 0) pkt.Flags |= PacketFlags.Key;
        pkt.Pts = pts;
        return Result.Packet;
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            int code = 0;
            ulong tmp = _nextStartCode;
            _nextStartCode = 0;
            if (tmp == 0)
            {
                code = IO.ReadByte();
                if (IO.Eof) return false;
                if (code == 'N')
                {
                    tmp = 'N';
                    for (int i = 1; i < 8; i++) tmp = tmp << 8 | IO.ReadByte();
                }
            }
            switch (tmp)
            {
                case Nut.Main or Nut.Stream or Nut.Index:
                {
                    int skip = (int)PacketHeader(tmp);
                    if (IO.Position + skip >= 0) IO.Skip(skip);
                    continue;
                }
                case Nut.Info:
                    if (ReadInfo()) continue;
                    break;
                case Nut.Sync or 0:
                    if (tmp != 0)
                    {
                        if (!ReadSyncpoint(out _, out _)) break;
                        code = IO.ReadByte();
                    }
                    var r = ReadFrame(pkt, code);
                    if (r == Result.Packet) return true;
                    if (r == Result.Skipped) continue;
                    break;
            }
            // resynchronize
            tmp = FindAnyStartCode(Math.Max(_lastSync, _lastResync) + 1);
            _lastResync = IO.Position;
            if (tmp == 0) throw Bad("data until the end of the file");
            _nextStartCode = tmp;
        }
    }

    /// <summary>nut_read_timestamp: stream -1 gives the time and -2 the back pointer of the next syncpoint.</summary>
    protected override long ReadTimestamp(int streamIndex, ref long pos, long limit)
    {
        long p = pos, ts, back;
        do
        {
            p = FindStartCode(Nut.Sync, p) + 1;
            if (p < 1) return FFConst.NoPts;
        }
        while (!ReadSyncpoint(out ts, out back));
        pos = p - 1;
        return streamIndex == -2 ? back : ts;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if ((_flags & Nut.Pipe) != 0) return false;
        var st = Streams[streamIndex];
        long pos2;
        if (st.PacketIndex.Count > 0)
        {
            int i = st.PacketIndex.Search(ts, flags);
            if (i < 0) i = st.PacketIndex.Search(ts, flags ^ SeekFlags.Backward);
            if (i < 0) return false;
            pos2 = st.PacketIndex[i].Pos;
        }
        else
        {
            var none = new Syncpoints.Point { Ts = FFConst.NoPts, BackPtr = FFConst.NoPts };
            var (a, b) = (none, none);
            long target = (long)(ts * (st.TimeBase.Num / (double)st.TimeBase.Den) * 1000000);
            _sync.Find(target, true, ref a, ref b);
            long pos = GenSearch(-1, target, a.Pos, b.Pos, b.Pos, a.Ts, b.Ts, SeekFlags.Backward, out _);
            if (pos < 0) return false;
            if ((flags & SeekFlags.Backward) == 0)
            {
                b = none;
                _sync.Find(pos + 16, false, ref a, ref b);
                pos2 = GenSearch(-2, pos + 16, a.Pos, b.Pos, b.Pos, a.BackPtr, b.BackPtr, flags, out _);
                if (pos2 >= 0) pos = pos2;
            }
            if (_sync.Find(pos, false, ref a, ref b) is not { } sp) return false;
            pos2 = sp.BackPtr - 15;
        }
        long at = FindStartCode(Nut.Sync, pos2);
        if (at >= 0)
        {
            IO.Seek(at);
            _nextStartCode = 0;
        }
        _lastSync = at;
        foreach (var s in _st) s.SkipUntilKeyFrame = true;
        _lastResync = 0;
        return true;
    }
}
