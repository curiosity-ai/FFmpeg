// Port of the DV frame to packet part of libavformat/dv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Codec.Dv;
using SharpFF.Util;

namespace SharpFF.Format.Dv;

/// <summary>DVDemuxContext: splits DV frames into a video packet and PCM audio packets. Audio streams are created when they first appear.</summary>
internal sealed class DvPacketizer(Func<MediaStream> newStream)
{
    /// <summary>Least common multiples of the video frame rate numerators and of the audio sample rates.</summary>
    private const int VideoTimescale = 60000, AudioTimescale = 14112000;
    private const long NoPts = FFConst.NoPts;

    private sealed class AudioPacket
    {
        public MediaStream? Stream;
        public readonly byte[] Data = new byte[8192];
        public int Size, SampleRate, LastSampleRate;
        public long Pts = NoPts, Duration, Position = -1;
    }

    private readonly AudioPacket[] _audio = [new(), new(), new(), new()];
    private long _nextVideo, _nextAudio = NoPts, _first720Audio = NoPts; // first half of the current 720p audio frame

    public DvProfile? Profile { get; set; }
    public MediaStream Video { get; } = MakeVideo(newStream());

    private static ReadOnlySpan<int> Frequencies => [48000, 44100, 32000];

    private static MediaStream MakeVideo(MediaStream st)
    {
        (st.Par.CodecType, st.Par.CodecId, st.StartTime) = (MediaType.Video, CodecId.Dvvideo, 0);
        st.SetTimeBase(1, VideoTimescale);
        return st;
    }

    private static ushort Expand12(int s)
    {
        s = s < 0x800 ? s : s | 0xf000;
        int shift = s >> 8 & 15;
        if (shift is < 2 or > 13) return (ushort)s;
        if (shift < 8)
        {
            shift--;
            return (ushort)(s - 256 * shift << shift);
        }
        shift = 14 - shift;
        return (ushort)((s + 256 * shift + 1 << shift) - 1);
    }

    /// <summary>dv_extract_pack: the position of the first copy of an audio source or video control pack, or -1.</summary>
    private static int FindPack(ReadOnlySpan<byte> frame, byte type)
    {
        for (int c = 0; c < 10; c++)
        {
            int at = c * 12000 + (type == DvProfile.AudioSource
                ? 80 * 6 + 3 + ((c & 1) != 0 ? 0 : 80 * 16 * 3)
                : (c & 1) != 0 ? 80 * 3 + 8 : 80 * 5 + 53);
            if (frame[at] == type) return at;
        }
        return -1;
    }

    /// <summary>dv_audio_slot_empty: a slot without audio has all-FF payloads.</summary>
    private static bool SlotEmpty(ReadOnlySpan<byte> channel, int segments)
    {
        for (int seq = 0; seq < segments; seq++)
            for (int i = 0; i < 9; i++)
                if (channel.Slice(seq * 12000 + 6 * 80 + i * 16 * 80 + 3, 77).ContainsAnyExcept((byte)0xff)) return false;
        return true;
    }

    /// <summary>dv_extract_audio. Erroneous samples are silenced, 12 bit samples expanded to 16 bits.</summary>
    private void ExtractAudio(ReadOnlySpan<byte> frame, int ipcm, bool is12, uint valid)
    {
        var sys = Profile!;
        int half = sys.DifSegments / 2;
        if (ipcm + sys.DifChannels > (is12 ? 2 : 4))
        {
            Log.Error("too many dv pcm frames");
            return;
        }
        int f = 0;
        var shuffle = sys.AudioShuffle;
        for (int chan = 0; chan < sys.DifChannels; chan++)
        {
            uint halves = valid >> (2 * ipcm) & 3;
            var pkt = _audio[ipcm++];
            int size = pkt.Size;
            if (size == 0)
            {
                f += sys.DifSegments * 12000;
                continue;
            }
            Span<byte> pcm = pkt.Data;
            if (halves != 3) pcm[..size].Clear();
            for (int i = 0; i < sys.DifSegments; i++)
            {
                if ((halves & (i >= half ? 2u : 1u)) == 0)
                {
                    f += 12000;
                    continue;
                }
                f += 6 * 80; // DIF segment header
                if (is12 && i == half)
                {
                    // the next stereo channel
                    pkt = _audio[ipcm++];
                    if (pkt.Size == 0) break;
                    pcm = pkt.Data;
                }
                for (int j = 0; j < 9; j++, f += 16 * 80) // 15 video blocks and 1 audio block
                {
                    var d = frame.Slice(f, 80);
                    if (!is12)
                    {
                        int of = shuffle[i * 9 + j];
                        for (int k = 8; k < 80; k += 2, of += sys.AudioStride)
                        {
                            if (of * 2 >= size) break;
                            bool bad = d[k] == 0x80 && d[k + 1] == 0;
                            (pcm[of * 2], pcm[of * 2 + 1]) = (d[k + 1], bad ? (byte)0 : d[k]);
                        }
                        continue;
                    }
                    int left = shuffle[i % half * 9 + j], right = shuffle[(i % half + half) * 9 + j];
                    for (int k = 8; k < 80; k += 3, left += sys.AudioStride, right += sys.AudioStride)
                    {
                        int l = d[k] << 4 | d[k + 2] >> 4, r = d[k + 1] << 4 | d[k + 2] & 15;
                        if (left * 2 >= size) break;
                        BinaryPrimitives.WriteUInt16LittleEndian(pcm[(left * 2)..], l == 0x800 ? (ushort)0 : Expand12(l));
                        BinaryPrimitives.WriteUInt16LittleEndian(pcm[(right * 2)..], r == 0x800 ? (ushort)0 : Expand12(r));
                    }
                }
            }
        }
    }

    private bool HdPackValid(ReadOnlySpan<byte> p)
    {
        var sys = Profile!;
        int freq = p[4] >> 3 & 7, samples = p[1] & 0x3f;
        if (p[0] != DvProfile.AudioSource || (p[3] & 0x3f) != (3 | sys.Dsf << 5) || (p[4] & 7) != 0 || freq >= 3) return false;
        if (sys.Dsf == 0) return freq == 0 && samples is 20 or 22;
        // older FFmpeg muxers allowed 32 and 44.1 kHz in 50 Hz profiles
        return sys.AudioMinSamples[freq] + samples == Frequencies[freq] / 25;
    }

    /// <summary>dv_hd_audio_source: position of the first valid audio source pack of each half, or -1.</summary>
    private int HdAudioSource(ReadOnlySpan<byte> frame, int channel, out uint halves, out uint invalidHalves, out ulong invalidCounts)
    {
        int pack = -1, halfSize = Profile!.DifSegments / 2;
        (halves, invalidHalves, invalidCounts) = (0, 0, 0);
        for (int half = 0; half < 2; half++)
            for (int i = 0; i < halfSize; i++)
            {
                int seq = half * halfSize + i, at = channel + seq * 12000 + 80 * 6 + 3 + ((seq & 1) != 0 ? 0 : 3 * 16 * 80);
                var p = frame.Slice(at, 5);
                if (!HdPackValid(p)) continue;
                int mode = p[2] & 15;
                if (mode == 15) // explicitly invalid audio block, ST 370 table 19
                {
                    invalidHalves |= 1u << half;
                    invalidCounts |= 1UL << (Profile.Dsf != 0 ? 24 : p[1] & 0x3f); // all 50 Hz packs describe the same duration
                    continue;
                }
                if (mode != half) continue;
                invalidHalves &= ~(1u << half);
                if (pack >= 0 && (((p[1] ^ frame[pack + 1]) & 0x3f) != 0 || ((p[4] ^ frame[pack + 4]) & 0x38) != 0)) return -1;
                pack = at;
                halves |= 1u << half;
                break;
            }
        return pack;
    }

    /// <summary>dv_extract_audio_info: returns the mask of the audio slots with data and their sizes in bytes.</summary>
    private int AudioInfo(ReadOnlySpan<byte> frame, int first, ref uint valid, Span<int> sizes, out bool is12)
    {
        var sys = Profile!;
        Span<int> packs = [-1, -1, -1, -1];
        int hdSamples = -1, channelSize = sys.DifSegments * 12000;
        uint invalidSlots = 0;
        ulong invalidCounts = 0;
        is12 = false;
        if (sys.IsHd)
        {
            for (int ch = 0; ch < sys.DifChannels; ch++)
            {
                int pack = HdAudioSource(frame, ch * channelSize, out uint halves, out uint invalidHalves, out ulong counts);
                if (pack < 0)
                {
                    if (invalidHalves != 3) continue;
                    invalidSlots |= 1u << (first + ch);
                    if (_audio[first + ch].Stream is not null) invalidCounts |= counts;
                    continue;
                }
                // 60 Hz tracks share a sample count; at 50 Hz, the legacy rates all give the same duration
                if (sys.Dsf == 0 && hdSamples >= 0 && hdSamples != (frame[pack + 1] & 0x3f)) continue;
                hdSamples = frame[pack + 1] & 0x3f;
                packs[first + ch] = pack;
                valid |= halves << (2 * (first + ch));
            }
            // without a count in the second picture, use the duration of the first, at the standard 48 kHz
            if (first != 0 && hdSamples < 0 && _first720Audio != NoPts)
            {
                int samples = (int)MathUtil.Rescale(_nextAudio - _first720Audio, 48000, AudioTimescale);
                if (sys.Dsf != 0 ? samples == 1920 : samples is 1600 or 1602) hdSamples = samples - sys.AudioMinSamples[0];
            }
            // audio that is explicitly marked invalid still provides the cadence
            if (hdSamples < 0 && BitOperations.PopCount(invalidCounts) == 1) hdSamples = BitOperations.TrailingZeroCount(invalidCounts);
        }
        else
        {
            int pack = FindPack(frame, DvProfile.AudioSource);
            if (pack < 0) return 0;
            int freq = frame[pack + 4] >> 3 & 7, stype = frame[pack + 3] & 0x1f, quant = frame[pack + 4] & 7;
            if (freq >= 3)
            {
                Log.Error($"Unrecognized audio sample rate index ({freq})");
                return 0;
            }
            if (quant > 1) return 0;
            if (stype > 3)
            {
                Log.Error($"stype {stype} is invalid");
                return 0;
            }
            int pairs = stype switch { 0 => 1, 1 => 0, 2 => 2, _ => 4 };
            if (pairs == 1 && quant != 0 && freq == 2) pairs = 2;
            valid = 0xff;
            if (stype == 2 && quant == 0 && sys.DifChannels == 2 && SlotEmpty(frame[channelSize..], sys.DifSegments))
            {
                if (_audio[1].Stream is not null) valid &= ~(3u << 2); // silence an established pair
                else pairs = 1;
            }
            packs[..pairs].Fill(pack);
            is12 = quant != 0;
        }

        int mask = 0;
        for (int i = 0; i < 4; i++)
        {
            var a = _audio[i];
            int samples, rate;
            if (packs[i] >= 0)
            {
                int index = frame[packs[i] + 4] >> 3 & 7;
                rate = Frequencies[index];
                samples = sys.AudioMinSamples[index] + (frame[packs[i] + 1] & 0x3f);
            }
            else
            {
                // an established silent slot follows the cadence of its sibling
                if (hdSamples < 0 || a.Stream is null || i < first || i >= first + sys.DifChannels
                    || (invalidSlots >> i & 1) == 0 && !SlotEmpty(frame[((i - first) * channelSize)..], sys.DifSegments)) continue;
                rate = sys.Dsf != 0 ? a.SampleRate : 48000;
                samples = sys.Dsf != 0 ? rate / 25 : sys.AudioMinSamples[0] + hdSamples;
            }
            sizes[i] = 4 * samples;
            if (a.Stream is null)
            {
                var st = a.Stream = newStream();
                st.SetTimeBase(1, AudioTimescale);
                (st.Par.CodecType, st.Par.CodecId, st.Par.ChannelLayout, st.StartTime) = (MediaType.Audio, CodecId.Pcm_s16le, ChannelLayout.Stereo, 0);
                (st.Par.BitRate, st.Par.SampleRate, a.LastSampleRate, a.Size) = (2 * rate * 16, rate, rate, 0);
            }
            a.SampleRate = rate;
            mask |= 1 << i;
        }
        return mask;
    }

    /// <summary>avpriv_dv_get_packet: the next audio packet of the last frame; false when there is none.</summary>
    public bool GetAudio(Packet pkt)
    {
        foreach (var a in _audio)
        {
            if (a.Stream is null || a.Size == 0) continue;
            pkt.CopyFrom(a.Data.AsSpan(0, a.Size));
            (pkt.StreamIndex, pkt.Flags, pkt.Pts, pkt.Duration, pkt.Position) = (a.Stream.Index, PacketFlags.Key, a.Pts, a.Duration, a.Position);
            a.Size = 0;
            if (a.LastSampleRate != a.SampleRate)
            {
                var d = new byte[8]; // AV_SIDE_DATA_PARAM_CHANGE_SAMPLE_RATE
                d[0] = 4;
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), a.SampleRate);
                pkt.SetSideData(PacketSideDataType.ParamChange, d);
                a.LastSampleRate = a.SampleRate;
            }
            return true;
        }
        return false;
    }

    /// <summary>avpriv_dv_produce_packet: takes a frame, fills the video packet (if wanted) and queues the audio.</summary>
    public void Produce(Packet? pkt, ReadOnlySpan<byte> frame, long position)
    {
        var sys = Profile = DvProfile.Find(null, Profile, frame, frame.Length);
        if (sys is null || frame.Length < sys.FrameSize) throw SharpFFException.InvalidData("invalid DV frame");
        var audioBase = new Rational(1, AudioTimescale);

        // the second 720p picture carries the stereo pairs 2 and 3
        bool is720 = sys.Height == 720;
        int first = is720 && (frame[1] & 0x0C) == 0 ? 2 : 0;
        uint valid = 0;
        Span<int> sizes = stackalloc int[4];
        sizes.Clear();
        int mask = AudioInfo(frame, first, ref valid, sizes, out bool is12);
        long pts = NoPts, duration = 0;
        if (mask != 0)
        {
            int firstAudio = BitOperations.TrailingZeroCount(mask);
            duration = MathUtil.RescaleQ(sizes[firstAudio] / 4, new Rational(1, _audio[firstAudio].SampleRate), audioBase);
            if (first != 0 && _first720Audio != NoPts) pts = _first720Audio;
            else
            {
                long video = MathUtil.RescaleQ(_nextVideo, Video.TimeBase, audioBase);
                // an audio frame spans both 720p pictures (SMPTE 370M 3.1.4)
                if (first != 0) video -= MathUtil.RescaleQ(1, sys.TimeBase, audioBase);
                // keep the samples continuous, but start again after a discontinuity
                pts = _nextAudio == NoPts || Math.Abs(video - _nextAudio) >= duration ? video : _nextAudio;
                _nextAudio = pts + duration;
            }
            _first720Audio = is720 && first == 0 ? pts : NoPts;
        }
        else
        {
            // end of a 720p audio frame without audio in either picture
            if (first != 0 && _first720Audio == NoPts) _nextAudio = NoPts;
            _first720Audio = NoPts;
        }
        for (int i = 0; i < 4; i++)
        {
            var a = _audio[i];
            if ((mask >> i & 1) == 0) a.Size = 0;
            else (a.Position, a.Size, a.Pts, a.Duration) = (position, sizes[i], pts, duration);
        }
        if (mask != 0) ExtractAudio(frame, first, is12, valid);
        if (pkt is null) return;

        Video.AvgFrameRate = Video.Par.FrameRate = sys.FrameRate;
        int control = FindPack(frame, DvProfile.VideoControl);
        Video.SampleAspectRatio = control >= 0 && DvProfile.Is169(frame[4] & 7, frame[control..]) ? sys.Sar169 : sys.Sar43;
        Video.Par.BitRate = sys.BitRate;
        pkt.CopyFrom(frame[..sys.FrameSize]);
        (pkt.Position, pkt.StreamIndex, pkt.Pts) = (position, Video.Index, _nextVideo);
        pkt.Flags |= PacketFlags.Key;
        pkt.Duration = MathUtil.RescaleQ(1, sys.TimeBase, Video.TimeBase);
        _nextVideo += pkt.Duration;
    }

    /// <summary>ff_dv_ts_reset.</summary>
    public void Reset(long ts)
    {
        _nextVideo = ts;
        _first720Audio = NoPts;
        _nextAudio = Profile is null || Profile.Height == 720 || _audio[0].Stream is not { } st ? NoPts : MathUtil.RescaleQ(ts, Video.TimeBase, st.TimeBase);
        foreach (var a in _audio) a.Size = 0;
    }
}
