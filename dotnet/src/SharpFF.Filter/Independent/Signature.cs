// signature: MPEG-7 video signature (ISO/IEC 15938-3 Amd 4). Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: S. Paschalakis et al., "The MPEG-7 Video Signature Tools for Content Identification" (IEEE TCSVT 22(7), 2012; author's copy of the
// University of Surrey) for the elements, the ternary thresholds, words, bags of words, confidence, segments and the three stages of the matching;
// doc/filters.texi and "ffmpeg -h filter=signature". The paper does not list the regions of the 380 elements: they, the elements of the words, the
// scale of the confidence and both file layouts were measured with small pictures (dotnet/licences/independent-filters.md).
using System.Globalization;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Computes the signatures of all inputs, writes them to files and looks for common parts of the inputs. Passes the first input through.</summary>
internal sealed class SignatureFilter : Filter
{
    private VideoSignature[] _inputs = [];
    private string? _file;
    private int _mode, _ended;
    private long _eof = FFConst.NoPts;

    protected internal override void Init()
    {
        int n = Options.I("nb_inputs");
        if (n > 65536) throw SharpFFException.InvalidArgument($"signature: {n} inputs");
        InputTypes = new MediaType[n];
        Array.Fill(InputTypes, MediaType.Video);
        _inputs = new VideoSignature[n];
        (_mode, _file) = (Options.I("detectmode"), Options.Get("filename"));
        if (_file is { Length: 0 }) _file = null;
        if (n > 1 && _file is not null && NumberedName(_file, 0) is null)
            throw SharpFFException.InvalidArgument("signature: the filename must contain %d or %0nd, if there is more than one input");
    }

    /// <summary>Replaces the only %d or %0nd; null when the name is no such pattern.</summary>
    private static string? NumberedName(string name, int number)
    {
        int at = name.IndexOf('%'), e = at + 1, width = 0;
        if (at < 0 || name.IndexOf('%', e) >= 0) return null;
        while (e < name.Length && char.IsAsciiDigit(name[e]) && width < 100) width = width * 10 + name[e++] - '0';
        return e < name.Length && name[e] == 'd' ? name[..at] + number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0') + name[(e + 1)..] : null;
    }

    protected internal override void ConfigureInput(Link l) => _inputs[l.DstPad] = new(l.Width, l.Height, l.TimeBase);

    protected override void OnFrame(int pad, Frame f)
    {
        _inputs[pad].Add(f);
        if (pad == 0) Send(0, f);
        else Graph.Recycle(f);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (pad == 0) _eof = Rescale(pts, In.TimeBase, Out.TimeBase);
        if (++_ended < _inputs.Length) return;
        if (_mode != 0) Compare();
        if (_file is not null) for (int i = 0; i < _inputs.Length; i++) Write(i);
        SendEof(0, _eof);
    }

    private void Write(int i)
    {
        if (_inputs[i].Count == 0) return;
        string name = _inputs.Length > 1 ? NumberedName(_file!, i)! : _file!;
        try
        {
            using var s = File.Create(name);
            if (Options.I("format") == 1) SignatureFile.WriteXml(_inputs[i], s);
            else SignatureFile.WriteBinary(_inputs[i], s);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error($"[{Instance} @ 0x0] cannot open file {name}: {e.Message}");
        }
    }

    private void Compare()
    {
        var matcher = new SignatureMatcher(Options.I("th_d"), Options.I("th_dc"), Options.I("th_xh"), Options.I("th_di"), Options.D("th_it"));
        for (int a = 0; a < _inputs.Length; a++)
            for (int b = a + 1; b < _inputs.Length; b++)
            {
                VideoSignature x = _inputs[a], y = _inputs[b];
                if (matcher.Find(x, y, _mode == 2) is not { } m)
                {
                    Info($"no matching of video {a} and {b}");
                    continue;
                }
                Info(string.Create(CultureInfo.InvariantCulture,
                    $"matching of video {a} at {x.Times[m.A] * x.TimeBase.ToDouble():F6} and {b} at {y.Times[m.B] * y.TimeBase.ToDouble():F6}, {m.Frames} frames matching"));
                if (m.Whole) Info("whole video matching");
            }
    }
}

/// <summary>The signatures of all frames of one video.</summary>
internal sealed class VideoSignature
{
    public const int Elements = 380, Words = 5, WordValues = 243, SegmentLength = 90, SegmentStep = 45, Grid = 32;
    /// <summary>Two bits for each element, "above 0" and "above 1": the L1 distance is the number of different bits.</summary>
    public const int Longs = 12;

    public readonly int Width, Height;
    public readonly Rational TimeBase;
    public readonly List<long> Times = [];
    public readonly List<byte> Confidence = [], WordList = [];
    private readonly List<ulong> _bits = [];
    private readonly ushort[] _columns;
    private readonly long[] _sums = new long[Grid], _integral = new long[(Grid + 1) * (Grid + 1)], _values = new long[Elements], _sorted = new long[Elements];
    private readonly long[] _scaleX = new long[Grid], _scaleY = new long[Grid];
    /// <summary>What the mean of a block with the value 1 is after scaling.</summary>
    private readonly long _one;

    public int Count => Times.Count;
    public int Segments => (Count + SegmentStep - 1) / SegmentStep;

    public VideoSignature(int width, int height, Rational timeBase)
    {
        if (width < Grid || height < Grid) throw SharpFFException.InvalidArgument($"signature: the picture has {width}x{height} samples, 32x32 is the least");
        (Width, Height, TimeBase, _columns) = (width, height, timeBase, new ushort[width]);
        _one = Scales(width, _scaleX) * Scales(height, _scaleY);
        if (_one <= 1L << 31) return;
        // exact numbers would not fit in 64 bits
        for (int i = 0; i < Grid; i++)
        {
            _scaleX[i] = Rounded(Start(i + 1, width) - Start(i, width));
            _scaleY[i] = Rounded(Start(i + 1, height) - Start(i, height));
        }
        _one = 1L << 30;
        static long Rounded(int n) => ((1 << 15) + n / 2) / n;
    }

    /// <summary>First sample of a block.</summary>
    private static int Start(int i, int size) => (i * size + Grid - 1) / Grid;

    /// <summary>Blocks differ by one sample in size. Factors that bring them to one denominator keep all comparisons exact.</summary>
    private static long Scales(int size, long[] scale)
    {
        long a = size / Grid, b = size % Grid == 0 ? 1 : a + 1;
        for (int i = 0; i < Grid; i++) scale[i] = a * b / (Start(i + 1, size) - Start(i, size));
        return a * b;
    }

    public ReadOnlySpan<ulong> Bits(int frame) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_bits).Slice(frame * Longs, Longs);

    public int Element(int frame, int e)
    {
        var b = Bits(frame);
        return (int)(b[e >> 6] >> (e & 63) & 1) + (int)(b[(e >> 6) + Longs / 2] >> (e & 63) & 1);
    }

    /// <summary>Last frame of a segment.</summary>
    public int SegmentEnd(int segment) => Math.Min(segment * SegmentStep + SegmentLength, Count) - 1;

    /// <summary>The words that occur in a segment, 243 bits (4 numbers) for each of the five kinds.</summary>
    public void Bag(int segment, Span<ulong> bag)
    {
        bag.Clear();
        for (int i = segment * SegmentStep, e = SegmentEnd(segment); i <= e; i++)
            for (int k = 0; k < Words; k++)
            {
                int w = WordList[i * Words + k];
                bag[k * 4 + (w >> 6)] |= 1UL << (w & 63);
            }
    }

    public void Add(Frame f)
    {
        Integrate(f);
        Measure();
        Span<byte> digits = stackalloc byte[Elements];
        for (int c = 0, at = 0; c < CategoryLength.Length; at += CategoryLength[c++]) Quantise(at, CategoryLength[c], digits);

        Span<ulong> bits = stackalloc ulong[Longs];
        for (int e = 0; e < Elements; e++)
        {
            bits[e >> 6] |= (ulong)(digits[e] + 1 >> 1) << (e & 63);
            bits[(e >> 6) + Longs / 2] |= (ulong)(digits[e] >> 1) << (e & 63);
        }
        foreach (ulong b in bits) _bits.Add(b);
        for (int k = 0; k < Words; k++)
        {
            int w = 0;
            for (int i = 0; i < 5; i++) w = w * 3 + digits[WordElements[k * 5 + i]];
            WordList.Add((byte)w);
        }
        Confidence.Add(Certainty());
        Times.Add(f.Pts);
    }

    /// <summary>Means of 32x32 blocks, summed up from the top left corner.</summary>
    private void Integrate(Frame f)
    {
        var columns = _columns.AsSpan();
        for (int by = 0; by < Grid; by++)
        {
            int y = Start(by, Height), end = Start(by + 1, Height);
            _sums.AsSpan().Clear();
            while (y < end)
            {
                columns.Clear();
                for (int stop = Math.Min(y + 256, end); y < stop; y++) AddRow(f.Row(0, y, Width), columns);
                for (int bx = 0; bx < Grid; bx++) _sums[bx] += Sum(columns[Start(bx, Width)..Start(bx + 1, Width)]);
            }
            long row = 0;
            var above = _integral.AsSpan(by * (Grid + 1), Grid + 1);
            var here = _integral.AsSpan((by + 1) * (Grid + 1), Grid + 1);
            for (int bx = 0; bx < Grid; bx++)
            {
                row += _sums[bx] * _scaleX[bx] * _scaleY[by];
                here[bx + 1] = above[bx + 1] + row;
            }
        }
    }

    private static void AddRow(ReadOnlySpan<byte> s, Span<ushort> d)
    {
        while (s.Length >= 32 && d.Length >= 32)
        {
            var v = Vector256.Create(s);
            (Vector256.WidenLower(v) + Vector256.Create((ReadOnlySpan<ushort>)d)).CopyTo(d);
            (Vector256.WidenUpper(v) + Vector256.Create((ReadOnlySpan<ushort>)d[16..])).CopyTo(d[16..]);
            s = s[32..];
            d = d[32..];
        }
        for (int i = 0; i < s.Length && i < d.Length; i++) d[i] += s[i];
    }

    private static uint Sum(ReadOnlySpan<ushort> s)
    {
        uint sum = 0;
        var v = Vector256<uint>.Zero;
        while (s.Length >= 16)
        {
            var (a, b) = Vector256.Widen(Vector256.Create(s));
            v += a + b;
            s = s[16..];
        }
        foreach (ushort x in s) sum += x;
        return sum + Vector256.Sum(v);
    }

    /// <summary>
    /// The value of each element: a mean less 128, or the difference of two means. The numbers of a category have the same factor, its Scale.
    /// </summary>
    private void Measure()
    {
        int e = 0, line = 0;
        var t = Regions(0);
        for (int c = 0; c < CategoryLength.Length; c++)
            for (int i = 0; i < CategoryLength[c]; i++, e++)
            {
                if (t.IsEmpty) t = Regions(++line);
                int plus = t[0] - '0', minus = t[1] - '0';
                t = t[2..];
                long v = Mean(ref t, plus, Scale[c]);
                _values[e] = v - (minus == 0 ? 128 * _one * Scale[c] : Mean(ref t, minus, Scale[c]));
            }
    }

    private long Mean(ref ReadOnlySpan<byte> t, int count, int scale)
    {
        long sum = 0;
        int area = 0;
        for (; count > 0; count--, t = t[4..])
        {
            int x0 = Digit(t[0]), y0 = Digit(t[1]), x1 = Digit(t[2]), y1 = Digit(t[3]);
            sum += _integral[y1 * 33 + x1] - _integral[y0 * 33 + x1] - _integral[y1 * 33 + x0] + _integral[y0 * 33 + x0];
            area += (x1 - x0) * (y1 - y0);
        }
        return sum * (scale / area);
    }

    private static int Digit(byte c) => c <= '9' ? c - '0' : c - 'A' + 10;

    /// <summary>0, 1, 2: the third of the elements of a category with the smallest amounts becomes 1.</summary>
    private void Quantise(int at, int n, Span<byte> digits)
    {
        var v = _values.AsSpan(at, n);
        var s = _sorted.AsSpan(0, n);
        for (int i = 0; i < n; i++) s[i] = Math.Abs(v[i]);
        s.Sort();
        long limit = s[(int)(.3333 * n)];
        for (int i = 0; i < n; i++) digits[at + i] = (byte)(v[i] > limit ? 2 : v[i] < -limit ? 0 : 1);
    }

    /// <summary>The median of the differences, times eight. The nine elements of D6 count with 0.4 of their value in the files of FFmpeg (measured).</summary>
    private byte Certainty()
    {
        int from = CategoryLength[0] + CategoryLength[1], n = Elements - from, e = from;
        for (int c = 2; c < CategoryLength.Length; c++)
        {
            Int128 divisor = (Int128)_one * Scale[c] * (c == 7 ? 5 : 1);
            int factor = c == 7 ? 16 : 8;
            for (int i = 0; i < CategoryLength[c]; i++, e++)
            {
                long v = Math.Abs(_values[e]);
                _sorted[e - from] = divisor <= long.MaxValue && v <= long.MaxValue / 16 ? v * factor / (long)divisor : (long)((Int128)v * factor / divisor);
            }
        }
        var s = _sorted.AsSpan(0, n);
        s.Sort();
        return (byte)Math.Min(s[n / 2], 255);
    }

    /// <summary>Elements of the categories A1, A2, D1 to D8.</summary>
    private static ReadOnlySpan<byte> CategoryLength => [20, 12, 116, 25, 36, 30, 62, 9, 50, 20];

    /// <summary>A common multiple of the region sizes (in blocks) of each category.</summary>
    private static ReadOnlySpan<int> Scale => [256, 64 * 169 * 25 * 49, 8, 32, 100, 36, 10080, 24, 32, 128];

    /// <summary>The five elements of each word, the first one is the highest digit.</summary>
    private static ReadOnlySpan<ushort> WordElements =>
    [
        210, 217, 219, 274, 334, 44, 175, 233, 270, 273, 57, 70, 103, 237, 269, 100, 285, 295, 337, 354, 101, 102, 111, 275, 296,
    ];

    /// <summary>
    /// The regions of the elements. Each has the number of rectangles that count positive and negative, then for each rectangle left, top, right and
    /// bottom in blocks, 0-9 and A-W for 0 to 32. Elements do not cross the end of a line.
    /// </summary>
    private static ReadOnlySpan<byte> Regions(int line) => line switch
    {
        0 => "1000881080G810088G1088GG10G0O810O0W810G8OG10O8WG100G8O108GGO100O8W108OGW10GGOO10OGWO10GOOW10OOWW1000GG10G0WG100GGW10GGWW1022AA10C2KA10M2UA102CAK10CCKK"u8,
        1 => "10MCUK102MAU10CMKU10MMUU1099NN1066QQ1033TT11002420441140824284110648044611648844681180A4A0C411C0G2C2G41186C884C611E4G8C4E811082C284C11488A4A8C"u8,
        2 => "110E4G0C4E116C8G4C6G1188ACA8CC11C8GACAGC118ECG8CCE11ECGGCCEG11G0K2G2K411M0O4K0M411G4I8I4K811K6O8K4O611O0S2O2S411U0W4S0U411O4Q8Q4S811S6W8S4W611G8KAGAKC"u8,
        3 => "11M8OCK8MC11GCIGICKG11KEOGKCOE11O8SAOASC11U8WCS8UC11OCQGQCSG11SEWGSCWE110G4I0I4K116G8K4G6K110K2O2K4O114M8O4K8M118GCI8ICK11EGGKCGEK118KAOAKCO11CMGOCKGM"u8,
        4 => "110O4Q0Q4S116O8S4O6S110S2W2S4W114U8W4S8U118OCQ8QCS11EOGSCOES118SAWASCW11CUGWCSGU11GGIKIGKK11KGOIKIOK11GMKOGKKM11MKOOKKMO11OGQKQGSK11SGWISIWK11OMSOOKSM"u8,
        5 => "11UKWOSKUO11GOISIOKS11KOOQKQOS11GUKWGSKU11MSOWKSMW11OOQSQOSS11SOWQSQWS11OUSWOSSU11USWWSSUW11224642661162A464A611286A26681186AA668A11C2E6E2G611G2K4G4K6"u8,
        6 => "11C8GAC6G811I6KAG6IA11M2O6O2Q611Q2U4Q4U611M8QAM6Q811S6UAQ6SA112C4G4C6G116CAE6EAG112I6K2G6I118GAK6G8K11CCGECEGG11GCKEGEKG11CIGKCGGI11GIKKGGKI11MCOGOCQG"u8,
        7 => "11QCUEQEUG11MIQKMGQI11SGUKQGSK112M4Q4M6Q116MAO6OAQ112S6U2Q6S118QAU6Q8U11CMEQEMGQ11GMKOGOKQ11CSGUCQGS11IQKUGQIU11MMOQOMQQ11QMUOQOUQ11MSQUMQQS11SQUUQQSU"u8,
        8 => "1177B979BB11B7DBD7FB117B9F9BBF11BBFDBDFF11H7L9H9LB11L7NBN7PB11HBJFJBLF11LBPDLDPF117HBJ7JBL11BHDLDHFL117L9P9LBP11BLFNBNFP11HHLJHJLL11LHNLNHPL11HLJPJLLP"u8,
        9 => "11LLPNLNPP2200444488408404482280C4C4G8C0G484C822G0K4K4O8K0O4G4K822O0S4S4W8S0W4O4S822084C4C8G488C0C4G2288CCCCGGC8GC8CCG22G8KCKCOGK8OCGCKG"u8,
        10 => "22O8SCSCWGS8WCOCSG220G4K4K8O4G8K0K4O228GCKCKGOCGGK8KCO22GGKKKKOOKGOKGKKO22OGSKSKWOSGWKOKSO220O4S4S8W4O8S0S4W228OCSCSGWCOGS8SCW22GOKSKSOWKOOSGSKW"u8,
        11 => "22OOSSSSWWSOWSOSSW22448888CC84C8488C22C4G8G8KCG4K8C8GC22K4O8O8SCO4S8K8OC224C8G8GCK8CCG4G8K22CCGGGGKKGCKGCGGK22KCOGOGSKOCSGKGOK224K8O8OCS8KCO4O8S"u8,
        12 => "22CKGOGOKSGKKOCOGS22KKOOOOSSOKSOKOOS1111BBB1LB1111BBL1VB1111BB1BBL1111BBBBLL1111BBLBVL1111BB1LBV1111BBBLLV1111BBLLVV11B1LBL1VB11B1LB1BBL11B1LBBBLL"u8,
        13 => "11B1LBLBVL11B1LB1LBV11B1LBBLLV11B1LBLLVV11L1VB1BBL11L1VBBBLL11L1VBLBVL11L1VB1LBV11L1VBBLLV11L1VBLLVV111BBLBBLL111BBLLBVL111BBL1LBV111BBLBLLV111BBLLLVV"u8,
        14 => "11BBLLLBVL11BBLL1LBV11BBLLBLLV11BBLLLLVV11LBVL1LBV11LBVLBLLV11LBVLLLVV111LBVBLLV111LBVLLVV11BLLVLLVV117DDJJDPJ11D7JDDJJP1177DDJJPP11J7PD7JDP11D7JDJDPJ"u8,
        15 => "11JDPJDJJP11DJJP7DDJ117DDJD7JD1177DDJ7PD11J7PDJJPP11JJPP7JDP117JDP77DD11DDJJD1J711DDJJPDVJ11DDJJDPJV11DDJJ1D7J11D1J7DPJV111D7JPDVJ1171D7J1P7117PDVJPPV"u8,
        16 => "11177D1J7P11P7VDPJVP1171D7177D11J1P7P7VD11PJVPJPPV111J7P7PDV111177P1V711P1V7PPVV11PPVV1P7V111P7V117741114B41B484BB488B448841B1EBE1L4I4LBE8IBE4I8"u8,
        17 => "41L1OBO1V4S4VBO8SBO4S8411B4L4BBE8EBL4I8L4E8I41BBELEBLEIELLEIILEEII41LBOLOBVESEVLOISLOESI411L4V4LBO8OBV4S8V4O8S41BLEVELLOIOLVESIVEOIS"u8,
        18 => "41LLOVOLVOSOVVOSSVOOSS41669G96G9D9GG9DDG99DD41G6JGJ6Q9N9QGJDNGJ9ND416G9Q9GGJDJGQ9NDQ9JDN41GGJQJGQJNJQQJNNQJJNN41619B91G4D4GB98DB94D8"u8,
        19 => "41G1JBJ1Q4N4QBJ8NBJ4N841164G46B989BG4D8G498D41B6EGE6L9I9LGEDIGE9ID41L6OGO6V9S9VGODSGO9SD416B9L9BGEDEGL9IDL9EDI41GBJLJBQENEQLJINLJENI"u8,
        20 => "411G4Q4GBJ8JBQ4N8Q4J8N41BGEQEGLJIJLQENIQEJIN41LGOQOGVJSJVQONSQOJSN416L9V9LGODOGV9SDV9ODS41GLJVJLQONOQVJSNVJONS41227F72F7A7FF7AAF77AA"u8,
        21 => "4172CFC2K7F7KFCAFFC7FA41C2HFH2P7K7PFHAKFH7KA41H2MFM2U7P7UFMAPFM7PA41277K77FCACFK7FAK7CAF4177CKC7KCFCKKCFFKCCFF41C7HKH7PCKCPKHFKKHCKF"u8,
        22 => "41H7MKM7UCPCUKMFPKMCPF412C7P7CFHAHFP7KAP7HAK417CCPCCKHFHKPCKFPCHFK41CCHPHCPHKHPPHKKPHHKK41HCMPMCUHPHUPMKPPMHPK412H7U7HFMAMFU7PAU7MAP"u8,
        23 => "417HCUCHKMFMKUCPFUCMFP41CHHUHHPMKMPUHPKUHMKP41HHMUMHUMPMUUMPPUMMPP4183A9A3E5C5E9A7C9A5C741D3F9F3J5H5J9F7H9F5H741I3K9K3O5M5O9K7M9K5M7"u8,
        24 => "41385E589A7A9E5C7E5A7C4188AEA8EACAEEACCEAACC41D8FEF8JAHAJEFCHEFAHC41I8KEK8OAMAOEKCMEKAMC41N8PEP8TARATEPCREPARC413D5J5D9F7F9J5H7J5F7H"u8,
        25 => "418DAJADEFCFEJAHCJAFCH41DDFJFDJFHFJJFHHJFFHH41IDKJKDOFMFOJKHMJKFMH41NDPJPDTFRFTJPHRJPFRH413I5O5I9K7K9O5M7O5K7M418IAOAIEKCKEOAMCOAKCM"u8,
        26 => "41DIFOFIJKHKJOFMHOFKHM41IIKOKIOKMKOOKMMOKKMM41NIPOPITKRKTOPMROPKRM418NATANEPCPETARCTAPCR41DNFTFNJPHPJTFRHTFPHR41INKTKNOPMPOTKRMTKPMR22355BB5DB53B55BBD"u8,
        27 => "22B5DBJ5LBD3J5DBJD22J5LBR5TBL3R5LBRD223D5JBDDJ5BBD5JBL22BDDJJDLJDBJDDJJL22JDLJRDTJLBRDLJRL223L5RBLDR5JBL5RBT22BLDRJLLRDJJLDRJT22JLLRRLTRLJRLLRRT"u8,
        28 => "21044884C84488214084488C4488215498D4H894D82190D498DC94D821A4E8I4M8E4I821E0I4E8ICE4I821F4J8N4R8J4N821J0N4J8NCJ4N821K4O8S4W8O4S821O0S4O8SCO4S8"u8,
        29 => "21094D89CD498D2145894D8H498D21599DD9HD99DD2195D99DDH99DD21A9EDI9MDE9ID21E5I9EDIHE9ID21F9JDN9RDJ9ND21J5N9JDNHJ9ND21K9ODS9WDO9SD21O5S9ODSHO9SD"u8,
        30 => "210E4I8ECI4E8I214A8E4I8M4E8I215E9IDEHI9EDI219ADE9IDM9EDI21AEEIIEMIEEII21EAIEEIIMEEII21FEJINERIJENI21JANEJINMJENI21KEOISEWIOESI21OASEOISMOESI"u8,
        31 => "210J4N8JCN4J8N214F8J4N8R4J8N215J9NDJHN9JDN219FDJ9NDR9JDN21AJENIJMNEJIN21EFIJENIREJIN21FJJNNJRNJJNN21JFNJJNNRJJNN21KJONSJWNOJSN21OFSJONSROJSN"u8,
        32 => "210O4S8OCS4O8S214K8O4S8W4O8S215O9SDOHS9ODS219KDO9SDW9ODS21AOESIOMSEOIS21EKIOESIWEOIS21FOJSNORSJONS21JKNOJSNWJONS21KOOSSOWSOOSS21OKSOOSSWOOSS1100840488"u8,
        33 => "1180C8C0G811084G488G1188GC8CGG11G0K8K0O811O0W4O4W811G8OCGCOG11O8SGS8WG110G4O4G8O118GGK8KGO110O8S0S8W118OCWCOGW11GGOKGKOO11OGSOSGWO11GOKWKOOW11OOWSOSWW"u8,
        34 => "11008G80GG11G0W8G8WG110GGO0OGW11GGOWOGWW"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(line)),
    };
}

/// <summary>The two file formats.</summary>
internal static class SignatureFile
{
    /// <summary>MediaTimeUnit: units of time in a second.</summary>
    private static int Unit(VideoSignature s) => s.TimeBase.Num == 0 ? 0 : s.TimeBase.Den / s.TimeBase.Num;

    private struct BitSink(Stream s)
    {
        private ulong _bits;
        private int _count;

        public void Put(int n, ulong v)
        {
            for (int i = n - 1; i >= 0; i--)
            {
                _bits = _bits << 1 | v >> i & 1;
                if (++_count < 8) continue;
                s.WriteByte((byte)_bits);
                _count = 0;
            }
        }

        public void Flush() { while (_count != 0) Put(1, 0); }
    }

    /// <summary>The binary form with frames that are not compressed.</summary>
    public static void WriteBinary(VideoSignature v, Stream file)
    {
        using var buffer = new BufferedStream(file, 1 << 16);
        var s = new BitSink(buffer);
        void Time(ref BitSink o, long t) => o.Put(32, (uint)t);
        s.Put(32, 1); // regions
        s.Put(1, 1); // a region of the picture follows: its corners
        s.Put(16, 0);
        s.Put(16, 0);
        s.Put(16, (ulong)(v.Width - 1) & 0xffff);
        s.Put(16, (ulong)(v.Height - 1) & 0xffff);
        s.Put(32, 0); // first frame
        s.Put(32, (ulong)v.Count);
        s.Put(16, (ulong)Unit(v) & 0xffff);
        s.Put(1, 1); // times follow
        Time(ref s, 0);
        Time(ref s, v.Times[^1]);
        s.Put(32, (ulong)v.Segments);
        Span<ulong> bag = stackalloc ulong[20];
        for (int i = 0; i < v.Segments; i++)
        {
            int a = i * VideoSignature.SegmentStep, b = v.SegmentEnd(i);
            s.Put(32, (ulong)a);
            s.Put(32, (ulong)b);
            s.Put(1, 1);
            Time(ref s, v.Times[a]);
            Time(ref s, v.Times[b]);
            v.Bag(i, bag);
            for (int k = 0; k < VideoSignature.Words; k++)
                for (int w = 0; w < VideoSignature.WordValues; w++) s.Put(1, bag[k * 4 + (w >> 6)] >> (w & 63));
        }
        s.Put(1, 0); // not compressed
        for (int i = 0; i < v.Count; i++)
        {
            s.Put(1, 1);
            Time(ref s, v.Times[i]);
            s.Put(8, v.Confidence[i]);
            for (int k = 0; k < VideoSignature.Words; k++) s.Put(8, v.WordList[i * VideoSignature.Words + k]);
            for (int e = 0; e < VideoSignature.Elements;)
            {
                int d = 0;
                for (int k = 0; k < 5; k++) d = d * 3 + v.Element(i, e++);
                s.Put(8, (ulong)d);
            }
        }
        s.Flush();
    }

    public static void WriteXml(VideoSignature v, Stream file)
    {
        using var o = new StreamWriter(file, new UTF8Encoding(false), 1 << 16) { NewLine = "\n" };
        void Tag(int indent, string name, long value) => o.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{new string(' ', indent)}<{name}>{value}</{name}>"));
        void Times(int indent, string what, long a, long b)
        {
            string pad = new(' ', indent);
            o.WriteLine($"{pad}<MediaTimeOf{what}>");
            Tag(indent + 2, "StartMediaTimeOf" + what, a);
            Tag(indent + 2, "EndMediaTimeOf" + what, b);
            o.WriteLine($"{pad}</MediaTimeOf{what}>");
        }
        void Number(int value, bool last) { o.Write(value); o.Write(last ? " " : "  "); }

        o.WriteLine("<?xml version='1.0' encoding='ASCII' ?>");
        o.WriteLine("<Mpeg7 xmlns=\"urn:mpeg:mpeg7:schema:2001\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" " +
            "xsi:schemaLocation=\"urn:mpeg:mpeg7:schema:2001 schema/Mpeg7-2001.xsd\">");
        o.WriteLine("  <DescriptionUnit xsi:type=\"DescriptorCollectionType\">\n    <Descriptor xsi:type=\"VideoSignatureType\">\n      <VideoSignatureRegion>");
        o.WriteLine("        <VideoSignatureSpatialRegion>\n          <Pixel>0 0 </Pixel>");
        o.WriteLine($"          <Pixel>{v.Width - 1} {v.Height - 1} </Pixel>\n        </VideoSignatureSpatialRegion>");
        Tag(8, "StartFrameOfSpatialRegion", 0);
        Tag(8, "MediaTimeUnit", Unit(v));
        Times(8, "SpatialRegion", 0, v.Times[^1]);
        Span<ulong> bag = stackalloc ulong[20];
        for (int i = 0; i < v.Segments; i++)
        {
            int a = i * VideoSignature.SegmentStep, b = v.SegmentEnd(i);
            o.WriteLine("        <VSVideoSegment>");
            Tag(10, "StartFrameOfSegment", a);
            Tag(10, "EndFrameOfSegment", b);
            Times(10, "Segment", v.Times[a], v.Times[b]);
            v.Bag(i, bag);
            for (int k = 0; k < VideoSignature.Words; k++)
            {
                o.Write("          <BagOfWords>");
                for (int w = 0; w < VideoSignature.WordValues; w++) Number((int)(bag[k * 4 + (w >> 6)] >> (w & 63) & 1), w == VideoSignature.WordValues - 1);
                o.WriteLine("</BagOfWords>");
            }
            o.WriteLine("        </VSVideoSegment>");
        }
        for (int i = 0; i < v.Count; i++)
        {
            o.WriteLine("        <VideoFrame>");
            Tag(10, "MediaTimeOfFrame", v.Times[i]);
            Tag(10, "FrameConfidence", v.Confidence[i]);
            o.Write("          <Word>");
            for (int k = 0; k < VideoSignature.Words; k++) Number(v.WordList[i * VideoSignature.Words + k], k == VideoSignature.Words - 1);
            o.Write("</Word>\n          <FrameSignature>");
            for (int e = 0; e < VideoSignature.Elements; e++) Number(v.Element(i, e), e == VideoSignature.Elements - 1);
            o.WriteLine("</FrameSignature>\n        </VideoFrame>");
        }
        o.WriteLine("      </VideoSignatureRegion>\n    </Descriptor>\n  </DescriptionUnit>\n</Mpeg7>");
    }
}
