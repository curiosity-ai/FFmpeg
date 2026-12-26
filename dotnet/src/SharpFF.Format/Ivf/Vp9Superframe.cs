// Port of libavcodec/bsf/vp9_superframe.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Ivf;

/// <summary>Merges invisible frames with the next visible one into a superframe.</summary>
internal sealed class Vp9Superframe
{
    private const int MaxCache = 8;
    private readonly int[] _sizes = new int[MaxCache];
    private byte[] _data = [], _out = [];
    private int _count, _used;

    /// <summary>False when the frame was only cached; otherwise data is what to write.</summary>
    public bool Filter(ref ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return _count == 0 ? true : throw SharpFFException.InvalidData("empty packet after an invisible frame");
        int marker = data[^1];
        bool superframe = false;
        if ((marker & 0xe0) == 0xc0)
        {
            int size = 2 + (1 + (marker & 7)) * (1 + (marker >> 3 & 3));
            superframe = data.Length >= size && data[^size] == marker;
        }
        var gb = new BitReader(data);
        gb.Read(2);
        int profile = gb.ReadBit1() | gb.ReadBit1() << 1;
        if (profile == 3) gb.ReadBit1();
        bool invisible = false;
        if (!gb.ReadBit())
        {
            gb.ReadBit();
            invisible = !gb.ReadBit();
        }
        if (superframe && _count > 0) throw SharpFFException.NotSupported("Mixing of superframe syntax and naked VP9 frames not supported");
        if ((!invisible || superframe) && _count == 0) return true;
        if (_count + 1 >= MaxCache) throw SharpFFException.InvalidData("Too many invisible frames");
        if (_data.Length - _used < data.Length) Array.Resize(ref _data, Math.Max(_used + data.Length, _data.Length * 2));
        data.CopyTo(_data.AsSpan(_used));
        _used += data.Length;
        _sizes[_count++] = data.Length;
        if (invisible) return false;

        // merge_superframe
        var sizes = _sizes.AsSpan(0, _count);
        int max = 0;
        foreach (int s in sizes) max = Math.Max(max, s);
        int mag = BitOperations.Log2((uint)max) >> 3, total = _used + 2 + (mag + 1) * _count;
        if (_out.Length < total) _out = new byte[total * 2];
        _data.AsSpan(0, _used).CopyTo(_out);
        int p = _used;
        _out[p++] = (byte)(marker = 0xC0 + (mag << 3) + _count - 1);
        foreach (int s in sizes)
            for (int i = 0; i <= mag; i++) _out[p++] = (byte)(s >> 8 * i);
        _out[p++] = (byte)marker;
        (_count, _used) = (0, 0);
        data = _out.AsSpan(0, p);
        return true;
    }
}
