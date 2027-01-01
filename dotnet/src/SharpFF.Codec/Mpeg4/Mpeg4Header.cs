// Port of the header parsing of libavcodec/mpeg4videodec.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>State of the MPEG-4 video object layer and plane headers (ff_mpeg4_parse_picture_header), shared by the decoder and the parser.</summary>
internal sealed partial class Mpeg4Header(CodecParameters par, uint codecTag)
{
    public const int Skipped = 100, Invalid = -1;
    public const int RectShape = 0, BinOnlyShape = 2, GrayShape = 3, StaticSprite = 1, GmcSprite = 2;
    private static readonly Vlc SpriteTrajectory = BuildSprite();

    private static Vlc BuildSprite()
    {
        var len = new sbyte[Mpeg4Tables.SpriteTrajectoryLens.Length];
        for (int i = 0; i < len.Length; i++) len[i] = (sbyte)Mpeg4Tables.SpriteTrajectoryLens[i];
        return Vlc.FromLengths(6, len);
    }

    public CodecParameters Par = par;
    public int Width, Height;
    public bool SizeChanged;
    public bool Ump4Bug;

    // VOL
    public int VoType, Shape, TimeIncrementBits = 4, QuantPrecision = 5, VolSpriteUsage, NumSpriteWarpingPoints, SpriteWarpingAccuracy;
    /// <summary>-flags low_delay.</summary>
    public bool ForceLowDelay { get; init; }
    public bool VolControlParameters, LowDelay, ProgressiveSequence = true, ProgressiveFrame = true, MpegQuant, QuarterSample, ResyncMarker, DataPartitioning, Rvlc, NewPred, Scalability;
    private bool _enhancementType;
    private int _trashI, _trashP, _trashB;
    /// <summary>In natural (raster) order; MatrixVersion changes with them.</summary>
    public readonly ushort[] IntraMatrix = new ushort[64], InterMatrix = new ushort[64];
    public int MatrixVersion;

    // user data
    public int DivxVersion = -1, DivxBuild = -1, XvidBuild = -1, LavcBuild = -1;
    public bool DivxPacked;

    // VOP
    public PictureType PictType;
    public int PictureNumber, FCode = 1, BCode = 1, QScale, IntraDcThreshold;
    public bool NoRounding, TopFieldFirst, AlternateScan, SkippedLastFrame;
    private int _timeBase, _lastTimeBase, _tFrame;
    public long Time, LastNonBTime;
    public ushort PpTime, PbTime, PpFieldTime, PbFieldTime;

    // GMC
    public readonly int[] SpriteOffset = new int[4], SpriteDelta = new int[4], SpriteShift = new int[2];
    public int RealSpriteWarpingPoints;

    private static long RoundedDiv(long a, long b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    public static int ReadXBits(ref BitReader gb, int n)
    {
        int v = (int)gb.Read(n);
        return v >> (n - 1) != 0 ? v : v - (1 << n) + 1;
    }

    /// <summary>ff_mpeg4_parse_picture_header: 0, Skipped or Invalid.</summary>
    public int Parse(ref BitReader gb, bool header, bool parseOnly)
    {
        gb.AlignToByte();
        if (codecTag == 0x46315657 && gb.Peek(24) == 0x575630) // WV1F
        {
            gb.Skip(24);
            if (gb.Read(8) == 0xF0) return Plane(ref gb, parseOnly);
        }
        bool vol = false;
        uint code = 0xff;
        while (true)
        {
            if (gb.BitsLeft <= 0)
            {
                if (gb.SizeInBits == 8 && (DivxVersion >= 0 || XvidBuild >= 0) || codecTag == 0x34504D51) return Skipped; // QMP4
                return header && gb.BitsLeft == 0 ? 0 : Invalid;
            }
            code = code << 8 | gb.Read(8);
            if ((code & 0xFFFFFF00) != 0x100) continue;
            switch (code)
            {
                case >= 0x120 and <= 0x12F:
                    if (vol) continue; // the start code search goes on with the old state, as in C
                    vol = true;
                    if (Vol(ref gb) < 0) return Invalid;
                    break;
                case 0x1B2:
                    UserData(ref gb);
                    break;
                case 0x1B3:
                    if (gb.Peek(23) == 0) break;
                    int hours = (int)gb.Read(5), minutes = (int)gb.Read(6);
                    gb.Skip(1);
                    _timeBase = (int)gb.Read(6) + 60 * (minutes + 60 * hours);
                    gb.Skip(2);
                    break;
                case 0x1B0:
                    int profile = (int)gb.Read(4), level = (int)gb.Read(4);
                    if (profile == 0 && level == 8) level = 0;
                    if (profile == 14 && level is > 0 and < 9)
                    {
                        Studio = true;
                        NextStudioCode(ref gb);
                    }
                    else if (Studio)
                    {
                        Log.Error("Mix of studio and non studio profile");
                        return Invalid;
                    }
                    (Par.Profile, Par.Level) = (profile, level);
                    break;
                case 0x1B5:
                    if (Studio)
                    {
                        gb.Skip(4);
                        if (gb.Read(4) != 1) return Invalid;
                        NextStudioCode(ref gb);
                    }
                    else VisualObject(ref gb);
                    break;
                case 0x1B6:
                    return Plane(ref gb, parseOnly);
            }
            gb.AlignToByte();
            code = 0xff;
        }
    }

    private void VisualObject(ref BitReader gb)
    {
        if (gb.ReadBit()) gb.Skip(7);
        if (gb.Read(4) is not (1 or 2) || !gb.ReadBit()) return;
        gb.Skip(3);
        bool full = gb.ReadBit(), description = gb.ReadBit();
        Par.ColorRange = full ? ColorRange.Jpeg : ColorRange.Mpeg;
        if (!description) return;
        int p = (int)gb.Read(8), t = (int)gb.Read(8), s = (int)gb.Read(8);
        Par.ColorPrimaries = p is 0 or 3 or > 12 and not 22 ? 2 : p;
        Par.ColorTransfer = t is 0 or 3 or > 18 ? 2 : t;
        Par.ColorSpace = s is 3 or > 17 ? 2 : s;
    }

    private int Vol(ref BitReader gb)
    {
        gb.Skip(1);
        VoType = (int)gb.Read(8);
        if (VoType is 14 or 15)
        {
            if (Par.Profile is not (-99 or 14)) return Invalid;
            Studio = true;
            Par.Profile = 14;
            return StudioVol(ref gb);
        }
        if (Studio) return Invalid;
        int verId = 1;
        if (gb.ReadBit())
        {
            verId = (int)gb.Read(4);
            gb.Skip(3);
        }
        int aspect = (int)gb.Read(4);
        Par.SampleAspectRatio = aspect == 15 ? new((int)gb.Read(8), (int)gb.Read(8)) : new(Mpeg4Tables.PixelAspect[2 * aspect], Mpeg4Tables.PixelAspect[2 * aspect + 1]);
        VolControlParameters = gb.ReadBit();
        if (VolControlParameters)
        {
            gb.Skip(2);
            LowDelay = gb.ReadBit();
            if (gb.ReadBit()) gb.Skip(16 + 16 + 16 + 3 + 11 + 1 + 16);
        }
        else if (PictureNumber == 0) LowDelay = VoType is 1 or 17;
        Shape = (int)gb.Read(2);
        if (Shape != RectShape) Log.Error("only rectangular vol supported");
        if (Shape == GrayShape && verId != 1) gb.Skip(4);
        gb.Skip(1);
        int num = (int)gb.Read(16);
        Par.FrameRate = new(num, Par.FrameRate.Den);
        if (num == 0) return Invalid;
        TimeIncrementBits = Math.Max(BitOperations.Log2((uint)(num - 1) | 1) + 1, 1);
        gb.Skip(1);
        Par.FrameRate = new(num, gb.ReadBit() ? (int)gb.Read(TimeIncrementBits) : 1);
        _tFrame = 0;
        if (Shape == BinOnlyShape) return 0;
        if (Shape == RectShape)
        {
            gb.Skip(1);
            int w = (int)gb.Read(13);
            gb.Skip(1);
            int h = (int)gb.Read(13);
            gb.Skip(1);
            if (w != 0 && h != 0 && !(Width != 0 && codecTag == 0x5334504D)) // MP4S
            {
                if (Width != 0 && Height != 0 && (Width != w || Height != h)) SizeChanged = true;
                (Width, Height) = (w, h);
            }
        }
        ProgressiveSequence = ProgressiveFrame = !gb.ReadBit();
        gb.Skip(1); // OBMC disable
        VolSpriteUsage = (int)gb.Read(verId == 1 ? 1 : 2);
        if (VolSpriteUsage is StaticSprite or GmcSprite)
        {
            if (VolSpriteUsage == StaticSprite) gb.Skip(56);
            NumSpriteWarpingPoints = (int)gb.Read(6);
            if (NumSpriteWarpingPoints > 3)
            {
                NumSpriteWarpingPoints = 0;
                return Invalid;
            }
            SpriteWarpingAccuracy = (int)gb.Read(2);
            gb.Skip(1);
            if (VolSpriteUsage == StaticSprite) gb.Skip(1);
        }
        QuantPrecision = 5;
        if (gb.ReadBit())
        {
            QuantPrecision = (int)gb.Read(4);
            gb.Skip(4);
            if (QuantPrecision is < 3 or > 9) QuantPrecision = 5;
        }
        MpegQuant = gb.ReadBit();
        if (MpegQuant)
        {
            MatrixVersion++;
            for (int i = 0; i < 64; i++) (IntraMatrix[i], InterMatrix[i]) = ((ushort)Mpeg4Tables.DefaultIntraMatrix[i], (ushort)Mpeg4Tables.DefaultNonIntraMatrix[i]);
            if (gb.ReadBit() && !ReadMatrix(ref gb, IntraMatrix)) return Invalid;
            if (gb.ReadBit() && !ReadMatrix(ref gb, InterMatrix)) return Invalid;
        }
        QuarterSample = verId != 1 && gb.ReadBit();
        if (gb.BitsLeft < 4) return Invalid;
        Complexity(ref gb);
        ResyncMarker = !gb.ReadBit();
        DataPartitioning = gb.ReadBit();
        if (DataPartitioning) Rvlc = gb.ReadBit();
        NewPred = false;
        if (verId != 1)
        {
            NewPred = gb.ReadBit();
            if (NewPred) gb.Skip(3);
            gb.Skip(1);
        }
        Scalability = gb.ReadBit();
        if (Scalability)
        {
            var bak = gb;
            gb.Skip(6);
            uint hn = gb.Read(5), hm = gb.Read(5), vn = gb.Read(5), vm = gb.Read(5);
            _enhancementType = gb.ReadBit();
            if (hn == 0 || hm == 0 || vn == 0 || vm == 0)
            {
                Scalability = false;
                gb = bak;
            }
        }
        return 0;
    }

    private static bool ReadMatrix(ref BitReader gb, ushort[] m)
    {
        int last = 0, i = 0;
        for (; i < 64; i++)
        {
            if (gb.BitsLeft < 8) return false;
            int v = (int)gb.Read(8);
            if (v == 0) break;
            m[Mpeg12Data.ZigZag[i]] = (ushort)(last = v);
        }
        for (; i < 64; i++) m[Mpeg12Data.ZigZag[i]] = (ushort)last;
        return true;
    }

    private void Complexity(ref BitReader gb)
    {
        if (!gb.ReadBit())
        {
            int pos = gb.Position;
            uint method = gb.Read(2);
            if (method >= 2) return;
            int Bits(ref BitReader b, int n) => 8 * BitOperations.PopCount(b.Read(n));
            if (!gb.ReadBit()) _trashI += Bits(ref gb, 6);
            if (!gb.ReadBit())
            {
                _trashI += Bits(ref gb, 1);
                _trashP += Bits(ref gb, 2);
                _trashI += Bits(ref gb, 1);
            }
            if (gb.ReadBit())
            {
                if (!gb.ReadBit())
                {
                    _trashI += Bits(ref gb, 3);
                    _trashI += Bits(ref gb, 1) / 2;
                }
                if (!gb.ReadBit())
                {
                    _trashP += Bits(ref gb, 2);
                    _trashB += Bits(ref gb, 1);
                    _trashP += Bits(ref gb, 3);
                }
                if (gb.ReadBit())
                {
                    if (method == 1)
                    {
                        _trashI += Bits(ref gb, 1);
                        _trashP += Bits(ref gb, 1);
                    }
                    return;
                }
            }
            gb.Seek(pos);
        }
        _trashI = _trashP = _trashB = 0;
    }

    // ---------------------------------------------------------------- user data

    private ref struct Scanner(ReadOnlySpan<byte> text)
    {
        private ReadOnlySpan<byte> _s = text;

        public bool Literal(ReadOnlySpan<byte> l)
        {
            foreach (byte c in l)
            {
                if (c == ' ')
                {
                    SkipSpace();
                    continue;
                }
                if (_s.IsEmpty || _s[0] != c) return false;
                _s = _s[1..];
            }
            return true;
        }

        private void SkipSpace()
        {
            while (!_s.IsEmpty && (_s[0] == ' ' || _s[0] is >= 9 and <= 13)) _s = _s[1..];
        }

        public bool Int(out int v)
        {
            v = 0;
            SkipSpace();
            bool neg = !_s.IsEmpty && _s[0] == '-';
            if (neg || !_s.IsEmpty && _s[0] == '+') _s = _s[1..];
            if (_s.IsEmpty || !char.IsAsciiDigit((char)_s[0])) return false;
            long x = 0;
            for (; !_s.IsEmpty && char.IsAsciiDigit((char)_s[0]); _s = _s[1..]) x = Math.Min(x * 10 + _s[0] - '0', long.MaxValue / 20);
            v = (int)(neg ? -x : x);
            return true;
        }

        public bool SkipTo(byte c)
        {
            int i = _s.IndexOf(c);
            if (i < 0) i = _s.Length;
            _s = _s[i..];
            return i > 0;
        }

        public readonly int Next => _s.IsEmpty ? -1 : _s[0];
    }

    private void UserData(ref BitReader gb)
    {
        Span<byte> buf = stackalloc byte[256];
        int n = 0;
        for (; n < 255 && gb.BitsLeft > 0; n++)
        {
            if (gb.Peek(23) == 0) break;
            buf[n] = (byte)gb.Read(8);
        }
        ReadOnlySpan<byte> s = buf[..n];
        int end = s.IndexOf((byte)0);
        if (end >= 0) s = s[..end];

        var sc = new Scanner(s);
        bool ok = sc.Literal("DivX"u8) && sc.Int(out int ver) & sc.Literal("Build"u8) && sc.Int(out int build) ? Set(ver, build, sc.Next) : false;
        if (!ok)
        {
            sc = new Scanner(s);
            if (sc.Literal("DivX"u8) && sc.Int(out ver) && sc.Literal("b"u8) && sc.Int(out build)) Set(ver, build, sc.Next);
        }

        sc = new Scanner(s);
        if (sc.Literal("FFmpe"u8) && sc.SkipTo((byte)'b') && sc.Literal("b"u8) && sc.Int(out build)) LavcBuild = build;
        else
        {
            sc = new Scanner(s);
            if (sc.Literal("FFmpeg v"u8) && sc.Int(out _) && sc.Literal("."u8) && sc.Int(out _) && sc.Literal("."u8) && sc.Int(out _) && sc.Literal(" / libavcodec build: "u8)
                && sc.Int(out build)) LavcBuild = build;
            else
            {
                sc = new Scanner(s);
                if (sc.Literal("Lavc"u8) && sc.Int(out int v1) && sc.Literal("."u8) && sc.Int(out int v2) && sc.Literal("."u8) && sc.Int(out int v3))
                    LavcBuild = ((v1 & 0xFF) << 16) + ((v2 & 0xFF) << 8) + (v3 & 0xFF);
                else if (s.SequenceEqual("ffmpeg"u8)) LavcBuild = 4600;
            }
        }
        sc = new Scanner(s);
        if (sc.Literal("XviD"u8) && sc.Int(out build)) XvidBuild = build;

        bool Set(int version, int b, int last)
        {
            (DivxVersion, DivxBuild, DivxPacked) = (version, b, last == 'p');
            return true;
        }
    }

    // ---------------------------------------------------------------- video object plane

    private int Plane(ref BitReader gb, bool parseOnly)
    {
        if (ForceLowDelay) LowDelay = true;
        return Studio ? StudioVop(ref gb) : Vop(ref gb, parseOnly);
    }

    private int Vop(ref BitReader gb, bool parseOnly)
    {
        PictType = gb.Read(2) switch { 0 => PictureType.I, 1 => PictureType.P, 2 => PictureType.B, _ => PictureType.S };
        if (PictType == PictureType.B && LowDelay && !VolControlParameters && !ForceLowDelay) LowDelay = false;
        int timeIncr = 0;
        while (gb.ReadBit()) timeIncr++;
        gb.Skip(1);
        bool gmc = PictType == PictureType.S && VolSpriteUsage == GmcSprite;
        if ((gb.Peek(TimeIncrementBits + 1) & 1) == 0)
        {
            for (TimeIncrementBits = 1; TimeIncrementBits < 16; TimeIncrementBits++)
                if (PictType == PictureType.P || gmc)
                {
                    if ((gb.Peek(TimeIncrementBits + 6) & 0x37) == 0x30) break;
                }
                else if ((gb.Peek(TimeIncrementBits + 5) & 0x1F) == 0x18) break;
        }
        int increment = (int)gb.Read(TimeIncrementBits), rate = Par.FrameRate.Num;
        if (PictType != PictureType.B)
        {
            _lastTimeBase = _timeBase;
            _timeBase += timeIncr;
            Time = _timeBase * (long)rate + increment;
            if (Ump4Bug && Time < LastNonBTime)
            {
                _timeBase++;
                Time += rate;
            }
            PpTime = (ushort)(Time - LastNonBTime);
            LastNonBTime = Time;
        }
        else
        {
            Time = (_lastTimeBase + timeIncr) * (long)rate + increment;
            PbTime = (ushort)(PpTime - (LastNonBTime - Time));
            if (PpTime <= PbTime || PpTime <= PpTime - PbTime || PpTime <= 0) return Skipped;
            if (_tFrame == 0) _tFrame = PbTime;
            if (_tFrame == 0) _tFrame = 1;
            long b = RoundedDiv(LastNonBTime - PpTime, _tFrame);
            PpFieldTime = (ushort)((RoundedDiv(LastNonBTime, _tFrame) - b) * 2);
            PbFieldTime = (ushort)((RoundedDiv(Time, _tFrame) - b) * 2);
            if (PpFieldTime <= PbFieldTime || PbFieldTime <= 1)
            {
                (PbFieldTime, PpFieldTime) = (2, 4);
                if (!ProgressiveSequence) return Skipped;
            }
        }
        gb.Skip(1);
        if (!gb.ReadBit())
        {
            SkippedLastFrame = true;
            return Skipped;
        }
        if (NewPred) ReadNewPred(ref gb);
        NoRounding = Shape != BinOnlyShape && (PictType == PictureType.P || gmc) && gb.ReadBit();
        if (Shape != RectShape)
        {
            if (VolSpriteUsage != 1 || PictType != PictureType.I) gb.Skip(13 * 4 + 3);
            gb.Skip(1);
            if (gb.ReadBit()) gb.Skip(8);
        }
        if (Shape != BinOnlyShape)
        {
            gb.Skip(_trashI);
            if (PictType != PictureType.I) gb.Skip(_trashP);
            if (PictType == PictureType.B) gb.Skip(_trashB);
            if (gb.BitsLeft < 3) return Invalid;
            IntraDcThreshold = Mpeg4Tables.DcThreshold[(int)gb.Read(3)];
            AlternateScan = false;
            if (!ProgressiveSequence)
            {
                TopFieldFirst = gb.ReadBit();
                AlternateScan = gb.ReadBit();
            }
        }
        if (!parseOnly)
        {
            if (PictType == PictureType.S)
            {
                if (VolSpriteUsage is StaticSprite or GmcSprite)
                {
                    if (!SpriteTrajectoryPoints(ref gb)) return Invalid;
                }
                else ClearSprite();
            }
            FCode = BCode = 1;
            if (Shape != BinOnlyShape)
            {
                QScale = (int)gb.Read(QuantPrecision);
                if (QScale == 0) return Invalid;
                if (PictType != PictureType.I)
                {
                    FCode = (int)gb.Read(3);
                    if (FCode == 0)
                    {
                        FCode = 1;
                        return Invalid;
                    }
                }
                if (PictType == PictureType.B)
                {
                    BCode = (int)gb.Read(3);
                    if (BCode == 0)
                    {
                        BCode = 1;
                        return Invalid;
                    }
                }
                if (!Scalability)
                {
                    if (Shape != RectShape && PictType != PictureType.I) gb.Skip(1);
                }
                else
                {
                    if (_enhancementType) gb.Skip(1);
                    gb.Skip(2);
                }
            }
        }
        if (VoType == 0 && !VolControlParameters && DivxVersion == -1 && PictureNumber == 0) LowDelay = true;
        PictureNumber++;
        return 0;
    }

    public void ReadNewPred(ref BitReader gb)
    {
        int len = Math.Min(TimeIncrementBits + 3, 15);
        gb.Skip(len);
        if (gb.ReadBit()) gb.Skip(len);
        gb.Skip(1);
    }

    /// <summary>What global motion compensation needs.</summary>
    public void CopySprite(Mpeg4Header s)
    {
        (SpriteWarpingAccuracy, RealSpriteWarpingPoints) = (s.SpriteWarpingAccuracy, s.RealSpriteWarpingPoints);
        s.SpriteOffset.CopyTo(SpriteOffset, 0);
        s.SpriteDelta.CopyTo(SpriteDelta, 0);
    }

    private void ClearSprite()
    {
        SpriteOffset.AsSpan().Clear();
        SpriteDelta.AsSpan().Clear();
    }

    /// <summary>mpeg4_decode_sprite_trajectory. The first reference point is (0, 0), which removes several terms of the C code.</summary>
    public bool SpriteTrajectoryPoints(ref BitReader gb)
    {
        int accuracy = SpriteWarpingAccuracy, a = 2 << accuracy, rho = 3 - accuracy, r = 16 / a, w = Width, h = Height;
        if (w <= 0 || h <= 0) return false;
        bool divx413 = DivxVersion == 500 && DivxBuild == 413;
        Span<int> d = stackalloc int[8];
        d.Clear();
        for (int i = 0; i < NumSpriteWarpingPoints; i++)
        {
            int length = gb.ReadVlc(SpriteTrajectory);
            if (length > 0) d[2 * i] = ReadXBits(ref gb, length);
            if (!divx413) gb.Skip(1);
            length = gb.ReadVlc(SpriteTrajectory);
            if (length > 0) d[2 * i + 1] = ReadXBits(ref gb, length);
            gb.Skip(1);
        }
        int alpha = 1, beta = 0;
        while (1 << alpha < w) alpha++;
        while (1 << beta < h) beta++;
        long w2 = 1 << alpha, h2 = 1 << beta;
        int m = divx413 ? 1 : a >> 1, k = divx413 ? a : 2;
        long x0 = m * d[0], y0 = m * d[1];
        long x1 = m * (k * w + d[0] + d[2]), y1 = m * (d[1] + d[3]);
        long x2 = m * (d[0] + d[4]), y2 = m * (k * h + d[1] + d[5]);
        long vx0 = (int)(16 * w2 + RoundedDiv((w - w2) * r * x0 + w2 * (r * x1 - 16L * w), w));
        long vy0 = (int)RoundedDiv((w - w2) * r * y0 + w2 * r * y1, w);
        long vx1 = (int)RoundedDiv((h - h2) * r * x0 + h2 * r * x2, h);
        long vy1 = (int)(16 * h2 + RoundedDiv((h - h2) * r * y0 + h2 * (r * y2 - 16L * h), h));
        // offsets [plane][xy], deltas [xy][direction]
        long o00, o01, o10, o11, d00, d01, d10, d11;
        int shift = 0;
        switch (NumSpriteWarpingPoints)
        {
            case 0:
                (o00, o01, o10, o11) = (0, 0, 0, 0);
                (d00, d01, d10, d11) = (a, 0, 0, a);
                break;
            case 1:
                (o00, o01, o10, o11) = (x0, y0, x0 >> 1 | x0 & 1, y0 >> 1 | y0 & 1);
                (d00, d01, d10, d11) = (a, 0, 0, a);
                break;
            case 2:
                shift = alpha + rho;
                o00 = x0 * (1L << shift) + (1L << shift - 1);
                o01 = y0 * (1L << shift) + (1L << shift - 1);
                d00 = -r * x0 + vx0;
                d01 = r * y0 - vy0;
                d10 = -r * y0 + vy0;
                d11 = d00;
                o10 = d00 + d01 + 2 * w2 * r * x0 - 16 * w2 + (1L << shift + 1);
                o11 = d10 + d11 + 2 * w2 * r * y0 - 16 * w2 + (1L << shift + 1);
                break;
            default:
                int min = Math.Min(alpha, beta);
                long w3 = w2 >> min, h3 = h2 >> min;
                shift = alpha + beta + rho - min;
                o00 = x0 * (1L << shift) + (1L << shift - 1);
                o01 = y0 * (1L << shift) + (1L << shift - 1);
                d00 = (-r * x0 + vx0) * h3;
                d01 = (-r * x0 + vx1) * w3;
                d10 = (-r * y0 + vy0) * h3;
                d11 = (-r * y0 + vy1) * w3;
                o10 = d00 + d01 + 2 * w2 * h3 * r * x0 - 16 * w2 * h3 + (1L << shift + 1);
                o11 = d10 + d11 + 2 * w2 * h3 * r * y0 - 16 * w2 * h3 + (1L << shift + 1);
                break;
        }
        int shiftUv = shift == 0 ? 0 : shift + 2;
        if (d00 == (long)a << shift && d01 == 0 && d10 == 0 && d11 == (long)a << shift)
        {
            o00 >>= shift;
            o01 >>= shift;
            o10 >>= shiftUv;
            o11 >>= shiftUv;
            (d00, d01, d10, d11) = (a, 0, 0, a);
            SpriteShift[0] = SpriteShift[1] = 0;
            RealSpriteWarpingPoints = 1;
        }
        else
        {
            int sy = 16 - shift, sc = 16 - shiftUv;
            (SpriteShift[0], SpriteShift[1]) = (shift, shiftUv);
            if (sc < 0 || sy < 0 || Math.Abs(o00) >= int.MaxValue >> sy || Math.Abs(o01) >= int.MaxValue >> sy
                || Math.Abs(o10) >= int.MaxValue >> sc || Math.Abs(o11) >= int.MaxValue >> sc
                || Math.Abs(d00) >= int.MaxValue >> sy || Math.Abs(d01) >= int.MaxValue >> sy
                || Math.Abs(d10) >= int.MaxValue >> sy || Math.Abs(d11) >= int.MaxValue >> sy) return Overflow();
            o00 <<= sy;
            o01 <<= sy;
            o10 <<= sc;
            o11 <<= sc;
            d00 <<= sy;
            d01 <<= sy;
            d10 <<= sy;
            d11 <<= sy;
            SpriteShift[0] = SpriteShift[1] = 16;
            if (TooLarge(o00, d00, d01) || TooLarge(o01, d10, d11)) return Overflow();
            RealSpriteWarpingPoints = NumSpriteWarpingPoints;
        }
        (SpriteOffset[0], SpriteOffset[1], SpriteOffset[2], SpriteOffset[3]) = ((int)o00, (int)o01, (int)o10, (int)o11);
        (SpriteDelta[0], SpriteDelta[1], SpriteDelta[2], SpriteDelta[3]) = ((int)d00, (int)d01, (int)d10, (int)d11);
        return true;

        bool TooLarge(long o, long dx, long dy)
        {
            long s0 = dx - a * (1L << 16), s1 = dy - a * (1L << 16), ww = w + 16L, hh = h + 16L;
            static bool Big(long v) => Math.Abs(v) >= int.MaxValue;
            return Big(o + dx * ww) || Big(o + dy * hh) || Big(o + dx * ww + dy * hh) || Big(dx * ww) || Big(dy * hh) || Big(s0) || Big(s1)
                || Big(o + s0 * ww) || Big(o + s1 * hh) || Big(o + s0 * ww + s1 * hh);
        }

        bool Overflow()
        {
            ClearSprite();
            return false;
        }
    }
}
