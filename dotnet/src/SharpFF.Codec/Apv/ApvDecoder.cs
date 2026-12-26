// Port of libavcodec/apv_decode.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Apv;

internal sealed class ApvDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    private const int MasteringType = 11, ContentLightType = 14;

    private static readonly PixelFormat[,] s_formats =
    {
        { PixelFormat.Gray10le, PixelFormat.Gray12le, PixelFormat.Gray14le, PixelFormat.Gray16le },
        { PixelFormat.None, PixelFormat.None, PixelFormat.None, PixelFormat.None },
        { PixelFormat.Yuv422p10le, PixelFormat.Yuv422p12le, PixelFormat.Yuv422p14le, PixelFormat.Yuv422p16le },
        { PixelFormat.Yuv444p10le, PixelFormat.Yuv444p12le, PixelFormat.Yuv444p14le, PixelFormat.Yuv444p16le },
        { PixelFormat.Yuva444p10le, PixelFormat.Yuva444p12le, PixelFormat.None, PixelFormat.Yuva444p16le },
    };

    private readonly ApvFrameHeader _header = new();
    private readonly ApvDsp _dsp = new();
    private readonly short[] _coeff = new short[128];
    /// <summary>From metadata units; they belong to the next frame.</summary>
    private SideData? _mastering, _light;

    public override int References => 0;
    public override (int Width, int Height) CodedSize => (MathUtil.Align(Par.Width, 16), MathUtil.Align(Par.Height, 16));

    protected override void Decode(Packet packet)
    {
        var rest = ApvFrameHeader.Open(packet.Data);
        // C reads all units before it decodes the first one
        for (var r = rest; !r.IsEmpty;)
        {
            var unit = ApvFrameHeader.NextUnit(ref r, out int type);
            if (type == ApvUnit.PrimaryFrame) _header.Read(unit);
            else if (type == ApvUnit.Metadata) ReadMetadata(unit, false);
        }
        bool decoded = false;
        while (!rest.IsEmpty)
        {
            var unit = ApvFrameHeader.NextUnit(ref rest, out int type);
            if (type == ApvUnit.Metadata) ReadMetadata(unit, true);
            else if (type == ApvUnit.PrimaryFrame)
            {
                if (decoded) throw SharpFFException.NotSupported("APV: multiple primary frames in a packet");
                decoded = true;
                _header.Read(unit);
                DecodeFrame(packet, packet.Data.Length - rest.Length - unit.Length);
            }
        }
    }

    protected override void ResetState() => _mastering = _light = null;

    private void DecodeFrame(Packet packet, int unitOffset)
    {
        var h = _header;
        (Par.Profile, Par.Level) = (h.Profile, h.Level);
        if ((h.BitDepth & 1) != 0) throw SharpFFException.NotSupported($"APV: bit depth {h.BitDepth}");
        var format = s_formats[h.ChromaFormat, (h.BitDepth - 10) >> 1];
        if (format == PixelFormat.None) throw SharpFFException.NotSupported("APV: YUVA444P14");
        (Par.Width, Par.Height, Par.PixelFormat) = (h.Width, h.Height, format);
        Par.SampleAspectRatio = new(1, 1);
        (Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace) = (h.ColorPrimaries, h.TransferCharacteristics, h.MatrixCoefficients);
        Par.ColorRange = h.FullRange ? ColorRange.Jpeg : ColorRange.Mpeg;
        Par.ChromaLocation = 3; // AVCHROMA_LOC_TOPLEFT

        var f = NewFrame();
        try
        {
            f.AllocVideo(format, MathUtil.Align(h.Width, 16), MathUtil.Align(h.Height, 16), pool: Pictures);
            (f.Width, f.Height) = (h.Width, h.Height);
            var d = PixelFormats.Get(format);
            var data = packet.PaddedData[unitOffset..];
            bool ok = true;
            for (int t = 0; t < h.TileCols * h.TileRows; t++)
                for (int c = 0; c < h.Components; c++)
                    ok &= DecodeTile(f, data, t, c, c is 0 ? 0 : d.Log2ChromaW, c is 0 ? 0 : d.Log2ChromaH);
            if (!ok) throw SharpFFException.InvalidData("APV: decode errors in tiles");
            Images.ImageUtil.SetProps(f, Par);
            SetTiming(f, packet);
            f.Flags |= FrameFlags.Key;
            f.PictureType = PictureType.I;
            if (_mastering is not null) (f.SideData ??= []).Add(_mastering);
            if (_light is not null) (f.SideData ??= []).Add(_light);
            _mastering = _light = null;
        }
        catch
        {
            Recycle(f);
            throw;
        }
        Output(f);
    }

    /// <summary>apv_decode_tile_component.</summary>
    private bool DecodeTile(Frame f, ReadOnlySpan<byte> unit, int tile, int c, int shiftW, int shiftH)
    {
        var h = _header;
        int i = tile * 4 + c, col = tile % h.TileCols, row = tile / h.TileCols;
        int mbWidth = (h.Width + 15) >> 4, mbHeight = (h.Height + 15) >> 4;
        int startX = col * h.TileWidth, endX = Math.Min(startX + h.TileWidth, mbWidth);
        int startY = row * h.TileHeight, endY = Math.Min(startY + h.TileHeight, mbHeight);
        int blocksX = 2 >> shiftW, blocksY = 2 >> shiftH;
        _dsp.Prepare(h.QMatrix.AsSpan(c * 64, 64), h.BitDepth, h.TileQp[i]);
        var bits = new ApvBits(unit[h.TileOffset[i]..], h.TileSize[i]);
        var state = new ApvEntropyState();
        ref readonly var plane = ref f.Planes[c];
        int stride = plane.Stride;
        var pixels = plane.Buffer!.Array;
        var coeff = _coeff.AsSpan();
        for (int my = startY; my < endY; my++)
            for (int mx = startX; mx < endX; mx++)
            {
                int o = plane.Offset + (my * 8 * blocksY) * stride + mx * 16 * blocksX;
                for (int by = 0; by < blocksY; by++)
                    for (int bx = 0; bx < blocksX; bx++)
                    {
                        coeff[..64].Clear();
                        if (!ApvEntropy.DecodeBlock(coeff, ref bits, ref state)) return false;
                        _dsp.Transquant(pixels.AsSpan(o + by * 8 * stride + bx * 16, 7 * stride + 16), stride, coeff);
                    }
            }
        return true;
    }

    /// <summary>cbs_apv_read_metadata and apv_decode_metadata.</summary>
    private void ReadMetadata(ReadOnlySpan<byte> unit, bool use)
    {
        var br = new BitReader(unit);
        br.Skip(32);
        long left = br.Read(32);
        for (int p = 0; p < 8; p++)
        {
            int type = ReadExtended(ref br, ref left), size = ReadExtended(ref br, ref left);
            // C counts with 32 bit unsigned
            if (left < 0) left += 1L << 32;
            if (size > left || br.BitsLeft < 8L * size) throw SharpFFException.InvalidData("APV: invalid metadata");
            var d = unit[(br.Position >> 3)..];
            int read = size;
            switch (type)
            {
                case 4 when size < 1 || d[0] == 0xff && size < 2:
                case 170 when size < 16:
                    throw SharpFFException.InvalidData("APV: invalid metadata");
                case 5:
                    read = 24;
                    if (d.Length < read) throw SharpFFException.InvalidData("APV: truncated metadata");
                    if (use) _mastering = Mastering(d);
                    break;
                case 6:
                    read = 4;
                    if (d.Length < read) throw SharpFFException.InvalidData("APV: truncated metadata");
                    if (use)
                    {
                        var b = new byte[8];
                        b[0] = d[1]; b[1] = d[0];
                        b[4] = d[3]; b[5] = d[2];
                        _light = new(ContentLightType, b);
                    }
                    break;
                case 10 when d[..size].ContainsAnyExcept((byte)0xff):
                    throw SharpFFException.InvalidData("APV: invalid metadata");
            }
            br.Skip(8 * read);
            left -= size;
            if (left == 0) break;
        }
    }

    private static int ReadExtended(ref BitReader br, ref long left)
    {
        int v = 0;
        while (br.BitsLeft >= 8)
        {
            int b = (int)br.Read(8);
            left--;
            v += b;
            if (b != 0xff) return v;
        }
        throw SharpFFException.InvalidData("APV: truncated metadata");
    }

    /// <summary>AVMasteringDisplayMetadata.</summary>
    private static SideData Mastering(ReadOnlySpan<byte> d)
    {
        var m = new byte[88];
        void Put(int i, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(4 * i), v);
        for (int i = 0; i < 8; i++)
        {
            Put(2 * i, BinaryPrimitives.ReadUInt16BigEndian(d[(2 * i)..]));
            Put(2 * i + 1, 1 << 16);
        }
        Put(16, BinaryPrimitives.ReadUInt32BigEndian(d[20..]));
        Put(17, 1 << 14);
        Put(18, BinaryPrimitives.ReadUInt32BigEndian(d[16..]));
        Put(19, 1 << 8);
        Put(20, 1);
        Put(21, 1);
        return new(MasteringType, m);
    }
}
