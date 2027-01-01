// Port of libavformat/nsvdec.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>Nullsoft Streaming Video.</summary>
internal sealed class NsvDemuxer : Demuxer
{
    private enum State { Unsync, FoundNsvf, HasReadNsvf, FoundNsvs, HasReadNsvs, FoundBeef }

    private const int MaxResync = 500 * 1024, MaxResyncTries = 300;
    private const uint Nsvf = 'N' << 24 | 'S' << 16 | 'V' << 8 | 'f', Nsvs = 'N' << 24 | 'S' << 16 | 'V' << 8 | 's';

    private readonly Packet[] _ahead = [new(), new()];
    private readonly MediaStream?[] _st = new MediaStream?[2];
    private readonly int[] _frameOffset = new int[2];
    private uint[] _offsets = [];
    private uint[]? _timestamps;
    private State _state;
    private long _duration;
    private int _avsync;
    private Rational _rate;
    private bool _nsvf;

    public static int Probe(ReadOnlySpan<byte> d, string url)
    {
        if (d.Length < 4) return 0;
        if (d.StartsWith("NSVf"u8) || d.StartsWith("NSVs"u8)) return 100;
        int score = 0;
        for (int i = 1; d[i..].IndexOf("NSVs"u8) is >= 0 and var n; i++)
        {
            i += n;
            if (i + 24 > d.Length) return 20;
            int video = (d[i + 19] | d[i + 20] << 8 | d[i + 21] << 16) >> 4, audio = d[i + 22] | d[i + 23] << 8, offset = i + 23 + audio + video + 1;
            if (offset <= d.Length - 2 && d[offset] == 0xEF && d[offset + 1] == 0xBE) return 80;
            score = 20;
        }
        return url.EndsWith(".nsv", StringComparison.OrdinalIgnoreCase) ? 50 : score;
    }

    private static SharpFFException Bad() => SharpFFException.InvalidData("invalid NSV data");

    private bool Resync()
    {
        uint v = 0;
        for (int i = 0; i < MaxResync; i++)
        {
            if (IO.Eof)
            {
                _state = State.Unsync;
                return false;
            }
            v = v << 8 | IO.ReadByte();
            State? s = (ushort)v == 0xefbe ? State.FoundBeef : v == Nsvf ? State.FoundNsvf : v == Nsvs ? State.FoundNsvs : null;
            if (s is null) continue;
            _state = s.Value;
            return true;
        }
        return false;
    }

    private void ParseFileHeader()
    {
        _state = State.Unsync;
        if (_nsvf) return;
        _nsvf = true;
        uint size = IO.ReadU32LE();
        if (size < 28) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
        IO.ReadU32LE();
        _duration = IO.ReadU32LE();
        int strings = (int)IO.ReadU32LE(), entries = (int)IO.ReadU32LE(), used = (int)IO.ReadU32LE();
        if (IO.Eof) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
        if (strings > 0)
        {
            var info = IO.ReadBytes((int)Math.Min(strings, IO.Remaining(strings)));
            if (info.Length < strings) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
            ParseStrings(info);
        }
        if (IO.Eof) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
        if (used > 0)
        {
            if (IO.Remaining(4L * used) / 4 < used - 1) throw Bad();
            _offsets = new uint[used];
            foreach (ref uint o in _offsets.AsSpan()) o = IO.ReadU32LE() + size;
            if (entries > used && IO.ReadU32LE() == Bytes.Tag("TOC2"))
            {
                _timestamps = new uint[used];
                foreach (ref uint t in _timestamps.AsSpan()) t = IO.ReadU32LE();
            }
        }
        IO.Seek(size);
        if (IO.Eof) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
        _state = State.HasReadNsvf;
    }

    /// <summary>key='value' pairs with any quote character.</summary>
    private void ParseStrings(ReadOnlySpan<byte> d)
    {
        if (d.IndexOf((byte)0) is >= 0 and var nul) d = d[..nul];
        while (true)
        {
            d = d.TrimStart((byte)' ');
            int eq = d.IndexOf((byte)'=');
            if (d.Length <= 2 || eq < 0 || eq >= d.Length - 2) return;
            byte quote = d[eq + 1];
            var value = d[(eq + 2)..];
            int end = value.IndexOf(quote);
            if (end < 0) return;
            Meta.Set(Metadata, Encoding.UTF8.GetString(d[..eq]), Encoding.UTF8.GetString(value[..end]));
            d = value[(end + 1)..];
        }
    }

    private void ParseStreamHeader()
    {
        uint vtag = IO.ReadU32LE(), atag = IO.ReadU32LE();
        int width = IO.ReadU16LE(), height = IO.ReadU16LE(), i = IO.ReadByte();
        if ((i & 0x80) != 0)
        {
            int t = (i & 0x7f) >> 2;
            var (num, den) = t < 16 ? (1, t + 1) : (t - 15, 1);
            if ((i & 1) != 0) (num, den) = (num * 1000, den * 1001);
            _rate = new(num * ((i & 3) switch { 3 => 24, 2 => 25, _ => 30 }), den);
        }
        else _rate = new(i, 1);
        _avsync = (short)IO.ReadU16LE();
        _state = State.HasReadNsvs;
        if (Streams.Count != 0) return;
        uint none = Bytes.Tag("NONE");
        if (vtag != none)
        {
            var st = _st[0] = NewStream();
            st.Id = 0;
            var par = st.Par;
            (par.CodecType, par.CodecTag, par.Width, par.Height, par.BitsPerCodedSample) = (MediaType.Video, vtag, width, height, 24);
            par.CodecId = TagName(vtag) switch
            {
                "VP3 " or "VP30" or "VP31" => CodecId.Vp3, "VP5 " or "VP50" => CodecId.Vp5, "VP6 " or "VP60" or "VP61" or "VP62" => CodecId.Vp6,
                "VP80" => CodecId.Vp8, "XVID" => CodecId.Mpeg4, "H264" => CodecId.H264, "RGB3" => CodecId.Rawvideo, _ => CodecId.None,
            };
            if (_rate.Num != 0) st.SetTimeBase(_rate.Den, _rate.Num);
            st.StartTime = 0;
            st.Duration = MathUtil.Rescale(_duration, _rate.Num, 1000L * _rate.Den);
            for (int k = 0; k < _offsets.Length; k++)
                AddIndexEntry(st, _offsets[k], _timestamps?[k] ?? MathUtil.Rescale(k * _duration / _offsets.Length, _rate.Num, 1000L * _rate.Den), 0, 0, IndexFlags.Keyframe);
        }
        if (atag != none)
        {
            var st = _st[1] = NewStream();
            st.Id = 1;
            var par = st.Par;
            (par.CodecType, par.CodecTag) = (MediaType.Audio, atag);
            par.CodecId = TagName(atag) switch
            {
                "MP3 " => CodecId.Mp3, "AAC " or "AACP" or "AAV " or "VLB " => CodecId.Aac, "SPX " => CodecId.Speex, "PCM " => CodecId.Pcm_u16le, _ => CodecId.None,
            };
            if (atag == Bytes.Tag("AAV "))
            {
                par.SampleRate = 44100;
                par.ExtraData = [0x12, 0x00, 0x05, 0x08, 0x48, 0x00, 0x20, 0x00, 0xC6, 0x40, 0x04, 0x4C, 0x61, 0x76, 0x63, 0x56, 0xE5, 0x00, 0x00, 0x00];
            }
            st.NeedParsing = ParseMode.Full;
            if (_rate.Num != 0) st.SetTimeBase(1, _rate.Num * 1000L);
            st.StartTime = 0;
            st.Duration = _duration * _rate.Num;
        }
    }

    private static string TagName(uint tag) => $"{(char)(tag & 0xff)}{(char)(tag >> 8 & 0xff)}{(char)(tag >> 16 & 0xff)}{(char)(tag >> 24)}";

    public override void ReadHeader()
    {
        for (int i = 0; i < MaxResyncTries; i++)
        {
            if (!Resync()) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
            if (_state == State.FoundNsvf) ParseFileHeader();
            if (_state != State.FoundNsvs) continue;
            ParseStreamHeader();
            break;
        }
        if (Streams.Count < 1) throw Bad();
        if (!ReadChunk(true)) throw new SharpFFException(ErrorCode.Failed, "invalid NSV data");
    }

    /// <summary>av_get_packet fails: ReadHeader returns its error, and -1 for the other ends of the file.</summary>
    private static bool Cut(bool first) => first ? throw new SharpFFException(ErrorCode.EndOfFile, "End of file") : false;

    private bool ReadChunk(bool first)
    {
        while (true)
        {
            if (IO.Eof) return false;
            for (int i = 0; i < MaxResyncTries && _state < State.FoundNsvs; i++) if (!Resync()) return false;
            if (_state == State.FoundNsvs) ParseStreamHeader();
            if (_state is not (State.HasReadNsvs or State.FoundBeef)) return false;
            int aux = IO.ReadByte(), video = IO.ReadU16LE() << 4 | aux >> 4, audio = IO.ReadU16LE();
            for (aux &= 15; aux > 0; aux--)
            {
                int size = IO.ReadU16LE();
                IO.ReadU32LE();
                IO.Skip(size);
                if (video < size + 6) throw Bad();
                video -= size + 6;
            }
            if (IO.Eof) return false;
            if (video == 0 && audio == 0)
            {
                _state = State.Unsync;
                continue;
            }
            var key = _state == State.HasReadNsvs ? PacketFlags.Key : 0;
            if (video != 0 && _st[0] is { } v)
            {
                var pkt = _ahead[0];
                if (!IO.ReadPacket(pkt, video)) return Cut(first);
                (pkt.StreamIndex, pkt.Dts) = (v.Index, _frameOffset[0]);
                pkt.Flags |= key;
            }
            if (_st[0] is not null) _frameOffset[0]++;
            if (audio != 0 && _st[1] is { } a)
            {
                if (audio >= 4 && a.Par.CodecTag == Bytes.Tag("PCM "))
                {
                    int bits = IO.ReadByte(), channels = IO.ReadByte(), rate = IO.ReadU16LE();
                    if (channels == 0 || rate == 0) throw Bad();
                    audio -= 4;
                    if (first)
                    {
                        a.NeedParsing = ParseMode.None;
                        if (bits / channels == 8) a.Par.CodecId = CodecId.Pcm_u8;
                        (a.Par.ChannelLayout, a.Par.SampleRate) = (ChannelLayout.Mono, rate / 4);
                    }
                }
                var pkt = _ahead[1];
                if (audio != 0 && !IO.ReadPacket(pkt, audio)) return Cut(first);
                pkt.StreamIndex = a.Index;
                pkt.Flags |= key;
                if (_state == State.HasReadNsvs && _st[0] is not null) pkt.Dts = (_frameOffset[0] - 1) * 1000L * _rate.Den + (long)_avsync * _rate.Num;
                _frameOffset[1]++;
            }
            _state = State.Unsync;
            return true;
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_ahead[0].Size == 0 && _ahead[1].Size == 0 && !ReadChunk(false)) return false;
        foreach (var a in _ahead)
        {
            if (a.Size == 0) continue;
            pkt.MoveFrom(a);
            return true;
        }
        return false;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        var st = Streams[streamIndex];
        int i = st.PacketIndex.Search(ts, flags);
        if (i < 0) return false;
        IO.Seek(st.PacketIndex[i].Pos);
        _frameOffset[st.Id] = (int)st.PacketIndex[i].Timestamp;
        _state = State.Unsync;
        return true;
    }

    public override void Dispose()
    {
        foreach (var a in _ahead) a.Dispose();
        base.Dispose();
    }
}
