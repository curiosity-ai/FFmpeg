// Port of libvpx vpx_scale/generic/yv12{config,extend}.c and vp9/encoder/vp9_extend.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>YV12_BUFFER_CONFIG: a picture with borders. Offsets and strides count samples; those of more than 8 bits are two little-endian bytes.</summary>
internal sealed class VpxFrame
{
    public byte[] Data = [];
    /// <summary>Picture size, and the size rounded up to whole blocks.</summary>
    public int YCropWidth, YCropHeight, UvCropWidth, UvCropHeight, YWidth, YHeight, UvWidth, UvHeight;
    public int YStride, UvStride, Border, SubX, SubY;
    public int YOff, UOff, VOff;
    /// <summary>Samples are 16 bit.</summary>
    public bool High;
    /// <summary>vpx_image range and bit depth of the source picture.</summary>
    public int BitDepth = 8;

    public bool IsAllocated => Data.Length > 0;
    public int SampleShift => High ? 1 : 0;

    public Buf2D Plane(int i) => new(Data, i == 0 ? YOff : i == 1 ? UOff : VOff, i == 0 ? YStride : UvStride);
    public int CropWidth(int plane) => plane == 0 ? YCropWidth : UvCropWidth;
    public int CropHeight(int plane) => plane == 0 ? YCropHeight : UvCropHeight;

    /// <summary>vpx_realloc_frame_buffer (block size 8, VP9) and vp8_yv12_alloc_frame_buffer (block size 16).</summary>
    public void Allocate(int width, int height, int subX, int subY, bool high, int border, int blockSize = 8)
    {
        int alignedWidth = (width + blockSize - 1) & -blockSize, alignedHeight = (height + blockSize - 1) & -blockSize;
        int yStride = (alignedWidth + 2 * border + 31) & ~31, ySize = (alignedHeight + 2 * border) * yStride;
        int uvStride = yStride >> subX, uvBorderW = border >> subX, uvBorderH = border >> subY;
        int uvSize = ((alignedHeight >> subY) + 2 * uvBorderH) * uvStride;
        // 32 bytes behind the last row for vectors that read past a block
        long size = ((long)ySize + 2L * uvSize + 32) << (high ? 1 : 0);
        if (size > int.MaxValue - 64) throw new SharpFFException(ErrorCode.InvalidArgument, "Failed to allocate frame buffer");
        if (size > Data.Length) Data = new byte[size];
        (YCropWidth, YCropHeight, YWidth, YHeight, YStride) = (width, height, alignedWidth, alignedHeight, yStride);
        (UvCropWidth, UvCropHeight) = ((width + subX) >> subX, (height + subY) >> subY);
        (UvWidth, UvHeight, UvStride) = (alignedWidth >> subX, alignedHeight >> subY, uvStride);
        (Border, SubX, SubY, High) = (border, subX, subY, high);
        YOff = border * yStride + border;
        UOff = ySize + uvBorderH * uvStride + uvBorderW;
        VOff = UOff + uvSize;
    }

    /// <summary>The size of another picture in the memory of this one.</summary>
    public void SetSizeOf(VpxFrame o)
    {
        (YWidth, YHeight, UvWidth, UvHeight) = (o.YWidth, o.YHeight, o.UvWidth, o.UvHeight);
        (YCropWidth, YCropHeight, UvCropWidth, UvCropHeight) = (o.YCropWidth, o.YCropHeight, o.UvCropWidth, o.UvCropHeight);
        (SubX, SubY) = (o.SubX, o.SubY);
    }

    private void ExtendPlane(int off, int stride, int width, int height, int top, int left, int bottom, int right)
    {
        int s = SampleShift, n = (left + width + right) << s, step = stride << s;
        int row = (off - left) << s;
        for (int y = 0, p = row; y < height; y++, p += step)
        {
            var line = Data.AsSpan(p, n);
            if (s == 0)
            {
                line[..left].Fill(line[left]);
                line[(left + width)..].Fill(line[left + width - 1]);
            }
            else
            {
                byte lo = line[2 * left], hi = line[2 * left + 1];
                for (int i = 0; i < 2 * left; i += 2) (line[i], line[i + 1]) = (lo, hi);
                int e = 2 * (left + width);
                (lo, hi) = (line[e - 2], line[e - 1]);
                for (int i = e; i < n; i += 2) (line[i], line[i + 1]) = (lo, hi);
            }
        }
        var first = Data.AsSpan(row, n);
        for (int i = 1; i <= top; i++) first.CopyTo(Data.AsSpan(row - i * step, n));
        int lastRow = row + (height - 1) * step;
        var last = Data.AsSpan(lastRow, n);
        for (int i = 1; i <= bottom; i++) last.CopyTo(Data.AsSpan(lastRow + i * step, n));
    }

    /// <summary>extend_frame: repeats the edges of all planes over a border of the given luma size.</summary>
    private void Extend(int size)
    {
        ExtendPlane(YOff, YStride, YCropWidth, YCropHeight, size, size, size + YHeight - YCropHeight, size + YWidth - YCropWidth);
        int w = size >> SubX, h = size >> SubY;
        ExtendPlane(UOff, UvStride, UvCropWidth, UvCropHeight, h, w, h + UvHeight - UvCropHeight, w + UvWidth - UvCropWidth);
        ExtendPlane(VOff, UvStride, UvCropWidth, UvCropHeight, h, w, h + UvHeight - UvCropHeight, w + UvWidth - UvCropWidth);
    }

    public void ExtendBorders() => Extend(Border);
    public void ExtendInnerBorders() => Extend(Math.Min(Border, 96));

    private void CopyPlane(VpxFrame src, int from, int fromStride, int to, int toStride, int width, int height)
    {
        int s = SampleShift;
        for (int y = 0; y < height; y++)
            src.Data.AsSpan((from + y * fromStride) << s, width << s).CopyTo(Data.AsSpan((to + y * toStride) << s));
    }

    /// <summary>vpx_yv12_copy_y.</summary>
    public void CopyLumaFrom(VpxFrame src) => CopyPlane(src, src.YOff, src.YStride, YOff, YStride, src.YWidth, src.YHeight);

    /// <summary>vpx_yv12_copy_frame, which also extends the borders.</summary>
    public void CopyFrom(VpxFrame src)
    {
        CopyLumaFrom(src);
        CopyPlane(src, src.UOff, src.UvStride, UOff, UvStride, src.UvWidth, src.UvHeight);
        CopyPlane(src, src.VOff, src.UvStride, VOff, UvStride, src.UvWidth, src.UvHeight);
        ExtendBorders();
    }

    /// <summary>
    /// vp9_copy_and_extend_frame for a picture of the application (vp8_copy_and_extend_frame with luma extension <paramref name="near"/> = far = the border).
    /// </summary>
    public void Import(Frame src, int firstPlane, int near = 16, bool vp8 = false)
    {
        // the rest of the border keeps what an earlier picture left there, and the search of the temporal model reads it
        int right = Math.Max(YCropWidth + 16, (YCropWidth + 63) & ~63) - YCropWidth, bottom = Math.Max(YCropHeight + 16, (YCropHeight + 63) & ~63) - YCropHeight;
        if (vp8) (right, bottom) = (near + YWidth - YCropWidth, near + YHeight - YCropHeight);
        for (int i = 0; i < 3; i++)
        {
            int sx = i > 0 && (vp8 || UvCropWidth != YCropWidth) ? 1 : 0, sy = i > 0 && (vp8 || UvCropHeight != YCropHeight) ? 1 : 0;
            int width = CropWidth(i), height = CropHeight(i), bytes = width << SampleShift;
            var p = Plane(i);
            // the alpha plane is coded as luma with grey chroma
            bool grey = firstPlane == 3 && i > 0;
            for (int y = 0; y < height; y++)
            {
                var row = Data.AsSpan((p.Off + y * p.Stride) << SampleShift, bytes);
                if (!grey) src.Row(firstPlane + i, y, bytes).CopyTo(row);
                else if (!High) row.Fill(128);
                else for (int x = 0; x < bytes; x += 2) (row[x], row[x + 1]) = (0, (byte)(1 << (BitDepth - 9)));
            }
            ExtendPlane(p.Off, p.Stride, width, height, near >> sy, near >> sx, bottom >> sy, right >> sx);
        }
    }
}
