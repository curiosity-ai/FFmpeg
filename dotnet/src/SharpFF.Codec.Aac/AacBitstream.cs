// Port of the bitstream parsing of libavcodec/aac/aacdec.c (LGPL-2.1-or-later).
using System.Text;
using System.Text.RegularExpressions;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal sealed partial class AacDecoder
{
    private struct Pulse
    {
        public int Count;
        public Quad Pos, Amp;
        [System.Runtime.CompilerServices.InlineArray(4)]
        public struct Quad { private int _e; }
    }

    /// <summary>aac_decode_frame_int: true when the element outputs hold _frameSamples new samples.</summary>
    private bool DecodeFrame(ref BitReader br)
    {
        _frameDelay = _frameDmono = 0;
        _frameKey = true;
        if (_oc.M4.ObjectType is AudioObjectType.ErAacLc or AudioObjectType.ErAacLtp or AudioObjectType.ErAacLd or AudioObjectType.ErAacEld)
        {
            DecodeErrorResilient(ref br);
            return true;
        }
        try
        {
            if (_oc.M4.ObjectType != AudioObjectType.Usac && br.Peek(12) == 0xfff) ReadAdtsHeader(ref br);
            Par.Profile = (int)_oc.M4.ObjectType - 1;
            _tagsMapped = 0;
            return _oc.M4.ObjectType == AudioObjectType.Usac ? DecodeUsac(ref br) : DecodeRawDataBlock(ref br);
        }
        catch (SharpFFException)
        {
            PopConfig();
            throw;
        }
    }

    private void ReadAdtsHeader(ref BitReader br)
    {
        Span<byte> bytes = stackalloc byte[AdtsHeader.Size];
        foreach (ref byte b in bytes) b = (byte)br.Read(8);
        if (!AdtsHeader.TryParse(bytes, out var h)) throw SharpFFException.InvalidData("Error decoding AAC frame header.");
        if (h.FrameCount != 1 && !_warnedMultipleFrames)
        {
            _warnedMultipleFrames = true;
            Log.Warn("More than one AAC RDB per ADTS frame is not implemented.");
        }
        ref var m4 = ref _oc.M4;
        // A held SBR unit proves that synthesis has already started.
        bool resetSbr = _heldDelay == 0 && _oc.Status != ConfigStatus.Locked && _savedOc.Status != ConfigStatus.Locked ||
                        m4.SampleRate != h.SampleRate || m4.ObjectType != h.ObjectType;
        Span<LayoutTag> map = stackalloc LayoutTag[16];
        int tags = 0;
        if (h.ChannelConfig != 0)
        {
            tags = AacLayout.DefaultConfig(map, h.ChannelConfig, _strict);
            resetSbr |= h.ChannelConfig != _adtsChannelConfig && AacLayout.Changed(_oc.Tags, map[..tags], _codedOrder);
        }
        if (_heldDelay != 0 && resetSbr) DrainHeld(true);
        PushConfig();
        m4.ChannelConfig = h.ChannelConfig;
        if (h.ChannelConfig != 0) ConfigureOutput(map[..tags], (ConfigStatus)Math.Max((int)_oc.Status, (int)ConfigStatus.TrialFrame));
        else if (_dmono != 0 && _savedOc.Status == ConfigStatus.None)
            // Dual mono frames in Japanese DTV can have channel configuration 0 without specifying a PCE.
            ConfigureOutput([new(ElementType.Sce, 0, ChannelPosition.Front), new(ElementType.Sce, 1, ChannelPosition.Front)], ConfigStatus.TrialFrame);
        m4.SampleRate = h.SampleRate;
        m4.SamplingIndex = h.SamplingIndex;
        m4.ObjectType = h.ObjectType;
        m4.FrameLengthShort = false;
        _adtsChannelConfig = h.ChannelConfig;
        if (resetSbr) m4.Sbr = m4.Ps = -1;
        if (h.HasCrc) br.Skip(16);
        if (m4.SamplingIndex > 12) throw SharpFFException.InvalidData("invalid sampling rate index");
    }

    private void DecodeErrorResilient(ref BitReader br)
    {
        ref var m4 = ref _oc.M4;
        bool eld = m4.ObjectType == AudioObjectType.ErAacEld;
        int samples = m4.FrameLengthShort ? 960 : 1024, config = m4.ChannelConfig;
        if (eld || m4.ObjectType == AudioObjectType.ErAacLd) samples >>= 1;
        Par.Profile = (int)m4.ObjectType - 1;
        _tagsMapped = 0;
        if (config is < 0 or >= 13 or >= 8 and < 11) throw SharpFFException.InvalidData("Unknown ER channel configuration");
        for (int i = 0; i < AacTables.TagsPerConfig[config]; i++)
        {
            var tag = AacLayout.DefaultTag(config, i);
            var che = GetElement(tag.Type, tag.Id) ?? throw SharpFFException.InvalidData("channel element is not allocated");
            che.Present = true;
            if (!eld) br.Skip(4);
            if (tag.Type == ElementType.Cpe) ReadPair(ref br, che);
            else ReadChannelStream(ref br, che.Ch0, false);
        }
        SpectralToSamples(samples);
        if (Par.SampleRate <= 0) Par.SampleRate = m4.SampleRate;
        if (Par.SampleRate <= 0 || Par.ChannelLayout.Channels == 0) throw SharpFFException.InvalidData("Cannot output a frame without a valid sample rate");
        _frameSamples = samples;
        br.Skip(Math.Max(0, br.BitsLeft));
    }

    /// <summary>decode_frame_ga.</summary>
    private bool DecodeRawDataBlock(ref BitReader br)
    {
        Span<byte> presence = stackalloc byte[4 * AacCommon.MaxElementId];
        presence.Clear();
        ChannelElement? previous = null;
        var previousType = ElementType.End;
        int samples = 0, singles = 0, alignment = br.Position;
        bool audio = false, pce = false;
        ElementType type;
        while ((type = (ElementType)br.Read(3)) != ElementType.End)
        {
            int id = (int)br.Read(4);
            if (Par.ChannelLayout.Channels == 0 && type != ElementType.Pce) throw SharpFFException.InvalidData("no channel configuration");
            ChannelElement? che = null;
            if (type < ElementType.Dse)
            {
                if (presence[(int)type * AacCommon.MaxElementId + id]++ > 1) throw SharpFFException.InvalidData("duplicate channel element");
                che = GetElement(type, id) ?? throw SharpFFException.InvalidData($"channel element {type}.{id} is not allocated");
                samples = _oc.M4.FrameLengthShort ? 960 : 1024;
                che.Present = true;
            }
            switch (type)
            {
                case ElementType.Sce:
                    ReadChannelStream(ref br, che!.Ch0, false);
                    audio = true;
                    singles++;
                    break;
                case ElementType.Cpe:
                    ReadPair(ref br, che!);
                    audio = true;
                    break;
                case ElementType.Cce:
                    ReadCoupling(ref br, che!);
                    break;
                case ElementType.Lfe:
                    ReadChannelStream(ref br, che!.Ch0, false);
                    audio = true;
                    break;
                case ElementType.Dse:
                    bool align = br.ReadBit();
                    int count = (int)br.Read(8);
                    if (count == 255) count += (int)br.Read(8);
                    if (align) br.AlignToByte();
                    if (br.BitsLeft < 8 * count) throw Overread();
                    br.Skip(8 * count);
                    break;
                case ElementType.Pce:
                    Span<LayoutTag> map = new LayoutTag[AacCommon.MaxElementId];
                    bool pushed = PushConfig();
                    if (pce && !pushed) throw SharpFFException.InvalidData("invalid program config element");
                    map = map[..AacLayout.ReadProgramConfig(_oc.M4, map, ref br, alignment)];
                    if (pce)
                    {
                        Log.Error("Not evaluating a further program_config_element as this construct is dubious at best.");
                        PopConfig();
                        break;
                    }
                    if (AacLayout.Changed(_oc.Tags, map, _codedOrder))
                    {
                        if (_heldDelay != 0)
                        {
                            if (previous is not null) throw SharpFFException.InvalidData("channel layout change inside a frame");
                            DrainHeld(true);
                        }
                        _oc.M4.Sbr = _oc.M4.Ps = -1;
                    }
                    ConfigureOutput(map, ConfigStatus.TrialPce);
                    _oc.M4.ChannelConfig = 0;
                    pce = true;
                    break;
                case ElementType.Fil:
                    if (id == 15) id += (int)br.Read(8) - 1;
                    if (br.BitsLeft < 8 * id) throw Overread();
                    while (id > 0) id -= ReadExtension(ref br, id, previous, previousType);
                    break;
            }
            if (type < ElementType.Dse) (previous, previousType) = (che, type);
            if (br.BitsLeft < 3) throw Overread();
        }
        if (Par.ChannelLayout.Channels == 0) return false;

        ref var m4 = ref _oc.M4;
        int multiplier = m4.Sbr == 1 && m4.ExtSampleRate > m4.SampleRate ? 1 : 0;
        samples <<= multiplier;
        SpectralToSamples(samples);
        if (_oc.Status != ConfigStatus.None && audio)
        {
            Par.SampleRate = m4.SampleRate << multiplier;
            Par.FrameSize = samples;
            Par.SeekPreroll = Math.Max(Par.SeekPreroll, SeekPreroll()); // implicit SBR is only known once found in a frame
            _oc.Status = ConfigStatus.Locked;
        }
        if (samples != 0 && Par.SampleRate <= 0) throw SharpFFException.InvalidData("Cannot output a frame without a valid sample rate");
        _frameSamples = samples;
        if (singles == 2 && _oc.Layout == ChannelLayout.Stereo) _frameDmono = _dmono;
        if (m4.Sbr == 1) _frameDelay = multiplier != 0 ? 962 : 481;
        return samples != 0;
    }

    // ---------------------------------------------------------------- side information

    private void ReadPrediction(IndividualChannelStream ics, ref BitReader br)
    {
        if (br.ReadBit())
        {
            ics.PredictorResetGroup = (int)br.Read(5);
            if (ics.PredictorResetGroup is 0 or > 30)
            {
                ics.MaxSfb = 0;
                throw SharpFFException.InvalidData("Invalid Predictor Reset Group.");
            }
        }
        int n = Math.Min(ics.MaxSfb, AacTables.PredSfbMax[_oc.M4.SamplingIndex]);
        for (int sfb = 0; sfb < n; sfb++) ics.PredictionUsed[sfb] = br.ReadBit();
    }

    private static void ReadLtp(LongTermPrediction ltp, ref BitReader br, int maxSfb)
    {
        ltp.Lag = (int)br.Read(11);
        ltp.Coef = AacTables.LtpCoef[(int)br.Read(3)];
        for (int sfb = 0; sfb < Math.Min(maxSfb, AacCommon.MaxLtpLongSfb); sfb++) ltp.Used[sfb] = br.ReadBit();
    }

    /// <summary>decode_ics_info; reference: table 4.6.</summary>
    private void ReadIcsInfo(IndividualChannelStream ics, ref BitReader br)
    {
        ref var m4 = ref _oc.M4;
        var aot = m4.ObjectType;
        int index = m4.SamplingIndex;
        if (aot != AudioObjectType.ErAacEld)
        {
            if (br.ReadBit())
            {
                if ((Detect & ErrorDetection.Bitstream) != 0) throw SharpFFException.InvalidData("Reserved bit set.");
                Log.Error("Reserved bit set.");
            }
            ics.PreviousSequence = ics.Sequence;
            ics.Sequence = (WindowSequence)br.Read(2);
            if (aot == AudioObjectType.ErAacLd && ics.Sequence != WindowSequence.OnlyLong)
            {
                ics.Sequence = WindowSequence.OnlyLong;
                throw SharpFFException.InvalidData("AAC LD is only defined for ONLY_LONG_SEQUENCE");
            }
            ics.PreviousKbd = ics.Kbd;
            ics.Kbd = br.ReadBit();
        }
        ics.GroupCount = 1;
        ics.GroupLength[0] = 1;
        if (ics.Sequence == WindowSequence.EightShort)
        {
            ics.MaxSfb = (int)br.Read(4);
            for (int i = 0; i < 7; i++)
            {
                if (br.ReadBit()) ics.GroupLength[ics.GroupCount - 1]++;
                else ics.GroupLength[ics.GroupCount++] = 1;
            }
            ics.WindowCount = 8;
            ics.SwbOffset = m4.FrameLengthShort ? AacTables.SwbOffset120[index] : AacTables.SwbOffset128[index];
            ics.SwbCount = AacTables.NumSwb128[index];
            ics.TnsMaxBands = AacTables.TnsMaxBands128[index];
            ics.PredictorPresent = false;
        }
        else
        {
            ics.MaxSfb = (int)br.Read(6);
            ics.WindowCount = 1;
            if (aot is AudioObjectType.ErAacLd or AudioObjectType.ErAacEld)
            {
                ics.SwbOffset = m4.FrameLengthShort ? AacTables.SwbOffset480[index] : AacTables.SwbOffset512[index];
                ics.SwbCount = m4.FrameLengthShort ? AacTables.NumSwb480[index] : AacTables.NumSwb512[index];
                ics.TnsMaxBands = m4.FrameLengthShort ? AacTables.TnsMaxBands480[index] : AacTables.TnsMaxBands512[index];
                if (ics.SwbCount == 0) throw Fail(ics, "Unsupported sample rate index for LD/ELD");
            }
            else
            {
                ics.SwbOffset = m4.FrameLengthShort ? AacTables.SwbOffset960[index] : AacTables.SwbOffset1024[index];
                ics.SwbCount = m4.FrameLengthShort ? AacTables.NumSwb960[index] : AacTables.NumSwb1024[index];
                ics.TnsMaxBands = AacTables.TnsMaxBands1024[index];
            }
            if (aot != AudioObjectType.ErAacEld)
            {
                ics.PredictorPresent = br.ReadBit();
                ics.PredictorResetGroup = 0;
            }
            if (ics.PredictorPresent)
            {
                if (aot == AudioObjectType.AacMain) ReadPrediction(ics, ref br);
                else if (aot is AudioObjectType.AacLc or AudioObjectType.ErAacLc) throw Fail(ics, "Prediction is not allowed in AAC-LC.");
                else if (aot == AudioObjectType.ErAacLd) throw Fail(ics, "LTP in ER AAC LD not yet implemented.");
                else if (ics.Ltp.Present = br.ReadBit()) ReadLtp(ics.Ltp, ref br, ics.MaxSfb);
            }
        }
        if (ics.MaxSfb > ics.SwbCount) throw Fail(ics, "Number of scalefactor bands in group exceeds limit");

        static SharpFFException Fail(IndividualChannelStream ics, string message)
        {
            ics.MaxSfb = 0;
            return SharpFFException.InvalidData(message);
        }
    }

    /// <summary>decode_band_types; reference: table 4.46.</summary>
    private static void ReadBandTypes(SingleChannelElement sce, ref BitReader br)
    {
        var ics = sce.Ics;
        int bits = ics.Sequence == WindowSequence.EightShort ? 3 : 5, escape = (1 << bits) - 1, maxSfb = ics.MaxSfb;
        var types = sce.BandTypes.AsSpan(0, ics.GroupCount * maxSfb);
        for (int g = 0; g < ics.GroupCount; g++)
        {
            for (int k = 0; k < maxSfb;)
            {
                int end = k, increment;
                byte type = (byte)br.Read(4);
                if (type == BandType.Reserved) throw SharpFFException.InvalidData("invalid band type");
                do
                {
                    end += increment = (int)br.Read(bits);
                    if (br.BitsLeft < 0) throw Overread();
                    if (end > maxSfb) throw SharpFFException.InvalidData("Number of bands exceeds limit");
                }
                while (increment == escape);
                types[k..end].Fill(type);
                k = end;
            }
            types = types[maxSfb..];
        }
    }

    /// <summary>decode_scalefactors and dequant_scalefactors; reference: table 4.47.</summary>
    private static void ReadScalefactors(SingleChannelElement sce, ref BitReader reader, int globalGain)
    {
        var ics = sce.Ics;
        int count = ics.GroupCount * ics.MaxSfb, gain = globalGain, noise = globalGain - 90, intensity = 0;
        var types = sce.BandTypes.AsSpan(0, count);
        var sfo = sce.ScalefactorOffsets.AsSpan(0, count);
        var sf = sce.Scalefactors.AsSpan(0, count);
        ReadOnlySpan<float> pow = AacCommon.Pow2Sf;
        var vlc = AacCommon.ScalefactorVlc;
        bool firstNoise = true;
        var br = reader;
        for (int i = 0; i < types.Length; i++)
        {
            switch (types[i])
            {
                case BandType.Zero:
                    sfo[i] = 0;
                    sf[i] = 0;
                    break;
                case BandType.Intensity or BandType.Intensity2:
                    intensity += br.ReadVlc(vlc) - 60;
                    sfo[i] = Math.Clamp(intensity, -155, 100) - 100;
                    sf[i] = pow[-sfo[i] - 100 + AacCommon.Pow2SfZero];
                    break;
                case BandType.Noise:
                    if (firstNoise) noise += (int)br.Read(9) - 256;
                    else noise += br.ReadVlc(vlc) - 60;
                    firstNoise = false;
                    sfo[i] = Math.Clamp(noise, -100, 155);
                    sf[i] = -pow[sfo[i] + AacCommon.Pow2SfZero];
                    break;
                default:
                    gain += br.ReadVlc(vlc) - 60;
                    if ((uint)gain > 255) throw SharpFFException.InvalidData("Scalefactor out of range.");
                    sfo[i] = gain - 100;
                    sf[i] = -pow[gain - 100 + AacCommon.Pow2SfZero];
                    break;
            }
        }
        reader = br;
    }

    private static Pulse ReadPulses(IndividualChannelStream ics, ref BitReader br)
    {
        Pulse p = default;
        p.Count = (int)br.Read(2) + 1;
        int swb = (int)br.Read(6), end = ics.SwbOffset[ics.SwbCount], pos = 0;
        if (swb >= ics.SwbCount) throw SharpFFException.InvalidData("Pulse data corrupt or invalid.");
        pos = ics.SwbOffset[swb];
        for (int i = 0; i < p.Count; i++)
        {
            pos += (int)br.Read(5);
            if (pos >= end) throw SharpFFException.InvalidData("Pulse data corrupt or invalid.");
            p.Pos[i] = pos;
            p.Amp[i] = (int)br.Read(4);
        }
        return p;
    }

    /// <summary>ff_aac_decode_tns; reference: table 4.48.</summary>
    private void ReadTns(TemporalNoiseShaping tns, IndividualChannelStream ics, ref BitReader br)
    {
        int is8 = ics.Sequence == WindowSequence.EightShort ? 1 : 0;
        bool usac = _oc.M4.ObjectType == AudioObjectType.Usac;
        int maxOrder = usac ? 15 : is8 != 0 ? 7 : _oc.M4.ObjectType == AudioObjectType.AacMain ? 20 : 12;
        for (int w = 0; w < ics.WindowCount; w++)
        {
            int filters = tns.FilterCount[w] = (int)br.Read(2 - is8);
            if (filters == 0) continue;
            int res = br.ReadBit1();
            for (int f = w * 4; f < w * 4 + filters; f++)
            {
                tns.Length[f] = (int)br.Read(6 - 2 * is8);
                int order = tns.Order[f] = (int)br.Read(usac ? 4 - is8 : 5 - 2 * is8);
                if (order > maxOrder)
                {
                    tns.Order[f] = 0;
                    throw SharpFFException.InvalidData("TNS filter order is greater than maximum.");
                }
                if (order == 0) continue;
                tns.Backward[f] = br.ReadBit();
                int compress = br.ReadBit1(), len = res + 3 - compress;
                var map = AacTables.TnsMap[2 * compress + res];
                foreach (ref float c in tns.Coef.AsSpan(f * AacCommon.TnsMaxOrder, order)) c = map[br.Read(len)];
            }
        }
    }

    private static void SkipGainControl(IndividualChannelStream ics, ref BitReader br)
    {
        ReadOnlySpan<byte> modes = [1, 0, 5, 2, 1, 2, 8, 0, 2, 2, 1, 5]; // windows, test, location size
        var mode = modes.Slice((int)ics.Sequence * 3, 3);
        int bands = (int)br.Read(2);
        for (int b = 0; b < bands; b++)
            for (int w = 0; w < mode[0]; w++)
            {
                int n = (int)br.Read(3);
                br.Skip(n * (4 + (w == 0 && mode[1] != 0 ? 4 : mode[2])));
            }
    }

    /// <summary>ff_aac_decode_ics: an individual_channel_stream; reference: table 4.44.</summary>
    private void ReadChannelStream(ref BitReader br, SingleChannelElement sce, bool commonWindow)
    {
        var tns = sce.Tns;
        var ics = sce.Ics;
        var aot = _oc.M4.ObjectType;
        bool eld = aot == AudioObjectType.ErAacEld, er = eld || aot is AudioObjectType.ErAacLc or AudioObjectType.ErAacLtp or AudioObjectType.ErAacLd;
        try
        {
            int globalGain = (int)br.Read(8);
            if (!commonWindow) ReadIcsInfo(ics, ref br);
            ReadBandTypes(sce, ref br);
            ReadScalefactors(sce, ref br, globalGain);
            Pulse pulse = default;
            if (!eld && br.ReadBit())
            {
                if (ics.Sequence == WindowSequence.EightShort) throw SharpFFException.InvalidData("Pulse tool not allowed in eight short sequence.");
                pulse = ReadPulses(ics, ref br);
            }
            tns.Present = br.ReadBit();
            if (tns.Present && !er) ReadTns(tns, ics, ref br);
            if (!eld && br.ReadBit())
            {
                SkipGainControl(ics, ref br);
                if (!_warnedGainControl) Log.Warn("Gain control is not implemented.");
                _warnedGainControl = true;
            }
            if (tns.Present && er) ReadTns(tns, ics, ref br);
            ReadSpectrum(ref br, sce);
            if (pulse.Count != 0) ApplyPulses(sce, pulse);
            if (aot == AudioObjectType.AacMain && !commonWindow) ApplyPrediction(sce);
        }
        catch (SharpFFException)
        {
            Array.Clear(sce.ScalefactorOffsets);
            tns.Present = false;
            throw;
        }
    }

    /// <summary>decode_cpe; reference: table 4.4.</summary>
    private void ReadPair(ref BitReader br, ChannelElement cpe)
    {
        SingleChannelElement ch0 = cpe.Ch0, ch1 = cpe.Ch1;
        bool main = _oc.M4.ObjectType == AudioObjectType.AacMain;
        bool common = _oc.M4.ObjectType == AudioObjectType.ErAacEld || br.ReadBit();
        int ms = 0;
        if (common)
        {
            ReadIcsInfo(ch0.Ics, ref br);
            bool kbd = ch1.Ics.Kbd;
            ch1.Ics.CopyFrom(ch0.Ics);
            ch1.Ics.PreviousKbd = kbd;
            if (ch1.Ics.PredictorPresent && !main && (ch1.Ics.Ltp.Present = br.ReadBit())) ReadLtp(ch1.Ics.Ltp, ref br, ch1.Ics.MaxSfb);
            ms = (int)br.Read(2);
            if (ms == 3) throw SharpFFException.InvalidData("ms_present = 3 is reserved.");
            if (ms != 0)
            {
                var mask = cpe.MsMask.AsSpan(0, ch0.Ics.GroupCount * ch0.Ics.MaxSfb);
                cpe.MaxSfbStereo = ch0.Ics.MaxSfb;
                if (ms == 2) mask.Fill(true);
                else foreach (ref bool m in mask) m = br.ReadBit();
            }
        }
        ReadChannelStream(ref br, ch0, common);
        ReadChannelStream(ref br, ch1, common);
        if (common)
        {
            if (ms != 0) ApplyMidSide(cpe);
            if (main)
            {
                ApplyPrediction(ch0);
                ApplyPrediction(ch1);
            }
        }
        ApplyIntensity(cpe, ms != 0);
    }

    /// <summary>decode_cce; reference: table 4.8.</summary>
    private void ReadCoupling(ref BitReader br, ChannelElement che)
    {
        var coup = che.Coupling;
        var sce = che.Ch0;
        int point = 2 * br.ReadBit1(), gains = 0;
        coup.CoupledCount = (int)br.Read(3);
        for (int c = 0; c <= coup.CoupledCount; c++)
        {
            gains++;
            coup.Type[c] = br.ReadBit() ? ElementType.Cpe : ElementType.Sce;
            coup.IdSelect[c] = (int)br.Read(4);
            coup.ChannelSelect[c] = 2;
            if (coup.Type[c] == ElementType.Cpe && (coup.ChannelSelect[c] = (int)br.Read(2)) == 3) gains++;
        }
        if (br.ReadBit() || point >> 1 != 0) point++;
        coup.Point = (CouplingPoint)point;
        bool sign = br.ReadBit();
        ReadOnlySpan<float> scales = [1.09050773266525765921f, 1.18920711500272106672f, 1.41421356237309504880f, 2];
        float scale = scales[(int)br.Read(2)];
        ReadChannelStream(ref br, sce, false);

        int bands = sce.Ics.GroupCount * sce.Ics.MaxSfb;
        for (int c = 0; c < gains; c++)
        {
            bool common = true;
            int gain = 0;
            float cache = 1;
            if (c != 0)
            {
                common = coup.Point == CouplingPoint.AfterImdct || br.ReadBit();
                gain = common ? br.ReadVlc(AacCommon.ScalefactorVlc) - 60 : 0;
                cache = MathF.Pow(scale, -gain);
            }
            var output = coup.Gain.AsSpan(c * 120, 120);
            if (coup.Point == CouplingPoint.AfterImdct)
            {
                output[0] = cache;
                continue;
            }
            for (int i = 0; i < bands; i++)
            {
                if (sce.BandTypes[i] == BandType.Zero) continue;
                if (!common)
                {
                    int t = br.ReadVlc(AacCommon.ScalefactorVlc) - 60;
                    if (t != 0)
                    {
                        int s = 1;
                        t = gain += t;
                        if (sign)
                        {
                            s -= 2 * (t & 1);
                            t >>= 1;
                        }
                        cache = MathF.Pow(scale, -t) * s;
                    }
                }
                output[i] = cache;
            }
        }
    }

    // ---------------------------------------------------------------- fill elements

    /// <summary>decode_extension_payload; returns the number of bytes consumed.</summary>
    private int ReadExtension(ref BitReader br, int count, ChannelElement? che, ElementType type)
    {
        uint extension = br.Read(4);
        ref var m4 = ref _oc.M4;
        switch (extension)
        {
            case 0xd or 0xe: // SBR data
                if (che is null)
                {
                    Log.Error("SBR was found before the first channel element.");
                    return count;
                }
                if (m4.Sbr == 0 || m4.Sbr == -1 && _oc.Status == ConfigStatus.Locked)
                {
                    Log.Error(m4.Sbr == 0 ? "SBR signaled to be not-present but was found in the bitstream."
                                          : "Implicit SBR was found with a first occurrence after the first frame.");
                    br.Skip(8 * count - 4);
                    return count;
                }
                if (m4.Ps == -1 && _oc.Status < ConfigStatus.Locked && Par.ChannelLayout.Channels == 1)
                {
                    m4.Sbr = m4.Ps = 1;
                    Par.Profile = 28;
                    ConfigureOutput(_oc.Tags, _oc.Status);
                }
                else
                {
                    m4.Sbr = 1;
                    Par.Profile = 4;
                }
                ReadSbr(ref br, che, extension == 0xe, count, type);
                return count;
            case 0xb:
                return SkipDynamicRange(ref br);
            case 0:
                ReadFill(ref br, 8 * count - 4);
                return count;
            default:
                br.Skip(8 * count - 4);
                return count;
        }
    }

    /// <summary>decode_dynamic_range; the values are not used. Returns the number of bytes consumed.</summary>
    private static int SkipDynamicRange(ref BitReader br)
    {
        int n = 1, bands = 1;
        if (br.ReadBit())
        {   // pce_tag_present
            br.Skip(8);
            n++;
        }
        if (br.ReadBit())
        {   // excluded_chns_present
            int excluded = 0;
            do
            {
                br.Skip(7);
                excluded += 7;
            }
            while (excluded < AacCommon.MaxChannels - 7 && br.ReadBit());
            n += excluded / 7;
        }
        if (br.ReadBit())
        {   // drc_bands_present
            bands += (int)br.Read(4);
            br.Skip(4 + 8 * bands);
            n += 1 + bands;
        }
        if (br.ReadBit())
        {   // prog_ref_level_present
            br.Skip(8);
            n++;
        }
        br.Skip(8 * bands);
        return n + bands;
    }

    [GeneratedRegex(@"^libfaac[ \t-\r]*[+-]?[0-9]+\.[ \t-\r]*[+-]?[0-9]+")]
    private static partial Regex FaacVersion();

    /// <summary>decode_fill: libfaac writes its version, and needs 1024 samples skipped.</summary>
    private void ReadFill(ref BitReader br, int bits)
    {
        if (bits >= 13 + 7 * 8)
        {
            br.Skip(13);
            bits -= 13;
            if (br.Peek(32) == 0x6C696266) // "libf"
            {
                Span<byte> text = stackalloc byte[255];
                int i = 0;
                for (; i < text.Length && bits >= 8; i++, bits -= 8) text[i] = (byte)br.Read(8);
                int zero = text[..i].IndexOf((byte)0);
                if (FaacVersion().IsMatch(Encoding.Latin1.GetString(text[..(zero < 0 ? i : zero)]))) _fillSkip = 1024;
            }
        }
        br.Skip(bits);
    }
}
