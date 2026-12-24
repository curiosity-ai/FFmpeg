// Port of libavcodec/h2645_parse.c, h264_parse.c and h264_sei.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.H264;

internal static class NalType
{
    public const int Slice = 1, Dpa = 2, Dpb = 3, Dpc = 4, IdrSlice = 5, Sei = 6, Sps = 7, Pps = 8, Aud = 9, EndSequence = 10;
}

internal static class Pict
{
    public const int Top = 1, Bottom = 2, Frame = 3;
}

public struct H264Nal
{
    public int Type, RefIdc;
    /// <summary>Offset/size of the unescaped NAL (header included) in <see cref="H264Packet.Rbsp"/>.</summary>
    public int Offset, Size, SizeBits;
    /// <summary>Offset/size of the escaped NAL in the packet.</summary>
    public int RawOffset, RawSize;
}

/// <summary>H2645Packet: splits a packet into NAL units and removes the emulation prevention bytes.</summary>
public sealed class H264Packet : IDisposable
{
    public H264Nal[] Nals = new H264Nal[16];
    public int Count;
    public byte[] Rbsp = [];

    public H264Bits Payload(in H264Nal n) => new(Rbsp, n.Offset + 1, n.SizeBits - 8);

    private void Reserve(int size)
    {
        if (Rbsp.Length >= size) return;
        if (Rbsp.Length > 0) ArrayPool<byte>.Shared.Return(Rbsp);
        Rbsp = ArrayPool<byte>.Shared.Rent(size + size / 16);
    }

    /// <summary>
    /// ff_h2645_extract_rbsp, always copying. Returns the number of consumed source bytes;
    /// <paramref name="size"/> receives the unescaped size.
    /// </summary>
    public static int ExtractRbsp(ReadOnlySpan<byte> src, Span<byte> dst, out int size)
    {
        int si = 0, di = 0;
        bool escaped = false;
        while (true)
        {
            // next 00 00 at or after si
            var rest = src[si..];
            int z = rest.IndexOf("\0\0"u8);
            if (z < 0 || si + z + 2 >= src.Length)
            {
                rest.CopyTo(dst[di..]);
                size = di + rest.Length;
                return src.Length;
            }
            byte c = rest[z + 2];
            if (c > 3 || c == 0 || (c == 2 && !escaped))
            {
                // 0: more zeros follow, rescan from the next byte. 2 ends the NAL like a start code, but only once
                // the C code is in its slow path, i.e. after the first escape.
                int n = c > 3 ? z + 3 : z + 1;
                rest[..n].CopyTo(dst[di..]);
                si += n;
                di += n;
                continue;
            }
            if (c == 3)
            {
                rest[..(z + 2)].CopyTo(dst[di..]);
                di += z + 2;
                si += z + 3;
                escaped = true;
                continue;
            }
            rest[..z].CopyTo(dst[di..]);
            size = di + z;
            return si + z;
        }
    }

    private static int BitLength(ReadOnlySpan<byte> nal, bool skipTrailingZeros)
    {
        int size = nal.Length;
        while (skipTrailingZeros && size > 0 && nal[size - 1] == 0) size--;
        if (size == 0) return 0;
        if (size <= 1) return 8;
        int v = nal[size - 1];
        return size * 8 - (v != 0 ? System.Numerics.BitOperations.TrailingZeroCount(v) + 1 : 0);
    }

    /// <summary>ff_h2645_packet_split.</summary>
    public bool Split(ReadOnlySpan<byte> buf, bool isAvc, int nalLengthSize)
    {
        if (buf.Length > 200 << 20) return false;
        int nextAvc = isAvc ? 0 : buf.Length;
        // every NAL is followed by 256 bytes of padding; a NAL takes at least 4 input bytes
        int used = 0, pos = 0, escapedSize = 0, escapedTail = 0;
        Reserve(buf.Length + 1024);
        Count = 0;
        while (buf.Length - pos >= 4)
        {
            int extract;
            if (pos == nextAvc)
            {
                if (nalLengthSize >= buf.Length - pos) return false;
                extract = 0;
                for (int i = 0; i < nalLengthSize; i++) extract = extract << 8 | buf[pos++];
                if (extract <= 0 || extract > buf.Length - pos) return false;
                nextAvc = pos + extract;
            }
            else
            {
                if (pos + 3 >= nextAvc) pos = nextAvc;
                else
                {
                    int i = buf[pos..nextAvc].IndexOf("\0\0\x01"u8);
                    // the C loop stops 3 bytes before the end whether or not it found a start code
                    int limit = nextAvc - pos - 3;
                    pos += (i < 0 || i > limit ? limit : i) + 3;
                }
                if (pos >= buf.Length) return Count > 0;
                if (pos >= nextAvc)
                {
                    pos = nextAvc;
                    continue;
                }
                extract = nextAvc - pos;
            }

            if (used + extract + 258 > Rbsp.Length)
            {
                var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(Rbsp.Length * 2, used + extract + 258));
                Rbsp.AsSpan(0, used).CopyTo(bigger);
                ArrayPool<byte>.Shared.Return(Rbsp);
                Rbsp = bigger;
            }
            var src = buf.Slice(pos, extract);
            // C reads NALs without escapes in place. Damaged slices are read past their end, so the bytes that follow matter,
            // as does the parity of the address (see CabacOverread).
            int consumed = ExtractRbsp(src, Rbsp.AsSpan(used + 1), out int size);
            bool escaped = consumed != size;
            if (((used ^ (escaped ? escapedSize : pos)) & 1) != 0) used++;
            else Rbsp.AsSpan(used + 1, size).CopyTo(Rbsp.AsSpan(used));
            var pad = Rbsp.AsSpan(used + size, 256);
            pad.Clear();
            if (escaped)
            {
                // unescaped NALs follow each other in the C buffer, at the distance of their escaped sizes
                if (escapedTail > 0) Rbsp.AsSpan(used, Math.Min(size, 200)).CopyTo(Rbsp.AsSpan(escapedTail));
                escapedTail = consumed - size <= 50 ? used + consumed : 0;
                escapedSize += consumed;
            }
            else buf.Slice(pos + consumed, Math.Min(200, buf.Length - pos - consumed)).CopyTo(pad);
            var nal = new H264Nal { Offset = used, Size = size, RawOffset = pos, RawSize = consumed };
            pos += consumed;
            bool skipZeros = !(buf.Length - pos >= 4 && BinaryPrimitives.ReadUInt32BigEndian(buf[pos..]) == 0x1E0);
            nal.SizeBits = BitLength(Rbsp.AsSpan(used, size), skipZeros);
            if (size <= 0 || nal.SizeBits <= 0) continue;
            byte hdr = Rbsp[used];
            if ((hdr & 0x80) != 0) continue;
            nal.RefIdc = hdr >> 5 & 3;
            nal.Type = hdr & 31;
            used += size + 256;
            if (Count == Nals.Length) Array.Resize(ref Nals, Count * 2);
            Nals[Count++] = nal;
        }
        return true;
    }

    public void Dispose()
    {
        if (Rbsp.Length > 0) ArrayPool<byte>.Shared.Return(Rbsp);
        Rbsp = [];
    }
}

/// <summary>H264SEIContext, limited to the messages that influence decoding or frame properties.</summary>
/// <summary>H2645SEIDisplayOrientation.</summary>
public struct DisplayOrientation
{
    private bool _present, _hflip, _vflip;
    private int _rotation;

    internal void Decode(ref H264Bits gb)
    {
        _present = gb.Get1() == 0;
        if (_present) (_hflip, _vflip, _rotation) = (gb.Get1() != 0, gb.Get1() != 0, gb.Get(16));
    }

    /// <summary>decode_display_orientation of vvc/sei.c.</summary>
    internal void DecodeVvc(ref H264Bits gb)
    {
        _present = gb.Get1() == 0;
        if (!_present) return;
        gb.Get1();
        int type = gb.Get(3);
        (_hflip, _vflip, _rotation) = (type is 1 or 3 or 4 or 6, false, (type >> 1) switch { 0 => 0, 1 => 0x8000, 2 => 0x4000, _ => 0xC000 });
    }

    /// <summary>The part of ff_h2645_sei_to_frame for this message.</summary>
    public readonly void Attach(Frame f)
    {
        if (!_present || !_hflip && !_vflip && _rotation == 0 || DisplayMatrix.Of(f) is not null) return;
        double angle = _rotation * 360 / 65536.0;
        (f.SideData ??= []).Add(new(DisplayMatrix.FrameSideDataType, DisplayMatrix.Create(-angle * (_hflip ? -1 : 1) * (_vflip ? -1 : 1), _hflip, _vflip)));
    }
}

public sealed class H264Sei
{
    public readonly CommonSei Common = new(false);
    public int RecoveryFrameCnt = -1;
    // picture timing
    private readonly byte[] _timing = new byte[40 + 8];
    private int _timingSize;
    public bool TimingPresent;
    public int PicStruct, CtType;
    /// <summary>The clock time stamps of the message; the drop flag of an entry is never cleared, as in C.</summary>
    public int TimecodeCount;
    public readonly (bool Drop, int Hours, int Minutes, int Seconds, int Frame)[] Timecodes = new (bool, int, int, int, int)[3];
    // common
    public int X264Build = -1;
    public bool AltTransferPresent;
    public int AltTransfer;
    public int FpaCancel = -1, FpaType, FpaInterpretation;

    /// <summary>ff_h264_sei_uninit.</summary>
    public void Reset()
    {
        RecoveryFrameCnt = -1;
        TimingPresent = false;
        AltTransferPresent = false;
        Common.Reset();
    }

    private static ReadOnlySpan<byte> NumClockTs => [1, 1, 1, 2, 2, 3, 3, 2, 3];

    /// <summary>ff_h264_sei_process_picture_timing.</summary>
    public bool ProcessPictureTiming(H264Sps sps)
    {
        var gb = new H264Bits(_timing, 0, _timingSize * 8);
        if (sps.NalHrd || sps.VclHrd)
        {
            gb.GetLong(sps.CpbRemovalDelayLength);
            gb.GetLong(sps.DpbOutputDelayLength);
        }
        if (!sps.PicStructPresent) return true;
        PicStruct = gb.Get(4);
        CtType = 0;
        if (PicStruct > 8) return false;
        TimecodeCount = 0;
        for (int i = 0; i < NumClockTs[PicStruct]; i++)
        {
            if (gb.Get1() == 0) continue;
            ref var tc = ref Timecodes[TimecodeCount++];
            CtType |= 1 << gb.Get(2);
            gb.Skip(1);
            int counting = gb.Get(5);
            bool full = gb.Get1() != 0;
            gb.Skip(1);
            if (gb.Get1() != 0 && counting is > 1 and < 7) tc.Drop = true;
            tc.Frame = gb.Get(8);
            (tc.Hours, tc.Minutes, tc.Seconds) = (0, 0, 0);
            if (full) (tc.Seconds, tc.Minutes, tc.Hours) = (gb.Get(6), gb.Get(6), gb.Get(5));
            else if (gb.Get1() != 0)
            {
                tc.Seconds = gb.Get(6);
                if (gb.Get1() != 0)
                {
                    tc.Minutes = gb.Get(6);
                    if (gb.Get1() != 0) tc.Hours = gb.Get(5);
                }
            }
            gb.Skip(sps.TimeOffsetLength);
        }
        return true;
    }

    private void DecodeUnregistered(ReadOnlySpan<byte> d)
    {
        // sscanf(user_data + 16, "x264 - core %d", &build)
        ReadOnlySpan<byte> prefix = "x264 - core "u8;
        d = d[16..];
        if (!d.StartsWith(prefix)) return;
        d = d[prefix.Length..];
        long build = 0;
        int n = 0;
        while (n < d.Length && d[n] is >= (byte)'0' and <= (byte)'9' && build < int.MaxValue / 10) build = build * 10 + d[n++] - '0';
        if (n == 0 || build <= 0) return;
        X264Build = build == 1 && d.StartsWith("0000"u8) ? 67 : (int)build;
    }

    /// <summary>ff_h264_sei_decode.</summary>
    public bool Decode(ref H264Bits gb, H264ParamSets ps)
    {
        bool ok = true;
        int pos = gb.Pos >> 3, end = pos + gb.Left / 8;
        byte[] b = gb.Buf;
        while (end - pos > 2 && (b[pos] | b[pos + 1]) != 0)
        {
            int type = 0, size = 0;
            do
            {
                if (pos >= end) return false;
                type += b[pos];
            } while (b[pos++] == 255);
            do
            {
                if (pos >= end) return false;
                size += b[pos];
            } while (b[pos++] == 255);
            if (size > end - pos) return false;
            var payload = b.AsSpan(pos, size);
            var pb = new H264Bits(b, pos, size * 8);
            switch (type)
            {
                case 0:
                    uint id = pb.UeLong();
                    ok &= id < 32 && ps.SpsList[id] is not null;
                    break;
                case 1:
                    if (size > 40) return false;
                    _timing.AsSpan().Clear();
                    payload.CopyTo(_timing);
                    _timingSize = size;
                    TimingPresent = true;
                    break;
                case 5:
                    if (size < 16) return false;
                    DecodeUnregistered(payload);
                    Common.Decode(type, pb, payload);
                    break;
                case 6:
                    uint cnt = pb.UeLong();
                    if (cnt >= 1 << 16) return false;
                    RecoveryFrameCnt = (int)cnt;
                    break;
                case 45:
                    Common.Decode(type, pb, payload);
                    pb.UeLong();
                    FpaCancel = pb.Get1();
                    if (FpaCancel == 0)
                    {
                        FpaType = pb.Get(7);
                        pb.Get1();
                        FpaInterpretation = pb.Get(6);
                    }
                    break;
                case 147:
                    if (size < 1) return false;
                    AltTransferPresent = true;
                    AltTransfer = payload[0];
                    break;
                default:
                    if (!Common.Decode(type, pb, payload)) return false;
                    break;
            }
            pos += size;
        }
        return ok;
    }

    /// <summary>ff_h264_sei_stereo_mode.</summary>
    public string? StereoMode
    {
        get
        {
            if (FpaCancel == 1) return "mono";
            if (FpaCancel != 0) return null;
            bool rl = FpaInterpretation == 2;
            return FpaType switch
            {
                0 => rl ? "checkerboard_rl" : "checkerboard_lr",
                1 => rl ? "col_interleaved_rl" : "col_interleaved_lr",
                2 => rl ? "row_interleaved_rl" : "row_interleaved_lr",
                3 => rl ? "right_left" : "left_right",
                4 => rl ? "bottom_top" : "top_bottom",
                5 => rl ? "block_rl" : "block_lr",
                _ => "mono",
            };
        }
    }
}

/// <summary>H264PredWeightTable, flattened.</summary>
public sealed class H264PredWeight
{
    public int UseWeight;
    public bool UseWeightChroma;
    public int LumaLog2Denom, ChromaLog2Denom;
    public readonly int[] LumaFlag = new int[2], ChromaFlag = new int[2];
    /// <summary>[(ref * 2 + list) * 2 + (0 weight, 1 offset)]</summary>
    public readonly int[] Luma = new int[48 * 4];
    /// <summary>[((ref * 2 + list) * 2 + plane) * 2 + (0 weight, 1 offset)]</summary>
    public readonly int[] Chroma = new int[48 * 8];
    /// <summary>[(ref0 * 48 + ref1) * 2 + mb_y &amp; 1]</summary>
    public readonly short[] Implicit = new short[48 * 48 * 2];

    public void CopyFrom(H264PredWeight s)
    {
        (UseWeight, UseWeightChroma, LumaLog2Denom, ChromaLog2Denom) = (s.UseWeight, s.UseWeightChroma, s.LumaLog2Denom, s.ChromaLog2Denom);
        for (int i = 0; i < 2; i++) (LumaFlag[i], ChromaFlag[i]) = (s.LumaFlag[i], s.ChromaFlag[i]);
        if (UseWeight == 2) s.Implicit.CopyTo(Implicit, 0);
        else if (UseWeight != 0 || UseWeightChroma)
        {
            s.Luma.CopyTo(Luma, 0);
            s.Chroma.CopyTo(Chroma, 0);
        }
    }

    /// <summary>ff_h264_pred_weight_table. <paramref name="b"/>: B slice.</summary>
    public bool Parse(ref H264Bits gb, H264Sps sps, int refCount0, int refCount1, bool b, bool frame)
    {
        UseWeight = 0;
        UseWeightChroma = false;
        LumaLog2Denom = gb.Ue31();
        if ((uint)LumaLog2Denom > 7) LumaLog2Denom = 0;
        int lumaDef = 1 << LumaLog2Denom, chromaDef = 0;
        bool chroma = sps.ChromaFormatIdc != 0;
        if (chroma)
        {
            ChromaLog2Denom = gb.Ue31();
            if ((uint)ChromaLog2Denom > 7) ChromaLog2Denom = 0;
            chromaDef = 1 << ChromaLog2Denom;
        }
        for (int list = 0; list < 2; list++)
        {
            LumaFlag[list] = ChromaFlag[list] = 0;
            int count = list == 0 ? refCount0 : refCount1;
            for (int i = 0; i < count; i++)
            {
                var l = Luma.AsSpan((i * 2 + list) * 2, 2);
                var c = Chroma.AsSpan((i * 2 + list) * 4, 4);
                if (gb.Get1() != 0)
                {
                    l[0] = gb.Se();
                    l[1] = gb.Se();
                    if ((sbyte)l[0] != l[0] || (sbyte)l[1] != l[1]) return false;
                    if (l[0] != lumaDef || l[1] != 0) UseWeight = LumaFlag[list] = 1;
                }
                else (l[0], l[1]) = (lumaDef, 0);
                if (chroma)
                {
                    if (gb.Get1() != 0)
                    {
                        for (int j = 0; j < 2; j++)
                        {
                            int w = gb.Se(), o = gb.Se();
                            (c[j * 2], c[j * 2 + 1]) = (w, o);
                            if ((sbyte)w != w || (sbyte)o != o)
                            {
                                (c[j * 2], c[j * 2 + 1]) = (chromaDef, 0);
                                return false;
                            }
                            if (w != chromaDef || o != 0)
                            {
                                UseWeightChroma = true;
                                ChromaFlag[list] = 1;
                            }
                        }
                    }
                    else
                    {
                        c[0] = c[2] = chromaDef;
                        c[1] = c[3] = 0;
                    }
                }
                if (frame && i < 16) // MBAFF
                {
                    for (int k = 0; k < 2; k++)
                    {
                        l.CopyTo(Luma.AsSpan(((16 + 2 * i + k) * 2 + list) * 2, 2));
                        if (chroma) c.CopyTo(Chroma.AsSpan(((16 + 2 * i + k) * 2 + list) * 4, 4));
                    }
                }
            }
            if (!b) break;
        }
        if (UseWeightChroma) UseWeight = 1;
        return true;
    }
}

/// <summary>H264POCContext.</summary>
public struct H264Poc
{
    public int PocLsb, PocMsb, DeltaPocBottom, DeltaPoc0, DeltaPoc1, FrameNum;
    public int PrevPocMsb, PrevPocLsb, FrameNumOffset, PrevFrameNumOffset, PrevFrameNum;

    /// <summary>ff_h264_init_poc.</summary>
    public bool Init(Span<int> picFieldPoc, out int picPoc, H264Sps sps, int structure, int nalRefIdc)
    {
        picPoc = 0;
        int maxFrameNum = 1 << sps.Log2MaxFrameNum;
        long f0, f1;
        FrameNumOffset = PrevFrameNumOffset;
        if (FrameNum < PrevFrameNum) FrameNumOffset += maxFrameNum;
        if (sps.PocType == 0)
        {
            int maxLsb = 1 << sps.Log2MaxPocLsb;
            if (PrevPocLsb < 0) PrevPocLsb = PocLsb;
            if (PocLsb < PrevPocLsb && PrevPocLsb - PocLsb >= maxLsb / 2) PocMsb = PrevPocMsb + maxLsb;
            else if (PocLsb > PrevPocLsb && PrevPocLsb - PocLsb < -maxLsb / 2) PocMsb = PrevPocMsb - maxLsb;
            else PocMsb = PrevPocMsb;
            f0 = f1 = PocMsb + PocLsb;
            if (structure == Pict.Frame) f1 += DeltaPocBottom;
        }
        else if (sps.PocType == 1)
        {
            int abs = sps.PocCycleLength != 0 ? FrameNumOffset + FrameNum : 0;
            if (nalRefIdc == 0 && abs > 0) abs--;
            long perCycle = 0, expected = 0;
            foreach (int o in sps.OffsetForRefFrame) perCycle += o;
            if (abs > 0)
            {
                int cycles = (abs - 1) / sps.PocCycleLength, inCycle = (abs - 1) % sps.PocCycleLength;
                expected = cycles * perCycle;
                for (int i = 0; i <= inCycle; i++) expected += sps.OffsetForRefFrame[i];
            }
            if (nalRefIdc == 0) expected += sps.OffsetForNonRefPic;
            f0 = expected + DeltaPoc0;
            f1 = f0 + sps.OffsetForTopToBottomField;
            if (structure == Pict.Frame) f1 += DeltaPoc1;
        }
        else
        {
            int poc = 2 * (FrameNumOffset + FrameNum);
            if (nalRefIdc == 0) poc--;
            f0 = f1 = poc;
        }
        if (f0 != (int)f0 || f1 != (int)f1) return false;
        if (structure != Pict.Bottom) picFieldPoc[0] = (int)f0;
        if (structure != Pict.Top) picFieldPoc[1] = (int)f1;
        picPoc = Math.Min(picFieldPoc[0], picFieldPoc[1]);
        return true;
    }
}

internal static class H264ParseUtil
{
    /// <summary>ff_h264_parse_ref_count. <paramref name="type"/>: 1 I, 2 P, 3 B.</summary>
    public static bool ParseRefCount(out int listCount, out int count0, out int count1, ref H264Bits gb, H264Pps pps, int type, int structure)
    {
        listCount = count0 = count1 = 0;
        if (type == 1) return true;
        (count0, count1) = (pps.RefCount0, pps.RefCount1);
        uint max = structure == Pict.Frame ? 15u : 31u;
        if (gb.Get1() != 0)
        {
            count0 = gb.Ue() + 1;
            count1 = type == 3 ? gb.Ue() + 1 : 1;
        }
        int lists = type == 3 ? 2 : 1;
        if ((uint)(count0 - 1) > max || (lists == 2 && (uint)(count1 - 1) > max))
        {
            count0 = count1 = 0;
            return false;
        }
        if ((uint)(count1 - 1) > max) count1 = 0;
        listCount = lists;
        return true;
    }

    private static bool DecodeExtradataPs(ReadOnlySpan<byte> data, H264ParamSets ps, bool isAvc)
    {
        using var pkt = new H264Packet();
        if (!pkt.Split(data, isAvc, 2)) return true;
        for (int i = 0; i < pkt.Count; i++)
        {
            ref var nal = ref pkt.Nals[i];
            if (nal.Type == NalType.Sps)
            {
                if (!DecodeSpsNal(pkt, nal, data, ps)) return false;
            }
            else if (nal.Type == NalType.Pps)
            {
                var gb = pkt.Payload(nal);
                if (!ps.DecodePps(ref gb)) return false;
            }
        }
        return true;
    }

    /// <summary>The three-stage SPS decode: normal, unescaped raw NAL, then ignoring truncation.</summary>
    public static bool DecodeSpsNal(H264Packet pkt, in H264Nal nal, ReadOnlySpan<byte> packet, H264ParamSets ps, uint codecTag = 0)
    {
        var gb = pkt.Payload(nal);
        if (ps.DecodeSps(ref gb, false, codecTag)) return true;
        var raw = new byte[nal.RawSize + 256];
        packet.Slice(nal.RawOffset, nal.RawSize).CopyTo(raw);
        var rb = new H264Bits(raw, 1, (nal.RawSize - 1) * 8);
        if (ps.DecodeSps(ref rb, false, codecTag)) return true;
        gb = pkt.Payload(nal);
        return ps.DecodeSps(ref gb, true, codecTag);
    }

    private static bool DecodeExtradataPsMp4(ReadOnlySpan<byte> buf, H264ParamSets ps, bool explode)
    {
        if (DecodeExtradataPs(buf, ps, true)) return true;
        if (explode || buf.Length / 2 >= (short.MaxValue - 64) / 3) return false;
        // invalid samples store the parameter sets unescaped: escape and retry
        var esc = new List<byte>(buf.Length * 3 / 2 + 8);
        for (int i = 0; i < buf.Length;)
        {
            if (buf.Length - i >= 3 && buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] <= 3)
            {
                esc.AddRange([0, 0, 3]);
                i += 2;
            }
            else esc.Add(buf[i++]);
        }
        var e = esc.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(e, (ushort)(e.Length - 2));
        DecodeExtradataPs(e, ps, true);
        return true;
    }

    /// <summary>ff_h264_decode_extradata.</summary>
    public static bool DecodeExtradata(ReadOnlySpan<byte> d, H264ParamSets ps, ref bool isAvc, ref int nalLengthSize, bool explode = false)
    {
        if (d.IsEmpty) return false;
        if (d[0] != 1)
        {
            isAvc = false;
            return DecodeExtradataPs(d, ps, false);
        }
        isAvc = true;
        if (d.Length < 7) return false;
        int p = 6;
        for (int pass = 0; pass < 2; pass++)
        {
            int cnt = pass == 0 ? d[5] & 0x1f : p < d.Length ? d[p++] : 0;
            for (int i = 0; i < cnt; i++)
            {
                if (d.Length - p < 2) return false;
                int size = BinaryPrimitives.ReadUInt16BigEndian(d[p..]) + 2;
                if (size > d.Length - p) return false;
                if (!DecodeExtradataPsMp4(d.Slice(p, size), ps, explode) && explode) return false;
                p += size;
            }
        }
        nalLengthSize = (d[4] & 3) + 1;
        return true;
    }

    /// <summary>is_avcc_extradata.</summary>
    public static bool IsAvccExtradata(ReadOnlySpan<byte> buf)
    {
        int p = 6, cnt = buf[5] & 0x1f;
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 1)
            {
                if (p >= buf.Length) return false;
                cnt = buf[p++];
            }
            if (cnt == 0) return false;
            while (cnt-- > 0)
            {
                if (buf.Length - p < 3) return false;
                int size = BinaryPrimitives.ReadUInt16BigEndian(buf[p..]) + 2;
                if (size > buf.Length - p || (buf[p + 2] & 0x9F) != (pass == 0 ? 7 : 8)) return false;
                p += size;
            }
        }
        return true;
    }
}
