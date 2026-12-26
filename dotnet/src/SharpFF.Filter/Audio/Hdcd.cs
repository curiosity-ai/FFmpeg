// Port of libavfilter/af_hdcd.c (LGPL-2.1-or-later).
// Copyright (c) 2010, Chris Moeller, All rights reserved; see the C file for the conditions of the decoder's original license.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class HdcdFilter : AudioFilter
{
    private const int PeakLevel = 0x5981, MaxGain = 0xf << 7;
    private static readonly string[] s_modes = ["disabled", "gain adjustment level at each sample", "samples where peak extend occurs", "samples where the code detect timer is active",
        "samples where the target gain does not match between channels"];

    private struct State()
    {
        public ulong Window;
        public int ReadAhead = 32;
        public bool Arg;
        public uint Control, Sustain, SustainReset;
        public int Gain, A, AlmostA, B, FailB, C, PeakExtends, TransientFilters, MaxGain, Expired = -1, ToneSample;
        public readonly int[] GainCounts = new int[16];
    }

    private readonly State[] _state = [new(), new()];
    private int[] _s = [];
    private bool _stereo, _forcePeak;
    private int _mode, _bits, _sampleCount, _targetGain, _rate;
    // what has been detected
    private bool _transient, _active;
    private int _packetType, _packets, _errors, _peakExtend;
    private float _maxGainAdjustment;

    protected internal override void Init()
    {
        if (!Options.B("disable_autoconvert")) return;
        Verbose("Disabling automatic format conversion.");
        Graph.AutoConvert = false;
    }

    private void Verbose(string s)
    {
        if (Log.IsEnabled(LogLevel.Verbose)) Log.Write(LogLevel.Verbose, $"[{Instance} @ 0x0] {s}");
    }

    private void Warn(string s) => Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] {s}");

    protected internal override void QueryFormats()
    {
        SetLayouts(ChannelLayout.Mono, ChannelLayout.Stereo);
        In.In.Formats = ValueSet<int>.Of((int)SampleFormat.S16, (int)SampleFormat.S16P, (int)SampleFormat.S32, (int)SampleFormat.S32P);
        Out.Out.Formats = ValueSet<int>.Of((int)SampleFormat.S32);
        SetSampleRates(44100, 48000, 88200, 96000, 176400, 192000);
    }

    protected internal override void ConfigureInput(Link link)
    {
        (_stereo, _forcePeak, _mode, _bits, _rate) = (Options.B("process_stereo"), Options.B("force_pe"), Options.I("analyze_mode"), Options.I("bits_per_sample"), link.SampleRate);
        int ms = Options.I("cdt_ms");
        if (link.SampleFormat.BytesPerSample == 2 && _bits != 16)
        {
            Warn($"bits_per_sample {_bits} does not fit into sample format {link.SampleFormat.Name}, falling back to 16");
            _bits = 16;
        }
        else Verbose($"Looking for {_bits}-bit HDCD in sample format {link.SampleFormat.Name}");
        if (_bits != 16) Warn("20 and 24-bit HDCD decoding is experimental");
        if (_rate != 44100) Warn("HDCD decoding for sample rates other than 44100 is experimental");
        for (int i = 0; i < 2; i++) _state[i] = new() { SustainReset = (uint)((ulong)ms * (uint)_rate / 1000) };
        Verbose($"CDT period: {ms}ms ({_state[0].SustainReset} samples @44100Hz)");
        if (link.Layout.Channels != 2 && _stereo)
        {
            Warn($"process_stereo disabled (channels = {link.Layout.Channels})");
            _stereo = false;
        }
        Verbose($"Process mode: {(_stereo ? "process stereo channels together" : "process each channel separately")}");
        Verbose($"Force PE: {(_forcePeak ? "on" : "off")}");
        Verbose($"Analyze mode: [{_mode}] {s_modes[_mode]}");
    }

    // ----- control codes in the lowest bits -----

    private int Integrate(int first, int channels, out int flag, ReadOnlySpan<int> s, int count)
    {
        int result = count;
        flag = 0;
        for (int i = 0; i < channels; i++) result = Math.Min(_state[first + i].ReadAhead, result);
        for (int i = 0; i < channels; i++)
        {
            ref var st = ref _state[first + i];
            uint bits = 0;
            for (int j = 0, k = i; j < result; j++, k += channels) bits = bits << 1 | (uint)s[k] & 1;
            st.Window = st.Window << result | bits;
            st.ReadAhead -= result;
            if (st.ReadAhead != 0) continue;
            uint w = (uint)(st.Window ^ st.Window >> 5 ^ st.Window >> 23);
            if (st.Arg)
            {
                bool found = false;
                if ((w & 0x0fa00500) == 0x0fa00500)
                {
                    if (found = (w & 0xc8) == 0)
                    {
                        st.Control = (byte)((w & 255) + (w & 7));
                        st.A++;
                    }
                    else
                    {
                        st.AlmostA++;
                        Verbose($"hdcd error: Control A almost: 0x{w & 0xff:x2} near {_sampleCount}");
                    }
                }
                else if ((w & 0xa0060000) == 0xa0060000)
                {
                    if (found = ((w ^ (~w >> 8 & 255)) & 0xffff00ff) == 0xa0060000)
                    {
                        st.Control = w >> 8 & 255;
                        st.B++;
                    }
                    else
                    {
                        st.FailB++;
                        Verbose($"hdcd error: Control B check failed: 0x{w & 0xffff:x4} (0x{(w & 0xff00) >> 8:x2} vs 0x{~w & 0xff:x2}) near {_sampleCount}");
                    }
                }
                if (found)
                {
                    flag |= 1 << i;
                    if ((st.Control & 16) != 0) st.PeakExtends++;
                    if ((st.Control & 32) != 0) st.TransientFilters++;
                    int g = (int)(st.Control & 15);
                    st.GainCounts[g]++;
                    st.MaxGain = Math.Max(st.MaxGain, g);
                }
                st.Arg = false;
            }
            if (w is 0x7e0fa005 or 0x7e0fa006)
            {
                st.ReadAhead = (int)(w & 3) * 8;
                st.Arg = true;
                st.C++;
            }
            else st.ReadAhead = w != 0 ? HdcdTables.ReadAhead[(int)(w & 0xff)] : 31;
        }
        return result;
    }

    /// <summary>The samples up to and including the next code, or <paramref name="max"/>. As in C, a channel processed alone reads its codes from adjacent samples.</summary>
    private int Scan(int first, int channels, ReadOnlySpan<int> s, int max)
    {
        int active = 0;
        for (int i = 0; i < channels; i++)
        {
            ref var st = ref _state[first + i];
            if (st.Sustain == 0) continue;
            active |= 1 << i;
            if (st.Sustain <= (uint)max)
            {
                st.Control = 0;
                max = (int)st.Sustain;
            }
            st.Sustain -= (uint)max;
        }
        int result = 0;
        while (result < max)
        {
            int n = Integrate(first, channels, out int flag, s[(result * channels)..], max - result);
            result += n;
            if (flag == 0) continue;
            for (int i = 0; i < channels; i++)
                if ((flag >> i & 1) != 0)
                {
                    ref var st = ref _state[first + i];
                    st.Sustain = st.SustainReset;
                    if (st.Expired == -1) st.Expired = 0;
                }
            break;
        }
        for (int i = 0; i < channels; i++) if ((active >> i & 1) != 0 && _state[first + i].Sustain == 0) _state[first + i].Expired++;
        return result;
    }

    // ----- samples -----

    private void PrepareAnalysis(ref State st, Span<int> s, int stride)
    {
        const int F = 300;
        int limit = _rate / F;
        for (int n = 0; n < s.Length; n += stride)
        {
            int save = Math.Abs(s[n]) - PeakLevel >= 0 ? 2 : 0;
            save |= s[n] & 1;
            int tone = (short)(int)(Math.Sin(6.28318530718 * st.ToneSample * F / _rate) * 0.1 * 0x7fff);
            s[n] = (tone | 3) ^ (~save & 3);
            if (++st.ToneSample > limit) st.ToneSample = 0;
        }
    }

    private static int Mark(int sample, uint v, uint max)
    {
        const int R = 18, M = 1024;
        return (int)(sample * (long)(M + v * R * M / max) / M);
    }

    private int Analyze(Span<int> s, int count, int stride, int gain, int target, bool extend, bool timer, bool mismatch)
    {
        for (int i = 0, k = 0; i < count; i++, k += stride)
        {
            s[k] *= 1 << 15;
            if (_mode == 2) s[k] = Mark(s[k], (s[k] >> 16 & 1) != 0 && extend ? 1u : 0, 1);
            else if (_mode == 4 && mismatch || _mode == 3 && timer) s[k] = Mark(s[k], 1, 1);
        }
        int pos = 0, len, step = gain <= target ? 1 : -8;
        len = Math.Min(count, step > 0 ? target - gain : (gain - target) >> 3);
        for (int i = 0; i < len; i++, pos += stride)
        {
            gain += step;
            if (_mode == 1) s[pos] = Mark(s[pos], (uint)gain, MaxGain);
        }
        if (step < 0 && gain - 8 < target) gain = target;
        if (gain != 0 && _mode == 1)
            for (count -= len; count > 0; count--, pos += stride) s[pos] = Mark(s[pos], (uint)gain, MaxGain);
        return gain;
    }

    private int Envelope(Span<int> s, int count, int stride, int gain, int target, bool extend)
    {
        int level = PeakLevel, shift = 15;
        if (_bits != 16) (level, shift) = ((1 << (_bits - 1)) - (0x8000 - PeakLevel), 32 - _bits - 1);
        if (extend)
            for (int i = 0, k = 0; i < count; i++, k += stride)
            {
                int v = s[k], a = Math.Abs(v) - level;
                if (a >= 0) s[k] = v >= 0 ? (int)HdcdTables.Peak[a] : -(int)HdcdTables.Peak[a];
                else s[k] = v << shift;
            }
        else
            for (int i = 0, k = 0; i < count; i++, k += stride) s[k] <<= shift;
        var gains = HdcdTables.Gain;
        int pos = 0, step = gain <= target ? 1 : -8, len = Math.Min(count, step > 0 ? target - gain : (gain - target) >> 3);
        for (int i = 0; i < len; i++, pos += stride)
        {
            gain += step;
            s[pos] = (int)((long)s[pos] * gains[gain] >> 23);
        }
        if (step < 0 && gain - 8 < target) gain = target;
        if (gain == 0) return gain;
        long g = gains[gain];
        for (count -= len; count > 0; count--, pos += stride) s[pos] = (int)(s[pos] * g >> 23);
        return gain;
    }

    private bool PeakExtend(int c) => _forcePeak || (_state[c].Control & 16) != 0;
    private static string GainText(int g) => CFormat.F(GainValue(g), 1);
    private static double GainValue(int g) => g != 0 ? -(float)(g >> 1) - ((g & 1) != 0 ? 0.5 : 0) : 0;

    /// <summary>hdcd_control_stereo; true when the target gains differ.</summary>
    private bool Mismatch()
    {
        int a = (int)(_state[0].Control & 15) << 7, b = (int)(_state[1].Control & 15) << 7;
        if (a == b)
        {
            _targetGain = a;
            return false;
        }
        if (Log.IsEnabled(LogLevel.Verbose))
            Verbose($"hdcd error: Unmatched target_gain near {_sampleCount}: tg0: {GainText(a >> 7)}, tg1: {GainText(b >> 7)}, lvg: {GainText(_targetGain >> 7)}");
        return true;
    }

    /// <summary>hdcd_process and hdcd_process_stereo: <paramref name="channels"/> channels from <paramref name="first"/> on.</summary>
    private void Run(Span<int> s, int first, int channels, int count, int stride)
    {
        if (_mode != 0) for (int c = 0; c < channels; c++) PrepareAnalysis(ref _state[first + c], s[c..], stride);
        int lead = 0;
        while (true)
        {
            // the control values before the scan apply to the samples up to the code
            bool mismatch = channels == 2 && Mismatch(), last = count <= lead;
            if (channels == 1) _targetGain = (int)(_state[first].Control & 15) << 7;
            int run = count;
            if (last && lead <= 0) return;
            Span<bool> extend = [PeakExtend(first), PeakExtend(first + channels - 1)];
            if (last) run = lead;
            else
            {
                run = Scan(first, channels, s[(lead * stride)..], count - lead) + lead;
                lead = 1;
                run--;
            }
            for (int c = 0; c < channels; c++)
            {
                ref var st = ref _state[first + c];
                st.Gain = _mode != 0 ? Analyze(s[c..], run, stride, st.Gain, _targetGain, extend[c], st.Sustain != 0, channels == 1 || mismatch)
                    : Envelope(s[c..], run, stride, st.Gain, _targetGain, extend[c]);
            }
            if (last) return;
            s = s[(run * stride)..];
            count -= run;
        }
    }

    private void Detect(ref State st)
    {
        _transient |= st.TransientFilters != 0;
        _packets += st.A + st.B;
        if (st.A != 0) _packetType |= 1;
        if (st.B != 0) _packetType |= 2;
        if (st.PeakExtends != 0 && _peakExtend != 1) _peakExtend = st.PeakExtends == st.A + st.B ? 2 : 1;
        _maxGainAdjustment = (float)Math.Min(_maxGainAdjustment, GainValue(st.MaxGain));
        _errors += st.AlmostA + st.FailB;
    }

    private static void Widen(ReadOnlySpan<byte> s, Span<int> d)
    {
        for (; s.Length >= 32 && d.Length >= 16; s = s[32..], d = d[16..])
        {
            var v = Vector256.Create(s).AsInt16();
            Vector256.WidenLower(v).CopyTo(d);
            Vector256.WidenUpper(v).CopyTo(d[8..]);
        }
        for (int i = 0; i < d.Length; i++) d[i] = BinaryPrimitives.ReadInt16LittleEndian(s[(2 * i)..]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int channels = f.ChannelLayout.Channels, n = f.SampleCount, total = n * channels, bytes = f.SampleFormat.BytesPerSample, shift = bytes == 2 ? 0 : 32 - _bits;
        if (_s.Length < total) _s = new int[total];
        var s = _s.AsSpan(0, total);
        bool planar = f.SampleFormat.IsPlanar;
        for (int c = 0; c < (planar ? channels : 1); c++)
        {
            var d = f.AudioData(c);
            int step = planar ? channels : 1;
            if (bytes == 2 && step == 1) Widen(d, s);
            else if (bytes == 2) for (int i = c, k = 0; i < total; i += step, k += 2) s[i] = BinaryPrimitives.ReadInt16LittleEndian(d[k..]);
            else for (int i = c, k = 0; i < total; i += step, k += 4) s[i] = BinaryPrimitives.ReadInt32LittleEndian(d[k..]) >> shift;
        }
        (_packets, _errors) = (0, 0);
        int active = 0;
        if (_stereo) Run(s, 0, 2, n, 2);
        for (int c = 0; c < channels; c++)
        {
            if (!_stereo) Run(s[c..], c, 1, n, channels);
            Detect(ref _state[c]);
            if (_state[c].Sustain != 0) active++;
        }
        if (active == channels) _active = true;
        _sampleCount += total;
        var o = NewAudio(Out, n);
        o.CopyProps(f);
        Bytes.Write(s, o.AudioData(0));
        Graph.Recycle(f);
        Send(0, o);
    }

    public override void Dispose()
    {
        if (!Log.IsEnabled(LogLevel.Info)) return;
        for (int c = 0; c < 2; c++)
        {
            ref var s = ref _state[c];
            Verbose($"Channel {c}: counter A: {s.A}, B: {s.B}, C: {s.C}");
            Verbose($"Channel {c}: pe: {s.PeakExtends}, tf: {s.TransientFilters}, almost_A: {s.AlmostA}, checkfail_B: {s.FailB}, unmatched_C: 0, cdt_expired: {s.Expired}");
            for (int j = 0; j <= s.MaxGain; j++) Verbose($"Channel {c}: tg {GainText(j)}: {s.GainCounts[j]}");
        }
        Verbose($"Packets: type: {_packetType switch { 0 => "?", 1 => "A", 2 => "B", _ => "A+B" }}, total: {_packets}");
        if (_active)
            Info($"HDCD detected: yes, peak_extend: {_peakExtend switch { 0 => "never enabled", 1 => "enabled intermittently", _ => "enabled permanently" }}, max_gain_adj: {CFormat.F(_maxGainAdjustment, 1)} dB, transient_filter: {(_transient ? "detected" : "not detected")}, detectable errors: {_errors}{(_errors != 0 ? " (try -v verbose)" : "")}");
        else Info("HDCD detected: no");
    }
}
