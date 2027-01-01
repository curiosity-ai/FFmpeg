// Port of libavcodec/opus/dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using SharpFF.SwResample;
using SharpFF.Util;
using static SharpFF.Codec.Opus.OpusTables;

namespace SharpFF.Codec.Opus
{
    /// <summary>OpusStreamContext: decodes one mono or stereo elementary stream.</summary>
    internal sealed class OpusStream : IDisposable
    {
        private const int Failed = -1;
        // One packet, the samples that were held back before it, and some room for damaged streams
        private const int Capacity = 3 * 5760;

        /// <summary>The first Synced samples come from the previous packet; other streams had less delay than this one.</summary>
        public readonly float[][] Out;
        public int Synced;
        /// <summary>Samples of the current packet, after the synced ones.</summary>
        public int Decoded;
        /// <summary>Samples that the resampler holds back.</summary>
        public int Delayed;
        public OpusFrames Packet;

        private readonly int _channels;
        private readonly OpusSilk _silk;
        private readonly OpusCelt _celt;
        private readonly float[][] _silkOut, _celtOut, _redundancy, _celtDelay;
        private readonly Frame _swrIn = new(), _swrOut = new();
        private Resampler? _swr;
        private int _swrRate, _celtDelayed, _redundancyIndex, _cur;

        private readonly bool _explode;

        public OpusStream(int channels, bool applyPhaseInversion, bool explode)
        {
            _explode = explode;
            _channels = channels;
            (_silk, _celt) = (new(channels), new(channels, applyPhaseInversion));
            Out = Buffers(Capacity);
            (_silkOut, _celtOut, _redundancy, _celtDelay) = (Buffers(960), Buffers(960), Buffers(960), Buffers(960));
            float[][] Buffers(int n) => [new float[n], channels == 2 ? new float[n] : []];
        }

        public void Flush()
        {
            Packet = default;
            Delayed = _celtDelayed = Synced = 0;
            _swr = null;
            _silk.Flush();
            _celt.Flush();
        }

        public void Dispose()
        {
            _swrIn.Dispose();
            _swrOut.Dispose();
        }

        private static void Fade(Span<float> dst, ReadOnlySpan<float> from, ReadOnlySpan<float> to, ReadOnlySpan<float> window)
        {
            for (int i = 0; i < dst.Length; i++) dst[i] = to[i] * window[i] + from[i] * (1.0f - window[i]);
        }

        /// <summary>Finishes the fade to a redundant frame which the resampler delay interrupted.</summary>
        private void FinishRedundancy()
        {
            if (_redundancyIndex == 0) return;
            int n = 120 - _redundancyIndex;
            for (int i = 0; i < _channels; i++)
            {
                var o = Out[i].AsSpan(_cur, n);
                Fade(o, o, _redundancy[i].AsSpan(120 + _redundancyIndex, n), Window2[_redundancyIndex..]);
            }
            _redundancyIndex = 0;
        }

        private void Add(int at, float[][] src, int count)
        {
            for (int i = 0; i < _channels; i++)
            {
                var o = Out[i].AsSpan(at, count);
                TensorPrimitives.Add(o, src[i].AsSpan(0, count), o);
            }
        }

        /// <summary>Runs the resampler and writes to the current output position; no input flushes.</summary>
        private int Resample(int input, int output)
        {
            if (input > 0) for (int i = 0; i < _channels; i++) Bytes.Write(_silkOut[i].AsSpan(0, input), _swrIn.AudioData(i));
            int n = _swr!.ConvertRaw(input > 0 ? _swrIn : null, input, false, _swrOut, output);
            for (int i = 0; i < _channels; i++) Bytes.Read(_swrOut.AudioData(i)[..(n * 4)], Out[i].AsSpan(_cur, n));
            return n;
        }

        /// <summary>opus_flush_resample.</summary>
        private void FlushResampler(int count)
        {
            if (count > 960 || Resample(0, count) != count) throw SharpFFException.InvalidData("Wrong number of flushed samples");
            if (_celtDelayed != 0)
            {
                if (_celtDelayed != count) throw SharpFFException.InvalidData("Wrong number of CELT delay samples.");
                Add(_cur, _celtDelay, count);
                _celtDelayed = 0;
            }
            FinishRedundancy();
            _cur += count;
        }

        /// <summary>opus_init_resample. The filter needs no more lookahead than the initial silence provides.</summary>
        private void InitResampler(int rate)
        {
            ReadOnlySpan<byte> delay = [4, 8, 11, 11, 11], size = [8, 16, 16, 16, 16];
            var layout = _channels == 1 ? ChannelLayout.Mono : ChannelLayout.Stereo;
            if (_swrOut.SampleCount == 0)
            {
                _swrIn.AllocAudio(SampleFormat.FltP, layout, 960, 48000);
                _swrOut.AllocAudio(SampleFormat.FltP, layout, 2880, 48000);
            }
            _swrRate = rate;
            _swr = new(layout, SampleFormat.FltP, rate, layout, SampleFormat.FltP, 48000, new() { FilterSize = size[Packet.Bandwidth] });
            _swr.ConvertRaw(null, delay[Packet.Bandwidth], true, null, 0);
        }

        /// <summary>opus_decode_redundancy.</summary>
        private void DecodeRedundancy(ReadOnlySpan<byte> data, int size)
        {
            var rc = new OpusRangeDecoder(data, size);
            rc.InitRaw(size);
            _celt.Decode(ref rc, _redundancy[0], _redundancy[1], Packet.Stereo ? 2 : 1, 240, 0, CeltBandEnd[Packet.Bandwidth]);
        }

        /// <summary>opus_decode_frame: returns the number of samples written at the current position, or Failed.</summary>
        private int DecodeFrame(ReadOnlySpan<byte> data, int size, int rate)
        {
            int duration = Packet.FrameDuration, samples = duration, delayed = Delayed, coded = Packet.Stereo ? 2 : 1;
            var mode = Packet.Mode;
            var rc = new OpusRangeDecoder(data, size);
            if (mode != OpusMode.Celt)
            {
                if (_swr is null) InitResampler(rate);
                samples = _silk.Decode(ref rc, _silkOut[0], _silkOut[1], Math.Min(Packet.Bandwidth, 2), coded, duration / 48);
                samples = Resample(samples, duration);
                Delayed += duration - samples;
            }
            else _silk.Flush();

            // Redundancy information
            int consumed = rc.Tell, redundancySize = 0;
            bool redundancy = mode == OpusMode.Hybrid && consumed + 37 <= size * 8 ? rc.ReadLog(12) : mode == OpusMode.Silk && consumed + 17 <= size * 8, first = false;
            if (redundancy)
            {
                first = rc.ReadLog(1);
                redundancySize = mode == OpusMode.Hybrid ? (int)rc.ReadUint(256) + 2 : size - (consumed + 7) / 8;
                size -= redundancySize;
                if (size < 0)
                {
                    Log.Error("Invalid redundancy frame size.");
                    return Failed;
                }
                if (first)
                {
                    DecodeRedundancy(data[size..], redundancySize);
                    _celt.Flush();
                }
            }

            if (mode != OpusMode.Celt)
                for (int i = 0; i < _channels; i++) if (_cur + 2880 + 960 > Out[i].Length) throw SharpFFException.InvalidData("too many samples");
            if (mode == OpusMode.Celt)
            {
                if (_celtDelayed != 0)
                {
                    Log.Warn("Spurious CELT delay samples present.");
                    _celtDelayed = 0;
                    if (_explode) return Failed;
                }
                rc.InitRaw(size);
                _celt.Decode(ref rc, Out[0].AsSpan(_cur), _channels == 2 ? Out[1].AsSpan(_cur) : default, coded, duration, 0, CeltBandEnd[Packet.Bandwidth]);
            }
            else if (mode == OpusMode.Hybrid)
            {
                int delay = _celtDelayed, direct = samples - delay;
                if (direct < 0) return Failed;
                Add(_cur, _celtDelay, delay);
                rc.InitRaw(size);
                _celt.Decode(ref rc, _celtOut[0], _celtOut[1], coded, duration, 17, CeltBandEnd[Packet.Bandwidth]);
                Add(_cur + delay, _celtOut, direct);
                _celtDelayed = duration - direct;
                for (int i = 0; i < _channels; i++) _celtOut[i].AsSpan(direct, _celtDelayed).CopyTo(_celtDelay[i]);
            }
            else _celt.Flush();

            FinishRedundancy();
            if (!redundancy) return samples;
            if (delayed > 120) return Failed;
            if (!first)
            {
                _celt.Flush();
                DecodeRedundancy(data[size..], redundancySize);
                int n = 120 - delayed, at = _cur + samples - n;
                for (int i = 0; i < _channels; i++)
                {
                    var o = Out[i].AsSpan(at, n);
                    Fade(o, o, _redundancy[i].AsSpan(120, n), Window2);
                }
                if (delayed != 0) _redundancyIndex = n;
            }
            else
                for (int i = 0; i < _channels; i++)
                {
                    _redundancy[i].AsSpan(0, 120).CopyTo(Out[i].AsSpan(_cur + delayed));
                    var o = Out[i].AsSpan(_cur + 120 + delayed, 120);
                    Fade(o, _redundancy[i].AsSpan(120, 120), o, Window2);
                }
            return samples;
        }

        /// <summary>
        /// opus_decode_subpacket: appends the decoded samples at <paramref name="at"/>, or what the resampler holds back without data.
        /// Returns the number of samples.
        /// </summary>
        public int Decode(ReadOnlySpan<byte> data, int at)
        {
            bool drain = data.IsEmpty, flush = false;
            int rate = Packet.Config < 4 ? 8000 : Packet.Config < 8 ? 12000 : 16000, start = _cur = at;
            if (_swr is not null) flush = drain ? Delayed != 0 : Packet.Mode == OpusMode.Celt || _swrRate != rate;
            if (flush)
            {
                FlushResampler(Delayed);
                _swr = null;
                Delayed = 0;
            }
            if (drain) return _cur - start;
            for (int i = 0; i < Packet.Count; i++)
            {
                int samples = DecodeFrame(data[Packet.Offset[i]..], Packet.Size[i], rate);
                if (samples < 0)
                {
                    if (_explode) throw SharpFFException.InvalidData("Error decoding an Opus frame.");
                    Log.Error("Error decoding an Opus frame.");
                    samples = Packet.FrameDuration;
                    for (int j = 0; j < _channels; j++) Out[j].AsSpan(_cur, samples).Clear();
                }
                _cur += samples;
            }
            return _cur - start;
        }
    }

    /// <summary>The "opus" decoder.</summary>
    internal sealed class OpusDecoder : Decoder
    {
        private readonly bool _applyPhaseInversion;
        private OpusHead _head = new();
        private OpusStream[] _streams = [];
        private float _gain;

        public OpusDecoder(CodecParameters par, CodecOptions options) : base(par, options)
        {
            _applyPhaseInversion = options.GetBool("apply_phase_inv", 1) != 0;
            Par.SampleFormat = SampleFormat.FltP;
            if (Par.SampleRate == 0) Par.SampleRate = 48000;
            Init(par.ExtraData);
            SkipNextSamples(_head.PreSkip); // avctx->delay
        }

        /// <summary>opus_init_streams.</summary>
        private void Init(ReadOnlySpan<byte> header)
        {
            _head = OpusHead.Parse(header, Par.ChannelLayout.Channels);
            Par.ChannelLayout = _head.Layout;
            _gain = _head.Gain != 0 ? (float)Math.Pow(10, _head.Gain / (20.0 * 256)) : 1;
            _streams = new OpusStream[_head.Streams];
            for (int i = 0; i < _streams.Length; i++) _streams[i] = new(i < _head.StereoStreams ? 2 : 1, _applyPhaseInversion, Explode);
        }

        private void FreeStreams()
        {
            foreach (var s in _streams) s.Dispose();
            _streams = [];
        }

        protected override void Dispose(bool disposing)
        {
            FreeStreams();
            base.Dispose(disposing);
        }

        protected override void ResetState()
        {
            foreach (var s in _streams) s.Flush();
        }

        protected override void Decode(Packet packet)
        {
            // A new header starts a new logical stream, decoded from a fresh state
            if (packet.GetSideData(PacketSideDataType.NewExtradata) is { } header)
            {
                FreeStreams();
                Init(header);
            }
            if (packet.Size != 0) DecodePacket(packet);
        }

        protected override void Drain() => DecodePacket(null);

        /// <summary>opus_packet_ends_sequence: what the resampler holds back belongs before the padding.</summary>
        private static bool EndsSequence(Packet p) =>
            (p.Flags & PacketFlags.Eos) != 0 || p.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 8 } sd && BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(4)) != 0;

        /// <summary>opus_decode_packet; null drains.</summary>
        private void DecodePacket(Packet? packet)
        {
            if (_streams.Length == 0) throw SharpFFException.InvalidData("no valid Opus header");
            bool ends = packet is not null && EndsSequence(packet);
            int total = int.MaxValue, coded = 0, at = 0;
            for (int i = 0; i < _streams.Length; i++)
            {
                var s = _streams[i];
                ReadOnlySpan<byte> data = default;
                if (packet is not null)
                {
                    if (!OpusFrames.TryParse(packet.Data[at..], i != _streams.Length - 1, ref s.Packet)) throw SharpFFException.InvalidData("Error parsing the packet header.");
                    int samples = s.Packet.Count * s.Packet.FrameDuration;
                    if (i == 0) coded = samples;
                    else if (samples != coded) throw SharpFFException.InvalidData($"Mismatching coded sample count in substream {i}.");
                    data = packet.PaddedData[at..];
                    at += s.Packet.PacketSize;
                }
                int n = s.Decode(data, s.Synced);
                if (ends) n += s.Decode(default, s.Synced + n);
                s.Decoded = n;
                total = Math.Min(total, n);
            }

            Frame? f = null;
            if (total > 0)
            {
                f = NewFrame();
                f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, total, 48000);
                if (packet is not null) SetTiming(f, packet);
                else f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
                for (int i = 0; i < _head.Maps.Length; i++) WriteChannel(_head.Maps[i], f.AudioData(i), total);
            }
            // keep the extra samples until the other streams have caught up
            foreach (var s in _streams)
            {
                // like in C, the synced samples that did not fit in the frame are lost
                int extra = s.Decoded - total;
                if (extra > 0) foreach (var o in s.Out) if (o.Length > 0) o.AsSpan(s.Synced + total, extra).CopyTo(o);
                s.Synced = extra;
            }
            if (f is not null) Output(f);
        }

        private void WriteChannel(OpusHead.Map map, Span<byte> dst, int count)
        {
            if (map.Stream < 0)
            {
                dst.Clear();
                return;
            }
            ReadOnlySpan<float> src = _streams[map.Stream].Out[map.Channel].AsSpan(0, count);
            // C applies the gain again to copies of a channel, which already has it
            float gain = map.CopyOf >= 0 ? _gain * _gain : _gain;
            if (gain == 1)
            {
                Bytes.Write(src, dst);
                return;
            }
            for (; src.Length >= 8; src = src[8..], dst = dst[32..]) (Vector256.Create(src[..8]) * gain).AsByte().CopyTo(dst);
            for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(dst[(i * 4)..], src[i] * gain);
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterOpus() => CodecRegistry.Add(new DecoderInfo("opus", CodecId.Opus, static (p, o) => new Opus.OpusDecoder(p, o)));
    }
}
