// Port of kvazaar src/context.c, src/cabac.h and the tables of src/cabac.c and src/rdo.c (BSD-3-Clause; Copyright (c) 2021, Tampere
// University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.

namespace SharpFF.Codec.Kvazaar;

/// <summary>Positions of the context models in <see cref="Cabac.Models"/>, and their initial values.</summary>
internal static class Ctx
{
    public const int SaoMerge = 0;
    public const int SaoType = 1;
    public const int SplitFlag = 2;
    public const int IntraMode = 5;
    public const int ChromaMode = 6;
    public const int InterDir = 8;
    public const int TransformSplit = 13;
    public const int CbfLuma = 16;
    public const int CbfChroma = 20;
    public const int QpDelta = 24;
    public const int PartSize = 26;
    public const int SigGroup = 30;
    public const int SigLuma = 34;
    public const int SigChroma = 61;
    public const int LastYLuma = 76;
    public const int LastYChroma = 91;
    public const int LastXLuma = 106;
    public const int LastXChroma = 121;
    public const int OneLuma = 136;
    public const int OneChroma = 152;
    public const int AbsLuma = 160;
    public const int AbsChroma = 164;
    public const int PredMode = 166;
    public const int Skip = 167;
    public const int MergeIndex = 170;
    public const int MergeFlag = 171;
    public const int TransquantBypass = 172;
    public const int Mvd = 173;
    public const int RefPic = 175;
    public const int MvpIndex = 177;
    public const int RootCbf = 179;
    public const int TransformSkipLuma = 180;
    public const int TransformSkipChroma = 181;
    public const int Count = 182;

    /// <summary>init_value of each model for B, P and I slices.</summary>
    public static ReadOnlySpan<byte> InitValues =>
    [
        // B slices
        153, 160, 107, 139, 126, 183, 152, 139, 95, 79, 63, 31, 31, 224, 167, 122, 153, 111, 154, 154, 149, 92, 167, 154, 154, 154, 154, 139,
        154, 154, 121, 140, 61, 154, 170, 154, 139, 153, 139, 123, 123, 63, 124, 166, 183, 140, 136, 153, 154, 166, 183, 140, 136, 153, 154, 166,
        183, 140, 136, 153, 154, 170, 153, 138, 138, 122, 121, 122, 121, 167, 151, 183, 140, 151, 183, 140, 125, 110, 124, 110, 95, 94, 125, 111,
        111, 79, 125, 126, 111, 111, 79, 108, 123, 93, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 125, 110, 124, 110, 95, 94,
        125, 111, 111, 79, 125, 126, 111, 111, 79, 108, 123, 93, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 196, 167, 167,
        154, 152, 167, 182, 182, 134, 149, 136, 153, 121, 136, 122, 169, 208, 166, 167, 154, 152, 167, 182, 107, 167, 91, 107, 107, 167, 134, 197,
        185, 201, 137, 154, 154, 169, 198, 153, 153, 168, 154, 79, 139, 139,
        // P slices
        153, 185, 107, 139, 126, 154, 152, 139, 95, 79, 63, 31, 31, 124, 138, 94, 153, 111, 154, 154, 149, 107, 167, 154, 154, 154, 154, 139,
        154, 154, 121, 140, 61, 154, 155, 154, 139, 153, 139, 123, 123, 63, 153, 166, 183, 140, 136, 153, 154, 166, 183, 140, 136, 153, 154, 166,
        183, 140, 136, 153, 154, 170, 153, 123, 123, 107, 121, 107, 121, 167, 151, 183, 140, 151, 183, 140, 125, 110, 94, 110, 95, 79, 125, 111,
        110, 78, 110, 111, 111, 95, 94, 108, 123, 108, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 125, 110, 94, 110, 95, 79,
        125, 111, 110, 78, 110, 111, 111, 95, 94, 108, 123, 108, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 196, 196, 167,
        154, 152, 167, 182, 182, 134, 149, 136, 153, 121, 136, 137, 169, 194, 166, 167, 154, 167, 137, 182, 107, 167, 91, 122, 107, 167, 149, 197,
        185, 201, 122, 110, 154, 140, 198, 153, 153, 168, 154, 79, 139, 139,
        // I slices
        153, 200, 139, 141, 157, 184, 63, 139, 154, 154, 154, 154, 154, 153, 138, 138, 111, 141, 154, 154, 94, 138, 182, 154, 154, 154, 184, 154,
        154, 154, 91, 171, 134, 141, 111, 111, 125, 110, 110, 94, 124, 108, 124, 107, 125, 141, 179, 153, 125, 107, 125, 141, 179, 153, 125, 107,
        125, 141, 179, 153, 125, 140, 139, 182, 182, 152, 136, 152, 136, 153, 136, 139, 111, 136, 139, 111, 110, 110, 124, 125, 140, 153, 125, 127,
        140, 109, 111, 143, 127, 111, 79, 108, 123, 63, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 110, 110, 124, 125, 140, 153,
        125, 127, 140, 109, 111, 143, 127, 111, 79, 108, 123, 63, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 140, 92, 137, 138,
        140, 152, 138, 139, 153, 74, 149, 92, 139, 107, 122, 152, 140, 179, 166, 182, 140, 227, 122, 197, 138, 153, 136, 167, 152, 152, 154, 154,
        154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 139, 139,
    ];
}
