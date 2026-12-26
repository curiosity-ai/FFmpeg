// Port of libavformat/ttaenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Aac;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>True Audio. The frames follow a table of their sizes, so they are kept until the end.</summary>
internal sealed class TtaMuxer : Muxer
{
    public override bool TsNegative => false;

    private readonly MemoryStream _frames = new(), _sizes = new();
    private uint _samples;
    private int _frameSize;
    private bool _last;

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != CodecId.Tta) throw SharpFFException.InvalidArgument("tta: needs one stream of codec tta");
        var par = Streams[0].Par;
        if (par.ExtraData.Length is > 0 and < 22) throw SharpFFException.InvalidData("Invalid TTA extradata");
        if (par.SampleRate > 0x7FFFFF) throw SharpFFException.InvalidArgument("Sample rate too large");
        _frameSize = par.SampleRate * 256 / 245;
        Streams[0].SetTimeBase(1, par.SampleRate);
    }

    public override void WritePacket(Packet pkt)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, pkt.Size);
        _sizes.Write(size);
        _frames.Write(pkt.Data);
        _samples += (uint)pkt.Duration;
        if (_frameSize == pkt.Duration) return;
        if (_last) throw SharpFFException.InvalidData("Invalid frame durations");
        _last = true;
    }

    public override void WriteTrailer()
    {
        var par = Streams[0].Par;
        Span<byte> h = stackalloc byte[22];
        "TTA1"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], par.ExtraData.Length > 0 ? BinaryPrimitives.ReadUInt16LittleEndian(par.ExtraData.AsSpan(4)) : (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], (ushort)par.ChannelLayout.Channels);
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], (ushort)par.BitsPerRawSample);
        BinaryPrimitives.WriteInt32LittleEndian(h[10..], par.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], _samples);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], ~Crc.Crc32IeeeLe.Update(uint.MaxValue, h[..18]));
        IO.Write(h);
        var sizes = _sizes.GetBuffer().AsSpan(0, (int)_sizes.Length);
        IO.Write(sizes);
        IO.WriteU32LE(~Crc.Crc32IeeeLe.Update(uint.MaxValue, sizes));
        IO.Write(_frames.GetBuffer().AsSpan(0, (int)_frames.Length));
        TagWriter.WriteApe(IO, Metadata);
    }
}
