// Port of the packet level of libavcodec/aac/aacdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal sealed partial class AacDecoder : Decoder
{
    private readonly OutputConfiguration _oc = new(), _savedOc = new();
    private readonly ChannelElement?[] _che = new ChannelElement?[4 * AacCommon.MaxElementId], _tagChe = new ChannelElement?[4 * AacCommon.MaxElementId];
    private readonly SingleChannelElement?[] _outputs = new SingleChannelElement?[AacCommon.MaxChannels];
    private readonly bool _codedOrder, _strict;
    private readonly int _forceDmono;
    private int _tagsMapped, _adtsChannelConfig, _dmono, _frameDmono, _frameDelay, _frameSamples;
    private bool _started, _warnedMultipleFrames, _warnedGainControl, _warnedRemap;
    private int _fillSkip;

    // The access unit whose last samples are still delayed by SBR.
    private Frame? _held;
    private int _heldDelay, _heldDmono, _heldFillSkip;
    private (byte[]? Skip, bool Discard) _heldTrim;
    private byte[]? _pendingConfig;
    private AacDecoder? _probe;

    public AacDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (par.SampleRate > 96000) throw SharpFFException.InvalidData("unsupported sample rate");
        _codedOrder = options.GetInt("channel_order", 0, 0, 1, "default", "coded") != 0;
        _strict = options.GetValueOrDefault("strict") is "strict" or "very" or "1" or "2";
        _targetLevel = options.GetInt("target_level", 0, -70, 0);
        _forceDmono = options.GetValueOrDefault("dual_mono_mode") is "auto" ? -1 : options.GetInt("dual_mono_mode", -1, -1, 2, "both", "main", "sub");
        Par.SampleFormat = par.SampleFormat = SampleFormat.FltP; // C keeps the format when opening fails
        _oc.M4.SampleRate = par.SampleRate;
        if (par.ExtraData.Length > 0)
        {
            var br = new BitReader(par.ExtraData);
            DecodeSpecificConfig(true, _oc, ref br, 0, true);
        }
        else
        {
            ref var m4 = ref _oc.M4;
            int channels = par.ChannelLayout.Channels;
            m4.SamplingIndex = AacCommon.SampleRateIndex(par.SampleRate);
            m4.Channels = channels;
            m4.Sbr = m4.Ps = -1;
            m4.ChannelConfig = Math.Max(0, Mpeg4AudioConfig.ChannelCounts.IndexOf((byte)channels));
            if (m4.ChannelConfig != 0)
            {
                Span<LayoutTag> map = stackalloc LayoutTag[16];
                int tags = AacLayout.DefaultConfig(map, m4.ChannelConfig, _strict);
                if (tags > 0) ConfigureOutput(map[..tags], ConfigStatus.GlobalHeader);
            }
        }
        Par.SeekPreroll = Math.Max(Par.SeekPreroll, SeekPreroll());
        if (Par.ChannelLayout.Channels > AacCommon.MaxChannels) throw SharpFFException.InvalidData("Too many channels");
    }

    private int SeekPreroll()
    {
        ref var m4 = ref _oc.M4;
        int frame = m4.FrameLengthShort ? 960 : 1024, frames = m4.Sbr == 1 ? 2 : 1;
        if (m4.ObjectType == AudioObjectType.Usac) frame = m4.FrameLengthShort ? 768 : 1024;
        if (m4.ObjectType is AudioObjectType.ErAacLd or AudioObjectType.ErAacEld) frame >>= 1;
        if (m4.ObjectType == AudioObjectType.ErAacEld) frames += 2;
        return frame * frames << (m4.Sbr == 1 && m4.ExtSampleRate > m4.SampleRate ? 1 : 0);
    }

    protected override void ResetState()
    {
        foreach (var che in _che)
        {
            if (che is null) continue;
            Array.Clear(che.Ch0.Saved);
            Array.Clear(che.Ch1.Saved);
            che.ResetSbr();
        }
        ResetUsac();
        _probe = null;
        ReleaseHeld();
        _pendingConfig = null;
        _heldDelay = _fillSkip = _heldFillSkip = 0;
        _started = true;
    }

    private void ReleaseHeld()
    {
        if (_held is not { } h) return;
        _held = null;
        Recycle(h);
    }

    protected override void Dispose(bool disposing)
    {
        _held?.Dispose();
        _held = null;
        base.Dispose(disposing);
    }

    protected override void Decode(Packet packet)
    {
        if (_latm is not null)
        {
            DecodeLatm(_latm, packet);
            return;
        }
        var config = packet.SideData is null ? null : packet.GetSideData(PacketSideDataType.NewExtradata);
        var dual = packet.SideData is null ? null : packet.GetSideData(PacketSideDataType.JpDualmono);
        if (packet.Size != 0) config ??= _pendingConfig;
        if (config is not null) ChangeConfig(config, packet);

        _dmono = _forceDmono >= 0 ? _forceDmono : dual is { Length: > 0 } ? 1 + dual[0] : 0;
        for (int at = 0; at < packet.Size;)
        {
            var data = packet.PaddedData[at..];
            int size = packet.Size - at;
            var br = new BitReader(data, size);
            bool got = DecodeFrame(ref br);
            int consumed = (br.Position + 7) >> 3;
            if (consumed >= size || data[consumed..size].IndexOfAnyExcept((byte)0) < 0) consumed = size;
            if (got) OutputAccessUnit(packet, at == 0);
            at += consumed;
        }
    }

    protected override void Drain()
    {
        if (_held is null) return;
        DrainHeld(false);
        OutputHeld(FFConst.NoPts);
    }

    /// <summary>A new AudioSpecificConfig arrived with a packet.</summary>
    private void ChangeConfig(byte[] data, Packet packet)
    {
        if (!Mpeg4AudioConfig.TryParse(data, true, out var m4)) throw SharpFFException.InvalidData("invalid AudioSpecificConfig");
        var next = new OutputConfiguration();
        var br = new BitReader(data);
        bool? changed = true;
        if (m4.ObjectType != AudioObjectType.Usac)
        {
            DecodeSpecificConfig(false, next, ref br, 0, true);
            changed = ConfigChanged(next);
        }
        else if (_heldDelay != 0) // validate before the held access unit is completed
            new AacDecoder(new() { CodecType = MediaType.Audio, CodecId = CodecId.Aac, ExtraData = data }, Options).Dispose();
        if (_heldDelay != 0 && changed == false && next.M4.Sbr < 0 && next.M4.ExtObjectType != AudioObjectType.Sbr) changed = AmbiguousConfigChanged(packet, data);
        if (changed is null)
        {
            _pendingConfig = data;
            return;
        }
        if (_heldDelay != 0 && changed.Value) DrainHeld(true);
        _oc.Status = ConfigStatus.None; // discard the previous configuration
        _pendingConfig = null;
        br = new BitReader(data);
        DecodeSpecificConfig(true, _oc, ref br, 0, true);
    }

    private bool ConfigChanged(OutputConfiguration next)
    {
        ref var m = ref _oc.M4;
        ref var c = ref next.M4;
        bool sbr = c.Sbr == 1 || c.ExtObjectType == AudioObjectType.Sbr && c.ExtSampleRate > 0;
        int ps = c.Ps < 0 && sbr && c.ObjectType == AudioObjectType.AacLc ? 1 : c.Ps;
        if (c.ObjectType != m.ObjectType || c.SampleRate != m.SampleRate || c.FrameLengthShort != m.FrameLengthShort || c.Sbr == 0 && m.Sbr == 1 ||
            sbr && c.ExtSampleRate != m.ExtSampleRate || ps >= 0 && ps != (m.Ps == 1 ? 1 : 0)) return true;
        return next.TagCount != 0 ? AacLayout.Changed(_oc.Tags, next.Tags, _codedOrder) : c.ChannelConfig != m.ChannelConfig;
    }

    /// <summary>Whether the incoming audio resolves an ambiguous configuration to another mode than that of the held access unit; null = not known yet.</summary>
    private bool? AmbiguousConfigChanged(Packet packet, byte[] data)
    {
        if (packet.Size == 0) return null;
        try
        {
            if (_probe is null) _probe = new(new() { CodecType = MediaType.Audio, CodecId = CodecId.Aac }, []);
            else _probe.ResetState();
            _probe._oc.Status = _probe._savedOc.Status = ConfigStatus.None;
            var br = new BitReader(data);
            _probe.DecodeSpecificConfig(true, _probe._oc, ref br, 0, true);
            br = new BitReader(packet.PaddedData, packet.Size);
            if (!_probe.DecodeFrame(ref br))
            {
                _probe = null;
                return null;
            }
            ref var next = ref _probe._oc.M4;
            ref var old = ref _oc.M4;
            return next.Sbr != 1 || next.ExtSampleRate != old.ExtSampleRate || (next.Ps == 1) != (old.Ps == 1);
        }
        catch (SharpFFException)
        {
            _probe = null;
            throw;
        }
    }

    // ---------------------------------------------------------------- output

    /// <summary>Copies the element outputs into a new frame, applying the dual mono selection.</summary>
    private Frame BuildFrame(int samples, int dmono)
    {
        var f = NewFrame();
        f.AllocAudio(SampleFormat.FltP, _oc.Layout, samples, Par.SampleRate);
        for (int ch = 0; ch < f.PlaneCount; ch++)
        {
            int source = dmono == 1 && ch < 2 ? 0 : dmono == 2 && ch < 2 ? 1 : ch;
            if (_outputs[source] is { } o) Bytes.Write(o.Output.AsSpan(0, samples), f.AudioData(ch));
            else f.AudioData(ch).Clear();
        }
        f.IsKey = _frameKey;
        return f;
    }

    /// <summary>
    /// SBR delays the output by 962 samples, or 481 when downsampled. Each access unit is held until the next one supplies its
    /// last samples, so that every frame keeps the timestamps, trimming and properties of its own packet.
    /// </summary>
    private void OutputAccessUnit(Packet packet, bool first)
    {
        bool start = !_started;
        _started = true;
        int fillSkip = _fillSkip;
        _fillSkip = 0;
        var f = BuildFrame(_frameSamples, _frameDmono);
        if (first) SetTiming(f, packet);
        else f.Duration = packet.Duration;

        if (_frameDelay == 0 && _held is null)
        {
            if (fillSkip != 0) SkipNextSamples(fillSkip);
            Output(f);
            return;
        }
        if (f.Pts == FFConst.NoPts) f.Pts = f.PktDts;
        if (_held is not null)
        {
            if (_heldDelay != 0) CompleteHeld(f, _frameDelay);
            OutputHeld(f.PktDts);
        }
        if (_frameDelay == 0)
        {
            if (fillSkip != 0) SkipNextSamples(fillSkip);
            Output(f);
            return;
        }
        (_held, _heldDelay, _heldDmono, _heldFillSkip, _heldTrim) = (f, _frameDelay, _frameDmono, fillSkip, PacketTrim);
        if (start) OutputStart(f);
    }

    private void OutputHeld(long dts)
    {
        var f = _held!;
        _held = null;
        if (_heldFillSkip != 0) SkipNextSamples(_heldFillSkip);
        _heldFillSkip = 0;
        f.PktDts = dts;
        f.BestEffortTimestamp = f.Pts != FFConst.NoPts ? f.Pts : dts;
        var current = PacketTrim;
        PacketTrim = _heldTrim;
        Output(f);
        PacketTrim = current;
    }

    /// <summary>Returns the samples before the first access unit as their own frame.</summary>
    private void OutputStart(Frame held)
    {
        bool skip = _heldFillSkip != 0;
        if (_heldTrim.Skip is { Length: >= 10 } trim)
        {
            uint padding = BinaryPrimitives.ReadUInt32LittleEndian(trim.AsSpan(4));
            skip |= BinaryPrimitives.ReadUInt32LittleEndian(trim) != 0 || padding != 0 && padding <= held.SampleCount;
        }
        if (skip && !SkipManual) return;
        var f = NewFrame();
        f.AllocAudio(SampleFormat.FltP, held.ChannelLayout, _heldDelay, held.SampleRate);
        (f.PacketPosition, f.PacketSize) = (held.PacketPosition, held.PacketSize);
        for (int ch = 0; ch < f.PlaneCount; ch++) held.AudioData(ch)[..f.AudioData(ch).Length].CopyTo(f.AudioData(ch));
        f.Flags = held.Flags;
        (f.Pts, f.PktDts) = (held.Pts, held.PktDts);
        if (PacketTimeBase.Num != 0)
        {
            f.Duration = MathUtil.RescaleQ(f.SampleCount, new(1, f.SampleRate), PacketTimeBase);
            if (f.Pts != FFConst.NoPts) f.Pts -= f.Duration;
        }
        f.BestEffortTimestamp = f.Pts;
        var current = PacketTrim;
        byte[]? side = null;
        if (skip)
        {
            side = new byte[10];
            BinaryPrimitives.WriteInt32LittleEndian(side, f.SampleCount);
            side[8] = 1; // convergence
        }
        PacketTrim = (side, current.Discard);
        Output(f);
        PacketTrim = current;
    }

    /// <summary>Completes the held access unit with the first samples of the next one, or with silence when none continues it.</summary>
    private void CompleteHeld(Frame? next, int nextDelay)
    {
        var held = _held!;
        int delay = _heldDelay * 4, keep = held.SampleCount * 4 - delay;
        bool continues = next is not null && nextDelay == _heldDelay && next.SampleCount >= _heldDelay && next.SampleRate == held.SampleRate &&
                         next.ChannelLayout == held.ChannelLayout;
        for (int ch = 0; ch < held.PlaneCount; ch++)
        {
            var d = held.AudioData(ch);
            d[delay..].CopyTo(d);
            if (continues) next!.AudioData(ch)[..delay].CopyTo(d[keep..]);
            else d[keep..].Clear();
        }
        _heldDelay = 0;
    }

    /// <summary>
    /// Completes the held access unit before the end of the stream or a configuration change: renders a silent core unit from the
    /// saved overlap and repeats the last SBR data, without consuming any real core overlap.
    /// </summary>
    private void DrainHeld(bool preserveSbr)
    {
        if (_heldDelay == 0 || _held is null) return;
        if (Par.ChannelLayout.Channels == 0)
        {
            CompleteHeld(null, _heldDelay);
            return;
        }
        bool short960 = _oc.M4.FrameLengthShort;
        Array.Clear(_buf);
        for (int type = 3; type >= 0; type--)
            for (int id = 0; id < AacCommon.MaxElementId; id++)
            {
                if (_che[type * AacCommon.MaxElementId + id] is not { } che) continue;
                var t = (ElementType)type;
                if (t != ElementType.Cce || che.Coupling.Point == CouplingPoint.AfterImdct)
                {
                    WindowOverlap(che.Ch0, short960);
                    if (t == ElementType.Cpe) WindowOverlap(che.Ch1, short960);
                    if (_oc.M4.Sbr > 0)
                    {
                        var sbr = preserveSbr ? che.Sbr.Clone() : che.Sbr;
                        sbr.Repeat(t, short960, _oc.M4.Ps == 1);
                        ApplySbr(sbr, che, t, short960);
                    }
                }
                if (type <= (int)ElementType.Cce) ApplyChannelCoupling(che, t, id, CouplingPoint.AfterImdct);
            }
        var f = BuildFrame(Math.Max(Par.FrameSize, _heldDelay), 0);
        CompleteHeld(f, _heldDelay);
        Recycle(f);
    }
}
