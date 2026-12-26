// Port of libavformat/wvdec.c and wv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

public sealed class WavPackDemuxer : Demuxer
{
    private const int HeaderSize = 32, BlockLimit = 1 << 20;
    private const uint MonoFlag = 4, InitialBlock = 1 << 11, FinalBlock = 1 << 12, DsdFlag = 0x80000000;
    private static ReadOnlySpan<int> Rates => [6000, 8000, 9600, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000, 192000, -1];

    private readonly byte[] _header = new byte[HeaderSize];
    private byte[] _multi = [];
    private int _blockSize, _rate, _chan, _bpp;
    private uint _version, _totalSamples, _blockIndex, _samples, _flags, _mask;
    private bool _multichannel, _parsed;
    private long _pos, _tagStart;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> b) =>
        b.Length > 32 && b.StartsWith("wvpk"u8) && BinaryPrimitives.ReadUInt32LittleEndian(b[4..]) is >= 24 and <= BlockLimit && BinaryPrimitives.ReadUInt16LittleEndian(b[8..]) is >= 0x402 and <= 0x410 ? 100 : 0;

    /// <summary>wv_read_block_header; false at the end of the file.</summary>
    private bool ReadBlockHeader()
    {
        _pos = IO.Position;
        if (_tagStart != 0 && _pos >= _tagStart) return false;
        if (IO.ReadExact(_header) != HeaderSize) return false;
        ReadOnlySpan<byte> h = _header;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]);
        if (!h.StartsWith("wvpk"u8) || size is < 24 or > BlockLimit) throw SharpFFException.InvalidData("Invalid block header.");
        _blockSize = (int)size - 24;
        _version = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
        _totalSamples = BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
        _blockIndex = BinaryPrimitives.ReadUInt32LittleEndian(h[16..]);
        _samples = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        _flags = BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
        if (_version is < 0x402 or > 0x410) throw SharpFFException.NotSupported($"WV version 0x{_version:X3}");
        if (_samples == 0) return true;

        bool dsd = (_flags & DsdFlag) != 0, mono = (_flags & MonoFlag) != 0;
        uint rateX = dsd ? 4u : 1;
        int bpp = dsd ? 0 : ((int)(_flags & 3) + 1) << 3, chan = mono ? 1 : 2, rate = Rates[(int)(_flags >> 23) & 0xF];
        uint mask = mono ? 4u : 3;
        _multichannel = (_flags & (InitialBlock | FinalBlock)) != (InitialBlock | FinalBlock);
        if (_multichannel) (chan, mask) = (_chan, _mask);
        if ((rate == -1 || chan == 0 || dsd) && !_parsed)
        {
            if (!IO.CanSeek) throw SharpFFException.InvalidData("Cannot determine additional parameters");
            long start = IO.Position, end = start + _blockSize;
            while (IO.Position < end && !IO.Eof)
            {
                int id = IO.ReadByte();
                long n = ((id & 0x80) != 0 ? IO.ReadU24LE() : IO.ReadByte()) << 1;
                if ((id & 0x40) != 0) n--;
                switch (id & 0x3F)
                {
                    case 0xD:
                        if (n <= 1) throw SharpFFException.InvalidData("Insufficient channel information");
                        chan = IO.ReadByte();
                        switch (n - 2)
                        {
                            case >= 0 and <= 3: mask = ReadMask((int)n - 1); break;
                            case 4 or 5:
                                IO.Skip(1);
                                chan = (chan | (IO.ReadByte() & 0xF) << 8) + 1;
                                mask = ReadMask((int)n - 3);
                                break;
                            default: throw SharpFFException.InvalidData($"Invalid channel info size {n}");
                        }
                        break;
                    case 0xE:
                        if (n <= 1) throw SharpFFException.InvalidData("Invalid DSD block");
                        rateX = 1u << (IO.ReadByte() & 0x1F);
                        IO.Skip(n - 1);
                        break;
                    case 0x27: rate = (int)IO.ReadU24LE(); break;
                    default: if (n > 0) IO.Skip(n); break;
                }
                if ((id & 0x40) != 0) IO.Skip(1);
            }
            if (rate == -1 || (ulong)rate * rateX >= int.MaxValue) throw SharpFFException.InvalidData("Cannot determine custom sampling rate");
            IO.Seek(start);
        }
        if (_bpp == 0) _bpp = bpp;
        if (_chan == 0) _chan = chan;
        if (_mask == 0) _mask = mask;
        if (_rate == 0) _rate = (int)(rate * rateX);
        if (_flags != 0 && bpp != _bpp) throw SharpFFException.InvalidData($"Bits per sample differ, this block: {bpp}, header block: {_bpp}");
        if (_flags != 0 && !_multichannel && chan != _chan) throw SharpFFException.InvalidData($"Channels differ, this block: {chan}, header block: {_chan}");
        if (_flags != 0 && rate != -1 && !dsd && rate * rateX != _rate) throw SharpFFException.InvalidData($"Sampling rate differ, this block: {rate * rateX}, header block: {_rate}");
        return true;
    }

    private uint ReadMask(int bytes)
    {
        uint v = 0;
        for (int i = 0; i < bytes; i++) v |= (uint)IO.ReadByte() << (8 * i);
        return v;
    }

    public override void ReadHeader()
    {
        while (true)
        {
            if (!ReadBlockHeader()) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
            if (_samples != 0) break;
            IO.Skip(_blockSize);
        }
        var st = NewStream();
        var par = st.Par;
        par.ExtraData = [(byte)_version, (byte)(_version >> 8)];
        (par.CodecType, par.CodecId, par.SampleRate, par.BitsPerCodedSample) = (MediaType.Audio, CodecId.Wavpack, _rate, _bpp);
        if (_mask != 0) par.ChannelLayout = ChannelLayout.FromMask(_mask);
        if ((_flags & DsdFlag) != 0) par.SampleFormat = SampleFormat.Dsd;
        if (_rate <= 0) throw SharpFFException.InvalidData("invalid sample rate");
        st.SetTimeBase(1, _rate);
        st.StartTime = 0;
        if (_totalSamples != 0xFFFFFFFF) st.Duration = _totalSamples;
        if (!IO.CanSeek) return;
        long cur = IO.Position;
        _tagStart = Id3.ReadApe(IO, Metadata, NewStream);
        if (Metadata.Count == 0) Id3.ReadV1(IO, Metadata);
        IO.Seek(cur);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (IO.Eof || _parsed && !ReadBlockHeader()) return false;
        long pos = _pos;
        if ((_flags & FinalBlock) != 0)
        {
            var d = pkt.Alloc(_blockSize + HeaderSize);
            _header.CopyTo(d);
            if (IO.ReadExact(d[HeaderSize..]) != _blockSize) throw SharpFFException.InvalidData("truncated block");
        }
        else
        {
            int size = 0;
            while (true)
            {
                int need = size + HeaderSize + _blockSize;
                if (_multi.Length < need) Array.Resize(ref _multi, (int)BitOperations.RoundUpToPowerOf2((uint)need));
                _header.CopyTo(_multi, size);
                int got = IO.ReadExact(_multi.AsSpan(size + HeaderSize, _blockSize));
                if (got != _blockSize) { if (size == 0) throw SharpFFException.InvalidData("truncated block"); return false; }
                size = need;
                if ((_flags & FinalBlock) != 0) break;
                if (!ReadBlockHeader()) return false;
            }
            pkt.CopyFrom(_multi.AsSpan(0, size));
        }
        _parsed = true;
        (pkt.StreamIndex, pkt.Position, pkt.Pts) = (0, pos, _blockIndex);
        if (_samples > int.MaxValue) Log.Warn($"Too many samples in block: {_samples}");
        else pkt.Duration = _samples;
        return true;
    }
}
