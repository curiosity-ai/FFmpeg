// Port of the simple studio profile headers of libavcodec/mpeg4videodec.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

internal sealed partial class Mpeg4Header
{
    /// <summary>studio_profile.</summary>
    public bool Studio;
    /// <summary>Set by the video object layer; 0 before.</summary>
    public int StudioBits;
    public bool Rgb, QScaleType, ResetDc;
    /// <summary>1: 4:2:0 (not allowed), 2: 4:2:2, 3: 4:4:4.</summary>
    public int ChromaFormat, DctPrecision, IntraDcPrecision;
    /// <summary>In raster order.</summary>
    public readonly ushort[] StudioLuma = new ushort[64], StudioChroma = new ushort[64];

    public static void NextStudioCode(ref BitReader gb)
    {
        gb.AlignToByte();
        while (gb.BitsLeft >= 24 && gb.Peek(24) != 1) gb.Skip(8);
    }

    private int StudioVol(ref BitReader gb)
    {
        gb.Skip(4);
        Shape = (int)gb.Read(2);
        gb.Skip(5);
        if (Shape != RectShape)
        {
            Log.Error("MPEG-4 Studio profile non rectangular shape");
            return Invalid;
        }
        bool rgb = gb.ReadBit();
        int format = (int)gb.Read(2);
        if (format < 2 || rgb && format == 2) return Invalid;
        int bits = (int)gb.Read(4);
        if (bits != 10)
        {
            Log.Error($"MPEG-4 Studio profile bit-depth {bits}");
            return Invalid;
        }
        if (rgb != Rgb || ChromaFormat != format) SizeChanged = true;
        (StudioBits, Rgb, ChromaFormat) = (bits, rgb, format);
        gb.Skip(1);
        int w = (int)gb.Read(14);
        gb.Skip(1);
        int h = (int)gb.Read(14);
        gb.Skip(1);
        if (w != 0 && h != 0)
        {
            if (Width != 0 && Height != 0 && (Width != w || Height != h)) SizeChanged = true;
            (Width, Height) = (w, h);
        }
        int aspect = (int)gb.Read(4);
        Par.SampleAspectRatio = aspect == 15 ? new((int)gb.Read(8), (int)gb.Read(8)) : new(Mpeg4Tables.PixelAspect[2 * aspect], Mpeg4Tables.PixelAspect[2 * aspect + 1]);
        gb.Skip(4 + 16 + 16 + 16 + 3 + 11 + 1 + 16);
        LowDelay = gb.ReadBit();
        MpegQuant = gb.ReadBit();
        NextStudioCode(ref gb);
        QuantMatrixExtension(ref gb);
        return 0;
    }

    /// <summary>decode_studio_vop_header.</summary>
    private int StudioVop(ref BitReader gb)
    {
        ResetDc = false;
        if (StudioBits == 0)
        {
            Log.Error("Missing VOL header");
            return Invalid;
        }
        if (gb.BitsLeft <= 32) return 0;
        gb.Skip(4 * 17 + 4 + 10 + 2);
        PictType = (PictureType)((int)PictureType.I + (int)gb.Read(2));
        if (gb.ReadBit())
        {
            gb.Skip(2);
            ProgressiveFrame = !gb.ReadBit();
        }
        if (PictType == PictureType.I) ResetDc = gb.ReadBit();
        AlternateScan = gb.ReadBit();
        gb.Skip(1);
        DctPrecision = (int)gb.Read(2);
        IntraDcPrecision = (int)gb.Read(2);
        QScaleType = gb.ReadBit();
        for (int i = 0; i < 64; i++) StudioLuma[i] = StudioChroma[i] = (ushort)Mpeg4Tables.DefaultIntraMatrix[i];
        NextStudioCode(ref gb);
        QuantMatrixExtension(ref gb);
        return 0;
    }

    /// <summary>extension_and_user_data of the layer and plane headers, read_quant_matrix_ext.</summary>
    private void QuantMatrixExtension(ref BitReader gb)
    {
        if (gb.Peek(32) != 0x1B8) return;
        gb.Skip(32);
        if (gb.Read(4) != 3) return;
        for (int m = 0; m < 4; m++)
        {
            if (!gb.ReadBit()) continue;
            if (gb.BitsLeft < 64 * 8) return;
            for (int i = 0; i < 64; i++)
            {
                ushort v = (ushort)gb.Read(8);
                int j = Mpeg12Data.ZigZag[i];
                if (m == 0) StudioLuma[j] = StudioChroma[j] = v;
                else if (m == 2) StudioChroma[j] = v;
            }
        }
        NextStudioCode(ref gb);
    }
}
