// Port of decode_wmv9 and wmv9_init in libavcodec/mss2.c (LGPL-2.1-or-later).
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.MpvConst;
using static FFmpeg.Codec.Vc1.Vc1Dec;
using static FFmpeg.Codec.Vc1.Vc1Tables;

namespace FFmpeg.Codec.Vc1;

/// <summary>The WMV9 intra pictures inside MS Windows Media Video V9 Screen (MSS2), without a sequence header.</summary>
internal sealed class Wmv9Rectangle : IDisposable
{
    private readonly VC1Context _v;
    private readonly AvCtx _avctx = new();

    public Wmv9Rectangle(int width, int height)
    {
        var a = _avctx;
        a.CodecId = (int)CodecId.Mss2;
        (a.Width, a.Height, a.CodedWidth, a.CodedHeight) = (width, height, width, height);
        var s = new MpvCtx(a, static _ => { }) { Pictures = new(), EvenMbHeight = true, CodecId = a.CodecId, Width = width, Height = height };
        var v = _v = new VC1Context
        {
            S = s, Pq = 0xff, OutputWidth = width, OutputHeight = height, Profile = 1, Chromaformat = 1,
            Zz8x4 = Wmv2ScantableA.H(), Zz4x8 = Wmv2ScantableB.H(), FrmrtqPostproc = 7, BitrtqPostproc = 31,
            ResFasttx = 1, Dquant = 1, Vstransform = 1, ResRtmFlag = 1, LoopFilter = 1,
        };
        Vc1InitTransposedScantables(v);
        s.Init();
        v.AllocTables();
        s.LowDelay = 1;
    }

    public MpvWorkPic Picture => _v.S.CurPic;
    /// <summary>Bit 0: half the width, bit 1: half the height.</summary>
    public int Respic => _v.Respic;

    /// <summary>Decodes a rectangle of w x h pixels to the top left of Picture. False when the header is damaged or not of an I frame.</summary>
    public bool Decode(HPtr<byte> data, int size, int w, int h)
    {
        var v = _v;
        var s = v.S;
        s.ReleasePictures();
        v.Gb.Init(data, size * 8);
        v.LoopFilter = 1;
        if (Vc1ParseFrameHeader(v, v.Gb) < 0 || s.PictType != AV_PICTURE_TYPE_I) return false;
        s.FrameStart();
        v.EndMbX = w + 15 >> 4;
        s.EndMbY = h + 15 >> 4;
        if ((v.Respic & 1) != 0) v.EndMbX = v.EndMbX + 1 >> 1;
        if ((v.Respic & 2) != 0) s.EndMbY = s.EndMbY + 1 >> 1;
        Vc1DecodeBlocks(v);
        return true;
    }

    public void Dispose() => _v.S.ReleasePictures();
}
