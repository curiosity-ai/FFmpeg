// Port of libavcodec/aacenc.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Numerics.Tensors;
using FFmpeg.Util;
using static FFmpeg.Codec.Aac.EncMath;

namespace FFmpeg.Codec.Aac;

/// <summary>The native AAC-LC encoder.</summary>
public sealed class AacEncoder : Encoder
{
    private const int FrameLength = 1024, QpToLambda = 118;
    private const float ClipLimit = 0.95f;
    private static readonly byte[] s_ident = "Lavc63.36.102"u8.ToArray();
    private static readonly int[] s_rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
    internal static int[] SampleRates => s_rates;

    private readonly EncConfig _cfg = new();
    private readonly EncPsy _psy;
    private readonly EncSearchContext _s;
    private readonly EncTools _tools;
    private readonly EncTns _tns;
    private readonly NmrState? _nmr;
    private readonly EncNmr? _nmrSearch;
    private readonly EncStereo? _stereo;
    private readonly EncTwoLoop? _twoLoop;
    private readonly EncMdct _mdct1024 = new(1024, 32768.0f), _mdct128 = new(128, 32768.0f);
    /// <summary>Rising and (reversed) falling window halves; [0] is sine, [1] is Kaiser-Bessel derived.</summary>
    private static readonly float[][] s_long = [AacCommon.Sine1024, AacEncTables.Kbd1024.ToArray()], s_short = [AacCommon.Sine128, AacEncTables.Kbd128.ToArray()];
    private static readonly float[][] s_longRev = [.. s_long.Select(Reverse)], s_shortRev = [.. s_short.Select(Reverse)];

    private readonly EncElement[] _cpe;
    private readonly float[][] _samples;
    private readonly WindowInfo[] _windows;
    private readonly byte[] _chanMap, _reorder;
    private readonly int _channels, _rateIndex;
    private readonly PceInfo? _pce;
    private readonly bool _bitExact;
    private readonly AudioFrameQueue _queue;
    private long _frameNum;

    private static float[] Reverse(float[] w)
    {
        var r = (float[])w.Clone();
        Array.Reverse(r);
        return r;
    }

    public AacEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
    {
        var layout = Par.ChannelLayout;
        _channels = layout.Channels;
        _bitExact = options.BitExact;
        if (_channels is < 1 or > 16) throw FFmpegException.InvalidArgument($"unsupported channel count {_channels}");
        _rateIndex = Array.IndexOf(s_rates, Par.SampleRate);
        if (_rateIndex < 0) throw FFmpegException.InvalidArgument($"unsupported sample rate {Par.SampleRate}");

        ReadOptions();
        int config = SelectLayout(layout, out _pce);
        (_chanMap, _reorder) = _pce is not null ? (_pce.ConfigMap, _pce.ReorderMap) : (AacEncTables.ChanConfigs[config - 1], AacEncTables.ChanMaps[config - 1]);
        if (_cfg.BitRate == 0)
            foreach (byte type in _chanMap.AsSpan(1, _chanMap[0]))
                _cfg.BitRate += (ElementType)type switch { ElementType.Cpe => 128000, ElementType.Lfe => 16000, _ => 69000 };
        _cfg.BitRate = (long)Math.Min(6144 * _channels / 1024.0 * Par.SampleRate, _cfg.BitRate);
        if (_channels > 3) _cfg.MidSide = 0;
        _cfg.Bandwidth = SelectBandwidth();

        Par.CodecId = CodecId.Aac;
        Par.CodecType = MediaType.Audio;
        Par.SampleFormat = SampleFormat.FltP;
        Par.FrameSize = FrameLength;
        Par.InitialPadding = FrameLength;
        Par.BitRate = _cfg.BitRate;
        Par.Profile = 1;
        Par.BlockAlign = 0;
        Par.BitsPerCodedSample = Par.BitsPerRawSample = 0;
        Par.ExtraData = MakeConfig(_pce is not null ? 0 : config);

        _psy = new EncPsy(_cfg, _rateIndex);
        _s = new EncSearchContext(_cfg, _psy, new EncQuant()) { Lambda = _cfg.RefLambda };
        _tools = new EncTools(_s);
        _tns = new EncTns(_cfg, _rateIndex);
        if (_cfg.Coder == AacCoder.Nmr)
        {
            _nmr = new NmrState();
            _nmrSearch = new EncNmr(_s, _nmr);
            _stereo = new EncStereo(_s, _nmr);
        }
        else _twoLoop = new EncTwoLoop(_s);
        _cpe = new EncElement[_chanMap[0]];
        for (int i = 0; i < _cpe.Length; i++) _cpe[i] = new EncElement();
        _samples = new float[_channels][];
        for (int i = 0; i < _channels; i++) _samples[i] = new float[3 * FrameLength];
        _windows = new WindowInfo[_channels];
        _queue = new AudioFrameQueue(TimeBase, Par.SampleRate, FrameLength);
    }

    // ---------------------------------------------------------------- configuration

    private string? Option(params ReadOnlySpan<string> names)
    {
        foreach (string n in names)
            if (Options.TryGetValue(n, out var v)) return v;
        return null;
    }

    /// <summary>av_strtod with the decimal and binary suffixes.</summary>
    private static double Number(string text)
    {
        ReadOnlySpan<char> s = text.AsSpan().Trim();
        double scale = 1;
        bool binary = s.EndsWith("i", StringComparison.Ordinal);
        if (binary) s = s[..^1];
        if (s.Length > 0)
        {
            int e = s[^1] switch { 'k' or 'K' => 1, 'M' => 2, 'G' => 3, _ => 0 };
            if (e > 0)
            {
                scale = Math.Pow(binary ? 1024 : 1000, e);
                s = s[..^1];
            }
        }
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
            throw FFmpegException.InvalidArgument($"invalid number '{text}'");
        return v * scale;
    }

    private int IntOption(string name, int def, int min, int max)
    {
        if (Option(name) is not { } v) return def;
        double d = v switch { "true" or "yes" or "y" or "on" or "enable" => 1, "false" or "no" or "n" or "off" or "disable" => 0, "auto" => -1, _ => Number(v) };
        if (d < min || d > max) throw FFmpegException.InvalidArgument($"value {v} for option '{name}' is out of range [{min} - {max}]");
        return (int)d;
    }

    private void ReadOptions()
    {
        _cfg.SampleRate = Par.SampleRate;
        _cfg.Channels = _channels;
        _cfg.Coder = Option("aac_coder") switch
        {
            null or "nmr" => AacCoder.Nmr, "twoloop" => AacCoder.TwoLoop, "fast" => AacCoder.Fast, _ => (AacCoder)IntOption("aac_coder", 2, 0, 2),
        };
        _cfg.MidSide = IntOption("aac_ms", -1, -1, 1);
        _cfg.IntensityStereo = IntOption("aac_is", 1, -1, 1);
        _cfg.Pns = IntOption("aac_pns", 1, -1, 1) != 0;
        _cfg.Tns = IntOption("aac_tns", 1, -1, 1) != 0;
        _cfg.Rc = Option("aac_rc") switch { "cbr" => 0, "abr" => 1, _ => IntOption("aac_rc", 0, 0, 1) };
        _cfg.NmrSpeed = IntOption("aac_nmr_speed", 0, 0, 4);
        double rate = Option("b", "ab") is { } b ? Number(b) : 0;
        if (rate is < 0 or > long.MaxValue / 2) throw FFmpegException.InvalidArgument($"invalid bit rate {rate}");
        _cfg.BitRate = (long)rate;
        _cfg.BitRateTolerance = Option("bt") is { } bt ? (long)Math.Clamp(Number(bt), 0, int.MaxValue) : 4000000;
        if (Option("q", "aq", "qscale") is { } q)
        {
            _cfg.QScale = true;
            _cfg.GlobalQuality = (int)Math.Clamp(QpToLambda * Number(q), int.MinValue, int.MaxValue);
        }
        else if (Option("global_quality") is { } gq) _cfg.GlobalQuality = (int)Math.Clamp(Number(gq), int.MinValue, int.MaxValue);
        switch (Option("profile"))
        {
            case null or "aac_low" or "1" or "-99": break;
            case "mpeg2_aac_low" or "128": _cfg.Pns = false; break;
            case var p: throw FFmpegException.InvalidArgument($"profile {p} is not supported");
        }
    }

    /// <summary>Returns the channel configuration, or a program config element for the layouts without one.</summary>
    private int SelectLayout(ChannelLayout layout, out PceInfo? pce)
    {
        var normal = AacEncTables.NormalLayouts;
        int config = 1;
        bool needsPce = true;
        for (; config < normal.Length; config++)
            if (normal[config] is { } n && n == layout)
            {
                needsPce = IntOption("aac_pce", 0, -1, 1) != 0;
                break;
            }
        if (!needsPce && config == 7 && IntOption("aac_allow_71wide", 0, 0, 1) == 0) needsPce = true;
        pce = null;
        if (!needsPce) return config;
        pce = Array.Find(AacEncTables.PceConfigs, c => c.Layout == layout)
            ?? throw FFmpegException.InvalidArgument($"unsupported channel layout \"{layout.Describe()}\"");
        return 0;
    }

    private int SelectBandwidth()
    {
        int sr = Par.SampleRate, cutoff = IntOption("cutoff", 0, int.MinValue, int.MaxValue), br;
        if (cutoff > 0) return cutoff;
        bool nmr = _cfg.Coder == AacCoder.Nmr;
        if (!_cfg.QScale) br = (int)(_cfg.BitRate / _channels);
        else if (nmr) br = (int)(66000 * MathF.Pow(_cfg.GlobalQuality > 0 ? _cfg.GlobalQuality / (float)QpToLambda : 1.0f, 0.29f));
        else br = (int)(_cfg.BitRate / 2.0f * (_cfg.RefLambda / 120.0f) * 1.5f);
        int bw;
        if (nmr && br >= 24000)
        {
            ReadOnlySpan<int> rates = [24000, 32000, 48000, 64000, 96000, 192000], bws = [14000, 14000, 15000, 16000, 19500, 22000];
            int i = 0;
            while (i < rates.Length - 2 && br > rates[i + 1]) i++;
            bw = bws[i] + (int)((long)(bws[i + 1] - bws[i]) * (br - rates[i]) / (rates[i + 1] - rates[i]));
            bw = Math.Min(Math.Min(bw, 22000), sr / 2);
        }
        else
        {
            if (_cfg.Pns || _cfg.IntensityStereo != 0) br = (int)(br * 1.15f);
            bw = br == 0 ? sr / 2 : Math.Min(Math.Min(Math.Min(Math.Min(Math.Max(br / 5, br * 15 / 32 - 5500), 3000 + br / 4), 12000 + br / 16), 22000), sr / 2);
            bw = Math.Max(3000, bw);
        }
        return Math.Min(Math.Max(bw, 8000), sr / 2);
    }

    /// <summary>put_audio_specific_config</summary>
    private byte[] MakeConfig(int config)
    {
        Span<byte> buf = stackalloc byte[64];
        var pb = new BitWriter(buf);
        pb.Write(5, 2);
        pb.Write(4, (uint)_rateIndex);
        pb.Write(4, (uint)config);
        pb.Write(3, 0);
        if (_pce is not null) WritePce(ref pb, _pce);
        pb.Write(11, 0x2b7);
        pb.Write(5, 5);
        pb.Write(1, 0);
        pb.Flush();
        return buf[..pb.BytesWritten].ToArray();
    }

    private void WritePce(ref BitWriter pb, PceInfo pce)
    {
        pb.Write(4, 0);
        pb.Write(2, 1);
        pb.Write(4, (uint)_rateIndex);
        for (int i = 0; i < 3; i++) pb.Write(4, pce.NumEle[i]);
        pb.Write(2, pce.NumEle[3]);
        pb.Write(3 + 4 + 3, 0); // no associated data, coupling channels or mixdowns
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < pce.NumEle[i]; j++)
            {
                if (i < 3) pb.Write(1, pce.Pairing[i * 8 + j]);
                pb.Write(4, pce.Index[i * 8 + j]);
            }
        pb.AlignToByte();
        bool height = false;
        for (int i = 0; i < _channels; i++) height |= Par.ChannelLayout.ChannelAt(i) is >= 12 and <= 17;
        if (!height)
        {
            ReadOnlySpan<byte> aux = _bitExact ? s_ident.AsSpan(0, 4) : s_ident;
            pb.Write(8, (uint)aux.Length);
            foreach (byte b in aux) pb.Write(8, b);
            return;
        }
        Span<byte> ext = stackalloc byte[24];
        var hb = new BitWriter(ext);
        hb.Write(8, 0xac);
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < pce.NumEle[i]; j++) hb.Write(2, pce.Height[i * 8 + j]);
        hb.Flush();
        ReadOnlySpan<byte> data = ext[..hb.BytesWritten];
        pb.Write(8, (uint)data.Length + 1);
        uint crc = 0xff;
        foreach (byte b in data)
        {
            pb.Write(8, b);
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 0x80) != 0 ? crc << 1 ^ 0x07 : crc << 1;
        }
        pb.Write(8, crc & 0xff);
    }

    // ---------------------------------------------------------------- frames

    protected override void Encode(Frame frame)
    {
        if (frame.SampleFormat != SampleFormat.FltP || frame.ChannelLayout.Channels != _channels || frame.SampleCount is < 1 or > FrameLength)
            throw FFmpegException.InvalidArgument("unexpected audio frame format");
        _queue.Add(frame);
        CopySamples(frame);
        if (_frameNum != 0) EncodeFrame(false);
        _frameNum++;
    }

    protected override void Drain()
    {
        for (int i = 0; !_queue.Empty; i++)
        {
            CopySamples(null);
            if (_frameNum == 0) return;
            EncodeFrame(true);
            if (i == 0) _frameNum++;
        }
    }

    private void CopySamples(Frame? frame)
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            Span<float> s = _samples[ch], next = s[2048..];
            next.CopyTo(s[1024..]);
            if (frame is not null) Bytes.Read(frame.AudioData(_reorder[ch])[..(frame.SampleCount * 4)], next[..frame.SampleCount]);
            next[(frame?.SampleCount ?? 0)..].Clear();
        }
    }

    private static int ChannelsOf(ElementType tag) => tag == ElementType.Cpe ? 2 : 1;

    private void EncodeFrame(bool flushing)
    {
        AnalyzeWindows(flushing);
        var pkt = NewPacket();
        int size = EncodePacket(pkt.Alloc(8192 * _channels));
        pkt.Shrink(size);
        _queue.Remove(FrameLength, pkt);
        pkt.Dts = pkt.Pts;
        pkt.TimeBase = TimeBase;
        pkt.Flags |= PacketFlags.Key;
        Output(pkt);
    }

    /// <summary>Block switching, windowing and the transform of all channels.</summary>
    private void AnalyzeWindows(bool flushing)
    {
        int first = 0;
        bool nmr = _cfg.Coder == AacCoder.Nmr;
        const int LookAhead = 1024 + 448 + 64;
        for (int i = 0; i < _cpe.Length; i++)
        {
            var tag = (ElementType)_chanMap[i + 1];
            int chans = ChannelsOf(tag);
            var cpe = _cpe[i];
            Span<WindowInfo> wi = _windows.AsSpan(first, chans);
            bool paired = chans == 2 && !flushing;
            if (paired) _psy.WindowPair(_samples[first], _samples[first + 1], LookAhead, first, cpe, wi);
            for (int ch = 0; ch < chans; ch++)
            {
                var sce = cpe.Ch[ch];
                float[] samples = _samples[first + ch];
                if (tag == ElementType.Lfe)
                {
                    wi[ch] = new WindowInfo { NumWindows = 1 };
                    wi[ch].Grouping[0] = 1;
                }
                else if (!paired) wi[ch] = _psy.Window(samples, flushing ? -1 : LookAhead, first + ch, sce.Window);
                ref readonly WindowInfo info = ref wi[ch];
                sce.PrevWindow = sce.Window;
                sce.PrevKbd = sce.Kbd;
                sce.Window = info.Type;
                sce.Kbd = info.Kbd;
                sce.NumWindows = info.NumWindows;
                int eight = info.NumWindows == 8 ? 1 : 0;
                sce.SwbSizes = _psy.BandSizes[eight];
                sce.NumSwb = tag == ElementType.Lfe ? _rateIndex >= 8 ? 1 : 3 : (eight != 0 ? AacTables.NumSwb128 : AacTables.NumSwb1024)[_rateIndex];
                sce.MaxSfb = Math.Min(sce.MaxSfb, sce.NumSwb);
                sce.SwbOffset = (sce.Is8 ? AacTables.SwbOffset128 : AacTables.SwbOffset1024)[_rateIndex];
                sce.TnsMaxBands = (sce.Is8 ? AacTables.TnsMaxBands128 : AacTables.TnsMaxBands1024)[_rateIndex];
                ((ReadOnlySpan<byte>)info.Grouping).CopyTo(sce.GroupLen);

                // near-clipping windows are attenuated, except by the NMR coder
                float peak = 0;
                sce.WindowClipping.AsSpan().Clear();
                if (!nmr)
                    for (int w = 0; w < sce.NumWindows; w++)
                    {
                        float max = EncPsy.PeakAbs(samples.AsSpan(w * 128, 2048 / sce.NumWindows), 0);
                        if (sce.WindowClipping[w] = max > ClipLimit) peak = Max(peak, max);
                    }
                sce.ClipAvoidance = peak > ClipLimit ? ClipLimit / peak : 1.0f;

                Transform(sce, samples);
                if (TensorPrimitives.MaxMagnitude<float>(sce.Coeffs) is var top && !(top < 1e16f))
                    throw FFmpegException.InvalidArgument("input contains (near) NaN/+-Inf");
                if (sce.ClipAvoidance < 1.0f)
                    for (int w = 0; w < sce.NumWindows; w++)
                    {
                        Span<float> c = sce.Coeffs.AsSpan(w * 128, sce.SwbOffset[sce.MaxSfb]);
                        TensorPrimitives.Multiply(c, sce.ClipAvoidance, c);
                    }
            }
            first += chans;
        }
    }

    /// <summary>apply_window_and_mdct</summary>
    private void Transform(EncChannel sce, float[] samples)
    {
        ReadOnlySpan<float> audio = samples;
        Span<float> dst = sce.RetBuf;
        int cur = sce.Kbd ? 1 : 0, prev = sce.PrevKbd ? 1 : 0;
        switch (sce.Window)
        {
            case WindowSequence.OnlyLong:
                TensorPrimitives.Multiply(audio[..1024], s_long[cur], dst);
                TensorPrimitives.Multiply(audio.Slice(1024, 1024), s_longRev[prev], dst[1024..]);
                break;
            case WindowSequence.LongStart:
                TensorPrimitives.Multiply(audio[..1024], s_long[prev], dst);
                audio.Slice(1024, 448).CopyTo(dst[1024..]);
                TensorPrimitives.Multiply(audio.Slice(1024 + 448, 128), s_shortRev[cur], dst[(1024 + 448)..]);
                dst.Slice(1024 + 576, 448).Clear();
                break;
            case WindowSequence.LongStop:
                dst[..448].Clear();
                TensorPrimitives.Multiply(audio.Slice(448, 128), s_short[prev], dst[448..]);
                audio.Slice(576, 448).CopyTo(dst[576..]);
                TensorPrimitives.Multiply(audio.Slice(1024, 1024), s_longRev[cur], dst[1024..]);
                break;
            default:
                for (int w = 0; w < 8; w++)
                {
                    TensorPrimitives.Multiply(audio.Slice(448 + w * 128, 128), s_short[w != 0 ? prev : cur], dst[(w * 256)..]);
                    TensorPrimitives.Multiply(audio.Slice(576 + w * 128, 128), s_shortRev[cur], dst[(w * 256 + 128)..]);
                }
                break;
        }
        if (!sce.Is8) _mdct1024.Forward(dst, sce.Coeffs);
        else
            for (int i = 0; i < 1024; i += 128) _mdct128.Forward(dst.Slice(i * 2, 256), sce.Coeffs.AsSpan(i, 128));
        audio.Slice(1024, 1024).CopyTo(samples);
        sce.Coeffs.CopyTo(sce.PCoeffs, 0);
    }

    /// <summary>The rate control loop around the coding of one frame; returns the packet size.</summary>
    private int EncodePacket(Span<byte> buf)
    {
        int its = 0, cutoff = 1024, limit = 6144 * _channels - 3;
        _s.FrameNum = _frameNum;
        BitWriter pb;
        while (true)
        {
            if (its != 0) RestoreSpectrum(cutoff);
            pb = new BitWriter(buf);
            if ((_frameNum & 0xff) == 1 && !_bitExact) WriteInfo(ref pb);
            int targetBits = EncodeElements(ref pb), bits = pb.Position;

            if (bits >= limit && its >= 16 && cutoff != 0)
            {
                cutoff = cutoff * 3 / 4;
                its++;
                continue;
            }
            if (_cfg.QScale)
            {
                if (bits < limit || its >= 16) break;
                _s.Lambda *= Min(0.9f, (6144.0f * _channels - 3) / bits);
                its++;
                continue;
            }
            if (_cfg.Coder == AacCoder.Nmr && _cfg.BitRateTolerance != 0 && bits < limit) break;
            if (!Retry(bits, targetBits, limit, ref its)) break;
        }
        if (_cfg.QScale || cutoff < 1024) _s.Lambda = _cfg.RefLambda;
        pb.Write(3, (uint)ElementType.End);
        pb.Flush();
        int total = _s.LastFrameBits = pb.BytesWritten * 8;
        if (_nmr is not null)
        {
            int counted = 0;
            foreach (int c in _nmr.Counted.AsSpan(0, _channels)) counted += c;
            if (counted > 0)
            {
                float side = (float)total - counted;
                if (_nmr.SideInited) _nmr.SideEma += 0.125f * (side - _nmr.SideEma);
                else (_nmr.SideEma, _nmr.SideInited) = (side, true);
            }
        }
        return pb.BytesWritten;
    }

    /// <summary>Adapts lambda to the size of the frame; returns whether to code it again.</summary>
    private bool Retry(int bits, int targetBits, int limit, ref int its)
    {
        int rate = (int)Math.Min(_cfg.BitRate * 1024 / _cfg.SampleRate, limit);
        int tooMany = Math.Min(Math.Max(targetBits, rate), limit), tooFew = Math.Min(Math.Max(rate - rate / 4, targetBits), tooMany);
        float ratio = (float)rate / bits;
        if (_cfg.BitRateTolerance == 0)
        {
            if (rate < bits && its < 16)
            {
                _s.Lambda *= Min(0.9f, ratio);
                its++;
                return true;
            }
            _s.Lambda = _cfg.RefLambda;
            return false;
        }
        tooFew -= tooFew / 8;
        tooMany += tooMany / 2;
        if (its != 0 && !(its < 5 && (bits < tooFew || bits > tooMany)) && !(bits >= limit && its < 16)) return false;
        ratio = MathF.Sqrt(ratio);
        if (bits >= tooFew && bits <= tooMany) ratio = Clip(MathF.Sqrt(ratio), 0.9f, 1.1f);
        if (bits >= limit)
        {
            _s.Lambda = Min(_s.Lambda, _cfg.RefLambda);
            ratio = Min(ratio, Min(0.9f, (6144.0f * _channels - 3) / bits));
        }
        _s.Lambda = Clip(_s.Lambda * ratio, FltEpsilon, 65536.0f);
        if (ratio > 0.9f && ratio < 1.1f) return false;
        its++;
        return true;
    }

    private void RestoreSpectrum(int cutoff)
    {
        for (int i = 0; i < _cpe.Length; i++)
            for (int ch = 0; ch < ChannelsOf((ElementType)_chanMap[i + 1]); ch++)
            {
                var sce = _cpe[i].Ch[ch];
                sce.PCoeffs.CopyTo(sce.Coeffs, 0);
                int nw = sce.Is8 ? 8 : 1, len = 1024 / nw, cut = cutoff / nw;
                for (int w = 0; w < nw; w++) sce.Coeffs.AsSpan(w * len + cut, len - cut).Clear();
            }
    }

    /// <summary>Chooses the tools and quantisers of all elements and writes them; returns the bits the psychoacoustic model asks for.</summary>
    private int EncodeElements(ref BitWriter pb)
    {
        int first = 0, targetBits = 0;
        Span<int> counter = stackalloc int[4];
        counter.Clear();
        for (int i = 0; i < _cpe.Length; i++)
        {
            var tag = (ElementType)_chanMap[i + 1];
            int chans = ChannelsOf(tag);
            var cpe = _cpe[i];
            Span<WindowInfo> wi = _windows.AsSpan(first, chans);
            cpe.CommonWindow = false;
            cpe.IsMask.AsSpan().Clear();
            cpe.MsMask.AsSpan().Clear();
            pb.Write(3, (uint)tag);
            pb.Write(4, (uint)counter[(int)tag]++);
            for (int ch = 0; ch < chans; ch++)
            {
                cpe.Ch[ch].Tns.Clear();
                foreach (ref byte t in cpe.Ch[ch].BandType.AsSpan())
                    if (t > BandType.Reserved) t = 0;
            }
            _psy.ReservoirAlloc = -1;
            _psy.ReservoirBits = _s.LastFrameBits / _channels;
            _psy.Analyze(_frameNum, first, cpe, chans, wi);
            if (_psy.ReservoirAlloc > 0)
            {
                targetBits = (int)(targetBits + _psy.ReservoirAlloc * (_s.Lambda / _cfg.Quality));
                _psy.ReservoirAlloc /= chans;
            }
            _s.IsPair = chans == 2;
            if (chans == 2 && wi[0].Type == wi[1].Type && wi[0].Kbd == wi[1].Kbd)
                cpe.CommonWindow = ((ReadOnlySpan<byte>)wi[0].Grouping)[..wi[0].NumWindows].SequenceEqual(((ReadOnlySpan<byte>)wi[1].Grouping)[..wi[0].NumWindows]);

            if (_nmr is not null) ChooseNmr(cpe, first, chans);
            else ChooseTwoLoop(cpe, first, chans);

            AdjustInfo(cpe, chans);
            if (chans == 2)
            {
                pb.WriteBit(cpe.CommonWindow);
                if (cpe.CommonWindow)
                {
                    WriteIcsInfo(ref pb, cpe.Ch[0]);
                    WriteMsInfo(ref pb, cpe);
                }
            }
            for (int ch = 0; ch < chans; ch++) WriteChannel(ref pb, cpe.Ch[ch], cpe.CommonWindow);
            first += chans;
        }
        return targetBits;
    }

    /// <summary>The NMR coder decides everything before the quantiser search, which never repeats.</summary>
    private void ChooseNmr(EncElement cpe, int first, int chans)
    {
        for (int ch = 0; ch < chans; ch++)
        {
            _s.CurChannel = first + ch;
            if (chans == 1 && _cfg.Pns) _tools.MarkPns(cpe.Ch[0]);
            if (!_cfg.Tns) continue;
            _tns.Search(cpe.Ch[ch], _psy.Bands[first + ch], _nmr, first + ch);
            _tns.Apply(cpe.Ch[ch]);
        }
        if (chans == 2 && cpe.CommonWindow)
        {
            if (_cfg.Pns)
            {
                for (int ch = 0; ch < 2; ch++)
                {
                    _s.CurChannel = first + ch;
                    _tools.MarkPns(cpe.Ch[ch]);
                }
                bool[] a = cpe.Ch[0].CanPns, b = cpe.Ch[1].CanPns;
                for (int i = 0; i < a.Length; i++) a[i] = b[i] = a[i] && b[i];
            }
            _s.CurChannel = first;
            if (_cfg.MidSide != 0 || _cfg.IntensityStereo != 0) _stereo!.Decide(cpe);
        }
        _nmr!.Pair = chans == 2;
        for (int ch = 0; ch < chans; ch++)
        {
            _s.CurChannel = first + ch;
            _nmrSearch!.Search(cpe.Ch[ch], _s.Lambda);
        }
    }

    private void ChooseTwoLoop(EncElement cpe, int first, int chans)
    {
        for (int ch = 0; ch < chans; ch++)
        {
            _s.CurChannel = first + ch;
            if (_cfg.Pns) _tools.MarkPns(cpe.Ch[ch]);
            if (_cfg.Coder == AacCoder.Fast) _twoLoop!.SearchFast(cpe.Ch[ch], _s.Lambda);
            else _twoLoop!.Search(cpe.Ch[ch], _s.Lambda);
        }
        for (int ch = 0; ch < chans; ch++)
        {
            _s.CurChannel = first + ch;
            if (_cfg.Tns)
            {
                _tns.Search(cpe.Ch[ch], _psy.Bands[first + ch], null, first + ch);
                _tns.Apply(cpe.Ch[ch]);
            }
            if (_cfg.Pns) _tools.SearchPns(cpe.Ch[ch]);
        }
        _s.CurChannel = first;
        if (_cfg.IntensityStereo != 0)
        {
            _tools.SearchIntensity(cpe);
            EncTools.ApplyIntensity(cpe);
        }
        if (_cfg.MidSide == 0) return;
        if (_cfg.MidSide == -1) _tools.SearchMidSide(cpe);
        else if (cpe.CommonWindow) cpe.MsMask.AsSpan().Fill(true);
        EncTools.ApplyMidSide(cpe);
    }

    /// <summary>adjust_frame_information</summary>
    private static void AdjustInfo(EncElement cpe, int chans)
    {
        for (int ch = 0; ch < chans; ch++)
        {
            var sce = cpe.Ch[ch];
            int max = 0;
            for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            {
                int c = sce.NumSwb;
                while (c > 0 && sce.Zeroes[w * 16 + c - 1]) c--;
                max = Math.Max(max, c);
            }
            sce.MaxSfb = max;
            for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
                for (int g = 0; g < max; g++)
                {
                    bool zero = true;
                    for (int w2 = w; w2 < w + sce.GroupLen[w]; w2++) zero &= sce.Zeroes[w2 * 16 + g];
                    sce.Zeroes[w * 16 + g] = zero;
                }
        }
        if (chans != 2 || !cpe.CommonWindow) return;
        EncChannel a = cpe.Ch[0], b = cpe.Ch[1];
        int sfb = a.MaxSfb = b.MaxSfb = Math.Max(a.MaxSfb, b.MaxSfb), count = 0;
        for (int w = 0; w < a.NumWindows; w++) count += cpe.MsMask.AsSpan(w * 16, sfb).Count(true);
        cpe.MsMode = count == 0 || sfb == 0 ? 0 : count < sfb * a.NumWindows ? 1 : 2;
    }

    // ---------------------------------------------------------------- bitstream

    private static void WriteIcsInfo(ref BitWriter pb, EncChannel sce)
    {
        pb.Write(3, (uint)sce.Window);
        pb.WriteBit(sce.Kbd);
        if (!sce.Is8)
        {
            pb.Write(7, (uint)sce.MaxSfb << 1);
            return;
        }
        pb.Write(4, (uint)sce.MaxSfb);
        for (int w = 1; w < 8; w++) pb.WriteBit(sce.GroupLen[w] == 0);
    }

    private static void WriteMsInfo(ref BitWriter pb, EncElement cpe)
    {
        pb.Write(2, (uint)cpe.MsMode);
        if (cpe.MsMode != 1) return;
        var sce = cpe.Ch[0];
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            foreach (bool m in cpe.MsMask.AsSpan(w * 16, sce.MaxSfb)) pb.WriteBit(m);
    }

    /// <summary>encode_individual_channel</summary>
    private void WriteChannel(ref BitWriter pb, EncChannel sce, bool commonWindow)
    {
        pb.Write(8, (uint)sce.SfIdx[0] & 0xff);
        if (!commonWindow) WriteIcsInfo(ref pb, sce);
        EncTools.SetSpecialScalefactors(sce);
        EncQuant.AbsPow34(_s.Scoefs, sce.Coeffs);
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w]) _tools.EncodeSections(ref pb, sce, w);
        WriteScalefactors(ref pb, sce);
        pb.WriteBit(false); // no pulses
        pb.WriteBit(sce.Tns.Present);
        EncTns.Encode(ref pb, sce);
        pb.WriteBit(false); // no gain control
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.MaxSfb; g++)
            {
                int bi = w * 16 + g, size = sce.SwbSizes[g];
                if (sce.Zeroes[bi]) continue;
                for (int w2 = w; w2 < w + sce.GroupLen[w]; w2++)
                {
                    int at = w2 * 128 + sce.SwbOffset[g];
                    _s.Quant.Encode(ref pb, sce.Coeffs.AsSpan(at, size), _s.Scoefs.AsSpan(at, size), sce.SfIdx[bi], sce.BandType[bi], sce.WindowClipping[w]);
                }
            }
    }

    private static void WriteScalefactors(ref BitWriter pb, EncChannel sce)
    {
        int offSf = sce.SfIdx[0], offPns = offSf - NoiseOffset, offIs = 0;
        bool firstNoise = true;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int bi = w * 16; bi < w * 16 + sce.MaxSfb; bi++)
            {
                if (sce.Zeroes[bi]) continue;
                int sf = sce.SfIdx[bi], diff;
                if (sce.BandType[bi] == BandType.Noise)
                {
                    diff = sf - offPns;
                    offPns = sf;
                    if (firstNoise)
                    {
                        firstNoise = false;
                        pb.Write(NoisePreBits, (uint)(diff + NoisePre) & 0x1ff);
                        continue;
                    }
                }
                else if (sce.BandType[bi] is BandType.Intensity or BandType.Intensity2)
                {
                    diff = sf - offIs;
                    offIs = sf;
                }
                else
                {
                    diff = sf - offSf;
                    offSf = sf;
                }
                diff += ScaleDiffZero;
                if ((uint)diff > 120) throw new FFmpegException(ErrorCode.InvalidData, "scalefactor difference out of range");
                pb.Write(AacTables.ScalefactorBits[diff], AacTables.ScalefactorCode[diff]);
            }
    }

    /// <summary>put_bitstream_info</summary>
    private static void WriteInfo(ref BitWriter pb)
    {
        int len = s_ident.Length + 2;
        pb.Write(3, (uint)ElementType.Fil);
        pb.Write(4, (uint)Math.Min(len, 15));
        if (len >= 15) pb.Write(8, (uint)len - 14);
        pb.Write(4, 0);
        int pad = -pb.Position & 7;
        pb.AlignToByte();
        foreach (byte b in s_ident) pb.Write(8, b);
        pb.Write(12 - pad, 0);
    }
}
