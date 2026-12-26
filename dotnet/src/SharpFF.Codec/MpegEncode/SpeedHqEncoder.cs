// Port of libavcodec/speedhqenc.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using T = SharpFF.Codec.MpegEncode.MpegEncTables;

namespace SharpFF.Codec.MpegEncode;

/// <summary>NewTek SpeedHQ: intra only, MPEG-2 like coefficients in a little-endian bitstream with four interleaved slices.</summary>
internal sealed class SpeedHqEncoder : MpvEnc
{
    private const int Elements = 121;
    private static readonly byte[] s_maxLevel = new byte[64], s_indexRun = new byte[64], s_length;
    /// <summary>[run * 64 + level] = code &lt;&lt; 8 | bits without the sign; 0 = escape.</summary>
    private static readonly uint[] s_codes = new uint[4096];
    /// <summary>[(chroma ? 12 : 0) + size]: size codes with the bits in reverse order.</summary>
    private static ReadOnlySpan<ushort> DcCode => [0x1, 0x0, 0x2, 0x5, 0x3, 0x7, 0xF, 0x1F, 0x3F, 0x7F, 0xFF, 0x1FF, 0x0, 0x2, 0x1, 0x3, 0x7, 0xF, 0x1F, 0x3F, 0x7F, 0xFF, 0x1FF, 0x3FF];

    private int _sliceStart;

    static SpeedHqEncoder()
    {
        Mpeg12Enc.LevelRun(T.SpeedHqRun, T.SpeedHqLevel, s_maxLevel, s_indexRun, Elements);
        for (int run = 0; run < 64; run++)
            for (int l = 1; l <= s_maxLevel[run]; l++)
            {
                int c = s_indexRun[run] + l - 1;
                s_codes[run * 64 + l] = (uint)(T.SpeedHqVlc[2 * c] << 8 | T.SpeedHqVlc[2 * c + 1]);
            }
        // ff_mpeg1_init_uni_ac_vlc takes the element after the 111 codes of MPEG-1 for the escape code here, too.
        var bits = new byte[Elements + 2];
        for (int i = 0; i < bits.Length; i++) bits[i] = (byte)T.SpeedHqVlc[2 * i + 1];
        s_length = Mpeg12Enc.AcLength(s_maxLevel, s_indexRun, bits);
    }

    public SpeedHqEncoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        if (par.Width > 65500 || par.Height > 65500) throw Invalid("SpeedHQ does not support resolutions above 65500x65500");
        if (par.Width % 16 != 0) throw SharpFFException.NotSupported("width must be a multiple of 16");
        par.CodecTag = Bytes.Tag("SHQ" + (par.PixelFormat == PixelFormat.Yuv420p ? '0' : par.PixelFormat == PixelFormat.Yuv422p ? '2' : '4'));
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new SpeedHqEncoder(par, timeBase, options);

    protected override void Setup()
    {
        if (AdaptiveQuant || (MpvFlags & MpvFlag.QpRd) != 0) throw Invalid("SpeedHQ does not support macroblock quantization");
        Format = OutFormat.SpeedHq;
        LowDelay = IntraOnly = true;
        (MinQCoeff, MaxQCoeff) = (-2048, 2047);
        IntraAcLength = IntraAcLastLength = IntraChromaAcLength = IntraChromaAcLastLength = s_length;
        var dc = new byte[32];
        dc.AsSpan().Fill(1);
        Main.YDcScaleTable = Main.CDcScaleTable = dc;
    }

    protected override void EncodePictureHeader()
    {
        var s = Main;
        s.Pb.PutLe(8, (uint)(100 - s.QScale * 2));
        s.Pb.PutLe(24, 4); // no second field
        _sliceStart = 4;
        s.Pb.PutLe(24, 0); // length of the first slice, filled in later
    }

    public override void EndSlice(MpvContext s, int lastMbY)
    {
        ref var pb = ref s.Pb;
        pb.FlushLe();
        int end = pb.Pos - pb.Start, len = end - _sliceStart;
        var d = pb.Buf.AsSpan(pb.Start + _sliceStart, 3);
        (d[0], d[1], d[2]) = ((byte)len, (byte)(len >> 8), (byte)(len >> 16));
        _sliceStart = end;
        pb.PutLe(24, 0);
    }

    /// <summary>ff_speedhq_mb_y_order_to_mb: slice n holds the rows n, n + 4, n + 8...</summary>
    public override int MapRow(MpvContext s, int order, int passes)
    {
        int row = order, slice = 0;
        for (int n; row >= (n = s.MbHeight / 4 + (slice < s.MbHeight % 4 ? 1 : 0)); slice++) row -= n;
        if (row == 0 && order != s.StartMbY) EndSlice(s, 0);
        s.LastDc.AsSpan().Fill(1024);
        return row * 4 + slice;
    }

    private static void EncodeBlock(MpvContext s, int n)
    {
        var block = s.Block(n);
        var pb = s.Pb;
        int component = n <= 3 ? 0 : (n & 1) + 1, dc = block[0], diff = s.LastDc[component] - dc;
        s.LastDc[component] = dc;
        int size = diff == 0 ? 0 : BitOperations.Log2((uint)Math.Abs(diff)) + 1;
        if (diff < 0) diff--;
        int bits = component == 0 ? Mpeg12Data.DcLumBits[size] : Mpeg12Data.DcChromaBits[size];
        pb.PutLe(bits + size, DcCode[(component == 0 ? 0 : 12) + size] | (uint)(diff & (1 << size) - 1) << bits);
        var scan = s.M.IntraScan.Perm;
        int prev = 0, last = s.BlockLastIndex[n];
        for (int i = 1; i <= last; i++)
        {
            int level = block[scan[i] & 63];
            if (level == 0) continue;
            int run = i - prev - 1, a = Math.Abs(level);
            prev = i;
            uint code = a < 64 ? s_codes[run * 64 + a] : 0;
            if (code != 0)
            {
                int len = (int)(code & 0xFF);
                pb.PutLe(len + 1, code >> 8 | (level < 0 ? 1u << len : 0));
            }
            else pb.PutLe(24, (uint)(0x20 | run << 6 | (level + 2048) << 12));
        }
        pb.PutLe(4, 6);
        s.Pb = pb;
    }

    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        for (int i = 0; i < 6; i++) EncodeBlock(s, i);
        if (s.ChromaFormat == 3)
            foreach (byte i in (ReadOnlySpan<byte>)[8, 9, 6, 7, 10, 11]) EncodeBlock(s, i);
        else if (s.ChromaFormat == 2)
        {
            EncodeBlock(s, 6);
            EncodeBlock(s, 7);
        }
        s.ITexBits += s.BitsDiff();
    }
}
