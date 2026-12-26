// Port of libavcodec/sp5xdec.c, sp5x.h, mjpegbdec.c, bsf/media100_to_mjpegb.c and the THP and SMV parts of mjpegdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg
{
    /// <summary>Codecs that are JPEG with other headers.</summary>
    internal sealed partial class MjpegDecoder
    {
        private bool _mjpegB, _unescaped, _recode;
        private int _smvFrames, _skipToSod;
        private byte[] _recoded = [];

        private void InitVariant()
        {
            _mxPeg = Par.CodecId == CodecId.Mxpeg;
            _mjpegB = Par.CodecId is CodecId.Mjpegb or CodecId.Media100;
            _unescaped = _mjpegB || Par.CodecId == CodecId.Thp;
            _recode = Par.CodecId is CodecId.Sp5x or CodecId.Amv;
            _flipped = Par.CodecId == CodecId.Amv;
            if (Par.CodecId != CodecId.Smvjpeg) return;
            if (Par.ExtraData.Length >= 4) _smvFrames = BinaryPrimitives.ReadInt32LittleEndian(Par.ExtraData);
            if (_smvFrames <= 0) throw SharpFFException.InvalidData("Invalid number of jpeg frames.");
        }

        private ReadOnlyMemory<byte> Prepare(Packet pkt) =>
            _recode ? Recode(pkt.Data) : Par.CodecId == CodecId.Media100 ? Media100ToMjpegB(pkt.Data) : pkt.Memory;

        private Span<byte> Buffer(int size)
        {
            if (_recoded.Length < size) _recoded = new byte[size + size / 8];
            return _recoded;
        }

        /// <summary>sp5x_decode_frame: puts the constant headers in front of the scan.</summary>
        private ReadOnlyMemory<byte> Recode(ReadOnlySpan<byte> buf)
        {
            if (Par.Width == 0 || _codedHeight == 0) throw SharpFFException.InvalidData("no picture size");
            var o = Buffer(2 * buf.Length + 1024);
            int j = 2;
            (o[0], o[1]) = (0xFF, 0xD8);
            DqtHeader.CopyTo(o[j..]);
            QuantFive[..64].CopyTo(o[(j + 5)..]);
            QuantFive[64..].CopyTo(o[(j + 70)..]);
            j += DqtHeader.Length;
            Dht.CopyTo(o[j..]);
            j += Dht.Length;
            Sof.CopyTo(o[j..]);
            BinaryPrimitives.WriteUInt16BigEndian(o[(j + 5)..], (ushort)_codedHeight);
            BinaryPrimitives.WriteUInt16BigEndian(o[(j + 7)..], (ushort)Par.Width);
            j += Sof.Length;
            Sos.CopyTo(o[j..]);
            j += Sos.Length;
            if (Par.CodecId == CodecId.Amv)
                for (int i = 2; i < buf.Length - 2 && j < buf.Length + 1024 - 2; i++) o[j++] = buf[i];
            else
                for (int i = 14; i < buf.Length && j < buf.Length + 1024 - 3; i++)
                {
                    o[j++] = buf[i];
                    if (buf[i] == 0xFF) o[j++] = 0;
                }
            (o[j], o[j + 1]) = (0xFF, 0xD9);
            return _recoded.AsMemory(0, j + 2);
        }

        /// <summary>The media100_to_mjpegb bitstream filter.</summary>
        private ReadOnlyMemory<byte> Media100ToMjpegB(ReadOnlySpan<byte> src)
        {
            int total = src.Length + 1024, w = 0, r = 0, second = 0, next = 0;
            var o = Buffer(total)[..total];
            o.Clear();
            Span<int> dqt = stackalloc int[2], sod = stackalloc int[2], sof = stackalloc int[2], sos = stackalloc int[2];
            for (int field = 0; field < 2; field++)
            {
                if (w + 340 > total) throw SharpFFException.InvalidData("media100 packet too short");
                "mjpg"u8.CopyTo(o[(w + 4)..]);
                w += 40;
                sof[field] = w;
                BinaryPrimitives.WriteUInt16BigEndian(o[w..], 17);
                o[w + 2] = 8;
                BinaryPrimitives.WriteUInt16BigEndian(o[(w + 3)..], (ushort)(_origHeight / 2));
                BinaryPrimitives.WriteUInt16BigEndian(o[(w + 5)..], (ushort)Par.Width);
                ((ReadOnlySpan<byte>)[3, 1, 0x21, 0, 2, 0x11, 1, 3, 0x11, 1]).CopyTo(o[(w + 7)..]);
                w += 17;
                sos[field] = w;
                ((ReadOnlySpan<byte>)[0, 12, 3, 1, 0, 2, 0x11, 3, 0x11, 0, 0, 0]).CopyTo(o[w..]);
                w += 12;
                dqt[field] = w;
                BinaryPrimitives.WriteUInt16BigEndian(o[w..], 132);
                w += 3;
                r = Math.Min(r + 4, src.Length);
                for (int i = 0; i < 129; i++)
                {
                    if (i == 64) { o[w++] = 1; continue; }
                    bool ok = src.Length - r >= 4;
                    o[w++] = ok ? src[r + 3] : (byte)0;
                    r = ok ? r + 4 : src.Length;
                }
                sod[field] = w;
                for (int i = r + 8; next == 0 && i < src.Length - 4; i++)
                    if (BinaryPrimitives.ReadUInt32BigEndian(src[i..]) == 1) next = i;
                r = Math.Min(r + 8, src.Length);
                int n = Math.Min((int)Math.Min((uint)(next - r), (uint)(src.Length - r)), total - w);
                src.Slice(r, n).CopyTo(o[w..]);
                r += n;
                w = Math.Min(w + n + 8, total);
                if (field != 0) continue;
                second = w;
                next = src.Length;
            }
            static void Put(Span<byte> o, int at, int v) => BinaryPrimitives.WriteInt32BigEndian(o[at..], v);
            for (int i = 8; i < 20; i += 4) Put(o, i, second);
            (int a, int b) = (0, second);
            for (int f = 0; f < 2; f++, a = b)
            {
                Put(o, a + 20, dqt[f] - a);
                Put(o, a + 28, sof[f] - a);
                Put(o, a + 32, sos[f] - a);
                Put(o, a + 36, sod[f] - a);
            }
            Put(o, second + 8, w - second);
            Put(o, second + 12, w - second);
            return _recoded.AsMemory(0, w);
        }

        private static int Offset(ReadOnlySpan<byte> h, int at)
        {
            uint v = BinaryPrimitives.ReadUInt32BigEndian(h[at..]);
            if (v < h.Length) return (int)v;
            Log.Warn($"offset {v} is outside of the field of {h.Length} bytes");
            return 0;
        }

        private static void Quiet(Action a)
        {
            try { a(); }
            catch (SharpFFException e) { Log.Error(e.Message); }
        }

        /// <summary>mjpegb_decode_frame; true when a picture is complete.</summary>
        private bool DecodeFields()
        {
            var all = _packet;
            _gotPicture = false;
            int at = 0, sos;
            while (true)
            {
                (_restartInterval, _skipToSod) = (0, 0);
                var field = all[at..];
                var h = field.Span;
                if (h.Length < 40 || !h.Slice(4, 4).SequenceEqual("mjpg"u8)) throw SharpFFException.InvalidData("not mjpeg-b (bad fourcc)");
                uint size = BinaryPrimitives.ReadUInt32BigEndian(h[8..]);
                int second = Offset(h, 16), dqt = Offset(h, 20), dht = Offset(h, 24), sof = Offset(h, 28);
                sos = Offset(h, 32);
                int sod = Offset(h, 36);
                _packet = field;
                if (dqt != 0) { _pos = dqt; Quiet(DecodeDqt); }
                if (dht != 0) { _pos = dht; Quiet(DecodeDht); }
                if (sof != 0) { _pos = sof; DecodeSof(); }
                if (sos != 0)
                {
                    _packet = field[..(int)Math.Min(sos + (long)size, field.Length)];
                    _pos = sos;
                    _skipToSod = sod - sos - (Rest.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(Rest) : 0);
                    Quiet(DecodeSos);
                }
                if (_interlaced)
                {
                    _bottomField = !_bottomField;
                    if (_bottomField != _interlacePolarity && second != 0 && at == 0) { at = second; continue; }
                }
                break;
            }
            if (!_gotPicture || sos == 0) { Log.Warn("no picture"); return false; }
            _gotPicture = false;
            return true;
        }

        /// <summary>The image data is not escaped: copies it behind a padding.</summary>
        private byte[] Raw(ReadOnlySpan<byte> src)
        {
            if (_scanData.Length < src.Length + 32) _scanData = new byte[src.Length + src.Length / 8 + 64];
            src.CopyTo(_scanData);
            _scanData.AsSpan(src.Length, 32).Clear();
            return _scanData;
        }

        /// <summary>SMV stacks several pictures in one JPEG.</summary>
        private void OutputParts(Frame f)
        {
            var desc = PixelFormats.Get(f.PixelFormat);
            int h = Par.Height;
            long duration = f.Duration / _smvFrames;
            for (int i = 0; i < _smvFrames; i++)
            {
                var o = NewFrame();
                o.AllocVideo(f.PixelFormat, f.Width, h, pool: Pictures);
                ImageUtil.SetProps(o, Par);
                ImageUtil.SetIntra(o);
                (o.Pts, o.PktDts, o.Duration) = (f.Pts == FFConst.NoPts ? f.Pts : f.Pts + i * duration, f.PktDts, duration);
                for (int p = 0; p < f.PlaneCount; p++)
                {
                    int n = desc.LineSize(p, f.Width), top = i * h >> (p is 1 or 2 ? desc.Log2ChromaH : 0);
                    for (int y = 0; y < desc.PlaneHeight(p, h); y++) f.Row(p, y + top, n).CopyTo(o.Row(p, y, n));
                }
                Output(o);
            }
            f.Dispose();
        }

        private static ReadOnlySpan<byte> DqtHeader =>
        [
            0xFF, 0xDB, 0x00, 0x84, 0x00, 0x05, 0x03, 0x04, 0x04, 0x04, 0x03, 0x05, 0x04, 0x04, 0x04, 0x06, 0x05, 0x05, 0x06, 0x08, 0x0D, 0x08, 0x08, 0x07,
            0x07, 0x08, 0x10, 0x0C, 0x0C, 0x0A, 0x0D, 0x14, 0x11, 0x15, 0x14, 0x13, 0x11, 0x13, 0x13, 0x16, 0x18, 0x1F, 0x1A, 0x16, 0x17, 0x1E, 0x17, 0x13,
            0x13, 0x1B, 0x25, 0x1C, 0x1E, 0x20, 0x21, 0x23, 0x23, 0x23, 0x15, 0x1A, 0x27, 0x29, 0x26, 0x22, 0x29, 0x1F, 0x22, 0x23, 0x22, 0x01, 0x05, 0x06,
            0x06, 0x08, 0x07, 0x08, 0x10, 0x08, 0x08, 0x10, 0x22, 0x16, 0x13, 0x16, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22,
            0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22,
            0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22, 0x22,
        ];

        private static ReadOnlySpan<byte> Dht =>
        [
            0xFF, 0xC4, 0x01, 0xA2, 0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02,
            0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x01, 0x00, 0x03, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x10, 0x00, 0x02, 0x01, 0x03, 0x03, 0x02, 0x04, 0x03, 0x05,
            0x05, 0x04, 0x04, 0x00, 0x00, 0x01, 0x7D, 0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22,
            0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17,
            0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A,
            0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A,
            0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8,
            0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5,
            0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9,
            0xFA, 0x11, 0x00, 0x02, 0x01, 0x02, 0x04, 0x04, 0x03, 0x04, 0x07, 0x05, 0x04, 0x04, 0x00, 0x01, 0x02, 0x77, 0x00, 0x01, 0x02, 0x03, 0x11, 0x04,
            0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33,
            0x52, 0xF0, 0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x35, 0x36,
            0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66,
            0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x92, 0x93, 0x94,
            0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA,
            0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7,
            0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA,
        ];

        private static ReadOnlySpan<byte> Sof =>
        [
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0xf0, 0x01, 0x40, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        ];

        private static ReadOnlySpan<byte> Sos =>
        [
            0xFF, 0xDA, 0x00, 0x0C, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00,
        ];

        private static ReadOnlySpan<byte> QuantFive =>
        [
            13, 9, 10, 11, 10, 8, 13, 11, 10, 11, 14, 14, 13, 15, 19, 32, 21, 19, 18, 18, 19, 39, 28, 30,
            23, 32, 46, 41, 49, 48, 46, 41, 45, 44, 51, 58, 74, 62, 51, 54, 70, 55, 44, 45, 64, 87, 65, 70,
            76, 78, 82, 83, 82, 50, 62, 90, 97, 90, 80, 96, 74, 81, 82, 79, 14, 14, 14, 19, 17, 19, 38, 21,
            21, 38, 79, 53, 45, 53, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79,
            79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79, 79,
            79, 79, 79, 79, 79, 79, 79, 79,
        ];
    }
}
