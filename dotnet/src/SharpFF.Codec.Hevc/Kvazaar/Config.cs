// Port of kvazaar src/cfg.c and the options of src/kvazaar.h (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC,
// project contributors). See licences/kvazaar.txt.
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Codec.Kvazaar;

internal enum SearchAlgorithm : byte { HexagonBlock, TestZone, Full, Full8, Full16, Full32, Full64, Diamond }
internal enum MvConstraint : byte { None, Frame, Tile, FrameAndTile, FrameAndTileMargin }
internal enum PictureHash : byte { None, Checksum, Md5 }
internal enum EarlyTermination : byte { Off, On, Sensitive }
internal enum RateAlgorithm : byte { None, Lambda, Oba }
[Flags] internal enum SaoModes : byte { None = 0, Edge = 1, Band = 2, Full = 3 }
[Flags] internal enum SliceModes : byte { None = 0, Tiles = 1, Wpp = 2 }
internal enum ScalingListMode : byte { Off, Custom, Default }

/// <summary>The settings of an encoder (kvz_config) and the parser of kvazaar's command line options.</summary>
internal sealed class Config
{
    public const int MaxGopLayers = 6, MaxGopLength = 32, MaxTilesPerDimension = 48, MaxSlices = 16;

    public int Width, Height;
    /// <summary>Only "input-fps" changes it; the bit limits of intra pictures use it although the wrapper sets the fraction.</summary>
    public double FrameRate = 25;
    public int FrameRateNum = 25, FrameRateDen = 1;
    public int Qp = 22, IntraQpOffset, IntraPeriod = 64, VpsPeriod;
    public bool IntraQpOffsetAuto = true;
    public bool Deblock = true;
    public int DeblockBeta, DeblockTc;
    public SaoModes Sao = SaoModes.Full;
    public bool Rdoq = true, RdoqSkip = true, SignHiding, Smp, Amp, MvRdo, FullIntraSearch, TransformSkip, Bipred, FastBipred = true;
    public int RdLevel, TrDepthIntra, SubpelLevel = 4, RefFrames = 4;
    public SearchAlgorithm Search;
    public int SarWidth, SarHeight, Overscan, VideoFormat = 5, FullRange, ColorPrimaries = 2, Transfer = 2, ColorMatrix = 2, ChromaLocation;
    public bool AccessUnitDelimiters, Lossless, Tmvp = true, ImplicitRdpcm;
    public string? FastCoeffTableFile, RoiFile;
    public bool RoiBinary;
    public ScalingListMode ScalingList;
    public int TargetBitrate;
    public uint MaxBitrate;
    public PictureHash Hash = PictureHash.Checksum;
    /// <summary>kvz_cu_split_termination: stop splitting blocks whose residual is zero.</summary>
    public bool StopSplitAtZero = true;
    public int FastResidualCostLimit;
    public int TileColumns = 1, TileRows = 1;
    public int[]? TileColumnSplit, TileRowSplit;
    public bool Wpp = true;
    /// <summary>Overlapped frames and threads, -1 = automatic.</summary>
    public int Owf = -1, Threads = -1;
    public int SliceCount = 1;
    public int[]? SliceAddresses = [0];
    public SliceModes Slices;
    /// <summary>Smallest and largest depth of the prediction units per GOP layer, -1 = as in the layer before.</summary>
    public readonly int[] InterDepthMin = Layers(0), InterDepthMax = Layers(3), IntraDepthMin = Layers(1), IntraDepthMax = Layers(4);
    public bool AddEncoderInfo = true;
    public MvConstraint MvConstraint;
    public EarlyTermination EarlyTermination = EarlyTermination.On;
    public bool IntraRdoTermination, Monochrome, OpenGop = true, SetQpInCu, ErpAqp;
    public int GopLength = 16, GopDepth, GopTemporal;
    public bool LowDelay;
    /// <summary>The GOP. A low-delay GOP keeps the QP model of whatever stood here before, as in C.</summary>
    public readonly GopPicture[] Gop = new GopPicture[MaxGopLength];
    public int Level = 62;
    public bool ForceLevel = true, HighTier;
    public uint MaxSearchSteps = uint.MaxValue;
    public int Vaq, MaxMerge = 5;
    public bool EarlySkip = true, ZeroCoeffRdo = true, IntraBitAllocation, ClipNeighbour = true;
    public RateAlgorithm RateAlgorithm;
    public bool CombineIntraCus = true, ForceInter, IntraChromaSearch;
    public uint PartialStartX, PartialStartY, PartialWidth, PartialHeight;

    public Config()
    {
        Array.Fill(Gop, new GopPicture(0, 0, 0, 0, 0, 0, false, [], []));
        GopPicture.RandomAccess16.CopyTo(Gop, 0);
    }

    private static int[] Layers(int first) => [first, -1, -1, -1, -1, -1];

    private static readonly string[] s_presetKeys =
    [
        "rd", "pu-depth-intra", "pu-depth-inter", "me", "gop", "ref", "bipred", "deblock", "signhide", "subme", "sao", "rdoq", "rdoq-skip",
        "transform-skip", "mv-rdo", "full-intra-search", "smp", "amp", "cu-split-termination", "me-early-termination", "intra-rdo-et",
        "early-skip", "fast-residual-cost", "max-merge",
    ];

    private static readonly (string Name, string Values)[] s_presets =
    [
        ("ultrafast", "0 2-3 1-2 hexbs 8 1 1 0:0 0 0 off 0 0 0 0 0 0 0 zero sensitive 0 1 28 5"),
        ("superfast", "0 2-3 1-2 hexbs 8 1 1 0:0 0 2 full 0 0 0 0 0 0 0 zero sensitive 0 1 28 5"),
        ("veryfast", "0 2-3 1-3 hexbs 8 1 1 0:0 0 2 full 0 0 0 0 0 0 0 zero sensitive 0 1 28 5"),
        ("faster", "0 2-3 1-3 hexbs 8 1 1 0:0 0 4 full 0 0 0 0 0 0 0 zero sensitive 0 1 0 5"),
        ("fast", "0 1-3 1-3 hexbs 8 2 1 0:0 0 4 full 0 0 0 0 0 0 0 zero sensitive 0 1 0 5"),
        ("medium", "0 1-4 0-3 hexbs 16 4 1 0:0 0 4 full 1 0 0 0 0 0 0 zero on 0 1 0 5"),
        ("slow", "1 1-4 0-3 hexbs 16 4 1 0:0 0 4 full 1 0 0 0 0 0 0 zero on 0 1 0 5"),
        ("slower", "2 1-4 0-3 hexbs 16 4 1 0:0 1 4 full 1 0 0 0 0 0 0 zero off 0 1 0 5"),
        ("veryslow", "3 1-4 0-3 tz 16 4 1 0:0 1 4 full 1 0 1 0 0 1 1 zero off 0 1 0 5"),
        ("placebo", "3 1-4 0-3 tz 16 4 1 0:0 1 4 full 1 0 1 1 0 1 1 off off 0 0 0 5"),
    ];

    /// <summary>Applies one option as kvz_config_parse does; false = unknown name or invalid value.</summary>
    /// <exception cref="SharpFFException">The option asks for something the port does not have.</exception>
    public bool Parse(string name, string value)
    {
        if (name.StartsWith("no-", StringComparison.Ordinal)) (name, value) = (name[3..], Bool(value) ? "false" : "true");
        switch (name)
        {
            case "width": Width = Int(value); break;
            case "height": Height = Int(value); break;
            case "input-res": return value == "auto" || Pair(value, 'x', ref Width, ref Height);
            case "input-fps": ParseFrameRate(value); break;
            case "qp": Qp = Int(value); break;
            case "period": IntraPeriod = Int(value); break;
            case "vps-period": VpsPeriod = Int(value); break;
            case "ref": RefFrames = Int(value); break;
            case "deblock":
                int beta = 0, tc = 0;
                if (Pair(value, ':', ref beta, ref tc)) (Deblock, DeblockBeta, DeblockTc) = (true, beta, tc);
                else Deblock = Bool(value);
                break;
            case "sao":
                int sao = Names(value, "off", "edge", "band", "full");
                Sao = sao >= 0 ? (SaoModes)sao : Bool(value) ? SaoModes.Full : SaoModes.None;
                break;
            case "rdoq": Rdoq = Bool(value); break;
            case "signhide": SignHiding = Bool(value); break;
            case "smp": Smp = Bool(value); break;
            case "amp": Amp = Bool(value); break;
            case "rd": RdLevel = Int(value); break;
            case "full-intra-search": FullIntraSearch = Bool(value); break;
            case "transform-skip": TransformSkip = Bool(value); break;
            case "tr-depth-intra": TrDepthIntra = Int(value); break;
            case "me": return Enum(value, ref Search, "hexbs", "tz", "full", "full8", "full16", "full32", "full64", "dia");
            case "subme": SubpelLevel = Int(value); break;
            case "source-scan-type":
                // The wrapper never marks its pictures as interlaced, so C encodes fields that nothing has been written to.
                int scan = Names(value, "progressive", "tff", "bff");
                return scan <= 0 ? scan == 0 : throw Unsupported(name, value);
            case "mv-constraint":
                int constraint = Names(value, "none", "frame", "tile", "frametile", "frametilemargin");
                MvConstraint = (MvConstraint)Math.Max(constraint, 0);
                return constraint >= 0;
            case "sar": return Pair(value, ':', ref SarWidth, ref SarHeight);
            case "overscan": return Enum(value, ref Overscan, "undef", "show", "crop");
            case "videoformat": return Enum(value, ref VideoFormat, "component", "pal", "ntsc", "secam", "mac", "undef");
            case "range": return Enum(value, ref FullRange, "tv", "pc");
            case "colorprim": return Enum(value, ref ColorPrimaries, "", "bt709", "undef", "", "bt470m", "bt470bg", "smpte170m", "smpte240m", "film", "bt2020");
            case "transfer":
                return Enum(value, ref Transfer, "", "bt709", "undef", "", "bt470m", "bt470bg", "smpte170m", "smpte240m", "linear", "log100",
                    "log316", "iec61966-2-4", "bt1361e", "iec61966-2-1", "bt2020-10", "bt2020-12");
            case "colormatrix":
                return Enum(value, ref ColorMatrix, "GBR", "bt709", "undef", "", "fcc", "bt470bg", "smpte170m", "smpte240m", "YCgCo", "bt2020nc", "bt2020c");
            case "chromaloc": ChromaLocation = Int(value); break;
            case "aud": AccessUnitDelimiters = Bool(value); break;
            case "cqmfile": throw Unsupported(name, value); // kvazaar 2.3.2 itself divides by zero, see ScalingLists
            case "fast-coeff-table": FastCoeffTableFile = value; break;
            case "scaling-list":
                int list = Names(value, "off", "custom", "default");
                ScalingList = (ScalingListMode)Math.Max(list, 0);
                return list >= 0;
            case "tiles-width-split": return ParseTiles(value, ref TileColumns, ref TileColumnSplit);
            case "tiles-height-split": return ParseTiles(value, ref TileRows, ref TileRowSplit);
            case "tiles":
                int columns = 0, rows = 0;
                if (!Pair(value, 'x', ref columns, ref rows)) return false;
                if (columns is < 1 or >= MaxTilesPerDimension || rows is < 1 or >= MaxTilesPerDimension) return false;
                (TileColumns, TileRows, TileColumnSplit, TileRowSplit, Tmvp, Wpp) = (columns, rows, null, null, false, false);
                break;
            case "wpp": Wpp = Bool(value); break;
            case "owf": Owf = value == "auto" ? -1 : Int(value); break;
            case "slices":
                switch (value)
                {
                    case "tiles": Slices = SliceModes.Tiles; return true;
                    case "wpp": Slices = SliceModes.Wpp; return true;
                    case "tiles+wpp": Slices = SliceModes.Tiles | SliceModes.Wpp; return true;
                    default: return ParseSlices(value);
                }
            case "threads": Threads = value == "auto" ? -1 : Int(value); break;
            case "cpuid": break; // selects between SIMD and plain functions, which give the same results
            case "pu-depth-inter": return ParseDepths(value, InterDepthMin, InterDepthMax);
            case "pu-depth-intra": return ParseDepths(value, IntraDepthMin, IntraDepthMax);
            case "info": AddEncoderInfo = Bool(value); break;
            case "gop": return ParseGop(value);
            case "intra-qp-offset": (IntraQpOffset, IntraQpOffsetAuto) = ((sbyte)Int(value), value == "auto"); break;
            case "open-gop": OpenGop = Bool(value); break;
            case "bipred": Bipred = Bool(value); break;
            case "bitrate":
                TargetBitrate = Int(value);
                if (RateAlgorithm == RateAlgorithm.None) RateAlgorithm = RateAlgorithm.Lambda;
                break;
            case "preset": return ParsePreset(value);
            case "mv-rdo": MvRdo = Bool(value); break;
            case "hash": return Enum(value, ref Hash, "none", "checksum", "md5");
            case "cu-split-termination":
                int termination = Names(value, "zero", "off");
                StopSplitAtZero = termination <= 0;
                return termination >= 0;
            case "crypto": return value == "off"; // C is built without encryption and refuses anything else
            case "me-early-termination":
                int early = Names(value, "off", "on", "sensitive");
                EarlyTermination = (EarlyTermination)Math.Max(early, 0);
                return early >= 0;
            case "intra-rdo-et": IntraRdoTermination = Bool(value); break;
            case "lossless": Lossless = Bool(value); break;
            case "tmvp": Tmvp = Bool(value) && TileColumns <= 1 && TileRows <= 1; break;
            case "rdoq-skip": RdoqSkip = Bool(value); break;
            case "input-format":
                int format = Names(value, "P400", "P420");
                if (format < 0) return false;
                Monochrome = format == 0;
                break;
            case "input-bitdepth": return Int(value) == 8;
            case "implicit-rdpcm": ImplicitRdpcm = Bool(value); break;
            case "roi": (RoiFile, RoiBinary) = (value, value.EndsWith(".bin", StringComparison.Ordinal)); break;
            case "set-qp-in-cu": SetQpInCu = Bool(value); break;
            case "erp-aqp": ErpAqp = Bool(value); break;
            case "level" or "force-level": return ParseLevel(value, name == "force-level");
            case "high-tier": HighTier = true; break;
            case "me-steps":
                if (!Long(value, out long steps) || steps is < -1 or > uint.MaxValue) return false;
                MaxSearchSteps = (uint)steps;
                break;
            case "fast-residual-cost": FastResidualCostLimit = (sbyte)Int(value); break;
            case "vaq": Vaq = Int(value); break;
            case "max-merge":
                int merge = Int(value);
                if (merge is < 1 or > 5) return false;
                MaxMerge = merge;
                break;
            case "early-skip": EarlySkip = Bool(value); break;
            case "partial-coding": return ParsePartialCoding(value);
            case "zero-coeff-rdo": ZeroCoeffRdo = Bool(value); break;
            case "rc-algorithm": return Enum(value, ref RateAlgorithm, "no-rc", "lambda", "oba");
            case "intra-bits": IntraBitAllocation = Bool(value); break;
            case "clip-neighbour": ClipNeighbour = Bool(value); break;
            case "combine-intra-cus": CombineIntraCus = Bool(value); break;
            case "force-inter": ForceInter = Bool(value); break;
            case "intra-chroma-search": IntraChromaSearch = Bool(value); break;
            case "fast-bipred": FastBipred = Bool(value); break;
            // Settings of the command line program or of messages: no effect on the stream.
            case "psnr" or "enable-logging": break;
            case "key": return value.Split([',', ';', ':'], StringSplitOptions.RemoveEmptyEntries) is { Length: 16 } key && key.All(static k => byte.TryParse(k, out _));
            case "input-file-format": return Names(value, "auto", "y4m", "yuv") >= 0;
            case "ml-pu-depth-intra" when !Bool(value): break;
            case "ml-pu-depth-intra" or "fastrd-sampling" or "fastrd-accuracy-check" or "fastrd-outdir" or "stats-file-prefix": throw Unsupported(name, value);
            default: return false;
        }
        return true;
    }

    private static SharpFFException Unsupported(string name, string value) =>
        new(ErrorCode.NotSupported, $"kvazaar option {name}={value} is not supported by this port");

    private void ParseFrameRate(string value)
    {
        int num = 0, den = 0;
        if (Pair(value, '/', ref num, ref den)) (FrameRateNum, FrameRateDen, FrameRate) = (num, den, (double)num / den);
        else
        {
            int length = 0;
            while (length < value.Length && (char.IsAsciiDigit(value[length]) || value[length] is '.' or '-' or '+' or 'e' or 'E')) length++;
            _ = double.TryParse(value.AsSpan(0, length), NumberStyles.Float, CultureInfo.InvariantCulture, out FrameRate);
            (FrameRateNum, FrameRateDen) = ((int)(FrameRate * 1000 + 0.49), 1000);
        }
    }

    private bool ParsePreset(string value)
    {
        int number = Int(value);
        int index = value == "0" || number is >= 1 and <= 9 ? number : Array.FindIndex(s_presets, p => p.Name == value);
        if (index < 0) return false;
        string[] values = s_presets[index].Values.Split(' ');
        for (int i = 0; i < values.Length; i++) Parse(s_presetKeys[i], values[i]);
        return true;
    }

    private bool ParseGop(string value)
    {
        if (value.StartsWith("lp-", StringComparison.Ordinal))
        {
            var scan = new Scanner(value);
            if (!(scan.Skip("lp-g") && scan.Int(out int g) && scan.Skip("d") && scan.Int(out int d) && scan.Skip("t") && scan.Int(out int t))) return false;
            if (g is < 1 or > 32 || d is < 1 or > 8 || t is < 1 or > 15) return false;
            (LowDelay, GopLength, GopDepth, GopTemporal, IntraBitAllocation, ClipNeighbour) = (true, g, d, t, true, false);
            return true;
        }
        switch (Int(value))
        {
            case 0: (GopLength, LowDelay, GopDepth, GopTemporal) = (0, false, 0, 0); return true;
            case 8: return Use(GopPicture.RandomAccess8);
            case 16: return Use(GopPicture.RandomAccess16);
            default: return false;
        }
        bool Use(GopPicture[] gop)
        {
            gop.CopyTo(Gop, 0);
            (LowDelay, GopLength, IntraBitAllocation, ClipNeighbour) = (false, gop.Length, false, true);
            return true;
        }
    }

    /// <summary>"uN" for N equal tiles, or a list of the positions of the edges.</summary>
    private bool ParseTiles(string value, ref int count, ref int[]? split)
    {
        bool ok = ParseEdges(value, ref count, ref split);
        if (count > 1) Tmvp = false;
        Wpp = false;
        return ok;
    }

    private static bool ParseEdges(string value, ref int count, ref int[]? split)
    {
        split = null;
        if (value.StartsWith('u')) return (count = Int(value.AsSpan(1))) is > 1 and < MaxTilesPerDimension;
        var edges = new List<int>();
        foreach (string s in value.Split(','))
        {
            count = edges.Count + 1;
            if (!new Scanner(s).Int(out int edge)) return false;
            edges.Add(edge);
            count = edges.Count + 1;
            if (count >= MaxTilesPerDimension) return false;
        }
        split = [.. edges];
        return true;
    }

    private bool ParseSlices(string value)
    {
        SliceAddresses = null;
        if (value.StartsWith('u')) return (SliceCount = Int(value.AsSpan(1))) is > 0 and < MaxSlices;
        var starts = new List<int> { 0 };
        foreach (string s in value.Split(','))
        {
            SliceCount = starts.Count;
            if (!new Scanner(s).Int(out int start)) return false;
            starts.Add(start);
            SliceCount = starts.Count;
            if (SliceCount >= MaxSlices) return false;
        }
        SliceAddresses = [.. starts];
        return true;
    }

    private static bool ParseDepths(string value, int[] min, int[] max)
    {
        min.AsSpan(1).Fill(-1);
        max.AsSpan(1).Fill(-1);
        string[] layers = value.Split(',');
        for (int i = 0; i < layers.Length; i++)
        {
            if (layers[i].Length == 0) continue;
            if (i >= MaxGopLayers) return false;
            var scan = new Scanner(layers[i]);
            if (!scan.Int(out int v)) return false;
            min[i] = v;
            if (!scan.Skip("-") || !scan.Int(out v)) return false;
            max[i] = v;
        }
        return true;
    }

    private bool ParseLevel(string value, bool force)
    {
        ForceLevel = force;
        var scan = new Scanner(value);
        if (!scan.Int(out int first)) return false;
        int level = scan.Skip(".") && scan.Int(out int second) ? first * 10 + second : first < 10 ? first * 10 : first;
        if (level is < 10 or > 62) return false;
        Level = level;
        return true;
    }

    private bool ParsePartialCoding(string value)
    {
        var scan = new Scanner(value);
        if (!(scan.Int(out int x) && scan.Skip("!") && scan.Int(out int y) && scan.Skip("!") && scan.Int(out int w) && scan.Skip("!") && scan.Int(out int h))) return false;
        (PartialStartX, PartialStartY, PartialWidth, PartialHeight) = ((uint)x, (uint)y, (uint)w, (uint)h);
        return true;
    }

    private static int Int(ReadOnlySpan<char> value) => new Scanner(value).Int(out int v) ? v : 0; // atoi
    /// <summary>strtol of the whole text, where 0x starts a hexadecimal and 0 an octal number.</summary>
    private static bool Long(string value, out long result)
    {
        ReadOnlySpan<char> s = value.AsSpan().TrimStart();
        bool minus = s.StartsWith('-');
        if (minus || s.StartsWith('+')) s = s[1..];
        int radix = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 : s.StartsWith('0') ? 8 : 10;
        if (radix == 16) s = s[2..];
        result = 0;
        foreach (char c in s)
        {
            int digit = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : 99;
            if (digit >= radix) return false;
            result = Math.Min(result * radix + digit, 1L << 40);
        }
        if (minus) result = -result;
        return s.Length > 0;
    }
    private static bool Bool(string value) => value is "1" or "true" or "yes";
    private static int Names(string value, params ReadOnlySpan<string> names) => names.IndexOf(value);
    private static bool Enum(string value, ref int field, params ReadOnlySpan<string> names)
    {
        int i = names.IndexOf(value);
        if (i >= 0) field = i;
        return i >= 0;
    }
    private static bool Enum<T>(string value, ref T field, params ReadOnlySpan<string> names) where T : struct, System.Enum
    {
        int i = names.IndexOf(value);
        if (i >= 0) field = (T)System.Enum.ToObject(typeof(T), i);
        return i >= 0;
    }
    private static bool Pair(string value, char separator, ref int a, ref int b)
    {
        var scan = new Scanner(value);
        if (!scan.Int(out int x)) return false;
        a = x;
        if (!scan.Skip(separator) || !scan.Int(out x)) return false;
        b = x;
        return true;
    }

    /// <summary>What the parser needs of sscanf: integers and fixed text.</summary>
    private ref struct Scanner(ReadOnlySpan<char> text)
    {
        private ReadOnlySpan<char> _rest = text;

        public bool Skip(ReadOnlySpan<char> prefix)
        {
            if (!_rest.StartsWith(prefix, StringComparison.Ordinal)) return false;
            _rest = _rest[prefix.Length..];
            return true;
        }

        public bool Skip(char c)
        {
            if (!_rest.StartsWith(c)) return false;
            _rest = _rest[1..];
            return true;
        }

        public bool Int(out int value)
        {
            _rest = _rest.TrimStart();
            int i = _rest.Length > 0 && _rest[0] is '-' or '+' ? 1 : 0, start = i;
            long v = 0;
            for (; i < _rest.Length && char.IsAsciiDigit(_rest[i]); i++) v = Math.Min(v * 10 + _rest[i] - '0', uint.MaxValue);
            value = (int)(i > 0 && _rest[0] == '-' ? -v : v);
            if (i == start) return false;
            _rest = _rest[i..];
            return true;
        }
    }

    /// <summary>kvz_config_process_lp_gop: builds the low-delay GOP from its length, depth and temporal distance.</summary>
    public void BuildLowDelayGop()
    {
        if (GopLength == 4 && RefFrames == 4)
        {
            GopPicture.LowDelay4.CopyTo(Gop, 0);
            return;
        }
        int length = GopLength;
        Span<int> modulos = stackalloc int[8]; // a picture belongs to the lowest depth where poc % modulo is 0
        for (int d = 0; d < GopDepth; d++) modulos[GopDepth - 1 - d] = 1 << d;
        modulos[0] = length;
        for (int poc = 1; poc <= length; poc++)
        {
            int layer = 1;
            while (layer < GopDepth && poc % modulos[layer - 1] != 0) layer++;
            var references = new int[RefFrames];
            // The first reference is the previous picture (or one GopTemporal away, or the nearest of a lower depth), the others are key pictures.
            if (GopTemporal <= 1)
            {
                references[0] = 1;
                if (poc >= 2) Gop[poc - 2] = Gop[poc - 2] with { IsRef = true };
            }
            else if (poc % GopTemporal == 0) references[0] = GopTemporal;
            else
            {
                int r = poc - 1;
                while (r > 0 && Layer(r) >= layer) r--;
                if (Layer(r) < layer)
                {
                    references[0] = poc - Gop[r].PocOffset;
                    Gop[r] = Gop[r] with { IsRef = true };
                }
                else references[0] = poc % length;
                int Layer(int i) => i == poc - 1 ? layer : Gop[i].Layer;
            }
            int key = poc;
            for (int i = 1; i < references.Length; i++)
            {
                while (key == references[i - 1]) key += length;
                references[i] = (sbyte)key; // C keeps distances in a signed byte
            }
            Gop[poc - 1] = Gop[poc - 1] with
            {
                PocOffset = poc, Layer = layer, QpOffset = layer, IsRef = false, RefNeg = references, RefPos = [], QpFactor = 0.4624,
            };
        }
        for (int i = 0; i < length; i++)
        {
            if (!Gop[i].IsRef) Gop[i] = Gop[i] with { QpFactor = 0.68 * 1.31 };
        }
        Gop[length - 1] = Gop[length - 1] with { IsRef = true, QpFactor = 0.578 };
    }

    /// <summary>Stops at settings that the port does not have, after all options are known.</summary>
    /// <exception cref="SharpFFException">There is one.</exception>
    public void CheckSupported()
    {
        if (Monochrome) throw Unsupported("input-format", "P400");
        if (PartialWidth != 0 || PartialHeight != 0) throw Unsupported("partial-coding", $"{PartialStartX}!{PartialStartY}!{PartialWidth}!{PartialHeight}");
        if (FastCoeffTableFile != null) throw Unsupported("fast-coeff-table", FastCoeffTableFile);
    }

    /// <summary>kvz_config_validate: writes a message for each problem and returns false when there was one.</summary>
    public bool Validate()
    {
        bool ok = true;
        Check(Vaq >= 0, "vaq strength must be positive");
        Check(Width > 0 && Width % 2 == 0, "width must be positive and a multiple of two");
        Check(Height > 0 && Height % 2 == 0, "height must be positive and a multiple of two");
        Check((Width + 63L) / 64 * ((Height + 63L) / 64) <= int.MaxValue / (3 * 64 * 64), $"resolution {Width}x{Height} too large");
        Check(!(FrameRate < 0) && FrameRateNum >= 0 && FrameRateDen > 0, "input-fps must be positive");
        Check(GopLength == 0 || IntraPeriod <= 1 || LowDelay || IntraPeriod % GopLength == 0,
            $"intra period ({IntraPeriod}) not a multiple of B-gop length ({GopLength})");
        Check(RefFrames is >= 1 and < 16, "ref out of range [1..15]");
        Check(DeblockBeta is >= -6 and <= 6, "deblock beta parameter out of range [-6..6]");
        Check(DeblockTc is >= -6 and <= 6, "deblock tc parameter out of range [-6..6]");
        Check(RdLevel is >= 0 and <= 6, "rd parameter out of range [0..5]");
        Check(TrDepthIntra is >= 0 and <= 4, "tr-depth-intra is out of range [0..4]");
        Check(SubpelLevel <= 4, "invalid subme parameter (must be in range 0-4)");
        Check(ChromaLocation is >= 0 and <= 5, "chromaloc parameter out of range [0..5]");
        Check(Owf >= -1, "owf must be nonnegative or -1");
        Check(Qp is >= 0 and <= 51, "qp parameter out of range [0..51]");
        Check(Math.Abs(IntraQpOffset) <= 51, "intra-qp-offset out of range [-51..51]");
        Check(TargetBitrate >= 0, "bitrate must be nonnegative");
        for (int i = 0; i < MaxGopLayers; i++)
        {
            if (InterDepthMin[i] < 0 || InterDepthMax[i] < 0) continue;
            Check(InterDepthMin[i] <= InterDepthMax[i] && InterDepthMax[i] <= 3, $"illegal value for pu-depth-inter ({InterDepthMin[i]}-{InterDepthMax[i]})");
            if (IntraDepthMin[i] < 0 || IntraDepthMax[i] < 0) continue;
            Check(IntraDepthMin[i] <= IntraDepthMax[i] && IntraDepthMax[i] <= 4, $"illegal value for pu-depth-intra ({IntraDepthMin[i]}-{IntraDepthMax[i]})");
        }
        Check(TileColumnSplit == null || EdgesOk(TileColumnSplit, Width), "tile separations in width must be increasing multiples of 64 smaller than the width");
        Check(TileRowSplit == null || EdgesOk(TileRowSplit, Height), "tile separations in height must be increasing multiples of 64 smaller than the height");
        Check(!ImplicitRdpcm || Lossless, "implicit-rdpcm is not supported without lossless");
        Check((Slices & SliceModes.Wpp) == 0 || Wpp, "slices=wpp does not work without wpp.");
        Check(ScalingList != ScalingListMode.Custom, "scaling-list=custom does not work without cqmfile=<FILE>.");
        ok &= ValidateLevel();
        Check(TargetBitrate <= 0 || RateAlgorithm != RateAlgorithm.None, "Bitrate set but rc-algorithm is turned off.");
        Check(TargetBitrate != 0 || RateAlgorithm == RateAlgorithm.None, "Rate control algorithm set but bitrate not set.");
        return ok;

        void Check(bool condition, string message)
        {
            if (condition) return;
            Log.Error("Input error: " + message);
            ok = false;
        }
        static bool EdgesOk(int[] edges, int size)
        {
            int last = 0;
            foreach (int edge in edges)
            {
                if (edge <= last || edge % 64 != 0) return false;
                last = edge;
            }
            return last < size;
        }
    }

    private bool ValidateLevel()
    {
        ReadOnlySpan<byte> levels = [10, 20, 21, 30, 31, 40, 41, 50, 51, 52, 60, 61, 62];
        ReadOnlySpan<uint> sampleRates =
            [552960, 3686400, 7372800, 16588800, 33177600, 66846720, 133693440, 267386880, 534773760, 1069547520, 1069547520, 2139095040, 4278190080];
        ReadOnlySpan<uint> pictureSizes =
            [36864, 122880, 245760, 552960, 983040, 2228224, 2228224, 8912896, 8912896, 8912896, 35651584, 35651584, 35651584];
        ReadOnlySpan<uint> mainRates = [128, 1500, 3000, 6000, 10000, 12000, 20000, 25000, 40000, 60000, 60000, 120000, 240000];
        ReadOnlySpan<uint> highRates = [30000, 50000, 100000, 160000, 240000, 240000, 480000, 800000];
        int index = levels.IndexOf((byte)Level);
        string name = (Level / 10.0).ToString(CultureInfo.InvariantCulture);
        if (index < 0) return Fail($"Input error: {name} is an invalid level value");
        if (HighTier && Level < 40) return Fail("Input error: high tier requires at least level 4");
        MaxBitrate = (HighTier ? highRates[index - 5] : mainRates[index]) * 1000;
        ulong samples = (ulong)(Width * Height), rate = samples * (ulong)((double)FrameRateNum / FrameRateDen);
        uint maxSquare = 8 * pictureSizes[index];
        bool ok = true;
        Check((uint)TargetBitrate <= MaxBitrate, $"target bitrate exceeds {MaxBitrate}, the maximum of level {name}");
        Check((uint)(Width * Width) <= maxSquare, $"picture width of {Width} is too large for this level ({name})");
        Check((uint)(Height * Height) <= maxSquare, $"picture height of {Height} is too large for this level ({name})");
        Check(samples <= pictureSizes[index], $"picture resolution of {Width}x{Height} is too large for this level ({name})");
        Check(rate <= sampleRates[index], $"framerate is too big for this level ({name}) and picture resolution");
        return ok || ForceLevel;

        void Check(bool condition, string message)
        {
            if (condition) return;
            if (ForceLevel) Log.Warn("Level warning: " + message);
            else Log.Error("Level error: " + message);
            ok = false;
        }
        static bool Fail(string message) { Log.Error(message); return false; }
    }
}
