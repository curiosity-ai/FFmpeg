// Port of LAME libmp3lame/reservoir.c and getframebits in bitstream.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor,
// 1999-2002 Takehiro Tominaga).
namespace SharpFF.Codec.Lame;

/// <summary>Bits that a frame leaves for the next ones, and the size of the frame. All sizes in bits.</summary>
internal sealed class LameReservoir(LameConfig cfg)
{
    /// <summary>Bits left over by earlier frames and the most that may be left over by the current one.</summary>
    public int Size, Max;
    public int BitRateIndex = cfg.BitRateIndex;
    public bool Padding;
    /// <summary>Bytes before its header where the data of the frame begin.</summary>
    public int MainDataBegin;
    /// <summary>Bits to waste at the end of the previous frame and of this one.</summary>
    public int DrainPrevious, Drain;

    public int FrameBits => 8 * ((cfg.Version + 1) * 72000 * LameTables.BitRate(cfg.Version, BitRateIndex) / cfg.SampleRate + (Padding ? 1 : 0));

    /// <summary>Bits for the frame at the current bit rate; <paramref name="mean"/>: those of its own per granule.</summary>
    public int BeginFrame(out int mean)
    {
        int frame = FrameBits;
        mean = (frame - cfg.SideInfoLength * 8) / cfg.Granules;
        // main_data_begin has 9 bits in MPEG-1 and 8 in MPEG-2
        int limit = 8 * 256 * cfg.Granules - 8;
        Max = cfg.ReservoirDisabled ? 0 : Math.Max(Math.Min(cfg.BufferConstraint - frame, limit), 0);
        DrainPrevious = 0;
        return Math.Min(mean * cfg.Granules + Math.Min(Size, Max), cfg.BufferConstraint);
    }

    /// <summary>Bits to aim at for a granule and how many more there are for difficult ones.</summary>
    public void GranuleBits(int mean, bool secondOfCbr, out int target, out int extra)
    {
        int size = secondOfCbr ? Size + mean : Size, add = 0;
        target = mean;
        if (size * 10 > Max * 9)
        {
            // almost full
            add = size - Max * 9 / 10;
            target += add;
        }
        else if (!cfg.ReservoirDisabled) target = (int)(target - .1 * mean);
        extra = Math.Max(Math.Min(size, Max * 6 / 10) - add, 0);
    }

    public void Use(in LameSideInfo g) => Size -= g.Part23Length + g.Part2Length;

    public void EndFrame(int mean)
    {
        Size += mean * cfg.Granules;
        int stuffing = Size % 8;
        int over = Size - stuffing - Max;
        if (over > 0) stuffing += over;
        // as much as possible goes to the previous frame, in case its reservoir may be larger than this one's
        int bytes = Math.Min(MainDataBegin * 8, stuffing) / 8;
        DrainPrevious = 8 * bytes;
        stuffing -= 8 * bytes;
        Size -= 8 * bytes;
        MainDataBegin -= bytes;
        Drain = stuffing;
        Size -= stuffing;
    }
}
