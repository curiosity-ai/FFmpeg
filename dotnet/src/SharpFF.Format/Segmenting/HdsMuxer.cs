// Port of libavformat/hdsenc.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

/// <summary>Adobe HTTP dynamic streaming: FLV tags in fragments, with an f4m manifest and bootstrap files.</summary>
internal sealed class HdsMuxer : Muxer
{
    private sealed record Fragment(string File, long Start, long Duration, int Number);

    /// <summary>hds_write: the header goes to memory, the packets to the current fragment.</summary>
    private sealed class TagStream : Stream
    {
        public Stream? Out;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Write(ReadOnlySpan<byte> d) => Out?.Write(d);
        public override void Write(byte[] buffer, int offset, int count) => Out?.Write(buffer, offset, count);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Out?.Dispose();
            Out = null;
            base.Dispose(disposing);
        }
    }

    private sealed class Output
    {
        public ChildMuxer Mux = null!;
        public readonly TagStream Tags = new();
        public readonly List<Fragment> Fragments = [];
        public readonly List<byte[]> ExtraPackets = [];
        public byte[] Metadata = [];
        public long BitRate, FragmentStart, LastTs;
        public int First, Packets, FragmentIndex = 1;
        public bool HasVideo, HasAudio;
    }

    private readonly List<Output> _out = [];
    private long[] _firstDts = [];
    private int _window, _extraWindow;
    private long _minDuration;
    private bool _removeAtExit;

    public override bool TsNegative => false;

    private string Temp(int index) => $"{Url}/stream{index}_temp";

    public override void WriteHeader()
    {
        (_window, _extraWindow) = (Options.Int("window_size", 0, 0), Options.Int("extra_window_size", 5, 0));
        (_minDuration, _removeAtExit) = (Options.Long("min_frag_duration", 10000000, 0), Options.Bool("remove_at_exit"));
        Directory.CreateDirectory(Url);
        _firstDts = new long[Streams.Count];
        Array.Fill(_firstDts, FFConst.NoPts);
        for (int i = 0; i < Streams.Count; i++)
        {
            var par = Streams[i].Par;
            if (par.BitRate == 0) throw SharpFFException.InvalidArgument($"No bit rate set for stream {i}");
            bool video = par.CodecType == MediaType.Video;
            if (!video && par.CodecType != MediaType.Audio) throw SharpFFException.InvalidArgument($"Unsupported stream type in stream {i}");
            if (_out.Count == 0 || (video ? _out[^1].HasVideo : _out[^1].HasAudio))
            {
                var n = new Output { First = i, Mux = new(this, FormatRegistry.FindMuxer("flv")!, "") };
                n.Mux.Mux.Metadata.Clear();
                n.Mux.SetOutput(new IOWriter(n.Tags));
                _out.Add(n);
            }
            var o = _out[^1];
            (o.HasVideo, o.HasAudio) = (o.HasVideo | video, o.HasAudio | !video);
            o.BitRate += par.BitRate;
            Streams[i].Id = _out.Count - 1;
            var copy = par.Clone();
            copy.CodecTag = 0;
            o.Mux.Mux.AddStream(copy, Streams[i].TimeBase).SampleAspectRatio = Streams[i].SampleAspectRatio;
        }
        for (int i = 0; i < _out.Count; i++)
        {
            var o = _out[i];
            var header = new MemoryStream();
            o.Tags.Out = header;
            o.Mux.WriteHeader();
            o.Mux.Mux.IO.Flush();
            ParseHeader(o, header.GetBuffer().AsSpan(0, (int)header.Length));
            for (int k = 0; k < o.Mux.Mux.Streams.Count; k++)
            {
                var tb = o.Mux.Mux.Streams[k].TimeBase;
                Streams[o.First + k].SetTimeBase(tb.Num, tb.Den);
            }
            OpenFragment(o, i, 0);
            if (!o.HasVideo && _minDuration <= 0) Log.Warn($"No video stream in output stream {i} and no min frag duration set");
            WriteBootstrap(o, i, false);
        }
        WriteManifest(false);
    }

    private static void ParseHeader(Output o, ReadOnlySpan<byte> d)
    {
        var error = SharpFFException.InvalidData("the FLV header cannot be parsed");
        if (d.Length < 13 || !d.StartsWith("FLV"u8)) throw error;
        for (d = d[13..]; d.Length >= 15;)
        {
            int size = (d[1] << 16 | d[2] << 8 | d[3]) + 15;
            if (size > d.Length) throw error;
            if (d[0] is 8 or 9)
            {
                if (o.ExtraPackets.Count == 2) throw error;
                o.ExtraPackets.Add(d[..size].ToArray());
            }
            else if (d[0] == 0x12) o.Metadata = o.Metadata.Length == 0 ? d[11..(size - 4)].ToArray() : throw error;
            d = d[size..];
        }
        if (o.Metadata.Length == 0) throw error;
    }

    private void WriteManifest(bool final)
    {
        var s = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<manifest xmlns=\"http://ns.adobe.com/f4m/1.0\">\n");
        s.Append($"\t<id>{Url[(Url.LastIndexOf('/') + 1)..]}</id>\n\t<streamType>{(final ? "recorded" : "live")}</streamType>\n\t<deliveryType>streaming</deliveryType>\n");
        if (final) s.Append(CultureInfo.InvariantCulture, $"\t<duration>{(_out.Count > 0 ? _out[0].LastTs * Streams[0].TimeBase.ToDouble() : 0):F6}</duration>\n");
        for (int i = 0; i < _out.Count; i++)
            s.Append($"\t<bootstrapInfo profile=\"named\" url=\"stream{i}.abst\" id=\"bootstrap{i}\" />\n\t<media bitrate=\"{(int)_out[i].BitRate / 1000}\" url=\"stream{i}\" bootstrapInfoId=\"bootstrap{i}\">\n")
                .Append($"\t\t<metadata>{Convert.ToBase64String(_out[i].Metadata)}</metadata>\n\t</media>\n");
        s.Append("</manifest>\n");
        File.WriteAllText(Url + "/index.f4m.tmp", s.ToString());
        File.Move(Url + "/index.f4m.tmp", Url + "/index.f4m", true);
    }

    /// <summary>write_abst.</summary>
    private void WriteBootstrap(Output o, int index, bool final)
    {
        int start = _window != 0 ? Math.Max(o.Fragments.Count - _window, 0) : 0, count = o.Fragments.Count - start;
        string file = $"{Url}/stream{index}.abst";
        using (var pb = IOWriter.CreateFile(file + ".tmp"))
        {
            pb.WriteU32BE((uint)(90 + 16 * count));
            pb.WriteTag("abst");
            pb.WriteU32BE(0);
            pb.WriteU32BE((uint)o.FragmentIndex - 1);
            pb.WriteByte((byte)(final ? 0 : 0x20));
            pb.WriteU32BE(1000);
            pb.WriteU64BE((ulong)(final ? o.LastTs : o.Fragments.Count > 0 ? o.Fragments[^1].Start : 0));
            pb.WriteU64BE(0);
            pb.Write([0, 0, 0, 0, 0, 1]);
            pb.WriteU32BE(25);
            pb.WriteTag("asrt");
            pb.WriteU32BE(0);
            pb.WriteByte(0);
            pb.WriteU32BE(1);
            pb.WriteU32BE(1);
            pb.WriteU32BE(final ? (uint)o.FragmentIndex - 1 : uint.MaxValue);
            pb.WriteByte(1);
            pb.WriteU32BE((uint)(21 + 16 * count));
            pb.WriteTag("afrt");
            pb.WriteU32BE(0);
            pb.WriteU32BE(1000);
            pb.WriteByte(0);
            pb.WriteU32BE((uint)count);
            for (int i = start; i < o.Fragments.Count; i++)
            {
                pb.WriteU32BE((uint)o.Fragments[i].Number);
                pb.WriteU64BE((ulong)o.Fragments[i].Start);
                pb.WriteU32BE((uint)o.Fragments[i].Duration);
            }
        }
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>init_file.</summary>
    private void OpenFragment(Output o, int index, long ts)
    {
        var f = new FileStream(Temp(index), FileMode.Create, FileAccess.Write);
        o.Tags.Out = f;
        f.Write([0, 0, 0, 0, (byte)'m', (byte)'d', (byte)'a', (byte)'t']);
        foreach (var p in o.ExtraPackets)
        {
            (p[4], p[5], p[6], p[7]) = ((byte)(ts >> 16), (byte)(ts >> 8), (byte)ts, (byte)(ts >> 24 & 0x7f));
            f.Write(p);
        }
    }

    private void Flush(Output o, int index, bool final, long end)
    {
        if (o.Packets == 0) return;
        o.Mux.Mux.IO.Flush();
        o.Packets = 0;
        var f = o.Tags.Out!;
        uint size = (uint)f.Position;
        f.Position = 0;
        f.Write([(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size]);
        f.Dispose();
        o.Tags.Out = null;
        string file = $"{Url}/stream{index}Seg1-Frag{o.FragmentIndex}";
        File.Move(Temp(index), file, true);
        long duration = end - o.FragmentStart;
        o.Fragments.Add(new(file, o.FragmentStart, duration == 0 ? 1 : duration, o.FragmentIndex++));
        if (!final) OpenFragment(o, index, end);
        bool all = final && _removeAtExit;
        int remove = all ? o.Fragments.Count : _window != 0 ? o.Fragments.Count - _window - _extraWindow : 0;
        if (remove > 0)
        {
            foreach (var x in o.Fragments[..remove]) File.Delete(x.File);
            o.Fragments.RemoveRange(0, remove);
        }
        WriteBootstrap(o, index, final);
    }

    public override void WritePacket(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        var o = _out[st.Id];
        ref long first = ref _firstDts[pkt.StreamIndex];
        if (first == FFConst.NoPts) first = pkt.Dts;
        if ((!o.HasVideo || st.Par.CodecType == MediaType.Video) && pkt.IsKey && o.Packets != 0
            && MathUtil.CompareTs(pkt.Dts - first, st.TimeBase, o.FragmentIndex * _minDuration, Rational.TimeBaseQ) >= 0) Flush(o, st.Id, false, pkt.Dts);
        if (o.Packets == 0) o.FragmentStart = pkt.Dts;
        o.LastTs = pkt.Dts;
        o.Packets++;
        o.Mux.Writer.WriteChained(pkt.StreamIndex - o.First, pkt, st.TimeBase, false);
    }

    public override void WriteTrailer()
    {
        for (int i = 0; i < _out.Count; i++) Flush(_out[i], i, true, _out[i].LastTs);
        WriteManifest(true);
        if (!_removeAtExit) return;
        File.Delete(Url + "/index.f4m");
        for (int i = 0; i < _out.Count; i++) File.Delete($"{Url}/stream{i}.abst");
        try { Directory.Delete(Url); }
        catch (IOException) { }
    }

    public override void Dispose()
    {
        foreach (var o in _out)
        {
            o.Mux.Dispose();
            o.Tags.Dispose();
        }
        base.Dispose();
    }
}
