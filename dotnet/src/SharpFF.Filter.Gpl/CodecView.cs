// Port of libavfilter/vf_codecview.c (LGPL-2.1-or-later). It is here because it reads quantisers with qp_table.c, which is GPL.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class CodecViewFilter : VideoFilter
{
    private readonly QpTable _table = new();
    private int _mv, _types, _frames;
    private bool _qp, _block;

    protected internal override void Init()
    {
        (_mv, _types, _frames) = (Options.I("mv"), Options.I("mv_type"), Options.I("frame_type"));
        (_qp, _block) = (Options.B("qp"), Options.B("block"));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        int w = f.Width, h = f.Height;
        if (_qp)
        {
            _table.Extract(f);
            for (int y = 0; _table.Valid && y < PlaneH(In, 1); y++)
            {
                Span<byte> u = f.Row(1, y, PlaneW(In, 1)), v = f.Row(2, y, PlaneW(In, 1));
                for (int x = 0; x < u.Length; x++) u[x] = v[x] = (byte)(_table.Get(x >> 3, y >> 3) * 128 / 31);
            }
        }
        if (_block && f.SideData?.Find(static s => s.Type == VideoEncodingParameters.SideDataType)?.Data is { } par) DrawBlocks(f, par);
        if ((_mv | _types) != 0 && f.SideData?.Find(static s => s.Type == MotionVectors.SideDataType)?.Data is { } mvs)
        {
            bool isI = (_frames & 1) != 0 && f.PictureType == PictureType.I, isP = (_frames & 2) != 0 && f.PictureType == PictureType.P, isB = (_frames & 4) != 0 && f.PictureType == PictureType.B;
            for (int i = 0; i + MotionVectors.Size <= mvs.Length; i += MotionVectors.Size)
            {
                var m = mvs.AsSpan(i, MotionVectors.Size);
                bool back = BinaryPrimitives.ReadInt32LittleEndian(m) > 0, draw;
                if (_types != 0)
                {
                    bool fp = !back && (_types & 1) != 0, bp = back && (_types & 2) != 0;
                    draw = _frames == 0 && (fp || bp) || (isI || isB) && (fp || bp) || isP && fp;
                }
                else draw = !back && ((_mv & 1) != 0 && f.PictureType == PictureType.P || (_mv & 2) != 0 && f.PictureType == PictureType.B) || back && (_mv & 4) != 0 && f.PictureType == PictureType.B;
                if (!draw) continue;
                int sx = BinaryPrimitives.ReadInt16LittleEndian(m[6..]), sy = BinaryPrimitives.ReadInt16LittleEndian(m[8..]), dx = BinaryPrimitives.ReadInt16LittleEndian(m[10..]), dy = BinaryPrimitives.ReadInt16LittleEndian(m[12..]);
                if (back) DrawArrow(f, sx, sy, dx, dy, w, h);
                else DrawArrow(f, dx, dy, sx, sy, w, h);
            }
        }
        Send(0, f);
    }

    private static void DrawBlocks(Frame f, byte[] par)
    {
        int blocks = BinaryPrimitives.ReadInt32LittleEndian(par), at = (int)BinaryPrimitives.ReadInt64LittleEndian(par.AsSpan(8)), size = (int)BinaryPrimitives.ReadInt64LittleEndian(par.AsSpan(16));
        for (int i = 0; i < blocks; i++)
        {
            var b = par.AsSpan(at + i * size, 16);
            long bx = BinaryPrimitives.ReadInt32LittleEndian(b), by = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
            int x0 = (int)Math.Max(bx, 0), y0 = (int)Math.Max(by, 0);
            int x1 = (int)Math.Min(bx + BinaryPrimitives.ReadInt32LittleEndian(b[8..]), f.Width), y1 = (int)Math.Min(by + BinaryPrimitives.ReadInt32LittleEndian(b[12..]), f.Height);
            if (x1 <= x0 || y1 <= y0) continue;
            f.Row(0, y0, x1)[x0..].Fill(100);
            for (int y = y0; y < y1; y++)
            {
                var r = f.Row(0, y, x1);
                r[x0] = r[x1 - 1] = 100;
            }
        }
    }

    private static void DrawArrow(Frame f, int sx, int sy, int ex, int ey, int w, int h)
    {
        (sx, sy, ex, ey) = (Math.Clamp(sx, -100, w + 100), Math.Clamp(sy, -100, h + 100), Math.Clamp(ex, -100, w + 100), Math.Clamp(ey, -100, h + 100));
        int dx = ex - sx, dy = ey - sy;
        if (dx * dx + dy * dy > 9)
        {
            int rx = dx + dy, ry = -dx + dy, length = (int)Math.Sqrt(rx * (long)rx + ry * (long)ry << 8);
            rx = RoundedDiv(rx * 48, length);
            ry = RoundedDiv(ry * 48, length);
            DrawLine(f, sx, sy, sx + rx, sy + ry, w, h);
            DrawLine(f, sx, sy, sx - ry, sy + rx, w, h);
        }
        DrawLine(f, sx, sy, ex, ey, w, h);
    }

    private static int RoundedDiv(int a, int b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    private static bool ClipLine(ref int sx, ref int sy, ref int ex, ref int ey, int max)
    {
        if (sx > ex) return ClipLine(ref ex, ref ey, ref sx, ref sy, max);
        if (sx < 0)
        {
            if (ex < 0) return true;
            sy = (int)(ey + (sy - ey) * (long)ex / (ex - sx));
            sx = 0;
        }
        if (ex > max)
        {
            if (sx > max) return true;
            ey = (int)(sy + (ey - sy) * (long)(max - sx) / (ex - sx));
            ex = max;
        }
        return false;
    }

    private static void DrawLine(Frame f, int sx, int sy, int ex, int ey, int w, int h)
    {
        const int Color = 100;
        if (ClipLine(ref sx, ref sy, ref ex, ref ey, w - 1) || ClipLine(ref sy, ref sx, ref ey, ref ex, h - 1)) return;
        (sx, sy, ex, ey) = (Math.Clamp(sx, 0, w - 1), Math.Clamp(sy, 0, h - 1), Math.Clamp(ex, 0, w - 1), Math.Clamp(ey, 0, h - 1));
        Add(sx, sy, Color);
        bool wide = Math.Abs(ex - sx) > Math.Abs(ey - sy);
        if (wide ? sx > ex : sy > ey) (sx, sy, ex, ey) = (ex, ey, sx, sy);
        ex -= sx;
        ey -= sy;
        int length = wide ? ex : ey, slope = length == 0 ? 0 : (wide ? ey : ex) * 65536 / length;
        for (int i = 0; i <= length; i++)
        {
            int j = i * slope >> 16, fr = i * slope & 0xffff;
            if (wide)
            {
                Add(sx + i, sy + j, Color * (0x10000 - fr) >> 16);
                if (fr != 0) Add(sx + i, sy + j + 1, Color * fr >> 16);
            }
            else
            {
                Add(sx + j, sy + i, Color * (0x10000 - fr) >> 16);
                if (fr != 0) Add(sx + j + 1, sy + i, Color * fr >> 16);
            }
        }

        void Add(int x, int y, int v) => f.Row(0, y, w)[x] += (byte)v;
    }
}
