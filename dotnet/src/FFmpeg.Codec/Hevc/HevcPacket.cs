// Port of the HEVC parts of libavcodec/h2645_parse.c, hevc/parse.c and hevc/sei.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using FFmpeg.Codec.H264;

namespace FFmpeg.Codec.Hevc;

internal struct HevcNal
{
    public int Type, LayerId, TemporalId;
    /// <summary>Unescaped NAL, header included, in <see cref="HevcPacket.Rbsp"/>.</summary>
    public int Offset, Size, SizeBits;
    /// <summary>The escaped NAL in the packet.</summary>
    public int RawOffset, RawSize;
}

/// <summary>H2645Packet for HEVC.</summary>
internal sealed class HevcPacket : IDisposable
{
    private const int Padding = 64;
    public HevcNal[] Nals = new HevcNal[16];
    public int Count;
    public byte[] Rbsp = [];

    /// <summary>Reader positioned after the two byte NAL header.</summary>
    public H264Bits Payload(in HevcNal n) => new(Rbsp, n.Offset + 2, n.SizeBits - 16);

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

    /// <summary>ff_h2645_packet_split.</summary>
    public bool Split(ReadOnlySpan<byte> buf, bool isNalff, int nalLengthSize)
    {
        bool ok = SplitNals(buf, isNalff, nalLengthSize);
        // CABAC reads on after the end of truncated slices: that must not depend on what was in the buffer before
        int end = Count > 0 ? Nals[Count - 1].Offset + Nals[Count - 1].Size : 0;
        Rbsp.AsSpan(end).Clear();
        return ok;
    }

    private bool SplitNals(ReadOnlySpan<byte> buf, bool isNalff, int nalLengthSize)
    {
        Count = 0;
        if (buf.Length > 200 << 20) return false;
        int next = isNalff ? 0 : buf.Length, used = 0, pos = 0;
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

            Reserve(used, used + extract + 2 * Padding);
            int consumed = H264Packet.ExtractRbsp(buf.Slice(pos, extract), Rbsp.AsSpan(used), out int size);
            Rbsp.AsSpan(used + size, Padding).Clear();
            int rawOffset = pos;
            pos += consumed;
            bool skipZeros = !(buf.Length - pos >= 4 && BinaryPrimitives.ReadUInt32BigEndian(buf[pos..]) == 0x1E0);
            int bits = BitLength(Rbsp.AsSpan(used, size), skipZeros);
            if (size <= 0 || bits <= 0) continue;
            int hdr = Rbsp[used] << 8 | Rbsp[used + 1];
            if ((hdr & 0x8000) != 0 || (hdr & 7) == 0) continue;
            var nal = new HevcNal { Type = hdr >> 9, LayerId = hdr >> 3 & 63, TemporalId = (hdr & 7) - 1, Offset = used, Size = size, SizeBits = bits, RawOffset = rawOffset, RawSize = consumed };
            // HEVC_MAX_NUH_LAYER_ID: reserved, to be ignored
            if (nal.LayerId == 63) continue;
            used += size + Padding;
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

    /// <summary>ff_hevc_reset_sei keeps the messages that persist.</summary>
    public void Reset() { }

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
            pos += size;
        } while (end - pos > 0);
        return true;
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
            case 147:
                if (payload.Length < 1) return false;
                AltTransferPresent = true;
                AltTransfer = payload[0];
                return true;
            default:
                return true;
        }
    }
}

internal static class HevcParseUtil
{
    /// <summary>ff_hevc_is_hvcc.</summary>
    public static bool IsHvcc(ReadOnlySpan<byte> d) => d.Length >= 23 && (d[0] == 1 || (d[0] == 0 && (d[1] != 0 || d[2] > 1)));

    private static void DecodeNals(HevcPacket pkt, ReadOnlySpan<byte> buf, HevcParamSets ps, HevcSei sei, bool isNalff, int lengthSize, bool dispWin)
    {
        if (!pkt.Split(buf, isNalff, lengthSize)) return;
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
            if (!ok) return;
        }
    }

    /// <summary>ff_hevc_decode_extradata; false on invalid data.</summary>
    public static bool DecodeExtradata(ReadOnlySpan<byte> data, HevcParamSets ps, HevcSei sei, ref bool isNalff, ref int nalLengthSize, bool dispWin)
    {
        using var pkt = new HevcPacket();
        if (!IsHvcc(data))
        {
            isNalff = false;
            DecodeNals(pkt, data, ps, sei, false, nalLengthSize, dispWin);
            return true;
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
                DecodeNals(pkt, data.Slice(pos, size), ps, sei, true, 2, dispWin);
                pos += size;
            }
        }
        nalLengthSize = lengthSize;
        return true;
    }
}
