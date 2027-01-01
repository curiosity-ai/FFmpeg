// Port of libavcodec/vc1dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;
using static SharpFF.Codec.Vc1.Vc1Dec;
using static SharpFF.Codec.Vc1.Vc1Tables;

namespace SharpFF.Codec.Vc1;

/// <summary>IntraX8Context of a VC-1 decoder.</summary>
internal sealed class Vc1X8(int mbWidth, int mbHeight)
{
    public readonly IntraX8 Dec = new(mbWidth, mbHeight);
    public readonly byte[] QscaleTable = new byte[(mbWidth + 1) * mbHeight + 1];
}

internal sealed partial class VC1Context
{
    /// <summary>vc1_decode_init_alloc_tables.</summary>
    public void AllocTables()
    {
        var s = S;
        int mbHeight = Align(s.MbHeight, 2), mbs = s.MbStride * mbHeight, all = s.B8Stride * (mbHeight * 2 + 1) + s.MbStride * (mbHeight + 1) * 2, off = s.B8Stride + 1, row = 2 * s.MbStride;
        MvTypeMbPlane = new byte[mbs];
        DirectMbPlane = new byte[mbs];
        ForwardMbPlane = new byte[mbs];
        FieldtxPlane = new byte[mbs];
        AcpredPlane = new byte[mbs];
        OverFlagsPlane = new byte[mbs];
        NAllocatedBlks = s.MbWidth + 2;
        Block = new short[384 * NAllocatedBlks];
        CbpBase = new uint[3 * s.MbStride];
        Cbp = CbpBase + row;
        TtblkBase = new int[3 * s.MbStride];
        Ttblk = TtblkBase + row;
        IsIntraBase = new byte[3 * s.MbStride];
        IsIntra = IsIntraBase + row;
        LumaMvBase = new short[2 * 3 * s.MbStride];
        LumaMv = LumaMvBase + 2 * row;
        MbType = new(new byte[all + off], off);
        BlkMvType = new(new byte[all + off], off);
        for (int i = 0; i < 2; i++) (MvF[i], MvFNext[i]) = (new(new byte[all + off], off), new(new byte[all + off], off));
        for (int i = 0; i < 4; i++) SrRows[i] = new byte[OutputWidth + 16];
        X8 = new(s.MbWidth, s.MbHeight);
    }
}

internal static partial class Vc1Dec
{
    /// <summary>ff_intrax8_decode_picture.</summary>
    internal static void DecodeX8(VC1Context v)
    {
        var s = v.S;
        var gb = new BitReader(v.Gb.Buf.AsSpan(v.Gb.Start), v.Gb.SizeInBits + 7 >> 3);
        gb.Seek(v.Gb.Index);
        var f = s.CurPic.Ptr.F;
        (s.MbX, s.MbY) = v.X8.Dec.DecodePicture(ref gb, [f.Data[0].A!, f.Data[1].A!, f.Data[2].A!], [f.Data[0].O, f.Data[1].O, f.Data[2].O], f.Linesize[0], f.Linesize[1], v.X8.QscaleTable,
            2 * v.Pq + v.Halfpq, v.Pquantizer == 0 ? v.Pq : 0, v.LoopFilter != 0);
        v.Gb.Move(gb.Position - v.Gb.Index);
    }

    public static uint Rb32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s);

    /// <summary>find_next_marker: position of the next 00 00 01, or the end.</summary>
    public static int FindNextMarker(ReadOnlySpan<byte> s, int pos)
    {
        if (s.Length - pos < 4) return s.Length;
        int i = s[pos..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return i < 0 || pos + i + 4 > s.Length ? s.Length : pos + i;
    }

    /// <summary>vc1_unescape_buffer.</summary>
    public static int Unescape(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.Length < 4)
        {
            src.CopyTo(dst);
            return src.Length;
        }
        int size = 0, from = 0;
        for (int i = 2; i < src.Length - 1; i++)
        {
            int n = src[i..^1].IndexOf((byte)3);
            if (n < 0) break;
            i += n;
            // a 3 that was inserted before is not part of the zeros
            if (src[i - 1] != 0 || src[i - 2] != 0 || src[i + 1] >= 4 || i - 2 < from - 1) continue;
            src[from..i].CopyTo(dst[size..]);
            size += i - from;
            from = i + 1;
            i++;
        }
        src[from..].CopyTo(dst[size..]);
        return size + src.Length - from;
    }

    /// <summary>ff_vc1_decode_extradata: whether a sequence and an entry point header were found.</summary>
    public static (bool Seq, bool Entry) DecodeExtradata(AvCtx avctx, VC1Context v, ReadOnlySpan<byte> x)
    {
        int start = FindNextMarker(x, 0), end = x.Length;
        if (x.Length == 0) return default;
        // in WVC1 extradata the first byte is its size, but can be 0 in WVP2: skip it, too
        byte[] buf = new byte[x.Length + 64];
        var gb = new BitCtx();
        bool seq = false, entry = false;
        for (int next = start; next < end; start = next)
        {
            next = FindNextMarker(x, Math.Min(start + 4, end));
            int size = next - start - 4;
            if (size <= 0) continue;
            Array.Clear(buf);
            gb.Init(buf, Unescape(x.Slice(start + 4, size), buf) * 8);
            switch (Rb32(x[start..]))
            {
                case 0x10F:
                    Check(Vc1DecodeSequenceHeader(avctx, v, gb), "invalid VC-1 sequence header");
                    seq = true;
                    break;
                case 0x10E:
                    Check(Vc1DecodeEntryPoint(avctx, v, gb), "invalid VC-1 entry point");
                    entry = true;
                    break;
            }
        }
        return (seq, entry);
    }
}

/// <summary>The decoders vc1, wmv3, vc1image and wmv3image.</summary>
internal sealed class Vc1Decoder : Decoder
{
    private readonly struct Slice(int start, int bits, int mbY)
    {
        public readonly int Start = start, Bits = bits, MbY = mbY;
    }

    private readonly VC1Context _v;
    private readonly AvCtx _avctx;
    private readonly bool _image, _advanced;
    private readonly List<Slice> _slices = [];
    private readonly bool _exportVectors;
    private byte[] _buf = [];
    private long _pts, _duration, _dts, _position;
    private Packet? _packet;
    private int _size;
    private PtsCorrection _ptsCorrection = new();

    protected override bool HandlesSkipFrame => true;

    public Vc1Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        var a = _avctx = new AvCtx { SkipLoopFilter = options.Discard("skip_loop_filter") };
        a.CodecId = (int)par.CodecId;
        (a.Width, a.Height, a.CodedWidth, a.CodedHeight) = (par.Width, par.Height, par.Width, par.Height);
        a.SampleAspectRatio = par.SampleAspectRatio;
        a.Framerate = par.FrameRate;
        if (options.BitExact) a.Flags |= 1 << 23;
        var s = new MpvCtx(a, SetProps) { Pictures = Pictures, EvenMbHeight = true, CodecId = a.CodecId };
        s.Er.Options = options;
        _exportVectors = SideDataExport.WantsVectors(options);
        _v = new VC1Context { S = s, Pq = 0xff, OutputWidth = a.Width, OutputHeight = a.Height };
        _image = par.CodecId is CodecId.Wmv3image or CodecId.Vc1image;
        _advanced = par.CodecId is CodecId.Vc1 or CodecId.Vc1image;
        Par.ChromaLocation = 1;
        Init();
        SyncPar();
    }

    /// <summary>vc1_decode_init.</summary>
    private void Init()
    {
        var (v, a) = (_v, _avctx);
        byte[] x = Par.ExtraData;
        if (x.Length == 0) throw SharpFFException.InvalidData("VC-1 stream without extradata");
        if (!_advanced)
        {
            var gb = new BitCtx();
            var padded = new byte[x.Length + 64];
            x.CopyTo(padded, 0);
            gb.Init(padded, x.Length * 8);
            Check(Vc1DecodeSequenceHeader(a, v, gb), "invalid WMV3 sequence header");
            if (_image && v.ResSprite == 0) throw SharpFFException.NotSupported("non sprite WMV3IMAGE");
        }
        else
        {
            if (x.Length < 16) throw SharpFFException.InvalidData("extradata too small");
            var (seq, entry) = DecodeExtradata(a, v, x);
            if (!seq || !entry) throw SharpFFException.InvalidData("incomplete extradata");
            v.ResSprite = _image ? 1 : 0;
        }
        Par.Profile = v.Profile;
        if (v.Profile == PROFILE_ADVANCED) Par.Level = v.Level;
        a.HasBFrames = a.MaxBFrames != 0 ? 1 : 0;
        (v.S.MbWidth, v.S.MbHeight) = (a.CodedWidth + 15 >> 4, a.CodedHeight + 15 >> 4); // the first packet may split its fields by it
        if (v.ColorPrim is 1 or 5 or 6) Par.ColorPrimaries = v.ColorPrim;
        if (v.TransferChar is 1 or 7) Par.ColorTransfer = v.TransferChar;
        if (v.MatrixCoef is 1 or 6 or 7) Par.ColorSpace = v.MatrixCoef;
        if (v.Profile == PROFILE_ADVANCED || v.ResFasttx != 0) Vc1InitTransposedScantables(v);
        else
        {
            Wmv1Scantable[..256].CopyTo(v.Zz8x8);
            (v.LeftBlkSh, v.TopBlkSh) = (3, 0);
            v.Vc1dsp.SimpleIdct = true;
        }
        if (!_image) return;
        (v.SpriteWidth, v.SpriteHeight) = (a.CodedWidth, a.CodedHeight);
        a.CodedWidth = a.Width = v.OutputWidth;
        a.CodedHeight = a.Height = v.OutputHeight;
        if (v.SpriteWidth > 1 << 14 || v.SpriteHeight > 1 << 14 || v.OutputWidth > 1 << 14 || v.OutputHeight > 1 << 14) throw SharpFFException.InvalidData("sprites too large");
        if ((v.SpriteWidth & 1) != 0 || (v.SpriteHeight & 1) != 0) throw SharpFFException.NotSupported("odd sprites");
    }

    private void SyncPar()
    {
        var a = _avctx;
        (Par.Width, Par.Height) = (a.Width, a.Height);
        Par.SampleAspectRatio = a.SampleAspectRatio;
        Par.FrameRate = a.Framerate;
        Par.VideoDelay = a.HasBFrames;
        Par.PixelFormat = PixelFormat.Yuv420p;
    }

    private void SetProps(Frame f)
    {
        f.SampleAspectRatio = _avctx.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        (f.Pts, f.Duration, f.PacketPosition, f.PacketSize) = (_pts, _duration, _position, _size);
        f.Flags = f.Flags & ~FrameFlags.Discard | PacketDiscardFlag;
        if (_packet is not null) CopySideData(f, _packet);
    }

    private void Emit(Frame src, long dts, MpvPicture? p = null)
    {
        var f = NewFrame();
        f.Ref(src);
        if (p is not null) SideDataExport.Add(f, _v.S, p, _exportVectors, false);
        f.PktDts = dts;
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, dts);
        Output(f);
    }

    protected override void Drain()
    {
        var s = _v.S;
        if (s.LowDelay != 0 || s.NextPic.PtrOrNull is null) return;
        Emit(s.NextPic.Ptr.F.Frame, FFConst.NoPts);
        s.Unref(s.NextPic);
    }

    protected override void ResetState()
    {
        if (_image && _v.S.CurPic.PtrOrNull is { } p)
            for (int i = 0; i < 3; i++) p.F.Frame.Data(i).Fill(i == 0 ? (byte)0 : (byte)128); // vc1_sprite_flush
        else _v.S.ReleasePictures();
        _ptsCorrection = new();
    }

    protected override void Dispose(bool disposing)
    {
        _v.S.ReleasePictures();
        _v.SpriteOutputFrame?.Frame.Unref();
        base.Dispose(disposing);
    }

    /// <summary>Unescapes a part of the packet into _buf, which has room for the padding of every part; returns its size.</summary>
    private int Unescaped(ReadOnlySpan<byte> src, ref int used)
    {
        int n = Unescape(src, _buf.AsSpan(used));
        _buf.AsSpan(used + n, 64).Clear();
        used += n + 64;
        return n;
    }

    protected override void Decode(Packet packet)
    {
        var (v, a) = (_v, _avctx);
        var s = v.S;
        (_pts, _duration, _dts, _position, _size) = (packet.Pts, packet.Duration, packet.Dts, packet.Position, packet.Size);
        _packet = packet;
        ReadOnlySpan<byte> buf = packet.Data;
        v.SecondField = 0;
        if (Options.LowDelay) s.LowDelay = 1;
        if (buf.Length >= 4 && Rb32(buf[^4..]) == 0x10A) buf = buf[..^4];
        if (buf.Length == 0)
        {
            if (packet.Size == 0) return;
            Drain();
            return;
        }

        _slices.Clear();
        int slicesOfFirstField = -1;
        if (_advanced)
        {
            int parts = buf.Count((ReadOnlySpan<byte>)[0, 0, 1]) + 2, used = 0;
            if (_buf.Length < buf.Length + parts * 64) _buf = new byte[(buf.Length + parts * 64) * 5 / 4];
            int first = 0, size = 0;
            if (buf.Length >= 4 && (Rb32(buf) & ~0xFFu) == 0x100)
            {
                for (int start = 0, next = 0; next < buf.Length; start = next)
                {
                    next = FindNextMarker(buf, Math.Min(start + 4, buf.Length));
                    int n = next - start - 4;
                    if (n <= 0) continue;
                    var part = buf.Slice(start + 4, n);
                    int at = used;
                    switch (Rb32(buf[start..]))
                    {
                        case 0x10D: // frame
                            size = Unescaped(part, ref used);
                            first = at;
                            break;
                        case 0x10C: // field
                            _slices.Add(new(at, Unescaped(part, ref used) * 8, a.CodedHeight + 31 >> 5));
                            slicesOfFirstField = _slices.Count - 2;
                            break;
                        case 0x10E: // entry point, before the frame data
                            size = Unescaped(part, ref used);
                            first = at;
                            v.Gb.Init(new(_buf, at), size * 8);
                            Vc1DecodeEntryPoint(a, v, v.Gb);
                            break;
                        case 0x10B: // slice
                            n = Unescaped(part, ref used);
                            var gb = new BitReader(_buf.AsSpan(at), n);
                            int mby = (int)gb.Read(9);
                            _slices.Add(new(at, n * 8, mby | 1 << 16));
                            break;
                    }
                }
            }
            else if (v.Interlace != 0 && (buf[0] & 0xC0) == 0xC0) // both fields divided by a marker
            {
                int divider = FindNextMarker(buf, 0);
                if (divider == buf.Length || Rb32(buf[divider..]) != 0x10C) throw SharpFFException.InvalidData("error in WVC1 interlaced frame");
                _slices.Add(new(0, Unescaped(buf[(divider + 4)..], ref used) * 8, s.MbHeight + 1 >> 1));
                slicesOfFirstField = -1;
                first = used;
                size = Unescaped(buf[..divider], ref used);
            }
            else size = Unescaped(buf, ref used);
            v.Gb.Init(new(_buf, first), size * 8);
        }
        else
        {
            var p = packet.Pointer;
            v.Gb.Init(p, buf.Length * 8);
        }

        if (v.ResSprite != 0)
        {
            bool newSprite = GetBits1(v.Gb) == 0;
            v.TwoSprites = GetBits1(v.Gb);
            if (_image)
            {
                if (!newSprite)
                {
                    OutputSprites();
                    return;
                }
                a.Width = a.CodedWidth = v.SpriteWidth;
                a.Height = a.CodedHeight = v.SpriteHeight;
            }
        }

        if (s.ContextInitialized && (s.Width != a.CodedWidth || s.Height != a.CodedHeight)) s.ContextInitialized = false;
        if (!s.ContextInitialized)
        {
            (s.Width, s.Height) = (a.CodedWidth, a.CodedHeight);
            s.Init();
            v.AllocTables();
            s.LowDelay = a.HasBFrames == 0 || v.ResSprite != 0 ? 1 : 0;
            if (v.Profile == PROFILE_ADVANCED)
            {
                if (a.CodedWidth <= 1 || a.CodedHeight <= 1) throw SharpFFException.InvalidData("invalid picture size");
                (s.HEdgePos, s.VEdgePos) = (a.CodedWidth, a.CodedHeight);
            }
        }

        v.PicHeaderFlag = 0;
        v.FirstPicHeaderFlag = 1;
        Check(v.Profile < PROFILE_ADVANCED ? Vc1ParseFrameHeader(v, v.Gb) : Vc1ParseFrameHeaderAdv(v, v.Gb), "invalid VC-1 frame header");
        v.FirstPicHeaderFlag = 0;
        if (_image && (s.PictType != AV_PICTURE_TYPE_I || v.FieldMode != 0)) throw SharpFFException.InvalidData("sprite decoder: expected an I frame");
        if (s.MbHeight >> v.FieldMode == 0) throw SharpFFException.InvalidData("image too short");
        if (!_image) SyncPar();
        if (s.LastPic.PtrOrNull is null && s.PictType == AV_PICTURE_TYPE_B) return;
        if (Skips((PictureType)s.PictType)) return;

        s.FrameStart();
        var cur = s.CurPic.Ptr;
        cur.FieldPicture = v.FieldMode;
        if (v.Fcm != PROGRESSIVE) cur.F.Frame.Flags |= FrameFlags.Interlaced;
        if (v.Tff != 0) cur.F.Frame.Flags |= FrameFlags.TopFieldFirst;
        v.LastInterlaced = s.LastPic.PtrOrNull is { } l ? (int)(l.F.Frame.Flags & FrameFlags.Interlaced) : 0;
        v.NextInterlaced = s.NextPic.PtrOrNull is { } x ? (int)(x.F.Frame.Flags & FrameFlags.Interlaced) : 0;
        cur.F.Frame.RepeatPict = v.Rff != 0 ? 1 : v.Rptfrm * 2;

        DecodeSlices(slicesOfFirstField);
        cur.F.Frame.PictureType = (PictureType)cur.F.PictType;
        if (s.Er.ErrorOccurred && s.PictType == AV_PICTURE_TYPE_B) throw SharpFFException.InvalidData("damaged B frame");
        if (v.FieldMode == 0 && !_image) s.Er.FrameEnd();

        if (_image) OutputSprites();
        else if (s.PictType == AV_PICTURE_TYPE_B || s.LowDelay != 0) Emit(cur.F.Frame, _dts, cur);
        else if (s.LastPic.PtrOrNull is { } last) Emit(last.F.Frame, _dts, last);
    }

    private void DecodeSlices(int n1)
    {
        var (v, a) = (_v, _avctx);
        var s = v.S;
        int count = _slices.Count;
        v.EndMbX = s.MbWidth;
        if (v.FieldMode != 0)
        {
            for (int i = 0; i < 3; i++) s.CurPic.Linesize[i] <<= 1;
            s.Linesize <<= 1;
            s.Uvlinesize <<= 1;
        }
        int mbHeight = s.MbHeight >> v.FieldMode, headerRet = 0;
        bool complete = false;
        try
        {
            for (int i = 0; i <= count; i++)
            {
                if (i > 0 && (_slices[i - 1].MbY & 0xffff) >= mbHeight)
                {
                    if (v.FieldMode <= 0) continue;
                    v.SecondField = 1;
                    v.BlocksOff = s.B8Stride * (s.MbHeight & ~1);
                    v.MbOff = s.MbStride * s.MbHeight >> 1;
                }
                else v.SecondField = v.BlocksOff = v.MbOff = 0;
                if (i != 0)
                {
                    v.PicHeaderFlag = 0;
                    if (v.FieldMode != 0 && i == n1 + 2)
                    {
                        headerRet = Vc1ParseFrameHeaderAdv(v, v.Gb);
                    }
                    else if (GetBits1(v.Gb) != 0)
                    {
                        v.PicHeaderFlag = 1;
                        headerRet = Vc1ParseFrameHeaderAdv(v, v.Gb);
                    }
                }
                if (headerRet < 0)
                {
                    if (Explode) throw SharpFFException.InvalidData("Slice header damaged");
                    continue;
                }
                s.StartMbY = i == 0 ? 0 : Math.Max(0, (_slices[i - 1].MbY & 0xffff) % mbHeight);
                if (v.FieldMode == 0 || v.SecondField != 0) s.EndMbY = i == count ? mbHeight : Math.Min(mbHeight, (_slices[i].MbY & 0xffff) % mbHeight);
                else
                {
                    if (i >= count) continue;
                    s.EndMbY = i == n1 + 1 ? mbHeight : Math.Min(mbHeight, (_slices[i].MbY & 0xffff) % mbHeight);
                }
                if (s.EndMbY <= s.StartMbY) continue;
                if ((s.PictType == AV_PICTURE_TYPE_P && v.PFrameSkipped == 0 || s.PictType == AV_PICTURE_TYPE_B && v.BiType == 0) && v.CbpcyVlc is null) continue;
                Vc1DecodeBlocks(v);
                if (i == count) continue;
                var sl = _slices[i];
                v.Gb.Init(new(_buf, sl.Start), sl.Bits);
                if (sl.MbY >> 16 != 0) SkipBits(v.Gb, 9);
            }
            complete = true;
        }
        finally
        {
            if (v.FieldMode != 0)
            {
                v.SecondField = 0;
                for (int i = 0; i < 3; i++) s.CurPic.Linesize[i] >>= 1;
                s.Linesize >>= 1;
                s.Uvlinesize >>= 1;
                if (complete && s.PictType is not (AV_PICTURE_TYPE_BI or AV_PICTURE_TYPE_B))
                    for (int i = 0; i < 2; i++) (v.MvFNext[i], v.MvF[i]) = (v.MvF[i], v.MvFNext[i]);
            }
        }
    }

    /// <summary>vc1_decode_sprites.</summary>
    private void OutputSprites()
    {
        var (v, a) = (_v, _avctx);
        var s = v.S;
        a.Width = a.CodedWidth = v.OutputWidth;
        a.Height = a.CodedHeight = v.OutputHeight;
        SyncPar();
        if (SkipFrame >= CodecOptions.DiscardNonRef) return;
        var sd = new SpriteData();
        Check(Vc1ParseSprites(v, v.Gb, sd), "invalid sprite data");
        if (s.CurPic.PtrOrNull is null) throw SharpFFException.InvalidData("got no sprites");
        if (v.TwoSprites != 0 && s.LastPic.PtrOrNull is null) v.TwoSprites = 0;
        var o = v.SpriteOutputFrame ??= new();
        o.Frame.AllocVideo(PixelFormat.Yuv420p, v.OutputWidth, v.OutputHeight);
        SetProps(o.Frame);
        o.Attach();
        Vc1DrawSprites(v, sd);
        Emit(o.Frame, _dts);
    }
}
