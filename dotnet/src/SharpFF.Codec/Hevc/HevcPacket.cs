// Port of the HEVC parts of libavcodec/h2645_parse.c, hevc/parse.c and hevc/sei.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec.H264;

namespace SharpFF.Codec.Hevc;

internal struct HevcNal
{
    public int Type, LayerId, TemporalId;
    /// <summary>Unescaped NAL, header included, in <see cref="HevcPacket.Rbsp"/>.</summary>
    public int Offset, Size, SizeBits;
    /// <summary>The escaped NAL in the packet.</summary>
    public int RawOffset, RawSize;
    /// <summary>The eight bytes that follow <see cref="End"/> in memory in C.</summary>
    public ulong Tail;
    /// <summary>Position after the last byte with payload bits, where the CABAC decoder of C stops to advance.</summary>
    public readonly int End => Offset + ((SizeBits + 7) >> 3);
}

/// <summary>H2645Packet for HEVC.</summary>
internal sealed class HevcPacket : IDisposable
{
    /// <summary>
    /// Bytes after every unit. CABAC decoding of a damaged slice runs on, and C then fetches the same two bytes, those at the first even address
    /// after the end, again and again; <see cref="FillTail"/> repeats them here.
    /// </summary>
    internal const int Padding = 8192;
    public HevcNal[] Nals = new HevcNal[16];
    public int Count;
    public byte[] Rbsp = [];
    /// <summary>For parsers: no slice data is decoded, so the units need no long tail.</summary>
    public bool HeadersOnly { get; init; }

    /// <summary>Reader positioned after the two byte NAL header.</summary>
    public H264Bits Payload(in HevcNal n) => new(Rbsp, n.Offset + 2, n.SizeBits - 16, true);

    public ReadOnlySpan<byte> Raw(in HevcNal n) => Rbsp.AsSpan(n.Offset, (n.SizeBits + 7) >> 3);

    private static int BitLength(ReadOnlySpan<byte> nal, bool skipTrailingZeros)
    {
        int size = nal.Length;
        while (skipTrailingZeros && size > 0 && nal[size - 1] == 0) size--;
        if (size == 0) return 0;
        if (size <= 2) return nal.Length < 2 ? -1 : 16;
        int v = nal[size - 1];
        return size * 8 - (v != 0 ? BitOperations.TrailingZeroCount(v) + 1 : 0);
    }

    private void Reserve(int used, int size)
    {
        if (Rbsp.Length >= size) return;
        var bigger = ArrayPool<byte>.Shared.Rent(size + size / 2);
        Rbsp.AsSpan(0, used).CopyTo(bigger);
        if (Rbsp.Length > 0) ArrayPool<byte>.Shared.Return(Rbsp);
        Rbsp = bigger;
    }

    /// <summary>Headers read past the end as well, so <see cref="FillTail"/> has to wait until the slice data is decoded.</summary>
    private void SetTail(ref HevcNal n) => n.Tail = BinaryPrimitives.ReadUInt64LittleEndian(Rbsp.AsSpan(n.End));

    /// <summary>Writes what C reads after <paramref name="end"/> if the first two byte fetch is at <paramref name="fetch"/> (even) or later.</summary>
    public static void FillTail(byte[] rbsp, int end, ulong following, int fetch)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(rbsp.AsSpan(end), following);
        fetch = Math.Max(fetch, (end + 1) & ~1);
        var tail = rbsp.AsSpan(fetch, end + Padding - fetch);
        if ((tail[0] | tail[1]) == 0) tail.Clear();
        else for (int n = 2; n < tail.Length; n *= 2) tail[..Math.Min(n, tail.Length - n)].CopyTo(tail[n..]);
    }

    /// <summary>ff_h2645_packet_split.</summary>
    public bool Split(ReadOnlySpan<byte> buf, bool isNalff, int nalLengthSize)
    {
        Count = 0;
        if (buf.Length > 200 << 20) return false;
        int padding = HeadersOnly ? 64 : Padding;
        int next = isNalff ? 0 : buf.Length, used = 0, pos = 0;
        // size of rbsp_buffer in C, which holds only the units with escapes, and the last such unit with the zeros that follow it there
        int rbspSize = 0, escapedNal = -1, escapedZeros = 0;
        Reserve(0, buf.Length + 1024);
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
                    int i = buf[pos..next].IndexOf("\0\0\x01"u8);
                    int limit = next - pos - 3;
                    pos += (i < 0 || i > limit ? limit : i) + 3;
                }
                if (pos >= buf.Length) return Count > 0;
                if (pos >= next)
                {
                    pos = next;
                    continue;
                }
                extract = next - pos;
            }

            Reserve(used, used + extract + 2 * padding + 2);
            int start = pos, consumed = H264Packet.ExtractRbsp(buf.Slice(pos, extract), Rbsp.AsSpan(used), out int size);
            // C decodes units without escapes in place; the offset here gets the parity of the address there
            bool escaped = size != consumed;
            if (((used ^ (escaped ? rbspSize : pos)) & 1) != 0)
            {
                Rbsp.AsSpan(used, size).CopyTo(Rbsp.AsSpan(used + 1));
                used++;
            }
            pos += consumed;
            var tail = Rbsp.AsSpan(used + size, padding);
            tail[..8].Clear();
            if (!escaped) buf.Slice(start + size, Math.Min(8, buf.Length - start - size)).CopyTo(tail);
            else
            {
                rbspSize += consumed;
                if (escapedNal >= 0 && escapedZeros < 8)
                {
                    // this unit overwrites the zeros after the previous one
                    ref var last = ref Nals[escapedNal];
                    int at = last.Offset + last.Size;
                    Rbsp.AsSpan(at, 8).Clear();
                    Rbsp.AsSpan(used, Math.Min(size, 8 - escapedZeros)).CopyTo(Rbsp.AsSpan(at + escapedZeros));
                    SetTail(ref last);
                }
                escapedNal = -1;
            }
            bool skipZeros = !(buf.Length - pos >= 4 && BinaryPrimitives.ReadUInt32BigEndian(buf[pos..]) == 0x1E0);
            int bits = BitLength(Rbsp.AsSpan(used, size), skipZeros);
            if (size <= 0 || bits <= 0) continue;
            int hdr = Rbsp[used] << 8 | Rbsp[used + 1];
            if ((hdr & 0x8000) != 0 || (hdr & 7) == 0) continue;
            var nal = new HevcNal { Type = hdr >> 9, LayerId = hdr >> 3 & 63, TemporalId = (hdr & 7) - 1, Offset = used, Size = size, SizeBits = bits, RawOffset = start, RawSize = consumed };
            // HEVC_MAX_NUH_LAYER_ID: reserved, to be ignored
            if (nal.LayerId == 63) continue;
            used += size + padding;
            if (Count == Nals.Length) Array.Resize(ref Nals, Count * 2);
            SetTail(ref nal);
            Nals[Count++] = nal;
            if (escaped) (escapedNal, escapedZeros) = (Count - 1, consumed - size);
        }
        return true;
    }

    public void Dispose()
    {
        if (Rbsp.Length > 0) ArrayPool<byte>.Shared.Return(Rbsp);
        Rbsp = [];
    }
}

/// <summary>HEVCSEI, limited to the messages that influence decoding or frame properties.</summary>
internal sealed class HevcSei
{
    public const int StructTop = 1, StructBottom = 2, StructDoubling = 7, StructTripling = 8;

    public int PictureStruct;
    public bool HasRecoveryPoc;
    public int RecoveryPocCnt;
    public int ActiveSpsId;
    public bool AltTransferPresent;
    public int AltTransfer;
    public readonly CommonSei Common = new(true);
    /// <summary>HEVCSEITDRDI: the first pair of views, if there was a message.</summary>
    public (int Left, int Right)? RefDisplay;
    /// <summary>The last complete message as AV3DReferenceDisplaysInfo.</summary>
    public byte[]? RefDisplaysInfo;
    public bool HashIsMd5;
    /// <summary>MD5 of the three planes.</summary>
    public readonly byte[] Md5 = new byte[48];

    /// <summary>ff_hevc_reset_sei keeps the messages that persist.</summary>
    public void Reset()
    {
        Common.Reset();
        TimecodePresent = false;
    }

    /// <summary>The time code message; values that a message leaves out keep the ones of the last.</summary>
    public bool TimecodePresent;
    public int TimecodeCount;
    public readonly (bool Drop, int Hours, int Minutes, int Seconds, int Frame)[] Timecodes = new (bool, int, int, int, int)[3];

    /// <summary>decode_nal_sei_timecode.</summary>
    private void DecodeTimecode(H264Bits gb)
    {
        TimecodeCount = gb.Get(2);
        for (int i = 0; i < TimecodeCount; i++)
        {
            if (gb.Get1() == 0) continue;
            ref var tc = ref Timecodes[i];
            gb.Get(6);
            bool full = gb.Get1() != 0;
            gb.Get1();
            tc.Drop = gb.Get1() != 0;
            tc.Frame = gb.Get(9);
            if (full || gb.Get1() != 0)
            {
                tc.Seconds = Math.Min(gb.Get(6), 59);
                if (full || gb.Get1() != 0)
                {
                    tc.Minutes = Math.Min(gb.Get(6), 59);
                    if (full || gb.Get1() != 0) tc.Hours = Math.Min(gb.Get(5), 23);
                }
            }
            gb.Skip(gb.Get(5));
        }
        TimecodePresent = true;
    }

    /// <summary>ff_hevc_decode_nal_sei; false on invalid data.</summary>
    public bool Decode(H264Bits gb, HevcParamSets ps, bool prefix)
    {
        int pos = gb.Pos >> 3, end = pos + Math.Max(gb.Left, 0) / 8;
        byte[] b = gb.Buf;
        do
        {
            int type = 0, size = 0, v = 0xFF;
            while (v == 0xFF)
            {
                if (end - pos < 2) return false;
                type += v = b[pos++];
            }
            v = 0xFF;
            while (v == 0xFF)
            {
                if (end - pos < 1 + size) return false;
                size += v = b[pos++];
            }
            if (end - pos < size) return false;
            if (prefix && !DecodePrefix(type, new H264Bits(b, pos, size * 8), b.AsSpan(pos, size), ps)) return false;
            if (!prefix && type == 132) DecodeHash(b.AsSpan(pos, size));
            pos += size;
        } while (end - pos > 0);
        return true;
    }

    /// <summary>decode_nal_sei_decoded_picture_hash.</summary>
    private void DecodeHash(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 0 && payload[0] != 0) return; // CRC and checksum are not verified
        HashIsMd5 = true;
        if (payload.Length == 0) return;
        var md5 = payload.Slice(1, Math.Min(48, payload.Length - 1));
        md5.CopyTo(Md5);
    }

    /// <summary>decode_nal_sei_3d_reference_displays_info; a damaged message can change the views before it is rejected.</summary>
    private bool DecodeReferenceDisplays(H264Bits gb)
    {
        int width = gb.Ue(), distance = 0;
        if ((uint)width > 31) return false;
        bool hasDistance = gb.Get1() != 0;
        if (hasDistance && (uint)(distance = gb.Ue()) > 31) return false;
        int n = gb.Ue();
        if ((uint)n > 31) return false;
        RefDisplay ??= default((int, int));
        const int Offset = 24, Size = 12;
        var info = new byte[Offset + (n + 1) * Size];
        (info[0], info[1], info[2], info[3], info[8], info[16]) = ((byte)width, (byte)(hasDistance ? 1 : 0), (byte)distance, (byte)(n + 1), Offset, Size);
        for (int i = 0; i <= n; i++)
        {
            var views = ((int)(ushort)gb.Ue(), (int)(ushort)gb.Ue());
            if (i == 0) RefDisplay = views;
            var d = info.AsSpan(Offset + i * Size, Size);
            BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)views.Item1);
            BinaryPrimitives.WriteUInt16LittleEndian(d[2..], (ushort)views.Item2);
            if (!ReadFloat(ref gb, width, d[4..]) || (hasDistance && !ReadFloat(ref gb, distance, d[6..]))) return false;
            d[8] = (byte)gb.Get1();
            if (d[8] != 0) BinaryPrimitives.WriteInt16LittleEndian(d[10..], (short)(gb.Get(10) - 512));
        }
        RefDisplaysInfo = info;
        return true;

        // exponent and the low 8 bits of the mantissa, as the C struct keeps them
        static bool ReadFloat(ref H264Bits gb, int precision, Span<byte> to)
        {
            int exponent = gb.Get(6);
            if (exponent > 62) return false;
            int length = Math.Max(0, exponent == 0 ? precision - 30 : exponent + precision - 31);
            if (length > 32) gb.Skip(length - 32);
            (to[0], to[1]) = ((byte)exponent, length == 0 ? (byte)0 : (byte)gb.GetLong(Math.Min(length, 32)));
            return true;
        }
    }

    private bool DecodePrefix(int type, H264Bits gb, ReadOnlySpan<byte> payload, HevcParamSets ps)
    {
        switch (type)
        {
            case 1:
                if (ps.Sps[ActiveSpsId] is not { } sps) return false;
                if (!sps.FrameFieldInfoPresent) return true;
                PictureStruct = gb.Get(4) switch
                {
                    2 or 10 or 12 => StructBottom,
                    1 or 9 or 11 => StructTop,
                    7 => StructDoubling,
                    8 => StructTripling,
                    _ => 0,
                };
                return true;
            case 6:
                int cnt = gb.Se();
                if (cnt is > short.MaxValue or < short.MinValue) return false;
                RecoveryPocCnt = cnt;
                HasRecoveryPoc = true;
                return true;
            case 129:
                gb.Get(6);
                if (gb.UeLong() > 15) return false;
                uint id = gb.UeLong();
                if (id >= HevcParamSets.MaxSps) return false;
                ActiveSpsId = (int)id;
                return true;
            case 136: DecodeTimecode(gb); return true;
            case 256: DecodeHash(payload); return true; // mismatched value from HM 8.1
            case 176:
                return DecodeReferenceDisplays(gb);
            case 147:
                if (payload.Length < 1) return false;
                AltTransferPresent = true;
                AltTransfer = payload[0];
                return true;
            default:
                return Common.Decode(type, gb, payload);
        }
    }
}

internal static class HevcParseUtil
{
    /// <summary>ff_hevc_is_hvcc.</summary>
    public static bool IsHvcc(ReadOnlySpan<byte> d) => d.Length >= 23 && (d[0] == 1 || (d[0] == 0 && (d[1] != 0 || d[2] > 1)));

    /// <summary>hevc_decode_nal_units; false on an error that the caller has to report.</summary>
    private static bool DecodeNals(HevcPacket pkt, ReadOnlySpan<byte> buf, HevcParamSets ps, HevcSei sei, bool isNalff, int lengthSize, bool dispWin)
    {
        if (!pkt.Split(buf, isNalff, lengthSize)) return !ps.Explode;
        for (int i = 0; i < pkt.Count; i++)
        {
            ref var nal = ref pkt.Nals[i];
            bool ok = nal.Type switch
            {
                NalUnit.Vps => ps.DecodeVps(pkt.Payload(nal), pkt.Raw(nal)) >= 0,
                NalUnit.Sps => ps.DecodeSps(pkt.Payload(nal), pkt.Raw(nal), nal.LayerId, dispWin) >= 0,
                NalUnit.Pps => ps.DecodePps(pkt.Payload(nal), pkt.Raw(nal)) >= 0,
                NalUnit.SeiPrefix or NalUnit.SeiSuffix => sei.Decode(pkt.Payload(nal), ps, nal.Type == NalUnit.SeiPrefix),
                _ => true,
            };
            if (!ok) return !ps.Explode;
        }
        return true;
    }

    /// <summary>ff_hevc_decode_extradata; false on invalid data.</summary>
    public static bool DecodeExtradata(ReadOnlySpan<byte> data, HevcParamSets ps, HevcSei sei, ref bool isNalff, ref int nalLengthSize, bool dispWin)
    {
        using var pkt = new HevcPacket();
        if (!IsHvcc(data))
        {
            isNalff = false;
            return DecodeNals(pkt, data, ps, sei, false, nalLengthSize, dispWin);
        }
        isNalff = true;
        int lengthSize = (data[21] & 3) + 1, arrays = data[22], pos = 23;
        nalLengthSize = 2;
        for (int i = 0; i < arrays; i++)
        {
            if (data.Length - pos < 3) break; // zeros are read past the end
            int count = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 1)..]);
            pos += 3;
            for (int j = 0; j < count; j++)
            {
                int size = (data.Length - pos < 2 ? 0 : BinaryPrimitives.ReadUInt16BigEndian(data[pos..])) + 2;
                if (data.Length - pos < size) return false;
                if (!DecodeNals(pkt, data.Slice(pos, size), ps, sei, true, 2, dispWin)) return false;
                pos += size;
            }
        }
        nalLengthSize = lengthSize;
        return true;
    }
}
