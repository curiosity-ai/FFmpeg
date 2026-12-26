// Port of libavfilter/af_afir.c, afir_template.c and af_afirdsp.h (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

/// <summary>Convolution with impulse responses from the other inputs, in partitions of growing size.</summary>
public sealed class FirFilter : ActivateFilter
{
    private abstract class Engine
    {
        public abstract void SetResponse(int index, Frame f);
        public abstract void Process(Frame f, Frame o);
    }

    private int _count, _part;
    private int _selected, _previous;
    private int[] _loading = [];
    private bool _previousDisabled;
    private bool[] _ended = [], _loaded = [];
    private Engine? _engine;
    private bool _oneToMany;

    protected override bool InternalTimeline => true;

    protected internal override void Init()
    {
        _count = Options.I("nbirs");
        InputTypes = new MediaType[_count + 1];
        Array.Fill(InputTypes, MediaType.Audio);
        OutputTypes = [MediaType.Audio];
        _selected = _previous = Math.Min(_count - 1, Options.I("ir"));
        _part = 1 << BitOperations.Log2((uint)Options.I("minp"));
        (_ended, _loaded) = (new bool[_count], new bool[_count]);
    }

    protected internal override void QueryFormats()
    {
        if (Options.I("irfmt") == 0)
        {
            In.In.Layouts = Out.Out.Layouts = ValueSet<ChannelLayout>.All;
            var mono = ValueSet<ChannelLayout>.Of(ChannelLayout.Mono);
            for (int i = 1; i < Inputs.Length; i++) Inputs[i]!.In.Layouts = mono;
        }
        switch (Options.I("precision"))
        {
            case 0: SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP); break;
            case 1: SetSampleFormats(SampleFormat.FltP); break;
            default: SetSampleFormats(SampleFormat.DblP); break;
        }
    }

    protected internal override void ConfigureOutput(Link link)
    {
        _oneToMany = Inputs[1 + _selected]!.Layout.Channels == 1;
        int channels = link.Layout.Channels;
        _loading = new int[channels];
        _engine = link.SampleFormat == SampleFormat.FltP ? new Engine<float>(this, channels) : new Engine<double>(this, channels);
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        int before = _selected;
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        _selected = Math.Min(_count - 1, Options.I("ir"));
        if (_selected == before) return true;
        _previous = before;
        Array.Fill(_loading, 1);
        return true;
    }

    private bool LoadResponses()
    {
        for (int i = 0; i < _count; i++)
        {
            if (Options.I("irload") != 0 && i != _selected || _loaded[i]) continue;
            int n = QueuedSamples(i + 1), max = CMath.ToInt(CMath.Clip(Options.F("maxir") * Out.SampleRate, 0.0, int.MaxValue));
            if (n > max) throw SharpFFException.InvalidArgument($"Too big number of coefficients: {n} > {max}.");
            if (!Inputs[i + 1]!.Eof || n == 0)
            {
                Want(i + 1);
                return false;
            }
            var f = TakeSamples(i + 1, n)!;
            _engine!.SetResponse(i, f);
            Graph.Recycle(f);
            _loaded[i] = true;
        }
        return true;
    }

    protected override bool Activate()
    {
        if (!LoadResponses()) return false;
        if (TakeSamples(0, Math.Max(_part, QueuedSamples(0) / _part * _part)) is { } f)
        {
            var o = NewAudio(Out, f.SampleCount);
            o.CopyProps(f);
            _engine!.Process(f, o);
            _previousDisabled = !Enabled;
            Graph.Recycle(f);
            Send(0, o);
            if (_selected != _previous && _loading[0] == 0) _previous = _selected;
            return true;
        }
        if (_selected != _previous && _loading[0] == 0) _previous = _selected;
        if (!ForwardStatus()) Want(0);
        return false;
    }

    /// <summary>fcmul_add and dcmul_add: sum += t * c for <paramref name="n"/> complex numbers and one real one.</summary>
    private static void MultiplyAdd<T>(Span<T> sum, ReadOnlySpan<T> t, ReadOnlySpan<T> c, int n) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        sum = sum[..(2 * n + 1)];
        t = t[..sum.Length];
        c = c[..sum.Length];
        int i = 0, w = Vector256<T>.Count;
        if (Avx.IsSupported)
            for (; i < 2 * n && i <= sum.Length - w; i += w)
            {
                Vector256<T> x = Vector256.Create(t.Slice(i, w)), y = Vector256.Create(c.Slice(i, w)), z;
                if (typeof(T) == typeof(float))
                {
                    Vector256<float> a = x.AsSingle(), b = y.AsSingle();
                    z = Avx.AddSubtract(Avx.DuplicateEvenIndexed(a) * b, Avx.DuplicateOddIndexed(a) * Avx.Permute(b, 0xb1)).As<float, T>();
                }
                else
                {
                    Vector256<double> a = x.AsDouble(), b = y.AsDouble();
                    z = Avx.AddSubtract(Avx.DuplicateEvenIndexed(a) * b, Avx.Permute(a, 0xf) * Avx.Permute(b, 5)).As<double, T>();
                }
                (Vector256.Create<T>(sum.Slice(i, w)) + z).CopyTo(sum.Slice(i, w));
            }
        for (; i < 2 * n; i += 2)
        {
            T cre = c[i], cim = c[i + 1], tre = t[i], tim = t[i + 1];
            sum[i] += tre * cre - tim * cim;
            sum[i + 1] += tre * cim + tim * cre;
        }
        sum[2 * n] += t[2 * n] * c[2 * n];
    }

    /// <summary>Two <see cref="MultiplyAdd"/> in one pass, in the same order; float only.</summary>
    private static void MultiplyAddTwo(Span<float> sum, ReadOnlySpan<float> t0, ReadOnlySpan<float> c0, ReadOnlySpan<float> t1, ReadOnlySpan<float> c1, int n)
    {
        sum = sum[..(2 * n + 1)];
        t0 = t0[..sum.Length];
        c0 = c0[..sum.Length];
        t1 = t1[..sum.Length];
        c1 = c1[..sum.Length];
        int i = 0;
        if (Avx512F.IsSupported)
        {
            var sign = Vector512.Create(0x80000000L).AsSingle();
            for (; i <= 2 * n - 16; i += 16)
            {
                var d = sum.Slice(i, 16);
                var v = Vector512.Create<float>(d);
                v += Product(Vector512.Create(t0.Slice(i, 16)), Vector512.Create(c0.Slice(i, 16)), sign);
                v += Product(Vector512.Create(t1.Slice(i, 16)), Vector512.Create(c1.Slice(i, 16)), sign);
                v.CopyTo(d);
            }
        }
        else if (Avx.IsSupported)
            for (; i <= 2 * n - 8; i += 8)
            {
                var d = sum.Slice(i, 8);
                var v = Vector256.Create<float>(d);
                v += Product256(Vector256.Create(t0.Slice(i, 8)), Vector256.Create(c0.Slice(i, 8)));
                v += Product256(Vector256.Create(t1.Slice(i, 8)), Vector256.Create(c1.Slice(i, 8)));
                v.CopyTo(d);
            }
        for (; i < 2 * n; i += 2)
        {
            sum[i] += t0[i] * c0[i] - t0[i + 1] * c0[i + 1];
            sum[i + 1] += t0[i] * c0[i + 1] + t0[i + 1] * c0[i];
            sum[i] += t1[i] * c1[i] - t1[i + 1] * c1[i + 1];
            sum[i + 1] += t1[i] * c1[i + 1] + t1[i + 1] * c1[i];
        }
        sum[2 * n] += t0[2 * n] * c0[2 * n];
        sum[2 * n] += t1[2 * n] * c1[2 * n];

        // no fused operations: the results have to be those of the scalar code
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector512<float> Product(Vector512<float> a, Vector512<float> b, Vector512<float> sign) =>
            Avx512F.DuplicateEvenIndexed(a) * b + (Avx512F.DuplicateOddIndexed(a) * Avx512F.Permute4x32(b, 0xb1) ^ sign);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<float> Product256(Vector256<float> a, Vector256<float> b) =>
            Avx.AddSubtract(Avx.DuplicateEvenIndexed(a) * b, Avx.DuplicateOddIndexed(a) * Avx.Permute(b, 0xb1));
    }

    private sealed class Segment<T>(int offset, int partitions, int size, int min) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        public readonly int Partitions = partitions, Size = size, InputOffset = offset, Block = 2 * size + 2;
        private static double Scale(int size) => typeof(T) == typeof(float) ? 1f / MathF.Sqrt(2f * size) : 1.0 / Math.Sqrt(2.0 * size);
        public readonly ExactRdft<T> Plain = new(2 * size, false), Forward = new(2 * size, false, Scale(size)), Inverse = new(2 * size, true, Scale(size));
        public readonly T[] Sum = new T[2 * size + 2], Output = new T[2 * size + 2], Temp = new T[2 * size + 2];
        public readonly State[] States = [];

        public Segment(int channels, int offset, int partitions, int size, int min) : this(offset, partitions, size, min)
        {
            States = new State[channels];
            for (int i = 0; i < channels; i++)
                States[i] = new() { Input = new T[offset + min], Output = new T[size], Buffer = new T[size], Blocks = new T[(long)Block * partitions], Coeffs = new T[(long)Block * partitions] };
        }

        public sealed class State
        {
            public T[] Input = [], Output = [], Buffer = [], Blocks = [], Coeffs = [];
            public int Part, OutputOffset;
        }

        /// <summary>fir_quantum for this segment.</summary>
        public void Run(State s, ReadOnlySpan<T> input, Span<T> output, float dry)
        {
            var src = s.Input;
            var d = src.AsSpan(InputOffset, input.Length);
            if (dry == 1f) input.CopyTo(d);
            else TensorPrimitives.Multiply(input, FMath<T>.C(dry), d);
            s.OutputOffset += min;
            if (s.OutputOffset < Size)
            {
                src.AsSpan(min).CopyTo(src);
                TensorPrimitives.Add(output, s.Output.AsSpan(s.OutputOffset, output.Length), output);
                return;
            }
            s.OutputOffset = 0;
            Array.Clear(Sum);
            src.AsSpan(0, Size).CopyTo(Temp);
            Temp.AsSpan(Size).Clear();
            Forward.Transform(Temp, s.Blocks.AsSpan(s.Part * Block, Block));
            int first = 0, at = s.Part;
            if (typeof(T) == typeof(float))
                for (; first <= Partitions - 2; first += 2)
                {
                    int next = (at == 0 ? Partitions : at) - 1;
                    MultiplyAddTwo((float[])(object)Sum, ((float[])(object)s.Blocks).AsSpan(at * Block, Block), ((float[])(object)s.Coeffs).AsSpan(first * Block, Block),
                        ((float[])(object)s.Blocks).AsSpan(next * Block, Block), ((float[])(object)s.Coeffs).AsSpan((first + 1) * Block, Block), Size);
                    at = (next == 0 ? Partitions : next) - 1;
                }
            for (int i = first, j = at; i < Partitions; i++, j = (j == 0 ? Partitions : j) - 1)
                MultiplyAdd<T>(Sum, s.Blocks.AsSpan(j * Block, Block), s.Coeffs.AsSpan(i * Block, Block), Size);
            Inverse.Transform(Sum, Output);
            TensorPrimitives.Add(s.Buffer, Output.AsSpan(0, Size), s.Output);
            Output.AsSpan(Size, Size).CopyTo(s.Buffer);
            TensorPrimitives.Add(output, s.Output.AsSpan(0, output.Length), output);
            if (Size != min) src.AsSpan(min).CopyTo(src);
            s.Part = (s.Part + 1) % Partitions;
        }
    }

    private sealed class Engine<T> : Engine where T : struct, IBinaryFloatingPointIeee754<T>
    {
        private readonly FirFilter _f;
        private readonly int _channels;
        private readonly Segment<T>[][] _segments;
        private readonly int[] _maxOffset;
        private readonly T[] _fade0, _fade1, _tmp0, _tmp1;
        private readonly Samples<T> _in = new(), _out = new();

        public Engine(FirFilter f, int channels)
        {
            (_f, _channels, _segments, _maxOffset) = (f, channels, new Segment<T>[f._count][], new int[f._count]);
            int n = f._part;
            (_fade0, _fade1, _tmp0, _tmp1) = (new T[n], new T[n], new T[n], new T[n]);
            for (int i = 0; i < n; i++)
            {
                _fade0[i] = T.CreateTruncating(i + 1) / T.CreateTruncating(n);
                _fade1[i] = T.One - _fade0[i];
            }
        }

        private Segment<T>[] Partition(int index, int taps)
        {
            var r = new List<Segment<T>>();
            int size = _f._part, max = 1 << BitOperations.Log2((uint)Math.Max(_f.Options.I("minp"), _f.Options.I("maxp"))), offset = 0;
            for (int left = taps, i = 0; left > 0; i++)
            {
                int n = Math.Min(size == max ? int.MaxValue : 1 + (i == 0 ? 1 : 0), (left + size - 1) / size);
                if (n > int.MaxValue / (2 * size + 2)) throw SharpFFException.InvalidArgument("afir: impulse response too long");
                r.Add(new(_channels, offset, n, size, _f._part));
                offset += n * size;
                left -= n * size;
                size = Math.Min(2 * size, max);
            }
            _maxOffset[index] = offset;
            return [.. r];
        }

        private double Gain(ReadOnlySpan<T> h)
        {
            float norm = _f.Options.F("irnorm");
            if (norm < 0) return 1;
            T sum = T.Zero;
            if (norm == 0)
            {
                foreach (T v in h) sum += v;
                return FMath<T>.D(FMath<T>.C(1.0 / FMath<T>.D(sum)));
            }
            T e = FMath<T>.C(norm);
            foreach (T v in h) sum += T.Pow(T.Abs(v), e);
            return FMath<T>.D(FMath<T>.C(1.0 / FMath<T>.D(T.Pow(sum, FMath<T>.C(1.0 / FMath<T>.D(e))))));
        }

        public override void SetResponse(int index, Frame f)
        {
            int taps = f.SampleCount;
            var segments = _segments[index] = Partition(index, taps);
            var ir = _in.Load(f);
            var gains = new double[_channels];
            for (int c = 0; c < _channels; c++) gains[c] = Gain(ir.Span(_f._oneToMany ? 0 : c));
            if (_f.Options.B("irlink"))
            {
                double min = double.PositiveInfinity;
                foreach (double g in gains) min = FMath<double>.Min(min, g);
                Array.Fill(gains, min);
            }
            int keep = CMath.ToInt(CMath.FFMax(1, _f.Options.F("length") * taps));
            float irGain = _f.Options.F("irgain");
            var h = new T[taps];
            for (int c = 0; c < _channels; c++)
            {
                ir.Span(_f._oneToMany ? 0 : c).CopyTo(h);
                if (keep < taps) h.AsSpan(keep).Clear();
                double g = double.IsFinite(gains[c]) ? gains[c] : 1;
                if (g != 1 || irGain != 1) Dsp<T>.Scale(h, FMath<T>.C(g) * FMath<T>.C(irGain));
                foreach (var s in segments)
                    for (int i = 0; i < s.Partitions; i++)
                    {
                        var part = h.AsSpan(s.InputOffset + i * s.Size);
                        if (part.Length > s.Size) part = part[..s.Size];
                        part.CopyTo(s.Temp);
                        s.Temp.AsSpan(part.Length).Clear();
                        s.Plain.Transform(s.Temp, s.States[c].Coeffs.AsSpan(i * s.Block, s.Block));
                    }
            }
        }

        private void Quantum(int channel, ReadOnlySpan<T> input, Span<T> output, int index)
        {
            float dry = _f.Options.F("dry"), wet = _f.Options.F("wet");
            foreach (var s in _segments[index]) s.Run(s.States[channel], input, output, dry);
            if (wet != 1f) Dsp<T>.Scale(output, FMath<T>.C(wet));
        }

        private void Fade(ReadOnlySpan<T> from, ReadOnlySpan<T> to, Span<T> d)
        {
            for (int i = 0; i < d.Length; i++) d[i] = _fade1[i] * from[i] + _fade0[i] * to[i];
        }

        private void Quantums(int channel, ReadOnlySpan<T> input, Span<T> output)
        {
            int previous = _f._previous, selected = _f._selected, n = input.Length;
            Span<T> a = _tmp0.AsSpan(0, n), b = _tmp1.AsSpan(0, n);
            bool disabled = !_f.Enabled;
            if (disabled || _f._previousDisabled)
            {
                if (disabled && _f._previousDisabled)
                {
                    input.CopyTo(output);
                    return;
                }
                a.Clear();
                Quantum(channel, input, a, selected);
                if (disabled) Fade(a, input, output);
                else Fade(input, a, output);
            }
            else if (previous != selected && _f._loading[channel] != 0)
            {
                a.Clear();
                b.Clear();
                Quantum(channel, input, a, previous);
                Quantum(channel, input, b, selected);
                if (_f._loading[channel] > _maxOffset[selected])
                {
                    Fade(a, b, output);
                    _f._loading[channel] = 0;
                }
                else a.CopyTo(output);
            }
            else Quantum(channel, input, output, selected);
        }

        public override void Process(Frame f, Frame o)
        {
            _in.Load(f);
            _out.Alloc(_channels, f.SampleCount).Clear();
            int part = _f._part;
            for (int c = 0; c < _channels; c++)
            {
                Span<T> input = _in.Span(c), output = _out.Span(c);
                for (int offset = 0; offset < input.Length; offset += part)
                {
                    int n = Math.Min(part, input.Length - offset);
                    Quantums(c, input.Slice(offset, n), output.Slice(offset, n));
                    if (_f._selected != _f._previous && _f._loading[c] != 0) _f._loading[c] += part;
                }
            }
            _out.Save(o);
        }
    }
}
