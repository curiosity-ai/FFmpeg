// The dynamic buffers of libavformat/aviobuf.c (LGPL-2.1-or-later).
using System.Buffers;

namespace SharpFF.Format.Mux;

/// <summary>avio_open_dyn_buf: a writer into growing pooled memory. <see cref="Reset"/> keeps the memory for the next use.</summary>
internal sealed class DynBuffer : IDisposable
{
    private readonly PooledStream _s;
    public readonly IOWriter IO;

    public DynBuffer(int capacity = 0) => IO = new(_s = new(capacity));

    public int Length => (int)Math.Max(IO.Position, _s.Length);

    /// <summary>Everything written so far, whatever the current position is; valid until the next write.</summary>
    public ReadOnlySpan<byte> Data
    {
        get
        {
            IO.Flush();
            return _s.Written;
        }
    }

    public void Reset()
    {
        IO.Seek(0);
        _s.SetLength(0);
    }

    public void Dispose() => IO.Dispose();

    /// <summary>A MemoryStream whose arrays come from the shared pool.</summary>
    private sealed class PooledStream(int capacity) : Stream
    {
        private byte[] _d = capacity > 0 ? ArrayPool<byte>.Shared.Rent(capacity) : [];
        private int _length, _pos;

        public ReadOnlySpan<byte> Written => _d.AsSpan(0, _length);

        private void Reserve(int n)
        {
            if (n <= _d.Length) return;
            var d = ArrayPool<byte>.Shared.Rent((int)Math.Min(Math.Max((long)n, Math.Max(_d.Length * 2L, 4096)), Array.MaxLength));
            _d.AsSpan(0, _length).CopyTo(d);
            if (_d.Length > 0) ArrayPool<byte>.Shared.Return(_d);
            _d = d;
        }

        public override void Write(ReadOnlySpan<byte> b)
        {
            Reserve(checked(_pos + b.Length));
            if (_pos > _length) _d.AsSpan(_length, _pos - _length).Clear();
            b.CopyTo(_d.AsSpan(_pos));
            _pos += b.Length;
            _length = Math.Max(_length, _pos);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> b)
        {
            int n = Math.Clamp(_length - _pos, 0, b.Length);
            _d.AsSpan(Math.Min(_pos, _length), n).CopyTo(b);
            _pos += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void SetLength(long value)
        {
            Reserve(checked((int)value));
            if (value > _length) _d.AsSpan(_length, (int)value - _length).Clear();
            _length = (int)value;
            _pos = Math.Min(_pos, _length);
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = offset + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? _pos : _length);
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _pos; set => _pos = checked((int)value); }
        public override void Flush() { }

        protected override void Dispose(bool disposing)
        {
            if (_d.Length > 0) ArrayPool<byte>.Shared.Return(_d);
            (_d, _length, _pos) = ([], 0, 0);
        }
    }
}
