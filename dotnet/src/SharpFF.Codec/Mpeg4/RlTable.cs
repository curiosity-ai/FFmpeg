// Port of libavcodec/rl.c and of the VLC initialisation of libavcodec/ituh263dec.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Mpeg4;

/// <summary>
/// Run-level code table. Symbols of the VLCs are level &lt;&lt; 8 | run, where run is one more than the zero run plus 192 for the last
/// coefficient; the escape code is run 66 with level 0 and invalid codes read as -1.
/// </summary>
internal sealed class RlTable
{
    public const int Escape = 66;
    private readonly ushort[] _vlc;
    private readonly sbyte[] _run, _level;
    private readonly int _last, _n;
    private readonly Vlc?[] _scaled = new Vlc?[32];
    /// <summary>Codes with plain levels.</summary>
    public readonly Vlc Plain;
    /// <summary>[last * 256 + run] and [last * 256 + level].</summary>
    public readonly byte[] MaxLevel = new byte[512], MaxRun = new byte[512];

    public RlTable(ReadOnlySpan<ushort> vlc, ReadOnlySpan<sbyte> run, ReadOnlySpan<sbyte> level, int last)
    {
        (_vlc, _run, _level, _last, _n) = (vlc.ToArray(), run.ToArray(), level.ToArray(), last, vlc.Length / 2 - 1);
        for (int i = 0; i < _n; i++)
        {
            int o = i >= last ? 256 : 0, r = _run[i], l = _level[i];
            MaxLevel[o + r] = Math.Max(MaxLevel[o + r], (byte)l);
            MaxRun[o + l] = Math.Max(MaxRun[o + l], (byte)r);
        }
        Plain = Build(1, 0);
    }

    /// <summary>Codes with levels already multiplied by 2 * q and with (q - 1) | 1 added.</summary>
    public Vlc Scaled(int q) => _scaled[q] ??= Build(q * 2, (q - 1) | 1);

    private Vlc Build(int mul, int add)
    {
        var len = new byte[_n + 1];
        var code = new uint[_n + 1];
        var sym = new int[_n + 1];
        for (int i = 0; i <= _n; i++)
        {
            (code[i], len[i]) = (_vlc[2 * i], (byte)_vlc[2 * i + 1]);
            sym[i] = i == _n ? Escape : (_level[i] * mul + add) << 8 | (_run[i] + 1 + (i >= _last ? 192 : 0));
        }
        return Vlc.Create(9, len, code, sym);
    }

    public static readonly RlTable H263Inter = new(Mpeg4Tables.InterVlc, Mpeg4Tables.InterRun, Mpeg4Tables.InterLevel, 58);
    public static readonly RlTable Aic = new(Mpeg4Tables.AicVlc, Mpeg4Tables.AicRun, Mpeg4Tables.AicLevel, 58);
    public static readonly RlTable Mpeg4Intra = new(Mpeg4Tables.Mpeg4IntraVlc, Mpeg4Tables.Mpeg4IntraRun, Mpeg4Tables.Mpeg4IntraLevel, 67);
}

/// <summary>Macroblock level codes shared by H.263 and MPEG-4.</summary>
internal static class H263Vlc
{
    public static Vlc Pairs(int bits, ReadOnlySpan<byte> codeLen, ReadOnlySpan<int> symbols = default)
    {
        int n = codeLen.Length / 2;
        var len = new byte[n];
        var code = new uint[n];
        for (int i = 0; i < n; i++) (code[i], len[i]) = (codeLen[2 * i], codeLen[2 * i + 1]);
        return Vlc.Create(bits, len, code, symbols);
    }

    private static Vlc Split(int bits, ReadOnlySpan<byte> codes, ReadOnlySpan<byte> lens)
    {
        var code = new uint[codes.Length];
        for (int i = 0; i < code.Length; i++) code[i] = codes[i];
        return Vlc.Create(bits, lens, code);
    }

    public static readonly Vlc IntraMcbpc = Split(6, Mpeg4Tables.IntraMcbpcCode, Mpeg4Tables.IntraMcbpcBits);
    public static readonly Vlc InterMcbpc = Split(7, Mpeg4Tables.InterMcbpcCode, Mpeg4Tables.InterMcbpcBits);
    public static readonly Vlc Cbpy = Pairs(6, Mpeg4Tables.CbpyTab);
    public static readonly Vlc Mv = Pairs(9, Mpeg4Tables.MvTab);
    public static readonly Vlc CbpcB = Pairs(3, Mpeg4Tables.CbpcBTab);
}
