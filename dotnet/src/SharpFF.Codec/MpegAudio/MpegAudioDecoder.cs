// Port of decode_frame / decode_frame_adu of libavcodec/mpegaudiodec_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.MpegAudio;

internal sealed class MpegAudioDecoder : Decoder
{
    private readonly MpaDecoder _s;
    private readonly bool _fixed;
    private const int AhxSize = 1044;
    private readonly byte[]? _ahx;

    /// <param name="fixedPoint">mp1, mp2, mp3 and mp3adu instead of the decoders that end in float: 16 bit output.</param>
    public MpegAudioDecoder(CodecParameters par, CodecOptions options, bool fixedPoint = false) : base(par, options)
    {
        _fixed = fixedPoint;
        _s = new MpaDecoder(fixedPoint) { Detect = Detect };
        if (par.CodecId == CodecId.Ahx)
        {
            if (par.SampleRate <= 0) throw SharpFFException.InvalidData("Sample rate must be set for AHX");
            _ahx = new byte[AhxSize + FFConst.InputPadding];
        }
        _s.AduMode = par.CodecId == CodecId.Mp3adu;
        Par.SampleFormat = fixedPoint ? SampleFormat.S16P : SampleFormat.FltP;
    }

    protected override void ResetState() => _s.Flush();

    protected override void Decode(Packet packet)
    {
        int at = 0, size = packet.Size;
        bool first = true;
        var data = packet.PaddedData;
        if (_ahx is not null && size < AhxSize)
        {   // the bitstream filter ahx_to_mp2
            data[..size].CopyTo(_ahx);
            _ahx.AsSpan(size).Clear();
            data = _ahx;
            size = AhxSize;
        }
        while (at < size)
        {
            var frame = NewFrame();
            try
            {
                int used = _s.AduMode ? DecodeAdu(data, size, frame) : DecodeOne(data[at..], size - at, frame);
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
        if (size < 4) throw SharpFFException.InvalidData("MPEG audio packet too small");
        uint header = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (header >> 8 == 0x544147) return size + skipped; // "TAG"
        if (MpaHeader.Decode(header, out _s.Hdr) != 0) throw SharpFFException.InvalidData("Header missing");
        UpdateParameters();
        if (_s.Hdr.FrameSize <= 4) throw SharpFFException.InvalidData("incomplete frame");
        size = Math.Min(size, _s.Hdr.FrameSize);
        if (!DecodeFrame(data, size, frame))
        {
            if (size == total) throw SharpFFException.InvalidData("Error while decoding MPEG audio frame.");
            Log.Error("Error while decoding MPEG audio frame.");
        }
        return size + skipped;
    }

    private int DecodeAdu(ReadOnlySpan<byte> data, int size, Frame frame)
    {
        if (size < 4) throw SharpFFException.InvalidData("Packet is too small");
        if (MpaHeader.Decode(BinaryPrimitives.ReadUInt32BigEndian(data) | 0xffe00000, out _s.Hdr) < 0) throw SharpFFException.InvalidData("Invalid frame header");
        UpdateParameters();
        if (!DecodeFrame(data, size, frame)) throw SharpFFException.InvalidData("Error while decoding MPEG audio frame.");
        return size;
    }

    private void UpdateParameters()
    {
        if (_ahx is null) Par.SampleRate = _s.Hdr.SampleRate;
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
            else _s.SynthesizeFixed(ch, slots, dst);
        }
        return true;
    }
}
