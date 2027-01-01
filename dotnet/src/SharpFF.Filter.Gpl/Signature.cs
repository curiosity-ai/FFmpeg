// Port of libavfilter/vf_signature.c and signature_lookup.c (GPL-2.0-or-later).
using SharpFF.Codec;
using SharpFF.Util;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SharpFF.Filter;

/// <summary>Calculates MPEG-7 video signatures of its inputs, writes them to files and looks for matching parts.</summary>
public sealed class SignatureFilter : VideoFilter
{
    private const int CoarseSize = 90, FrameSize = 76;
    private const long BlockLcm = 476985600;

    /// <summary>Signature elements that are averages of a block or differences of blocks; blocks are x0, y0, x1, y1 on a 32x32 grid.</summary>
    private sealed record Category(bool Average, int Left, int BlockCount, byte[] Blocks)
    {
        public int Count => Blocks.Length / (4 * BlockCount);
    }

    private sealed class Fine
    {
        public long Pts;
        public int Index;
        public byte Confidence;
        public readonly byte[] Words = new byte[5], Frame = new byte[FrameSize];
    }

    /// <summary>The words of up to 90 frames as five bit sets, and the first and the last frame.</summary>
    private sealed class Coarse
    {
        public readonly byte[] Data = new byte[5 * 31];
        public int First, Last = -1;
    }

    private sealed class Stream
    {
        public readonly List<Fine> Frames = [];
        public readonly List<Coarse> Segments = [new()];
        public Coarse Current = null!;
        public Coarse? Second;
        public bool Exported;
    }

    private sealed class Match
    {
        public double Distance = 99999, Ratio;
        public int Score, Frames, First, Second;
        public bool Whole;
    }

    private static readonly Category[] s_categories =
    [
        new(true, 1, 1,
        [
            0, 0, 7, 7, 8, 0, 15, 7, 0, 8, 7, 15, 8, 8, 15, 15, 16, 0, 23, 7, 24, 0, 31, 7, 16, 8, 23, 15, 24, 8, 31, 15,
            0, 16, 7, 23, 8, 16, 15, 23, 0, 24, 7, 31, 8, 24, 15, 31, 16, 16, 23, 23, 24, 16, 31, 23, 16, 24, 23, 31, 24, 24, 31, 31,
            0, 0, 15, 15, 16, 0, 31, 15, 0, 16, 15, 31, 16, 16, 31, 31,
        ]),
        new(true, 1, 1,
        [
            2, 2, 9, 9, 12, 2, 19, 9, 22, 2, 29, 9, 2, 12, 9, 19, 12, 12, 19, 19, 22, 12, 29, 19, 2, 22, 9, 29, 12, 22, 19, 29,
            22, 22, 29, 29, 9, 9, 22, 22, 6, 6, 25, 25, 3, 3, 28, 28,
        ]),
        new(false, 1, 2,
        [
            0, 0, 1, 3, 2, 0, 3, 3, 4, 0, 7, 1, 4, 2, 7, 3, 0, 6, 3, 7, 0, 4, 3, 5, 6, 4, 7, 7, 4, 4, 5, 7,
            8, 0, 9, 3, 10, 0, 11, 3, 12, 0, 15, 1, 12, 2, 15, 3, 8, 6, 11, 7, 8, 4, 11, 5, 14, 4, 15, 7, 12, 4, 13, 7,
            0, 8, 1, 11, 2, 8, 3, 11, 4, 8, 7, 9, 4, 10, 7, 11, 0, 14, 3, 15, 0, 12, 3, 13, 6, 12, 7, 15, 4, 12, 5, 15,
            8, 8, 9, 11, 10, 8, 11, 11, 12, 8, 15, 9, 12, 10, 15, 11, 8, 14, 11, 15, 8, 12, 11, 13, 14, 12, 15, 15, 12, 12, 13, 15,
            16, 0, 19, 1, 16, 2, 19, 3, 22, 0, 23, 3, 20, 0, 21, 3, 16, 4, 17, 7, 18, 4, 19, 7, 20, 6, 23, 7, 20, 4, 23, 5,
            24, 0, 27, 1, 24, 2, 27, 3, 30, 0, 31, 3, 28, 0, 29, 3, 24, 4, 25, 7, 26, 4, 27, 7, 28, 6, 31, 7, 28, 4, 31, 5,
            16, 8, 19, 9, 16, 10, 19, 11, 22, 8, 23, 11, 20, 8, 21, 11, 16, 12, 17, 15, 18, 12, 19, 15, 20, 14, 23, 15, 20, 12, 23, 13,
            24, 8, 27, 9, 24, 10, 27, 11, 30, 8, 31, 11, 28, 8, 29, 11, 24, 12, 25, 15, 26, 12, 27, 15, 28, 14, 31, 15, 28, 12, 31, 13,
            0, 16, 3, 17, 0, 18, 3, 19, 6, 16, 7, 19, 4, 16, 5, 19, 0, 20, 1, 23, 2, 20, 3, 23, 4, 22, 7, 23, 4, 20, 7, 21,
            8, 16, 11, 17, 8, 18, 11, 19, 14, 16, 15, 19, 12, 16, 13, 19, 8, 20, 9, 23, 10, 20, 11, 23, 12, 22, 15, 23, 12, 20, 15, 21,
            0, 24, 3, 25, 0, 26, 3, 27, 6, 24, 7, 27, 4, 24, 5, 27, 0, 28, 1, 31, 2, 28, 3, 31, 4, 30, 7, 31, 4, 28, 7, 29,
            8, 24, 11, 25, 8, 26, 11, 27, 14, 24, 15, 27, 12, 24, 13, 27, 8, 28, 9, 31, 10, 28, 11, 31, 12, 30, 15, 31, 12, 28, 15, 29,
            16, 16, 17, 19, 18, 16, 19, 19, 20, 16, 23, 17, 20, 18, 23, 19, 16, 22, 19, 23, 16, 20, 19, 21, 22, 20, 23, 23, 20, 20, 21, 23,
            24, 16, 25, 19, 26, 16, 27, 19, 28, 16, 31, 17, 28, 18, 31, 19, 24, 22, 27, 23, 24, 20, 27, 21, 30, 20, 31, 23, 28, 20, 29, 23,
            16, 24, 17, 27, 18, 24, 19, 27, 20, 24, 23, 25, 20, 26, 23, 27, 16, 30, 19, 31, 16, 28, 19, 29, 22, 28, 23, 31, 20, 28, 21, 31,
            24, 24, 25, 27, 26, 24, 27, 27, 28, 24, 31, 25, 28, 26, 31, 27, 24, 30, 27, 31, 24, 28, 27, 29, 30, 28, 31, 31, 28, 28, 29, 31,
            2, 2, 3, 5, 4, 2, 5, 5, 6, 2, 9, 3, 6, 4, 9, 5, 2, 8, 5, 9, 2, 6, 5, 7, 8, 6, 9, 9, 6, 6, 7, 9,
            12, 2, 13, 5, 14, 2, 15, 5, 16, 2, 19, 3, 16, 4, 19, 5, 12, 8, 15, 9, 12, 6, 15, 7, 18, 6, 19, 9, 16, 6, 17, 9,
            22, 2, 23, 5, 24, 2, 25, 5, 26, 2, 29, 3, 26, 4, 29, 5, 22, 8, 25, 9, 22, 6, 25, 7, 28, 6, 29, 9, 26, 6, 27, 9,
            2, 12, 3, 15, 4, 12, 5, 15, 6, 12, 9, 13, 6, 14, 9, 15, 2, 18, 5, 19, 2, 16, 5, 17, 8, 16, 9, 19, 6, 16, 7, 19,
            12, 12, 15, 13, 12, 14, 15, 15, 16, 12, 19, 13, 16, 14, 19, 15, 12, 18, 15, 19, 12, 16, 15, 17, 16, 18, 19, 19, 16, 16, 19, 17,
            22, 12, 23, 15, 24, 12, 25, 15, 26, 12, 29, 13, 26, 14, 29, 15, 22, 18, 25, 19, 22, 16, 25, 17, 28, 16, 29, 19, 26, 16, 27, 19,
            2, 22, 3, 25, 4, 22, 5, 25, 6, 22, 9, 23, 6, 24, 9, 25, 2, 28, 5, 29, 2, 26, 5, 27, 8, 26, 9, 29, 6, 26, 7, 29,
            12, 22, 13, 25, 14, 22, 15, 25, 16, 22, 19, 23, 16, 24, 19, 25, 12, 28, 15, 29, 12, 26, 15, 27, 18, 26, 19, 29, 16, 26, 17, 29,
            22, 22, 23, 25, 24, 22, 25, 25, 26, 22, 29, 23, 26, 24, 29, 25, 22, 28, 25, 29, 22, 26, 25, 27, 28, 26, 29, 29, 26, 26, 27, 29,
            7, 7, 10, 8, 7, 9, 10, 10, 11, 7, 12, 10, 13, 7, 14, 10, 7, 11, 8, 14, 9, 11, 10, 14, 11, 11, 14, 12, 11, 13, 14, 14,
            17, 7, 20, 8, 17, 9, 20, 10, 21, 7, 22, 10, 23, 7, 24, 10, 17, 11, 18, 14, 19, 11, 20, 14, 21, 11, 24, 12, 21, 13, 24, 14,
            7, 17, 10, 18, 7, 19, 10, 20, 11, 17, 12, 20, 13, 17, 14, 20, 7, 21, 8, 24, 9, 21, 10, 24, 11, 21, 14, 22, 11, 23, 14, 24,
            17, 17, 20, 18, 17, 19, 20, 20, 21, 17, 22, 20, 23, 17, 24, 20, 17, 21, 18, 24, 19, 21, 20, 24, 21, 21, 24, 22, 21, 23, 24, 24,
        ]),
        new(false, 2, 4,
        [
            0, 0, 3, 3, 4, 4, 7, 7, 4, 0, 7, 3, 0, 4, 3, 7, 8, 0, 11, 3, 12, 4, 15, 7, 12, 0, 15, 3, 8, 4, 11, 7,
            16, 0, 19, 3, 20, 4, 23, 7, 20, 0, 23, 3, 16, 4, 19, 7, 24, 0, 27, 3, 28, 4, 31, 7, 28, 0, 31, 3, 24, 4, 27, 7,
            0, 8, 3, 11, 4, 12, 7, 15, 4, 8, 7, 11, 0, 12, 3, 15, 8, 8, 11, 11, 12, 12, 15, 15, 12, 8, 15, 11, 8, 12, 11, 15,
            16, 8, 19, 11, 20, 12, 23, 15, 20, 8, 23, 11, 16, 12, 19, 15, 24, 8, 27, 11, 28, 12, 31, 15, 28, 8, 31, 11, 24, 12, 27, 15,
            0, 16, 3, 19, 4, 20, 7, 23, 4, 16, 7, 19, 0, 20, 3, 23, 8, 16, 11, 19, 12, 20, 15, 23, 12, 16, 15, 19, 8, 20, 11, 23,
            16, 16, 19, 19, 20, 20, 23, 23, 20, 16, 23, 19, 16, 20, 19, 23, 24, 16, 27, 19, 28, 20, 31, 23, 28, 16, 31, 19, 24, 20, 27, 23,
            0, 24, 3, 27, 4, 28, 7, 31, 4, 24, 7, 27, 0, 28, 3, 31, 8, 24, 11, 27, 12, 28, 15, 31, 12, 24, 15, 27, 8, 28, 11, 31,
            16, 24, 19, 27, 20, 28, 23, 31, 20, 24, 23, 27, 16, 28, 19, 31, 24, 24, 27, 27, 28, 28, 31, 31, 28, 24, 31, 27, 24, 28, 27, 31,
            4, 4, 7, 7, 8, 8, 11, 11, 8, 4, 11, 7, 4, 8, 7, 11, 12, 4, 15, 7, 16, 8, 19, 11, 16, 4, 19, 7, 12, 8, 15, 11,
            20, 4, 23, 7, 24, 8, 27, 11, 24, 4, 27, 7, 20, 8, 23, 11, 4, 12, 7, 15, 8, 16, 11, 19, 8, 12, 11, 15, 4, 16, 7, 19,
            12, 12, 15, 15, 16, 16, 19, 19, 16, 12, 19, 15, 12, 16, 15, 19, 20, 12, 23, 15, 24, 16, 27, 19, 24, 12, 27, 15, 20, 16, 23, 19,
            4, 20, 7, 23, 8, 24, 11, 27, 8, 20, 11, 23, 4, 24, 7, 27, 12, 20, 15, 23, 16, 24, 19, 27, 16, 20, 19, 23, 12, 24, 15, 27,
            20, 20, 23, 23, 24, 24, 27, 27, 24, 20, 27, 23, 20, 24, 23, 27,
        ]),
        new(false, 1, 2,
        [
            1, 1, 10, 10, 11, 1, 20, 10, 1, 1, 10, 10, 21, 1, 30, 10, 1, 1, 10, 10, 1, 11, 10, 20, 1, 1, 10, 10, 11, 11, 20, 20,
            1, 1, 10, 10, 21, 11, 30, 20, 1, 1, 10, 10, 1, 21, 10, 30, 1, 1, 10, 10, 11, 21, 20, 30, 1, 1, 10, 10, 21, 21, 30, 30,
            11, 1, 20, 10, 21, 1, 30, 10, 11, 1, 20, 10, 1, 11, 10, 20, 11, 1, 20, 10, 11, 11, 20, 20, 11, 1, 20, 10, 21, 11, 30, 20,
            11, 1, 20, 10, 1, 21, 10, 30, 11, 1, 20, 10, 11, 21, 20, 30, 11, 1, 20, 10, 21, 21, 30, 30, 21, 1, 30, 10, 1, 11, 10, 20,
            21, 1, 30, 10, 11, 11, 20, 20, 21, 1, 30, 10, 21, 11, 30, 20, 21, 1, 30, 10, 1, 21, 10, 30, 21, 1, 30, 10, 11, 21, 20, 30,
            21, 1, 30, 10, 21, 21, 30, 30, 1, 11, 10, 20, 11, 11, 20, 20, 1, 11, 10, 20, 21, 11, 30, 20, 1, 11, 10, 20, 1, 21, 10, 30,
            1, 11, 10, 20, 11, 21, 20, 30, 1, 11, 10, 20, 21, 21, 30, 30, 11, 11, 20, 20, 21, 11, 30, 20, 11, 11, 20, 20, 1, 21, 10, 30,
            11, 11, 20, 20, 11, 21, 20, 30, 11, 11, 20, 20, 21, 21, 30, 30, 21, 11, 30, 20, 1, 21, 10, 30, 21, 11, 30, 20, 11, 21, 20, 30,
            21, 11, 30, 20, 21, 21, 30, 30, 1, 21, 10, 30, 11, 21, 20, 30, 1, 21, 10, 30, 21, 21, 30, 30, 11, 21, 20, 30, 21, 21, 30, 30,
        ]),
        new(false, 1, 2,
        [
            7, 13, 12, 18, 19, 13, 24, 18, 13, 7, 18, 12, 13, 19, 18, 24, 7, 7, 12, 12, 19, 19, 24, 24, 19, 7, 24, 12, 7, 19, 12, 24,
            13, 7, 18, 12, 19, 13, 24, 18, 19, 13, 24, 18, 13, 19, 18, 24, 13, 19, 18, 24, 7, 13, 12, 18, 7, 13, 12, 18, 13, 7, 18, 12,
            7, 7, 12, 12, 19, 7, 24, 12, 19, 7, 24, 12, 19, 19, 24, 24, 19, 19, 24, 24, 7, 19, 12, 24, 7, 19, 12, 24, 7, 7, 12, 12,
            13, 13, 18, 18, 13, 1, 18, 6, 13, 13, 18, 18, 25, 13, 30, 18, 13, 13, 18, 18, 13, 25, 18, 30, 13, 13, 18, 18, 1, 13, 6, 18,
            13, 1, 18, 6, 13, 25, 18, 30, 1, 13, 6, 18, 25, 13, 30, 18, 7, 1, 12, 6, 19, 1, 24, 6, 7, 25, 12, 30, 19, 25, 24, 30,
            1, 7, 6, 12, 1, 19, 6, 24, 25, 7, 30, 12, 25, 19, 30, 24, 7, 1, 12, 6, 1, 7, 6, 12, 19, 1, 24, 6, 25, 7, 30, 12,
            25, 19, 30, 24, 19, 25, 24, 30, 1, 19, 6, 24, 7, 25, 12, 30, 1, 1, 6, 6, 25, 1, 30, 6, 25, 1, 30, 6, 25, 25, 30, 30,
            25, 25, 30, 30, 1, 25, 6, 30, 1, 25, 6, 30, 1, 1, 6, 6,
        ]),
        new(false, 4, 5,
        [
            1, 1, 10, 3, 1, 4, 3, 7, 8, 4, 10, 7, 1, 8, 10, 10, 4, 4, 7, 7, 11, 1, 20, 3, 11, 4, 13, 7, 18, 4, 20, 7,
            11, 8, 20, 10, 14, 4, 17, 7, 21, 1, 30, 3, 21, 4, 23, 7, 28, 4, 30, 7, 21, 8, 30, 10, 24, 4, 27, 7, 1, 11, 10, 13,
            1, 14, 3, 17, 8, 14, 10, 17, 1, 18, 10, 20, 4, 14, 7, 17, 11, 11, 20, 13, 11, 14, 13, 17, 18, 14, 20, 17, 11, 18, 20, 20,
            14, 14, 17, 17, 21, 11, 30, 13, 21, 14, 23, 17, 28, 14, 30, 17, 21, 18, 30, 20, 24, 14, 27, 17, 1, 21, 10, 23, 1, 24, 3, 27,
            8, 24, 10, 27, 1, 28, 10, 30, 4, 24, 7, 27, 11, 21, 20, 23, 11, 24, 13, 27, 18, 24, 20, 27, 11, 28, 20, 30, 14, 24, 17, 27,
            21, 21, 30, 23, 21, 24, 23, 27, 28, 24, 30, 27, 21, 28, 30, 30, 24, 24, 27, 27, 6, 6, 15, 8, 6, 9, 8, 12, 13, 9, 15, 12,
            6, 13, 15, 15, 9, 9, 12, 12, 16, 6, 25, 8, 16, 9, 18, 12, 23, 9, 25, 12, 16, 13, 25, 15, 19, 9, 22, 12, 6, 16, 15, 18,
            6, 19, 8, 22, 13, 19, 15, 22, 6, 23, 15, 25, 9, 19, 12, 22, 16, 16, 25, 18, 16, 19, 18, 22, 23, 19, 25, 22, 16, 23, 25, 25,
            19, 19, 22, 22, 6, 1, 15, 3, 6, 4, 8, 7, 13, 4, 15, 7, 6, 8, 15, 10, 9, 4, 12, 7, 16, 1, 25, 3, 16, 4, 18, 7,
            23, 4, 25, 7, 16, 8, 25, 10, 19, 4, 22, 7, 1, 6, 10, 8, 1, 9, 3, 12, 8, 9, 10, 12, 1, 13, 10, 15, 4, 9, 7, 12,
            11, 6, 20, 8, 11, 9, 13, 12, 18, 9, 20, 12, 11, 13, 20, 15, 14, 9, 17, 12, 21, 6, 30, 8, 21, 9, 23, 12, 28, 9, 30, 12,
            21, 13, 30, 15, 24, 9, 27, 12, 6, 11, 15, 13, 6, 14, 8, 17, 13, 14, 15, 17, 6, 18, 15, 20, 9, 14, 12, 17, 16, 11, 25, 13,
            16, 14, 18, 17, 23, 14, 25, 17, 16, 18, 25, 20, 19, 14, 22, 17, 1, 16, 10, 18, 1, 19, 3, 22, 8, 19, 10, 22, 1, 23, 10, 25,
            4, 19, 7, 22, 11, 16, 20, 18, 11, 19, 13, 22, 18, 19, 20, 22, 11, 23, 20, 25, 14, 19, 17, 22, 21, 16, 30, 18, 21, 19, 23, 22,
            28, 19, 30, 22, 21, 23, 30, 25, 24, 19, 27, 22, 6, 21, 15, 23, 6, 24, 8, 27, 13, 24, 15, 27, 6, 28, 15, 30, 9, 24, 12, 27,
            16, 21, 25, 23, 16, 24, 18, 27, 23, 24, 25, 27, 16, 28, 25, 30, 19, 24, 22, 27, 2, 2, 14, 6, 2, 7, 6, 9, 10, 7, 14, 9,
            2, 10, 14, 14, 7, 7, 9, 9, 7, 2, 19, 6, 7, 7, 11, 9, 15, 7, 19, 9, 7, 10, 19, 14, 12, 7, 14, 9, 12, 2, 24, 6,
            12, 7, 16, 9, 20, 7, 24, 9, 12, 10, 24, 14, 17, 7, 19, 9, 17, 2, 29, 6, 17, 7, 21, 9, 25, 7, 29, 9, 17, 10, 29, 14,
            22, 7, 24, 9, 2, 7, 14, 11, 2, 12, 6, 14, 10, 12, 14, 14, 2, 15, 14, 19, 7, 12, 9, 14, 7, 7, 19, 11, 7, 12, 11, 14,
            15, 12, 19, 14, 7, 15, 19, 19, 12, 12, 14, 14, 12, 7, 24, 11, 12, 12, 16, 14, 20, 12, 24, 14, 12, 15, 24, 19, 17, 12, 19, 14,
            17, 7, 29, 11, 17, 12, 21, 14, 25, 12, 29, 14, 17, 15, 29, 19, 22, 12, 24, 14, 2, 12, 14, 16, 2, 17, 6, 19, 10, 17, 14, 19,
            2, 20, 14, 24, 7, 17, 9, 19, 7, 12, 19, 16, 7, 17, 11, 19, 15, 17, 19, 19, 7, 20, 19, 24, 12, 17, 14, 19, 12, 12, 24, 16,
            12, 17, 16, 19, 20, 17, 24, 19, 12, 20, 24, 24, 17, 17, 19, 19, 17, 12, 29, 16, 17, 17, 21, 19, 25, 17, 29, 19, 17, 20, 29, 24,
            22, 17, 24, 19, 2, 17, 14, 21, 2, 22, 6, 24, 10, 22, 14, 24, 2, 25, 14, 29, 7, 22, 9, 24, 7, 17, 19, 21, 7, 22, 11, 24,
            15, 22, 19, 24, 7, 25, 19, 29, 12, 22, 14, 24, 12, 17, 24, 21, 12, 22, 16, 24, 20, 22, 24, 24, 12, 25, 24, 29, 17, 22, 19, 24,
            17, 17, 29, 21, 17, 22, 21, 24, 25, 22, 29, 24, 17, 25, 29, 29, 22, 22, 24, 24, 8, 3, 13, 4, 8, 5, 9, 6, 12, 5, 13, 6,
            8, 7, 13, 8, 10, 5, 11, 6, 13, 3, 18, 4, 13, 5, 14, 6, 17, 5, 18, 6, 13, 7, 18, 8, 15, 5, 16, 6, 18, 3, 23, 4,
            18, 5, 19, 6, 22, 5, 23, 6, 18, 7, 23, 8, 20, 5, 21, 6, 3, 8, 8, 9, 3, 10, 4, 11, 7, 10, 8, 11, 3, 12, 8, 13,
            5, 10, 6, 11, 8, 8, 13, 9, 8, 10, 9, 11, 12, 10, 13, 11, 8, 12, 13, 13, 10, 10, 11, 11, 13, 8, 18, 9, 13, 10, 14, 11,
            17, 10, 18, 11, 13, 12, 18, 13, 15, 10, 16, 11, 18, 8, 23, 9, 18, 10, 19, 11, 22, 10, 23, 11, 18, 12, 23, 13, 20, 10, 21, 11,
            23, 8, 28, 9, 23, 10, 24, 11, 27, 10, 28, 11, 23, 12, 28, 13, 25, 10, 26, 11, 3, 13, 8, 14, 3, 15, 4, 16, 7, 15, 8, 16,
            3, 17, 8, 18, 5, 15, 6, 16, 8, 13, 13, 14, 8, 15, 9, 16, 12, 15, 13, 16, 8, 17, 13, 18, 10, 15, 11, 16, 13, 13, 18, 14,
            13, 15, 14, 16, 17, 15, 18, 16, 13, 17, 18, 18, 15, 15, 16, 16, 18, 13, 23, 14, 18, 15, 19, 16, 22, 15, 23, 16, 18, 17, 23, 18,
            20, 15, 21, 16, 23, 13, 28, 14, 23, 15, 24, 16, 27, 15, 28, 16, 23, 17, 28, 18, 25, 15, 26, 16, 3, 18, 8, 19, 3, 20, 4, 21,
            7, 20, 8, 21, 3, 22, 8, 23, 5, 20, 6, 21, 8, 18, 13, 19, 8, 20, 9, 21, 12, 20, 13, 21, 8, 22, 13, 23, 10, 20, 11, 21,
            13, 18, 18, 19, 13, 20, 14, 21, 17, 20, 18, 21, 13, 22, 18, 23, 15, 20, 16, 21, 18, 18, 23, 19, 18, 20, 19, 21, 22, 20, 23, 21,
            18, 22, 23, 23, 20, 20, 21, 21, 23, 18, 28, 19, 23, 20, 24, 21, 27, 20, 28, 21, 23, 22, 28, 23, 25, 20, 26, 21, 8, 23, 13, 24,
            8, 25, 9, 26, 12, 25, 13, 26, 8, 27, 13, 28, 10, 25, 11, 26, 13, 23, 18, 24, 13, 25, 14, 26, 17, 25, 18, 26, 13, 27, 18, 28,
            15, 25, 16, 26, 18, 23, 23, 24, 18, 25, 19, 26, 22, 25, 23, 26, 18, 27, 23, 28, 20, 25, 21, 26,
        ]),
        new(false, 1, 2,
        [
            3, 5, 12, 10, 5, 3, 10, 12, 11, 5, 20, 10, 13, 3, 18, 12, 19, 5, 28, 10, 21, 3, 26, 12, 3, 13, 12, 18, 5, 11, 10, 20,
            11, 13, 20, 18, 13, 11, 18, 20, 19, 13, 28, 18, 21, 11, 26, 20, 3, 21, 12, 26, 5, 19, 10, 28, 11, 21, 20, 26, 13, 19, 18, 28,
            19, 21, 28, 26, 21, 19, 26, 28,
        ]),
        new(false, 2, 3,
        [
            0, 4, 3, 7, 8, 4, 11, 7, 4, 4, 7, 7, 4, 0, 7, 3, 4, 8, 7, 11, 4, 4, 7, 7, 5, 4, 8, 7, 13, 4, 16, 7,
            9, 4, 12, 7, 9, 0, 12, 3, 9, 8, 12, 11, 9, 4, 12, 7, 10, 4, 13, 7, 18, 4, 21, 7, 14, 4, 17, 7, 14, 0, 17, 3,
            14, 8, 17, 11, 14, 4, 17, 7, 15, 4, 18, 7, 23, 4, 26, 7, 19, 4, 22, 7, 19, 0, 22, 3, 19, 8, 22, 11, 19, 4, 22, 7,
            20, 4, 23, 7, 28, 4, 31, 7, 24, 4, 27, 7, 24, 0, 27, 3, 24, 8, 27, 11, 24, 4, 27, 7, 0, 9, 3, 12, 8, 9, 11, 12,
            4, 9, 7, 12, 4, 5, 7, 8, 4, 13, 7, 16, 4, 9, 7, 12, 5, 9, 8, 12, 13, 9, 16, 12, 9, 9, 12, 12, 9, 5, 12, 8,
            9, 13, 12, 16, 9, 9, 12, 12, 10, 9, 13, 12, 18, 9, 21, 12, 14, 9, 17, 12, 14, 5, 17, 8, 14, 13, 17, 16, 14, 9, 17, 12,
            15, 9, 18, 12, 23, 9, 26, 12, 19, 9, 22, 12, 19, 5, 22, 8, 19, 13, 22, 16, 19, 9, 22, 12, 20, 9, 23, 12, 28, 9, 31, 12,
            24, 9, 27, 12, 24, 5, 27, 8, 24, 13, 27, 16, 24, 9, 27, 12, 0, 14, 3, 17, 8, 14, 11, 17, 4, 14, 7, 17, 4, 10, 7, 13,
            4, 18, 7, 21, 4, 14, 7, 17, 5, 14, 8, 17, 13, 14, 16, 17, 9, 14, 12, 17, 9, 10, 12, 13, 9, 18, 12, 21, 9, 14, 12, 17,
            10, 14, 13, 17, 18, 14, 21, 17, 14, 14, 17, 17, 14, 10, 17, 13, 14, 18, 17, 21, 14, 14, 17, 17, 15, 14, 18, 17, 23, 14, 26, 17,
            19, 14, 22, 17, 19, 10, 22, 13, 19, 18, 22, 21, 19, 14, 22, 17, 20, 14, 23, 17, 28, 14, 31, 17, 24, 14, 27, 17, 24, 10, 27, 13,
            24, 18, 27, 21, 24, 14, 27, 17, 0, 19, 3, 22, 8, 19, 11, 22, 4, 19, 7, 22, 4, 15, 7, 18, 4, 23, 7, 26, 4, 19, 7, 22,
            5, 19, 8, 22, 13, 19, 16, 22, 9, 19, 12, 22, 9, 15, 12, 18, 9, 23, 12, 26, 9, 19, 12, 22, 10, 19, 13, 22, 18, 19, 21, 22,
            14, 19, 17, 22, 14, 15, 17, 18, 14, 23, 17, 26, 14, 19, 17, 22, 15, 19, 18, 22, 23, 19, 26, 22, 19, 19, 22, 22, 19, 15, 22, 18,
            19, 23, 22, 26, 19, 19, 22, 22, 20, 19, 23, 22, 28, 19, 31, 22, 24, 19, 27, 22, 24, 15, 27, 18, 24, 23, 27, 26, 24, 19, 27, 22,
            0, 24, 3, 27, 8, 24, 11, 27, 4, 24, 7, 27, 4, 20, 7, 23, 4, 28, 7, 31, 4, 24, 7, 27, 5, 24, 8, 27, 13, 24, 16, 27,
            9, 24, 12, 27, 9, 20, 12, 23, 9, 28, 12, 31, 9, 24, 12, 27, 10, 24, 13, 27, 18, 24, 21, 27, 14, 24, 17, 27, 14, 20, 17, 23,
            14, 28, 17, 31, 14, 24, 17, 27, 15, 24, 18, 27, 23, 24, 26, 27, 19, 24, 22, 27, 19, 20, 22, 23, 19, 28, 22, 31, 19, 24, 22, 27,
            20, 24, 23, 27, 28, 24, 31, 27, 24, 24, 27, 27, 24, 20, 27, 23, 24, 28, 27, 31, 24, 24, 27, 27,
        ]),
        new(false, 1, 2,
        [
            0, 0, 7, 3, 0, 4, 7, 7, 8, 0, 11, 7, 12, 0, 15, 7, 0, 8, 3, 15, 4, 8, 7, 15, 8, 8, 15, 11, 8, 12, 15, 15,
            16, 0, 19, 7, 20, 0, 23, 7, 24, 0, 31, 3, 24, 4, 31, 7, 16, 8, 23, 11, 16, 12, 23, 15, 24, 8, 27, 15, 28, 8, 31, 15,
            0, 16, 3, 23, 4, 16, 7, 23, 8, 16, 15, 19, 8, 20, 15, 23, 0, 24, 7, 27, 0, 28, 7, 31, 8, 24, 11, 31, 12, 24, 15, 31,
            16, 16, 23, 19, 16, 20, 23, 23, 24, 16, 27, 23, 28, 16, 31, 23, 16, 24, 19, 31, 20, 24, 23, 31, 24, 24, 31, 27, 24, 28, 31, 31,
            0, 0, 7, 15, 8, 0, 15, 15, 16, 0, 31, 7, 16, 8, 31, 15, 0, 16, 15, 23, 0, 24, 15, 31, 16, 16, 23, 31, 24, 16, 31, 31,
        ]),
    ];
    private static ReadOnlySpan<byte> Powers => [81, 27, 9, 3, 1];
    private static ReadOnlySpan<short> WordElements => [44, 57, 70, 100, 101, 102, 103, 111, 175, 210, 217, 219, 233, 237, 269, 270, 273, 274, 275, 285, 295, 296, 334, 337, 354];
    private static ReadOnlySpan<byte> WordOrder => [5, 10, 11, 15, 20, 21, 12, 22, 6, 0, 1, 2, 7, 13, 14, 8, 9, 3, 23, 16, 17, 24, 4, 18, 19];

    private Stream[] _streams = [];
    private string _filename = "";
    private int _mode, _wordDistance, _sumDistance, _frameDistance, _minLength;
    private double _goodRatio;
    private bool _xml, _finished;
    private readonly ulong[] _grid = new ulong[1024], _conflicts = new ulong[348], _sorted = new ulong[348];
    private readonly long[] _elements = new long[348];
    private readonly byte[] _wordPower = new byte[5];
    private byte[]? _distances;

    protected internal override void Init()
    {
        InputTypes = new MediaType[Options.I("nb_inputs")];
        Array.Fill(InputTypes, MediaType.Video);
        _streams = new Stream[InputTypes.Length];
        for (int i = 0; i < _streams.Length; i++)
        {
            _streams[i] = new();
            _streams[i].Current = _streams[i].Segments[0];
        }
        (_mode, _xml, _filename) = (Options.I("detectmode"), Options.I("format") == 1, Options.Get("filename") ?? "");
        // the C code writes the double th_it into an int field and compares with its low 32 bits: 0 for 0, 0.5 and 1
        (_wordDistance, _sumDistance, _frameDistance, _minLength, _goodRatio) = (Options.I("th_d"), Options.I("th_dc"), Options.I("th_xh"), Options.I("th_di"), (int)BitConverter.DoubleToInt64Bits(Options.D("th_it")));
        if (_streams.Length > 1 && _filename.Length > 0 && FileName(0) is null) throw Invalid("The filename must contain %d or %0nd, if you have more than one input.");
    }

    /// <summary>get_frame_filename: null if the pattern does not have exactly one %d.</summary>
    private string? FileName(int number)
    {
        if (_streams.Length == 1) return _filename;
        var r = new StringBuilder();
        bool found = false;
        string s = _filename;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '%')
            {
                r.Append(s[i]);
                continue;
            }
            int width = 0;
            for (i++; i < s.Length && char.IsAsciiDigit(s[i]); i++) if ((width = width * 10 + s[i] - '0') > 1024) return null;
            if (i < s.Length && s[i] == '%') r.Append('%');
            else if (i < s.Length && s[i] == 'd' && !found) (found, _) = (true, r.Append(number.ToString("D" + Math.Max(width, 1), CultureInfo.InvariantCulture)));
            else return null;
        }
        return found && r.Length < 1024 ? r.ToString() : null;
    }

    protected internal override void ConfigureInput(Link l)
    {
        // the C code divides by zero
        if (l.Width < 32 || l.Height < 32) throw SharpFFException.NotSupported("signatures of pictures smaller than 32x32");
        if (IsRounded(l.Width, l.Height)) Log.Warn($"[{Instance} @ 0x0] Input dimension too high for precise calculation, numbers will be rounded.");
    }

    private static bool IsRounded(int w, int h) => (ulong)(w / 32) * (ulong)(w / 32 + 1) * (ulong)(h / 32 * h / 32 + 1) > (ulong)(long.MaxValue / (BlockLcm * 255));

    private static ulong BlockSum(ReadOnlySpan<ulong> grid, ReadOnlySpan<byte> b, out int size)
    {
        int x0 = b[0] - 1, y0 = b[1] - 1, x1 = b[2], y1 = b[3];
        size = (y1 - y0) * (x1 - x0);
        ulong sum = grid[y1 * 32 + x1];
        if (x0 >= 0) sum -= grid[y1 * 32 + x0];
        if (y0 >= 0) sum -= grid[y0 * 32 + x1];
        if (x0 >= 0 && y0 >= 0) sum += grid[y0 * 32 + x0];
        return sum;
    }

    /// <summary>How many rows or columns of an axis belong to a cell of the grid, relative to the other cells.</summary>
    private static int CellFactor(int i, int size)
    {
        int d = size / 32;
        if (size % 32 == 0) return 1;
        return Edge(i + 1) - Edge(i) == d ? d + 1 : d;

        int Edge(int k) => size * k % 32 == 0 ? size * k / 32 - 1 : size * k / 32;
    }

    private void Measure(Frame f, Link l, out long scale, out long denominator)
    {
        int w = l.Width, h = l.Height;
        var grid = _grid;
        Array.Clear(grid);
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(0, y, w);
            var cells = grid.AsSpan(y * 32 / h * 32, 32);
            for (int i = 0, x = 0; i < 32; i++)
            {
                // the first column of the next cell
                int end = ((i + 1) * w + 31) / 32;
                uint sum = 0;
                foreach (byte b in s[x..end]) sum += b;
                cells[i] += sum;
                x = end;
            }
        }
        bool divide = IsRounded(w, h);
        long cell = h / 32 * (long)(h % 32 != 0 ? h / 32 + 1 : 1) * (w / 32) * (w % 32 != 0 ? w / 32 + 1 : 1);
        scale = divide ? 65536 : BlockLcm;
        ulong divisor = divide ? (ulong)cell : 1;
        for (int i = 0; i < 32; i++)
        {
            ulong row = 0;
            for (int j = 0; j < 32; j++)
            {
                row += grid[i * 32 + j] * (ulong)CellFactor(i, h) * (ulong)CellFactor(j, w) * (ulong)scale / divisor;
                grid[i * 32 + j] = i > 0 ? grid[i * 32 - 32 + j] + row : row;
            }
        }
        denominator = divide ? 1 : cell;
    }

    private void SetSignature(Fine fine, long scale, long denominator)
    {
        int f = 0, g = 0, w = 0;
        Array.Clear(_wordPower);
        foreach (var c in s_categories)
        {
            int n = c.Count;
            for (int j = 0; j < n; j++)
            {
                ulong left = 0, right = 0;
                int leftSize = 0, rightSize = 0;
                for (int k = 0; k < c.BlockCount; k++)
                {
                    ulong v = BlockSum(_grid, c.Blocks.AsSpan(4 * (j * c.BlockCount + k), 4), out int size);
                    if (k < c.Left) (left, leftSize) = (left + v, leftSize + size);
                    else (right, rightSize) = (right + v, rightSize + size);
                }
                long sum = (long)(left / (ulong)leftSize);
                if (c.Average) sum -= 128 * scale * denominator;
                else
                {
                    sum -= (long)(right / (ulong)rightSize);
                    _conflicts[g++] = (ulong)Math.Abs(sum * 8 / (scale * denominator));
                }
                _elements[j] = sum;
                _sorted[j] = (ulong)Math.Abs(sum);
            }
            var sorted = _sorted.AsSpan(0, n);
            sorted.Sort();
            long threshold = (long)sorted[(int)(n * 0.333)];
            for (int j = 0; j < n; j++, f++)
            {
                int ternary = _elements[j] < -threshold ? 0 : _elements[j] <= threshold ? 1 : 2;
                fine.Frame[f / 5] += (byte)(ternary * Powers[f % 5]);
                if (f != WordElements[w]) continue;
                int word = WordOrder[w] / 5;
                fine.Words[word] += (byte)(ternary * Powers[_wordPower[word]++]);
                if (w < 24) w++;
            }
        }
        _conflicts.AsSpan().Sort();
        fine.Confidence = (byte)Math.Min(_conflicts[_conflicts.Length / 2], 255);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var s = _streams[pad];
        int index = s.Frames.Count;
        var fine = new Fine { Pts = f.Pts, Index = index };
        s.Frames.Add(fine);
        Measure(f, Inputs[pad]!, out long scale, out long denominator);
        SetSignature(fine, scale, denominator);
        // segments of 90 frames that start every 45 frames
        if (index % CoarseSize == 0 && s.Second is not null) s.Segments.Add(s.Current = new() { First = index });
        if (index % CoarseSize == 45) s.Segments.Add(s.Second = new() { First = index });
        Add(s.Current);
        if (s.Second is not null) Add(s.Second);
        if (pad == 0) Send(0, f);
        else Graph.Recycle(f);

        void Add(Coarse c)
        {
            for (int i = 0; i < 5; i++) c.Data[31 * i + fine.Words[i] / 8] |= (byte)(128 >> fine.Words[i] % 8);
            c.Last = index;
        }
    }

    protected override void OnEof(int pad, long pts)
    {
        var s = _streams[pad];
        if (!_finished)
        {
            if (_filename.Length > 0 && !Export(s, Inputs[pad]!, FileName(pad)!))
            {
                // the C code then ends the output and looks at no other input
                _finished = true;
                SendEof(0, Rescale(pts, Inputs[pad]!.TimeBase, Out.TimeBase));
                return;
            }
            s.Exported = true;
            if (_mode != 0 && Array.TrueForAll(_streams, static s => s.Exported)) Compare();
        }
        // like request_frame of the C code, which returns the state of the last input
        if (pad != _streams.Length - 1 || _finished) return;
        _finished = true;
        SendEof(0, Rescale(pts, Inputs[pad]!.TimeBase, Out.TimeBase));
    }

    private bool Export(Stream s, Link l, string file)
    {
        if (s.Frames.Count == 0) return false;
        try
        {
            if (_xml) File.WriteAllText(file, ToXml(s, l), Encoding.ASCII);
            else File.WriteAllBytes(file, ToBinary(s, l));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Error($"[{Instance} @ 0x0] cannot open {(_xml ? "xml " : "")}file {file}: Invalid argument");
            return false;
        }
    }

    private static string ToXml(Stream s, Link l)
    {
        var b = new StringBuilder();
        void Line(int indent, FormattableString t) => b.Append(' ', indent).Append(t.ToString(CultureInfo.InvariantCulture)).Append('\n');
        long last = s.Frames[s.Segments[^1].Last].Pts;
        Line(0, $"<?xml version='1.0' encoding='ASCII' ?>");
        Line(0, $"<Mpeg7 xmlns=\"urn:mpeg:mpeg7:schema:2001\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:schemaLocation=\"urn:mpeg:mpeg7:schema:2001 schema/Mpeg7-2001.xsd\">");
        Line(2, $"<DescriptionUnit xsi:type=\"DescriptorCollectionType\">");
        Line(4, $"<Descriptor xsi:type=\"VideoSignatureType\">");
        Line(6, $"<VideoSignatureRegion>");
        Line(8, $"<VideoSignatureSpatialRegion>");
        Line(10, $"<Pixel>0 0 </Pixel>");
        Line(10, $"<Pixel>{l.Width - 1} {l.Height - 1} </Pixel>");
        Line(8, $"</VideoSignatureSpatialRegion>");
        Line(8, $"<StartFrameOfSpatialRegion>0</StartFrameOfSpatialRegion>");
        Line(8, $"<MediaTimeUnit>{l.TimeBase.Den / l.TimeBase.Num}</MediaTimeUnit>");
        Line(8, $"<MediaTimeOfSpatialRegion>");
        Line(10, $"<StartMediaTimeOfSpatialRegion>0</StartMediaTimeOfSpatialRegion>");
        Line(10, $"<EndMediaTimeOfSpatialRegion>{(ulong)last}</EndMediaTimeOfSpatialRegion>");
        Line(8, $"</MediaTimeOfSpatialRegion>");
        foreach (var c in s.Segments)
        {
            Line(8, $"<VSVideoSegment>");
            Line(10, $"<StartFrameOfSegment>{c.First}</StartFrameOfSegment>");
            Line(10, $"<EndFrameOfSegment>{c.Last}</EndFrameOfSegment>");
            Line(10, $"<MediaTimeOfSegment>");
            Line(12, $"<StartMediaTimeOfSegment>{(ulong)s.Frames[c.First].Pts}</StartMediaTimeOfSegment>");
            Line(12, $"<EndMediaTimeOfSegment>{(ulong)s.Frames[c.Last].Pts}</EndMediaTimeOfSegment>");
            Line(10, $"</MediaTimeOfSegment>");
            for (int i = 0; i < 5; i++)
            {
                b.Append(' ', 10).Append("<BagOfWords>");
                for (int k = 0; k < 243; k++) b.Append((c.Data[31 * i + k / 8] >> 7 - k % 8 & 1) != 0 ? '1' : '0').Append(k < 242 ? "  " : " ");
                b.Append("</BagOfWords>\n");
            }
            Line(8, $"</VSVideoSegment>");
        }
        foreach (var f in s.Frames)
        {
            Line(8, $"<VideoFrame>");
            Line(10, $"<MediaTimeOfFrame>{(ulong)f.Pts}</MediaTimeOfFrame>");
            Line(10, $"<FrameConfidence>{f.Confidence}</FrameConfidence>");
            b.Append(' ', 10).Append("<Word>");
            for (int i = 0; i < 5; i++) b.Append(CultureInfo.InvariantCulture, $"{f.Words[i]} ").Append(i < 4 ? " " : "");
            b.Append("</Word>\n").Append(' ', 10).Append("<FrameSignature>");
            for (int i = 0; i < 5 * FrameSize; i++) b.Append(i > 0 ? " " : "").Append(f.Frame[i / 5] / Powers[i % 5] % 3).Append(' ');
            b.Append("</FrameSignature>\n");
            Line(8, $"</VideoFrame>");
        }
        Line(6, $"</VideoSignatureRegion>");
        Line(4, $"</Descriptor>");
        Line(2, $"</DescriptionUnit>");
        Line(0, $"</Mpeg7>");
        return b.ToString();
    }

    private static byte[] ToBinary(Stream s, Link l)
    {
        int segments = (s.Frames.Count + 44) / 45;
        var buffer = new byte[(754 + segments * 1344 + s.Frames.Count * 690) / 8 + 8];
        int at = 0;
        Put(32, 1); // regions
        Put(1, 1); // the whole picture
        Put(32, 0);
        Put(16, (uint)(l.Width - 1));
        Put(16, (uint)(l.Height - 1));
        Put(32, 0);
        Put(32, (uint)s.Frames.Count);
        Put(16, (uint)(l.TimeBase.Den / l.TimeBase.Num));
        Put(1, 1);
        Put(32, 0);
        Put(32, (uint)s.Frames[s.Segments[^1].Last].Pts);
        Put(32, (uint)segments);
        foreach (var c in s.Segments)
        {
            Put(32, (uint)c.First);
            Put(32, (uint)c.Last);
            Put(1, 1);
            Put(32, (uint)s.Frames[c.First].Pts);
            Put(32, (uint)s.Frames[c.Last].Pts);
            for (int i = 0; i < 5; i++)
            {
                for (int j = 0; j < 30; j++) Put(8, c.Data[31 * i + j]);
                Put(3, (uint)c.Data[31 * i + 30] >> 5);
            }
        }
        Put(1, 0); // no compression
        foreach (var f in s.Frames)
        {
            Put(1, 1);
            Put(32, (uint)f.Pts);
            Put(8, f.Confidence);
            foreach (byte b in f.Words) Put(8, b);
            foreach (byte b in f.Frame) Put(8, b);
        }
        return buffer[..((at + 7) / 8)];

        void Put(int bits, uint v)
        {
            while (--bits >= 0)
            {
                buffer[at >> 3] |= (byte)((v >> bits & 1) << 7 - (at & 7));
                at++;
            }
        }
    }

    private void Compare()
    {
        for (int i = 0; i < _streams.Length; i++)
            for (int j = i + 1; j < _streams.Length; j++)
            {
                var m = Lookup(_streams[i], _streams[j]);
                if (m.Score == 0)
                {
                    Info($"no matching of video {i} and {j}");
                    continue;
                }
                Rational a = Inputs[i]!.TimeBase, b = Inputs[j]!.TimeBase;
                double ta = (double)_streams[i].Frames[m.First].Pts * a.Num / a.Den, tb = (double)_streams[j].Frames[m.Second].Pts * b.Num / b.Den;
                Info(string.Create(CultureInfo.InvariantCulture, $"matching of video {i} at {ta:F6} and {j} at {tb:F6}, {m.Frames} frames matching"));
                if (m.Whole) Info("whole video matching");
            }
    }

    /// <summary>get_jaccarddist: whether the words of two segments are similar.</summary>
    private bool IsSimilar(Coarse a, Coarse b)
    {
        int sum = 0, wide = 0;
        for (int i = 0; i < 5; i++)
        {
            int both = 0, any = 0;
            for (int j = 31 * i; j < 31 * i + 31; j++)
            {
                both += BitOperations.PopCount((uint)(a.Data[j] & b.Data[j]));
                any += BitOperations.PopCount((uint)(a.Data[j] | b.Data[j]));
            }
            int distance = 65536 - (both > 0 ? 65536 * both / any : 0);
            if (distance >= _wordDistance && ++wide > 2) return false;
            sum += distance;
            if (sum > _sumDistance) return false;
        }
        return true;
    }

    private Match Lookup(Stream a, Stream b)
    {
        var best = new Match();
        if (a.Frames.Count == 0 || b.Frames.Count == 0) return best;
        if (_distances is null)
        {
            _distances = new byte[243 * 243];
            for (int i = 0; i < 243; i++)
                for (int j = 0; j < 243; j++)
                    for (int p = 1; p < 243; p *= 3) _distances[i * 243 + j] += (byte)Math.Abs(i / p % 3 - j / p % 3);
        }
        foreach (var ca in a.Segments)
            foreach (var cb in b.Segments)
            {
                if (!IsSimilar(ca, cb)) continue;
                var candidates = FindCandidates(a.Frames, ca.First, b.Frames, cb.First);
                if (candidates.Count > 0) best = Evaluate(a.Frames, b.Frames, candidates, best);
                if (best.Whole) return best;
            }
        return best;
    }

    private int Distance(Fine a, Fine b)
    {
        int sum = 0;
        for (int i = 0; i < FrameSize; i++) sum += _distances![a.Frame[i] * 243 + b.Frame[i]];
        return sum;
    }

    /// <summary>get_matching_parameters: frame rate ratios and offsets by a Hough transform. The last frame of a stream is never used.</summary>
    private List<Match> FindCandidates(List<Fine> a, int firstA, List<Fine> b, int firstB)
    {
        const int Offsets = 181;
        int na = Math.Min(CoarseSize, a.Count - 1 - firstA), nb = Math.Min(CoarseSize, b.Count - 1 - firstB);
        var pairs = new (int Distance, List<int> Positions)[Math.Max(na, 0)];
        for (int i = 0; i < pairs.Length; i++)
        {
            pairs[i] = (99999, []);
            for (int j = 0; j < nb; j++)
            {
                int d = Distance(a[firstA + i], b[firstB + j]);
                if (d >= _frameDistance || d > pairs[i].Distance) continue;
                if (d < pairs[i].Distance) pairs[i].Positions.Clear();
                pairs[i].Distance = d;
                pairs[i].Positions.Add(j);
            }
        }
        var space = new (int Distance, int Score, int First, int Second)[60 * Offsets];
        for (int i = 0; i < space.Length; i++) space[i].Distance = 99999;
        int max = 0;
        for (int i = 0; i < pairs.Length; i++)
            foreach (int p in pairs[i].Positions)
                for (int k = i + 1; k < pairs.Length; k++)
                    foreach (int q in pairs[k].Positions)
                    {
                        // an unsigned division in the C code: only integers, and nothing for smaller positions
                        if (p >= q) continue;
                        double m = (q - p) / (k - i);
                        int rate = (int)(m * 30 + 0.5);
                        if (rate is <= 0 or > 60) continue;
                        int offset = p - (int)(m * i + 0.5);
                        if (offset is <= -90 or >= 90) continue;
                        ref var h = ref space[(rate - 1) * Offsets + offset + 90];
                        bool first = pairs[i].Distance < pairs[k].Distance;
                        int d = first ? pairs[i].Distance : pairs[k].Distance;
                        if (d < h.Distance) (h.Distance, h.First, h.Second) = (d, firstA + (first ? i : k), firstB + (first ? p : q));
                        max = Math.Max(max, ++h.Score);
                    }
        var r = new List<Match>();
        if (max == 0) return r;
        max = (int)(0.7 * max);
        for (int i = 0; i < 60; i++)
            for (int j = 0; j < 90; j++)
            {
                ref var h = ref space[i * Offsets + j];
                if (max < h.Score) r.Add(new() { Ratio = (i + 1.0) / 30, Score = h.Score, First = h.First, Second = h.Second });
            }
        return r;
    }

    /// <summary>iterate_frame: moves on in both streams; false at an end. A stream that has moved before the other one ended stays there.</summary>
    private static bool Iterate(double ratio, ref int a, int countA, ref int b, int countB, int frames, ref int length, int direction)
    {
        int step = (int)(frames * ratio - (frames - 1) * ratio) == 1 ? direction : 2 * direction;
        bool byA = ratio >= 1.0;
        if (!Move(ref byA ? ref a : ref b, byA ? countA : countB, direction)) return false;
        if (!byA) length++;
        if (!Move(ref byA ? ref b : ref a, byA ? countB : countA, step)) return false;
        if (byA) length++;
        return true;

        static bool Move(ref int p, int count, int by)
        {
            if (p + by < 0 || p + by >= count) return false;
            p += by;
            return true;
        }
    }

    /// <summary>evaluate_parameters. Counters and the direction are not reset between candidates.</summary>
    private Match Evaluate(List<Fine> fa, List<Fine> fb, List<Match> candidates, Match best)
    {
        int sum = 0, length = 1, frames = 0, good = 0, goodA = 0, goodB = 0, bad = 0;
        bool forward = true, end = false, begin = false;
        double min = best.Distance;
        foreach (var c in candidates)
        {
            var (a, b) = (c.First, c.Second);
            while (true)
            {
                int d = Distance(fa[a], fb[b]);
                if (d > _frameDistance)
                {
                    if (fa[a].Confidence >= 1 || fb[b].Confidence >= 1) bad++;
                    if (bad > 2)
                    {
                        if (!forward) break;
                        (a, b, forward) = (c.First, c.Second, false);
                    }
                }
                else
                {
                    sum += d;
                    good++;
                    bad = 0;
                    if (fa[a].Confidence < 1) goodA++;
                    if (fb[b].Confidence < 1) goodB++;
                }
                frames++;
                bool moved = Iterate(c.Ratio, ref a, fa.Count, ref b, fb.Count, frames, ref length, forward ? 1 : -1);
                if (!moved && forward)
                {
                    end = true;
                    (a, b, forward) = (c.First, c.Second, false);
                    moved = Iterate(c.Ratio, ref a, fa.Count, ref b, fb.Count, frames, ref length, -1);
                }
                if (!moved)
                {
                    begin = true;
                    break;
                }
                if (_minLength != 0 && length >= _minLength) break;
            }
            if (length < _minLength || (double)good / frames < _goodRatio || good * 0.5 <= Math.Max(goodA, goodB)) continue;
            double mean = (double)sum / good;
            bool whole = begin && end;
            if (mean < min || whole || _mode == 2)
            {
                min = mean;
                best = new() { Distance = mean, Frames = length, Ratio = c.Ratio, Score = c.Score, First = c.First, Second = c.Second, Whole = whole };
            }
            if (whole || _mode == 2) break;
        }
        return best;
    }
}
