// Part of the port of libavcodec/mjpegdec.c (LGPL-2.1-or-later). C has no threads for MJPEG.
using System.Buffers.Binary;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

/// <summary>
/// The MJPEG decoder keeps its tables and everything it learnt from other markers for the packets that follow. That makes no difference as
/// long as all packets have the same headers, apart from the values in the quantisation tables, which each one replaces.
/// </summary>
internal sealed class MjpegAnalyzer(CodecParameters par) : IPacketAnalyzer
{
    private readonly int _height = par.Height;
    private byte[] _reference = [], _headers = new byte[1024];
    private int _referenceSize = -1, _size;

    public bool IsIndependent(Packet packet)
    {
        if (packet.Size == 0) return true;
        if (!Scan(packet.Data)) return false;
        var headers = _headers.AsSpan(0, _size);
        if (_referenceSize >= 0) return headers.SequenceEqual(_reference.AsSpan(0, _referenceSize));
        _reference = headers.ToArray();
        _referenceSize = _size;
        return true;
    }

    private Span<byte> Append(int n)
    {
        if (_size + n > _headers.Length) Array.Resize(ref _headers, Math.Max(2 * _headers.Length, _size + n));
        _size += n;
        return _headers.AsSpan(_size - n, n);
    }

    /// <summary>Collects the header segments; false if the packet is not one or two baseline pictures with all fields.</summary>
    private bool Scan(ReadOnlySpan<byte> d)
    {
        _size = 0;
        int pictures = 0;
        bool header = false, small = false;
        while (true)
        {
            int i = d.IndexOf((byte)0xFF);
            if (i < 0 || i + 1 >= d.Length) break;
            int code = d[i + 1];
            if (code == 0xFF) { d = d[(i + 1)..]; continue; }
            d = d[(i + 2)..];
            if (code is 0 or (>= 0xD0 and <= 0xD7) or 0xD9) continue;
            if (code == 0xD8) { header = true; Append(1)[0] = 0xD8; continue; }
            if (!header || code < 0xC0 || d.Length < 2) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(d);
            if (length < 2 || length > d.Length) return false;
            var s = Append(length + 1);
            s[0] = (byte)code;
            d[..length].CopyTo(s[1..]);
            d = d[length..];
            switch (code)
            {
                case 0xC0:
                    if (length < 8) return false;
                    small |= BinaryPrimitives.ReadUInt16BigEndian(s[4..]) < _height * 3L / 4;
                    pictures++;
                    break;
                case 0xDB:
                    for (int at = 3; at < s.Length;)
                    {
                        int n = 64 << (s[at] >> 4 & 1);
                        if (s[at] > 0x13 || s.Length - at - 1 < n) return false;
                        s.Slice(at + 1, n).Clear();
                        at += n + 1;
                    }
                    break;
                case 0xDA: header = false; break;
                case 0xC4 or 0xDD or 0xFE or (>= 0xE0 and <= 0xEF): break;
                default: return false;
            }
        }
        return pictures == 1 && !small || pictures == 2;
    }
}
