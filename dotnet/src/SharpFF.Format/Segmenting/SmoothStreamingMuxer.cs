// Port of libavformat/smoothstreamingenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

internal sealed class SmoothStreamingMuxer : Muxer
{
    private sealed record Fragment(long Start, long Duration, int Number, long Position, long Size, string File, string InfoFile);

    /// <summary>ism_write and ism_seek: the output of the inner muxer. Changes of earlier fragments go to their files.</summary>
    private sealed class IsmStream : Stream
    {
        public readonly List<Fragment> Fragments = [];
        public Stream? Out;
        public long Tail, Start;
        private Stream? _old, _info;
        private long _pos;
        private bool _inOld;

        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => Tail;
        public override long Position { get => _pos; set => Seek(value, SeekOrigin.Begin); }
        public bool Rewriting => _inOld;

        public override void Write(ReadOnlySpan<byte> d)
        {
            if (_inOld)
            {
                _old!.Write(d);
                _info?.Write(d);
            }
            else Out?.Write(d);
            _pos += d.Length;
            Tail = Math.Max(Tail, _pos);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        private void CloseOld()
        {
            _old?.Dispose();
            _info?.Dispose();
            (_old, _info, _inOld) = (null, null, false);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (origin != SeekOrigin.Begin) throw new NotSupportedException();
            CloseOld();
            if (offset >= Start)
            {
                Out?.Seek(offset - Start, SeekOrigin.Begin);
                return _pos = offset;
            }
            var f = Fragments.FindLast(f => offset >= f.Position && offset < f.Position + f.Size) ?? throw new IOException("the fragment does not exist any more");
            _old = new FileStream(f.File, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            _old.Position = offset - f.Position;
            if (File.Exists(f.InfoFile))
            {
                _info = new FileStream(f.InfoFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                _info.Position = offset - f.Position;
            }
            _inOld = true;
            return _pos = offset;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            CloseOld();
            Out?.Dispose();
            Out = null;
            base.Dispose(disposing);
        }
    }

    private sealed class Output
    {
        public ChildMuxer Mux = null!;
        public readonly IsmStream IO = new();
        public string Dir = "", FourCc = "", Private = "(null)";
        public int PacketSize, AudioTag, Packets, Index;
        public long FirstDts = FFConst.NoPts;
    }

    private Output[] _out = [];
    private int _window, _extraWindow, _lookahead, _fragments;
    private long _minDuration;
    private bool _removeAtExit, _hasVideo, _hasAudio;

    public override bool TsNegative => false;

    public override void WriteHeader()
    {
        (_window, _extraWindow, _lookahead) = (Options.Int("window_size", 0, 0), Options.Int("extra_window_size", 5, 0), Options.Int("lookahead_count", 2, 0));
        (_minDuration, _removeAtExit) = (Options.Long("min_frag_duration", 5000000, 0), Options.Bool("remove_at_exit"));
        Directory.CreateDirectory(Url);
        _out = [.. Streams.Select(static _ => new Output())];
        for (int i = 0; i < _out.Length; i++)
        {
            var (o, s) = (_out[i], Streams[i]);
            o.Dir = Url + "/QualityLevels(" + (s.Par.BitRate == 0 ? $"Tmp_{i})" : s.Par.BitRate + ")");
            Directory.CreateDirectory(o.Dir);
            o.Mux = new(this, FormatRegistry.FindMuxer("ismv")!, "", new() { ["ism_lookahead"] = _lookahead.ToString(), ["movflags"] = "+frag_custom" });
            o.Mux.Mux.Metadata.Clear();
            var st = o.Mux.Mux.AddStream(s.Par.Clone(), s.TimeBase);
            st.SampleAspectRatio = s.SampleAspectRatio;
            o.Mux.SetOutput(new IOWriter(o.IO));
            o.Mux.WriteHeader();
            o.Mux.Mux.IO.Flush();
            s.SetTimeBase(st.TimeBase.Num, st.TimeBase.Den);
            if (st.Par.CodecType == MediaType.Video)
            {
                _hasVideo = true;
                o.FourCc = st.Par.CodecId switch { CodecId.H264 => "H264", CodecId.Vc1 => "WVC1", _ => throw SharpFFException.InvalidArgument("Unsupported video codec") };
            }
            else
            {
                _hasAudio = true;
                (o.FourCc, o.AudioTag) = st.Par.CodecId switch { CodecId.Aac => ("AACL", 0xff), CodecId.Wmapro => ("WMAP", 0x162), _ => throw SharpFFException.InvalidArgument("Unsupported audio codec") };
                o.PacketSize = st.Par.BlockAlign != 0 ? st.Par.BlockAlign : 4;
            }
            if (st.Par.ExtraData.Length > 0) o.Private = Convert.ToHexStringLower(st.Par.CodecId == CodecId.H264 ? AnnexB(st.Par.ExtraData) : st.Par.ExtraData);
        }
        if (!_hasVideo && _minDuration <= 0) throw SharpFFException.InvalidArgument("no video stream and no min frag duration set");
        WriteManifest(false);
    }

    /// <summary>ff_avc_write_annexb_extradata.</summary>
    private static byte[] AnnexB(byte[] d)
    {
        if (d.Length < 11 || d[0] != 1) return d;
        int sps = d[6] << 8 | d[7];
        if (11 + sps > d.Length) return d;
        int pps = d[9 + sps] << 8 | d[10 + sps];
        return 11 + sps + pps > d.Length ? d : [0, 0, 0, 1, .. d.AsSpan(8, sps), 0, 0, 0, 1, .. d.AsSpan(11 + sps, pps)];
    }

    private void WriteChunks(StringBuilder s, Output o, bool final)
    {
        var f = o.IO.Fragments;
        if (f.Count == 0) return;
        int end = f.Count - (final ? 0 : _lookahead);
        for (int i = _window != 0 ? Math.Max(end - _window, 0) : 0; i < end; i++)
            s.Append(!final || f[0].Number > 0 ? $"<c t=\"{(ulong)f[i].Start}\" d=\"{(ulong)f[i].Duration}\" />\n" : $"<c n=\"{f[i].Number}\" d=\"{(ulong)f[i].Duration}\" />\n");
    }

    private void WriteStreams(StringBuilder s, MediaType type, string name, int chunks, bool final)
    {
        s.Append($"<StreamIndex Type=\"{name}\" QualityLevels=\"{Streams.Count(x => (x.Par.CodecType == MediaType.Video) == (type == MediaType.Video))}\" Chunks=\"{chunks}\"" +
            $" Url=\"QualityLevels({{bitrate}})/Fragments({name}={{start time}})\">\n");
        int index = 0, last = -1;
        for (int i = 0; i < _out.Length; i++)
        {
            var (o, par) = (_out[i], Streams[i].Par);
            if (par.CodecType != type) continue;
            last = i;
            s.Append($"<QualityLevel Index=\"{index++}\" Bitrate=\"{par.BitRate}\" FourCC=\"{o.FourCc}\" ");
            s.Append(type == MediaType.Video ? $"MaxWidth=\"{par.Width}\" MaxHeight=\"{par.Height}\""
                : $"SamplingRate=\"{par.SampleRate}\" Channels=\"{par.ChannelLayout.Channels}\" BitsPerSample=\"16\" PacketSize=\"{o.PacketSize}\" AudioTag=\"{o.AudioTag}\"");
            s.Append($" CodecPrivateData=\"{o.Private}\" />\n");
        }
        WriteChunks(s, _out[last], final);
        s.Append("</StreamIndex>\n");
    }

    private void WriteManifest(bool final)
    {
        int video = 0, audio = 0;
        long duration = 0;
        for (int i = 0; i < _out.Length; i++)
        {
            var f = _out[i].IO.Fragments;
            if (f.Count > 0) duration = f[^1].Start + f[^1].Duration;
            if (Streams[i].Par.CodecType == MediaType.Video) video = f.Count;
            else audio = f.Count;
        }
        if (!final) (duration, video, audio) = (0, 0, 0);
        if (_window != 0) (video, audio) = (Math.Min(video, _window), Math.Min(audio, _window));
        var s = new StringBuilder($"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<SmoothStreamingMedia MajorVersion=\"2\" MinorVersion=\"0\" Duration=\"{(ulong)duration}\"");
        if (!final) s.Append($" IsLive=\"true\" LookAheadFragmentCount=\"{_lookahead}\" DVRWindowLength=\"0\"");
        s.Append(">\n");
        if (_hasVideo) WriteStreams(s, MediaType.Video, "video", video, final);
        if (_hasAudio) WriteStreams(s, MediaType.Audio, "audio", audio, final);
        s.Append("</SmoothStreamingMedia>\n");
        File.WriteAllText(Url + "/Manifest.tmp", s.ToString());
        File.Move(Url + "/Manifest.tmp", Url + "/Manifest", true);
    }

    /// <summary>parse_fragment: the tfxd box has the time and the duration.</summary>
    private static (long Start, long Duration, int Moof) ParseFragment(ReadOnlySpan<byte> d)
    {
        var error = new SharpFFException(ErrorCode.IO, "the fragment cannot be parsed");
        if (d.Length < 24) throw error;
        long moof = BinaryPrimitives.ReadUInt32BigEndian(d), mfhd = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
        if (moof < 8 || moof > d.Length || !d[4..8].SequenceEqual("moof"u8) || mfhd > moof || mfhd < 8 || !d[12..16].SequenceEqual("mfhd"u8)) throw error;
        long p = 8 + mfhd;
        if (p + 8 > moof || !d.Slice((int)p + 4, 4).SequenceEqual("traf"u8)) throw error;
        for (p += 8; p + 8 <= moof;)
        {
            long len = BinaryPrimitives.ReadUInt32BigEndian(d[(int)p..]);
            if (len < 8 || len >= moof) throw error;
            var box = d.Slice((int)p, (int)Math.Min(len, d.Length - p));
            if (box.Length >= 44 && box[4..8].SequenceEqual("uuid"u8) && box[8..24].SequenceEqual((ReadOnlySpan<byte>)[0x6d, 0x1d, 0x9b, 0x05, 0x42, 0xd5, 0x44, 0xe6, 0x80, 0xe2, 0x14, 0x1d, 0xaf, 0xf7, 0x57, 0xb2]))
                return (BinaryPrimitives.ReadInt64BigEndian(box[28..]), BinaryPrimitives.ReadInt64BigEndian(box[36..]), (int)moof);
            p += len;
        }
        throw error;
    }

    private void Flush(bool final)
    {
        for (int i = 0; i < _out.Length; i++)
        {
            var (o, st) = (_out[i], Streams[i]);
            if (o.Packets == 0) continue;
            string temp = o.Dir + "/temp";
            o.IO.Out = new FileStream(temp, FileMode.Create, FileAccess.Write);
            o.IO.Start = o.IO.Tail;
            o.Mux.Flush();
            o.Mux.Mux.IO.Flush();
            o.Packets = 0;
            if (o.IO.Rewriting) throw new SharpFFException(ErrorCode.IO, "the muxer did not return to the end of the fragment");
            o.IO.Out.Dispose();
            o.IO.Out = null;
            long size = o.IO.Tail - o.IO.Start;
            var data = File.ReadAllBytes(temp);
            var (start, duration, moof) = ParseFragment(data);
            if (st.Par.BitRate == 0)
            {
                long us = MathUtil.RescaleQ(duration, st.TimeBase, Rational.TimeBaseQ), rate = us == 0 ? 0 : size * 8000000 / us;
                if (rate == 0) throw SharpFFException.InvalidArgument("calculating bitrate got zero.");
                st.Par.BitRate = rate;
                string dir = $"{Url}/QualityLevels({rate})";
                Directory.Move(o.Dir, dir);
                o.Dir = dir;
                temp = dir + "/temp";
            }
            string type = st.Par.CodecType == MediaType.Video ? "video" : "audio", info = $"{o.Dir}/FragmentInfo({type}={(ulong)start})", file = $"{o.Dir}/Fragments({type}={(ulong)start})";
            using (var f = new FileStream(info, FileMode.Create, FileAccess.Write)) f.Write(data.AsSpan(0, moof));
            File.Move(temp, file, true);
            o.IO.Fragments.Add(new(start, duration, o.Index++, o.IO.Start, size, file, info));
        }
        if (_window != 0 || final && _removeAtExit)
            foreach (var o in _out)
            {
                var f = o.IO.Fragments;
                int n = final && _removeAtExit ? f.Count : f.Count - _window - _extraWindow - _lookahead;
                if (n > 0)
                {
                    foreach (var x in f[..n])
                    {
                        File.Delete(x.File);
                        File.Delete(x.InfoFile);
                    }
                    f.RemoveRange(0, n);
                }
                if (final && _removeAtExit) RemoveDirectory(o.Dir);
            }
        WriteManifest(final);
    }

    private static void RemoveDirectory(string path)
    {
        try { Directory.Delete(path); }
        catch (IOException) { }
    }

    public override void WritePacket(Packet pkt)
    {
        var (o, st) = (_out[pkt.StreamIndex], Streams[pkt.StreamIndex]);
        if (o.FirstDts == FFConst.NoPts) o.FirstDts = pkt.Dts;
        if ((!_hasVideo || st.Par.CodecType == MediaType.Video) && pkt.IsKey && o.Packets != 0 && MathUtil.CompareTs(pkt.Dts - o.FirstDts, st.TimeBase, (_fragments + 1) * _minDuration, Rational.TimeBaseQ) >= 0)
        {
            Flush(false);
            _fragments++;
        }
        o.Packets++;
        o.Mux.Writer.WriteChained(0, pkt, st.TimeBase, false);
    }

    public override void WriteTrailer()
    {
        Flush(true);
        if (!_removeAtExit) return;
        File.Delete(Url + "/Manifest");
        RemoveDirectory(Url);
    }

    public override void Dispose()
    {
        foreach (var o in _out)
        {
            o.Mux?.Dispose();
            o.IO.Dispose();
        }
        base.Dispose();
    }
}
