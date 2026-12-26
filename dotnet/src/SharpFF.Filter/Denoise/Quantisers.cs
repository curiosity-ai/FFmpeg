// Port of libavfilter/vf_qp.c and libavutil/video_enc_params.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>AV_FRAME_DATA_VIDEO_ENC_PARAMS side data: the layout of libavutil/video_enc_params.h.</summary>
internal static class VideoEncodingParameters
{
    public const int SideDataType = 19;

    public static int Delta(byte[] d, int block)
    {
        long at = BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(8)) + block * BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(16));
        return BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan((int)at + 16));
    }

    public static byte[] Create(int blocks, int qp)
    {
        var d = new byte[64 + 20 * blocks];
        BinaryPrimitives.WriteInt32LittleEndian(d, blocks);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(8), 64);
        BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(16), 20);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(24), 2);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(28), qp);
        return d;
    }
}

public sealed class QpFilter : VideoFilter
{
    private Expr? _expr;
    private string _text = "";
    private bool _perBlock;
    private readonly sbyte[] _lut = new sbyte[257];
    private readonly double[] _vars = new double[6];
    private int _w, _h;

    protected internal override void ConfigureOutput(Link o)
    {
        (_w, _h) = ((In.Width + 15) >> 4, (In.Height + 15) >> 4);
        if (Options.Str("qp") is not { Length: > 0 } s) return;
        _text = s;
        _expr = Expr.Parse(s, ["known", "qp", "x", "y", "w", "h"]);
        for (int i = -129; i < 128; i++)
        {
            double v = Eval(i != -129, i, double.NaN, double.NaN);
            if (double.IsNaN(v))
            {
                if (!s.AsSpan().ContainsAny('x', 'y')) throw Invalid($"qp: '{_text}' is not a number");
                _perBlock = true;
            }
            _lut[i + 129] = (sbyte)ToInt64(v);
        }
    }

    private static long ToInt64(double v) => float.IsNaN((float)v) || Math.Abs(v) >= 9.2e18 ? long.MinValue : (long)MathF.Round((float)v);

    private double Eval(bool known, double qp, double x, double y)
    {
        (_vars[0], _vars[1], _vars[2], _vars[3], _vars[4], _vars[5]) = (known ? 1 : 0, qp, x, y, _w, _h);
        return _expr!.Eval(_vars);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_expr is null || !Enabled)
        {
            Send(0, f);
            return;
        }
        int n = _w * _h, global = 0;
        byte[]? raw = f.SideData?.Find(static s => s.Type == VideoEncodingParameters.SideDataType)?.Data, old = raw;
        if (old is not null)
        {
            int blocks = BinaryPrimitives.ReadInt32LittleEndian(old);
            if (BinaryPrimitives.ReadInt32LittleEndian(old.AsSpan(24)) == 2 && (blocks == n || blocks == 0)) global = (sbyte)BinaryPrimitives.ReadInt32LittleEndian(old.AsSpan(28));
            else old = null;
            if (blocks == 0) old = null;
        }
        var d = VideoEncodingParameters.Create(_perBlock || raw is not null ? n : 0, _perBlock || raw is not null ? 0 : _lut[0]);
        if (_perBlock || raw is not null)
            for (int i = 0; i < n; i++)
            {
                int q = global + (old is null ? 0 : VideoEncodingParameters.Delta(old, i));
                BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(64 + 20 * i + 16), _perBlock ? (int)ToInt64(Eval(raw is not null, raw is null ? double.NaN : q, i % _w, i / _w)) : _lut[129 + (sbyte)q]);
            }
        // the reference appends a second entry, but readers find the first one
        (f.SideData ??= []).Add(new SideData(VideoEncodingParameters.SideDataType, d));
        Send(0, f);
    }
}
