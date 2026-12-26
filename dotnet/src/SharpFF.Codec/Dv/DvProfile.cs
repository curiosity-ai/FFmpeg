// Port of libavcodec/dv_profile.c, dv.c and dv.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Dv;

/// <summary>AVDVProfile: one variant of DV, DVCPRO and DVCPRO HD.</summary>
public sealed class DvProfile
{
    /// <summary>DV_PROFILE_BYTES: the bytes needed to find the profile.</summary>
    public const int ProbeBytes = 6 * 80;
    public const int MaxFrameSize = 576000;
    public const byte Timecode = 0x13, AudioSource = 0x50, VideoSource = 0x60, VideoControl = 0x61;

    internal readonly record struct Chunk(int Offset, ushort Mb0, ushort Mb1, ushort Mb2, ushort Mb3, ushort Mb4)
    {
        public int this[int i] => i switch { 0 => Mb0, 1 => Mb1, 2 => Mb2, 3 => Mb3, _ => Mb4 };
    }

    public readonly int Dsf, SType, FrameSize, DifSegments, DifChannels, LtcDivisor, Height, Width, BlocksPerMb, AudioStride;
    public readonly Rational TimeBase, Sar43, Sar169;
    public readonly PixelFormat PixelFormat;
    private readonly byte[] _blockSizes, _audioShuffle;
    private readonly int[] _audioMinSamples;
    private Chunk[]? _chunks;

    internal DvProfile(int dsf, int stype, int frameSize, int difSegments, int difChannels, Rational timeBase, int ltcDivisor, int height, int width,
        Rational sar43, Rational sar169, PixelFormat format, int blocksPerMb, byte[] blockSizes, int audioStride, int[] audioMinSamples, ReadOnlySpan<byte> audioShuffle)
    {
        (Dsf, SType, FrameSize, DifSegments, DifChannels, TimeBase, LtcDivisor) = (dsf, stype, frameSize, difSegments, difChannels, timeBase, ltcDivisor);
        (Height, Width, Sar43, Sar169, PixelFormat, BlocksPerMb, AudioStride) = (height, width, sar43, sar169, format, blocksPerMb, audioStride);
        (_blockSizes, _audioMinSamples, _audioShuffle) = (blockSizes, audioMinSamples, audioShuffle.ToArray());
    }

    public bool IsHd => (SType & 0x10) != 0;
    private bool Is1080i50 => SType == 0x14 && Dsf == 1;
    private bool Is720p50 => SType == 0x18 && Dsf == 1;
    public Rational FrameRate => new(TimeBase.Den, TimeBase.Num);
    public long BitRate => MathUtil.RescaleQ(FrameSize, new Rational(8, 1), TimeBase);

    /// <summary>Bits per block of a macroblock.</summary>
    public ReadOnlySpan<byte> BlockSizes => _blockSizes;
    /// <summary>Fewest samples per frame at 48, 44.1 and 32 kHz.</summary>
    public ReadOnlySpan<int> AudioMinSamples => _audioMinSamples;
    /// <summary>Rows of 9: the position of the first sample of an audio block.</summary>
    public ReadOnlySpan<byte> AudioShuffle => _audioShuffle;

    /// <summary>ff_dv_frame_profile; codec is null for av_dv_frame_profile.</summary>
    public static DvProfile? Find(CodecParameters? codec, DvProfile? last, ReadOnlySpan<byte> frame, int size)
    {
        if (size < ProbeBytes) return null;
        var profiles = DvTables.Profiles;
        int info = frame[80 * 5 + 48 + 3];
        int dsf = frame[3] >> 7, stype = info & 0x1f;
        bool pal = (info & 0x20) != 0;
        // 576i50 25Mbps 4:1:1 is a special case
        if (dsf == 1 && stype == 0 && (frame[4] & 7) != 0
            || stype == 31 && codec is { CodecTag: 0x35324C53, Width: 720, Height: 576 }) return profiles[2]; // SL25
        // PAL files with dsf flag 0, detected by the pal flag and the size
        if (dsf == 0 && pal && stype == profiles[1].SType && size == profiles[1].FrameSize) return profiles[1];
        foreach (var p in profiles)
            if (p.Dsf == dsf && p.SType == stype) return p;
        // the old profile still fits: assume a corrupted input
        if (last is not null && size == last.FrameSize) return last;
        // files created with QuickTime 3
        return (frame[3] & 0x7f) == 0x3f && info == 0xff ? profiles[dsf] : null;
    }

    /// <summary>ff_dv_is_16_9.</summary>
    public static bool Is169(int apt, ReadOnlySpan<byte> vsc)
    {
        int disp = vsc[2] & 7;
        return disp == 2 ? apt != 0 || (vsc[3] & 3) != 1 : apt == 0 && disp == 7;
    }

    /// <summary>ff_dv_init_dynamic_tables.</summary>
    internal Chunk[] Chunks => _chunks ??= MakeChunks();

    private Chunk[] MakeChunks()
    {
        var list = new List<Chunk>(DifChannels * DifSegments * 27);
        Span<ushort> mb = stackalloc ushort[5];
        int p = 0;
        for (int c = 0; c < DifChannels; c++)
            for (int s = 0; s < DifSegments; s++)
            {
                p += 6;
                for (int j = 0; j < 27; j++, p += 5)
                {
                    if (j % 3 == 0) p++;
                    if (Is1080i50 && c != 0 && s == 11 || Is720p50 && s > 9) continue;
                    for (int m = 0; m < 5; m++) mb[m] = (ushort)MbCoordinates(c, s, j, m);
                    list.Add(new(p * 80, mb[0], mb[1], mb[2], mb[3], mb[4]));
                }
            }
        return [.. list];
    }

    private static ReadOnlySpan<byte> Off => [2, 6, 8, 0, 4];
    private static ReadOnlySpan<byte> Shuf1 => [36, 18, 54, 0, 72];
    private static ReadOnlySpan<byte> Shuf2 => [24, 12, 36, 0, 48];
    private static ReadOnlySpan<byte> Shuf3 => [18, 9, 27, 0, 36];
    private static ReadOnlySpan<byte> LStart => [0, 4, 9, 13, 18, 22, 27, 31, 36, 40];
    private static ReadOnlySpan<byte> LStartShuffled => [9, 4, 13, 0, 18];

    private static int Serpent(int i, int n) => i / n % 2 == 0 ? i % n : n - 1 - i % n;

    /// <summary>Where 1280 wide pictures store the macroblocks beyond column 80.</summary>
    private static (int X, int Y) Remap(int y) => y < 4 ? (0, 0) : y < 36 ? ((y - 4) / 4 * 10, (y - 4) % 4) : y < 60 ? ((y - 36) / 3 * 10, 64 + (y - 36) % 3) : ((y - 60) * 20, 67);

    /// <summary>dv_calc_mb_coordinates.</summary>
    private int MbCoordinates(int chan, int seq, int slot, int m)
    {
        int x, y, i, k, blk;
        switch (Width)
        {
            case 1440:
                blk = (chan * 11 + seq) * 27 + slot;
                if (chan == 0 && seq == 11)
                {
                    x = m * 27 + slot;
                    if (x < 90) y = 0;
                    else (x, y) = ((x - 90) * 2, 67);
                }
                else
                {
                    i = (4 * chan + blk + Off[m]) % 11;
                    k = blk / 11 % 27;
                    x = Shuf1[m] + (chan & 1) * 9 + k % 9;
                    y = (i * 3 + k / 9) * 2 + (chan >> 1) + 1;
                }
                return x << 1 | y << 9;
            case 1280:
                blk = (chan * 10 + seq) * 27 + slot;
                i = (4 * chan + seq / 5 + 2 * blk + Off[m]) % 10;
                k = blk / 5 % 27;
                x = Shuf1[m] + (chan & 1) * 9 + k % 9;
                y = (i * 3 + k / 9) * 2 + (chan >> 1) + 4;
                if (x >= 80)
                {
                    var (rx, ry) = Remap(y);
                    x = rx + (x - 80 << (y > 59 ? 1 : 0));
                    y = ry;
                }
                return x << 1 | y << 9;
            case 960:
                blk = (chan * 10 + seq) * 27 + slot;
                i = (4 * chan + seq / 5 + 2 * blk + Off[m]) % 10;
                k = blk / 5 % 27 + (i & 1) * 3;
                x = Shuf2[m] + k % 6 + 6 * (chan & 1);
                y = LStart[i] + k / 6 + 45 * (chan >> 1);
                return x << 1 | y << 9;
        }
        i = (seq + Off[m]) % DifSegments;
        switch (PixelFormat)
        {
            case PixelFormat.Yuv422p:
                return Shuf3[m] + slot / 3 << 1 | Serpent(slot, 3) + ((i << 1) + chan) * 3 << 8;
            case PixelFormat.Yuv420p:
                return Shuf3[m] + slot / 3 << 1 | Serpent(slot, 3) + i * 3 << 9;
            default:
                k = slot + (m is 1 or 2 ? 3 : 0);
                x = LStartShuffled[m] + k / 6;
                y = Serpent(k, 6) + i * 6;
                if (x > 21) y = y * 2 - i * 6;
                return x << 2 | y << 8;
        }
    }
}
