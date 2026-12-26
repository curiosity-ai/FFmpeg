// Port of libavcodec/opus/parse.{c,h} (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec
{
    public static class OpusPacket
    {
        /// <summary>Samples at 48 kHz in an Opus packet, from its TOC; -1 if invalid.</summary>
        public static int Samples(ReadOnlySpan<byte> d)
        {
            if (d.IsEmpty || (d[0] & 3) == 3 && d.Length < 2) return -1;
            int frames = (d[0] & 3) switch { 0 => 1, 3 => d[1] & 0x3f, _ => 2 };
            int samples = frames * Opus.OpusFrames.Duration(d[0] >> 3);
            return samples > 5760 ? -1 : samples; // at most 120 ms
        }
    }
}

namespace SharpFF.Codec.Opus
{
    internal enum OpusMode { Silk, Hybrid, Celt }

    /// <summary>OpusPacket: the frames of one (sub-)packet.</summary>
    internal struct OpusFrames
    {
        private const int MaxFrameSize = 1275, MaxFrames = 48;

        [InlineArray(MaxFrames)]
        public struct Ints { private int _e; }

        public int PacketSize, Config, Count, FrameDuration, Bandwidth;
        public bool Stereo;
        public OpusMode Mode;
        public Ints Offset, Size;

        /// <summary>ff_opus_frame_duration.</summary>
        public static int Duration(int config) =>
            config < 12 ? (config & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 } : config < 16 ? 480 << (config & 1) : 120 << (config & 3);

        /// <summary>xiph_lacing_16bit: a 1 or 2 byte length, -1 at the end of the data.</summary>
        private static int Length(ReadOnlySpan<byte> d, ref int at, int end)
        {
            if (at >= end) return -1;
            int v = d[at++];
            if (v < 252) return v;
            return at >= end ? -1 : v + 4 * d[at++];
        }

        /// <summary>ff_opus_parse_packet.</summary>
        public static bool TryParse(ReadOnlySpan<byte> d, bool selfDelimiting, ref OpusFrames p)
        {
            if (Parse(d, selfDelimiting, ref p)) return true;
            p = default;
            return false;
        }

        private static bool Parse(ReadOnlySpan<byte> d, bool selfDelimiting, ref OpusFrames p)
        {
            int end = d.Length, at = 1;
            if (end < 1) return false;
            int code = d[0] & 3;
            p.Stereo = (d[0] & 4) != 0;
            p.Config = d[0] >> 3;
            if (code >= 2 && end < 2) return false;
            int bytes, padding = 0;
            switch (code)
            {
                case 0:
                case 1:
                    int n = code + 1;
                    p.Count = n;
                    if (selfDelimiting)
                    {
                        int len = Length(d, ref at, end);
                        if (len < 0 || n * len > end - at) return false;
                        end = at + n * len;
                    }
                    bytes = end - at;
                    if (bytes % n != 0 || bytes / n > MaxFrameSize) return false;
                    p.Offset[0] = at;
                    p.Offset[1] = at + bytes / n;
                    p.Size[0] = p.Size[1] = bytes / n;
                    break;
                case 2:
                    p.Count = 2;
                    bytes = Length(d, ref at, end);
                    if (bytes < 0) return false;
                    if (selfDelimiting)
                    {
                        int len = Length(d, ref at, end);
                        if (len < 0 || len + bytes > end - at) return false;
                        end = at + bytes + len;
                    }
                    p.Offset[0] = at;
                    p.Size[0] = bytes;
                    bytes = end - at - bytes;
                    if (bytes is < 0 or > MaxFrameSize) return false;
                    p.Offset[1] = at + p.Size[0];
                    p.Size[1] = bytes;
                    break;
                default:
                    int flags = d[at++], count = p.Count = flags & 0x3f;
                    if (count is 0 or > MaxFrames) return false;
                    if ((flags & 0x40) != 0)
                    {
                        // xiph_lacing_full
                        for (int next = 255; next == 255; padding += next == 255 ? 254 : next)
                        {
                            if (at >= end) return false;
                            next = d[at++];
                        }
                        if (padding > end - at) return false;
                    }
                    if ((flags & 0x80) != 0)
                    {
                        // VBR: the size of the last frame is implicit
                        int total = 0;
                        for (int i = 0; i < count - 1; i++)
                        {
                            bytes = Length(d, ref at, end);
                            if (bytes < 0) return false;
                            total += p.Size[i] = bytes;
                        }
                        if (selfDelimiting)
                        {
                            int len = Length(d, ref at, end);
                            if (len < 0 || len + total + padding > end - at) return false;
                            end = at + total + len + padding;
                        }
                        bytes = end - at - padding;
                        if (total > bytes) return false;
                        p.Size[count - 1] = bytes - total;
                    }
                    else
                    {
                        if (selfDelimiting)
                        {
                            bytes = Length(d, ref at, end);
                            if (bytes < 0 || count * bytes + padding > end - at) return false;
                            end = at + count * bytes + padding;
                        }
                        else
                        {
                            bytes = end - at - padding;
                            if (bytes % count != 0 || bytes / count > MaxFrameSize) return false;
                            bytes /= count;
                        }
                        for (int i = 0; i < count; i++) p.Size[i] = bytes;
                    }
                    p.Offset[0] = at;
                    for (int i = 1; i < count; i++) p.Offset[i] = p.Offset[i - 1] + p.Size[i - 1];
                    break;
            }
            p.PacketSize = end;

            p.FrameDuration = Duration(p.Config);
            if (p.FrameDuration * p.Count > 5760) return false;
            if (p.Config < 12) (p.Mode, p.Bandwidth) = (OpusMode.Silk, p.Config >> 2);
            else if (p.Config < 16) (p.Mode, p.Bandwidth) = (OpusMode.Hybrid, p.Config >= 14 ? 4 : 3);
            else
            {
                p.Mode = OpusMode.Celt;
                p.Bandwidth = (p.Config - 16) >> 2;
                if (p.Bandwidth != 0) p.Bandwidth++; // no medium band
            }
            return true;
        }
    }

    /// <summary>OpusParseContext: the OpusHead header.</summary>
    internal sealed class OpusHead
    {
        /// <summary>ChannelMap; Stream is -1 for a silent channel and CopyOf -1 for a channel with data of its own.</summary>
        public readonly record struct Map(int Stream, int Channel, int CopyOf);

        public int Streams, StereoStreams, PreSkip, Gain;
        public Map[] Maps = [];
        public ChannelLayout Layout;

        /// <summary>ff_opus_parse_extradata; <paramref name="channels"/> is used without a header.</summary>
        public static OpusHead Parse(ReadOnlySpan<byte> d, int channels)
        {
            var h = new OpusHead();
            int mapType = 0;
            if (d.IsEmpty)
            {
                if (channels > 2) throw SharpFFException.InvalidArgument("Multichannel configuration without extradata.");
                channels = channels == 1 ? 1 : 2;
            }
            else
            {
                if (d.Length < 19) throw SharpFFException.InvalidData($"Invalid extradata size: {d.Length}");
                if (d[8] > 15) throw SharpFFException.NotSupported($"Extradata version {d[8]}");
                channels = d[9];
                if (channels == 0) throw SharpFFException.InvalidData("Zero channel count specified in the extradata");
                h.PreSkip = BinaryPrimitives.ReadUInt16LittleEndian(d[10..]);
                h.Gain = BinaryPrimitives.ReadInt16LittleEndian(d[16..]);
                mapType = d[18];
            }

            ReadOnlySpan<byte> map = [0, 1];
            if (mapType == 0)
            {
                if (channels > 2) throw SharpFFException.InvalidData("Channel mapping 0 is only specified for up to 2 channels");
                h.Layout = channels == 1 ? ChannelLayout.Mono : ChannelLayout.Stereo;
                (h.Streams, h.StereoStreams) = (1, channels - 1);
            }
            else if (mapType is 1 or 2 or 255)
            {
                if (d.Length < 21 + channels) throw SharpFFException.InvalidData($"Invalid extradata size: {d.Length}");
                (h.Streams, h.StereoStreams) = (d[19], d[20]);
                if (h.Streams == 0 || h.StereoStreams > h.Streams || h.Streams + h.StereoStreams > 255)
                    throw SharpFFException.InvalidData($"Invalid stream/stereo stream count: {h.Streams}/{h.StereoStreams}");
                if (mapType == 1)
                {
                    if (channels > 8) throw SharpFFException.InvalidData("Channel mapping 1 is only specified for up to 8 channels");
                    h.Layout = Vorbis.VorbisDecoder.Layout(channels);
                }
                else if (mapType == 2)
                {
                    int order = (int)Math.Sqrt(channels) - 1, extra = channels - (order + 1) * (order + 1);
                    if (extra is not (0 or 2)) throw SharpFFException.InvalidData("Channel mapping 2 is only specified for channel counts which can be written as (n + 1)^2 or (n + 1)^2 + 2 for nonnegative integer n");
                    if (channels > 227) throw SharpFFException.InvalidData("Too many channels");
                    h.Layout = ChannelLayout.Ambisonic(order, extra != 0 ? 3u : 0);
                }
                else h.Layout = ChannelLayout.Unspecified(channels);
                map = d.Slice(21, channels);
            }
            else throw SharpFFException.NotSupported($"Mapping type {mapType}");

            h.Maps = new Map[channels];
            for (int i = 0; i < channels; i++)
            {
                int idx = map[Reorder(i)], copy = -1;
                if (idx == 255)
                {
                    h.Maps[i] = new(-1, 0, -1);
                    continue;
                }
                if (idx >= h.Streams + h.StereoStreams) throw SharpFFException.InvalidData($"Invalid channel map for output channel {i}: {idx}");
                for (int j = 0; j < i && copy < 0; j++) if (map[Reorder(j)] == idx) copy = j;
                h.Maps[i] = idx < 2 * h.StereoStreams ? new(idx / 2, idx & 1, copy) : new(idx - h.StereoStreams, 0, copy);
            }
            return h;

            int Reorder(int i) => mapType == 1 ? Vorbis.VorbisTables.ChannelOffsets[(channels - 1) * 8 + i] : i;
        }
    }
}
