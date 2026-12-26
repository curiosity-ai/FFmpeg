// Port of the data structures of libavcodec/aac/aacdec.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

/// <summary>LongTermPrediction.</summary>
internal sealed class LongTermPrediction
{
    public bool Present;
    public int Lag;
    public float Coef;
    public readonly bool[] Used = new bool[AacCommon.MaxLtpLongSfb];
}

/// <summary>IndividualChannelStream.</summary>
internal sealed class IndividualChannelStream
{
    /// <summary>Number of scalefactor bands per group.</summary>
    public int MaxSfb;
    /// <summary>Current and previous window sequence.</summary>
    public WindowSequence Sequence, PreviousSequence;
    /// <summary>Current and previous window shape: Kaiser-Bessel derived instead of sine.</summary>
    public bool Kbd, PreviousKbd;
    public int GroupCount;
    public readonly byte[] GroupLength = new byte[8];
    public readonly LongTermPrediction Ltp = new();
    public ushort[] SwbOffset = [];
    public int SwbCount, WindowCount, TnsMaxBands;
    public bool PredictorPresent, PredictorInitialized;
    public int PredictorResetGroup;
    public readonly bool[] PredictionUsed = new bool[41];

    public void CopyFrom(IndividualChannelStream s)
    {
        (MaxSfb, Sequence, PreviousSequence, Kbd, PreviousKbd, GroupCount) = (s.MaxSfb, s.Sequence, s.PreviousSequence, s.Kbd, s.PreviousKbd, s.GroupCount);
        s.GroupLength.CopyTo(GroupLength);
        (Ltp.Present, Ltp.Lag, Ltp.Coef) = (s.Ltp.Present, s.Ltp.Lag, s.Ltp.Coef);
        s.Ltp.Used.CopyTo(Ltp.Used);
        (SwbOffset, SwbCount, WindowCount, TnsMaxBands) = (s.SwbOffset, s.SwbCount, s.WindowCount, s.TnsMaxBands);
        (PredictorPresent, PredictorInitialized, PredictorResetGroup) = (s.PredictorPresent, s.PredictorInitialized, s.PredictorResetGroup);
        s.PredictionUsed.CopyTo(PredictionUsed);
    }
}

/// <summary>TemporalNoiseShaping, indexed [window * 4 + filter].</summary>
internal sealed class TemporalNoiseShaping
{
    public bool Present;
    public readonly int[] FilterCount = new int[8], Length = new int[32], Order = new int[32];
    public readonly bool[] Backward = new bool[32];
    public readonly float[] Coef = new float[32 * AacCommon.TnsMaxOrder];
}

internal enum CouplingPoint { BeforeTns, BetweenTnsAndImdct, AfterImdct = 3 }

/// <summary>ChannelCoupling.</summary>
internal sealed class ChannelCoupling
{
    public CouplingPoint Point;
    /// <summary>Number of target elements minus one.</summary>
    public int CoupledCount;
    public readonly ElementType[] Type = new ElementType[8];
    public readonly int[] IdSelect = new int[8], ChannelSelect = new int[8];
    public readonly float[] Gain = new float[16 * 120];
}

/// <summary>PredictorState of AAC Main.</summary>
internal struct PredictorState { public float Cor0, Cor1, Var0, Var1, R0, R1; }

/// <summary>SingleChannelElement.</summary>
internal sealed class SingleChannelElement
{
    public readonly IndividualChannelStream Ics = new();
    public readonly TemporalNoiseShaping Tns = new();
    public readonly byte[] BandTypes = new byte[128];
    public readonly int[] ScalefactorOffsets = new int[128];
    public readonly float[] Scalefactors = new float[128];
    public readonly float[] Coeffs = new float[1024], Saved = new float[1536], Output = new float[2048];
    public float[]? LtpState;
    public PredictorState[]? Predictors;
    public UsacChannel? Usac;
}

/// <summary>ChannelElement: a SCE, CPE, CCE or LFE.</summary>
internal sealed class ChannelElement(ElementType type)
{
    public bool Present;
    public int MaxSfbStereo;
    public readonly bool[] MsMask = new bool[128];
    public readonly SingleChannelElement Ch0 = new(), Ch1 = new();
    public readonly ChannelCoupling Coupling = new();
    public UsacStereo? UsacStereo;
    public SbrContext Sbr => _sbr ??= new(type);
    private SbrContext? _sbr;
    public void ResetSbr() => _sbr?.Reset();
}

/// <summary>enum OCStatus.</summary>
internal enum ConfigStatus { None, TrialPce, TrialFrame, GlobalHeader, Locked }

internal enum ChannelPosition : byte { Off, Front, Side, Back, Lfe, Coupling }

/// <summary>One entry of a layout map: element type, element id and position.</summary>
internal record struct LayoutTag(ElementType Type, byte Id, ChannelPosition Position);

/// <summary>OutputConfiguration.</summary>
internal sealed class OutputConfiguration
{
    public Mpeg4AudioConfig M4;
    public readonly LayoutTag[] Map = new LayoutTag[AacCommon.MaxElementId * 4];
    public int TagCount;
    public ChannelLayout Layout;
    public ConfigStatus Status;
    public UsacConfig? Usac;
    public ReadOnlySpan<LayoutTag> Tags => Map.AsSpan(0, TagCount);

    public void CopyFrom(OutputConfiguration s)
    {
        (M4, TagCount, Layout, Status, Usac) = (s.M4, s.TagCount, s.Layout, s.Status, s.Usac);
        s.Map.CopyTo(Map, 0);
    }
}
