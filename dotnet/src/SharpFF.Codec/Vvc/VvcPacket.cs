// Port of the VVC parts of libavcodec/h2645_parse.c, cbs_h2645.c, cbs_h266.c and vvc/sei.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec.CPort;
using SharpFF.Codec.H264;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.Vvc.VvcSyntax;

namespace SharpFF.Codec.Vvc;

/// <summary>H2645NAL with the parsed content of CodedBitstreamUnit.</summary>
internal sealed class VvcUnit
{
    public int Type, LayerId, TemporalId;
    /// <summary>The unescaped NAL, header included, without trailing zeros, in <see cref="VvcPacket.Rbsp"/>.</summary>
    public int Offset, Size;
    /// <summary>Positions of removed emulation prevention bytes.</summary>
    public int[] Skipped = new int[16];
    public int SkippedCount;
    public H266RawSlice? Slice;
    public H266RawAPS? Aps;
}

internal sealed partial class H266RawSlice
{
    public readonly H266RawSliceHeader Header = new();
    /// <summary>Position of the slice data in the unit.</summary>
    public int HeaderSize;
}

internal sealed partial class H266RawPPS
{
    /// <summary>The unit and the SPS it was parsed with, if <see cref="VvcPacket.HeadersOnly"/>.</summary>
    public byte[] Raw = [];
    public H266RawSPS? With;
}

internal sealed partial class H266RawSPS
{
    /// <summary>The unit, to detect repeated parameter sets.</summary>
    public byte[] Raw = [];
}

/// <summary>H2645Packet and CodedBitstreamFragment.</summary>
internal sealed class VvcPacket(VvcCbs cbs) : IDisposable
{
    /// <summary>Readable bytes after each unit.</summary>
    private const int Padding = 64;
    /// <summary>The bytes after a unit that are the same as in C.</summary>
    private const int TailSize = 8;
    /// <summary>Do not parse units that the parser does not need.</summary>
    public bool HeadersOnly { get; init; }
    public readonly List<VvcUnit> Units = [];
    public int Count;
    public byte[] Rbsp = [];
    private readonly Stack<H266RawSlice> _slices = new();
    /// <summary>The slice whose picture header is still in use.</summary>
    private H266RawSlice? _held;
    private readonly BitCtx _gb = new();

    private void Reserve(int used, int size)
    {
        if (Rbsp.Length >= size) return;
        var bigger = ArrayPool<byte>.Shared.Rent(size + size / 2);
        Rbsp.AsSpan(0, used).CopyTo(bigger);
        if (Rbsp.Length > 0) ArrayPool<byte>.Shared.Return(Rbsp);
        Rbsp = bigger;
    }

    public void Clear()
    {
        if (_held is not null && _held != cbs.PhRef)
        {
            _slices.Push(_held);
            _held = null;
        }
        for (int i = 0; i < Count; i++)
        {
            var u = Units[i];
            if (u.Slice is { } s)
            {
                if (s == cbs.PhRef) _held = s;
                else _slices.Push(s);
            }
            (u.Slice, u.Aps) = (null, null);
        }
        _headers = _used = 0;
        Count = 0;
    }

    /// <summary>
    /// ff_h2645_extract_rbsp: removes the escapes up to the next start code. Units without escapes stay as they are: then the size is
    /// <paramref name="consumed"/>, and C uses the packet itself.
    /// </summary>
    internal static int Unescape(ReadOnlySpan<byte> src, Span<byte> dst, VvcUnit u, out int consumed)
    {
        int si = 0, di = 0;
        u.SkippedCount = 0;
        consumed = src.Length;
        while (true)
        {
            int n = src[si..].IndexOf("\0\0"u8);
            if (n < 0 || si + n + 2 >= src.Length) break;
            int c = src[si + n + 2];
            if (c == 1 || (c == 2 && u.SkippedCount > 0)) // C looks for 2 only where it copies
            {
                consumed = si + n;
                src = src[..consumed];
                break;
            }
            int copy = c == 0 ? n + 1 : c == 3 ? n + 2 : n + 3;
            src.Slice(si, copy).CopyTo(dst[di..]);
            si += copy;
            di += copy;
            if (c != 3) continue;
            si++;
            if (u.SkippedCount == u.Skipped.Length) Array.Resize(ref u.Skipped, u.SkippedCount * 2);
            u.Skipped[u.SkippedCount++] = di - 1;
        }
        src[si..].CopyTo(dst[di..]);
        return di + src.Length - si;
    }

    /// <summary>ff_h2645_packet_split and ff_cbs_h2645_fragment_add_nals; false on invalid data.</summary>
    public bool Split(ReadOnlySpan<byte> buf, bool isNalff, int nalLengthSize, bool append = false)
    {
        if (!append) Clear();
        int first = Count, used = append ? _used : 0;
        int next = isNalff ? 0 : buf.Length, pos = 0;
        // CABAC decoding of a damaged slice reads on after the end. What it finds there in C depends on the layout of the memory: units
        // without escapes stay in the packet, the others are in a buffer of their own, whose size this is; the last of those units, and
        // the number of zeros between it and the next one.
        int rbspSize = 0, escapedUnit = -1, escapedZeros = 0;
        while (buf.Length - pos >= 4)
        {
            int extract;
            if (pos == next)
            {
                if (nalLengthSize <= 0 || nalLengthSize >= buf.Length - pos) return false;
                extract = 0;
                for (int i = 0; i < nalLengthSize; i++) extract = extract << 8 | buf[pos++];
                if (extract <= 0 || extract > buf.Length - pos) return false;
                next = pos + extract;
            }
            else
            {
                if (pos + 3 >= next) pos = next;
                else
                {
                    int i = buf[pos..next].IndexOf("\0\0\x01"u8), limit = next - pos - 3;
                    pos += (i < 0 || i > limit ? limit : i) + 3;
                }
                if (pos >= buf.Length) return Count > first;
                if (pos >= next)
                {
                    pos = next;
                    continue;
                }
                extract = next - pos;
            }
            Reserve(used, used + extract + Padding + 1);
            if (Count == Units.Count) Units.Add(new());
            var u = Units[Count];
            int size = Unescape(buf.Slice(pos, extract), Rbsp.AsSpan(used), u, out int consumed);
            bool escaped = u.SkippedCount > 0;
            if (((used ^ (escaped ? rbspSize : pos)) & 1) != 0) // C fetches from even addresses
            {
                Rbsp.AsSpan(used, size).CopyTo(Rbsp.AsSpan(used + 1));
                used++;
            }
            Rbsp.AsSpan(used + size, Padding).Clear();
            if (escaped)
            {
                rbspSize += consumed;
                if (escapedUnit >= 0 && escapedZeros < TailSize)
                    Rbsp.AsSpan(used, Math.Min(size, TailSize - escapedZeros)).CopyTo(Rbsp.AsSpan(escapedUnit + escapedZeros));
                escapedUnit = -1;
            }
            else buf.Slice(pos + size, Math.Min(TailSize, buf.Length - pos - size)).CopyTo(Rbsp.AsSpan(used + size));
            pos += consumed;
            int length = size;
            while (size > 0 && Rbsp[used + size - 1] == 0) size--;
            if (size < 2) continue;
            int hdr = Rbsp[used] << 8 | Rbsp[used + 1];
            (u.LayerId, u.Type, u.TemporalId) = (hdr >> 8 & 63, hdr >> 3 & 31, (hdr & 7) - 1);
            if ((hdr & 0x8000) != 0 || u.TemporalId < 0) continue;
            if (u.Type is >= VVC_IDR_W_RADL and <= VVC_RSV_IRAP_11 && u.TemporalId != 0) continue;
            if (escaped) (escapedUnit, escapedZeros) = (used + length, consumed - length);
            (u.Offset, u.Size) = (used, size);
            used += length + Padding;
            _used = used;
            Count++;
        }
        return true;
    }

    /// <summary>The end of the last unit in <see cref="Rbsp"/>.</summary>
    private int _used;

    /// <summary>cbs_h266_split_fragment of a VVCDecoderConfigurationRecord; false on invalid data.</summary>
    public bool SplitVvcc(ReadOnlySpan<byte> d, out int nalLengthSize)
    {
        Clear();
        int pos = 1;
        nalLengthSize = ((d[0] >> 1) & 3) + 1;
        if ((d[0] & 1) != 0)
        {
            if (d.Length < 6) return true;
            int sublayers = (BinaryPrimitives.ReadUInt16BigEndian(d[1..]) >> 4) & 7;
            pos = 4;
            pos += 3 + (d[pos] & 0x3F);
            if (sublayers > 1)
            {
                int b = pos < d.Length ? d[pos] : 0;
                pos++;
                for (int i = sublayers - 2; i >= 0; i--) pos += b >> (7 - (sublayers - 2 - i)) & 1;
            }
            pos = Math.Min(pos, d.Length);
            pos += 1 + 4 * (pos < d.Length ? d[pos] : 0) + 6;
        }
        pos = Math.Min(pos, d.Length);
        int arrays = pos < d.Length ? d[pos++] : 0;
        for (int j = 0; j < arrays; j++)
        {
            int type = pos < d.Length ? d[pos++] & 0x1F : 0, count = 1;
            if (type is not (VVC_DCI_NUT or VVC_OPI_NUT))
            {
                if (d.Length - pos < 2) return true;
                count = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
                pos += 2;
            }
            int start = pos;
            for (int i = 0; i < count; i++)
            {
                if (d.Length - pos < 2) return false;
                int size = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
                pos += 2;
                if (d.Length - pos < size) return false;
                pos += size;
            }
            if (!Split(d[start..pos], true, 2, true)) return false;
        }
        return true;
    }

    /// <summary>cbs_read_fragment_content: parses the headers of all units.</summary>
    public void Parse()
    {
        _seiMessages = 0;
        for (int i = 0; i < Count; i++)
        {
            int ret = Parse(Units[i]);
            if (ret < 0) throw SharpFFException.InvalidData("invalid NAL unit " + Units[i].Type);
        }
    }

    /// <summary>The one of two headers that is not current, unless an access unit holds several or a decoder keeps them.</summary>
    private H266RawPH NewHeader()
    {
        if (!HeadersOnly || _headers > 0) return new();
        ref var ph = ref _ph[_ph[0] is { } h && h.PhPictureHeader == cbs.Ph ? 1 : 0];
        _headers++;
        if (ph is null) return ph = new();
        ph.NalUnitHeader.Reset();
        ph.PhPictureHeader.Reset();
        return ph;
    }
    private readonly H266RawPH?[] _ph = new H266RawPH?[2];
    private int _headers;

    private int Parse(VvcUnit u)
    {
        if (HeadersOnly && u.Type is (VVC_DCI_NUT or VVC_OPI_NUT or VVC_PREFIX_APS_NUT or VVC_SUFFIX_APS_NUT)) return 0;
        var gb = _gb;
        InitGetBits8(gb, new(Rbsp, u.Offset), u.Size);
        int err;
        switch (u.Type)
        {
            case VVC_DCI_NUT: return H266ReadDci(cbs, gb, new());
            case VVC_OPI_NUT: return H266ReadOpi(cbs, gb, new());
            case VVC_AUD_NUT: return H266ReadAud(cbs, gb, new());
            case VVC_VPS_NUT:
                var vps = new H266RawVPS();
                if ((err = H266ReadVps(cbs, gb, vps)) < 0) return err;
                cbs.Vps[vps.VpsVideoParameterSetId] = vps;
                return 0;
            case VVC_SPS_NUT:
                var raw = Rbsp.AsSpan(u.Offset, u.Size);
                if (HeadersOnly && u.Size > 2 && cbs.Sps[raw[2] >> 4] is { SpsExtension7bits: 0, SpsVideoParameterSetId: 0 } same && raw.SequenceEqual(same.Raw)) return 0;
                var sps = new H266RawSPS { Raw = raw.ToArray() };
                if ((err = H266ReadSps(cbs, gb, sps)) < 0) return err;
                int id = sps.SpsSeqParameterSetId;
                if (cbs.Sps[id] is { } old && SameSps(old, sps) == 0)
                    for (int i = 0; i < cbs.Pps.Length; i++)
                        if (cbs.Pps[i] is { } p && p.PpsSeqParameterSetId == id) cbs.Pps[i] = null!;
                cbs.Sps[id] = sps;
                return 0;
            case VVC_PPS_NUT:
                raw = Rbsp.AsSpan(u.Offset, u.Size);
                if (HeadersOnly && u.Size > 2 && cbs.Pps[raw[2] >> 2] is { With: { } with } known && raw.SequenceEqual(known.Raw) && cbs.Sps[known.PpsSeqParameterSetId] == with) return 0;
                var pps = new H266RawPPS();
                if ((err = H266ReadPps(cbs, gb, pps)) < 0) return err;
                cbs.Pps[pps.PpsPicParameterSetId] = pps;
                if (HeadersOnly) (pps.Raw, pps.With) = (raw.ToArray(), cbs.Sps[pps.PpsSeqParameterSetId]);
                return 0;
            case VVC_PREFIX_APS_NUT or VVC_SUFFIX_APS_NUT:
                u.Aps = new H266RawAPS();
                return H266ReadAps(cbs, gb, u.Aps, u.Type == VVC_PREFIX_APS_NUT ? 1 : 0);
            case VVC_PH_NUT:
                var ph = NewHeader();
                if ((err = H266ReadPh(cbs, gb, ph)) < 0) return err;
                cbs.Ph = ph.PhPictureHeader;
                cbs.PhRef = ph;
                return 0;
            case <= VVC_RASL_NUT or VVC_IDR_W_RADL or VVC_IDR_N_LP or VVC_CRA_NUT or VVC_GDR_NUT:
                if (!_slices.TryPop(out var s)) s = new();
                u.Slice = s;
                s.Header.Reset();
                if ((err = H266ReadSliceHeader(cbs, gb, s.Header)) < 0) return err;
                if (!MoreRbspData(gb)) return ErrInvalidData;
                if (s.Header.ShPictureHeaderInSliceHeaderFlag != 0) (cbs.Ph, cbs.PhRef) = (s.Header.ShPictureHeader, s);
                if (cbs.Ph is null) return ErrInvalidData;
                s.Ph = cbs.Ph;
                s.Pps = cbs.Pps[s.Ph.PhPicParameterSetId];
                if (s.Pps is null) return ErrInvalidData;
                s.Sps = cbs.Sps[s.Pps.PpsSeqParameterSetId];
                s.HeaderSize = gb.Index >> 3;
                return 0;
            case VVC_PREFIX_SEI_NUT or VVC_SUFFIX_SEI_NUT when !HeadersOnly: return H266ReadSei(cbs, gb, _seiHeader, u.Type, ref _seiMessages);
            default: return 0;
        }
    }
    private readonly H266RawNALUnitHeader _seiHeader = new();
    private int _seiMessages;

    /// <summary>ff_cbs_h2645_read_more_rbsp_data.</summary>
    internal static bool MoreRbspData(BitCtx gb)
    {
        int left = gb.SizeInBits - gb.Index;
        if (left > 8) return true;
        return left > 0 && (GetBitsLeftShifted(gb, left) & ((1 << (left - 1)) - 1)) != 0;
    }

    private static int GetBitsLeftShifted(BitCtx gb, int n) => (int)(gb.Cache(gb.Index) >> (32 - n));

    public void Dispose()
    {
        if (Rbsp.Length > 0) ArrayPool<byte>.Shared.Return(Rbsp);
        Rbsp = [];
        Count = 0;
    }
}

/// <summary>VVCSEI, limited to the messages that influence frame properties. Film grain is not supported.</summary>
internal sealed class VvcSei
{
    public bool FrameFieldPresent;
    public int PictureStruct;
    public readonly CommonSei Common = new(true);

    public readonly PictureHash Hash = new();

    /// <summary>ff_vvc_sei_replace.</summary>
    public void NewFrame() => FrameFieldPresent = Hash.Present = false;

    public void Reset()
    {
        Common.Reset();
        NewFrame();
    }

    public void Decode(byte[] b, int pos, int size)
    {
        int end = pos + size;
        pos += 2;
        while (end - pos > 2)
        {
            int type = 0, len = 0, v = 255;
            while (v == 255 && pos < end) type += v = b[pos++];
            v = 255;
            while (v == 255 && pos < end) len += v = b[pos++];
            if (end - pos < len) return;
            var gb = new H264Bits(b, pos, len * 8);
            switch (type)
            {
                case 168:
                    FrameFieldPresent = true;
                    if (gb.Get(1) != 0) PictureStruct = gb.Get(1) != 0 ? 2 : 1;
                    break;
                case 132:
                    if (!Hash.Decode(b.AsSpan(pos, len))) throw SharpFFException.InvalidData("damaged picture hash message");
                    break;
                case 19:
                    if (!Common.Decode(type, gb, b.AsSpan(pos, len))) throw SharpFFException.InvalidData("damaged film grain message");
                    break;
                case 47:
                    Common.Orientation.DecodeVvc(ref gb);
                    break;
                case 4 or 5 or 137 or 144 or 148:
                    Common.Decode(type, gb, b.AsSpan(pos, len));
                    break;
                default:
                    return; // C ignores the messages behind one that it does not know
            }
            pos += len;
        }
    }
}
