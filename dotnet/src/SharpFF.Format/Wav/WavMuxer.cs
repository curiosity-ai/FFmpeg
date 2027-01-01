// Port of libavformat/wavenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

/// <summary>Timestamps range and stream checks common to WAV and W64.</summary>
public abstract class WavMuxerBase : Muxer
{
    protected long DataPos, FactPos;
    private long _minPts, _maxPts, _lastDuration;

    protected MediaStream Init()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecType != MediaType.Audio) throw SharpFFException.InvalidArgument("the format needs exactly one audio stream");
        var st = Streams[0];
        st.Par.CodecTag = RiffTags.ResolveMuxTag(RiffTags.Audio, st.Par);
        if (st.Par.SampleRate <= 0 || st.Par.ChannelLayout.Channels <= 0) throw SharpFFException.InvalidArgument("Invalid sample rate or number of channels");
        return st;
    }

    protected void StartPts() => _minPts = long.MaxValue;

    protected void Track(Packet p)
    {
        if (p.Pts == FFConst.NoPts) return;
        _minPts = Math.Min(_minPts, p.Pts);
        _maxPts = Math.Max(_maxPts, p.Pts);
        _lastDuration = p.Duration;
    }

    protected long SampleCount(MediaStream st) =>
        MathUtil.RescaleQ(unchecked(_maxPts - _minPts + _lastDuration), st.TimeBase, new(1, st.Par.SampleRate));

    public override void WritePacket(Packet pkt)
    {
        IO.Write(pkt.Data);
        Track(pkt);
    }

    protected void Fill(int n) { for (; n > 0; n--) IO.WriteByte(0); }
}

public sealed class WavMuxer : WavMuxerBase
{
    public override bool TsNegative => false;

    public override bool TsNonStrict => true;
    private int _rf64, _peak, _peakBlock, _peakFormat, _peakPpv, _peakBps, _peakBlockPos, _peakChannel;
    private bool _bext;
    private long _ds64;
    private uint _peakFrames;
    private int[] _maxPos = [], _maxNeg = [];
    private readonly MemoryStream _peakOut = new();

    public override void WriteHeader()
    {
        var par = Init().Par;
        var io = IO;
        _rf64 = Options.TryGetValue("rf64", out var s) ? s switch { "auto" => -1, "never" => 0, "always" => 1, _ => int.Parse(s) } : 0;
        _peak = Options.TryGetValue("write_peak", out s) ? s switch { "off" => 0, "on" => 1, "only" => 2, _ => int.Parse(s) } : 0;
        _bext = Options.GetInt("write_bext", 0) != 0;
        _peakBlock = Options.GetInt("peak_block_size", 256);
        _peakFormat = Options.GetInt("peak_format", 2);
        _peakPpv = Options.GetInt("peak_ppv", 2);
        if (_peak == 2)
        {
            if (_rf64 == 1) throw SharpFFException.InvalidArgument("write_peak=only is not compatible with RF64");
            _rf64 = 0;
        }
        if (_rf64 < 0 && !io.CanSeek) _rf64 = 0;

        io.WriteTag(_rf64 == 1 ? "RF64" : "RIFF");
        io.WriteU32LE(uint.MaxValue);
        io.WriteTag("WAVE");
        if (_rf64 == 1)
        {   // empty ds64 chunk
            io.WriteTag("ds64");
            io.WriteU32LE(28);
            _ds64 = io.Position;
            Fill(28);
        }
        if (_peak != 2)
        {
            long fmt = RiffWriter.StartTag(io, "fmt ");
            try { RiffWriter.WriteWavHeader(io, par); }
            catch (SharpFFException e) { throw new SharpFFException(ErrorCode.NotImplemented, e.Message); }
            RiffWriter.EndTag(io, fmt);
            if (_rf64 < 0)
            {   // reserve space: fmt + JUNK will be overwritten by ds64 + fmt
                io.WriteTag("JUNK");
                io.WriteU32LE(28);
                Fill(28);
                _ds64 = fmt;
            }
        }
        if (par.CodecTag != 1 && io.CanSeek)
        {
            FactPos = RiffWriter.StartTag(io, "fact");
            io.WriteU32LE(0);
            RiffWriter.EndTag(io, FactPos);
        }
        if (_bext) WriteBext();
        if (_peak != 0) InitPeak(par);
        Streams[0].SetTimeBase(1, par.SampleRate);
        StartPts(); // not in w64, where the fact chunk counts from 0
        if (_peak != 2)
        {
            RiffWriter.WriteInfo(io, RiffWriter.MuxMetadata(this));
            DataPos = RiffWriter.StartTag(io, "data");
        }
    }

    private void WriteBext()
    {
        var io = IO;
        long bext = RiffWriter.StartTag(io, "bext");
        foreach (var (key, max) in new[] { ("description", 256), ("originator", 32), ("originator_reference", 32), ("origination_date", 10), ("origination_time", 8) })
        {
            int len = 0;
            if (Meta.Get(Metadata, key) is { } v)
            {
                var b = Encoding.UTF8.GetBytes(v);
                len = Math.Min(b.Length, max);
                io.Write(b.AsSpan(0, len));
            }
            Fill(max - len);
        }
        io.WriteU64LE(Meta.Get(Metadata, "time_reference") is { } tr ? (ulong)CScan.Strtol(Encoding.UTF8.GetBytes(tr)) : 0);
        io.WriteU16LE(1); // version
        if (Meta.Get(Metadata, "umid") is { } umid && umid.Length > 2)
        {
            int n = (umid.Length - 2) / 16;
            for (int i = 0; i < n; i++)
                io.WriteU64BE(Hex(umid.AsSpan(2 + i * 16, 16)));
            Fill(64 - n * 8);
        }
        else Fill(64);
        Fill(190);
        if (Meta.Get(Metadata, "coding_history") is { } hist)
        {
            io.WriteUtf8(hist);
            io.WriteByte(0);
        }
        RiffWriter.EndTag(io, bext);
    }

    /// <summary>strtoull: the digits up to the first other character.</summary>
    private static ulong Hex(ReadOnlySpan<char> s)
    {
        ulong v = 0;
        foreach (char c in s)
        {
            if (!char.IsAsciiHexDigit(c)) break;
            v = v << 4 | (uint)Convert.ToInt32(c.ToString(), 16);
        }
        return v;
    }

    private void InitPeak(CodecParameters par)
    {
        if (par.CodecId is not (CodecId.Pcm_s8 or CodecId.Pcm_s16le or CodecId.Pcm_u8 or CodecId.Pcm_u16le))
            throw new SharpFFException(ErrorCode.Failed, $"Codec {CodecDescriptors.GetName(par.CodecId)} not supported for Peak Chunk");
        _peakBps = AudioUtil.BitsPerSample(par.CodecId) / 8;
        if (_peakBps == 1 && _peakFormat == 2) throw SharpFFException.InvalidArgument("Writing 16 bit peak for 8 bit audio does not make sense");
        _maxPos = new int[par.ChannelLayout.Channels];
        _maxNeg = new int[par.ChannelLayout.Channels];
    }

    private void WritePeakFrame()
    {
        Span<byte> t = stackalloc byte[2];
        void Put(MemoryStream o, int v, Span<byte> t)
        {
            BinaryPrimitives.WriteInt16LittleEndian(t, (short)v);
            o.Write(_peakFormat == 1 ? t[..1] : t);
        }
        for (int c = 0; c < _maxPos.Length; c++)
        {
            int p = _maxPos[c], n = (short)-_maxNeg[c];
            if (_peakBps == 2 && _peakFormat == 1) (p, n) = (p / 256, n / 256);
            if (_peakPpv == 1) p = Math.Max(p, n);
            Put(_peakOut, p, t);
            if (_peakPpv == 2) Put(_peakOut, n, t);
            _maxPos[c] = _maxNeg[c] = 0;
        }
        _peakFrames++;
    }

    public override void WritePacket(Packet pkt)
    {
        if (_peak != 2) IO.Write(pkt.Data);
        if (_peak != 0)
        {
            var d = pkt.Data;
            int c = _peakChannel;
            for (int i = 0; i + _peakBps <= d.Length; i += _peakBps)
            {
                int v = _peakBps == 1 ? (sbyte)d[i] : BinaryPrimitives.ReadInt16LittleEndian(d[i..]);
                _maxPos[c] = Math.Max(_maxPos[c], v);
                _maxNeg[c] = Math.Min(_maxNeg[c], v);
                if (++c < _maxPos.Length) continue;
                c = 0;
                if (++_peakBlockPos == _peakBlock) { WritePeakFrame(); _peakBlockPos = 0; }
            }
            _peakChannel = c;
        }
        Track(pkt);
    }

    private void WritePeakChunk()
    {
        var io = IO;
        long peak = RiffWriter.StartTag(io, "levl");
        if (_peakBlockPos != 0) WritePeakFrame();
        io.WriteU32LE(1);
        io.WriteU32LE((uint)_peakFormat);
        io.WriteU32LE((uint)_peakPpv);
        io.WriteU32LE((uint)_peakBlock);
        io.WriteU32LE((uint)_maxPos.Length);
        io.WriteU32LE(_peakFrames);
        io.WriteU32LE(uint.MaxValue); // audio sample frame position (not implemented)
        io.WriteU32LE(128);           // header size
        string stamp = BitExact ? "" : DateTime.Now.ToString("yyyy:MM:dd:HH:mm:ss:fff", CultureInfo.InvariantCulture);
        io.WriteUtf8(stamp);
        Fill(28 - stamp.Length + 60);
        io.Write(_peakOut.ToArray());
        RiffWriter.EndTag(io, peak);
        if (DataPos == 0) DataPos = peak;
    }

    public override void WriteTrailer()
    {
        var io = IO;
        if (!io.CanSeek) return;
        long dataSize = io.Position - DataPos;
        if (_peak != 2 && dataSize < uint.MaxValue) RiffWriter.EndTag(io, DataPos);
        if (_peak != 0 && _peakOut.Length > 0) WritePeakChunk();

        long fileSize = io.Position;
        bool rf64 = false;
        if (_rf64 == 1 || _rf64 < 0 && fileSize - 8 > uint.MaxValue) rf64 = true;
        else if (fileSize - 8 <= uint.MaxValue)
        {
            io.Seek(4);
            io.WriteU32LE((uint)(fileSize - 8));
            io.Seek(fileSize);
        }
        else Log.Error($"Filesize {fileSize} invalid for wav, output file will be broken");
        var st = Streams[0];
        long samples = SampleCount(st);
        if (st.Par.CodecTag != 1)
        {
            io.Seek(FactPos);
            if (rf64 || _rf64 < 0 && samples > uint.MaxValue)
            {
                rf64 = true;
                io.WriteU32LE(uint.MaxValue);
            }
            else
            {
                io.WriteU32LE((uint)samples);
                io.Seek(fileSize);
            }
        }
        if (!rf64) return;
        io.Seek(0);
        io.WriteTag("RF64");
        io.WriteU32LE(uint.MaxValue);
        // ds64 chunk (overwrites fmt + JUNK in auto mode)
        io.Seek(_ds64 - 8);
        io.WriteTag("ds64");
        io.WriteU32LE(28);
        io.WriteU64LE((ulong)(fileSize - 8));
        io.WriteU64LE((ulong)dataSize);
        io.WriteU64LE((ulong)samples);
        io.WriteU32LE(0);
        long pos = RiffWriter.StartTag(io, "fmt ");
        RiffWriter.WriteWavHeader(io, st.Par);
        RiffWriter.EndTag(io, pos);
        io.Seek(DataPos - 4);
        io.WriteU32LE(uint.MaxValue);
        io.Seek(fileSize);
    }
}

/// <summary>Sony Wave64.</summary>
public sealed class W64Muxer : WavMuxerBase
{
    public override bool TsNegative => false;

    public override bool TsNonStrict => true;
    private long Start(ReadOnlySpan<byte> guid)
    {
        long pos = IO.Position;
        IO.Write(guid);
        IO.WriteU64LE(long.MaxValue);
        return pos;
    }

    private void End(long start)
    {
        long pos = IO.Position, end = (pos + 7) & ~7L;
        Fill((int)(end - pos));
        if (!IO.TrySeek(start + 16)) return; // the header is still in the buffer of a pipe
        IO.WriteU64LE((ulong)(end - start));
        IO.Seek(end);
    }

    public override void WriteHeader()
    {
        var par = Init().Par;
        IO.Write(W64Guids.Riff);
        IO.WriteU64LE(ulong.MaxValue);
        IO.Write(W64Guids.Wave);
        long fmt = Start(W64Guids.Fmt);
        RiffWriter.WriteWavHeader(IO, par);
        End(fmt);
        if (par.CodecTag != 1 && IO.CanSeek)
        {
            FactPos = Start(W64Guids.Fact);
            IO.WriteU64LE(0);
            End(FactPos);
        }
        DataPos = Start(W64Guids.Data);
    }

    public override void WriteTrailer()
    {
        if (!IO.CanSeek) return;
        End(DataPos);
        long fileSize = IO.Position;
        IO.Seek(16);
        IO.WriteU64LE((ulong)fileSize);
        var st = Streams[0];
        if (st.Par.CodecTag != 1)
        {
            IO.Seek(FactPos + 24);
            IO.WriteU64LE((ulong)SampleCount(st));
        }
        IO.Seek(fileSize);
    }
}
