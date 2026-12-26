// Port of libavcodec/h264pred.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;
using static SharpFF.Codec.Real.RvTables;

namespace SharpFF.Codec.Real;

internal static partial class RvPred
{
    internal static void Pred4x4DownLeftSvq3C(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint t0 = (uint)src[0 - 1 * stride];
        uint t1 = (uint)src[1 - 1 * stride];
        uint t2 = (uint)src[2 - 1 * stride];
        uint t3 = (uint)src[3 - 1 * stride];
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];

        src[0 + 0 * stride] = (byte)(l1 + t1 >> 1);
        src[1 + 0 * stride] = src[0 + 1 * stride] = (byte)(l2 + t2 >> 1);
        src[2 + 0 * stride] = src[1 + 1 * stride] = src[0 + 2 * stride] = src[3 + 0 * stride] = src[2 + 1 * stride] = src[1 + 2 * stride] = src[0 + 3 * stride] = src[3 + 1 * stride] = src[2 + 2 * stride] = src[1 + 3 * stride] = src[3 + 2 * stride] = src[2 + 3 * stride] = src[3 + 3 * stride] = (byte)(l3 + t3 >> 1);
    }

    internal static void Pred4x4DownLeftRv40C(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint t0 = (uint)src[0 - 1 * stride];
        uint t1 = (uint)src[1 - 1 * stride];
        uint t2 = (uint)src[2 - 1 * stride];
        uint t3 = (uint)src[3 - 1 * stride];
        uint t4 = (uint)topright[0];
        uint t5 = (uint)topright[1];
        uint t6 = (uint)topright[2];
        uint t7 = (uint)topright[3];
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];
        uint l4 = (uint)src[-1 + 4 * stride];
        uint l5 = (uint)src[-1 + 5 * stride];
        uint l6 = (uint)src[-1 + 6 * stride];
        uint l7 = (uint)src[-1 + 7 * stride];

        src[0 + 0 * stride] = (byte)(t0 + t2 + 2u * t1 + 2u + l0 + l2 + 2u * l1 + 2u >> 3);
        src[1 + 0 * stride] = src[0 + 1 * stride] = (byte)(t1 + t3 + 2u * t2 + 2u + l1 + l3 + 2u * l2 + 2u >> 3);
        src[2 + 0 * stride] = src[1 + 1 * stride] = src[0 + 2 * stride] = (byte)(t2 + t4 + 2u * t3 + 2u + l2 + l4 + 2u * l3 + 2u >> 3);
        src[3 + 0 * stride] = src[2 + 1 * stride] = src[1 + 2 * stride] = src[0 + 3 * stride] = (byte)(t3 + t5 + 2u * t4 + 2u + l3 + l5 + 2u * l4 + 2u >> 3);
        src[3 + 1 * stride] = src[2 + 2 * stride] = src[1 + 3 * stride] = (byte)(t4 + t6 + 2u * t5 + 2u + l4 + l6 + 2u * l5 + 2u >> 3);
        src[3 + 2 * stride] = src[2 + 3 * stride] = (byte)(t5 + t7 + 2u * t6 + 2u + l5 + l7 + 2u * l6 + 2u >> 3);
        src[3 + 3 * stride] = (byte)(t6 + t7 + 1u + l6 + l7 + 1u >> 2);
    }

    internal static void Pred4x4DownLeftRv40NodownC(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint t0 = (uint)src[0 - 1 * stride];
        uint t1 = (uint)src[1 - 1 * stride];
        uint t2 = (uint)src[2 - 1 * stride];
        uint t3 = (uint)src[3 - 1 * stride];
        uint t4 = (uint)topright[0];
        uint t5 = (uint)topright[1];
        uint t6 = (uint)topright[2];
        uint t7 = (uint)topright[3];
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];

        src[0 + 0 * stride] = (byte)(t0 + t2 + 2u * t1 + 2u + l0 + l2 + 2u * l1 + 2u >> 3);
        src[1 + 0 * stride] = src[0 + 1 * stride] = (byte)(t1 + t3 + 2u * t2 + 2u + l1 + l3 + 2u * l2 + 2u >> 3);
        src[2 + 0 * stride] = src[1 + 1 * stride] = src[0 + 2 * stride] = (byte)(t2 + t4 + 2u * t3 + 2u + l2 + 3u * l3 + 2u >> 3);
        src[3 + 0 * stride] = src[2 + 1 * stride] = src[1 + 2 * stride] = src[0 + 3 * stride] = (byte)(t3 + t5 + 2u * t4 + 2u + l3 * 4u + 2u >> 3);
        src[3 + 1 * stride] = src[2 + 2 * stride] = src[1 + 3 * stride] = (byte)(t4 + t6 + 2u * t5 + 2u + l3 * 4u + 2u >> 3);
        src[3 + 2 * stride] = src[2 + 3 * stride] = (byte)(t5 + t7 + 2u * t6 + 2u + l3 * 4u + 2u >> 3);
        src[3 + 3 * stride] = (byte)(t6 + t7 + 1u + 2u * l3 + 1u >> 2);
    }

    internal static void Pred4x4VerticalLeftRv40(HPtr<byte> src, HPtr<byte> topright, int stride, int l0, int l1, int l2, int l3, int l4)
    {
        uint t0 = (uint)src[0 - 1 * stride];
        uint t1 = (uint)src[1 - 1 * stride];
        uint t2 = (uint)src[2 - 1 * stride];
        uint t3 = (uint)src[3 - 1 * stride];
        uint t4 = (uint)topright[0];
        uint t5 = (uint)topright[1];
        uint t6 = (uint)topright[2];
        uint t7 = (uint)topright[3];

        src[0 + 0 * stride] = (byte)(2u * t0 + 2u * t1 + (uint)l1 + (uint)(2 * l2) + (uint)l3 + 4u >> 3);
        src[1 + 0 * stride] = src[0 + 2 * stride] = (byte)(t1 + t2 + 1u >> 1);
        src[2 + 0 * stride] = src[1 + 2 * stride] = (byte)(t2 + t3 + 1u >> 1);
        src[3 + 0 * stride] = src[2 + 2 * stride] = (byte)(t3 + t4 + 1u >> 1);
        src[3 + 2 * stride] = (byte)(t4 + t5 + 1u >> 1);
        src[0 + 1 * stride] = (byte)(t0 + 2u * t1 + t2 + (uint)l2 + (uint)(2 * l3) + (uint)l4 + 4u >> 3);
        src[1 + 1 * stride] = src[0 + 3 * stride] = (byte)(t1 + 2u * t2 + t3 + 2u >> 2);
        src[2 + 1 * stride] = src[1 + 3 * stride] = (byte)(t2 + 2u * t3 + t4 + 2u >> 2);
        src[3 + 1 * stride] = src[2 + 3 * stride] = (byte)(t3 + 2u * t4 + t5 + 2u >> 2);
        src[3 + 3 * stride] = (byte)(t4 + 2u * t5 + t6 + 2u >> 2);
    }

    internal static void Pred4x4VerticalLeftRv40C(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];
        uint l4 = (uint)src[-1 + 4 * stride];
        uint l5 = (uint)src[-1 + 5 * stride];
        uint l6 = (uint)src[-1 + 6 * stride];
        uint l7 = (uint)src[-1 + 7 * stride];

        Pred4x4VerticalLeftRv40(src, topright, stride, (int)l0, (int)l1, (int)l2, (int)l3, (int)l4);
    }

    internal static void Pred4x4VerticalLeftRv40NodownC(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];

        Pred4x4VerticalLeftRv40(src, topright, stride, (int)l0, (int)l1, (int)l2, (int)l3, (int)l3);
    }

    internal static void Pred4x4HorizontalUpRv40C(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];
        uint l4 = (uint)src[-1 + 4 * stride];
        uint l5 = (uint)src[-1 + 5 * stride];
        uint l6 = (uint)src[-1 + 6 * stride];
        uint l7 = (uint)src[-1 + 7 * stride];
        uint t0 = (uint)src[0 - 1 * stride];
        uint t1 = (uint)src[1 - 1 * stride];
        uint t2 = (uint)src[2 - 1 * stride];
        uint t3 = (uint)src[3 - 1 * stride];
        uint t4 = (uint)topright[0];
        uint t5 = (uint)topright[1];
        uint t6 = (uint)topright[2];
        uint t7 = (uint)topright[3];

        src[0 + 0 * stride] = (byte)(t1 + 2u * t2 + t3 + 2u * l0 + 2u * l1 + 4u >> 3);
        src[1 + 0 * stride] = (byte)(t2 + 2u * t3 + t4 + l0 + 2u * l1 + l2 + 4u >> 3);
        src[2 + 0 * stride] = src[0 + 1 * stride] = (byte)(t3 + 2u * t4 + t5 + 2u * l1 + 2u * l2 + 4u >> 3);
        src[3 + 0 * stride] = src[1 + 1 * stride] = (byte)(t4 + 2u * t5 + t6 + l1 + 2u * l2 + l3 + 4u >> 3);
        src[2 + 1 * stride] = src[0 + 2 * stride] = (byte)(t5 + 2u * t6 + t7 + 2u * l2 + 2u * l3 + 4u >> 3);
        src[3 + 1 * stride] = src[1 + 2 * stride] = (byte)(t6 + 3u * t7 + l2 + 3u * l3 + 4u >> 3);
        src[3 + 2 * stride] = src[1 + 3 * stride] = (byte)(l3 + 2u * l4 + l5 + 2u >> 2);
        src[0 + 3 * stride] = src[2 + 2 * stride] = (byte)(t6 + t7 + l3 + l4 + 2u >> 2);
        src[2 + 3 * stride] = (byte)(l4 + l5 + 1u >> 1);
        src[3 + 3 * stride] = (byte)(l4 + 2u * l5 + l6 + 2u >> 2);
    }

    internal static void Pred4x4HorizontalUpRv40NodownC(HPtr<byte> src, HPtr<byte> topright, int stride)
    {
        uint l0 = (uint)src[-1 + 0 * stride];
        uint l1 = (uint)src[-1 + 1 * stride];
        uint l2 = (uint)src[-1 + 2 * stride];
        uint l3 = (uint)src[-1 + 3 * stride];
        uint t0 = (uint)src[0 - 1 * stride];
        uint t1 = (uint)src[1 - 1 * stride];
        uint t2 = (uint)src[2 - 1 * stride];
        uint t3 = (uint)src[3 - 1 * stride];
        uint t4 = (uint)topright[0];
        uint t5 = (uint)topright[1];
        uint t6 = (uint)topright[2];
        uint t7 = (uint)topright[3];

        src[0 + 0 * stride] = (byte)(t1 + 2u * t2 + t3 + 2u * l0 + 2u * l1 + 4u >> 3);
        src[1 + 0 * stride] = (byte)(t2 + 2u * t3 + t4 + l0 + 2u * l1 + l2 + 4u >> 3);
        src[2 + 0 * stride] = src[0 + 1 * stride] = (byte)(t3 + 2u * t4 + t5 + 2u * l1 + 2u * l2 + 4u >> 3);
        src[3 + 0 * stride] = src[1 + 1 * stride] = (byte)(t4 + 2u * t5 + t6 + l1 + 2u * l2 + l3 + 4u >> 3);
        src[2 + 1 * stride] = src[0 + 2 * stride] = (byte)(t5 + 2u * t6 + t7 + 2u * l2 + 2u * l3 + 4u >> 3);
        src[3 + 1 * stride] = src[1 + 2 * stride] = (byte)(t6 + 3u * t7 + l2 + 3u * l3 + 4u >> 3);
        src[3 + 2 * stride] = src[1 + 3 * stride] = (byte)l3;
        src[0 + 3 * stride] = src[2 + 2 * stride] = (byte)(t6 + t7 + 2u * l3 + 2u >> 2);
        src[2 + 3 * stride] = src[3 + 3 * stride] = (byte)l3;
    }

    internal static void Pred16x16PlaneSvq3C(HPtr<byte> src, int stride)
    {
        Pred16x16PlaneCompat8C(src, stride, 1, 0);
    }

    internal static void Pred16x16PlaneRv40C(HPtr<byte> src, int stride)
    {
        Pred16x16PlaneCompat8C(src, stride, 0, 1);
    }

    internal static void Pred8x8LeftDcRv40C(HPtr<byte> src, int stride)
    {
        int i = 0;
        uint dc0 = 0;

        dc0 = 0u;
        for (i = 0; i < 8; i++)
            dc0 += (uint)src[-1 + i * stride];
        dc0 = dc0 + 4u >> 3;

        for (i = 0; i < 8; i++)
            (src + i * stride).Fill((byte)(int)dc0, 8);
    }

    internal static void Pred8x8TopDcRv40C(HPtr<byte> src, int stride)
    {
        int i = 0;
        uint dc0 = 0;

        dc0 = 0u;
        for (i = 0; i < 8; i++)
            dc0 += (uint)src[i - stride];
        dc0 = dc0 + 4u >> 3;

        for (i = 0; i < 8; i++)
            (src + i * stride).Fill((byte)(int)dc0, 8);
    }

    internal static void Pred8x8DcRv40C(HPtr<byte> src, int stride)
    {
        int i = 0;
        uint dc0 = 0u;

        for (i = 0; i < 4; i++)
        {
            dc0 += (uint)(src[-1 + i * stride] + src[i - stride]);
            dc0 += (uint)src[4 + i - stride];
            dc0 += (uint)src[-1 + (i + 4) * stride];
        }
        dc0 = dc0 + 8u >> 4;

        for (i = 0; i < 4; i++)
            (src + i * stride).Fill((byte)(int)dc0, 8);
        for (i = 4; i < 8; i++)
            (src + i * stride).Fill((byte)(int)dc0, 8);
    }
}
