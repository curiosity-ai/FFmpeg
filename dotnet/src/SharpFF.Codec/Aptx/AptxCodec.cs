// Port of libavcodec/aptxenc.c, aptxdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SharpFF.Util;

namespace SharpFF.Codec.Aptx;

/// <summary>State of the stereo codec: aptX (4 bytes for 4 samples of both channels) or aptX HD (6 bytes).</summary>
internal sealed class AptxState(bool hd)
{
    public readonly bool Hd = hd;
    public readonly int BlockSize = hd ? 6 : 4;
    public readonly AptxChannel Left = new(hd ? AptxTables.Hd : AptxTables.Standard), Right = new(hd ? AptxTables.Hd : AptxTables.Standard);
    public readonly int[] Samples = new int[4 * AptxQmfTree.MaxGroups];
    private int _sync;

    /// <summary>aptx_check_parity: the parity of all subbands is even, except once every 8 blocks.</summary>
    public bool ParityIsWrong()
    {
        int eighth = _sync == 7 ? 1 : 0;
        _sync = _sync + 1 & 7;
        return (Left.Parity ^ Right.Parity ^ eighth) != 0;
    }
}

internal sealed class AptxDecoder : Decoder
{
    private readonly AptxState _s;
    private bool _incomplete;

    public AptxDecoder(CodecParameters par, CodecOptions o, bool hd) : base(par, o)
    {
        if (par.ChannelLayout.Channels != 2) throw SharpFFException.InvalidData("aptX needs two channels");
        _s = new(hd);
        Par.SampleFormat = SampleFormat.S32P;
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        int groups = pkt.Size / _s.BlockSize;
        if (groups == 0) throw SharpFFException.InvalidData("incomplete aptX block");
        var f = NewFrame();
        f.AllocAudio(SampleFormat.S32P, ChannelLayout.Unspecified(2), 4 * groups, Par.SampleRate); // C sets only the number of channels
        ReadOnlySpan<byte> src = pkt.Data;
        for (int done = 0, n; done < groups; done += n)
        {
            n = Math.Min(groups - done, AptxQmfTree.MaxGroups);
            if (!DecodeBlocks(src.Slice(done * _s.BlockSize, n * _s.BlockSize), n))
            {
                Recycle(f);
                throw SharpFFException.InvalidData("aptX synchronization lost");
            }
            Synthesize(_s.Left, f.AudioData(0).Slice(16 * done, 16 * n), n);
            Synthesize(_s.Right, f.AudioData(1).Slice(16 * done, 16 * n), n);
        }
        _incomplete = pkt.Size % _s.BlockSize != 0;
        SetTiming(f, pkt);
        f.IsKey = true;
        Output(f);
    }

    /// <summary>As in C, the bytes after the last block are an error of their own, after the frame.</summary>
    protected override bool DecodeRest()
    {
        if (!_incomplete) return false;
        _incomplete = false;
        throw SharpFFException.InvalidData("incomplete aptX block");
    }

    private bool DecodeBlocks(ReadOnlySpan<byte> src, int groups)
    {
        var s = _s;
        for (int n = 0; n < groups; n++, src = src[s.BlockSize..])
        {
            DecodeChannel(s.Left, s.Hd ? src[0] << 16 | src[1] << 8 | src[2] : BinaryPrimitives.ReadUInt16BigEndian(src), n);
            DecodeChannel(s.Right, s.Hd ? src[3] << 16 | src[4] << 8 | src[5] : BinaryPrimitives.ReadUInt16BigEndian(src[2..]), n);
            if (s.ParityIsWrong()) return false;
        }
        return true;
    }

    private void DecodeChannel(AptxChannel c, int code, int n)
    {
        c.NextDither();
        c.Unpack(code, _s.Hd);
        c.Update();
        var bands = c.Qmf.Bands;
        (bands[0][n], bands[1][n], bands[2][n], bands[3][n]) = (c.Low.Reconstructed, c.MidLow.Reconstructed, c.MidHigh.Reconstructed, c.High.Reconstructed);
    }

    private void Synthesize(AptxChannel c, Span<byte> dst, int groups)
    {
        c.Qmf.Synthesize(_s.Samples, groups);
        for (int i = 0; dst.Length >= 4; dst = dst[4..]) BinaryPrimitives.WriteInt32LittleEndian(dst, _s.Samples[i++] << 8);
    }
}

internal sealed class AptxEncoder : Encoder
{
    public static readonly int[] Rates = [8000, 16000, 24000, 32000, 44100, 48000];
    private readonly AptxState _s;

    public AptxEncoder(CodecParameters par, Rational tb, CodecOptions o, bool hd) : base(par, tb, o)
    {
        if (par.ChannelLayout.Channels != 2) throw SharpFFException.InvalidData("aptX needs two channels");
        _s = new(hd);
        Par.CodecId = hd ? CodecId.Aptx_hd : CodecId.Aptx;
        Par.SampleFormat = SampleFormat.S32P;
        Par.BitRate = Pcm.AudioUtil.BitRateOption(o);
        if (Par.FrameSize == 0 || Par.FrameSize % 4 != 0) Par.FrameSize = 1024;
    }

    protected override void Encode(Frame f)
    {
        // The last frame is padded with silence to a whole block; the packet says how much of it to drop.
        int groups = (f.SampleCount + 3) / 4, padding = 4 * groups - f.SampleCount;
        var pkt = NewPacket();
        var dst = pkt.Alloc(groups * _s.BlockSize);
        for (int done = 0, n; done < groups; done += n)
        {
            n = Math.Min(groups - done, AptxQmfTree.MaxGroups);
            Analyze(_s.Left, f.AudioData(0)[(16 * done)..], n);
            Analyze(_s.Right, f.AudioData(1)[(16 * done)..], n);
            EncodeBlocks(dst.Slice(done * _s.BlockSize, n * _s.BlockSize), n);
        }
        (pkt.Pts, pkt.Dts, pkt.Flags) = (f.Pts, f.Pts, PacketFlags.Key);
        pkt.Duration = f.Duration != 0 ? f.Duration : Time(f.SampleCount);
        if (padding > 0)
        {
            pkt.Duration = Math.Min(pkt.Duration, Time(f.SampleCount + padding));
            var side = new byte[10];
            BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(4), padding);
            pkt.SetSideData(PacketSideDataType.SkipSamples, side);
        }
        Output(pkt);
    }

    private long Time(int samples) => MathUtil.RescaleQ(samples, new(1, Par.SampleRate), TimeBase);

    private void Analyze(AptxChannel c, ReadOnlySpan<byte> src, int groups)
    {
        var samples = _s.Samples.AsSpan(0, 4 * groups);
        int i = 0;
        for (; i < samples.Length && src.Length >= 4; src = src[4..]) samples[i++] = BinaryPrimitives.ReadInt32LittleEndian(src) >> 8;
        samples[i..].Clear();
        c.Qmf.Analyze(_s.Samples, groups);
    }

    private void EncodeBlocks(Span<byte> dst, int groups)
    {
        var s = _s;
        AptxChannel left = s.Left, right = s.Right;
        for (int n = 0; n < groups; n++, dst = dst[s.BlockSize..])
        {
            left.Quantize(n);
            right.Quantize(n);
            if (s.ParityIsWrong()) InsertSync();
            left.Update();
            right.Update();
            int a = left.Pack(s.Hd), b = right.Pack(s.Hd);
            if (s.Hd)
            {
                BinaryPrimitives.WriteUInt16BigEndian(dst, (ushort)(a >> 8));
                dst[2] = (byte)a;
                BinaryPrimitives.WriteUInt16BigEndian(dst[3..], (ushort)(b >> 8));
                dst[5] = (byte)b;
            }
            else BinaryPrimitives.WriteUInt32BigEndian(dst, (uint)(a << 16 | b));
        }
    }

    /// <summary>aptx_insert_sync: changes the code with the smallest quantization error to get the desired parity.</summary>
    private void InsertSync()
    {
        AptxChannel l = _s.Left, r = _s.Right;
        var min = r.MidLow;
        foreach (var b in (ReadOnlySpan<AptxBand>)[r.MidHigh, r.Low, r.High, l.MidLow, l.MidHigh, l.Low, l.High])
            if (b.Error < min.Error) min = b;
        min.Quantized = min.ParityChange;
    }
}
