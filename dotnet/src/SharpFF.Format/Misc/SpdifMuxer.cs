// Port of libavformat/spdifenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Segmenting;
using SharpFF.Util;

namespace SharpFF.Format.Misc;

/// <summary>Packs compressed audio into 16 bit stereo PCM (IEC 61937).</summary>
internal sealed class SpdifMuxer : Muxer
{
    private const int HeaderSize = 8, Buffers = 6, MatPacket = 61440, MatFrame = 61424, Spacing = 2560;
    private static ReadOnlySpan<byte> MatStart => [0x07, 0x9E, 0x00, 0x03, 0x84, 0x01, 0x01, 0x01, 0x80, 0x00, 0x56, 0xA5, 0x3B, 0xF4, 0x81, 0x83, 0x49, 0x80, 0x77, 0xE0];
    private static ReadOnlySpan<byte> MatMiddle => [0xC3, 0xC1, 0x42, 0x49, 0x3B, 0xFA, 0x82, 0x83, 0x49, 0x80, 0x77, 0xE0];
    private static ReadOnlySpan<byte> MatEnd => [0xC3, 0xC2, 0xC0, 0xC4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x97, 0x11];
    private static ReadOnlySpan<byte> DtsHdStart => [1, 0, 0, 0, 0, 0, 0, 0, 0xfe, 0xfe];
    private static ReadOnlySpan<int> DtsRates => [0, 8000, 16000, 32000, 0, 0, 11025, 22050, 44100, 0, 0, 12000, 24000, 48000, 96000, 192000];

    private int _type, _length, _offset, _bytes, _hdCount, _hdFilled, _hdIndex, _nextReady, _ready, _dtsSkip, _dtsRate, _dtsFallback, _prevSize, _samples, _delta;
    private ushort _prevTime, _outputTiming;
    private bool _preamble, _swapped, _bigEndian, _timingValid;
    private byte[] _hd = [], _scratch = [];
    private readonly byte[][] _mat = new byte[Buffers][];
    private byte[]? _source; // null: the packet

    public override bool TsNegative => true;
    private static SharpFFException Bad(string s) => SharpFFException.InvalidData(s);
    private static int At(ReadOnlySpan<byte> d, int i) => i < d.Length ? d[i] : 0;

    public override void WriteHeader()
    {
        if (Streams.Count != 1) throw SharpFFException.InvalidArgument("spdif muxer supports only one stream of type audio");
        _bigEndian = (Options.GetFlags("spdif_flags", 0, ("be", 1)) & 1) != 0;
        (_dtsRate, _dtsFallback) = (Options.Int("dtshd_rate", 0, 0, 768000), Options.Int("dtshd_fallback_time", 60, -1));
        var id = Streams[0].Par.CodecId;
        if (id is CodecId.Truehd or CodecId.Mlp) for (int i = 0; i < Buffers; i++) _mat[i] = new byte[MatFrame];
        else if (id is not (CodecId.Ac3 or CodecId.Eac3 or CodecId.Mp1 or CodecId.Mp2 or CodecId.Mp3 or CodecId.Dts or CodecId.Aac)) throw SharpFFException.NotSupported($"Unsupported codec {id} for IEC 61937");
    }

    private void Ac3(ReadOnlySpan<byte> d) => (_type, _offset) = (1 | (At(d, 5) & 7) << 8, 6144);

    private static void Reserve(ref byte[] b, int n)
    {
        if (b.Length < n) Array.Resize(ref b, Math.Max(n, b.Length * 2));
    }

    private void Eac3(ReadOnlySpan<byte> d)
    {
        int repeat = At(d, 5) >> 3 > 10 && (At(d, 4) & 0xc0) != 0xc0 ? (At(d, 4) >> 4 & 3) switch { 0 => 6, 1 => 3, 2 => 2, _ => 1 } : 1;
        Reserve(ref _hd, _hdFilled + d.Length);
        d.CopyTo(_hd.AsSpan(_hdFilled));
        _hdFilled += d.Length;
        if (++_hdCount < repeat)
        {
            _offset = 0;
            return;
        }
        (_type, _offset, _source, _bytes, _length, _hdCount, _hdFilled) = (0x15, 24576, _hd, _hdFilled, _hdFilled, 0, 0);
    }

    private void DtsHd(ReadOnlySpan<byte> d, int core, int rate, int blocks)
    {
        if (core == 0) throw SharpFFException.InvalidArgument("HD mode not supported for this format");
        if (rate == 0) throw Bad("Unknown DTS sample rate for HD");
        int period = (int)((long)_dtsRate * (blocks << 5) / rate), size = d.Length;
        int subtype = period switch { 512 => 0, 1024 => 1, 2048 => 2, 4096 => 3, 8192 => 4, 16384 => 5, _ => throw SharpFFException.InvalidArgument("Specified HD rate would require an impossible repetition period") };
        (_offset, _type) = (period * 4, 0x11 | subtype << 8);
        if (12 + size > _offset - HeaderSize) _dtsSkip = _dtsFallback > 0 ? (int)((long)rate * _dtsFallback / (blocks << 5)) : 1;
        if (_dtsSkip != 0 && core <= size)
        {
            size = core;
            if (_dtsFallback >= 0) --_dtsSkip;
        }
        _bytes = 12 + size;
        _length = (_bytes + 8 + 15 & ~15) - 8;
        Reserve(ref _hd, _bytes);
        DtsHdStart.CopyTo(_hd);
        BinaryPrimitives.WriteUInt16BigEndian(_hd.AsSpan(10), (ushort)size);
        d[..size].CopyTo(_hd.AsSpan(12));
        _source = _hd;
    }

    private void Dts(ReadOnlySpan<byte> d)
    {
        if (d.Length < 9) throw Bad("DTS frame too short");
        int blocks, rate = 0, core = 0;
        switch (BinaryPrimitives.ReadUInt32BigEndian(d))
        {
            case 0x7FFE8001:
                blocks = (d[4] << 8 | d[5]) >> 2 & 0x7f;
                core = ((d[5] << 16 | d[6] << 8 | d[7]) >> 4 & 0x3fff) + 1;
                rate = DtsRates[d[8] >> 2 & 15];
                break;
            case 0xFE7F0180:
                blocks = (d[5] << 8 | d[4]) >> 2 & 0x7f;
                _swapped = true;
                break;
            case 0x1FFFE800: blocks = (d[5] & 7) << 4 | (d[6] & 0x3f) >> 2; break;
            case 0xFF1F00E8:
                blocks = (d[4] & 7) << 4 | (d[7] & 0x3f) >> 2;
                _swapped = true;
                break;
            case 0x64582025: throw Bad("stray DTS-HD frame");
            default: throw Bad("bad DTS syncword");
        }
        blocks++;
        if (_dtsRate != 0)
        {
            DtsHd(d, core, rate, blocks);
            return;
        }
        _type = blocks switch { 16 => 11, 32 => 12, 64 => 13, _ => throw SharpFFException.NotSupported($"{blocks << 5} samples in DTS frame not supported") };
        if (core != 0 && core < d.Length) (_bytes, _length) = (core, core << 3);
        _offset = blocks << 7;
        if (_bytes == _offset) _preamble = false;
    }

    private void Mpeg(ReadOnlySpan<byte> d)
    {
        int version = At(d, 1) >> 3 & 3, layer = 3 - (At(d, 1) >> 1 & 3);
        if (layer == 3 || version == 1) throw Bad("Wrong MPEG file format");
        if (version == 2 && (At(d, 2) & 1) != 0) (_type, _offset) = (6, 4608);
        else
            (_type, _offset) = (version & 1, layer) switch { (0, 0) => (8, 3072), (0, 1) => (9, 9216), (0, _) => (10, 4608), (_, 0) => (4, 1536), _ => (5, 4608) };
    }

    private void Aac(ReadOnlySpan<byte> d)
    {
        if (d.Length < 7 || d[0] != 0xff || (d[1] & 0xf0) != 0xf0 || (d[2] >> 2 & 15) > 12 || ((d[3] & 3) << 11 | d[4] << 3 | d[5] >> 5) < 7) throw Bad("Wrong AAC file format");
        int frames = (d[6] & 3) + 1;
        _offset = frames * 1024 << 2;
        _type = frames switch { 1 => 7, 2 => 0x13, 4 => 0x33, _ => throw SharpFFException.InvalidArgument($"{frames * 1024} samples in AAC frame not supported") };
    }

    /// <summary>truehd_parse_access_unit: the samples per frame (0 without major sync) and the output timing.</summary>
    private static int ParseAccessUnit(ReadOnlySpan<byte> au, out ushort? timing)
    {
        timing = null;
        var d = au[4..];
        if (d.Length < 6 || d[0] != 0xf8 || d[1] != 0x72 || d[2] != 0x6f) return 0;
        int rate = d[3] == 0xba ? d[4] >> 4 : d[3] == 0xbb ? d[5] >> 4 : throw Bad("bad TrueHD sync"), samples = 40 << (rate & 3), sync = 28;
        if (d.Length < 27) return samples;
        if (d[3] == 0xba && (d[25] & 1) != 0) sync += 2 + (d[26] >> 4) * 2;
        if (sync > d.Length) return samples;
        var br = new BitReader(d[sync..]);
        int substreams = d[16] >> 4;
        if (substreams == 0) return samples;
        for (int i = 0; i < substreams; i++)
        {
            if (br.BitsLeft < 16) return samples;
            bool extra = br.ReadBit();
            br.Skip(15);
            if (!extra) continue;
            if (br.BitsLeft < 16) return samples;
            br.Skip(16);
        }
        if (br.BitsLeft < 1 || !br.ReadBit() || br.BitsLeft < 1 || !br.ReadBit() || br.BitsLeft < 30 || br.Read(13) != 0x31ea >> 1) return samples;
        br.Skip(1);
        timing = (ushort)br.Read(16);
        return samples;
    }

    private static int MatPosition(int i) => i == 0 ? 0 : i == 1 ? 30708 : MatFrame - 16;

    private void TrueHd(ReadOnlySpan<byte> d)
    {
        const int maxPadding = MatFrame * 2;
        if (d.Length < 10) throw Bad("TrueHD access unit too short");
        int samples = ParseAccessUnit(d, out var output);
        if (samples != 0) _samples = samples;
        if (_samples == 0) throw Bad("no TrueHD major sync yet");
        ushort input = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
        int padding = 0, total = d.Length;
        bool discontinuity = false;
        _outputTiming = (ushort)(_outputTiming + _samples);
        if (output is { } t)
        {
            if (_timingValid && t != _outputTiming)
            {
                int current = (short)(ushort)((ushort)(t - _samples) - input);
                discontinuity = true;
                padding = (_prevSize != 0 ? Spacing - _prevSize : 0) + (_delta - current) * (Spacing / _samples);
                if (padding is < 0 or > maxPadding) padding = 0;
            }
            (_outputTiming, _timingValid) = (t, true);
        }
        if (_prevSize != 0 && !discontinuity)
        {
            padding = (ushort)(input - _prevTime) * Spacing / _samples - _prevSize;
            if (padding is < 0 or > maxPadding) padding = 0;
        }
        if (_timingValid) _delta = (short)(ushort)((ushort)(_outputTiming - _samples) - input);
        int next = 0;
        while (next < 3 && _hdFilled > MatPosition(next)) next++;
        if (next == 3) throw new SharpFFException(ErrorCode.Bug, "MAT buffer overrun");
        bool full = false;
        var buf = _mat[_hdIndex];
        while (padding != 0 || !d.IsEmpty || MatPosition(next) == _hdFilled)
        {
            if (MatPosition(next) == _hdFilled)
            {
                var code = next == 0 ? MatStart : next == 1 ? MatMiddle : MatEnd;
                int left = code.Length;
                code.CopyTo(buf.AsSpan(_hdFilled));
                _hdFilled += left;
                if (++next == 3)
                {
                    next = 0;
                    full = true;
                    if (_ready >= Buffers - 1) throw SharpFFException.InvalidArgument("TrueHD burst overrun");
                    _ready++;
                    _hdIndex = (_hdIndex + 1) % Buffers;
                    buf = _mat[_hdIndex];
                    _hdFilled = 0;
                    left += MatPacket - MatFrame;
                }
                int counted = Math.Min(padding, left);
                padding -= counted;
                total += left - counted;
            }
            if (padding != 0)
            {
                int n = Math.Min(MatPosition(next) - _hdFilled, padding);
                buf.AsSpan(_hdFilled, n).Clear();
                _hdFilled += n;
                padding -= n;
                if (padding != 0) continue;
            }
            if (!d.IsEmpty)
            {
                int n = Math.Min(MatPosition(next) - _hdFilled, d.Length);
                d[..n].CopyTo(buf.AsSpan(_hdFilled));
                _hdFilled += n;
                d = d[n..];
            }
        }
        (_prevSize, _prevTime) = (total, input);
        if (!full) _offset = 0;
        if (_ready == 0)
        {
            _offset = 0;
            return;
        }
        (_source, _bytes, _type, _length, _offset) = (_mat[_nextReady], MatFrame, 0x16, MatFrame, MatPacket);
        _nextReady = (_nextReady + 1) % Buffers;
        _ready--;
    }

    private void Put(int v)
    {
        if (_bigEndian) IO.WriteU16BE((ushort)v);
        else IO.WriteU16LE((ushort)v);
    }

    public override void WritePacket(Packet p)
    {
        var d = p.Data;
        (_source, _bytes, _length, _preamble, _swapped) = (null, d.Length, (d.Length + 1 & ~1) << 3, true, false);
        switch (Streams[0].Par.CodecId)
        {
            case CodecId.Ac3: Ac3(d); break;
            case CodecId.Eac3: Eac3(d); break;
            case CodecId.Dts: Dts(d); break;
            case CodecId.Aac: Aac(d); break;
            case CodecId.Truehd or CodecId.Mlp: TrueHd(d); break;
            default: Mpeg(d); break;
        }
        if (_offset == 0) return;
        int padding = _offset - (_preamble ? HeaderSize : 0) - _bytes & ~1;
        if (padding < 0) throw SharpFFException.InvalidArgument("bitrate is too high");
        if (_preamble)
        {
            Put(0xF872);
            Put(0x4E1F);
            Put(_type);
            Put(_length);
        }
        var src = _source is null ? d[.._bytes] : _source.AsSpan(0, _bytes);
        var even = src[..(_bytes & ~1)];
        if (_swapped ^ _bigEndian) IO.Write(even);
        else
        {
            Reserve(ref _scratch, even.Length);
            var s = _scratch.AsSpan(0, even.Length);
            for (int i = 0; i + 1 < s.Length && i + 1 < even.Length; i += 2) (s[i], s[i + 1]) = (even[i + 1], even[i]);
            IO.Write(s);
        }
        if ((_bytes & 1) != 0) Put(src[^1] << 8);
        IO.Fill(0, padding);
    }
}
