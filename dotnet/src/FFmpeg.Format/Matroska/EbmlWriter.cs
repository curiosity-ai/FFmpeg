// Port of the EBML writer of libavformat/matroskaenc.c (LGPL-2.1-or-later).
using System.Text;
using FFmpeg.Format.Mux;
using FFmpeg.Util;

namespace FFmpeg.Format.Matroska;

/// <summary>Functions that write single elements.</summary>
internal static class Ebml
{
    public static int IdSize(uint id) => (MathUtil.Log2(id) + 7) / 8;

    /// <summary>ebml_num_size: bytes of a variable length number.</summary>
    public static int NumSize(ulong num)
    {
        int n = 1;
        while ((num >>= 7) != 0) n++;
        return n;
    }

    /// <summary>ebml_length_size.</summary>
    public static int LengthSize(ulong length) => NumSize(length + 1);

    public static int UIntSize(ulong v)
    {
        int n = 1;
        while ((v >>= 8) != 0) n++;
        return n;
    }

    public static void BigEndian(IOWriter io, ulong v, int bytes)
    {
        for (int i = bytes - 1; i >= 0; i--) io.WriteByte((byte)(v >> (i * 8)));
    }

    public static void Id(IOWriter io, uint id) => BigEndian(io, id, IdSize(id));
    public static void Num(IOWriter io, ulong num, int bytes) => BigEndian(io, num | 1UL << (bytes * 7), bytes);
    public static void Length(IOWriter io, ulong length, int bytes = 0) => Num(io, length, bytes == 0 ? LengthSize(length) : bytes);

    public static void UnknownSize(IOWriter io, int bytes)
    {
        io.WriteByte((byte)(0x1ff >> bytes));
        for (int i = 1; i < bytes; i++) io.WriteByte(0xff);
    }

    public static void Fill(IOWriter io, byte b, long n)
    {
        Span<byte> block = stackalloc byte[256];
        block.Fill(b);
        for (; n > 0; n -= Math.Min(n, block.Length)) io.Write(block[..(int)Math.Min(n, block.Length)]);
    }

    public static void Uid(IOWriter io, uint id, ulong uid)
    {
        Id(io, id);
        io.WriteByte(0x88);
        io.WriteU64BE(uid);
    }

    public static void UInt(IOWriter io, uint id, ulong v)
    {
        int n = UIntSize(v);
        Id(io, id);
        Length(io, (ulong)n);
        BigEndian(io, v, n);
    }

    public static void Float(IOWriter io, uint id, double v) => Uid(io, id, BitConverter.DoubleToUInt64Bits(v));

    public static void Binary(IOWriter io, uint id, ReadOnlySpan<byte> d)
    {
        Id(io, id);
        Length(io, (ulong)d.Length);
        io.Write(d);
    }

    public static void String(IOWriter io, uint id, string s) => Binary(io, id, Encoding.UTF8.GetBytes(s));

    /// <summary>put_ebml_void: size includes the header and is at least 2.</summary>
    public static void Void(IOWriter io, long size)
    {
        Id(io, MkvId.EbmlVoid);
        bool small = size < 10;
        size -= small ? 2 : 9;
        Length(io, (ulong)size, small ? 1 : 8);
        Fill(io, 0, size);
    }

    /// <summary>start_ebml_master.</summary>
    public static (long Pos, int SizeBytes) StartMaster(IOWriter io, uint id, ulong expectedSize = 0)
    {
        int bytes = expectedSize != 0 ? LengthSize(expectedSize) : 8;
        Id(io, id);
        UnknownSize(io, bytes);
        return (io.Position, bytes);
    }

    public static void EndMaster(IOWriter io, (long Pos, int SizeBytes) m)
    {
        long pos = io.Position;
        io.Seek(m.Pos - m.SizeBytes);
        Length(io, (ulong)(pos - m.Pos), m.SizeBytes);
        io.Seek(pos);
    }
}

/// <summary>EbmlWriter: collects a small tree of elements and writes it with minimal length fields. Reusable; no allocations once warm.</summary>
internal sealed class EbmlTree(MatroskaMuxer mux)
{
    private enum Kind : byte { UInt, SInt, Eight, Binary, Block, Master }

    private struct Element
    {
        public uint Id;
        public Kind Kind;
        public int LengthSize, Children, Parent;
        public long Size;
        public ulong Value;
        public ReadOnlyMemory<byte> Data;
    }

    private Element[] _e = new Element[64];
    private int _master = -1;

    public int Count { get; private set; }

    public void Clear()
    {
        Array.Clear(_e, 0, Count);
        (Count, _master) = (0, -1);
    }

    private ref Element Add(uint id, Kind kind)
    {
        if (Count == _e.Length) Array.Resize(ref _e, Count * 2);
        ref var e = ref _e[Count++];
        (e.Id, e.Kind) = (id, kind);
        return ref e;
    }

    public void Open(uint id)
    {
        ref var e = ref Add(id, Kind.Master);
        (e.Parent, e.Children) = (_master, -1);
        _master = Count - 1;
    }

    public void Close()
    {
        ref var e = ref _e[_master];
        e.Children = Count - _master - 1;
        _master = e.Parent;
    }

    /// <summary>Closes the master, or removes it when it is empty.</summary>
    public void CloseOrDiscard()
    {
        if (_master != Count - 1)
        {
            Close();
            return;
        }
        _master = _e[_master].Parent;
        _e[--Count] = default;
    }

    public void UInt(uint id, ulong v) => Add(id, Kind.UInt).Value = v;
    public void SInt(uint id, long v) => Add(id, Kind.SInt).Value = (ulong)v;
    public void Uid(uint id, ulong v) => Add(id, Kind.Eight).Value = v;
    public void Float(uint id, double v) => Add(id, Kind.Eight).Value = BitConverter.DoubleToUInt64Bits(v);
    public void Binary(uint id, ReadOnlyMemory<byte> d) => Add(id, Kind.Binary).Data = d;
    public void String(uint id, string s) => Binary(id, Encoding.UTF8.GetBytes(s));
    /// <summary>A pseudo element for the current block of the muxer.</summary>
    public void Block() => Add(MkvId.Block, Kind.Block);

    /// <summary>Turns a BlockGroup that only has a Block into a SimpleBlock.</summary>
    public void MakeSimpleBlock()
    {
        _e[0] = _e[1];
        _e[1] = default;
        _e[0].Id = MkvId.Simpleblock;
        (Count, _master) = (1, -1);
    }

    /// <summary>Returns the number of descendants of the element.</summary>
    private int Measure(int i, int remaining)
    {
        ref var e = ref _e[i];
        int children = 0;
        switch (e.Kind)
        {
            case Kind.UInt: e.Size = Ebml.UIntSize(e.Value); break;
            case Kind.SInt: e.Size = Ebml.UIntSize(unchecked(2 * (ulong)((long)e.Value < 0 ? ~(long)e.Value : (long)e.Value))); break;
            case Kind.Eight: e.Size = 8; break;
            case Kind.Binary: e.Size = e.Data.Length; break;
            case Kind.Block: e.Size = mux.MeasureBlock(); break;
            case Kind.Master:
                children = e.Children = e.Children >= 0 ? e.Children : remaining - 1;
                long total = 0;
                for (int n = 1; n <= children; n++)
                {
                    int sub = Measure(i + n, children - n + 1);
                    ref var c = ref _e[i + n];
                    total += Ebml.IdSize(c.Id) + c.LengthSize + c.Size;
                    n += sub;
                }
                e.Size = total;
                break;
        }
        if (e.Size > int.MaxValue) throw FFmpegException.InvalidArgument("EBML element too large");
        e.LengthSize = Ebml.LengthSize((ulong)e.Size);
        return children;
    }

    /// <summary>ebml_writer_write; clears the tree.</summary>
    public void Write(IOWriter io)
    {
        for (int i = 0; i < Count; i++) i += Measure(i, Count - i);
        foreach (ref var e in _e.AsSpan(0, Count))
        {
            Ebml.Id(io, e.Id);
            Ebml.Num(io, (ulong)e.Size, e.LengthSize);
            switch (e.Kind)
            {
                case Kind.UInt or Kind.SInt: Ebml.BigEndian(io, e.Value, (int)e.Size); break;
                case Kind.Eight: io.WriteU64BE(e.Value); break;
                case Kind.Binary: io.Write(e.Data.Span); break;
                case Kind.Block: mux.WriteBlock(io); break;
            }
        }
        Clear();
    }
}
