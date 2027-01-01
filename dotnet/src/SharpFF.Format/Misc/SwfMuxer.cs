// Port of libavformat/swfenc.c and swf.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

internal static class SwfTags
{
    public const int End = 0, ShowFrame = 1, DefineShape = 2, FreeCharacter = 3, PlaceObject = 4, RemoveObject = 5, DefineSound = 14, StreamHead = 18, StreamBlock = 19, BitsLossless = 20, Jpeg2 = 21,
        PlaceObject2 = 26, BitsLossless2 = 36, StreamHead2 = 45, VideoStream = 60, VideoFrame = 61, FileAttributes = 69, Long = 0x100;

    public static int VideoTag(CodecId id) => id switch { CodecId.Flv1 => 2, CodecId.Flashsv => 3, CodecId.Vp6f => 4, CodecId.Vp6a => 5, _ => 0 };
    public static CodecId VideoCodec(int tag) => tag switch { 2 => CodecId.Flv1, 3 => CodecId.Flashsv, 4 => CodecId.Vp6f, 5 => CodecId.Vp6a, _ => CodecId.None };
}

/// <summary>Flash animation with one video and one MP3 stream.</summary>
internal sealed class SwfMuxer(bool avm2) : Muxer
{
    private const int FifoSize = 65536, One = 1 << 16;
    private readonly byte[] _fifo = new byte[FifoSize];
    private int _fifoFill, _samplesPerFrame, _soundSamples, _frames, _videoFrames, _tag;
    private long _tagPos, _durationPos, _videoFramesPos;
    private CodecParameters? _audio, _video;

    public override bool TsNegative => false;
    public override bool TsNonStrict => true;

    private void Begin(int tag)
    {
        (_tagPos, _tag) = (IO.Position, tag);
        IO.WriteU16LE(0);
        if ((tag & SwfTags.Long) != 0) IO.WriteU32LE(0);
    }

    private void End()
    {
        long pos = IO.Position;
        int len = (int)(pos - _tagPos - 2);
        IO.Seek(_tagPos);
        if ((_tag & SwfTags.Long) != 0)
        {
            IO.WriteU16LE((ushort)((_tag & 0xff) << 6 | 0x3f));
            IO.WriteU32LE((uint)(len - 4));
        }
        else IO.WriteU16LE((ushort)(_tag << 6 | len));
        IO.Seek(pos);
    }

    private static int Bits(int n, int v) => v == 0 ? n : Math.Max(n, MathUtil.Log2((uint)Math.Abs(v)) + 2);

    private void Rect(int xmin, int xmax, int ymin, int ymax)
    {
        Span<byte> b = stackalloc byte[24];
        var w = new BitWriter(b);
        int n = Bits(Bits(Bits(Bits(0, xmin), xmax), ymin), ymax);
        w.Write(5, (uint)n);
        w.WriteSigned(n, xmin);
        w.WriteSigned(n, xmax);
        w.WriteSigned(n, ymin);
        w.WriteSigned(n, ymax);
        w.Flush();
        IO.Write(b[..w.BytesWritten]);
    }

    private static void Edge(ref BitWriter w, int dx, int dy)
    {
        int n = Bits(Bits(2, dx), dy);
        w.Write(2, 3);
        w.Write(4, (uint)(n - 2));
        if (dx == 0 || dy == 0)
        {
            w.Write(2, dx == 0 ? 1u : 0);
            w.WriteSigned(n, dx == 0 ? dy : dx);
        }
        else
        {
            w.Write(1, 1);
            w.WriteSigned(n, dx);
            w.WriteSigned(n, dy);
        }
    }

    /// <summary>A matrix that only scales.</summary>
    private void Scale(int a)
    {
        Span<byte> b = stackalloc byte[24];
        var w = new BitWriter(b);
        int n = Bits(1, a);
        w.Write(1, 1);
        w.Write(5, (uint)n);
        w.Write(n, (uint)a);
        w.Write(n, (uint)a);
        w.Write(1, 1);
        w.Write(5, 1);
        w.Write(2, 0);
        w.Write(5, 1);
        w.Write(2, 0);
        w.Flush();
        IO.Write(b[..w.BytesWritten]);
    }

    public override void WriteHeader()
    {
        long rate = 10, rateBase = 1;
        int width = 320, height = 200;
        foreach (var st in Streams)
        {
            var par = st.Par;
            if (par.CodecType == MediaType.Audio)
            {
                if (_audio is not null) throw SharpFFException.InvalidArgument("swf muxer supports at most one stream of type audio");
                _audio = par.CodecId == CodecId.Mp3 ? par : throw new SharpFFException(ErrorCode.Failed, "SWF muxer only supports MP3");
            }
            else
            {
                if (_video is not null) throw SharpFFException.InvalidArgument("swf muxer supports at most one stream of type video");
                if (SwfTags.VideoTag(par.CodecId) == 0 && par.CodecId is not (CodecId.Png or CodecId.Mjpeg))
                    throw new SharpFFException(ErrorCode.Failed, "SWF muxer only supports VP6, FLV, Flash Screen Video, PNG and MJPEG");
                _video = par;
                (width, height, rate, rateBase) = (par.Width, par.Height, st.TimeBase.Den, st.TimeBase.Num);
            }
        }
        _samplesPerFrame = (int)((_audio?.SampleRate ?? 44100L) * rateBase / rate);
        var id = _video?.CodecId ?? CodecId.None;
        int version = avm2 ? 9 : id switch { CodecId.Vp6a or CodecId.Vp6f or CodecId.Png => 8, CodecId.Flashsv => 7, CodecId.Flv1 => 6, _ => 4 };
        IO.Write("FWS"u8);
        IO.WriteByte((byte)version);
        IO.WriteU32LE(100 * 1024 * 1024);
        Rect(0, width * 20, 0, height * 20);
        if (rate * 256 / rateBase >= 65536) throw SharpFFException.InvalidArgument("Invalid (too large) frame rate");
        IO.WriteU16LE((ushort)(rate * 256 / rateBase));
        _durationPos = IO.Position;
        IO.WriteU16LE((ushort)(600 * rate / rateBase));
        if (version >= 8)
        {
            Begin(SwfTags.FileAttributes);
            IO.WriteU32LE(version >= 9 ? 8u : 0);
            End();
        }
        if (id is CodecId.Mjpeg or CodecId.Png) WriteShape(width, height);
        if (_audio is null) return;
        Begin(SwfTags.StreamHead2);
        int v = 2 | (_audio.SampleRate switch { 11025 => 1, 22050 => 2, 44100 => 3, _ => throw new SharpFFException(ErrorCode.Failed, "swf does not support that sample rate, choose from (44100, 22050, 11025).") }) << 2;
        if (_audio.ChannelLayout.Channels == 2) v |= 1;
        IO.WriteByte((byte)v);
        IO.WriteByte((byte)(v | 0x20));
        IO.WriteU16LE((ushort)_samplesPerFrame);
        IO.WriteU16LE(0);
        End();
    }

    /// <summary>A rectangle that is filled with the picture.</summary>
    private void WriteShape(int width, int height)
    {
        Begin(SwfTags.DefineShape);
        IO.WriteU16LE(1);
        Rect(0, width, 0, height);
        IO.WriteByte(1);
        IO.WriteByte(0x41);
        IO.WriteU16LE(0);
        Scale(One);
        IO.WriteByte(0);
        Span<byte> b = stackalloc byte[64];
        var w = new BitWriter(b);
        w.Write(4, 1);
        w.Write(4, 0);
        w.Write(1, 0);
        w.Write(5, 3); // move to, fill style 0
        w.Write(5, 1);
        w.Write(3, 1);
        Edge(ref w, width, 0);
        Edge(ref w, 0, height);
        Edge(ref w, -width, 0);
        Edge(ref w, 0, -height);
        w.Write(6, 0);
        w.Flush();
        IO.Write(b[..w.BytesWritten]);
        End();
    }

    private void WriteVideo(CodecParameters par, ReadOnlySpan<byte> d, bool key)
    {
        int tag = SwfTags.VideoTag(par.CodecId);
        if (tag != 0)
        {
            if (_videoFrames == 0)
            {
                Begin(SwfTags.VideoStream);
                IO.WriteU16LE(0);
                _videoFramesPos = IO.Position;
                IO.WriteU16LE(15000);
                IO.WriteU16LE((ushort)par.Width);
                IO.WriteU16LE((ushort)par.Height);
                IO.WriteByte(0);
                IO.WriteByte((byte)tag);
                End();
                Begin(SwfTags.PlaceObject2);
                IO.WriteByte(0x36);
                IO.WriteU16LE(1);
                IO.WriteU16LE(0);
                Scale(One);
                IO.WriteU16LE(0);
                IO.Write("video\0"u8);
                End();
            }
            else
            {
                Begin(SwfTags.PlaceObject2);
                IO.WriteByte(0x11);
                IO.WriteU16LE(1);
                IO.WriteU16LE((ushort)_videoFrames);
                End();
            }
            Begin(SwfTags.VideoFrame | SwfTags.Long);
            IO.WriteU16LE(0);
            IO.WriteU16LE((ushort)_videoFrames++);
            if (par.CodecId == CodecId.Flashsv) IO.WriteByte((byte)(tag | (key ? 0x10 : 0x20)));
            IO.Write(d);
            End();
        }
        else if (par.CodecId is CodecId.Mjpeg or CodecId.Png)
        {
            if (_frames > 0)
            {
                Begin(SwfTags.RemoveObject);
                IO.WriteU16LE(1);
                IO.WriteU16LE(1);
                End();
                Begin(SwfTags.FreeCharacter);
                IO.WriteU16LE(0);
                End();
            }
            Begin(SwfTags.Jpeg2 | SwfTags.Long);
            IO.WriteU16LE(0);
            if (par.CodecId == CodecId.Mjpeg) IO.WriteU32BE(0xffd8ffd9);
            IO.Write(d);
            End();
            Begin(SwfTags.PlaceObject);
            IO.WriteU16LE(1);
            IO.WriteU16LE(1);
            Scale(20 * One);
            End();
        }
        _frames++;
        if (_fifoFill > 0)
        {
            Begin(SwfTags.StreamBlock | SwfTags.Long);
            IO.WriteU16LE((ushort)_soundSamples);
            IO.WriteU16LE(0);
            IO.Write(_fifo.AsSpan(0, _fifoFill));
            End();
            _fifoFill = _soundSamples = 0;
        }
        Begin(SwfTags.ShowFrame);
        End();
    }

    public override void WritePacket(Packet p)
    {
        var par = Streams[p.StreamIndex].Par;
        if (par.CodecType != MediaType.Audio)
        {
            WriteVideo(par, p.Data, p.IsKey);
            return;
        }
        if (FifoSize - _fifoFill < p.Size) throw new SharpFFException(ErrorCode.Failed, "audio fifo too small to mux audio essence");
        p.Data.CopyTo(_fifo.AsSpan(_fifoFill));
        _fifoFill += p.Size;
        _soundSamples += AudioUtil.FrameDuration(par, p.Size);
        if (_video is null) WriteVideo(par, default, false);
    }

    public override void WriteTrailer()
    {
        Begin(SwfTags.End);
        End();
        if (!IO.CanSeek || _video is null) return;
        long size = IO.Position;
        IO.Seek(4);
        IO.WriteU32LE((uint)size);
        IO.Seek(_durationPos);
        IO.WriteU16LE((ushort)_videoFrames);
        if (_videoFramesPos != 0)
        {
            IO.Seek(_videoFramesPos);
            IO.WriteU16LE((ushort)_videoFrames);
        }
        IO.Seek(size);
    }
}
