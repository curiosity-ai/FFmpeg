// Port of libavcodec/flacdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class FlacDecoder : Decoder
{
    private const int SideDataNewExtradata = 1; // AV_PKT_DATA_NEW_EXTRADATA
    private FlacStreamInfo _si;
    private int _blockSize, _sampleShift, _chMode;
    private bool _gotStreamInfo, _is32;
    private readonly bool _buggyLpc;
    // 32 entries of slack: warm-up samples are stored before the residual header is validated
    private readonly int[][] _decoded = new int[Flac.MaxChannels][];
    private long[] _decoded33 = [];

    public FlacDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _buggyLpc = options.GetBool("use_buggy_lpc", 0) != 0;
        if (Par.ExtraData.Length == 0) return;
        var si = Flac.FindStreamInfo(Par.ExtraData);
        if (si.IsEmpty) throw SharpFFException.InvalidData("extradata too small");
        ApplyStreamInfo(si);
    }

    private void ApplyStreamInfo(ReadOnlySpan<byte> si)
    {
        _si = Flac.ParseStreamInfo(Par, si);
        _gotStreamInfo = false;
        AllocateBuffers();
        SetBps();
        _gotStreamInfo = true;
    }

    private void SetBps()
    {
        _is32 = _si.Bps > 16;
        Par.SampleFormat = _is32 ? SampleFormat.S32 : SampleFormat.S16;
        _sampleShift = (_is32 ? 32 : 16) - _si.Bps;
    }

    private void AllocateBuffers()
    {
        int n = _si.MaxBlockSize + 32;
        for (int c = 0; c < _si.Channels; c++)
            if (_decoded[c] is null || _decoded[c].Length < n) _decoded[c] = new int[n];
        if (_si.Bps == 32 && _si.Channels == 2 && _decoded33.Length < n) _decoded33 = new long[n];
    }

    protected override void Decode(Packet pkt)
    {
        foreach (var sd in pkt.SideData ?? [])
        {
            if (sd.Type != SideDataNewExtradata) continue;
            ReadOnlySpan<byte> si = sd.Data;
            if (si.Length >= 8 + Flac.StreamInfoSize && si.StartsWith("fLaC"u8)) si = si.Slice(8, Flac.StreamInfoSize);
            else if (si.Length != Flac.StreamInfoSize) throw SharpFFException.InvalidData("bad STREAMINFO side data");
            ApplyStreamInfo(si);
        }
        int pos = 0, produced = 0;
        while (pos < pkt.Size)
        {
            int used = DecodeOne(pkt, pos, ref produced);
            if (used <= 0) break;
            pos += used;
        }
    }

    /// <summary>flac_decode_frame: returns the bytes consumed.</summary>
    private int DecodeOne(Packet pkt, int offset, ref int produced)
    {
        var padded = pkt.PaddedData[offset..];
        int size = pkt.Size - offset;
        var buf = padded[..size];
        if (size > 5 && buf.StartsWith("\u007FFLAC"u8)) return size;
        if ((buf[0] & 0x7F) == 4) return size; // vorbis comment
        if (size < Flac.MinFrameSize) return size;
        if (buf.StartsWith("fLaC"u8))
        {
            if (!_gotStreamInfo && size >= Flac.StreamInfoSize + 8)
            {
                if ((buf[4] & 0x7F) != 0 || (buf[5] << 16 | buf[6] << 8 | buf[7]) != Flac.StreamInfoSize) throw SharpFFException.InvalidData("invalid header");
                ApplyStreamInfo(buf.Slice(8, Flac.StreamInfoSize));
            }
            return GetMetadataSize(buf);
        }

        int header = DecodeFrameHeader(padded);
        var br = new BitReader(padded, size);
        br.Skip(header * 8);
        for (int c = 0; c < _si.Channels; c++) DecodeSubframe(padded, ref br, c);
        br.AlignToByte();
        int read = br.Position / 8 + 2; // with the CRC-16
        if ((Detect & (ErrorDetection.CrcCheck | ErrorDetection.Compliant)) != 0 && Crc.Crc16Ansi.Update(0, padded[..Math.Min(read, padded.Length)]) != 0)
        {
            Log.Error($"CRC error at PTS {pkt.Pts}");
            if (Explode) throw SharpFFException.InvalidData("CRC error");
        }
        if (read > size) throw SharpFFException.InvalidData($"overread: {read - size}");

        var f = NewFrame();
        f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, _blockSize, Par.SampleRate);
        int mode = _chMode;
        if (_si.Bps == 32 && mode > 0)
        {
            Decorrelate33();
            mode = Flac.IndependentMode;
        }
        if (_si.Channels == 2) FlacDsp.Stereo(mode, f.Data(0), _decoded[0].AsSpan(0, _blockSize), _decoded[1].AsSpan(0, _blockSize), _sampleShift, _is32);
        else FlacDsp.Independent(f.Data(0), _decoded, _si.Channels, _blockSize, _sampleShift, _is32);
        SetTiming(f, pkt);
        if (produced > 0 && pkt.Pts != FFConst.NoPts && PacketTimeBase.Num > 0)
            f.Pts = f.BestEffortTimestamp = pkt.Pts + MathUtil.RescaleQ(produced, new(1, Par.SampleRate), PacketTimeBase);
        produced += _blockSize;
        f.IsKey = true;
        Output(f);
        return read;
    }

    private static int GetMetadataSize(ReadOnlySpan<byte> buf)
    {
        int p = 4;
        bool last;
        do
        {
            if (buf.Length - p < 4) throw SharpFFException.InvalidData("truncated metadata");
            last = (buf[p] & 0x80) != 0;
            int n = buf[p + 1] << 16 | buf[p + 2] << 8 | buf[p + 3];
            p += 4;
            if (buf.Length - p < n) throw SharpFFException.InvalidData("truncated metadata");
            p += n;
        } while (!last);
        return p;
    }

    private int DecodeFrameHeader(ReadOnlySpan<byte> data)
    {
        if (Flac.DecodeFrameHeader(data, out var fi, out int bytes) is { } err) throw SharpFFException.InvalidData("invalid frame header: " + err);
        bool realloc = _si.Channels != 0 && fi.Channels != _si.Channels && _gotStreamInfo;
        _si.Channels = fi.Channels;
        Flac.SetChannelLayout(Par, fi.Channels);
        if (realloc) AllocateBuffers();
        _chMode = fi.ChMode;

        if (_si.Bps == 0 && fi.Bps == 0) throw SharpFFException.InvalidData("bps not found in STREAMINFO or frame header");
        if (fi.Bps != 0 && _si.Bps != 0 && fi.Bps != _si.Bps) throw SharpFFException.InvalidData("switching bps mid-stream is not supported");
        if (_si.Bps == 0)
        {
            _si.Bps = Par.BitsPerRawSample = fi.Bps;
            SetBps();
        }
        if (_si.MaxBlockSize == 0) _si.MaxBlockSize = Flac.MaxBlockSize;
        if (fi.BlockSize > _si.MaxBlockSize) throw SharpFFException.InvalidData($"blocksize {fi.BlockSize} > {_si.MaxBlockSize}");
        _blockSize = fi.BlockSize;

        if (_si.SampleRate == 0 && fi.SampleRate == 0) throw SharpFFException.InvalidData("sample rate not found in STREAMINFO or frame header");
        if (fi.SampleRate != 0) _si.SampleRate = fi.SampleRate;
        Par.SampleRate = _si.SampleRate;
        if (!_gotStreamInfo)
        {
            AllocateBuffers();
            _gotStreamInfo = true;
        }
        return bytes;
    }

    private void DecodeSubframe(ReadOnlySpan<byte> data, ref BitReader br, int channel)
    {
        int bps = _si.Bps;
        if (channel == 0 ? _chMode == Flac.RightSide : _chMode is Flac.LeftSide or Flac.MidSide) bps++;
        if (br.ReadBit()) throw SharpFFException.InvalidData("invalid subframe padding");
        int type = (int)br.Read(6), wasted = 0;
        if (br.ReadBit())
        {
            int left = br.BitsLeft;
            if (left <= 0 || left < bps && br.Peek(left) == 0 || br.Peek(bps - 1) == 0)
                throw SharpFFException.InvalidData($"Invalid number of wasted bits > available bits ({bps}) - left={left}");
            wasted = 1 + br.ReadUnaryZeros();
            bps -= wasted;
        }
        var d = _decoded[channel].AsSpan(0, _blockSize + 32);
        var samples = d[.._blockSize];
        bool wide = bps == 33;
        var d64 = wide ? _decoded33.AsSpan(0, _blockSize + 32) : default;
        switch (type)
        {
            case 0:
                if (wide) d64[.._blockSize].Fill(Read33(ref br));
                else samples.Fill(br.ReadSigned(bps));
                break;
            case 1:
                if (wide) for (int i = 0; i < _blockSize; i++) d64[i] = Read33(ref br);
                else for (int i = 0; i < samples.Length; i++) samples[i] = br.ReadSigned(bps);
                break;
            case >= 8 and <= 12:
            {
                int order = type & 7;
                ReadWarmup(ref br, d, d64, order, bps);
                DecodeResiduals(data, ref br, samples, order);
                if (wide) FixedWide33(d64[.._blockSize], samples, order);
                else if (bps + order <= 32) Fixed(samples, order);
                else FixedWide(samples, order);
                break;
            }
            case >= 32:
            {
                int order = (type & 31) + 1;
                ReadWarmup(ref br, d, d64, order, bps);
                int prec = (int)br.Read(4) + 1;
                if (prec == 16) throw SharpFFException.InvalidData("invalid coeff precision");
                int qlevel = br.ReadSigned(5);
                if (qlevel < 0) throw SharpFFException.InvalidData($"qlevel {qlevel} not supported, maybe buggy stream");
                Span<int> coeffs = stackalloc int[32];
                for (int i = order - 1; i >= 0; i--) coeffs[i] = br.ReadSigned(prec);
                DecodeResiduals(data, ref br, samples, order);
                if (wide) FlacDsp.Lpc33(d64[.._blockSize], samples, coeffs, order, qlevel);
                else if (_buggyLpc ? _si.Bps <= 16 : bps <= 16 && bps + prec + BitOperations.Log2((uint)order) <= 32)
                    FlacDsp.Lpc16(samples, coeffs, order, qlevel);
                else
                {
                    FlacDsp.Lpc32(samples, coeffs, order, qlevel);
                    if (_si.Bps <= 16) AnalyzeRemodulate(samples, coeffs[..order], qlevel, bps);
                }
                break;
            }
            default: throw SharpFFException.InvalidData("invalid coding type");
        }
        if (wasted == 0) return;
        if (wasted + bps == 33) FlacDsp.Wasted33(_decoded33.AsSpan(0, _blockSize), samples, wasted);
        else if (wasted < 32) FlacDsp.Wasted32(samples, wasted);
    }

    private static long Read33(ref BitReader br) => (long)((ulong)br.ReadLong(33) << 31) >> 31;

    private static void ReadWarmup(ref BitReader br, Span<int> d, Span<long> d64, int order, int bps)
    {
        if (bps == 33) for (int i = 0; i < order; i++) d64[i] = Read33(ref br);
        else for (int i = 0; i < order; i++) d[i] = br.ReadSigned(bps);
    }

    /// <summary>decode_residuals: fills d[order..].</summary>
    private static void DecodeResiduals(ReadOnlySpan<byte> data, ref BitReader br, Span<int> d, int order)
    {
        int method = (int)br.Read(2), riceOrder = (int)br.Read(4);
        int samples = d.Length >> riceOrder, riceBits = 4 + method, esc = (1 << riceBits) - 1;
        if (method > 1) throw SharpFFException.InvalidData($"illegal residual coding method {method}");
        if (samples << riceOrder != d.Length) throw SharpFFException.InvalidData($"invalid rice order: {riceOrder} blocksize {d.Length}");
        if (order > samples) throw SharpFFException.InvalidData($"invalid predictor order: {order} > {samples}");

        int start = order;
        for (int p = 0; p < 1 << riceOrder; p++)
        {
            int k = (int)br.Read(riceBits);
            var part = d[start..((p + 1) * samples)];
            start = (p + 1) * samples;
            if (k == esc)
            {
                int bits = (int)br.Read(5);
                for (int i = 0; i < part.Length; i++) part[i] = br.ReadSigned(bits);
            }
            else if (!RiceDecoder.Decode(data, ref br, part, k)) throw SharpFFException.InvalidData("invalid residual");
        }
    }

    private static void Fixed(Span<int> s, int order)
    {
        if (order == 0) return;
        int a = s[order - 1], b = 0, c = 0, d = 0;
        if (order > 1) b = a - s[order - 2];
        if (order > 2) c = b - s[order - 2] + s[order - 3];
        if (order > 3) d = c - s[order - 2] + 2 * s[order - 3] - s[order - 4];
        s = s[order..];
        switch (order)
        {
            case 1: for (int i = 0; i < s.Length; i++) s[i] = a += s[i]; break;
            case 2: for (int i = 0; i < s.Length; i++) s[i] = a += b += s[i]; break;
            case 3: for (int i = 0; i < s.Length; i++) s[i] = a += b += c += s[i]; break;
            case 4: for (int i = 0; i < s.Length; i++) s[i] = a += b += c += d += s[i]; break;
        }
    }

    private static void FixedWide(Span<int> s, int order)
    {
        // same recurrences in 64 bits, truncated on store
        switch (order)
        {
            case 1: for (int i = 1; i < s.Length; i++) s[i] = (int)((long)s[i] + s[i - 1]); break;
            case 2: for (int i = 2; i < s.Length; i++) s[i] = (int)(s[i] + 2L * s[i - 1] - s[i - 2]); break;
            case 3: for (int i = 3; i < s.Length; i++) s[i] = (int)(s[i] + 3L * s[i - 1] - 3L * s[i - 2] + s[i - 3]); break;
            case 4: for (int i = 4; i < s.Length; i++) s[i] = (int)(s[i] + 4L * s[i - 1] - 6L * s[i - 2] + 4L * s[i - 3] - s[i - 4]); break;
        }
    }

    private static void FixedWide33(Span<long> s, ReadOnlySpan<int> r, int order)
    {
        for (int i = order; i < s.Length; i++)
            s[i] = r[i] + order switch
            {
                0 => 0,
                1 => s[i - 1],
                2 => 2 * s[i - 1] - s[i - 2],
                3 => 3 * s[i - 1] - 3 * s[i - 2] + s[i - 3],
                _ => 4 * s[i - 1] - 6 * s[i - 2] + 4 * s[i - 3] - s[i - 4],
            };
    }

    /// <summary>lpc_analyze_remodulate: repairs 16-bit streams made by old encoders that overflowed 32-bit sums.</summary>
    private static void AnalyzeRemodulate(Span<int> d, ReadOnlySpan<int> coeffs, int qlevel, int bps)
    {
        int order = coeffs.Length, ebps = 1 << (bps - 1);
        uint sigma = 0;
        for (int i = order; i < d.Length; i++) sigma |= (uint)(d[i] + ebps);
        if (sigma < 2 * ebps) return;
        for (int i = d.Length - 1; i >= order; i--)
        {
            long p = 0;
            for (int j = 0; j < order; j++) p += coeffs[j] * (long)d[i - order + j];
            d[i] -= (int)(p >> qlevel);
        }
        for (int i = order; i < d.Length; i++)
        {
            int p = 0;
            for (int j = 0; j < order; j++) p += coeffs[j] * d[i - order + j];
            d[i] += p >> qlevel;
        }
    }

    private void Decorrelate33()
    {
        Span<int> a = _decoded[0].AsSpan(0, _blockSize), b = _decoded[1].AsSpan(0, _blockSize);
        var s = _decoded33.AsSpan(0, _blockSize);
        switch (_chMode)
        {
            case Flac.LeftSide: for (int i = 0; i < s.Length; i++) b[i] = (int)(a[i] - s[i]); break;
            case Flac.RightSide: for (int i = 0; i < s.Length; i++) a[i] = (int)(b[i] + s[i]); break;
            default:
                for (int i = 0; i < s.Length; i++)
                {
                    long m = a[i] - (s[i] >> 1);
                    a[i] = (int)(m + s[i]);
                    b[i] = (int)m;
                }
                break;
        }
    }
}

