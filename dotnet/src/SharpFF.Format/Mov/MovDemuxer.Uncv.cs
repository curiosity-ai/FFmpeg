// Port of the uncompressed video (ISO/IEC 23001-17) parts of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Mov;

/// <summary>MOVUncc. Packed is the bitwise or of all fields that have to be zero in the layouts that are supported.</summary>
internal sealed record UncvLayout(int Version, uint Profile, (int Index, int Depth, int Format, int Align)[] Components, int Interleave, uint Packed);

internal sealed partial class MovDemuxer
{
    private void ReadUncC(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        var sc = Track(st);
        if (sc.Uncv is not null || atom.Size < 8) throw SharpFFException.InvalidData("invalid uncC box");
        int version = pb.ReadByte();
        pb.ReadU24BE();
        uint profile = pb.ReadU32LE();
        if (version == 1)
        {
            if (atom.Size > 8) throw SharpFFException.InvalidData("invalid uncC box");
            sc.Uncv = new(1, profile, [], 0, 0);
            return;
        }
        if (version != 0 || atom.Size < 12) throw SharpFFException.InvalidData("invalid uncC box");
        uint count = pb.ReadU32BE();
        if (count == 0 || atom.Size != 36 + count * 5L || pb.Remaining(count * 5L) < count * 5L) throw SharpFFException.InvalidData("invalid uncC box");
        var comps = new (int, int, int, int)[count];
        foreach (ref var c in comps.AsSpan()) c = (pb.ReadU16BE(), pb.ReadByte() + 1, pb.ReadByte(), pb.ReadByte());
        uint packed = (uint)pb.ReadByte();
        int interleave = pb.ReadByte();
        packed |= pb.ReadU16BE();
        for (int i = 0; i < 5; i++) packed |= pb.ReadU32BE();
        sc.Uncv = new(0, profile, comps, interleave, packed);
    }

    private void ReadCmpd(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        var sc = Track(st);
        if (sc.UncvTypes is not null || atom.Size < 4) throw SharpFFException.InvalidData("invalid cmpd box");
        uint count = pb.ReadU32BE();
        if (count == 0 || atom.Size < 4 + count * 2L) throw SharpFFException.InvalidData("invalid cmpd box");
        var d = ReadSize(pb, count * 2L);
        var types = new ushort[count];
        for (int i = 0; i < types.Length; i++)
        {
            types[i] = (ushort)(d[2 * i] << 8 | d[2 * i + 1]);
            if (types[i] >= 0x8000) throw SharpFFException.NotSupported("user-defined component type URI");
        }
        sc.UncvTypes = types;
    }

    /// <summary>mov_uncv_set_pix_fmt.</summary>
    private static PixelFormat UncvFormat(MovTrack sc)
    {
        var u = sc.Uncv ?? throw SharpFFException.InvalidData("missing uncC box");
        if (u.Version == 1)
            return u.Profile == Bytes.Tag("rgb3") ? PixelFormat.Rgb24 : u.Profile == Bytes.Tag("rgba") ? PixelFormat.Rgba : throw SharpFFException.NotSupported("uncompressed video profile");
        var types = sc.UncvTypes ?? throw SharpFFException.InvalidData("missing cmpd box");
        foreach (var (index, _, format, align) in u.Components)
        {
            if (index >= types.Length) throw SharpFFException.InvalidData("component index out of range");
            if (types[index] != 0 || format != 0 || align != 0) throw SharpFFException.NotSupported("uncompressed video component type");
        }
        if (u.Packed != 0 || u.Interleave > 1 || u.Components is not [(_, 8, _, _)]) throw SharpFFException.NotSupported("uncompressed video layout");
        return PixelFormat.Gray;
    }
}
