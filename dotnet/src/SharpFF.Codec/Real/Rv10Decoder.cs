// Port of libavcodec/rv10.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Real;

/// <summary>RealVideo 1.0 and 2.0: H.263 with different headers.</summary>
internal sealed class Rv10Decoder : H263Decoder
{
    private const int ErrorHeader = -1, ErrorSkipFrame = -123;

    private static ReadOnlySpan<byte> SymRunLen =>
    [
        0, 0, 1, 0, 255, 0, 3, 1, 254, 1, 7, 3, 252, 3, 15, 7, 248, 7, 31, 15,
        240, 15, 63, 31, 224, 31, 127, 63, 192, 63, 255, 127, 128, 127, 127, 255, 128, 255,
    ];

    private static readonly Vlc s_dcLum = BuildVlc([1, 0, 2, 4, 8, 16, 32, 0, 64, 0, 128, 0, 256, 0, 512], SymRunLen);
    private static readonly Vlc s_dcChrom = BuildVlc([1, 2, 4, 0, 8, 0, 16, 0, 32, 0, 64, 0, 128, 0, 256], SymRunLen[..^4]);
    private static readonly byte[] s_aicDcScale = Mpeg4Tables.AicDcScale.ToArray();

    private readonly bool _rv20;
    private readonly uint _subId;
    private readonly int _version, _origWidth, _origHeight;
    private readonly int[] _lastDc = new int[3];
    private readonly bool[] _firstDcCoded = new bool[3];

    public Rv10Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        var extra = Par.ExtraData;
        if (extra.Length < 8) throw SharpFFException.InvalidData("Extradata is too small.");
        _rv20 = par.CodecId == CodecId.Rv20;
        (_origWidth, _origHeight) = (Width, Height);
        LongVectors = (extra[3] & 1) != 0;
        _subId = BinaryPrimitives.ReadUInt32BigEndian(extra.AsSpan(4));
        if (_rv20)
        {
            ModifiedQuant = true;
            ChromaQScaleTable = ChromaTable;
        }
        uint micro = _subId >> 12 & 0xFF;
        switch (_subId >> 28)
        {
            case 1:
                _version = micro != 0 ? 3 : 1;
                Obmc = micro == 2;
                break;
            case 2:
                if (Minor >= 2) LowDelay = false;
                break;
            default: throw SharpFFException.NotSupported($"unknown header {_subId:X}");
        }
        Par.VideoDelay = LowDelay ? 0 : 1;
        InitContext();
    }

    private uint Minor => _subId >> 20 & 0xFF;

    private static Vlc BuildVlc(ReadOnlySpan<int> lenCount, ReadOnlySpan<byte> runs)
    {
        var symbols = new List<int>();
        var lengths = new List<sbyte>();
        for (int i = 0; i < runs.Length; i += 2)
            for (int k = 0; k <= runs[i + 1]; k++) symbols.Add(runs[i] - k & 0xFF);
        for (int i = 0; i < lenCount.Length; i++)
            for (int k = 0; k < lenCount[i]; k++) lengths.Add((sbyte)(i + 2));
        return Vlc.FromLengths(9, lengths.ToArray(), symbols.ToArray());
    }

    protected override int DecodeIntraDc(ref BitReader gb, int n)
    {
        if (_rv20 || _version != 3 || PictType != PictureType.I) return base.DecodeIntraDc(ref gb, n);
        int c = n <= 3 ? 0 : n - 3, level = _lastDc[c];
        if (!_firstDcCoded[c])
        {
            _firstDcCoded[c] = true;
            return level;
        }
        int diff;
        // all codes with these prefixes have the same length and value
        if (n < 4 ? gb.Peek(7) == 0x7F : gb.Peek(9) == 0x1FE)
        {
            gb.Skip(18);
            diff = 255;
        }
        else diff = gb.ReadVlc(n < 4 ? s_dcLum : s_dcChrom);
        return diff < 0 ? -1 : _lastDc[c] = level + diff & 0xFF;
    }

    protected override int DecodeHeader(ref BitReader gb) => throw new InvalidOperationException();

    /// <summary>rv10_decode_picture_header: number of macroblocks or a negative value.</summary>
    private int Rv10Header(ref BitReader gb)
    {
        gb.Skip(1);
        PictType = gb.ReadBit() ? PictureType.P : PictureType.I;
        if (gb.ReadBit()) throw SharpFFException.NotSupported("PB-frame");
        QScale = (int)gb.Read(5);
        if (QScale == 0) return ErrorHeader;
        if (PictType == PictureType.I && _version == 3)
            for (int i = 0; i < 3; i++) _lastDc[i] = (int)gb.Read(8);
        int xy = MbX + MbY * MbWidth, count;
        if (gb.Peek(12) == 0 || xy != 0 && xy < MbNum)
        {
            MbX = (int)gb.Read(6);
            MbY = (int)gb.Read(6);
            count = (int)gb.Read(12);
        }
        else
        {
            MbX = MbY = 0;
            count = MbNum;
        }
        gb.Skip(3);
        return count;
    }

    private static bool ValidSize(int w, int h) => w > 0 && h > 0 && (w + 128L) * (h + 128L) < int.MaxValue / 8;

    /// <summary>rv20_decode_picture_header.</summary>
    private int Rv20Header(ref BitReader gb, int wholeSize)
    {
        PictType = gb.Read(2) switch { 2 => PictureType.P, 3 => PictureType.B, _ => PictureType.I };
        if (PictType == PictureType.B && (LowDelay || LastPic is null)) return ErrorHeader;
        if (gb.ReadBit()) return ErrorHeader;
        QScale = (int)gb.Read(5);
        if (QScale == 0) return ErrorHeader;
        if (Minor >= 2) LoopFilterOn = gb.ReadBit();
        long seq = Minor <= 1 ? (int)gb.Read(8) << 7 : (int)gb.Read(13) << 2;

        byte[] extra = Par.ExtraData;
        int rprMax = extra[1] & 7;
        if (rprMax != 0)
        {
            int f = (int)gb.Read(System.Numerics.BitOperations.Log2((uint)rprMax) + 1), w = _origWidth, h = _origHeight;
            if (f != 0)
            {
                if (extra.Length < 8 + 2 * f) return ErrorHeader;
                (w, h) = (4 * extra[6 + 2 * f], 4 * extra[7 + 2 * f]);
            }
            if (w != Width || h != Height || !ContextInitialized)
            {
                if (!ValidSize(w, h) || wholeSize < (w + 15) / 16 * ((h + 15) / 16) / 8) return ErrorHeader;
                // attempt to keep the aspect during typical resolution switches
                var old = Par.SampleAspectRatio.Num == 0 ? new Rational(1, 1) : Par.SampleAspectRatio;
                if (2L * w * Height == (long)h * Width) Par.SampleAspectRatio = old * new Rational(2, 1);
                if ((long)w * Height == 2L * h * Width) Par.SampleAspectRatio = old * new Rational(1, 2);
                (Width, Height) = (Par.Width, Par.Height) = (w, h);
                InitContext();
            }
        }
        if (!ValidSize(Width, Height)) return ErrorHeader;

        DecodeMba(ref gb, MbWidth, MbNum);
        int pos = MbX + MbY * MbWidth;
        seq |= Time & ~0x7FFFL;
        if (seq - Time > 0x4000) seq -= 0x8000;
        if (seq - Time < -0x4000) seq += 0x8000;
        if (seq != Time)
        {
            Time = seq;
            if (PictType != PictureType.B)
            {
                PpTime = (ushort)(Time - LastNonBTime);
                LastNonBTime = Time;
            }
            else PbTime = (ushort)(PpTime - (LastNonBTime - Time));
        }
        if (PictType == PictureType.B)
        {
            if (PpTime <= PbTime || PpTime <= PpTime - PbTime || PpTime == 0) return ErrorSkipFrame;
            InitDirectMv();
        }
        NoRounding = gb.ReadBit();
        if (Minor <= 1 && PictType == PictureType.B) gb.Skip(5);
        H263Aic = PictType == PictureType.I;
        YDcScaleTable = CDcScaleTable = H263Aic ? s_aicDcScale : ConstDcScale;
        LoopFilterOn = true;
        return MbNum - pos;
    }

    /// <summary>rv10_decode_packet: the number of bits that belong to the slice.</summary>
    private int DecodeSlice(byte[] data, int offset, int size, int size2, int wholeSize)
    {
        var gb = new BitReader(data.AsSpan(offset), Math.Max(size, size2));
        int active = size * 8;
        int count = _rv20 ? Rv20Header(ref gb, wholeSize) : Rv10Header(ref gb);
        if (count < 0) throw SharpFFException.InvalidData("HEADER ERROR");
        if (MbX >= MbWidth || MbY >= MbHeight) throw SharpFFException.InvalidData($"POS ERROR {MbX} {MbY}");
        if (count > MbNum - (MbY * MbWidth + MbX)) throw SharpFFException.InvalidData("COUNT ERROR");
        if (wholeSize < MbNum / 8) throw SharpFFException.InvalidData("frame too small");
        if (MbX == 0 && MbY == 0 || CurPic is null)
        {
            if (CurPic is not null)
            {
                ConcealmentFrameEnd();
                MbX = MbY = ResyncMbX = ResyncMbY = 0;
            }
            FrameStart();
            ConcealmentFrameStart();
        }
        else if (CurPic.Type != PictType) throw SharpFFException.InvalidData("Slice type mismatch");

        if (!_rv20) FirstSliceLine |= MbY == 0;
        else
        {
            FirstSliceLine = true;
            ResyncMbX = MbX;
        }
        int startX = MbX;
        ResyncMbY = MbY;
        SetQScale(QScale);
        _firstDcCoded.AsSpan().Clear();
        InitBlockIndex();
        for (MbNumLeft = count; MbNumLeft > 0; MbNumLeft--)
        {
            UpdateBlockIndex();
            (MvDir, MvType) = (DirForward, Mv16x16);
            int ret = DecodeMb(ref gb), at = gb.Position;
            // repeat the slice end check with the active size
            if (ret != SliceError && active >= at)
            {
                uint v = gb.Peek(16);
                if (at + 16 > active) v >>= at + 16 - active;
                if (v == 0) ret = SliceEnd;
            }
            if (ret != SliceError && active < at && 8 * size2 >= at)
            {
                active = size2 * 8;
                ret = SliceOk;
            }
            if (ret == SliceError || active < at) throw SharpFFException.InvalidData($"ERROR at MB {MbX} {MbY}");
            if (PictType != PictureType.B) UpdateMotionVal();
            Reconstruct();
            if (LoopFilterOn) LoopFilter();
            if (++MbX == MbWidth)
            {
                MbX = 0;
                MbY++;
                InitBlockIndex();
            }
            if (MbX == ResyncMbX) FirstSliceLine = false;
            if (ret == SliceEnd) break;
        }
        AddSlice(startX, ResyncMbY, MbX - 1, MbY, MbEnd);
        return active;
    }

    /// <summary>The C decoder does not output the last reference picture either.</summary>
    protected override void Drain() { }

    /// <summary>rv10_decode_frame.</summary>
    protected override void Decode(Packet packet)
    {
        CurrentPacket = packet;
        (FramePts, FrameDuration) = (packet.Pts, packet.Duration);
        int size = packet.Size;
        if (size == 0) return;
        var pointer = packet.Pointer;
        byte[] data = pointer.A!;
        int start = pointer.O, count = data[start] + 1;
        size--;
        if (size <= 8 * count) throw SharpFFException.InvalidData($"Invalid slice count: {count}.");
        int header = start + 5;
        start += 1 + 8 * count;
        size -= 8 * count;
        for (int i = 0; i < count; i++)
        {
            uint offset = Offset(i);
            if (offset >= size) throw SharpFFException.InvalidData("invalid slice offset");
            int n = (int)((i + 1 == count ? (uint)size : Offset(i + 1)) - offset), n2 = (int)((i + 2 >= count ? (uint)size : Offset(i + 2)) - offset);
            if (n <= 0 || n2 <= 0 || offset + (long)Math.Max(n, n2) > size) throw SharpFFException.InvalidData("invalid slice size");
            if (DecodeSlice(data, start + (int)offset, n, n2, size) > 8 * n) i++;
        }
        if (CurPic is null || MbY < MbHeight) return;
        ConcealmentFrameEnd();
        if (PictType == PictureType.B || LowDelay) Emit(CurPic);
        else if (LastPic is not null) Emit(LastPic);
        Unref(ref CurPic);
        FrameNum++;

        uint Offset(int i) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(header + 8 * i));
    }
}
