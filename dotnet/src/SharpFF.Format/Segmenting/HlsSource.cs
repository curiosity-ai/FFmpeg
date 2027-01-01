// Port of the segment reading part of libavformat/hls.c (LGPL-2.1-or-later).
using System.Buffers;
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

internal sealed partial class HlsDemuxer
{
    private static long Now => Environment.TickCount64 * 1000;

    /// <summary>struct playlist: a list of segments, and the demuxer that reads them as one stream.</summary>
    private sealed class Playlist(HlsDemuxer owner, string url) : Stream
    {
        private const int MaxInitSection = 1 << 20;
        public readonly string Url = url;
        public readonly List<Rendition> Renditions = [];
        public List<Segment> Segments = [];
        public Variant? LastVariant;
        public RenditionGroup? LastGroup;
        public PlaylistType Type;
        public bool Finished, HasTimeOffset, IsSubtitle, Needed, Broken, HasNoHeader;
        public long TargetDuration, StartSeq, TimeOffset, LoadTime, CurSeq, FirstReadSeq = -1;
        public int Index;

        public Demuxer? Inner;
        public DemuxerInfo? Format;
        public readonly Packet Pkt = new();
        /// <summary>Pkt is the next packet of this playlist.</summary>
        public bool HasPacket;
        public readonly List<MediaStream> Outer = [];
        public long TsOffset = NoPts, SeekTimestamp = NoPts;
        public SeekFlags SeekFlags;
        public int SeekStream;

        /// <summary>is_id3_timestamped: -1 unknown.</summary>
        public int IdTimestamped = -1;
        public long IdTimestamp = NoPts, IdOffset;
        public Id3.Extra? DeferredExtra;
        public readonly Dictionary<string, string> IdMetadata = [];
        private bool _idFound;

        // cues of the last and the current WebVTT segment, to drop those that are repeated
        public List<Packet> PrevCues = [], CurCues = [];
        public int PrevCuePos;
        public bool Unanchored;
        public ulong CueDiscontinuity;
        public long LastCuePts = NoPts;

        private readonly List<Segment> _initSections = [];
        private Segment? _curInit;
        private byte[] _init = [];
        private int _initRead, _holdCount;
        private long _lastSeq, _segPos;
        private Stream? _input;
        private string _keyUrl = "";
        private byte[] _key = [];
        /// <summary>The key of the segment that was opened last.</summary>
        public byte[] Key => _key;
        public HlsAudioSetup? AudioSetup;

        public long TotalDuration
        {
            get
            {
                long d = 0;
                foreach (var s in Segments) d += s.Duration;
                return d;
            }
        }

        public Segment InitSection(Segment s)
        {
            foreach (var x in _initSections)
                if (x.Url == s.Url && x.Offset == s.Offset && x.Size == s.Size && x.KeyType == s.KeyType && x.Key == s.Key && (s.KeyType != KeyType.Aes128 || x.Iv.AsSpan().SequenceEqual(s.Iv))) return x;
            _initSections.Add(s);
            return s;
        }

        private Segment? At(long n) => (n -= StartSeq) >= 0 && n < Segments.Count ? Segments[(int)n] : null;
        public Segment? Current => At(CurSeq);
        private Segment? Next => At(CurSeq + 1);

        private static bool Continues(Segment? a, Segment? b) =>
            a is not null && b is not null && a.Size >= 0 && b.Size >= 0 && b.Offset == a.Offset + a.Size && a.KeyType == KeyType.None && b.KeyType == KeyType.None && b.Init == a.Init && a.Url == b.Url;

        // ----- files -----

        private Stream OpenInput(Segment seg)
        {
            if (seg.KeyType != KeyType.None && seg.Key != _keyUrl)
            {
                var key = new byte[16];
                using (var f = owner.OpenInput(seg.Key))
                    if (f.ReadAtLeast(key, 16, false) != 16) throw SharpFFException.InvalidData("Unable to read key file");
                (_key, _keyUrl) = (key, seg.Key);
            }
            var s = seg.KeyType != KeyType.Aes128 ? owner.OpenInput(seg.Url)
                : owner.OpenInput((seg.Url.Contains("://") ? "crypto+" : "crypto:") + seg.Url, new() { ["key"] = Convert.ToHexString(_key), ["iv"] = Convert.ToHexString(seg.Iv) });
            if (seg.Offset == 0 || UrlProtocols.Seek(s, seg.Offset)) return s;
            s.Dispose();
            throw new SharpFFException(ErrorCode.IO, $"Unable to seek to offset {seg.Offset} of HLS segment '{seg.Url}'");
        }

        private int ReadInput(Segment seg, Span<byte> buf)
        {
            if (seg.Size >= 0) buf = buf[..(int)Math.Min(buf.Length, seg.Size - _segPos)];
            int n;
            try { n = buf.IsEmpty ? 0 : _input!.Read(buf); }
            catch (Exception e) when (e is IOException)
            {
                Log.Error($"{seg.Url}: {e.Message}");
                n = 0;
            }
            _segPos += n;
            return n;
        }

        private void CloseInput()
        {
            _input?.Dispose();
            _input = null;
        }

        /// <summary>update_init_section.</summary>
        private void UpdateInit(Segment seg)
        {
            if (seg.Init == _curInit) return;
            _curInit = null;
            if (seg.Init is not { } init) return;
            _input = OpenInput(init);
            _segPos = 0;
            if (init.Size < 0 && UrlProtocols.Size(_input) == 0) throw new SharpFFException(ErrorCode.EndOfFile, $"{init.Url}: End of file");
            using var ms = new MemoryStream();
            var b = new byte[4096];
            for (int n; ms.Length < MaxInitSection && (n = ReadInput(init, b)) > 0;) ms.Write(b, 0, n);
            CloseInput();
            (_init, _initRead, _curInit, IdTimestamped) = (ms.ToArray(), 0, init, 0);
        }

        /// <summary>playlist_needed. Programs are never discarded here.</summary>
        public bool IsNeeded()
        {
            if ((Inner is null || Outer.Count == 0) && !IsSubtitle) return true;
            return Outer.Exists(static s => !s.Discard);
        }

        private long ReloadInterval => Segments.Count > 0 ? Segments[^1].Duration : TargetDuration;
        public bool ReloadDue => Now - LoadTime >= ReloadInterval;

        /// <summary>reload_playlist; false at the end.</summary>
        private bool Reload()
        {
            if (!Needed) return false;
            if (_input is not null) return true;
            Needed = IsNeeded();
            if (!Needed) return false;
            long interval = ReloadInterval;
            for (int count = 1; ; count++)
            {
                if (count > owner._maxReload) return false;
                if (!Finished && Now - LoadTime >= interval)
                {
                    try { owner.ParsePlaylist(Url, this, null); }
                    catch (Exception e) when (e is IOException or SharpFFException)
                    {
                        Log.Warn($"Failed to reload playlist {Index}");
                        return false;
                    }
                    interval = TargetDuration / 2;
                }
                if (CurSeq < StartSeq) CurSeq = StartSeq;
                if (CurSeq > _lastSeq) (_lastSeq, _holdCount) = (CurSeq, 0);
                else if (_lastSeq == CurSeq && ++_holdCount >= owner._maxHold) return false;
                if (CurSeq < StartSeq + Segments.Count) return true;
                if (Finished || IsSubtitle) return false;
                while (Now - LoadTime < interval) Thread.Sleep(100);
            }
        }

        /// <summary>Encrypted external audio: reads the tags at the start for the audio setup information, then starts again.</summary>
        public void ReadAudioSetup()
        {
            const int MaxTagData = 138;
            var b = ArrayPool<byte>.Shared.Rent(32768);
            for (int n, have = 0; have < MaxTagData && (n = Read(b.AsSpan(0, 32768))) > 0;) have += n;
            ArrayPool<byte>.Shared.Return(b);
            CloseInput();
            _curInit = null;
            Rewind();
        }

        /// <summary>Why reading stopped, if it was not the end.</summary>
        public SharpFFException? Failure;
        private bool _ended;

        /// <summary>eof_reached = 0: after the end nothing is read or loaded again, except when the reader starts anew.</summary>
        public void Rewind() => (_ended, Failure) = (false, null);

        // ----- read_data_continuous -----

        public override int Read(Span<byte> buf)
        {
            if (IsSubtitle) return ReadSubtitle(buf);
            if (_ended) return 0;
            int n = ReadContinuous(buf);
            _ended = n <= 0;
            return n;
        }

        private int ReadContinuous(Span<byte> buf)
        {
            int retries = 0;
            bool opened = false;
            while (Reload() && Current is { } seg)
            {
                if (_input is null)
                {
                    try { UpdateInit(seg); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or SharpFFException { Code: not ErrorCode.NotSupported })
                    {
                        CloseInput();
                        Log.Warn($"Failed to open an initialization section in playlist {Index}: {e.Message}");
                        Failure = e as SharpFFException ?? new SharpFFException(ErrorCode.IO, e.Message, e);
                        return 0;
                    }
                    try { _input = OpenInput(seg); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or SharpFFException { Code: not ErrorCode.NotSupported })
                    {
                        Log.Warn($"Failed to open segment {CurSeq} of playlist {Index}: {e.Message}");
                        if (retries++ < owner._maxRetry) continue;
                        CurSeq++;
                        retries = 0;
                        continue;
                    }
                    (retries, opened, _segPos) = (0, true, 0);
                    if (FirstReadSeq < 0) FirstReadSeq = CurSeq;
                }
                if (_initRead < _init.Length)
                {
                    int c = Math.Min(_init.Length - _initRead, buf.Length);
                    _init.AsSpan(_initRead, c).CopyTo(buf);
                    _initRead += c;
                    return c;
                }
                int n = ReadInput(seg, buf);
                if (n > 0)
                {
                    // as in C a segment with nothing behind its tags ends the stream
                    return opened && IdTimestamped != 0 ? InterceptId3(seg, buf, n) : n;
                }
                if (Continues(seg, Next) && IsNeeded()) (_segPos, opened) = (0, true);
                else CloseInput();
                owner._curSeq = ++CurSeq;
            }
            return 0;
        }

        private int ReadSubtitle(Span<byte> buf)
        {
            if (!Needed || Current is not { } seg) return 0;
            if (_input is null)
            {
                _input = OpenInput(seg);
                _segPos = 0;
                if (FirstReadSeq < 0) FirstReadSeq = CurSeq;
            }
            return ReadInput(seg, buf);
        }

        /// <summary>intercept_id3: packed audio segments start with a tag that holds the timestamp.</summary>
        private int InterceptId3(Segment seg, Span<byte> buf, int n)
        {
            MemoryStream? tags = null;
            bool fill = false;
            while (true)
            {
                while (n < Id3.V2HeaderSize && buf.Length >= Id3.V2HeaderSize)
                {
                    int got = ReadInput(seg, buf[n..Id3.V2HeaderSize]);
                    if (got <= 0) break;
                    n += got;
                    fill = n == Id3.V2HeaderSize;
                }
                if (n < Id3.V2HeaderSize || !Id3.IsV2(buf)) break;
                int length = Id3.V2TagLength(buf), have = Math.Min(length, n);
                if (length > (seg.Size >= 0 ? seg.Size : 1 << 20))
                {
                    Log.Error($"Too large HLS ID3 tag ({length} bytes)");
                    break;
                }
                tags ??= new();
                tags.Write(buf[..have]);
                buf[have..n].CopyTo(buf);
                n -= have;
                var rest = new byte[length - have];
                int r = 0;
                for (int got; r < rest.Length && (got = ReadInput(seg, rest.AsSpan(r))) > 0;) r += got;
                tags.Write(rest, 0, r);
                if (r < rest.Length) break;
            }
            if (fill || n == 0) n += ReadInput(seg, buf[n..]);
            if (tags is not null) HandleId3(tags);
            if (IdTimestamped == -1) IdTimestamped = IdTimestamp != NoPts ? 1 : 0;
            return n;
        }

        private void HandleId3(MemoryStream tags)
        {
            tags.Position = 0;
            using var io = new IOReader(tags);
            var meta = new Dictionary<string, string>();
            var extra = Id3.ReadV2(io, meta);
            foreach (var (name, data) in extra.Private)
            {
                if (data.Length >= 8 && name.StartsWith("com.apple.streaming.audioDescription", StringComparison.OrdinalIgnoreCase)) AudioSetup = new(data);
                if (data.Length != 8 || !name.Equals("com.apple.streaming.transportStreamTimestamp", StringComparison.OrdinalIgnoreCase)) continue;
                long ts = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(data);
                if ((ts & ~((1L << 33) - 1)) == 0) (IdTimestamp, IdOffset) = (ts, 0);
                else Log.Error($"Invalid HLS ID3 audio timestamp {ts}");
            }
            if (_idFound) return;
            _idFound = true;
            foreach (var (k, v) in meta) Meta.Set(IdMetadata, k, v);
            DeferredExtra = extra;
        }

        /// <summary>reset_reading.</summary>
        public void Reset()
        {
            CloseInput();
            FirstReadSeq = -1;
            HasPacket = false;
            Pkt.Unref();
            Rewind();
            if (Inner is not null)
            {
                Inner.IO = new(this, 32768, true);
                Inner.FlushReader();
                foreach (var st in Inner.Streams) st.State.PtsWrapReference = NoPts;
            }
            if (IsSubtitle)
            {
                CloseSubtitle();
                ForgetCues();
            }
            _curInit = null;
        }

        /// <summary>The demuxer of one WebVTT segment is done.</summary>
        public void CloseSubtitle()
        {
            CloseInput();
            Inner?.Dispose();
            Inner = null;
        }

        public void ForgetCues()
        {
            foreach (var p in PrevCues) p.Dispose();
            foreach (var p in CurCues) p.Dispose();
            PrevCues.Clear();
            CurCues.Clear();
            (PrevCuePos, Unanchored, LastCuePts) = (0, false, NoPts);
        }

        public bool PrepareSubtitle() => Reload();
        public void ResetSequence() => _lastSeq = CurSeq;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!disposing) return;
            CloseInput();
            Inner?.Dispose();
            Inner = null;
            ForgetCues();
            Pkt.Dispose();
        }
    }
}
