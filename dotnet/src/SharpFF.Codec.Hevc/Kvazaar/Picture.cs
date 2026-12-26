// Port of kvazaar src/image.c, src/imagelist.c and src/videoframe.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using SharpFF.Util;

namespace SharpFF.Codec.Kvazaar;

/// <summary>A 4:2:0 picture. The arrays are longer than the picture so that vectors can be loaded past the end of the last row.</summary>
internal class Picture(int width, int height)
{
    private const int Tail = 64;

    public readonly int Width = width, Height = height;
    public readonly byte[] Y = new byte[width * height + Tail], U = new byte[width * height / 4 + Tail], V = new byte[width * height / 4 + Tail];
    public long Pts, Dts;

    public int Stride => Width;
    public byte[] Plane(int plane) => plane == 0 ? Y : plane == 1 ? U : V;
    public int PlaneStride(int plane) => plane == 0 ? Width : Width / 2;
    public int PlaneHeight(int plane) => plane == 0 ? Height : Height / 2;
}

/// <summary>A reconstructed picture with what motion vector prediction needs to know of it.</summary>
internal sealed class CodedPicture(int width, int height) : Picture(width, height)
{
    public const int MaxReferences = 16;

    public readonly CuArray Cus = new(width, height);
    public int Poc;
    /// <summary>The picture order counts of the references of this picture.</summary>
    public readonly int[] RefPocs = new int[MaxReferences];
    /// <summary>L0 and L1: indexes into <see cref="RefPocs"/>.</summary>
    public readonly byte[][] RefLists = [new byte[MaxReferences], new byte[MaxReferences]];
    /// <summary>Number of owners; the picture returns to the pool without any.</summary>
    public int Users;
}

/// <summary>Pictures for reuse.</summary>
internal sealed class PicturePool(int width, int height)
{
    private readonly Stack<Picture> _sources = new();
    private readonly Stack<CodedPicture> _coded = new();

    public Picture RentSource() => _sources.TryPop(out Picture? p) ? p : new Picture(width, height);
    public void Return(Picture p) => _sources.Push(p);

    /// <summary>A picture with one user and empty block information.</summary>
    public CodedPicture RentCoded()
    {
        if (_coded.TryPop(out CodedPicture? p)) Array.Clear(p.Cus.Data);
        else p = new CodedPicture(width, height);
        p.Users = 1;
        return p;
    }

    public void Release(CodedPicture? p)
    {
        if (p != null && --p.Users == 0) _coded.Push(p);
    }
}

/// <summary>The pictures that the next one may refer to, newest first.</summary>
internal sealed class ReferenceList(PicturePool pool)
{
    private readonly CodedPicture[] _pictures = new CodedPicture[CodedPicture.MaxReferences];

    public int Count { get; private set; }
    public CodedPicture this[int i] => (uint)i < (uint)_pictures.Length ? _pictures[i] ?? throw Missing() : throw Missing();

    // With some GOP structures kvazaar 2.3.2 predicts from a picture that is not in its lists and crashes.
    private static SharpFFException Missing() => new(ErrorCode.Bug, "kvazaar cannot encode this GOP structure: it uses a reference picture that does not exist.");

    public void Add(CodedPicture p)
    {
        p.Users++;
        if (Count == _pictures.Length) RemoveAt(Count - 1);
        Array.Copy(_pictures, 0, _pictures, 1, Count++);
        _pictures[0] = p;
    }

    public void RemoveAt(int i)
    {
        pool.Release(_pictures[i]);
        Array.Copy(_pictures, i + 1, _pictures, i, --Count - i);
    }

    public void CopyFrom(ReferenceList other)
    {
        while (Count > 0) RemoveAt(Count - 1);
        for (int i = other.Count - 1; i >= 0; i--) Add(other[i]);
    }
}
