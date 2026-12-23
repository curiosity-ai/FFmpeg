// Port of decode_frame / decode_frame_adu of libavcodec/mpegaudiodec_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.MpegAudio;

internal sealed class MpegAudioDecoder : Decoder
{
    private readonly MpaDecoder _s;
    private readonly bool _fixed;

    /// <param name="fixedPoint">mp1 and mp2, the default decoders of layers I and II: 16 bit output.</param>
    public MpegAudioDecoder(CodecParameters par, CodecOptions options, bool fixedPoint = false) : base(par, options)
    {
        _fixed = fixedPoint;
        _s = new MpaDecoder(fixedPoint) { Detect = Detect };
        _s.AduMode = par.CodecId == CodecId.Mp3adu;
        Par.SampleFormat = fixedPoint ? SampleFormat.S16P : SampleFormat.FltP;
    }

    protected override void ResetState() => _s.Flush();

    protected override void Decode(Packet packet)
    {
        int at = 0;
        bool first = true;
        while (at < packet.Size)
        {
            var frame = NewFrame();
            try
            {
                int used = _s.AduMode ? DecodeAdu(packet.PaddedData, packet.Size, frame) : DecodeOne(packet.PaddedData[at..], packet.Size - at, frame);
                if (frame.SampleCount == 0) Recycle(frame);
                else
                {
                    if (first) SetTiming(frame, packet);
                    else frame.Duration = packet.Duration;
                    frame.IsKey = true;
                    Output(frame);
                }
                at += used;
                first = false;
            }
            catch
            {
                Recycle(frame);
                throw;
            }
        }
    }

    private int DecodeOne(ReadOnlySpan<byte> data, int size, Frame frame)
    {
        int skipped = 0, total = size;
        while (size > 0 && data[0] == 0)
        {
            data = data[1..];
            size--;
            skipped++;
        }
        if (size < 4) throw FFmpegException.InvalidData("MPEG audio packet too small");
        uint header = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (header >> 8 == 0x544147) return size + skipped; // "TAG"
        if (MpaHeader.Decode(header, out _s.Hdr) != 0) throw FFmpegException.InvalidData("Header missing");
        UpdateParameters();
        if (_s.Hdr.FrameSize <= 4) throw FFmpegException.InvalidData("incomplete frame");
        size = Math.Min(size, _s.Hdr.FrameSize);
        if (!DecodeFrame(data, size, frame))
        {
            if (size == total) throw FFmpegException.InvalidData("Error while decoding MPEG audio frame.");
            Log.Error("Error while decoding MPEG audio frame.");
        }
        return size + skipped;
    }

    private int DecodeAdu(ReadOnlySpan<byte> data, int size, Frame frame)
    {
        if (size < 4) throw FFmpegException.InvalidData("Packet is too small");
        if (MpaHeader.Decode(BinaryPrimitives.ReadUInt32BigEndian(data) | 0xffe00000, out _s.Hdr) < 0) throw FFmpegException.InvalidData("Invalid frame header");
        UpdateParameters();
        if (!DecodeFrame(data, size, frame)) throw FFmpegException.InvalidData("Error while decoding MPEG audio frame.");
        return size;
    }

    private void UpdateParameters()
    {
        Par.SampleRate = _s.Hdr.SampleRate;
        if (Par.ChannelLayout.Channels != _s.Hdr.Channels || Par.ChannelLayout.Mask == 0)
            Par.ChannelLayout = _s.Hdr.Channels == 1 ? ChannelLayout.Mono : ChannelLayout.Stereo;
        if (Par.BitRate == 0) Par.BitRate = _s.Hdr.BitRate;
        Par.FrameSize = _s.Hdr.Samples;
        Par.SeekPreroll = Math.Max(Par.SeekPreroll, SeekPreroll(_s.Hdr));
    }

    /// <summary>seek_preroll: synthesis history, IMDCT overlap and the bit reservoir reach.</summary>
    private static int SeekPreroll(in MpaHeader h)
    {
        const int synthHistory = 512 - 32, imdctOverlap = 576;
        if (h.Layer != 3) return synthHistory;
        int reach = h.Lsf ? 255 : 511, sideInfo = h.Lsf ? (h.Channels == 1 ? 9 : 17) : h.Channels == 1 ? 17 : 32;
        int minFrame = MpaTables.BitrateTab[((h.Lsf ? 3 : 0) + 2) * 15 + 1] * 144000 / (h.SampleRate << (h.Lsf ? 1 : 0));
        int minData = minFrame - 4 - 2 - sideInfo;
        return synthHistory + imdctOverlap + (reach + minData - 1) / minData * (h.Lsf ? 576 : 1152);
    }

    private bool DecodeFrame(ReadOnlySpan<byte> data, int size, Frame frame)
    {
        int slots = _s.DecodeSubbands(data, size);
        if (slots < 0) return false;
        int samples = _s.Hdr.Samples;
        frame.AllocAudio(Par.SampleFormat, Par.ChannelLayout, samples, Par.SampleRate);
        for (int ch = 0; ch < _s.Hdr.Channels; ch++)
        {
            var dst = frame.AudioData(ch);
            if (!_fixed) _s.Synthesize(ch, slots, dst);
            else if (_s.Hdr.Layer != 3) _s.SynthesizeFixed(ch, slots, dst);
            else Layer3To16(ch, slots, dst);
        }
        return true;
    }

    /// <summary>
    /// Layer III in a stream that is declared as layer I or II (the parser normally changes the codec to mp3, which has a float decoder).
    /// The fixed-point layer III decoder is not ported: this rounds the float result, so it differs from C by about one unit of 16 bits.
    /// </summary>
    private void Layer3To16(int ch, int slots, Span<byte> dst)
    {
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(slots * 128);
        _s.Synthesize(ch, slots, bytes);
        for (int i = 0; i < slots * 32; i++)
            BinaryPrimitives.WriteInt16LittleEndian(dst[(2 * i)..], (short)Math.Clamp(MathF.Round(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(4 * i)) * 32768), -32768, 32767));
        System.Buffers.ArrayPool<byte>.Shared.Return(bytes);
    }
}
