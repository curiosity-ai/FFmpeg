// Port of the IPU decoder in libavcodec/mpeg12dec.c and of libavcodec/ipu_parser.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    private short[]? _ipuBlock;

    /// <summary>ipu_decode_init.</summary>
    private void InitIpu()
    {
        Par.PixelFormat = PixelFormat.Yuv420p;
        _ipuBlock = new short[64];
        for (int i = 0; i < 64; i++) _intraMatrix[DecoderIdct.Permute(_idct, i)] = _chromaIntraMatrix[DecoderIdct.Permute(_idct, i)] = Mpeg12Data.DefaultIntraMatrix[i];
    }

    /// <summary>ipu_decode_frame: an intra picture of the PlayStation 2 image processing unit.</summary>
    private void DecodeIpu(Packet packet)
    {
        int width = Par.Width, height = Par.Height;
        if (packet.Size * 8L < (width + 15) / 16 * ((height + 15) / 16) * (2L + 3 * 4 + 2 * 2 + 2 * 6)) throw SharpFFException.InvalidData("packet too small");
        var f = NewFrame();
        try
        {
            f.AllocVideo(PixelFormat.Yuv420p, MathUtil.Align(width, 16), MathUtil.Align(height, 16), pool: Pictures);
            (f.Width, f.Height) = (width, height);
            Images.ImageUtil.SetProps(f, Par);
            var br = new BitReader(packet.PaddedData, packet.Size);
            int flags = (int)br.Read(8);
            (_intraDcPrecision, _qScaleType, _intraVlcFormat, _alternateScan) = (flags & 3, (flags & 0x40) != 0, (flags & 0x20) != 0, (flags & 0x10) != 0);
            DecoderIdct.PermuteScan(_idct, _alternateScan ? Mpeg12Data.AlternateVerticalScan : Mpeg12Data.ZigZag, _scan);
            _lastDc.AsSpan().Fill(128 << _intraDcPrecision);
            _qscale = 1;
            var block = _ipuBlock.AsSpan(0, 64);
            for (int y = 0; y < height; y += 16)
                for (int x = 0; x < width; x += 16)
                {
                    if ((x | y) != 0 && !br.ReadBit()) throw SharpFFException.InvalidData("invalid macroblock address");
                    bool quant = !br.ReadBit();
                    if (quant && !br.ReadBit()) throw SharpFFException.InvalidData("invalid macroblock type");
                    if ((flags & 4) != 0) br.Skip(1);
                    if (quant) _qscale = ReadQscale(ref br);
                    for (int n = 0; n < 6; n++)
                    {
                        block.Clear();
                        if (!((flags & 0x80) != 0 ? Mpeg12Vlc.DecodeMpeg1Intra(ref br, _intraMatrix, _scan, _lastDc, block, n, _qscale) : DecodeMpeg2Intra(ref br, block, n)))
                            throw SharpFFException.InvalidData("damaged block");
                        ref var p = ref f.Planes[n < 4 ? 0 : n - 3];
                        int o = n < 4 ? (y + (n >> 1) * 8) * p.Stride + x + (n & 1) * 8 : (y >> 1) * p.Stride + (x >> 1);
                        PutIdct(block, p.Buffer!.Array.AsSpan(p.Offset + o), p.Stride);
                    }
                }
            br.AlignToByte();
            if (br.BitsLeft != 32) throw SharpFFException.InvalidData("invalid size");
        }
        catch
        {
            Recycle(f);
            throw;
        }
        SetTiming(f, packet);
        Output(f);
    }
}

internal sealed class IpuParser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private uint _state;

    public IpuParser() => (PictureType, Duration) = (PictureType.None, 1);

    public override void Reset()
    {
        _combiner.Reset();
        _state = 0;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int next = input.IsEmpty ? 0 : int.MaxValue;
        for (int i = 0; i < input.Length; i++)
        {
            _state = _state << 8 | input[i];
            if (_state != 0x1b0) continue;
            next = i + 1;
            break;
        }
        frame = _combiner.Combine(input, next, out int consumed);
        return consumed;
    }
}
