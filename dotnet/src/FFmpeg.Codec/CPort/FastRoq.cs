// Port of libavcodec/roqvideo.c and roqvideodec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace FFmpeg.Codec.CPort;

internal abstract partial class Dsp
{
    /// <summary>One codebook cell: 2x2 pixels, all planes at full size.</summary>
    public static void ff_apply_vector_2x2(RoqContext ri, int x, int y, roq_cell cell)
    {
        var f = ri.current_frame;
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(cell.y.A.AsSpan(cell.y.O));
        for (int p = 0; p < 3; p++)
        {
            int stride = f.linesize[p];
            var d = f.data[p];
            var s = d.A.AsSpan(d.O + y * stride + x);
            if (p > 0) v = (p == 1 ? cell.u : cell.v) * 0x01010101u;
            BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)v);
            BinaryPrimitives.WriteUInt16LittleEndian(s[stride..], (ushort)(v >> 16));
        }
    }
}

internal partial class Roq
{
    /// <summary>The 2x2 cells (y0..y3, u, v from the lowest byte) and the 4x4 cells (four indices).</summary>
    private readonly ulong[] _cells = new ulong[256];
    private readonly uint[] _quads = new uint[256];

    /// <summary>The planes of the picture, for pixels written in blocks of 4x4.</summary>
    private readonly ref struct Target(AVFrame f)
    {
        private readonly Span<byte> _y = f.data[0].A.AsSpan(f.data[0].O), _u = f.data[1].A.AsSpan(f.data[1].O), _v = f.data[2].A.AsSpan(f.data[2].O);
        private readonly int _sy = f.linesize[0], _su = f.linesize[1], _sv = f.linesize[2];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Rows(Span<byte> d, int stride, uint a, uint b, uint c, uint e)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d, a); d = d[stride..];
            BinaryPrimitives.WriteUInt32LittleEndian(d, b); d = d[stride..];
            BinaryPrimitives.WriteUInt32LittleEndian(d, c); d = d[stride..];
            BinaryPrimitives.WriteUInt32LittleEndian(d, e);
        }

        /// <summary>ff_apply_vector_2x2 for the four cells of a 4x4 block</summary>
        public void Four(int x, int y, ulong a, ulong b, ulong c, ulong d)
        {
            uint a0 = (uint)a, b0 = (uint)b, c0 = (uint)c, d0 = (uint)d;
            Rows(_y[(y * _sy + x)..], _sy, a0 & 0xFFFF | b0 << 16, a0 >> 16 | b0 & 0xFFFF0000, c0 & 0xFFFF | d0 << 16, c0 >> 16 | d0 & 0xFFFF0000);
            uint top = (byte)(a >> 32) * 0x0101u | (byte)(b >> 32) * 0x01010000u, low = (byte)(c >> 32) * 0x0101u | (byte)(d >> 32) * 0x01010000u;
            Rows(_u[(y * _su + x)..], _su, top, top, low, low);
            top = (byte)(a >> 40) * 0x0101u | (byte)(b >> 40) * 0x01010000u; low = (byte)(c >> 40) * 0x0101u | (byte)(d >> 40) * 0x01010000u;
            Rows(_v[(y * _sv + x)..], _sv, top, top, low, low);
        }

        /// <summary>ff_apply_vector_4x4: one cell, doubled</summary>
        public void Double(int x, int y, ulong a)
        {
            uint top = (byte)a * 0x0101u | (byte)(a >> 8) * 0x01010000u, low = (byte)(a >> 16) * 0x0101u | (byte)(a >> 24) * 0x01010000u;
            Rows(_y[(y * _sy + x)..], _sy, top, top, low, low);
            uint u = (byte)(a >> 32) * 0x01010101u, v = (byte)(a >> 40) * 0x01010101u;
            Rows(_u[(y * _su + x)..], _su, u, u, u, u);
            Rows(_v[(y * _sv + x)..], _sv, v, v, v, v);
        }
    }

    /// <summary>Little endian values; 0 after the end.</summary>
    private ref struct Reader(ReadOnlySpan<byte> s)
    {
        private readonly ReadOnlySpan<byte> _s = s;
        public int Pos;
        public readonly int Left => _s.Length - Pos;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Byte() { int p = Pos; if ((uint)p >= (uint)_s.Length) return 0; Pos = p + 1; return _s[p]; }
        public uint Le16() { if (Left < 2) { Pos = _s.Length; return 0; } Pos += 2; return BinaryPrimitives.ReadUInt16LittleEndian(_s[(Pos - 2)..]); }
        public uint Le32() { if (Left < 4) { Pos = _s.Length; return 0; } Pos += 4; return BinaryPrimitives.ReadUInt32LittleEndian(_s[(Pos - 4)..]); }
    }

    public void roqvideo_decode_frame(RoqContext ri, GetByteContext gb)
    {
        var r = new Reader(gb.buffer.A.AsSpan(gb.buffer.O, gb.buffer_end.O - gb.buffer.O));
        uint id = 0, arg = 0, size = 0;
        while (r.Left >= 8)
        {
            id = r.Le16(); size = r.Le32(); arg = r.Le16();
            if (id == 0x1011) break;
            if (id != 0x1002) continue;
            int cells = (int)(arg >> 8), quads = (int)(arg & 255);
            if (cells == 0) cells = 256;
            if (quads == 0 && cells * 6 < size) quads = 256;
            for (int i = 0; i < cells; i++)
            {
                ulong c = 0;
                for (int j = 0; j < 48; j += 8) c |= (ulong)r.Byte() << j;
                _cells[i] = c;
            }
            for (int i = 0; i < quads; i++)
            {
                uint q = 0;
                for (int j = 0; j < 32; j += 8) q |= (uint)r.Byte() << j;
                _quads[i] = q;
            }
        }

        long end = r.Pos + (long)Math.Min(size, (uint)r.Left);
        ReadOnlySpan<ulong> cb = _cells.AsSpan(0, 256); ReadOnlySpan<uint> qb = _quads.AsSpan(0, 256);
        var t = new Target(ri.current_frame);
        int flags = 0, at = -1, xpos = 0, ypos = 0, dx = 8 - (sbyte)(arg >> 8), dy = 8 - (sbyte)arg;
        while (r.Pos < end)
        {
            for (int b = 0; b < 4; b++)
            {
                int xp = xpos + (b & 1) * 8, yp = ypos + (b >> 1) * 8;
                if (r.Pos >= end) return;
                if (at < 0) { flags = (int)r.Le16(); at = 7; }
                int id8 = flags >> at-- * 2 & 3;
                if (id8 == 1)
                {
                    int m = r.Byte();
                    ff_apply_motion_8x8(ri, xp, yp, dx - (m >> 4), dy - (m & 15));
                }
                else if (id8 == 2)
                {
                    uint q = qb[r.Byte()];
                    t.Double(xp, yp, cb[(byte)q]); t.Double(xp + 4, yp, cb[(byte)(q >> 8)]);
                    t.Double(xp, yp + 4, cb[(byte)(q >> 16)]); t.Double(xp + 4, yp + 4, cb[(int)(q >> 24)]);
                }
                else if (id8 == 3)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int x = xp + (k & 1) * 4, y = yp + (k >> 1) * 4;
                        if (r.Pos >= end) return;
                        if (at < 0) { flags = (int)r.Le16(); at = 7; }
                        int id4 = flags >> at-- * 2 & 3;
                        if (id4 == 1)
                        {
                            int m = r.Byte();
                            ff_apply_motion_4x4(ri, x, y, dx - (m >> 4), dy - (m & 15));
                        }
                        else if (id4 == 2)
                        {
                            uint q = qb[r.Byte()];
                            t.Four(x, y, cb[(byte)q], cb[(byte)(q >> 8)], cb[(byte)(q >> 16)], cb[(int)(q >> 24)]);
                        }
                        else if (id4 == 3)
                        {
                            ulong c0 = cb[r.Byte()], c1 = cb[r.Byte()], c2 = cb[r.Byte()], c3 = cb[r.Byte()];
                            t.Four(x, y, c0, c1, c2, c3);
                        }
                    }
                }
            }
            xpos += 16;
            if (xpos >= ri.width) { xpos -= ri.width; ypos += 16; }
            if (ypos >= ri.height) break;
        }
    }
}
