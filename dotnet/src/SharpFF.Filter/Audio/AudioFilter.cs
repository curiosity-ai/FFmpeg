// Common base of the audio filters (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>The samples of a frame as typed arrays: one per channel for planar formats, one interleaved array for packed formats.</summary>
internal sealed class Samples<T> where T : struct
{
    private T[][] _p = [];

    /// <summary>Values per array.</summary>
    public int Length { get; private set; }
    public int Planes { get; private set; }
    public T[] this[int plane] => _p[plane];
    public Span<T> Span(int plane) => _p[plane].AsSpan(0, Length);

    /// <summary>Makes room; the content is undefined.</summary>
    public Samples<T> Alloc(int planes, int length)
    {
        if (_p.Length < planes) Array.Resize(ref _p, planes);
        for (int i = 0; i < planes; i++) if (_p[i] is null || _p[i].Length < length) _p[i] = new T[Math.Max(length, (_p[i]?.Length ?? 0) * 2)];
        (Planes, Length) = (planes, length);
        return this;
    }

    /// <summary>Appends zeros.</summary>
    public void Pad(int length)
    {
        for (int i = 0; i < Planes; i++)
        {
            if (_p[i].Length < length) Array.Resize(ref _p[i], length);
            _p[i].AsSpan(Length, length - Length).Clear();
        }
        Length = length;
    }

    public Samples<T> AllocLike(Samples<T> s) => Alloc(s.Planes, s.Length);

    public Samples<T> Load(Frame f)
    {
        Alloc(f.PlaneCount, f.SampleCount * (f.SampleFormat.IsPlanar ? 1 : f.ChannelLayout.Channels));
        for (int i = 0; i < Planes; i++) Read(f.AudioData(i), _p[i], 0, Length);
        return this;
    }

    public void Save(Frame f)
    {
        for (int i = 0; i < Planes; i++) Write(_p[i], 0, Length, f.AudioData(i));
    }

    public Samples<T> Clear()
    {
        for (int i = 0; i < Planes; i++) Span(i).Clear();
        return this;
    }

    public static void Read(ReadOnlySpan<byte> s, T[] d, int offset, int count)
    {
        if (typeof(T) == typeof(double)) Bytes.Read(s, ((double[])(object)d).AsSpan(offset, count));
        else if (typeof(T) == typeof(float)) Bytes.Read(s, ((float[])(object)d).AsSpan(offset, count));
        else if (typeof(T) == typeof(short)) Bytes.Read(s, ((short[])(object)d).AsSpan(offset, count));
        else Bytes.Read(s, ((int[])(object)d).AsSpan(offset, count));
    }

    public static void Write(T[] s, int offset, int count, Span<byte> d)
    {
        if (typeof(T) == typeof(double)) Bytes.Write(((double[])(object)s).AsSpan(offset, count), d);
        else if (typeof(T) == typeof(float)) Bytes.Write(((float[])(object)s).AsSpan(offset, count), d);
        else if (typeof(T) == typeof(short)) Bytes.Write(((short[])(object)s).AsSpan(offset, count), d);
        else Bytes.Write(((int[])(object)s).AsSpan(offset, count), d);
    }
}

/// <summary>A filter with audio inputs and one audio output.</summary>
public abstract class AudioFilter : Filter
{
    protected AudioFilter(int inputs = 1)
    {
        InputTypes = new MediaType[inputs];
        Array.Fill(InputTypes, MediaType.Audio);
        OutputTypes = [MediaType.Audio];
    }

    protected void Warn(string s) => Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] {s}");

    protected int Channels => Outputs.Length > 0 && Outputs[0]!.Type == MediaType.Audio ? Outputs[0]!.Layout.Channels : In.Layout.Channels;

    /// <summary>A frame with the properties of <paramref name="f"/> whose samples may be overwritten: f itself if possible, else f is recycled.</summary>
    protected Frame Writable(Frame f)
    {
        var d = AudioUtil.Target(this, f, out bool same);
        if (!same) Graph.Recycle(f);
        return d;
    }

    /// <summary>Sends <paramref name="s"/> with the properties of the frame, which is consumed.</summary>
    internal void Send<T>(Frame f, Samples<T> s, int pad = 0) where T : struct
    {
        f = Writable(f);
        s.Save(f);
        Send(pad, f);
    }
}
