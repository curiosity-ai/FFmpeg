// Port of the exported side data of libavcodec/mpegutils.c, libavutil/motion_vector.h and libavutil/video_enc_params.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>-export_side_data mvs and venc_params: motion vectors and quantisers of the macroblocks as side data of the frame.</summary>
internal static class SideDataExport
{
    private const int MotionVectors = 8, VideoEncParams = 19, VectorSize = 40, HeaderSize = 64, BlockSize = 20;
    private const int T16x8 = 1 << 4, T8x16 = 1 << 5, T8x8 = 1 << 6, Interlaced = 1 << 7;
    public const int H264 = 1, Mpeg2 = 2;

    private static bool Has(CodecOptions o, string name) => o.TryGetValue("export_side_data", out var s) && s.Contains(name);
    public static bool WantsVectors(CodecOptions o) => Has(o, "mvs") || o.TryGetValue("flags2", out var f) && f.Contains("export_mvs");
    public static bool WantsQuantisers(CodecOptions o) => Has(o, "venc_params");

    /// <summary>One 16x16 block for each macroblock.</summary>
    /// <param name="qscale">Starts at the first macroblock.</param>
    public static void AddQuantisers(Frame f, int type, int qp, int chroma0, int chroma1, ReadOnlySpan<byte> qscale, int width, int height, int stride, int scale = 1)
    {
        var data = new byte[HeaderSize + BlockSize * width * height];
        Span<byte> d = data;
        BinaryPrimitives.WriteInt32LittleEndian(d, width * height);
        BinaryPrimitives.WriteInt64LittleEndian(d[8..], HeaderSize);
        BinaryPrimitives.WriteInt64LittleEndian(d[16..], BlockSize);
        BinaryPrimitives.WriteInt32LittleEndian(d[24..], type);
        BinaryPrimitives.WriteInt32LittleEndian(d[28..], qp);
        for (int i = 0; i < 2; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(d[(40 + 4 * i)..], chroma0);
            BinaryPrimitives.WriteInt32LittleEndian(d[(48 + 4 * i)..], chroma1);
        }
        d = d[HeaderSize..];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++, d = d[BlockSize..])
            {
                BinaryPrimitives.WriteInt32LittleEndian(d, 16 * x);
                BinaryPrimitives.WriteInt32LittleEndian(d[4..], 16 * y);
                BinaryPrimitives.WriteInt32LittleEndian(d[8..], 16);
                BinaryPrimitives.WriteInt32LittleEndian(d[12..], 16);
                BinaryPrimitives.WriteInt32LittleEndian(d[16..], qscale[y * stride + x] * scale - qp);
            }
        (f.SideData ??= []).Add(new(VideoEncParams, data));
    }

    /// <summary>ff_print_debug_info and ff_mpv_export_qp_table for the decoders built on MpegEncContext.</summary>
    public static void Add(Frame f, MpvCtx s, MpvPicture p, bool vectors, bool quantisers)
    {
        int o = 2 * s.MbStride + 1;
        if (vectors) AddVectors(f, Types(p.MbType, o), s.MbWidth, s.MbHeight, s.MbStride, Pack(p.MotionVal[0]), Pack(p.MotionVal[1]), s.B8Stride, 1, 1 + s.QuarterSample, 1 << 12, 1 << 13);
        if (quantisers) AddQuantisers(f, Mpeg2, 0, 0, 0, Array.ConvertAll(p.QscaleTable, static q => (byte)q).AsSpan(o), s.MbWidth, s.MbHeight, s.MbStride, 2);
    }

    private static int[] Types(uint[] t, int from)
    {
        var r = new int[t.Length - from];
        for (int i = 0; i < r.Length; i++) r[i] = (int)t[from + i];
        return r;
    }

    private static int[] Pack(short[] v)
    {
        var r = new int[(v.Length - 8) / 2];
        for (int i = 0; i < r.Length; i++) r[i] = v[8 + 2 * i] & 0xffff | v[9 + 2 * i] << 16;
        return r;
    }

    /// <summary>ff_print_debug_info2.</summary>
    /// <param name="types">MB_TYPE_ flags from the first macroblock on.</param>
    /// <param name="vectors">x in the low and y in the high half, for each list.</param>
    /// <param name="log2">Vectors per macroblock and direction: 2 or 4, as a logarithm.</param>
    /// <param name="forward">Flags of macroblocks that use the first list.</param>
    public static void AddVectors(Frame f, ReadOnlySpan<int> types, int width, int height, int stride, int[] vectors0, int[] vectors1, int vectorStride, int log2, int shift, int forward, int backward, int origin = 0)
    {
        var data = new byte[VectorSize * 8 * width * height];
        int count = 0;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int type = types[y * stride + x];
                for (int dir = 0; dir < 2; dir++)
                {
                    if ((type & (dir == 0 ? forward : backward)) == 0) continue;
                    int[] v = dir == 0 ? vectors0 : vectors1;
                    bool small = (type & T8x8) != 0, wide = !small && (type & T16x8) != 0, high = !small && !wide && (type & T8x16) != 0;
                    int parts = small ? 4 : wide || high ? 2 : 1, w = small || high ? 8 : 16, h = small || wide ? 8 : 16;
                    for (int i = 0; i < parts; i++)
                    {
                        int col = small ? i & 1 : high ? i : 0, row = small ? i >> 1 : wide ? i : 0;
                        int dx = 16 * x + (w >> 1) + 8 * col, dy = 16 * y + (h >> 1) + 8 * row;
                        int mv = v[origin + (2 * x + col + (2 * y + row) * vectorStride << log2 - 1)], mx = (short)mv, my = mv >> 16;
                        if ((wide || high) && (type & Interlaced) != 0) my *= 2;
                        var d = data.AsSpan(VectorSize * count++, VectorSize);
                        BinaryPrimitives.WriteInt32LittleEndian(d, dir == 0 ? -1 : 1);
                        (d[4], d[5]) = ((byte)w, (byte)h);
                        BinaryPrimitives.WriteInt16LittleEndian(d[6..], (short)(dx + mx / (1 << shift)));
                        BinaryPrimitives.WriteInt16LittleEndian(d[8..], (short)(dy + my / (1 << shift)));
                        BinaryPrimitives.WriteInt16LittleEndian(d[10..], (short)dx);
                        BinaryPrimitives.WriteInt16LittleEndian(d[12..], (short)dy);
                        BinaryPrimitives.WriteInt32LittleEndian(d[24..], mx);
                        BinaryPrimitives.WriteInt32LittleEndian(d[28..], my);
                        BinaryPrimitives.WriteUInt16LittleEndian(d[32..], (ushort)(1 << shift));
                    }
                }
            }
        if (count > 0) (f.SideData ??= []).Add(new(MotionVectors, data[..(VectorSize * count)]));
    }
}
