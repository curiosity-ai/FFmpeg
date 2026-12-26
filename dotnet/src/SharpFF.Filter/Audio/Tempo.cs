// Port of libavfilter/af_atempo.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>Changes the tempo without the pitch: overlapping windowed fragments are aligned by cross-correlation (WSOLA).</summary>
public sealed class ATempoFilter : Filter
{
    private enum State { LoadFragment, AdjustPosition, ReloadFragment, OutputOverlapAdd }

    private sealed class Fragment
    {
        public long In, Out;
        public byte[] Data = [];
        public int Samples;
        public float[] Input = [], Spectrum = [];
    }

    private interface ITempoSample
    {
        static abstract int Size { get; }
        static abstract float Max { get; }
        static abstract float Load(ReadOnlySpan<byte> s);
        static abstract void Store(Span<byte> d, float v);
    }

    /// <summary>Converts as many samples as there are floats.</summary>
    private static void Load<T>(ReadOnlySpan<byte> s, Span<float> d) where T : struct, ITempoSample
    {
        s = s[..(d.Length * T.Size)];
        int i = 0;
        if (typeof(T) == typeof(S16))
            for (; i <= d.Length - 8; i += 8) Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.Create(s.Slice(2 * i, 16)).AsInt16().ToVector256())).CopyTo(d.Slice(i, 8));
        else if (typeof(T) == typeof(F32))
        {
            Bytes.Read(s, d);
            return;
        }
        for (; i < d.Length; i++) d[i] = T.Load(s.Slice(i * T.Size, T.Size));
    }

    private static void Store<T>(Span<byte> d, ReadOnlySpan<float> s) where T : struct, ITempoSample
    {
        d = d[..(s.Length * T.Size)];
        int i = 0;
        if (typeof(T) == typeof(S16))
            for (; i <= s.Length - 16; i += 16)
                Vector256.Narrow(Vector256.ConvertToInt32(Vector256.Create(s.Slice(i, 8))), Vector256.ConvertToInt32(Vector256.Create(s.Slice(i + 8, 8)))).AsByte().CopyTo(d.Slice(2 * i, 32));
        else if (typeof(T) == typeof(F32))
        {
            Bytes.Write(s, d);
            return;
        }
        for (; i < s.Length; i++) T.Store(d.Slice(i * T.Size, T.Size), s[i]);
    }

    private const int ChunkSize = 512;

    private readonly struct U8 : ITempoSample
    {
        public static int Size => 1;
        public static float Max => 127;
        public static float Load(ReadOnlySpan<byte> s) => s[0];
        public static void Store(Span<byte> d, float v) => d[0] = (byte)(int)v;
    }
    private readonly struct S16 : ITempoSample
    {
        public static int Size => 2;
        public static float Max => 32767;
        public static float Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt16LittleEndian(s);
        public static void Store(Span<byte> d, float v) => BinaryPrimitives.WriteInt16LittleEndian(d, (short)(int)v);
    }
    private readonly struct S32 : ITempoSample
    {
        public static int Size => 4;
        public static float Max => 2147483647;
        public static float Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt32LittleEndian(s);
        public static void Store(Span<byte> d, float v) => BinaryPrimitives.WriteInt32LittleEndian(d, CMath.ToInt(v));
    }
    private readonly struct F32 : ITempoSample
    {
        public static int Size => 4;
        public static float Max => 1;
        public static float Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadSingleLittleEndian(s);
        public static void Store(Span<byte> d, float v) => BinaryPrimitives.WriteSingleLittleEndian(d, v);
    }
    private readonly struct F64 : ITempoSample
    {
        public static int Size => 8;
        public static float Max => 1;
        public static float Load(ReadOnlySpan<byte> s) => (float)BinaryPrimitives.ReadDoubleLittleEndian(s);
        public static void Store(Span<byte> d, float v) => BinaryPrimitives.WriteDoubleLittleEndian(d, v);
    }

    private double _tempo;
    private int _channels, _stride, _window, _ring, _size, _head, _tail;
    private byte[] _buffer = [];
    private float[] _hann = [], _corrIn = [], _corr = [];
    private ExactRdft<float> _forward = null!, _inverse = null!;
    private readonly Fragment[] _frag = [new(), new()];
    private long _posIn, _posOut, _nfrag, _startPts = FFConst.NoPts, _samplesOut;
    private State _state;
    private Frame? _dst;
    private int _dstPos, _dstEnd;

    private Fragment Current => _frag[(int)(_nfrag & 1)];
    private Fragment Previous => _frag[(int)((_nfrag + 1) & 1)];

    public ATempoFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init() => _tempo = Options.Double("tempo", 0.5, 100);

    /// <summary>Positions where the tempo changed last.</summary>
    private long _originIn, _originOut;

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "tempo") return false;
        Options.Set(Name, cmd, arg);
        Init();
        (_originIn, _originOut) = (Previous.In + _window / 2, Previous.Out + _window / 2);
        return true;
    }

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.U8, SampleFormat.S16, SampleFormat.S32, SampleFormat.Flt, SampleFormat.Dbl);

    protected internal override void ConfigureOutput(Link o)
    {
        _channels = In.Layout.Channels;
        _stride = In.SampleFormat.BytesPerSample * _channels;
        _window = In.SampleRate / 24;
        if (_window < 2) throw SharpFFException.InvalidArgument("atempo: sample rate too low");
        _window = (int)BitOperations.RoundUpToPowerOf2((uint)_window);
        foreach (var f in _frag)
        {
            f.Data = new byte[_window * _stride];
            f.Input = new float[2 * (_window + 1)];
            f.Spectrum = new float[2 * (_window + 1)];
        }
        _forward = new(2 * _window, false);
        _inverse = new(2 * _window, true);
        _corrIn = new float[2 * (_window + 1)];
        _corr = new float[2 * _window];
        _ring = _window * 3;
        _buffer = new byte[_ring * _stride];
        _hann = new float[_window];
        for (int i = 0; i < _window; i++) _hann[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * (i / (double)(_window - 1)))));
        _frag[0].In = _frag[0].Out = -(_window / 2);
    }

    /// <summary>yae_init_xdat: mono down-mix that takes the loudest channel.</summary>
    private void Downmix<T>(Fragment f) where T : struct, ITempoSample
    {
        ReadOnlySpan<byte> src = f.Data.AsSpan(0, f.Samples * _stride);
        var x = f.Input.AsSpan(0, f.Samples);
        f.Input.AsSpan(f.Samples).Clear();
        int ch = _channels;
        if (ch == 1)
        {
            Load<T>(src, x);
            return;
        }
        if (ch == 2)
        {
            Span<float> t = stackalloc float[ChunkSize];
            while (!x.IsEmpty)
            {
                int n = Math.Min(x.Length, ChunkSize / 2);
                Load<T>(src, t[..(2 * n)]);
                LouderOfTwo(t[..(2 * n)], x[..n], T.Max);
                src = src[(2 * n * T.Size)..];
                x = x[n..];
            }
            return;
        }
        for (int i = 0; i < x.Length; i++)
        {
            float max = 0, s = 0;
            for (int c = 0; c < ch; c++, src = src[T.Size..])
            {
                float t = T.Load(src[..T.Size]), a = MathF.Abs(t);
                a = T.Max < a ? T.Max : a;
                if (c == 0 || s < a) (s, max) = (a, t);
            }
            x[i] = max;
        }
    }

    /// <summary>The channel with the larger magnitude (clipped at max) of each pair of samples, the first one if equal.</summary>
    private static void LouderOfTwo(ReadOnlySpan<float> s, Span<float> d, float max)
    {
        s = s[..(2 * d.Length)];
        int i = 0;
        var vmax = Vector256.Create(max);
        for (; i <= d.Length - 8; i += 8)
        {
            Vector256<float> p = Vector256.Create(s.Slice(2 * i, 8)), q = Vector256.Create(s.Slice(2 * i + 8, 8));
            var (lo, hi) = (Vector256.Create(p.GetLower(), q.GetLower()), Vector256.Create(p.GetUpper(), q.GetUpper()));
            Vector256<float> a, b;
            if (Avx.IsSupported) (a, b) = (Avx.Shuffle(lo, hi, 0x88), Avx.Shuffle(lo, hi, 0xdd));
            else
            {
                a = Vector256.Create(Vector128.Create(lo[0], lo[2], hi[0], hi[2]), Vector128.Create(lo[4], lo[6], hi[4], hi[6]));
                b = Vector256.Create(Vector128.Create(lo[1], lo[3], hi[1], hi[3]), Vector128.Create(lo[5], lo[7], hi[5], hi[7]));
            }
            Vector256<float> aa = Vector256.Abs(a), ab = Vector256.Abs(b);
            aa = Vector256.ConditionalSelect(Vector256.LessThan(vmax, aa), vmax, aa);
            ab = Vector256.ConditionalSelect(Vector256.LessThan(vmax, ab), vmax, ab);
            Vector256.ConditionalSelect(Vector256.LessThan(aa, ab), b, a).CopyTo(d.Slice(i, 8));
        }
        for (; i < d.Length; i++)
        {
            float a = s[2 * i], b = s[2 * i + 1], aa = MathF.Abs(a), ab = MathF.Abs(b);
            aa = max < aa ? max : aa;
            ab = max < ab ? max : ab;
            d[i] = aa < ab ? b : a;
        }
    }

    private void Analyze()
    {
        var f = Current;
        switch (In.SampleFormat)
        {
            case SampleFormat.U8: Downmix<U8>(f); break;
            case SampleFormat.S16: Downmix<S16>(f); break;
            case SampleFormat.S32: Downmix<S32>(f); break;
            case SampleFormat.Flt: Downmix<F32>(f); break;
            default: Downmix<F64>(f); break;
        }
        _forward.Transform(f.Input, f.Spectrum);
    }

    /// <summary>yae_load_data: appends input to the ring buffer up to stopHere.</summary>
    private bool LoadData(ref ReadOnlySpan<byte> src, long stopHere)
    {
        int read = (int)(stopHere - _posIn);
        if (stopHere <= _posIn) return true;
        while (_posIn < stopHere && !src.IsEmpty)
        {
            int n = Math.Min(Math.Min(read, src.Length / _stride), _ring), a = Math.Min(n, _ring - _tail);
            Append(ref src, a);
            Append(ref src, n - a);
        }
        return _posIn == stopHere;
    }

    private void Append(ref ReadOnlySpan<byte> src, int n)
    {
        if (n == 0) return;
        src[..(n * _stride)].CopyTo(_buffer.AsSpan(_tail * _stride));
        src = src[(n * _stride)..];
        _posIn += n;
        _size = Math.Min(_size + n, _ring);
        _tail = (_tail + n) % _ring;
        _head = _size < _ring ? _tail - _size : _tail;
    }

    /// <summary>yae_load_frag.</summary>
    private bool LoadFragment(ref ReadOnlySpan<byte> src, bool flush)
    {
        var f = Current;
        long stop = f.In + _window;
        if (!flush && !LoadData(ref src, stop)) return false;
        long missing = Math.Max(stop - _posIn, 0);
        int n = missing < _window ? (int)(_window - missing) : 0;
        f.Samples = n;
        long start = _posIn - _size;
        int zeros = f.In < start ? (int)Math.Min(start - f.In, n) : 0;
        if (zeros == n) return true;
        var dst = f.Data.AsSpan();
        dst[..(zeros * _stride)].Clear();
        dst = dst[(zeros * _stride)..];
        // wraps like the C code: head may be negative relative to the tail
        int na = _head < _tail ? _tail - _head : _ring - _head;
        int i0 = (int)(f.In + zeros - start), i1 = i0 < na ? 0 : i0 - na;
        int n0 = i0 < na ? Math.Min(na - i0, n - zeros) : 0, n1 = n - zeros - n0;
        _buffer.AsSpan((_head + i0) * _stride * (n0 > 0 ? 1 : 0), n0 * _stride).CopyTo(dst);
        _buffer.AsSpan(i1 * _stride, n1 * _stride).CopyTo(dst[(n0 * _stride)..]);
        return true;
    }

    private void Advance()
    {
        double step = _tempo * (_window / 2);
        _nfrag++;
        Fragment prev = Previous, f = Current;
        f.In = prev.In + (long)step;
        f.Out = prev.Out + _window / 2;
        f.Samples = 0;
    }

    /// <summary>yae_adjust_position: true when the fragment has moved.</summary>
    private bool AdjustPosition()
    {
        Fragment prev = Previous, f = Current;
        int half = _window / 2;
        int drift = (int)((prev.Out - _originOut + half) * _tempo - (double)(prev.In - _originIn + half));
        Correlate(prev.Spectrum, f.Spectrum, _corrIn);
        _inverse.Transform(_corrIn, _corr);

        int best = -drift, i0 = Math.Min(Math.Max(half - half - drift, 0), _window), i1 = Math.Max(Math.Min(half + half - drift, _window - _window / 16), 0);
        if (i1 > i0 && FindPeak(_corr.AsSpan(i0, i1 - i0), drift + i0) is var k and >= 0) best = i0 + k - half;
        if (best == 0) return false;
        f.In -= best;
        f.Samples = 0;
        return true;
    }

    private static void Correlate(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> d)
    {
        a = a[..d.Length];
        b = b[..d.Length];
        int i = 0;
        var sign = Vector256.Create(1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f);
        for (; i <= d.Length - 8; i += 8)
        {
            Vector256<float> x = Vector256.Create(a.Slice(i, 8)), y = Vector256.Create(b.Slice(i, 8));
            var yr = Vector256.Shuffle(y, Vector256.Create(0, 0, 2, 2, 4, 4, 6, 6));
            var yi = Vector256.Shuffle(y, Vector256.Create(1, 1, 3, 3, 5, 5, 7, 7));
            var xs = Vector256.Shuffle(x, Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6));
            // re = xr * yr + xi * yi, im = xi * yr - xr * yi
            (x * yr + xs * yi * sign).CopyTo(d.Slice(i));
        }
        for (; i + 1 < d.Length; i += 2) (d[i], d[i + 1]) = (a[i] * b[i] + a[i + 1] * b[i + 1], a[i + 1] * b[i] - a[i] * b[i + 1]);
    }

    /// <summary>Index of the first maximum of corr[i] * (drift + i) * i * (n - i), or -1.</summary>
    private static int FindPeak(ReadOnlySpan<float> corr, int drift)
    {
        int n = corr.Length, best = -1, i = 0;
        float metric = -float.MaxValue;
        var index = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var (vb, vi) = (Vector256.Create(-float.MaxValue), Vector256.Create(-1));
        for (; i <= n - 8; i += 8)
        {
            var ix = index + Vector256.Create(i);
            var w = Vector256.ConvertToSingle(Vector256.Create(drift) + ix) * Vector256.ConvertToSingle(ix) * Vector256.ConvertToSingle(Vector256.Create(n) - ix);
            var m = Vector256.Create(corr.Slice(i, 8)) * w;
            var gt = Vector256.GreaterThan(m, vb);
            vb = Vector256.ConditionalSelect(gt, m, vb);
            vi = Vector256.ConditionalSelect(gt.AsInt32(), ix, vi);
        }
        if (i > 0)
            for (int k = 0; k < 8; k++)
                if (vi[k] >= 0 && (vb[k] > metric || (vb[k] == metric && vi[k] < best))) (metric, best) = (vb[k], vi[k]);
        for (; i < n; i++)
        {
            float m = corr[i] * ((float)(drift + i) * i * (n - i));
            if (m > metric) (metric, best) = (m, i);
        }
        return best;
    }

    /// <summary>yae_overlap_add: blends the overlap of both fragments; false when the output frame is full.</summary>
    private bool OverlapAdd() => In.SampleFormat switch
    {
        SampleFormat.U8 => OverlapAdd<U8>(),
        SampleFormat.S16 => OverlapAdd<S16>(),
        SampleFormat.S32 => OverlapAdd<S32>(),
        SampleFormat.Flt => OverlapAdd<F32>(),
        _ => OverlapAdd<F64>(),
    };

    private bool OverlapAdd<T>() where T : struct, ITempoSample
    {
        Fragment prev = Previous, f = Current;
        long start = Math.Max(_posOut, f.Out), stop = Math.Min(prev.Out + prev.Samples, f.Out + f.Samples), overlap = stop - start;
        int ia = (int)(start - prev.Out), ib = (int)(start - f.Out);
        if (overlap < 0) throw SharpFFException.InvalidArgument("atempo: fragments do not overlap");
        int n = (int)Math.Min(overlap, (_dstEnd - _dstPos) / _stride);
        ReadOnlySpan<float> wa = _hann.AsSpan(ia, n), wb = _hann.AsSpan(ib, n);
        ReadOnlySpan<byte> a = prev.Data.AsSpan(ia * _stride, n * _stride), b = f.Data.AsSpan(ib * _stride, n * _stride);
        var dst = _dst!.Data(0).Slice(_dstPos, n * _stride);
        int copy = f.In < 0 ? (int)Math.Min(-f.In, n) : 0;
        a[..(copy * _stride)].CopyTo(dst);
        Span<float> x = stackalloc float[ChunkSize], y = stackalloc float[ChunkSize];
        for (int i = copy, chunk = Math.Max(ChunkSize / _channels, 1); i < n && _channels <= ChunkSize; i += chunk)
        {
            int m = Math.Min(chunk, n - i), count = m * _channels;
            Load<T>(a[(i * _stride)..], x[..count]);
            Load<T>(b[(i * _stride)..], y[..count]);
            Blend(x[..count], y[..count], wa.Slice(i, m), wb.Slice(i, m), _channels);
            Store<T>(dst[(i * _stride)..], x[..count]);
        }
        _dstPos += n * _stride;
        _posOut += n;
        return _posOut == stop;
    }

    /// <summary>x = x * wa + y * wb, where all channels share a weight.</summary>
    private static void Blend(Span<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> wa, ReadOnlySpan<float> wb, int channels)
    {
        y = y[..x.Length];
        wb = wb[..wa.Length];
        int i = 0;
        if (channels == 1)
            for (; i <= x.Length - 8; i += 8)
                (Vector256.Create(x.Slice(i, 8)) * Vector256.Create(wa.Slice(i, 8)) + Vector256.Create(y.Slice(i, 8)) * Vector256.Create(wb.Slice(i, 8))).CopyTo(x.Slice(i, 8));
        else if (channels == 2)
        {
            var twice = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3);
            for (; i <= x.Length - 8; i += 8)
            {
                var va = Vector256.Shuffle(Vector128.Create(wa.Slice(i / 2, 4)).ToVector256(), twice);
                var vb = Vector256.Shuffle(Vector128.Create(wb.Slice(i / 2, 4)).ToVector256(), twice);
                (Vector256.Create(x.Slice(i, 8)) * va + Vector256.Create(y.Slice(i, 8)) * vb).CopyTo(x.Slice(i, 8));
            }
        }
        for (int k = i / channels; k < wa.Length; k++)
        {
            float w0 = wa[k], w1 = wb[k];
            for (int o = k * channels, e = o + channels; o < e; o++) x[o] = x[o] * w0 + y[o] * w1;
        }
    }

    /// <summary>yae_apply.</summary>
    private void Apply(ref ReadOnlySpan<byte> src)
    {
        while (true)
        {
            if (_state == State.LoadFragment)
            {
                if (!LoadFragment(ref src, false)) return;
                Analyze();
                if (_nfrag == 0)
                {
                    Advance();
                    continue;
                }
                _state = State.AdjustPosition;
            }
            if (_state == State.AdjustPosition) _state = AdjustPosition() ? State.ReloadFragment : State.OutputOverlapAdd;
            if (_state == State.ReloadFragment)
            {
                if (!LoadFragment(ref src, false)) return;
                Analyze();
                _state = State.OutputOverlapAdd;
            }
            if (!OverlapAdd()) return;
            Advance();
            _state = State.LoadFragment;
        }
    }

    private void NewOutput(int samples)
    {
        _dst = NewAudio(Out, samples);
        (_dstPos, _dstEnd) = (0, samples * _stride);
    }

    private void Push(int n)
    {
        var d = _dst!;
        d.SampleCount = n;
        d.Pts = unchecked(_startPts + MathUtil.RescaleQ(_samplesOut, new(1, Out.SampleRate), Out.TimeBase));
        _dst = null;
        _samplesOut += n;
        Send(0, d);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int nIn = f.SampleCount, nOut = (int)(0.5 + nIn / _tempo);
        if (nOut == 0) throw SharpFFException.NotSupported("atempo: frame too short");
        ReadOnlySpan<byte> src = f.AudioData(0);
        if (_startPts == FFConst.NoPts) _startPts = Rescale(f.Pts, In.TimeBase, Out.TimeBase);
        while (!src.IsEmpty)
        {
            if (_dst is null)
            {
                NewOutput(nOut);
                _dst!.CopyProps(f);
            }
            Apply(ref src);
            if (_dstPos == _dstEnd) Push(_dstEnd / _stride);
        }
        Graph.Recycle(f);

    }

    /// <summary>yae_flush: true when everything has been written.</summary>
    private bool Flush()
    {
        var f = Current;
        if (_nfrag == 0 || (_posIn == f.In + f.Samples && _posOut == f.Out + f.Samples)) return true;
        if (f.In + f.Samples < _posIn)
        {
            ReadOnlySpan<byte> none = default;
            LoadFragment(ref none, true);
            Analyze();
            if (AdjustPosition()) LoadFragment(ref none, true);
        }
        long overlapEnd = f.Out + Math.Min(_window / 2, f.Samples);
        while (_posOut < overlapEnd) if (!OverlapAdd()) return false;
        if (f.In + f.Samples < _posIn)
        {
            Advance();
            return false;
        }
        long start = Math.Max(_posOut, overlapEnd), stop = f.Out + f.Samples;
        int n = Math.Min((int)(stop - start) * _stride, _dstEnd - _dstPos);
        f.Data.AsSpan((int)(start - f.Out) * _stride, n).CopyTo(_dst!.Data(0)[_dstPos..]);
        _dstPos += n;
        _posOut += n / _stride;
        return _posOut == stop;
    }

    protected override void OnEof(int pad, long pts)
    {
        bool done = false;
        while (!done && !Out.Closed)
        {
            if (_dst is null) NewOutput(_ring);
            done = Flush();
            int n = _dstPos / _stride;
            if (n > 0) Push(n);
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose() => _dst?.Dispose();
}
