// Port of decode_frame_mp3on4 of libavcodec/mpegaudiodec_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Codec.MpegAudio;

/// <summary>MP3onMP4: up to five MPEG audio layer III frames of one or two channels in a packet.</summary>
internal sealed class Mp3On4Decoder : Decoder
{
    private const int HeaderSize = 4, MaxCodedFrameSize = 1792, FrameSamples = 1152;

    private readonly MpaDecoder[] _dec;
    private readonly bool _fixed;
    private readonly uint _syncWord;
    private readonly byte[] _offsets;

    public Mp3On4Decoder(CodecParameters par, CodecOptions options, bool fixedPoint) : base(par, options)
    {
        if (par.ExtraData.Length < 2) throw SharpFFException.InvalidData("Codec extradata missing or too short.");
        Mpeg4AudioConfig.TryParse(par.ExtraData, true, out var cfg);
        if (cfg.ChannelConfig is < 1 or > 7) throw SharpFFException.InvalidData("Invalid channel config number.");
        (_offsets, ulong mask) = cfg.ChannelConfig switch
        {
            1 => (new byte[] { 0 }, 0x4UL),
            2 => ([0], 0x3UL),
            3 => ([2, 0], 0x7UL),
            4 => ([2, 0, 3], 0x107UL),
            5 => ([2, 0, 3], 0x607UL),
            6 => ([2, 0, 4, 3], 0x60FUL),
            _ => ([2, 0, 6, 4, 3], 0x63FUL),
        };
        _fixed = fixedPoint;
        _syncWord = cfg.SampleRate < 16000 ? 0xffe00000 : 0xfff00000;
        _dec = new MpaDecoder[_offsets.Length];
        for (int i = 0; i < _dec.Length; i++) _dec[i] = new MpaDecoder(fixedPoint) { Detect = Detect, AduMode = true };
        Par.ChannelLayout = ChannelLayout.FromMask(mask);
        Par.SampleFormat = fixedPoint ? SampleFormat.S16P : SampleFormat.FltP;
    }

    protected override void ResetState()
    {
        foreach (var d in _dec) d.Flush();
    }

    protected override void Decode(Packet packet)
    {
        int len = packet.Size, at = 0, channels = Par.ChannelLayout.Channels, ch = 0, total = 0;
        if (len < HeaderSize) throw SharpFFException.InvalidData("Packet is too small");
        var data = packet.PaddedData;
        var frame = NewFrame();
        try
        {
            frame.AllocAudio(Par.SampleFormat, Par.ChannelLayout, FrameSamples, Par.SampleRate);
            long bitRate = 0;
            for (int fr = 0; fr < _dec.Length; fr++)
            {
                var buf = data[at..];
                int size = Math.Min(Math.Min(BinaryPrimitives.ReadUInt16BigEndian(buf) >> 4, len), MaxCodedFrameSize);
                var m = _dec[fr];
                if (size < HeaderSize) throw SharpFFException.InvalidData("Frame size smaller than header size");
                if (MpaHeader.Decode((BinaryPrimitives.ReadUInt32BigEndian(buf) & 0x000fffff) | _syncWord, out m.Hdr) < 0) throw SharpFFException.InvalidData("Bad header, discard block");
                int n = m.Hdr.Channels, offset = _offsets[fr];
                if (ch + n > channels || offset + n > channels) throw SharpFFException.InvalidData("frame channel count exceeds codec channel count");
                ch += n;
                int slots = m.DecodeSubbands(buf, size);
                if (slots < 0)
                {
                    Log.Error($"failed to decode channel {ch}");
                    for (int i = 0; i < n; i++) frame.AudioData(offset + i).Clear();
                    slots = FrameSamples / 32;
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        var dst = frame.AudioData(offset + i);
                        if (_fixed) m.SynthesizeFixed(i, slots, dst); else m.Synthesize(i, slots, dst);
                    }
                }
                total += slots * 32 * n;
                at += size;
                len -= size;
                bitRate += m.Hdr.BitRate;
            }
            if (ch != channels) throw SharpFFException.InvalidData("failed to decode all channels");
            Par.BitRate = bitRate;
            Par.SampleRate = frame.SampleRate = _dec[0].Hdr.SampleRate;
            frame.SampleCount = total / channels;
            SetTiming(frame, packet);
            frame.IsKey = true;
        }
        catch
        {
            Recycle(frame);
            throw;
        }
        Output(frame);
    }
}
