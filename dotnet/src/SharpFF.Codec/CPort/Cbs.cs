// Port of libavcodec/{cbs,cbs_h2645,cbs_bsf,h2645_parse}.c and their headers (LGPL-2.1-or-later).
// The syntax of the codecs is translated by tools/c2cs into the class Cbs.
#pragma warning disable CS8618, CS8981, IDE1006
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal delegate int CbsSplit(CodedBitstreamContext ctx, CodedBitstreamFragment frag, int header);
internal delegate int CbsUnit(CodedBitstreamContext ctx, CodedBitstreamUnit unit);
internal delegate int CbsWrite(CodedBitstreamContext ctx, CodedBitstreamUnit unit, PutBitContext pbc);
internal delegate int CbsDiscard(CodedBitstreamContext ctx, CodedBitstreamUnit unit, int skip);
internal delegate int CbsAssemble(CodedBitstreamContext ctx, CodedBitstreamFragment frag);
internal delegate void CbsVoid(CodedBitstreamContext ctx);

internal sealed class CodedBitstreamUnit : ICStruct<CodedBitstreamUnit>
{
    public uint type;
    public PU8 data;
    public ulong data_size, data_bit_padding;
    public AVBufferRef data_ref;
    public object content, content_ref;
    /// <summary>Where the content goes when the fragment is reset, and the owner of the pool.</summary>
    internal Stack<object>? Pool;
    internal CodedBitstreamContext? Owner;
    /// <summary>data_ref was made for this unit.</summary>
    internal bool OwnRef;
    public void Clear() => (type, data, data_size, data_bit_padding, data_ref, content, content_ref, Pool, Owner, OwnRef) = (0, default, 0, 0, null!, null!, null!, null, null, false);
    public void CopyFrom(CodedBitstreamUnit o) => (type, data, data_size, data_bit_padding, data_ref, content, content_ref) = (o.type, o.data, o.data_size, o.data_bit_padding, o.data_ref, o.content, o.content_ref);
}

internal sealed class CodedBitstreamFragment : ICStruct<CodedBitstreamFragment>
{
    public PU8 data;
    public ulong data_size, data_bit_padding;
    public AVBufferRef data_ref;
    public int nb_units, nb_units_allocated;
    public SPtr<CodedBitstreamUnit> units;
    /// <summary>Pooled buffers that units and their content point into; released by ff_cbs_fragment_reset.</summary>
    internal readonly List<RefBuffer> Held = [];
    /// <summary>Buffers of NAL units without escapes that are in use.</summary>
    internal readonly List<AVBufferRef> Used = [];
    public void Clear() => CLibBsf.ff_cbs_fragment_free(this);
    public void CopyFrom(CodedBitstreamFragment o)
    {
        (data, data_size, data_bit_padding, data_ref, nb_units, nb_units_allocated, units) = (o.data, o.data_size, o.data_bit_padding, o.data_ref, o.nb_units, o.nb_units_allocated, o.units);
        Held.Clear(); Held.AddRange(o.Held);
        Used.Clear(); Used.AddRange(o.Used);
    }
}

internal sealed class CodedBitstreamUnitTypeDescriptor : ICStruct
{
    public int nb_unit_types;
    public PU32 unit_list = PU32.New(3);
    public uint range_start, range_end;
    public Func<object> content_size;
    public void Clear() { }
}

internal sealed class CodedBitstreamType
{
    public int codec_id;
    public Func<object> new_priv;
    public SPtr<CodedBitstreamUnitTypeDescriptor> unit_types;
    public CbsSplit split_fragment;
    public CbsUnit read_unit;
    public CbsWrite write_unit;
    public CbsDiscard discarded_unit;
    public CbsAssemble assemble_fragment;
    public CbsVoid flush, close;
    public AVOption[]? options;
}

internal sealed class CodedBitstreamContext
{
    public object log_ctx, priv_data;
    public CodedBitstreamType codec;
    public PU32 decompose_unit_types;
    public int nb_decompose_unit_types, trace_enable;
    /// <summary>Level and name for the lines of the trace.</summary>
    public LogLevel TraceLevel = LogLevel.Debug;
    internal string LogName = "";
    internal readonly GetBitContext Gb = new();
    internal readonly PutBitContext Pb = new(), Flush = new();
    internal PS32 Subs = PS32.New(8);
    /// <summary>Slices, and picture headers and adaptation parameter sets of VVC, that are free again.</summary>
    internal readonly Stack<object> Slices = [], Headers = [], Aps = [];
    /// <summary>The slice or header with the current VVC picture header, whose unit is gone.</summary>
    internal (ICStruct Content, Stack<object> Pool)? Retained;

    /// <summary>Where the content of a unit goes; null for contents that others keep (parameter sets).</summary>
    internal Stack<object>? PoolFor(uint type) => codec.codec_id switch
    {
        (int)CodecId.H264 => type is 1 or 5 ? Slices : null,
        (int)CodecId.Hevc => type < 32 ? Slices : null,
        (int)CodecId.Vvc => type <= 10 ? Slices : type is 17 or 18 ? Aps : type == 19 ? Headers : null,
        _ => null,
    };
    internal bool IsCurrentHeader(object content) => priv_data is Cbs.CodedBitstreamH266Context x && ReferenceEquals(x.ph_ref, content);
    public PU8 write_buffer;
}

internal sealed class H2645NAL : ICStruct<H2645NAL>
{
    public PU8 data, raw_data;
    public int size, size_bits, raw_size, type, ref_idc, temporal_id, nuh_layer_id;
    public GetBitContext gb = new();
    public void Clear() { (data, raw_data, size, size_bits, raw_size, type, ref_idc, temporal_id, nuh_layer_id) = (default, default, 0, 0, 0, 0, 0, 0, 0); gb.Clear(); }
    public void CopyFrom(H2645NAL o) { (data, raw_data, size, size_bits, raw_size, type, ref_idc, temporal_id, nuh_layer_id) = (o.data, o.raw_data, o.size, o.size_bits, o.raw_size, o.type, o.ref_idc, o.temporal_id, o.nuh_layer_id); gb.CopyFrom(o.gb); }
}
internal sealed class H2645RBSP { public PU8 rbsp_buffer; public AVBufferRef? rbsp_buffer_ref; public int rbsp_buffer_size; }
internal sealed class H2645Packet : ICStruct<H2645Packet>
{
    public SPtr<H2645NAL> nals;
    public H2645RBSP rbsp = new();
    public int nb_nals, nals_allocated;
    public void Clear() => (nals, rbsp, nb_nals, nals_allocated) = (default, new(), 0, 0);
    public void CopyFrom(H2645Packet o) => (nals, rbsp, nb_nals, nals_allocated) = (o.nals, o.rbsp, o.nb_nals, o.nals_allocated);
}

internal partial class Cbs
{
    internal static CodedBitstreamType? TypeOf(int id) => (CodecId)id switch
    {
        CodecId.H264 => ff_cbs_type_h264(), CodecId.Hevc => ff_cbs_type_h265(), CodecId.Vvc => ff_cbs_type_h266(), CodecId.Av1 => ff_cbs_type_av1(), CodecId.Vp8 => ff_cbs_type_vp8(), CodecId.Vp9 => ff_cbs_type_vp9(),
        CodecId.Mpeg2video => ff_cbs_type_mpeg2(), CodecId.Mjpeg => ff_cbs_type_jpeg(), CodecId.Apv => ff_cbs_type_apv(), CodecId.Lcevc => ff_cbs_type_lcevc(), _ => null,
    };
}

internal delegate int CbsBsfUpdate(AVBSFContext bsf, AVPacket pkt, CodedBitstreamFragment frag);
internal sealed class CBSBSFType { public int codec_id; public string fragment_name, unit_name; public CbsBsfUpdate update_fragment; }
internal sealed class CBSBSFContext : ICStruct<CBSBSFContext>
{
    public CBSBSFType type;
    public CodedBitstreamContext input, output;
    public CodedBitstreamFragment fragment = new();
    public void Clear() => (type, input, output, fragment) = (null!, null!, null!, new());
    public void CopyFrom(CBSBSFContext o) => (type, input, output, fragment) = (o.type, o.input, o.output, o.fragment);
}

internal abstract partial class CLibBsf
{
    private const int InvalidData = -1094995529, NoSpace = -28, NoSys = -38;
    private const int H264 = (int)CodecId.H264, Hevc = (int)CodecId.Hevc, Vvc = (int)CodecId.Vvc, LcevcId = (int)CodecId.Lcevc;

    // ---- cbs.c ----
    public static int ff_cbs_init(ref CodedBitstreamContext ctx, int codec_id, object? log)
    {
        if (Cbs.TypeOf(codec_id) is not { } t) return -22;
        ctx = new() { codec = t, log_ctx = log!, LogName = log is AVBSFContext b ? b.filter.name : "" };
        ctx.priv_data = t.new_priv?.Invoke()!;
        if (t.options is not null) AVOption.Apply(t.options, ctx.priv_data, new Dictionary<string, string>());
        return 0;
    }
    public static void ff_cbs_flush(CodedBitstreamContext c) => c.codec.flush?.Invoke(c);
    public static void ff_cbs_close(ref CodedBitstreamContext c)
    {
        if (c is null) return;
        c.codec.close?.Invoke(c);
        c = null!;
    }

    public static void ff_cbs_fragment_reset(CodedBitstreamFragment f)
    {
        CodedBitstreamContext? owner = null;
        (ICStruct, Stack<object>)? retained = null;
        for (int i = 0; i < f.nb_units; i++)
        {
            var u = f.units[i];
            if (u.Pool is { } pool && u.content is ICStruct c && ReferenceEquals(u.content, u.content_ref))
            {
                owner = u.Owner!;
                if (owner.IsCurrentHeader(c))
                {
                    retained = (c, pool);
                    u.Clear();
                    continue;
                }
                if ((c switch { Cbs.H264RawSlice h => h.data_ref, Cbs.H265RawSlice h => h.data_ref, Cbs.H266RawSlice h => h.data_ref, _ => null }) is { Ref: null } r && !ReferenceEquals(r, u.data_ref)) AVBufferRef.Free(r);
                c.Clear();
                pool.Push(c);
            }
            if (u.OwnRef && (u.content is null || u.Pool is not null)) AVBufferRef.Free(u.data_ref);
            u.Clear();
        }
        if (owner?.Retained is { } old && !owner.IsCurrentHeader(old.Content))
        {
            old.Content.Clear();
            old.Pool.Push(old.Content);
            owner.Retained = null;
        }
        if (retained is not null) owner!.Retained = retained;
        f.nb_units = 0;
        Drop(ref f.data_ref);
        (f.data, f.data_size, f.data_bit_padding) = (default, 0, 0);
        foreach (var b in f.Held) AVBufferRef.Release(b);
        f.Held.Clear();
        foreach (var b in f.Used) b.Users--;
        f.Used.Clear();
    }
    public static void ff_cbs_fragment_free(CodedBitstreamFragment f)
    {
        ff_cbs_fragment_reset(f);
        f.units = default;
        f.nb_units_allocated = 0;
    }
    private static void Drop(ref AVBufferRef r) => AVBufferRef.Drop(ref r);

    private static int ReadContent(CodedBitstreamContext c, CodedBitstreamFragment f)
    {
        for (int i = 0; i < f.nb_units; i++)
        {
            var u = f.units[i];
            if (!c.decompose_unit_types.IsNull && !c.decompose_unit_types.A.AsSpan().IsEmpty)
            {
                int j = 0;
                while (j < c.nb_decompose_unit_types && c.decompose_unit_types[j] != u.type) j++;
                if (j >= c.nb_decompose_unit_types) continue;
            }
            u.content = u.content_ref = null!;
            int err = c.codec.read_unit(c, u);
            if (err == NoSys) continue;
            if (err == -EAGAIN) u.content = u.content_ref = null!;
            else if (err < 0)
            {
                Log.Error($"{c.LogName}: Failed to read unit {i} (type {u.type}): {err}.");
                return err;
            }
        }
        return 0;
    }

    protected internal static int ReadData(CodedBitstreamContext c, CodedBitstreamFragment f, RefBuffer? buf, PU8 data, int size, int header)
    {
        if (buf is not null && data.O + size + 64 <= data.A.Length) (f.data_ref, f.data) = (AVBufferRef.Take(buf.AddRef(), data, (ulong)size), data);
        else
        {
            var b = AVBufferRef.Rent(size + 64);
            if (size > 0) data.Bytes(size).CopyTo(b.Array);
            b.Array.AsSpan(size, 64).Clear();
            (f.data_ref, f.data) = (AVBufferRef.Take(b, new(b.Array), (ulong)size), new(b.Array));
        }
        f.data_size = (ulong)size;
        int err = c.codec.split_fragment(c, f, header);
        return err < 0 ? err : ReadContent(c, f);
    }
    public static int ff_cbs_read_extradata(CodedBitstreamContext c, CodedBitstreamFragment f, AVCodecParameters par) => ReadData(c, f, null, par.extradata, par.extradata_size, 1);
    public static int ff_cbs_read_extradata_from_codec(CodedBitstreamContext c, CodedBitstreamFragment f, AVCodecContext a) => ReadData(c, f, null, a.extradata, a.extradata_size, 1);
    public static int ff_cbs_read_packet(CodedBitstreamContext c, CodedBitstreamFragment f, AVPacket p) => ReadData(c, f, p.buf?.Ref, p.data, p.size, 0);
    public static int ff_cbs_read_packet_side_data(CodedBitstreamContext c, CodedBitstreamFragment f, AVPacket p)
    {
        ulong size = 0;
        var d = av_packet_get_side_data(p, PacketSideDataType.NewExtradata, ref size);
        return ReadData(c, f, null, d, (int)size, 1);
    }
    public static int ff_cbs_read(CodedBitstreamContext c, CodedBitstreamFragment f, AVBufferRef buf, PU8 data, ulong size) => ReadData(c, f, buf?.Ref, data, (int)size, 0);

    /// <summary>The buffer of the whole fragment, with padding; goes to the packet by reference.</summary>
    public static AVBufferRef cbs_fragment_alloc(ulong size)
    {
        if (size > 1 << 30) throw SharpFFException.InvalidData("Coded fragment is too large");
        var b = AVBufferRef.Rent((int)size);
        return AVBufferRef.Take(b, new(b.Array), size);
    }

    private static int WriteUnit(CodedBitstreamContext c, CodedBitstreamFragment f, CodedBitstreamUnit u)
    {
        if (c.write_buffer.IsNull) c.write_buffer = PU8.New(1 << 20);
        var pbc = c.Pb;
        int ret;
        while (true)
        {
            init_put_bits(pbc, c.write_buffer, c.write_buffer.A.Length);
            ret = c.codec.write_unit(c, u, pbc);
            if (ret != NoSpace) break;
            if (c.write_buffer.A.Length >= int.MaxValue / 8) return -12;
            c.write_buffer = PU8.New(Math.Min(2 * c.write_buffer.A.Length, int.MaxValue / 8));
        }
        if (ret < 0) return ret;
        int bits = put_bits_count(pbc);
        u.data_bit_padding = (ulong)(-bits & 7);
        flush_put_bits(pbc);
        int size = put_bytes_output(pbc);
        var b = AVBufferRef.Rent(size + 64);
        f.Held.Add(b);
        c.write_buffer.Bytes(size).CopyTo(b.Array);
        b.Array.AsSpan(size, 64).Clear();
        if (u.OwnRef && u.Pool is not null) AVBufferRef.Free(u.data_ref);
        (u.data_ref, u.data, u.data_size) = (AVBufferRef.Take(null, new(b.Array), (ulong)size + 64), new(b.Array), (ulong)size);
        u.OwnRef = true;
        return 0;
    }
    public static int ff_cbs_write_fragment_data(CodedBitstreamContext c, CodedBitstreamFragment f)
    {
        for (int i = 0; i < f.nb_units; i++)
        {
            var u = f.units[i];
            if (u.content is null) continue;
            int err = WriteUnit(c, f, u);
            if (err >= 0) continue;
            Log.Error($"{c.LogName}: Failed to write unit {i} (type {u.type}).");
            return err;
        }
        // units that were not decomposed still point into the old data
        if (f.data_ref?.Ref is { } old) { f.Held.Add(old); f.data_ref.Ref = null; AVBufferRef.Free(f.data_ref); }
        f.data_ref = null!;
        f.data = default;
        return c.codec.assemble_fragment(c, f);
    }
    public static int ff_cbs_write_extradata(CodedBitstreamContext c, AVCodecParameters par, CodedBitstreamFragment f)
    {
        int err = ff_cbs_write_fragment_data(c, f);
        if (err < 0) return err;
        (par.extradata, par.extradata_size) = (default, 0);
        if (f.data_size == 0) return 0;
        par.extradata = PU8.Dup(f.data, (long)f.data_size);
        par.extradata_size = (int)f.data_size;
        return 0;
    }
    public static int ff_cbs_write_packet(CodedBitstreamContext c, AVPacket pkt, CodedBitstreamFragment f)
    {
        int err = ff_cbs_write_fragment_data(c, f);
        if (err < 0) return err;
        if (f.data_ref.Ref is not { } b) // the fragment is a unit without a change
        {
            Drop(ref pkt.buf);
            av_new_packet_copy(pkt, f.data, (int)f.data_size);
            return 0;
        }
        b.AddRef();
        Drop(ref pkt.buf);
        (pkt.buf, pkt.data, pkt.size) = (AVBufferRef.Take(b, f.data_ref.data, f.data_ref.size), f.data, (int)f.data_size);
        return 0;
    }

    // ---- trace ----
    public static void ff_cbs_trace_header(CodedBitstreamContext c, string name)
    {
        if (c.trace_enable != 0) Trace(c, name);
    }
    private static void Trace(CodedBitstreamContext c, string line) { if (Log.IsEnabled(c.TraceLevel)) Log.Write(c.TraceLevel, $"[{c.LogName} @ 0x0] {line}"); }

    public static PS32 cbs_subs(CodedBitstreamContext c, int n) => default;
    public static PS32 cbs_subs(CodedBitstreamContext c, int n, int a) { if (c.trace_enable != 0) (c.Subs[0], c.Subs[1]) = (n, a); return c.Subs; }
    public static PS32 cbs_subs(CodedBitstreamContext c, int n, int a, int b) { if (c.trace_enable != 0) (c.Subs[0], c.Subs[1], c.Subs[2]) = (n, a, b); return c.Subs; }
    public static PS32 cbs_subs(CodedBitstreamContext c, int n, int a, int b, int d) { if (c.trace_enable != 0) (c.Subs[0], c.Subs[1], c.Subs[2], c.Subs[3]) = (n, a, b, d); return c.Subs; }
    public static PS32 cbs_subs(CodedBitstreamContext c, int n, int a, int b, int d, int e) { if (c.trace_enable != 0) (c.Subs[0], c.Subs[1], c.Subs[2], c.Subs[3], c.Subs[4]) = (n, a, b, d, e); return c.Subs; }

    public static PS32 cbs_subs(CodedBitstreamContext c, int n, int a, int b, int d, int e, int f) { if (c.trace_enable != 0) (c.Subs[0], c.Subs[1], c.Subs[2], c.Subs[3], c.Subs[4], c.Subs[5]) = (n, a, b, d, e, f); return c.Subs; }

    /// <summary>ff_cbs_trace_read_log for the bits from start to the current position.</summary>
    public static void cbs_trace_read(CodedBitstreamContext c, GetBitContext gbc, int start, string name, PS32 subs, long value) => TraceRead(c, gbc, start, get_bits_count(gbc) - start, name, subs, value);
    public static void cbs_trace_read_value(CodedBitstreamContext c, GetBitContext gbc, int start, string name, PS32 subs, long value) => TraceRead(c, gbc, start, 0, name, subs, value);
    public static void cbs_trace_write(CodedBitstreamContext c, PutBitContext pbc, int start, string name, PS32 subs, long value)
    {
        if (!Log.IsEnabled(c.TraceLevel)) return;
        c.Flush.CopyFrom(pbc);
        flush_put_bits(c.Flush);
        int end = put_bits_count(pbc);
        init_get_bits(c.Gb, pbc.buf, end);
        TraceRead(c, c.Gb, start, end - start, name, subs, value);
    }
    public static void cbs_trace_write_value(CodedBitstreamContext c, PutBitContext pbc, int start, string name, PS32 subs, long value) => TraceRead(c, null, start, 0, name, subs, value);

    private static void TraceRead(CodedBitstreamContext c, GetBitContext? gbc, int start, int length, string str, PS32 subs, long value)
    {
        if (!Log.IsEnabled(c.TraceLevel)) return;
        Span<char> bits = stackalloc char[256];
        length = Math.Min(length, 255);
        for (int i = 0; i < length; i++) bits[i] = (gbc!.buffer[(start + i) >> 3] >> (7 - (start + i & 7)) & 1) != 0 ? '1' : '0';
        int n = 0, count = subs.IsNull ? 0 : subs[0];
        var name = new System.Text.StringBuilder();
        for (int i = 0; i < str.Length; i++)
        {
            if (str[i] != '[' || n >= count) { name.Append(str[i]); continue; }
            name.Append('[').Append(subs[++n]);
            while (++i < str.Length && str[i] != ']') { }
            name.Append(']');
        }
        int pad = name.Length + length > 60 ? length + 2 : 61 - name.Length;
        Trace(c, $"{start,-10}  {name}{bits[..length].ToString().PadLeft(pad)} = {value}");
    }

    private static int Ended(CodedBitstreamContext c, string name, string what = "value") { Log.Error($"{c.LogName}: Invalid {what} at {name}: bitstream ended."); return InvalidData; }
    private static int Range(CodedBitstreamContext c, string name, long v, long min, long max) { Log.Error($"{c.LogName}: {name} out of range: {v}, but must be in [{min},{max}]."); return InvalidData; }

    public static int ff_cbs_read_unsigned(CodedBitstreamContext c, GetBitContext g, int width, string name, PS32 subs, ref uint to, uint min, uint max)
    {
        int start = g.index;
        if (get_bits_left(g) < width) return Ended(c, name);
        uint v = get_bits_long(g, width);
        if (c.trace_enable != 0) cbs_trace_read(c, g, start, name, subs, v);
        if (v < min || v > max) return Range(c, name, v, min, max);
        to = v;
        return 0;
    }
    public static int ff_cbs_read_simple_unsigned(CodedBitstreamContext c, GetBitContext g, int width, string name, ref uint to)
    {
        int start = g.index;
        if (get_bits_left(g) < width) return Ended(c, name);
        to = get_bits_long(g, width);
        if (c.trace_enable != 0) cbs_trace_read(c, g, start, name, default, to);
        return 0;
    }
    public static int ff_cbs_write_unsigned(CodedBitstreamContext c, PutBitContext p, int width, string name, PS32 subs, uint v, uint min, uint max)
    {
        if (v < min || v > max) return Range(c, name, v, min, max);
        if (put_bits_left(p) < width) return NoSpace;
        int start = c.trace_enable != 0 ? put_bits_count(p) : 0;
        put_bits(p, width, v);
        if (c.trace_enable != 0) cbs_trace_write(c, p, start, name, subs, v);
        return 0;
    }
    public static int ff_cbs_write_simple_unsigned(CodedBitstreamContext c, PutBitContext p, int width, string name, uint v) =>
        ff_cbs_write_unsigned(c, p, width, name, default, v, 0, (uint)((1UL << width) - 1));
    public static int ff_cbs_read_signed(CodedBitstreamContext c, GetBitContext g, int width, string name, PS32 subs, ref int to, int min, int max)
    {
        int start = g.index;
        if (get_bits_left(g) < width) return Ended(c, name);
        int v = (int)(get_bits_long(g, width) << (32 - width)) >> (32 - width);
        if (c.trace_enable != 0) cbs_trace_read(c, g, start, name, subs, v);
        if (v < min || v > max) return Range(c, name, v, min, max);
        to = v;
        return 0;
    }
    public static int ff_cbs_write_signed(CodedBitstreamContext c, PutBitContext p, int width, string name, PS32 subs, int v, int min, int max)
    {
        if (v < min || v > max) return Range(c, name, v, min, max);
        if (put_bits_left(p) < width) return NoSpace;
        int start = c.trace_enable != 0 ? put_bits_count(p) : 0;
        put_bits(p, width, (uint)v & (uint)((1UL << width) - 1));
        if (c.trace_enable != 0) cbs_trace_write(c, p, start, name, subs, v);
        return 0;
    }

    // ---- units ----
    private static void Insert(CodedBitstreamFragment f, int position)
    {
        if (f.nb_units >= f.nb_units_allocated)
        {
            f.nb_units_allocated = 2 * f.nb_units_allocated + 1;
            f.units = SPtr<CodedBitstreamUnit>.Realloc(f.units, f.nb_units_allocated);
        }
        var u = f.units[f.nb_units];
        for (int i = f.nb_units; i > position; i--) f.units[i] = f.units[i - 1];
        u.Clear();
        f.units[position] = u;
        f.nb_units++;
    }
    public static int ff_cbs_insert_unit_content(CodedBitstreamFragment f, int position, uint type, object? content, object? content_ref)
    {
        if (position == -1) position = f.nb_units;
        Insert(f, position);
        var u = f.units[position];
        (u.type, u.content, u.content_ref) = (type, content!, content_ref!);
        return 0;
    }
    public static int ff_cbs_append_unit_data(CodedBitstreamFragment f, uint type, PU8 data, ulong size, AVBufferRef buf)
    {
        Insert(f, f.nb_units);
        var u = f.units[f.nb_units - 1];
        (u.type, u.data, u.data_size, u.data_ref) = (type, data, size, AVBufferRef.Take(null, data, size));
        u.OwnRef = true;
        return 0;
    }
    public static void ff_cbs_delete_unit(CodedBitstreamFragment f, int position)
    {
        var u = f.units[position];
        u.Clear();
        f.nb_units--;
        for (int i = position; i < f.nb_units; i++) f.units[i] = f.units[i + 1];
        f.units[f.nb_units] = u;
    }
    private static Func<object>? NewContent(CodedBitstreamContext c, uint type)
    {
        if (c.codec.unit_types.IsNull) return null;
        for (var d = c.codec.unit_types; d.V.nb_unit_types != 0; d++)
        {
            var t = d.V;
            if (t.nb_unit_types == -1) { if (type >= t.range_start && type <= t.range_end) return t.content_size; }
            else for (int j = 0; j < t.nb_unit_types; j++) if (t.unit_list[j] == type) return t.content_size;
        }
        return null;
    }
    public static int ff_cbs_alloc_unit_content(CodedBitstreamContext c, CodedBitstreamUnit u)
    {
        if (NewContent(c, u.type) is not { } n) return NoSys;
        if (c.PoolFor(u.type) is { } pool)
        {
            (u.Pool, u.Owner) = (pool, c);
            if (pool.TryPop(out var old))
            {
                u.content = u.content_ref = old;
                return 0;
            }
        }
        u.content = u.content_ref = n();
        return 0;
    }
    /// <summary>Contents are garbage collected: a content without a reference only needs one.</summary>
    public static int ff_cbs_make_unit_refcounted(CodedBitstreamContext c, CodedBitstreamUnit u)
    {
        if (u.content_ref is not null) return 0;
        if (NewContent(c, u.type) is not { } n) return NoSys;
        u.content = u.content_ref = Copy(n(), u.content);
        return 0;
    }
    public static int ff_cbs_make_unit_writable(CodedBitstreamContext c, CodedBitstreamUnit u)
    {
        if (NewContent(c, u.type) is not { } n) return NoSys;
        u.content = u.content_ref = Copy(n(), u.content);
        return 0;
    }
    /// <summary>memcmp of two contents of the same type. Only used for parameter sets.</summary>
    public static int cbs_content_differs(object? a, object? b) => Differs(a, b) ? 1 : 0;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.FieldInfo[]> s_fields = new();
    private static bool Differs(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return false;
        if (a is null || b is null || a.GetType() != b.GetType()) return true;
        switch (a)
        {
            case byte[] v: return !v.AsSpan().SequenceEqual((byte[])b);
            case sbyte[] v: return !v.AsSpan().SequenceEqual((sbyte[])b);
            case ushort[] v: return !v.AsSpan().SequenceEqual((ushort[])b);
            case short[] v: return !v.AsSpan().SequenceEqual((short[])b);
            case uint[] v: return !v.AsSpan().SequenceEqual((uint[])b);
            case int[] v: return !v.AsSpan().SequenceEqual((int[])b);
        }
        if (a is Array x)
        {
            var y = (Array)b;
            if (x.Length != y.Length) return true;
            for (int i = 0; i < x.Length; i++) if (Differs(x.GetValue(i), y.GetValue(i))) return true;
            return false;
        }
        if (a.GetType().IsPrimitive) return !a.Equals(b);
        foreach (var f in s_fields.GetOrAdd(a.GetType(), static t => t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)))
            if (Differs(f.GetValue(a), f.GetValue(b))) return true;
        return false;
    }

    private static object Copy(object d, object s) { ((ICopy)d).CopyObject(s); return d; }

    public static void ff_cbs_discard_units(CodedBitstreamContext c, CodedBitstreamFragment f, int skip, int flags)
    {
        if (c.codec.discarded_unit is null) return;
        for (int i = f.nb_units - 1; i >= 0; i--)
        {
            if (c.codec.discarded_unit(c, f.units[i], skip) == 0) continue;
            if ((flags & 1) == 0) { ff_cbs_fragment_free(f); return; }
            ff_cbs_delete_unit(f, i);
        }
    }

    // ---- cbs_h2645.c ----
    public static int ff_cbs_h2645_payload_extension_present(GetBitContext g, uint payload_size, int cur_pos)
    {
        int left = (int)(payload_size * 8) - cur_pos;
        return left > 0 && (left > 7 || (show_bits(g, left) & (1u << (left - 1)) - 1) != 0) ? 1 : 0;
    }
    public static int ff_cbs_h2645_read_more_rbsp_data(GetBitContext g)
    {
        int left = get_bits_left(g);
        return left > 8 || left > 0 && (show_bits(g, left) & (1u << (left - 1)) - 1) != 0 ? 1 : 0;
    }
    private static int Golomb(CodedBitstreamContext c, GetBitContext g, string name, string what, out uint v)
    {
        v = 0;
        int max = Math.Min(get_bits_left(g), 32);
        uint lead = max > 0 ? show_bits_long(g, max) : 0;
        if (lead == 0)
        {
            if (max < 32) return Ended(c, name, what);
            Log.Error($"{c.LogName}: Invalid {what} at {name}: more than 31 zeroes.");
            return InvalidData;
        }
        int zeroes = max - 1 - av_log2(lead);
        skip_bits_long(g, zeroes);
        if (get_bits_left(g) < zeroes + 1) return Ended(c, name, what);
        v = get_bits_long(g, zeroes + 1);
        return 0;
    }
    public static int ff_cbs_read_ue_golomb(CodedBitstreamContext c, GetBitContext g, string name, PS32 subs, ref uint to, uint min, uint max)
    {
        int start = g.index;
        int err = Golomb(c, g, name, "ue-golomb code", out uint v);
        if (err < 0) return err;
        v--;
        if (c.trace_enable != 0) cbs_trace_read(c, g, start, name, subs, v);
        if (v < min || v > max) return Range(c, name, v, min, max);
        to = v;
        return 0;
    }
    public static int ff_cbs_read_se_golomb(CodedBitstreamContext c, GetBitContext g, string name, PS32 subs, ref int to, int min, int max)
    {
        int start = g.index;
        int err = Golomb(c, g, name, "se-golomb code", out uint u);
        if (err < 0) return err;
        int v = (u & 1) != 0 ? -(int)(u / 2) : (int)(u / 2);
        if (c.trace_enable != 0) cbs_trace_read(c, g, start, name, subs, v);
        if (v < min || v > max) return Range(c, name, v, min, max);
        to = v;
        return 0;
    }
    private static int WriteGolomb(CodedBitstreamContext c, PutBitContext p, string name, PS32 subs, uint code, long value)
    {
        int len = av_log2(code + 1);
        if (put_bits_left(p) < 2 * len + 1) return NoSpace;
        int start = c.trace_enable != 0 ? put_bits_count(p) : 0;
        put_bits(p, len, 0);
        put_bits(p, len + 1, code + 1);
        if (c.trace_enable != 0) cbs_trace_write(c, p, start, name, subs, value);
        return 0;
    }
    public static int ff_cbs_write_ue_golomb(CodedBitstreamContext c, PutBitContext p, string name, PS32 subs, uint v, uint min, uint max) =>
        v < min || v > max ? Range(c, name, v, min, max) : WriteGolomb(c, p, name, subs, v, v);
    public static int ff_cbs_write_se_golomb(CodedBitstreamContext c, PutBitContext p, string name, PS32 subs, int v, int min, int max) =>
        v < min || v > max ? Range(c, name, v, min, max) : WriteGolomb(c, p, name, subs, v > 0 ? 2 * (uint)v - 1 : 2 * (uint)-v, v);

    public static int ff_cbs_h2645_fragment_add_nals(CodedBitstreamContext c, CodedBitstreamFragment f, H2645Packet packet)
    {
        for (int i = 0; i < packet.nb_nals; i++)
        {
            var nal = packet.nals[i];
            if (c.codec.codec_id == Hevc && nal.nuh_layer_id > 0 && (nal.type < 32 || nal.type > 34)) continue;
            int size = nal.data.Bytes(nal.size).LastIndexOfAnyExcept((byte)0) + 1;
            if (size == 0) continue;
            ff_cbs_append_unit_data(f, (uint)nal.type, nal.data, (ulong)size, null!);
        }
        if (packet.rbsp.rbsp_buffer_ref is { } r && !f.Used.Contains(r)) { r.Users++; f.Used.Add(r); }
        return 0;
    }

    public static int ff_cbs_h2645_write_slice_data(CodedBitstreamContext c, PutBitContext p, PU8 data, ulong data_size, int bit_start)
    {
        int rest = (int)data_size - (bit_start + 7) / 8;
        var pos = data + bit_start / 8;
        if ((long)data_size + 1 > put_bits_left(p) / 8) return NoSpace;
        int first = bit_start % 8;
        if (rest != 0)
        {
            if (first != 0) { put_bits(p, 8 - first, pos.V & (1u << (8 - first)) - 1); pos.O++; }
            if (put_bits_count(p) % 8 == 0)
            {
                flush_put_bits(p);
                memcpy(put_bits_ptr(p), pos, rest);
                skip_put_bytes(p, rest);
                return 0;
            }
            for (; rest > 4; rest -= 4, pos.O += 4) put_bits32(p, AV_RB32(pos));
            for (; rest > 1; rest--, pos.O++) put_bits(p, 8, pos.V);
        }
        uint temp = rest != 0 ? pos.V : pos.V & (1u << (8 - first)) - 1;
        int i = __builtin_ctz(pos.V);
        temp >>= i;
        i = rest != 0 ? 8 - i : 8 - i - first;
        put_bits(p, i, temp);
        if (put_bits_count(p) % 8 != 0) put_bits(p, 8 - put_bits_count(p) % 8, 0);
        return 0;
    }

    public static int ff_cbs_h2645_assemble_fragment(CodedBitstreamContext c, CodedBitstreamFragment f)
    {
        long max = 0;
        for (int i = 0; i < f.nb_units; i++) max += 4 + (long)f.units[i].data_size * 3 / 2;
        f.data_ref = cbs_fragment_alloc((ulong)max + 64);
        var dst = f.data_ref.data.A.AsSpan();
        int dp = 0;
        for (int i = 0; i < f.nb_units; i++)
        {
            var u = f.units[i];
            if (u.data_bit_padding > 0 && i == f.nb_units - 1) f.data_bit_padding = u.data_bit_padding;
            if (ff_h2645_unit_requires_zero_byte(c.codec.codec_id, u.type, i) != 0) dst[dp++] = 0;
            dst[dp++] = 0;
            dst[dp++] = 0;
            dst[dp++] = 1;
            var s = (ReadOnlySpan<byte>)u.data.Bytes((int)u.data_size);
            while (true)
            {
                // copy up to two zero bytes that are followed by a value below 4
                int k = Escape(s);
                if (k < 0) break;
                s[..k].CopyTo(dst[dp..]);
                dp += k;
                dst[dp++] = 3;
                s = s[k..];
            }
            s.CopyTo(dst[dp..]);
            dp += s.Length;
        }
        dst.Slice(dp, 64).Clear();
        (f.data, f.data_size) = (f.data_ref.data, (ulong)dp);
        return 0;
    }
    /// <summary>Position of the first byte that needs an emulation prevention byte in front of it, or -1.</summary>
    private static int Escape(ReadOnlySpan<byte> s)
    {
        for (int i = 0; i + 2 < s.Length;)
        {
            int k = s[i..^1].IndexOf("\0\0"u8);
            if (k < 0) return -1;
            i += k + 2;
            if (s[i] <= 3) return i;
            i++;
        }
        return -1;
    }

    // ---- h2645_parse.c, with the flags SMALL_PADDING and USE_REF ----
    public static int get_nalsize(int length_size, PU8 buf, int size, ref int index, object? log)
    {
        if (index >= size - length_size) return InvalidData;
        int n = 0;
        for (int i = 0; i < length_size; i++) n = n << 8 | buf[index++];
        return n <= 0 || n > size - index ? InvalidData : n;
    }
    public static int ff_h2645_unit_requires_zero_byte(int codec, uint type, int index) => index == 0 || codec switch
    {
        H264 => type is 7 or 8,
        Hevc => type is >= 32 and <= 34,
        Vvc => type is >= 12 and <= 18,
        _ => false,
    } ? 1 : 0;
    public static void ff_h2645_packet_uninit(H2645Packet p) => p.Clear();

    private static int BitLength(H2645NAL nal, int min, bool skipZeros)
    {
        int size = nal.size;
        if (skipZeros) size = nal.data.Bytes(size).LastIndexOfAnyExcept((byte)0) + 1;
        if (size == 0) return 0;
        int padding = 0;
        if (size <= min)
        {
            if (nal.size < min) return InvalidData;
            size = min;
        }
        else if (nal.data[size - 1] != 0) padding = __builtin_ctz(nal.data[size - 1]) + 1;
        return size > int.MaxValue / 8 ? -34 : size * 8 - padding;
    }

    private static int ExtractRbsp(PU8 src, int length, H2645RBSP rbsp, H2645NAL nal)
    {
        var s = (ReadOnlySpan<byte>)src.Bytes(length);
        int i = 0;
        // the first two zeros followed by 1 (the next start code) or 3 (an escape)
        while (true)
        {
            int k = i < s.Length ? s[i..].IndexOf("\0\0"u8) : -1;
            if (k < 0 || i + k + 2 >= s.Length) { i = -1; break; }
            i += k;
            if (s[i + 2] == 3) break;
            if (s[i + 2] == 1) { s = s[..i]; i = -1; break; }
            i++;
        }
        if (i < 0)
        {
            (nal.data, nal.raw_data, nal.size, nal.raw_size) = (src, src, s.Length, s.Length);
            return s.Length;
        }
        var start = rbsp.rbsp_buffer + rbsp.rbsp_buffer_size;
        var d = start.A.AsSpan(start.O);
        int di = 0, si = 0;
        while (true)
        {
            // s[i..] starts with 0 0 3
            s[si..(i + 2)].CopyTo(d[di..]);
            di += i + 2 - si;
            si = i = i + 3;
            bool end = false;
            while (true)
            {
                int k = i < s.Length ? s[i..].IndexOf("\0\0"u8) : -1;
                if (k < 0 || i + k + 2 >= s.Length) { i = s.Length; end = true; break; }
                i += k;
                if (s[i + 2] == 3) break;
                if (s[i + 2] is 1 or 2) { end = true; break; } // next start code
                i++;
            }
            if (!end) continue;
            if (si < i) { s[si..i].CopyTo(d[di..]); di += i - si; }
            si = i;
            break;
        }
        d.Slice(di, 64).Clear();
        (nal.data, nal.size, nal.raw_data, nal.raw_size) = (start, di, src, si);
        rbsp.rbsp_buffer_size += si;
        return si;
    }

    public static int ff_h2645_packet_split(H2645Packet pkt, PU8 buf, int length, object? log, int length_size, int codec, int flags)
    {
        bool nalff = (flags & 1) != 0;
        int nextAvc = nalff ? 0 : length, pos = 0;
        var r = pkt.rbsp;
        if (r.rbsp_buffer_ref is not { Users: 0 } b || (int)b.size < length + 64)
        {
            int size = length + 64 + length / 16 + 32;
            r.rbsp_buffer = PU8.New(size);
            r.rbsp_buffer_ref = new() { data = r.rbsp_buffer, size = (ulong)size };
        }
        r.rbsp_buffer_size = 0;
        pkt.nb_nals = 0;
        while (length - pos >= 4)
        {
            int extract;
            bool skipZeros = true;
            if (pos == nextAvc)
            {
                int i = 0;
                extract = get_nalsize(length_size, buf + pos, length - pos, ref i, log);
                if (extract < 0) return extract;
                pos += length_size;
                nextAvc = pos + extract;
            }
            else
            {
                if (pos + 3 >= nextAvc) pos = Math.Min(length, nextAvc);
                else
                {
                    int k = buf.A.AsSpan(buf.O + pos, nextAvc - pos).IndexOf("\0\0\x1"u8);
                    pos = k < 0 || k + 3 >= nextAvc - pos ? nextAvc : pos + k + 3;
                }
                if (pos >= length)
                {
                    if (pkt.nb_nals > 0) return 0;
                    Log.Error("No start code is found.");
                    return InvalidData;
                }
                extract = Math.Min(length - pos, nextAvc - pos);
                if (pos >= nextAvc) { pos = nextAvc; continue; }
            }
            if (pkt.nals_allocated < pkt.nb_nals + 1)
            {
                pkt.nals_allocated = pkt.nb_nals * 2 + 4;
                pkt.nals = SPtr<H2645NAL>.Realloc(pkt.nals, pkt.nals_allocated);
            }
            var nal = pkt.nals[pkt.nb_nals];
            int consumed = ExtractRbsp(buf + pos, extract, r, nal);
            pos += consumed;
            if (length - pos >= 4 && AV_RB32(buf + pos) == 0x1E0) skipZeros = false;
            nal.size_bits = BitLength(nal, codec == Hevc ? 2 : 1, skipZeros);
            if (nal.size <= 0 || nal.size_bits <= 0) continue;
            var g = nal.gb;
            init_get_bits(g, nal.data, nal.size_bits);
            nal.type = 0;
            if (get_bits1(g) != 0) continue;
            switch (codec)
            {
                case Vvc:
                    skip_bits1(g);
                    nal.nuh_layer_id = (int)get_bits(g, 6);
                    nal.type = (int)get_bits(g, 5);
                    nal.temporal_id = (int)get_bits(g, 3) - 1;
                    if (nal.temporal_id < 0 || nal.type is >= 7 and <= 11 && nal.temporal_id != 0) continue;
                    break;
                case LcevcId:
                    if (get_bits1(g) != 1) continue;
                    nal.type = (int)get_bits(g, 5);
                    break;
                case Hevc:
                    nal.type = (int)get_bits(g, 6);
                    nal.nuh_layer_id = (int)get_bits(g, 6);
                    nal.temporal_id = (int)get_bits(g, 3) - 1;
                    if (nal.nuh_layer_id == 63 || nal.temporal_id < 0) continue;
                    break;
                default:
                    nal.ref_idc = (int)get_bits(g, 2);
                    nal.type = (int)get_bits(g, 5);
                    break;
            }
            pkt.nb_nals++;
        }
        return 0;
    }

    // ---- cbs_bsf.c ----
    private static PS32 s_allIds = PS32.Of([(int)CodecId.Apv, (int)CodecId.Av1, H264, Hevc, Vvc, LcevcId, (int)CodecId.Mpeg2video, (int)CodecId.Vp8, (int)CodecId.Vp9, 0]);
    public static PS32 ff_cbs_all_codec_ids => s_allIds;

    private static int UpdateSideData(AVBSFContext bsf, CBSBSFContext c, AVPacket pkt)
    {
        ulong size = 0;
        if (av_packet_get_side_data(pkt, PacketSideDataType.NewExtradata, ref size).IsNull) return 0;
        var f = c.fragment;
        int err = ff_cbs_read_packet_side_data(c.input, f, pkt);
        if (err >= 0) err = c.type.update_fragment(bsf, null!, f);
        if (err >= 0) err = ff_cbs_write_fragment_data(c.output, f);
        if (err < 0) return err;
        memcpy(av_packet_new_side_data(pkt, PacketSideDataType.NewExtradata, f.data_size), f.data, (int)f.data_size);
        ff_cbs_fragment_reset(f);
        return 0;
    }
    public static int ff_cbs_bsf_generic_filter(AVBSFContext bsf, AVPacket pkt)
    {
        var c = As<CBSBSFContext>(bsf.priv_data);
        var f = c.fragment;
        int err = ff_bsf_get_packet_ref(bsf, pkt);
        if (err < 0) return err;
        try
        {
            err = UpdateSideData(bsf, c, pkt);
            if (err >= 0) err = ff_cbs_read_packet(c.input, f, pkt);
            if (err >= 0 && f.nb_units == 0) { Log.Error($"{bsf.filter.name}: No {c.type.unit_name} found in packet."); err = InvalidData; }
            if (err >= 0) err = c.type.update_fragment(bsf, pkt, f);
            if (err >= 0) err = ff_cbs_write_packet(c.output, pkt, f);
        }
        finally { ff_cbs_fragment_reset(f); }
        if (err < 0) av_packet_unref(pkt);
        return Math.Min(err, 0);
    }
    public static int ff_cbs_bsf_generic_init(AVBSFContext bsf, CBSBSFType type)
    {
        var c = As<CBSBSFContext>(bsf.priv_data);
        var f = c.fragment;
        c.type = type;
        int err = ff_cbs_init(ref c.input, type.codec_id, bsf);
        if (err < 0) return err;
        ff_cbs_init(ref c.output, type.codec_id, bsf);
        if (bsf.par_in.extradata.IsNull) return 0;
        err = ff_cbs_read_extradata(c.input, f, bsf.par_in);
        if (err >= 0) err = type.update_fragment(bsf, null!, f);
        if (err >= 0) err = ff_cbs_write_extradata(c.output, bsf.par_out, f);
        ff_cbs_fragment_reset(f);
        return Math.Min(err, 0);
    }
    public static void ff_cbs_bsf_generic_close(AVBSFContext bsf)
    {
        var c = As<CBSBSFContext>(bsf.priv_data);
        ff_cbs_fragment_free(c.fragment);
        ff_cbs_close(ref c.input);
        ff_cbs_close(ref c.output);
    }
}
