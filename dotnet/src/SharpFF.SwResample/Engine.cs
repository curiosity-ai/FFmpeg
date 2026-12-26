// Port of the conversion core of libswresample/swresample.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>What swr_init decided; consumed by the engines.</summary>
internal sealed record EngineSetup(ChannelLayout InLayout, ChannelLayout OutLayout, SampleFormat InFormat, SampleFormat OutFormat, SampleFormat Internal, int InChannels, int UsedChannels, int InRate, int OutRate,
    Rematrix? Matrix, bool Resample, bool FullConvert, ResamplerOptions Options);

/// <summary>swr_convert without the type parameter.</summary>
internal abstract class Engine
{
    /// <summary>swr_convert: input null and !silence = flush; output null = store as much as possible without producing output (outCount must be 0) or discard outCount samples.</summary>
    public abstract int Convert(Frame? input, int inCount, bool silence, Frame? output, int outCount);
    public abstract long GetDelay(long timeBase);
    public abstract long GetOutSamples(int inSamples);
    public abstract void SetCompensation(int sampleDelta, int distance);
}

/// <summary>AudioData with planar storage: a growable set of channel buffers.</summary>
internal sealed class AudioBuffer<T>(int channels) where T : unmanaged
{
    /// <summary>Readable elements after the counted ones (the filters read whole vectors).</summary>
    private const int Slack = 16;
    private readonly T[][] _data = [.. Enumerable.Range(0, channels).Select(static _ => Array.Empty<T>())];
    public readonly Channel<T>[] Channels = new Channel<T>[channels];
    public int Count { get; private set; }

    /// <summary>swri_realloc_audio; contents are kept, new elements are zero. Resets <see cref="Channels"/> to the start of the buffers.</summary>
    public void Reserve(int count)
    {
        if (Count < count)
        {
            if (count > (1 << 28) / channels) throw SharpFFException.InvalidArgument("audio buffer too large");
            for (int c = 0; c < channels; c++)
            {
                var n = new T[2 * count + Slack];
                _data[c].AsSpan(0, Count).CopyTo(n);
                _data[c] = n;
            }
            Count = 2 * count;
        }
        At(0, Channels);
    }

    public void At(int offset, Channel<T>[] view) { for (int c = 0; c < channels; c++) view[c] = new(_data[c], offset); }
}

internal sealed class Engine<T, TOps> : Engine where T : unmanaged where TOps : ISampleOps<T>
{
    private readonly EngineSetup _s;
    private readonly FilterBank<T, TOps>? _bank;
    private readonly Dither<T, TOps>? _dither;
    private readonly bool _resampleFirst, _readAsm, _writeAsm;
    private readonly int _outChannels, _inChunk, _outChunk;
    private readonly AudioBuffer<T> _postin, _midbuf, _preout, _inBuffer;
    private readonly Channel<T>[] _in, _out, _tmp, _mixIn, _pre;
    private readonly T[] _packed;
    private readonly Dsd2Pcm[]? _dsd;
    private int _bufIndex, _bufCount;
    private bool _constraint, _flushed;

    public Engine(EngineSetup s)
    {
        _s = s;
        _outChannels = s.OutLayout.Channels;
        int used = s.UsedChannels;
        if (s.Resample) _bank = new(s.OutRate, s.InRate, s.Options);
        _resampleFirst = _outChannels / used - 1 < s.OutRate / (float)s.InRate - 1.0;
        // no dither when the internal samples are the output samples
        if (s.Internal != s.OutFormat || s.OutFormat == SampleFormat.S32P && (s.Options.OutputSampleBits & 31) != 0)
            _dither = s.FullConvert ? null : Dither<T, TOps>.Create(s.Options, s.OutFormat, s.Internal, s.OutRate, _outChannels);
        s.Matrix?.Quantize(s.Internal);
        int midChannels = _resampleFirst ? used : _outChannels;
        (_postin, _midbuf, _preout, _inBuffer) = (new(used), new(midChannels), new(_outChannels), new(s.Resample ? midChannels : used));
        int max = Math.Max(used, _outChannels);
        (_in, _out, _tmp, _mixIn, _pre) = (new Channel<T>[max], new Channel<T>[max], new Channel<T>[max], new Channel<T>[max], new Channel<T>[max]);
        _readAsm = s.Options.ChannelMap is null && SampleConvert.HasAsm(s.Internal, s.InFormat, used);
        _writeAsm = SampleConvert.HasAsm(s.OutFormat, s.FullConvert ? s.InFormat : s.Internal, _outChannels);
        _inChunk = Math.Max(SampleConvert.Chunk / s.InChannels & ~15, 16);
        _outChunk = Math.Max(SampleConvert.Chunk / _outChannels & ~15, 16);
        _packed = new T[Math.Max(_inChunk * s.InChannels, _outChunk * _outChannels)];
        if (s.InFormat == SampleFormat.Dsd && typeof(T) == typeof(float)) _dsd = [.. Enumerable.Range(0, used).Select(static _ => new Dsd2Pcm())];
    }

    // ---- input and output conversion ----

    private void ReadInput(Frame? f, int count, Channel<T>[] dst)
    {
        if (count == 0) return;
        int ch = _s.InChannels;
        var fmt = _s.InFormat;
        var map = _s.Options.ChannelMap;
        if (_dsd is { } dsd && f is not null)
        {
            var d = new PooledArray<float>(count);
            for (int c = 0; c < _s.UsedChannels; c++)
            {
                int ic = map is null ? c : map[c];
                dsd[c].Translate(ic < 0 ? s_dsdSilence : f.AudioData(0)[ic..], ic < 0 ? 0 : ch, d.Span);
                for (int i = 0; i < count; i++) dst[c].Array[dst[c].Offset + i] = TOps.FromDouble(d.Span[i]);
            }
            d.Dispose();
            return;
        }
        if (f is null)
        {
            for (int c = 0; c < _s.UsedChannels; c++) dst[c].Span(count).Clear();
            return;
        }
        var packed = fmt == SampleFormat.Dsd ? SampleFormat.U8 : fmt.ToPacked();
        int bps = fmt.BytesPerSample, asm = _readAsm ? count & ~15 : 0;
        if (fmt.IsPlanar || ch == 1)
        {
            for (int c = 0; c < _s.UsedChannels; c++)
            {
                int ic = map is null ? c : map[c];
                var d = dst[c].Span(count);
                if (ic < 0) { d.Clear(); continue; }
                ReadOnlySpan<byte> src = f.AudioData(ic);
                if (asm > 0) TOps.Read(packed, src, d[..asm], true);
                if (asm < count) TOps.Read(packed, src[(asm * bps)..], d[asm..], false);
            }
            return;
        }
        ReadOnlySpan<byte> all = f.AudioData(0);
        for (int pos = 0; pos < count;)
        {
            int n = Math.Min(_inChunk, count - pos);
            if (pos < asm) n = Math.Min(n, asm - pos);
            var p = _packed.AsSpan(0, n * ch);
            TOps.Read(packed, all[(pos * ch * bps)..], p, pos < asm);
            if (ch == 2 && map is null) SampleConvert.Deinterleave2<T>(p, dst[0].Span(count).Slice(pos, n), dst[1].Span(count).Slice(pos, n));
            else
                for (int c = 0; c < _s.UsedChannels; c++)
                {
                    int ic = map is null ? c : map[c];
                    var d = dst[c].Span(count).Slice(pos, n);
                    if (ic < 0) d.Clear();
                    else SampleConvert.DeinterleaveChannel<T>(p, d, ic, ch);
                }
            pos += n;
        }
    }

    private static readonly byte[] s_dsdSilence = [0x69];

    private void WriteOutput(Channel<T>[] src, int count, Frame f, int at)
    {
        int ch = _outChannels;
        var fmt = _s.OutFormat;
        var packed = fmt == SampleFormat.Dsd ? SampleFormat.U8 : fmt.ToPacked();
        int bps = fmt.BytesPerSample, asm = _writeAsm ? count & ~15 : 0;
        if (fmt.IsPlanar || ch == 1)
        {
            for (int c = 0; c < ch; c++)
            {
                ReadOnlySpan<T> s = src[c].Span(count);
                var d = f.AudioData(c)[(at * bps)..];
                if (asm > 0) TOps.Write(packed, s[..asm], d, true);
                if (asm < count) TOps.Write(packed, s[asm..], d[(asm * bps)..], false);
            }
            return;
        }
        var all = f.AudioData(0)[(at * ch * bps)..];
        for (int pos = 0; pos < count;)
        {
            int n = Math.Min(_outChunk, count - pos);
            if (pos < asm) n = Math.Min(n, asm - pos);
            var p = _packed.AsSpan(0, n * ch);
            if (ch == 2) SampleConvert.Interleave2<T>(src[0].Span(count).Slice(pos, n), src[1].Span(count).Slice(pos, n), p);
            else for (int c = 0; c < ch; c++) SampleConvert.InterleaveChannel<T>(src[c].Span(count).Slice(pos, n), p, c, ch);
            TOps.Write(packed, p, all[(pos * ch * bps)..], pos < asm);
            pos += n;
        }
    }

    /// <summary>full_convert between two formats of the same planarity: no need to split channels.</summary>
    private void ConvertPlanes(Frame input, Frame output, int count)
    {
        SampleFormat i = _s.InFormat, o = _s.OutFormat;
        for (int p = 0; p < output.PlaneCount; p++)
        {
            ReadOnlySpan<byte> src = input.AudioData(p);
            var dst = output.AudioData(p);
            if (i.ToPacked() == o.ToPacked()) { src[..(count * o.BytesPerSample * (_outChannels / output.PlaneCount))].CopyTo(dst); continue; }
            int units = _outChannels / output.PlaneCount, total = count * units, asm = _writeAsm ? (count & ~15) * units : 0;
            for (int pos = 0; pos < total;)
            {
                int n = Math.Min(_packed.Length & ~15, total - pos);
                if (pos < asm) n = Math.Min(n, asm - pos);
                var t = _packed.AsSpan(0, n);
                TOps.Read(i.ToPacked(), src[(pos * i.BytesPerSample)..], t, false);
                TOps.Write(o.ToPacked(), t, dst[(pos * o.BytesPerSample)..], pos < asm);
                pos += n;
            }
        }
    }

    // ---- swr_convert ----

    public override int Convert(Frame? input, int inCount, bool silence, Frame? output, int outCount)
    {
        if (_bank is not null)
        {
            if (input is null && !silence)
            {
                if (!_flushed) Flush();
                _constraint = false;
                _flushed = true;
                inCount = 0;
            }
            _postin.Reserve(inCount);
            ReadInput(input, inCount, _postin.Channels);
            return Process(_postin.Channels, inCount, output, outCount);
        }
        if (input is null && !silence) inCount = 0;
        if (_bufCount == 0 && inCount <= outCount)
        {
            if (inCount == 0) return 0;
            if (_s.FullConvert && input is not null && output is not null && _s.InFormat != SampleFormat.Dsd && _s.Matrix is null
                && (_s.InFormat.IsPlanar == _s.OutFormat.IsPlanar || _outChannels == 1))
            {
                ConvertPlanes(input, output, inCount);
                return inCount;
            }
            _postin.Reserve(inCount);
            ReadInput(input, inCount, _postin.Channels);
            return Process(_postin.Channels, inCount, output, inCount);
        }
        // more input than room in the output: queue it (already converted to the internal format)
        ReserveInBuffer(_bufIndex + _bufCount + inCount, inCount);
        _inBuffer.At(_bufIndex + _bufCount, _tmp);
        ReadInput(input, inCount, _tmp);
        _bufCount += inCount;
        int n = Math.Min(outCount, _bufCount);
        if (n == 0) return 0;
        _inBuffer.At(_bufIndex, _mixIn);
        Process(_mixIn, n, output, n);
        _bufCount -= n;
        _bufIndex = _bufCount == 0 ? 0 : _bufIndex + n;
        return n;
    }

    /// <summary>swr_convert_internal from the point where the input is in the internal format.</summary>
    private int Process(Channel<T>[] postin, int inCount, Frame? output, int outCount)
    {
        var mid = postin;
        Channel<T>[] pre;
        if (_resampleFirst)
        {
            if (_bank is not null)
            {
                _midbuf.Reserve(outCount);
                outCount = Resample(_midbuf.Channels, outCount, postin, inCount);
                mid = _midbuf.Channels;
            }
            pre = mid;
            if (_s.Matrix is not null && outCount > 0) { _preout.Reserve(outCount); Mix(_preout.Channels, mid, outCount, pre = _pre); }
        }
        else
        {
            if (_s.Matrix is not null)
            {
                _midbuf.Reserve(inCount);
                mid = _midbuf.Channels;
                if (inCount > 0) Mix(_midbuf.Channels, postin, inCount, mid = _pre);
            }
            pre = mid;
            if (_bank is not null)
            {
                _preout.Reserve(outCount);
                outCount = Resample(_preout.Channels, outCount, mid, inCount);
                pre = _preout.Channels;
            }
        }
        if (outCount > 0)
        {
            _dither?.Apply(pre, outCount);
            if (output is not null) WriteOutput(pre, outCount, output, 0);
        }
        return outCount;
    }

    /// <summary>swri_rematrix; copied channels are aliased in <paramref name="view"/> instead of copied.</summary>
    private void Mix(Channel<T>[] dst, Channel<T>[] src, int len, Channel<T>[] view)
    {
        var m = _s.Matrix!;
        dst.CopyTo(view, 0);
        if (m.ToStereo) { TOps.MixToStereo(dst[0].Span(len), dst[1].Span(len), src, m); return; }
        for (int o = 0; o < m.Out; o++)
        {
            var from = m.Sources[o];
            int row = o * m.In;
            switch (from.Length)
            {
                case 0: dst[o].Span(len).Clear(); break;
                case 1 when m.Dbl[row + from[0]] == 1.0: view[o] = src[from[0]]; break;
                case 1: TOps.Mix1(dst[o].Span(len), src[from[0]].Span(len), m, row + from[0]); break;
                case 2: TOps.Mix2(dst[o].Span(len), src[from[0]].Span(len), src[from[1]].Span(len), m, row + from[0], row + from[1]); break;
                default: TOps.MixN(dst[o].Span(len), src, m, o); break;
            }
        }
    }

    // ---- resample() and its input buffer ----

    private int BufferChannels => _inBuffer.Channels.Length;

    private void ReserveInBuffer(int size, int adding)
    {
        if (size > _inBuffer.Count && _bufCount + adding <= _bufIndex)
        {
            _inBuffer.Reserve(0);
            foreach (var c in _inBuffer.Channels) c.Array.AsSpan(_bufIndex, _bufCount).CopyTo(c.Array);
            _bufIndex = 0;
        }
        else _inBuffer.Reserve(size);
    }

    private static void Advance(Channel<T>[] a, int n) { for (int i = 0; i < a.Length; i++) a[i].Offset += n; }

    private int Resample(Channel<T>[] outParam, int outCount, Channel<T>[] inParam, int inCount)
    {
        int chans = BufferChannels, retSum = 0, padless = 7;
        Array.Copy(inParam, _in, chans);
        Array.Copy(outParam, _out, chans);
        int border = InvertInitialBuffer(inCount);
        if (border == int.MaxValue) return 0;
        if (border != 0)
        {
            Advance(_in, border);
            inCount -= border;
            _constraint = false;
        }
        while (true)
        {
            int ret, consumed;
            if (!_constraint && _bufCount != 0)
            {
                _inBuffer.At(_bufIndex, _tmp);
                ret = _bank!.Resample(_out, outCount, _tmp, _bufCount, chans, out consumed);
                outCount -= ret;
                retSum += ret;
                Advance(_out, ret);
                _bufCount -= consumed;
                _bufIndex += consumed;
                if (inCount == 0) break;
                if (_bufCount <= border)
                {
                    Advance(_in, -_bufCount);
                    inCount += _bufCount;
                    _bufCount = _bufIndex = 0;
                    border = 0;
                }
            }
            if ((_flushed || inCount > padless) && _bufCount == 0)
            {
                _bufIndex = 0;
                ret = _bank!.Resample(_out, outCount, _in, Math.Max(inCount - padless, 0), chans, out consumed);
                outCount -= ret;
                retSum += ret;
                Advance(_out, ret);
                inCount -= consumed;
                Advance(_in, consumed);
            }
            ReserveInBuffer(_bufIndex + _bufCount + inCount, inCount);
            if (inCount != 0)
            {
                int count = inCount;
                if (_bufCount != 0 && _bufCount + 2 < count && outCount != 0) count = _bufCount + 2;
                _inBuffer.At(_bufIndex + _bufCount, _tmp);
                for (int c = 0; c < chans; c++) _in[c].Span(count).CopyTo(_tmp[c].Span(count));
                _bufCount += count;
                inCount -= count;
                border += count;
                Advance(_in, count);
                _constraint = false;
                if (_bufCount != count || inCount != 0) continue;
                if (padless != 0) { padless = 0; continue; }
            }
            break;
        }
        _constraint = outCount != 0;
        return retSum;
    }

    /// <summary>resample_flush: extends the input by a reflection of its end.</summary>
    private void Flush()
    {
        int n = (Math.Min(_bufCount, _bank!.FilterLength) + 1) / 2, end = _bufIndex + _bufCount;
        _inBuffer.Reserve(end + n);
        foreach (var c in _inBuffer.Channels)
            for (int j = 0; j < n; j++) c.Array[end + j] = c.Array[end - j - 1];
        _bufCount += n;
    }

    private int InvertInitialBuffer(int inCount)
    {
        var bank = _bank!;
        int len = bank.FilterLength, num = Math.Min(inCount + _bufCount, len + 1);
        if (bank.Index >= 0) return 0;
        _inBuffer.Reserve(len * 2 + 1);
        for (int c = 0; c < BufferChannels; c++)
            if (num > _bufCount) _in[c].Span(num - _bufCount).CopyTo(_inBuffer.Channels[c].Array.AsSpan(len + _bufCount));
        if (num < len + 1)
        {
            _bufCount = num;
            _bufIndex = len;
            return int.MaxValue;
        }
        foreach (var c in _inBuffer.Channels)
            for (int n = 1; n <= len; n++) c.Array[len - n] = c.Array[len + n];
        int res = num - _bufCount;
        _bufIndex = len;
        while (bank.Index < 0) { _bufIndex--; bank.Index += bank.PhaseCount; }
        _bufCount = Math.Max(_bufCount + len, 1 + len * 2) - _bufIndex;
        return Math.Max(res, 0);
    }

    public override long GetDelay(long tb)
    {
        if (_bank is not { } c) return (_bufCount * tb + (_s.InRate >> 1)) / _s.InRate;
        long num = _bufCount - (c.FilterLength - 1) / 2;
        num = ((num * c.PhaseCount) - c.Index) * c.SrcIncr - c.Frac;
        return MathUtil.Rescale(num, tb, _s.InRate * (long)c.SrcIncr * c.PhaseCount);
    }

    public override long GetOutSamples(int inSamples)
    {
        if (_bank is not { } c) return (long)_bufCount + inSamples;
        long num = (_bufCount + 2L + inSamples) * c.PhaseCount - c.Index;
        num = MathUtil.RescaleRnd(num, _s.OutRate, (long)_s.InRate * c.PhaseCount, Rounding.Up) + 2;
        if (c.CompensationDistance != 0) num = Math.Max(num, (num * c.IdealDstIncr - 1) / c.DstIncr + 1);
        return num;
    }

    public override void SetCompensation(int sampleDelta, int distance) => _bank!.SetCompensation(sampleDelta, distance);
}
