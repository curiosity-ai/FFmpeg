// Port of libavcodec/av1_parser.c and of cbs_av1_read_unit (LGPL-2.1-or-later).
using SharpFF.Codec.Av1;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.Av1.Av1;

namespace SharpFF.Codec.Parsers;

/// <summary>
/// Reads the headers of complete AV1 temporal units. They are read to their end although the parser needs only the size: with an error
/// anywhere C takes nothing from the unit.
/// </summary>
internal sealed class Av1Parser : Parser
{
    private readonly Av1Cbs _cbs = new();
    private readonly BitCtx _bits = new();
    private readonly AV1RawFrame _frame = new();
    private readonly AV1RawTileGroup _tiles = new();
    private byte[] _unit = new byte[HeaderSize + Padding];
    /// <summary>More than the header of a frame can have; the tiles behind it are not copied.</summary>
    private const int HeaderSize = 4096, Padding = 64;
    private byte[] _extraData = [];
    private bool _extraDataParsed;

    // the last visible frame of the packet
    private (int Width, int Height, int RenderWidth, int RenderHeight) _size;
    private bool _hasFrame;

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

    /// <summary>AVCHROMA_LOC_*, which only the decoder sets; 0 when unknown.</summary>
    internal int ChromaLocation => _cbs.SequenceHeader?.ColorConfig.ChromaSamplePosition switch { 1 => 1, 2 => 3, _ => 0 };
    /// <summary>The maximum frame size of the sequence.</summary>
    internal (int Width, int Height) SequenceSize => _cbs.SequenceHeader is { } s ? (s.MaxFrameWidthMinus1 + 1, s.MaxFrameHeightMinus1 + 1) : default;

    /// <summary>False when the data is damaged; frame: there is one that has to be decoded.</summary>
    internal bool ParseComplete(ReadOnlySpan<byte> data, out bool frame)
    {
        if (_extraData.Length > 0 && !_extraDataParsed)
        {
            _extraDataParsed = true;
            ReadOnlySpan<byte> e = _extraData;
            if ((e[0] & 0x80) == 0) ReadUnits(e);
            else if ((e[0] & 0x7f) == 1 && e.Length > 4) ReadUnits(e[4..]);
        }
        (IsKey, PictureType, _hasFrame, _size) = (null, PictureType.None, false, default);
        bool ok = ReadUnits(data);
        frame = _hasFrame;
        if (!ok || _cbs.SequenceHeader is not { } s)
        {
            (IsKey, PictureType) = (null, PictureType.None);
            return ok && !frame;
        }

        Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Av1 };
        if (_size.Width > 0)
        {
            (Par.Width, Par.Height) = (_size.Width, _size.Height);
            Par.SampleAspectRatio = Rational.Reduce((long)_size.Height * _size.RenderWidth, (long)_size.Width * _size.RenderHeight);
        }
        var c = s.ColorConfig;
        // C takes the pixel format from its AV1 decoder, which does not know the RGB formats
        Par.PixelFormat = Format(c, s.SeqProfile == 2 && c.TwelveBit != 0 ? 12 : c.HighBitdepth != 0 ? 10 : 8);
        (Par.Profile, Par.Level) = (s.SeqProfile, s.SeqLevelIdx[0]);
        (Par.ColorSpace, Par.ColorPrimaries, Par.ColorTransfer) = (c.MatrixCoefficients, c.ColorPrimaries, c.TransferCharacteristics);
        Par.ColorRange = c.ColorRange != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        if (s.TimingInfoPresentFlag != 0) SetFrameRate(s.TimingInfo);
        return true;
    }

    /// <summary>ff_av1_framerate.</summary>
    private void SetFrameRate(AV1RawTimingInfo t)
    {
        long ticks = 1L + t.NumTicksPerPictureMinus1;
        Par!.FrameRate = ticks < long.MaxValue / t.NumUnitsInDisplayTick ? Rational.Reduce(t.TimeScale, t.NumUnitsInDisplayTick * ticks) : new(0, 1);
    }

    private static PixelFormat Format(AV1RawColorConfig c, int depth) => (c.MonoChrome != 0, c.SubsamplingX, c.SubsamplingY, depth) switch
    {
        (true, _, _, 8) => PixelFormat.Gray, (true, _, _, 10) => PixelFormat.Gray10le, (true, _, _, _) => PixelFormat.Gray12le,
        (_, 0, _, 8) => PixelFormat.Yuv444p, (_, 0, _, 10) => PixelFormat.Yuv444p10le, (_, 0, _, _) => PixelFormat.Yuv444p12le,
        (_, _, 0, 8) => PixelFormat.Yuv422p, (_, _, 0, 10) => PixelFormat.Yuv422p10le, (_, _, 0, _) => PixelFormat.Yuv422p12le,
        (_, _, _, 8) => PixelFormat.Yuv420p, (_, _, _, 10) => PixelFormat.Yuv420p10le, _ => PixelFormat.Yuv420p12le,
    };

    /// <summary>cbs_av1_split_fragment + cbs_av1_read_unit; false when the data is damaged.</summary>
    private bool ReadUnits(ReadOnlySpan<byte> d)
    {
        // C splits the whole fragment before it looks at the units
        for (var rest = d; !rest.IsEmpty;)
        {
            if (!UnitSize(rest, out _, out int total)) return false;
            rest = rest[total..];
        }
        try
        {
            while (!d.IsEmpty)
            {
                UnitSize(d, out int start, out int total);
                if (!ReadUnit(d[..total], start)) return false;
                d = d[total..];
            }
            return true;
        }
        catch (SharpFFException)
        {
            return false;
        }
    }

    private bool ReadUnit(ReadOnlySpan<byte> d, int start)
    {
        int type = d[0] >> 3 & 15;
        bool extension = (d[0] & 4) != 0;
        (_cbs.TemporalId, _cbs.SpatialId) = extension ? (d[1] >> 5, d[1] >> 3 & 3) : (0, 0);
        if (type is not (1 or 2 or 3 or 4 or 6 or 7)) return true;
        if (extension && type is not (1 or 2) && _cbs.SequenceHeader is { } q && q.OperatingPointIdc[0] is not 0 and var idc &&
            ((idc >> _cbs.TemporalId & 1) == 0 || (idc >> (_cbs.SpatialId + 8) & 1) == 0)) return true;

        int size = type is 4 or 6 ? Math.Min(d.Length, HeaderSize) : d.Length;
        if (_unit.Length < size + Padding) _unit = new byte[Math.Max(size + Padding, 2 * _unit.Length)];
        d[..size].CopyTo(_unit);
        _unit.AsSpan(size, Padding).Clear();
        _bits.Init(new(_unit, 0), size * 8);
        _bits.Index = start * 8;
        _cbs.OutBits = _cbs.DerivedCount = 0;
        switch (type)
        {
            case 1:
                var seq = new AV1RawSequenceHeader();
                if (Av1SequenceHeaderObu(_cbs, _bits, seq) < 0) return false;
                _cbs.SequenceHeader = seq;
                break;
            case 2: Av1TemporalDelimiterObu(_cbs, _bits); break;
            case 3 or 7:
                bool copy = _cbs.SeenFrameHeader != 0;
                if (Av1FrameHeaderObu(_cbs, _bits, _frame.Header, type == 7 ? 1 : 0) < 0) return false;
                if (!copy) Describe(type);
                break;
            default:
                if (type == 6)
                {
                    if (Av1FrameObu(_cbs, _bits, _frame) < 0) return false;
                    Describe(type);
                }
                if (_cbs.SeenFrameHeader == 0 || _bits.Index >= _bits.SizeInBits || Av1TileGroupObu(_cbs, _bits, _tiles) < 0) return false;
                return _bits.Index < _bits.SizeInBits;
        }
        if (d.Length == start) return true;
        int left = _bits.SizeInBits - _bits.Index;
        return left > 0 && Av1TrailingBits(_cbs, _bits, left) >= 0;
    }

    /// <summary>The body of the loop in av1_parser_parse.</summary>
    private void Describe(int type)
    {
        var h = _frame.Header;
        bool existing = h.ShowExistingFrame != 0;
        _hasFrame |= !existing;
        if (type == 7 || h.ShowFrame == 0 && !existing) return;
        // the size of the last layer: of the decoder in C
        _size = (h.FrameWidthMinus1 + 1, h.FrameHeightMinus1 + 1, h.RenderWidthMinus1 + 1, h.RenderHeightMinus1 + 1);
        if (_cbs.SpatialId > 0) return;
        IsKey = h.FrameType == AV1_FRAME_KEY && !existing;
        PictureType = h.FrameType switch { AV1_FRAME_KEY or AV1_FRAME_INTRA_ONLY => PictureType.I, AV1_FRAME_INTER => PictureType.P, _ => PictureType.SP };
    }

    private static bool UnitSize(ReadOnlySpan<byte> d, out int start, out int total)
    {
        (start, total) = (1, 0);
        if (d.IsEmpty || (d[0] & 0x81) != 0) return false;
        if ((d[0] & 4) != 0)
        {
            if (d.Length < 2 || (d[1] & 7) != 0) return false;
            start++;
        }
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

    public override void Reset()
    {
        // the parser is recreated after a seek in C
        _cbs.SequenceHeader = null!;
        _cbs.SeenFrameHeader = 0;
        _extraDataParsed = false;
        for (int i = 0; i < _cbs.Ref.Length; i++) _cbs.Ref[i] = new();
    }
}
