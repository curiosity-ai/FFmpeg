// Port of DiracFrame of libavcodec/diracdec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Dirac;

/// <summary>A slot of the picture buffer. It is free while it has no frame.</summary>
internal sealed class DiracPicture(Stack<byte[]> spare)
{
    /// <summary>EDGE_WIDTH / 2: the border that motion compensation can use without a copy.</summary>
    public const int Edge = 8;

    public Frame? Frame;
    public uint Number;
    /// <summary>Used by later pictures; waits for its turn in the output.</summary>
    public bool IsReference, IsDelayed;
    /// <summary>[plane][0..3]: the plane and its versions moved by half a sample to the right, down and both, with the offset of the first sample.</summary>
    public readonly (byte[] Data, int Origin)[][] Planes = [new (byte[], int)[4], new (byte[], int)[4], new (byte[], int)[4]];
    private readonly bool[] _hasEdges = new bool[3], _isInterpolated = new bool[3];

    public void Attach(Frame frame)
    {
        Frame = frame;
        for (int i = 0; i < 3; i++)
        {
            Planes[i][0] = (frame.Planes[i].Buffer!.Array, frame.Planes[i].Offset);
            _hasEdges[i] = _isInterpolated[i] = false;
        }
    }

    /// <summary>Gives the moved planes back for other pictures.</summary>
    public void Detach()
    {
        Frame = null;
        foreach (var p in Planes)
            for (int i = 1; i < 4; i++)
            {
                if (p[i].Data is { } a) spare.Push(a);
                p[i] = default;
            }
    }

    /// <summary>A free array that is large enough and not much too large; arrays of an earlier size go away.</summary>
    private byte[] TakeSpare(int size)
    {
        while (spare.TryPop(out var a)) if (a.Length >= size && a.Length >> 3 <= size) return a;
        return new byte[size];
    }

    /// <summary>interpolate_refplane: makes a plane ready for use as a reference. The moved versions are only made if they are needed.</summary>
    public void Prepare(int plane, int width, int height, bool subSample)
    {
        var p = Planes[plane];
        int stride = Frame!.Planes[plane].Stride;
        if (!_hasEdges[plane]) DiracDsp.DrawEdges(p[0].Data, p[0].Origin, stride, width, height);
        _hasEdges[plane] = true;
        if (!subSample || _isInterpolated[plane]) return;
        int size = (height + 2 * Edge) * stride + 128, origin = Edge * stride + 16;
        for (int i = 1; i < 4; i++) p[i] = (TakeSpare(size), origin);
        DiracDsp.Interpolate(p[0].Data, p[0].Origin, p[1].Data, p[2].Data, p[3].Data, origin, stride, width, height);
        for (int i = 1; i < 4; i++) DiracDsp.DrawEdges(p[i].Data, origin, stride, width, height);
        _isInterpolated[plane] = true;
    }
}
