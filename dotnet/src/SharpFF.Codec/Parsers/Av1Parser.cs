// Port of libavcodec/av1_parser.c and of the header syntax it needs from cbs_av1.c and cbs_av1_syntax_template.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Parsers;

/// <summary>
/// Reads sequence and frame headers of complete AV1 temporal units. A frame header is only read up to the render size: nothing that
/// follows influences the parser output or the reference state it keeps.
/// </summary>
internal sealed class Av1Parser : Parser
{
    private const int NumRefs = 8, RefsPerFrame = 7, SelectTools = 2;
    private const int FrameKey = 0, FrameInter = 1, FrameIntraOnly = 2, FrameSwitch = 3;

    private sealed class Sequence
    {
        public int Profile, Level, Points, BufferRemovalLength, PresentationLength, WidthBits, HeightBits, MaxWidth, MaxHeight, DeltaIdLength, IdLength, OrderHintBits;
        public int ForceScreenContent, ForceIntegerMv, BitDepth, SubX, SubY, Primaries, Transfer, Matrix, ChromaPosition;
        public bool Reduced, DecoderModel, EqualInterval, FrameIds, Superres, Mono, FullRange;
        public Rational FrameRate = new(0, 1);
        public readonly int[] PointIdc = new int[32];
        public readonly bool[] PointHasModel = new bool[32];
    }

    private struct RefState
    {
        public bool Valid;
        public int Id, UpscaledWidth, Height, RenderWidth, RenderHeight, Type, BitDepth, OrderHint;
    }

    private Sequence? _seq;
    private readonly RefState[] _refs = new RefState[NumRefs];
    private readonly int[] _refIndex = new int[RefsPerFrame];
    private byte[] _extraData = [];
    private bool _extraDataParsed;
    private int _temporalId, _spatialId, _bitDepth;

    // the last frame header
    private int _type, _frameWidth, _frameHeight, _renderWidth, _renderHeight;
    private bool _show, _showExisting, _hasFrame;

    public Av1Parser() => PictureType = PictureType.None;

    public override void Configure(CodecParameters par)
    {
        if (!_extraDataParsed) _extraData = par.ExtraData;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = input;
        if (!input.IsEmpty) ParseComplete(input);
        return input.Length;
    }

    public override void ParseComplete(ReadOnlySpan<byte> data) => ParseComplete(data, out _);

    /// <summary>The maximum frame size of the sequence.</summary>
    /// <summary>AVCHROMA_LOC_*, which only the decoder sets; 0 when unknown.</summary>
    internal int ChromaLocation => _seq?.ChromaPosition switch { 1 => 1, 2 => 3, _ => 0 };
    internal (int Width, int Height) SequenceSize => _seq is { } s ? (s.MaxWidth, s.MaxHeight) : default;

    /// <summary>False when the data is damaged; frame: there is one that has to be decoded.</summary>
    internal bool ParseComplete(ReadOnlySpan<byte> data, out bool frame)
    {
        IsKey = null;
        _hasFrame = false;
        PictureType = PictureType.None;
        if (_extraData.Length > 0 && !_extraDataParsed)
        {
            _extraDataParsed = true;
            ReadOnlySpan<byte> e = _extraData;
            if ((e[0] & 0x80) == 0) ReadUnits(e, false);
            else if ((e[0] & 0x7f) == 1 && e.Length > 4) ReadUnits(e[4..], false);
        }
        bool ok = ReadUnits(data, true);
        frame = _hasFrame;
        if (!ok || _seq is not { } s)
        {
            (IsKey, PictureType) = (null, PictureType.None);
            return ok && !frame;
        }

        Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Av1 };
        // C takes the pixel format from its AV1 decoder, which does not know the RGB formats
        Par.PixelFormat = Format(s);
        (Par.Profile, Par.Level) = (s.Profile, s.Level);
        (Par.ColorSpace, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorRange) = (s.Matrix, s.Primaries, s.Transfer, s.FullRange ? ColorRange.Jpeg : ColorRange.Mpeg);
        if (s.FrameRate.Num != 0) Par.FrameRate = s.FrameRate;
        return true;
    }

    private static PixelFormat Format(Sequence s) => (s.Mono, s.SubX, s.SubY, s.BitDepth) switch
    {
        (true, _, _, 8) => PixelFormat.Gray, (true, _, _, 10) => PixelFormat.Gray10le, (true, _, _, _) => PixelFormat.Gray12le,
        (_, 0, _, 8) => PixelFormat.Yuv444p, (_, 0, _, 10) => PixelFormat.Yuv444p10le, (_, 0, _, _) => PixelFormat.Yuv444p12le,
        (_, _, 0, 8) => PixelFormat.Yuv422p, (_, _, 0, 10) => PixelFormat.Yuv422p10le, (_, _, 0, _) => PixelFormat.Yuv422p12le,
        (_, _, _, 8) => PixelFormat.Yuv420p, (_, _, _, 10) => PixelFormat.Yuv420p10le, _ => PixelFormat.Yuv420p12le,
    };

    /// <summary>cbs_av1_split_fragment + cbs_av1_read_unit; false when the data is damaged.</summary>
    private bool ReadUnits(ReadOnlySpan<byte> d, bool frames)
    {
        // C splits the whole fragment before it looks at the units
        for (var rest = d; !rest.IsEmpty;)
        {
            if (!UnitSize(rest, out _, out int total)) return false;
            rest = rest[total..];
        }
        bool seenHeader = false;
        while (!d.IsEmpty)
        {
            UnitSize(d, out int start, out int total);
            int type = d[0] >> 3 & 15;
            bool extension = (d[0] & 4) != 0;
            (_temporalId, _spatialId) = extension ? (d[1] >> 5, d[1] >> 3 & 3) : (0, 0);
            var payload = d[start..total];
            d = d[total..];
            if (extension && type is not (1 or 2) && _seq is { } q && q.PointIdc[0] is not 0 and var idc && ((idc >> _temporalId & 1) == 0 || (idc >> (_spatialId + 8) & 1) == 0)) continue;
            switch (type)
            {
                case 1:
                    seenHeader = false;
                    if (!ReadSequence(payload)) return false;
                    break;
                case 3 or 6 or 7: // frame header, frame, redundant frame header
                    if (seenHeader) break; // a copy of the previous one
                    if (!ReadFrameHeader(payload)) return false;
                    seenHeader = type != 6 && !_showExisting;
                    _hasFrame |= !_showExisting;
                    if (frames && type != 7) Describe();
                    break;
                case 4: // tile group: assume the frame is complete
                    seenHeader = false;
                    break;
            }
        }
        return true;
    }

    /// <summary>The body of the loop in av1_parser_parse.</summary>
    private void Describe()
    {
        if (!_show && !_showExisting) return;
        Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Av1 };
        // the size of the last layer: of the decoder in C
        (Par.Width, Par.Height) = (_frameWidth, _frameHeight);
        Par.SampleAspectRatio = Rational.Reduce((long)_frameHeight * _renderWidth, (long)_frameWidth * _renderHeight);
        if (_spatialId > 0) return;
        IsKey = _type == FrameKey && !_showExisting;
        PictureType = _type switch { FrameKey or FrameIntraOnly => PictureType.I, FrameInter => PictureType.P, _ => PictureType.SP };
    }

    private static bool UnitSize(ReadOnlySpan<byte> d, out int start, out int total)
    {
        (start, total) = (1, 0);
        if (d.IsEmpty || (d[0] & 0x80) != 0) return false;
        if ((d[0] & 4) != 0) start++;
        ulong size = 0;
        if ((d[0] & 2) != 0)
        {
            for (int i = 0; ; i++)
            {
                if (i == 8 || start >= d.Length) return false;
                byte b = d[start++];
                size |= (ulong)(b & 127) << (i * 7);
                if ((b & 128) == 0) break;
            }
        }
        else if (start > d.Length) return false;
        else size = (ulong)(d.Length - start);
        if ((ulong)d.Length < size + (ulong)start) return false;
        total = start + (int)size;
        return true;
    }

    private bool ReadSequence(ReadOnlySpan<byte> d)
    {
        var r = new BitReader(d);
        var s = new Sequence { Profile = (int)r.Read(3) };
        if (s.Profile > 2) return false;
        r.Skip(1);
        s.Reduced = r.ReadBit();
        if (s.Reduced) s.Level = (int)r.Read(5);
        else
        {
            int delayLength = 0;
            if (r.ReadBit())
            {
                uint units = r.Read(32), scale = r.Read(32);
                if (units == 0 || scale == 0) return false;
                long ticks = 1;
                s.EqualInterval = r.ReadBit();
                if (s.EqualInterval)
                {
                    int zeros = 0;
                    while (r.BitsLeft > 0 && !r.ReadBit()) zeros++;
                    if (zeros >= 32) return false;
                    ticks = 1L + ((1L << zeros) - 1) + (zeros > 0 ? r.Read(zeros) : 0);
                }
                if (ticks < long.MaxValue / units)
                {
                    var f = Rational.Reduce(scale, units * ticks);
                    s.FrameRate = f;
                }
                s.DecoderModel = r.ReadBit();
                if (s.DecoderModel)
                {
                    delayLength = (int)r.Read(5) + 1;
                    if (r.Read(32) == 0) return false;
                    s.BufferRemovalLength = (int)r.Read(5) + 1;
                    s.PresentationLength = (int)r.Read(5) + 1;
                }
            }
            bool initialDelay = r.ReadBit();
            s.Points = (int)r.Read(5) + 1;
            for (int i = 0; i < s.Points; i++)
            {
                s.PointIdc[i] = (int)r.Read(12);
                int level = (int)r.Read(5);
                if (i == 0) s.Level = level;
                if (level > 7) r.Skip(1);
                if (s.DecoderModel && r.ReadBit())
                {
                    s.PointHasModel[i] = true;
                    r.Read(delayLength);
                    r.Read(delayLength);
                    r.Skip(1);
                }
                if (initialDelay && r.ReadBit()) r.Skip(4);
            }
        }
        s.WidthBits = (int)r.Read(4) + 1;
        s.HeightBits = (int)r.Read(4) + 1;
        s.MaxWidth = (int)r.Read(s.WidthBits) + 1;
        s.MaxHeight = (int)r.Read(s.HeightBits) + 1;
        s.FrameIds = !s.Reduced && r.ReadBit();
        if (s.FrameIds)
        {
            s.DeltaIdLength = (int)r.Read(4) + 2;
            s.IdLength = (int)r.Read(3) + s.DeltaIdLength + 1;
        }
        r.Skip(3); // superblock size, filter intra, intra edge filter
        s.ForceScreenContent = s.ForceIntegerMv = SelectTools;
        if (!s.Reduced)
        {
            r.Skip(4); // compound, warped motion, dual filter
            bool orderHint = r.ReadBit();
            if (orderHint) r.Skip(2);
            if (!r.ReadBit()) s.ForceScreenContent = r.ReadBit1();
            if (s.ForceScreenContent > 0 && !r.ReadBit()) s.ForceIntegerMv = r.ReadBit1();
            if (orderHint) s.OrderHintBits = (int)r.Read(3) + 1;
        }
        s.Superres = r.ReadBit();
        r.Skip(2); // cdef, restoration

        bool high = r.ReadBit();
        s.BitDepth = !high ? 8 : s.Profile == 2 && r.ReadBit() ? 12 : 10;
        s.Mono = s.Profile != 1 && r.ReadBit();
        (s.Primaries, s.Transfer, s.Matrix) = r.ReadBit() ? ((int)r.Read(8), (int)r.Read(8), (int)r.Read(8)) : (2, 2, 2);
        if (s.Mono) (s.FullRange, s.SubX, s.SubY) = (r.ReadBit(), 1, 1);
        else if (s is { Primaries: 1, Transfer: 13, Matrix: 0 }) s.FullRange = true;
        else
        {
            s.FullRange = r.ReadBit();
            if (s.Profile == 0) (s.SubX, s.SubY) = (1, 1);
            else if (s.Profile == 2)
            {
                if (s.BitDepth != 12) s.SubX = 1;
                else
                {
                    s.SubX = r.ReadBit1();
                    if (s.SubX != 0) s.SubY = r.ReadBit1();
                }
            }
            if (s.SubX != 0 && s.SubY != 0) s.ChromaPosition = (int)r.Read(2);
        }
        r.Skip(s.Mono ? 1 : 2); // separate_uv_delta_q, film_grain_params_present
        if (r.BitsLeft < 0) return false;
        _seq = s;
        _bitDepth = s.BitDepth;
        return true;
    }

    /// <summary>uncompressed_header.</summary>
    private bool ReadFrameHeader(ReadOnlySpan<byte> d)
    {
        if (_seq is not { } s) return false;
        var r = new BitReader(d);
        int refresh = 0xFF, id = 0, orderHint = 0;
        bool resilient = false, sizeOverride = false;
        (_type, _show, _showExisting) = (FrameKey, true, false);
        if (!s.Reduced)
        {
            _showExisting = r.ReadBit();
            if (_showExisting)
            {
                var f = _refs[(int)r.Read(3)];
                if (!f.Valid) return false;
                (_type, _show) = (f.Type, false);
                (_frameWidth, _frameHeight, _renderWidth, _renderHeight) = (f.UpscaledWidth, f.Height, f.RenderWidth, f.RenderHeight);
                if (_type != FrameKey) return true;
                _bitDepth = f.BitDepth;
                Array.Fill(_refs, f);
                return true;
            }
            _type = (int)r.Read(2);
            _show = r.ReadBit();
            if (_show && s.DecoderModel && !s.EqualInterval) r.Read(s.PresentationLength);
            if (!_show) r.Skip(1);
            resilient = _type == FrameSwitch || _type == FrameKey && _show || r.ReadBit();
        }
        bool intra = _type is FrameKey or FrameIntraOnly, keyShown = _type == FrameKey && _show;
        if (keyShown)
            foreach (ref var f in _refs.AsSpan()) (f.Valid, f.OrderHint) = (false, 0);
        r.Skip(1);
        bool screenContent = s.ForceScreenContent == SelectTools ? r.ReadBit() : s.ForceScreenContent != 0;
        if (screenContent && s.ForceIntegerMv == SelectTools) r.Skip(1);
        if (s.FrameIds)
        {
            id = (int)r.Read(s.IdLength);
            int diff = 1 << s.DeltaIdLength;
            foreach (ref var f in _refs.AsSpan())
                if (id > diff ? f.Id > id || f.Id < id - diff : f.Id > id && f.Id < (1 << s.IdLength) + id - diff) f.Valid = false;
        }
        sizeOverride = _type == FrameSwitch || !s.Reduced && r.ReadBit();
        if (s.OrderHintBits > 0) orderHint = (int)r.Read(s.OrderHintBits);
        if (!intra && !resilient) r.Skip(3);
        if (s.DecoderModel && r.ReadBit())
            for (int i = 0; i < s.Points; i++)
            {
                int idc = s.PointIdc[i];
                if (s.PointHasModel[i] && (idc == 0 || (idc >> _temporalId & 1) != 0 && (idc >> (_spatialId + 8) & 1) != 0)) r.Read(s.BufferRemovalLength);
            }
        if (_type != FrameSwitch && !keyShown) refresh = (int)r.Read(8);
        if ((!intra || refresh != 0xFF) && s.OrderHintBits > 0 && resilient)
            foreach (ref var f in _refs.AsSpan())
                if ((int)r.Read(s.OrderHintBits) != f.OrderHint) f.Valid = false;

        if (!intra)
        {
            bool shortSignaling = s.OrderHintBits > 0 && r.ReadBit();
            if (shortSignaling) SetFrameRefs(s, (int)r.Read(3), (int)r.Read(3), orderHint);
            for (int i = 0; i < RefsPerFrame; i++)
            {
                if (!shortSignaling) _refIndex[i] = (int)r.Read(3);
                if (s.FrameIds) r.Read(s.DeltaIdLength);
            }
        }
        bool found = false;
        if (!intra && sizeOverride && !resilient)
            for (int i = 0; i < RefsPerFrame && !found; i++)
            {
                if (!r.ReadBit()) continue;
                ref var f = ref _refs[_refIndex[i]];
                if (!f.Valid) return false;
                (_frameWidth, _frameHeight, _renderWidth, _renderHeight) = (f.UpscaledWidth, f.Height, f.RenderWidth, f.RenderHeight);
                found = true;
            }
        if (!found)
        {
            (_frameWidth, _frameHeight) = sizeOverride ? ((int)r.Read(s.WidthBits) + 1, (int)r.Read(s.HeightBits) + 1) : (s.MaxWidth, s.MaxHeight);
            if (s.Superres && r.ReadBit()) r.Skip(3);
            (_renderWidth, _renderHeight) = r.ReadBit() ? ((int)r.Read(16) + 1, (int)r.Read(16) + 1) : (_frameWidth, _frameHeight);
        }
        if (r.BitsLeft < 0) return false;
        for (int i = 0; i < NumRefs; i++)
            if ((refresh >> i & 1) != 0)
                _refs[i] = new()
                {
                    Valid = true, Id = id, UpscaledWidth = _frameWidth, Height = _frameHeight, RenderWidth = _renderWidth, RenderHeight = _renderHeight,
                    Type = _type, BitDepth = _bitDepth, OrderHint = orderHint,
                };
        return true;
    }

    /// <summary>set_frame_refs.</summary>
    private void SetFrameRefs(Sequence s, int last, int golden, int orderHint)
    {
        Span<int> hints = stackalloc int[NumRefs];
        Span<bool> used = stackalloc bool[NumRefs];
        used.Clear();
        int current = 1 << (s.OrderHintBits - 1);
        for (int i = 0; i < NumRefs; i++)
        {
            int diff = _refs[i].OrderHint - orderHint;
            hints[i] = current + (diff & (current - 1)) - (diff & current);
        }
        _refIndex.AsSpan().Fill(-1);
        (_refIndex[0], _refIndex[3]) = (last, golden);
        used[last] = used[golden] = true;
        int latest = hints[last], earliest = hints[golden], found = -1;

        for (int i = 0; i < NumRefs; i++) // ALTREF
            if (!used[i] && hints[i] >= current && (found < 0 || hints[i] >= latest)) (found, latest) = (i, hints[i]);
        if (found >= 0) (_refIndex[6], used[found]) = (found, true);
        for (int k = 4; k <= 5; k++) // BWDREF, ALTREF2
        {
            found = -1;
            for (int i = 0; i < NumRefs; i++)
                if (!used[i] && hints[i] >= current && (found < 0 || hints[i] < earliest)) (found, earliest) = (i, hints[i]);
            if (found >= 0) (_refIndex[k], used[found]) = (found, true);
        }
        foreach (int k in (ReadOnlySpan<int>)[1, 2, 4, 5, 6])
        {
            if (_refIndex[k] >= 0) continue;
            found = -1;
            for (int i = 0; i < NumRefs; i++)
                if (!used[i] && hints[i] < current && (found < 0 || hints[i] >= latest)) (found, latest) = (i, hints[i]);
            if (found >= 0) (_refIndex[k], used[found]) = (found, true);
        }
        found = -1;
        for (int i = 0; i < NumRefs; i++)
            if (found < 0 || hints[i] < earliest) (found, earliest) = (i, hints[i]);
        foreach (ref int x in _refIndex.AsSpan()) if (x < 0) x = found;
    }

    public override void Reset()
    {
        // the parser is recreated after a seek in C
        _seq = null;
        _extraDataParsed = false;
        Array.Clear(_refs);
    }
}
