// Port of libavfilter/vsrc_mptestsrc.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

/// <summary>vsrc_mptestsrc.c: the test patterns of MPlayer.</summary>
public sealed class MpTestSource : VideoSource
{
    private readonly double[] _c = new double[64], _temp = new double[64];
    private readonly int[] _block = new int[64];
    private long _end;

    protected override PictureType Type => default;
    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Yuv420p);

    protected internal override void Init()
    {
        base.Init();
        Width = Height = 512;
        long duration = Options.Given("duration") ? Options.Duration("duration", -1) : -1;
        _end = duration >= 0 ? MathUtil.RescaleQ(duration, Rational.TimeBaseQ, TimeBase) : long.MaxValue;
        for (int i = 0; i < 8; i++)
        {
            double s = i == 0 ? Math.Sqrt(0.125) : 0.5;
            for (int j = 0; j < 8; j++) _c[i * 8 + j] = s * Math.Cos(Math.PI / 8.0 * i * (j + 0.5));
        }
    }

    protected override void Produce()
    {
        if (Pts > _end) SendEof(0, Pts);
        else Next();
    }

    protected override void Draw(Frame f)
    {
        long m = Options.L("max_frames"), frame = Pts / m;
        int off = (int)(Pts % m), test = Options.I("test");
        Span<byte> luma = f.Data(0), u = f.Data(1);
        int ys = f.Stride(0), us = f.Stride(1);
        for (int y = 0; y < 512; y++) f.Row(0, y, 512).Clear();
        for (int y = 0; y < 256; y++)
        {
            f.Row(1, y, 256).Fill(128);
            f.Row(2, y, 256).Fill(128);
        }
        if (test == 10 && off != 0) test = (int)(frame % 10);
        switch (test)
        {
            case 0: Dc(luma, ys, off); break;
            case 1: Dc(u, us, off); break;
            case 2 or 3:
                for (int i = 0; i < 64; i++) Basis((test == 2 ? luma : u)[(i / 8 * 16 * (test == 2 ? ys : us) + i % 8 * 16)..], test == 2 ? ys : us, 4 * (96 + off), i);
                break;
            case 4 or 5:
                for (int i = 0; i < 256; i++) Basis((test == 4 ? luma : u)[(i / 16 * 16 * (test == 4 ? ys : us) + i % 16 * 16)..], test == 4 ? ys : us, 4 * (off + i), 1);
                break;
            case 6:
                for (int i = 0; i < 64; i++)
                {
                    int x = i % 8 * 16, y = i / 8 * 16, amp = (64 + off) * 4;
                    for (int k = 0; k < 4; k++) if ((i >> k & 1) != 0) Basis(luma[((y * 2 + k / 2 * 8) * ys + x * 2 + k % 2 * 8)..], ys, amp, 1);
                    if ((i & 16) != 0) Basis(u[(y * us + x)..], us, amp, 1);
                    if ((i & 32) != 0) Basis(f.Data(2)[(y * f.Stride(2) + x)..], f.Stride(2), amp, 1);
                }
                break;
            case 7:
                for (int y = 0; y < 256; y++) for (int x = 0; x < 256 && (y & 16) == 0; x++) luma[y * ys + x] = (byte)(x + off * 8 / (y / 32 + 1));
                break;
            case 8:
                int color = 0;
                for (int y = off; y < 256; y += 16)
                    for (int x = off; x < 256; x += 16, color++)
                        for (int i = 0; i < 16; i++) luma.Slice((y + i) * ys + x, 16).Fill((byte)((x + y & 16) != 0 ? color : -color));
                break;
            case 9:
                for (int y = 0; y < 256; y++)
                    for (int x = 0; x < 256; x++)
                    {
                        double d = double.Hypot(x - 128, y - 128), r = d / 20 - (int)(d / 20);
                        bool ring = r < off / 30.0;
                        luma[y * ys + x] = ring ? (byte)255 : (byte)x;
                        luma[y * ys + x + 256] = ring ? (byte)0 : (byte)x;
                    }
                break;
        }
    }

    private static void Dc(Span<byte> d, int stride, int color)
    {
        for (int i = 0; i < 256; i++, color++)
            for (int y = 0; y < 8; y++) d.Slice((i / 16 * 16 + y) * stride + i % 16 * 16, 8).Fill((byte)color);
    }

    private void Basis(Span<byte> d, int stride, int amp, int freq)
    {
        Array.Clear(_block);
        _block[0] = 128 * 8;
        if (amp != 0) _block[freq] = amp;
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 8; j++)
            {
                double sum = 0;
                for (int k = 0; k < 8; k++) sum += _c[k * 8 + j] * _block[8 * i + k];
                _temp[8 * i + j] = sum;
            }
        for (int j = 0; j < 8; j++)
            for (int i = 0; i < 8; i++)
            {
                double sum = 0;
                for (int k = 0; k < 8; k++) sum += _c[k * 8 + i] * _temp[8 * k + j];
                d[stride * i + j] = (byte)Math.Clamp(Math.Round(sum), 0, 255);
            }
    }
}
