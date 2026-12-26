// Port of the user data and closed caption parsing of libavcodec/mpeg12dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    private const int A53MaxCcCount = 2000;
    private const int CcA53 = 1, CcScte20 = 2, CcDvd = 3, CcDish = 4;

    /// <summary>mpeg_decode_user_data.</summary>
    private void DecodeUserData(ReadOnlySpan<byte> p)
    {
        if (p.Length > 29 && p[..28].IndexOf("\0TMPGEXS\0"u8) >= 0) _tmpgexs = true;
        if (p.StartsWith("DTG1"u8) && p.Length >= 5)
        {
            int flags = p[4], pos = (flags & 0x80) != 0 ? 7 : 5;
            if ((flags & 0x40) != 0 && p.Length > pos) _afd = p[pos] & 0x0f;
        }
        else if (p.Length >= 6 && p.StartsWith("JP3D\x03"u8))
        {
            int type = (p[5] & 0x7F) switch { 0x03 => 1, 0x04 => 2, 0x08 => 0, 0x23 => 5, _ => -1 };
            if (type >= 0) _stereo3d = type;
        }
        else DecodeCaptions(p);
    }

    /// <summary>mpeg_decode_a53_cc: collects captions of all known formats as A/53 cc_data triplets.</summary>
    private void DecodeCaptions(ReadOnlySpan<byte> p)
    {
        bool Allowed(int format) => _ccFormat == 0 || _ccFormat == format;
        Span<byte> cap;
        if (Allowed(CcA53) && p.Length >= 6 && p.StartsWith("GA94\x03"u8) && (p[5] & 0x40) != 0)
        {
            int count = p[5] & 0x1f;
            if (count > 0 && p.Length >= 7 + count * 3 && Grow(count * 3, CcA53, out cap)) p.Slice(7, count * 3).CopyTo(cap);
        }
        else if (Allowed(CcScte20) && p.Length >= 2 && p[0] == 3 && (p[1] & 0x7f) == 1)
        {
            var br = new BitReader(p[2..]);
            int count = (int)br.Read(5);
            if (count == 0 || !Grow(count * 3, CcScte20, out cap)) return;
            for (int i = 0; i < count && br.BitsLeft >= 26; i++)
            {
                br.Skip(2); // priority
                int field = (int)br.Read(2);
                br.Skip(5); // line_offset
                int cc1 = (int)br.Read(8), cc2 = (int)br.Read(8);
                br.Skip(1);
                if (field == 0) continue; // forbidden
                bool second = field == 2;
                if (!_topFieldFirst) second = !second;
                cap[i * 3] = (byte)(second ? 5 : 4);
                cap[i * 3 + 1] = Reverse(cc1);
                cap[i * 3 + 2] = Reverse(cc2);
            }
        }
        else if (Allowed(CcDvd) && p.Length >= 11 && p.StartsWith((ReadOnlySpan<byte>)[(byte)'C', (byte)'C', 0x01, 0xf8]))
        {
            int count = 0;
            for (int i = 5; i + 6 <= p.Length && (p[i] & 0xfe) == 0xfe; i += 6) count++;
            if (count == 0 || !Grow(count * 6, CcDvd, out cap)) return;
            bool field1 = (p[4] & 0x80) != 0;
            for (int i = 0; i < count; i++)
            {
                var s = p.Slice(5 + i * 6, 6);
                var d = cap.Slice(i * 6, 6);
                s.CopyTo(d);
                d[0] = (byte)(s[0] == 0xff && field1 ? 0xfc : 0xfd);
                d[3] = (byte)(s[3] == 0xff && !field1 ? 0xfc : 0xfd);
            }
        }
        else if (Allowed(CcDish) && p.Length >= 12 && p[0] == 5 && p[1] == 2)
        {
            int type = p[7];
            p = p[8..];
            if (type == 5 && p.Length >= 7)
            {
                type = p[6];
                p = p[7..];
            }
            int count = 0;
            byte c0 = 0, c1 = 0, c2 = 0, c3 = 0;
            if (type == 2 && p.Length >= 4)
            {
                (count, c0, c1) = (1, p[1], p[2]);
                if (p[3] == 4 && (c0 & 0x7f) < 32) (count, c2, c3) = (2, c0, c1); // repeated control code
            }
            else if (type == 4 && p.Length >= 5) (count, c0, c1, c2, c3) = (2, p[1], p[2], p[3], p[4]);
            if (count == 0 || !Grow(count * 3, CcDish, out cap)) return;
            const byte header = 0xf8 | 0x04;
            (cap[0], cap[1], cap[2]) = (header, c0, c1);
            if (count == 2) (cap[3], cap[4], cap[5]) = (header, c2, c3);
        }
    }

    private static byte Reverse(int b)
    {
        int r = 0;
        for (int i = 0; i < 8; i++) r |= (b >> i & 1) << (7 - i);
        return (byte)r;
    }

    private bool Grow(int size, int format, out Span<byte> added)
    {
        added = default;
        int old = _a53.Length;
        if (old + size > 3 * A53MaxCcCount) return false;
        Array.Resize(ref _a53, old + size);
        added = _a53.AsSpan(old);
        if (_ccFormat == 0) _ccFormat = format;
        return true;
    }

    private static readonly SideData s_noPanScan = new(SdPanScan, new byte[24]);

    /// <summary>The side data part of mpeg_field_start.</summary>
    private void AttachSideData(Frame f)
    {
        if (_hasDisplayExtension)
        {
            // AVPanScan; all zero in streams without a display extension
            var d = new byte[24];
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), _panWidth);
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), _panHeight);
            for (int i = 0; i < 6; i++) BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(12 + i * 2), _panPosition[i]);
            (f.SideData ??= []).Add(new(SdPanScan, d));
        }
        else (f.SideData ??= []).Add(s_noPanScan);
        if (_a53.Length > 0)
        {
            (f.SideData ??= []).Add(new(SdA53Cc, _a53));
            _a53 = [];
        }
        if (_stereo3d >= 0)
        {
            (f.SideData ??= []).Add(new(SdStereo3d, BitConverter.GetBytes(_stereo3d)));
            _stereo3d = -1;
        }
        if (_afd >= 0)
        {
            (f.SideData ??= []).Add(new(SdAfd, [(byte)_afd]));
            _afd = -1;
        }
    }
}
