// Port of openh264 codec/encoder/core/inc/param_svc.h, codec/encoder/core/src/{encoder_ext,svc_enc_slice_segment,au_set}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using SharpFF.Util;

namespace SharpFF.Codec.OpenH264;

/// <summary>How a picture is divided: not at all, into a number of slices or by their size in bytes.</summary>
internal enum SliceMode
{
    Single, Fixed, Size,
}

/// <summary>What the caller asks for, before it is checked.</summary>
internal sealed record Parameters
{
    public required int Width, Height;
    public required float FrameRate;
    public required int Bitrate;
    /// <summary>0: no limit.</summary>
    public int MaxBitrate;
    public RateMode RateMode;
    public int MinQp, MaxQp = 51;
    public bool SkipFrames;
    /// <summary>Distance of IDR pictures, 0: only where a scene changes.</summary>
    public uint IntraPeriod;
    public bool LoopFilter = true;
    public bool Cabac;
    /// <summary>66, 77 or 100.</summary>
    public int Profile = 66;
    public SliceMode SliceMode;
    public int Slices, MaxNalSize;

    /// <summary>aspect_ratio_idc, 0: not written, 255: <see cref="AspectWidth"/> and <see cref="AspectHeight"/>.</summary>
    public int AspectRatio;
    public int AspectWidth, AspectHeight;
    public bool FullRange, HasColour;
    public int Primaries = 2, Transfer = 2, Matrix = 2;
}

/// <summary>The parameters as the encoder uses them.</summary>
internal sealed class Settings
{
    private const int MaxSlices = 35, MinMbsPerSlice = 48, MaxMbs = 36864;
    /// <summary>Of the bitrates in the level table, for the maximum bitrate and for the choice of the level.</summary>
    private const int BitrateFactor = 1200;

    public readonly Parameters Parameters;
    public readonly int MbWidth, MbHeight;
    public readonly RateMode RateMode;
    public readonly float FrameRate;
    public readonly int Bitrate, MaxBitrate;
    public readonly int MinQp, MaxQp;
    public readonly bool SkipFrames;
    /// <summary>level_idc and constraint_set3_flag, which makes level 1.1 level 1b.</summary>
    public readonly int Level;
    public readonly bool Constraint3;
    public readonly SliceMode SliceMode;
    /// <summary>Macroblocks of each slice, unless they are divided by size.</summary>
    public readonly int[] SliceMbs;
    /// <summary>Bytes of a slice.</summary>
    public readonly int MaxSliceSize;

    /// <summary>Motion vectors reach this many pixels: 64, but the limit of levels 1 and 1b is a quarter pixel below that.</summary>
    public int MvRange => Level < 11 ? 63 : 64;

    /// <exception cref="SharpFFException">The library would refuse the parameters.</exception>
    public Settings(Parameters p)
    {
        Parameters = p;
        MbWidth = (p.Width + 15) >> 4;
        MbHeight = (p.Height + 15) >> 4;
        int mbs = MbWidth * MbHeight;
        if (p.Width <= 0 || p.Height <= 0 || (long)MbWidth * MbHeight > MaxMbs) throw Failed($"invalid size {p.Width}x{p.Height}, at most {MaxMbs} macroblocks are possible");
        FrameRate = Math.Clamp(p.FrameRate, 1f, 60f);
        RateMode = p.RateMode;
        SkipFrames = p.SkipFrames;

        SliceMode = MbWidth == 1 && MbHeight == 1 ? SliceMode.Single : p.SliceMode;
        SliceMbs = [mbs];
        if (SliceMode == SliceMode.Fixed)
        {
            SliceMbs = Divide(Math.Min(p.Slices, MaxSlices)) ?? [mbs];
            if (SliceMbs.Length == 1) SliceMode = SliceMode.Single;
        }
        else if (SliceMode == SliceMode.Size)
        {
            // Two reserves for headers, from the limit of NAL units and from that of slices.
            if (p.MaxNalSize < 420) throw Failed($"-max_nal_size {p.MaxNalSize} is too small, at least 420 is needed");
            MaxSliceSize = p.MaxNalSize - 40;
        }

        (MinQp, MaxQp) = (p.MinQp, p.MaxQp);
        Bitrate = p.Bitrate;
        MaxBitrate = p.MaxBitrate;
        if (RateMode != RateMode.Off)
        {
            if (Bitrate <= 0 || Bitrate < FrameRate) throw Failed($"invalid bitrate {Bitrate} at {FrameRate} frames per second");
            int limit = Tables.LevelLimits[^5] * BitrateFactor;
            if (MaxBitrate == 0 || MaxBitrate > limit) MaxBitrate = limit;
            if (MaxBitrate < Bitrate) throw Failed($"the maximum bitrate {MaxBitrate} should be larger than the bitrate {Bitrate}");
            if (MinQp <= 0 || MaxQp <= 0) (MinQp, MaxQp) = (12, 42);
            MinQp = Math.Clamp(MinQp, 12, 51);
            MaxQp = Math.Clamp(MaxQp, MinQp, 51);
        }

        Level = FindLevel(mbs);
        if (Level == 9 && p.Profile != 100)
        {
            Level = 11;
            Constraint3 = true;
        }
    }

    private static SharpFFException Failed(string reason) => new(ErrorCode.Unknown, "Initialize failed: " + reason);

    private int FindLevel(int mbs)
    {
        const int fields = 10;
        var table = Tables.LevelLimits;
        for (; table.Length > 0; table = table[fields..])
        {
            int size = table[2] << 3;
            if ((uint)table[1] >= (uint)(mbs * FrameRate) && table[2] >= mbs && size >= MbWidth * MbWidth && size >= MbHeight * MbHeight
                && table[3] >= mbs && (Bitrate == 0 || table[4] * BitrateFactor >= Bitrate))
            {
                return table[0];
            }
        }
        return 51;
    }

    /// <summary>Macroblocks of <paramref name="count"/> slices; null when the picture is too small for more than one.</summary>
    private int[]? Divide(int count)
    {
        int mbs = MbWidth * MbHeight;
        if (count <= 1 || mbs <= MinMbsPerSlice) return null;
        if (RateMode == RateMode.Off)
        {
            var equal = new int[count];
            equal.AsSpan().Fill(mbs / count);
            equal[^1] = mbs - mbs / count * (count - 1);
            return equal;
        }

        // Slices end where groups of macroblocks (GOMs) of the rate control do.
        int gom = MbWidth * (MbWidth <= 30 ? 2 : 4);
        while (count >= 2 && mbs < gom * count)
        {
            count--;
            count -= count & 1;
        }
        var result = count > 1 ? DivideGoms(count, gom, mbs) : null;
        return result ?? throw Failed($"{Parameters.Slices} slices are not possible for this size with rate control, use a single one");
    }

    private static int[]? DivideGoms(int count, int gom, int left)
    {
        const int percent = 100;
        int each = (percent * (left / count) + gom * percent / 2) / (gom * percent) * gom;
        var result = new int[count];
        for (int i = 0; i < count - 1; i++)
        {
            int max = left - (count - i - 1) * gom;
            int n = each < gom ? gom : each > max ? max / gom * gom : each;
            left -= n;
            if (n <= 0 || left <= 0) return null;
            result[i] = n;
        }
        result[^1] = left;
        return left < gom ? null : result;
    }
}
