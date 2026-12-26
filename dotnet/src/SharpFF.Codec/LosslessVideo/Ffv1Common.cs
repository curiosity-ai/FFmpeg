// Port of libavcodec/ffv1.{c,h}, ffv1_parse.c and ffv1_template.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>The five concatenated 256-entry quantisation tables of one context model.</summary>
[InlineArray(5 * 256)]
internal struct QuantTables { private short _e0; }

internal sealed class QuantTableSet
{
    public QuantTables Q;
    public int ContextCount;
    /// <summary>quant_table[3][127] || quant_table[4][127]: whether TT and LL are used.</summary>
    public bool FiveInputs => Q[3 * 256 + 127] != 0 || Q[4 * 256 + 127] != 0;
}

internal struct VlcState
{
    public uint ErrorSum;
    public short Drift;
    public sbyte Bias;
    public byte Count;

    /// <summary>update_vlc_state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(int v)
    {
        // The signs are close to random: the JIT does not use conditional moves in loops, so everything is done with masks.
        int drift = Drift + v, count = Count, sign = v >> 31;
        uint sum = ErrorSum + (uint)((v ^ sign) - sign);
        if (count == 128)
        {
            count >>= 1;
            drift >>= 1;
            sum >>= 1;
        }
        ErrorSum = sum;
        count++;
        int low = drift + count - 1 >> 31, high = -drift >> 31; // drift <= -count, drift > 0
        int bias = Bias + low - high, up = drift + 2 * count - 1, down = drift - count;
        if ((sbyte)bias != bias) bias = Math.Clamp(bias, -128, 127);
        Bias = (sbyte)bias;
        Drift = (short)((up & ~(up >> 31)) + 1 - count & low | down & down >> 31 & high | drift & ~(low | high));
        Count = (byte)count;
    }

    /// <summary>The Golomb parameter: smallest k with count &lt;&lt; k &gt;= error_sum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GolombK()
    {
        uint n = Count, e = ErrorSum;
        if (n >= e) return 0;
        int k = BitOperations.Log2(e) - BitOperations.Log2(n | 1);
        return k + (int)(((ulong)n << k) - e >> 63);
    }
}

internal sealed class PlaneContext
{
    public int QuantTableIndex, ContextCount;
    public byte[]? State;       // ContextCount * 32
    public VlcState[]? Vlc;

    /// <summary>Forgets the state but keeps the arrays for reuse.</summary>
    public void Invalidate() => (_stateValid, _vlcValid, ContextCount) = (false, false, 0);
    private bool _stateValid, _vlcValid;
    public void InvalidateState() => _stateValid = _vlcValid = false;

    public void Ensure(bool rice)
    {
        if (!rice)
        {
            if (_stateValid) return;
            int n = ContextCount * Ffv1Context.ContextSize;
            if (State is null || State.Length < n) State = new byte[n];
            else State.AsSpan(0, n).Clear();
            _stateValid = true;
        }
        else if (!_vlcValid)
        {
            if (Vlc is null || Vlc.Length < ContextCount) Vlc = new VlcState[ContextCount];
            Vlc.AsSpan(0, ContextCount).Fill(new() { ErrorSum = 4, Count = 1 });
            _vlcValid = true;
        }
    }
}

/// <summary>State shared by decoder and encoder slices.</summary>
internal class Ffv1Slice
{
    public int[] Samples = [];          // 4 planes x 3 rows x (width + 6)
    public int Width, Height, X, Y, Sx, Sy;
    public int RunIndex, CodingMode, RctBy, RctRy, Remap;
    public readonly PlaneContext[] Planes = [new(), new(), new(), new()];
    public readonly int[] RemapCount = new int[4];
    public readonly int[]?[] FltMap = new int[]?[4];
}

/// <summary>FFV1Context: the global parameters.</summary>
internal class Ffv1Context
{
    public const int ContextSize = 32, MaxSlices = 1024, MaxQuantTables = 8;
    public const int AcGolombRice = 0, AcRangeDefaultTab = 1, AcRangeCustomTab = 2;

    public int Version, MicroVersion, CombinedVersion, Width, Height;
    public bool ChromaPlanes, Transparency, KeyFrame, Bayer, Use32Bit, Flt, PackedAtLsb, Intra;
    public int ChromaHShift, ChromaVShift, PlaneCount, Ac, Colorspace, BitsPerRawSample, Ec, QuantTableCount;
    public int SliceCount, MaxSliceCount, NumHSlices = 1, NumVSlices = 1;
    public uint CrcRef;
    public PixelFormat PixFmt = PixelFormat.None;
    public readonly byte[] StateTransition = new byte[256];
    public readonly QuantTableSet[] Quant = new QuantTableSet[MaxQuantTables];
    public readonly byte[]?[] InitialStates = new byte[]?[MaxQuantTables];
    public RacTables Tables = RacTables.Default;

    public void AllocInitialStates()
    {
        for (int i = 0; i < QuantTableCount; i++)
        {
            InitialStates[i] = new byte[Quant[i].ContextCount * ContextSize];
            InitialStates[i].AsSpan().Fill(128);
        }
    }

    /// <summary>ff_slice_coord.</summary>
    public int SliceCoord(int width, int sx, int slices, int chromaShift)
    {
        int mpw = 1 << chromaShift;
        if (Bayer) mpw = Math.Max(mpw, 2);
        int awidth = MathUtil.Align(width, mpw);
        if (CombinedVersion <= 0x40002) return width * sx / slices;
        sx = (int)((2L * awidth * sx + slices * mpw) / (2 * slices * mpw) * mpw);
        return sx == awidth ? width : sx;
    }

    /// <summary>ff_ffv1_init_slice_contexts for one slice.</summary>
    public void InitSlice(Ffv1Slice s, int i)
    {
        int sx = i % NumHSlices, sy = i / NumHSlices;
        s.X = SliceCoord(Width, sx, NumHSlices, ChromaHShift);
        s.Y = SliceCoord(Height, sy, NumVSlices, ChromaVShift);
        s.Width = SliceCoord(Width, sx + 1, NumHSlices, ChromaHShift) - s.X;
        s.Height = SliceCoord(Height, sy + 1, NumVSlices, ChromaVShift) - s.Y;
        (s.Sx, s.Sy) = (sx, sy);
        s.Samples = new int[(Width + 6) * 3 * 4];
    }

    /// <summary>ff_ffv1_clear_slice_state.</summary>
    public void ClearSliceState(Ffv1Slice s)
    {
        for (int i = 0; i < PlaneCount; i++)
        {
            var p = s.Planes[i];
            if (Ac != AcGolombRice)
            {
                var dst = p.State.AsSpan(0, p.ContextCount * ContextSize);
                if (InitialStates[p.QuantTableIndex] is { } init) init.AsSpan(0, dst.Length).CopyTo(dst);
                else dst.Fill(128);
            }
            else p.Vlc.AsSpan(0, p.ContextCount).Fill(new() { ErrorSum = 4, Count = 1 });
        }
    }

    private static int CeilLog2(int x) => x <= 1 ? 0 : MathUtil.Log2((uint)(x - 1)) + 1;

    /// <summary>ff_ffv1_compute_bits_per_plane.</summary>
    public void ComputeBitsPerPlane(Ffv1Slice s, Span<int> bits, out int offset, Span<int> mask)
    {
        var rc = s.RemapCount;
        if (s.Remap == 0) rc.AsSpan().Fill(1 << (BitsPerRawSample > 0 ? BitsPerRawSample : 8));
        int n = 3 + (Transparency ? 1 : 0) + (Bayer ? 1 : 0);
        for (int p = 0; p < Math.Min(n, 4); p++)
        {
            bits[p] = CeilLog2(rc[p]);
            mask[p] = (1 << bits[p]) - 1;
        }
        offset = 0;
        if (s.CodingMode != 0) return;
        offset = rc[0];
        bits[0] = CeilLog2(Math.Max(rc[0], Math.Max(rc[1], rc[2])));
        bits[1] = CeilLog2(rc[0] + rc[1]);
        bits[2] = CeilLog2(rc[0] + rc[2]);
        if (Bayer) bits[3] = CeilLog2(rc[0] + rc[3]);
        if (CombinedVersion < 0x40008)
        {
            bits[0]++;
            if (Transparency) bits[3]++;
        }
    }

    public static int PlaneCeilLog2(int x) => CeilLog2(x);

    // ------------------------------------------------------------------ header parsing (ffv1_parse.c)

    private static int ReadQuantTable(ref RacDecoder c, ReadOnlySpan<byte> buf, RacTables t, Span<short> q, int scale)
    {
        Span<byte> state = stackalloc byte[ContextSize];
        state.Fill(128);
        int i = 0, v = 0;
        for (; i < 128; v++)
        {
            uint len = (uint)c.GetSymbol(state, buf, t) + 1;
            if (len > 128 - i || len == 0) return -1;
            while (len-- > 0) q[i++] = (short)(scale * v);
        }
        for (i = 1; i < 128; i++) q[256 - i] = (short)-q[i];
        q[128] = (short)-q[127];
        return 2 * v - 1;
    }

    /// <summary>ff_ffv1_read_quant_tables; throws on invalid tables.</summary>
    public static QuantTableSet ReadQuantTables(ref RacDecoder c, ReadOnlySpan<byte> buf, RacTables t)
    {
        var set = new QuantTableSet();
        Span<short> q = set.Q;
        int count = 1;
        for (int i = 0; i < 5; i++)
        {
            int r = ReadQuantTable(ref c, buf, t, q.Slice(i * 256, 256), count);
            count *= Math.Max(r, 0);
            if (r < 0 || (uint)count > 32768) throw SharpFFException.InvalidData("read_quant_table error");
        }
        set.ContextCount = (count + 1) / 2;
        return set;
    }

    private void SetStateTransition(ref RacDecoder c, ReadOnlySpan<byte> buf, RacTables t, Span<byte> state, bool check)
    {
        bool custom = Ac == AcRangeCustomTab;
        for (int i = 1; i < 256; i++)
        {
            int st = (custom ? c.GetSymbol(state, true, buf, t) : 0) + RacTables.Default.One(i);
            if (custom && check && st is < 1 or > 255) throw SharpFFException.InvalidData($"invalid state transition {st}");
            StateTransition[i] = (byte)st;
        }
        Tables = custom ? RacTables.FromStateTransition(StateTransition) : RacTables.Default;
    }

    /// <summary>ff_ffv1_read_extra_header.</summary>
    public void ReadExtraHeader(ReadOnlySpan<byte> ed)
    {
        var t = RacTables.Default;
        var c = new RacDecoder();
        c.Init(ed);
        Span<byte> state = stackalloc byte[ContextSize];
        state.Fill(128);
        Version = c.GetSymbol(state, ed, t);
        if (Version < 2) throw SharpFFException.InvalidData("Invalid version in global header");
        if (Version > 4) throw SharpFFException.NotSupported($"unsupported version {Version}");
        CombinedVersion = Version << 16;
        if (Version > 2)
        {
            c.End -= 4;
            MicroVersion = c.GetSymbol(state, ed, t);
            if (MicroVersion is < 0 or > 65535) throw SharpFFException.InvalidData("invalid micro version");
            CombinedVersion += MicroVersion;
        }
        Ac = c.GetSymbol(state, ed, t);
        SetStateTransition(ref c, ed, t, state, false);
        Colorspace = c.GetSymbol(state, ed, t);
        BitsPerRawSample = c.GetSymbol(state, ed, t);
        ChromaPlanes = c.GetBit(ref state[0], ed, t);
        ChromaHShift = c.GetSymbol(state, ed, t);
        ChromaVShift = c.GetSymbol(state, ed, t);
        Transparency = c.GetBit(ref state[0], ed, t);
        Bayer = Colorspace == 2;
        if (Bayer && c.GetSymbol(state, ed, t) != 0) throw SharpFFException.NotSupported("Unsupported bayer order");
        PlaneCount = 1 + (ChromaPlanes || Version < 4 ? 1 : 0) + (Transparency ? 1 : 0) + (Bayer ? 1 : 0);
        NumHSlices = 1 + c.GetSymbol(state, ed, t);
        NumVSlices = 1 + c.GetSymbol(state, ed, t);
        if ((uint)ChromaHShift > 4 || (uint)ChromaVShift > 4) throw SharpFFException.InvalidData($"chroma shift parameters {ChromaHShift} {ChromaVShift} are invalid");
        if ((uint)NumHSlices > (uint)Width || NumHSlices == 0 || (uint)NumVSlices > (uint)Height || NumVSlices == 0) throw SharpFFException.InvalidData("slice count invalid");
        if (NumHSlices > MaxSlices / NumVSlices) throw SharpFFException.NotSupported("slice count unsupported");
        if (PlaneCount > 4) throw SharpFFException.InvalidData("too many planes");

        QuantTableCount = c.GetSymbol(state, ed, t);
        if ((uint)QuantTableCount > MaxQuantTables || QuantTableCount == 0)
        {
            int n = QuantTableCount;
            QuantTableCount = 0;
            throw SharpFFException.InvalidData($"quant table count {n} is invalid");
        }
        for (int i = 0; i < QuantTableCount; i++) Quant[i] = ReadQuantTables(ref c, ed, t);
        AllocInitialStates();
        Span<byte> state2 = stackalloc byte[32 * ContextSize];
        state2.Fill(128);
        for (int i = 0; i < QuantTableCount; i++)
        {
            if (!c.GetBit(ref state[0], ed, t)) continue;
            var s = InitialStates[i].AsSpan();
            for (int j = 0; j < s.Length; j++)
            {
                int pred = j >= ContextSize ? s[j - ContextSize] : 128;
                s[j] = (byte)(pred + c.GetSymbol(state2.Slice(j % ContextSize * ContextSize, ContextSize), true, ed, t));
            }
        }
        if (Version <= 2) return;
        Ec = c.GetSymbol(state, ed, t);
        if (Ec >= 2) CrcRef = 0x7a8c4079;
        if (CombinedVersion >= 0x30003) Intra = c.GetSymbol(state, ed, t) != 0;
        if (CombinedVersion >= 0x40004) Flt = c.GetSymbol(state, ed, t) != 0;
        if (ed.Length < 4 || Crc.Crc32Ieee.Update(CrcRef, ed) != CrcRef) throw SharpFFException.InvalidData("extradata CRC mismatch");
    }

    /// <summary>ff_ffv1_parse_header.</summary>
    public void ParseHeader(ref RacDecoder c, ReadOnlySpan<byte> buf, Span<byte> state)
    {
        var t = RacTables.Default;
        if (Version < 2)
        {
            uint v = (uint)c.GetSymbol(state, buf, t);
            if (v >= 2) throw SharpFFException.InvalidData($"invalid version {v} in ver01 header");
            Version = (int)v;
            Ac = c.GetSymbol(state, buf, t);
            SetStateTransition(ref c, buf, t, state, true);
            int colorspace = c.GetSymbol(state, buf, t);
            int bits = Version > 0 ? c.GetSymbol(state, buf, t) : BitsPerRawSample;
            bool chroma = c.GetBit(ref state[0], buf, t);
            int hs = c.GetSymbol(state, buf, t), vs = c.GetSymbol(state, buf, t);
            bool alpha = c.GetBit(ref state[0], buf, t);
            if (PlaneCount != 0 && (colorspace != Colorspace || bits != BitsPerRawSample || chroma != ChromaPlanes ||
                hs != ChromaHShift || vs != ChromaVShift || alpha != Transparency))
                throw SharpFFException.InvalidData("Invalid change of global parameters");
            if ((uint)hs > 4 || (uint)vs > 4) throw SharpFFException.InvalidData($"chroma shift parameters {hs} {vs} are invalid");
            (Colorspace, BitsPerRawSample, ChromaPlanes, ChromaHShift, ChromaVShift, Transparency) = (colorspace, bits, chroma, hs, vs, alpha);
            PlaneCount = 2 + (alpha ? 1 : 0);
        }
        SelectPixelFormat();
    }

    private void SelectPixelFormat()
    {
        int b = BitsPerRawSample;
        string? name = null;
        if (Colorspace == 0)
        {
            if (!ChromaPlanes && !Transparency)
            {
                PackedAtLsb = b is 9 or 10 or 12 or 14 or 16;
                name = b <= 8 ? "gray" : b == 16 && Flt ? "grayf16" : PackedAtLsb ? $"gray{b}" : b < 16 ? "gray16" : null;
            }
            else if (!ChromaPlanes) name = b <= 8 && !Flt ? "ya8" : b == 16 && Flt ? "yaf16" : null;
            else
            {
                string? sub = (ChromaHShift, ChromaVShift) switch
                {
                    (0, 0) => "444", (0, 1) => "440", (1, 0) => "422", (1, 1) => "420", (2, 0) => "411", (2, 2) => "410", _ => null,
                };
                bool ok = sub is not null && (b <= 8
                    ? !Transparency || sub is "444" or "422" or "420"
                    : (sub is "444" or "422" || sub == "420" && !(b == 12 && Transparency) || sub == "440" && b is 10 or 12 && !Transparency) &&
                      (b is 9 or 10 or 12 or 16 || b == 14 && !Transparency));
                PackedAtLsb |= b > 8 && b is 9 or 10 or 12 or 14 or 16;
                if (ok) name = $"yuv{(Transparency ? "a" : "")}{sub}p{(b > 8 ? b.ToString() : "")}";
            }
        }
        else if (Colorspace == 1)
        {
            if (ChromaHShift != 0 || ChromaVShift != 0) throw SharpFFException.NotSupported("chroma subsampling not supported in this colorspace");
            string a = Transparency ? "a" : "";
            name = b switch
            {
                <= 8 => Transparency ? "bgra" : "bgr0",
                9 when !Transparency => "gbrp9",
                10 or 12 or 14 => $"gbr{a}p{b}",
                16 => Flt ? $"gbr{a}pf16" : $"gbr{a}p16",
                32 when Flt => $"gbr{a}pf32",
                _ => null,
            };
            Use32Bit |= b is 16 or 32;
        }
        else if (Colorspace == 2)
        {
            if (b == 16) (name, Use32Bit) = ("bayer_rggb16", true);
        }
        else throw SharpFFException.NotSupported("colorspace not supported");
        if (name is not null) PixFmt = PixelFormats.FromName(name);
        if (PixFmt == PixelFormat.None) throw SharpFFException.NotSupported("format not supported");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Median(int l, int t, int lt) => MathUtil.MidPred(l, l + t - lt, t);

    /// <summary>The same without branches.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MedianMasked(int l, int t, int lt)
    {
        long d = (long)t - l, m = d & d >> 63, c = l + t - lt;
        long min = l + m, max = t - m;
        d = c - max;
        c = max + (d & d >> 63);
        d = c - min;
        return (int)(c - (d & d >> 63));
    }

    internal static ReadOnlySpan<byte> Log2Run =>
    [
        0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7,
        8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24,
    ];
}

internal interface IFlag { static abstract bool Value { get; } }
internal readonly struct True : IFlag { public static bool Value => true; }
internal readonly struct False : IFlag { public static bool Value => false; }
