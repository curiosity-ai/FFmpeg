// Port of libavcodec/dra/parser.c and libavcodec/dra.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>Splits a DRA or DRA+ stream into frames.</summary>
public sealed class DraParser : Parser
{
    private const int TimeBase = 28224000, HeaderSize = 6, MaxAux = 256 + 65535, Window = 1 << 20, MaxCore = 8191 * 4;
    private const int ChanUnknown = 0x300, Lfe = 3, Lfe2 = 35;

    private static ReadOnlySpan<int> Rates => [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 88200, 96000, 176400, 192000, 0, 0, 0];
    /// <summary>Default speaker sets from Table 29: mono, stereo, 2.1, quad, 5.0(back), hexagonal, 7.0, octagonal.</summary>
    private static ReadOnlySpan<ulong> Layouts => [0x4, 0x3, 0x103, 0x33, 0x37, 0x137, 0x637, 0x737];

    public struct Header { public int CoreSize, Samples, RateIndex, Normal, Lfe; public bool Extended, AuxLayout; }
    private struct Plus { public int End, Needed, SbrPos, SbrSize, ChanMode; public bool Last; }
    private enum Sync { None, Core, Plus }

    private readonly CodecParameters _par = new() { CodecType = MediaType.Audio, CodecId = CodecId.Dra };
    private readonly Queue<InputStamp> _stamps = new();
    private byte[] _buf = new byte[8192];
    private int _size, _begin, _target;
    private Sync _sync;
    private long _totalBytes, _totalTicks;
    private IStereoReader? _sbr;
    private bool _psStereo;
    private InputStamp _input;

    public override bool OwnsTimestamps => true;
    public override void BeginInput(in InputStamp stamp) => _input = stamp;

    public override void Reset()
    {
        _size = 0;
        _sync = Sync.None;
        _stamps.Clear();
    }

    public static bool ReadHeader(ReadOnlySpan<byte> b, out Header h)
    {
        h = default;
        if (b.Length < HeaderSize || BinaryPrimitives.ReadUInt16BigEndian(b) != 0x7fff) return false;
        uint bits = BinaryPrimitives.ReadUInt32BigEndian(b[2..]);
        h.Extended = bits >> 31 != 0;
        bits <<= 1;
        h.CoreSize = (int)(bits >> (h.Extended ? 19 : 22)) * 4;
        bits <<= h.Extended ? 13 : 10;
        h.Samples = 128 << (int)(bits >> 30);
        h.RateIndex = (int)(bits >> 26 & 15);
        bits <<= 6;
        if (h.Extended)
        {
            (h.Normal, h.Lfe) = (1 + (int)(bits >> 26), (int)(bits >> 24 & 3));
            bits <<= 8;
        }
        else
        {
            (h.Normal, h.Lfe) = (1 + (int)(bits >> 29), (int)(bits >> 28 & 1));
            bits <<= 4;
        }
        h.AuxLayout = bits >> 31 != 0;
        return h.CoreSize >= HeaderSize && Rates[h.RateIndex] != 0;
    }

    private static bool IsHeader(ReadOnlySpan<byte> b) => ReadHeader(b, out _);

    private static Plus ReadAux(ReadOnlySpan<byte> b, in Header h)
    {
        var aux = new Plus { ChanMode = -1 };
        int pos = h.CoreSize;
        if (!h.AuxLayout) return aux;
        if (pos >= b.Length)
        {
            aux.Needed = pos + 1;
            return aux;
        }
        aux.End = pos + 1 + b[pos];
        if (b[pos++] == 255)
        {
            if (b.Length - pos < 2)
            {
                (aux.End, aux.Needed) = (0, pos + 2);
                return aux;
            }
            aux.End += BinaryPrimitives.ReadUInt16BigEndian(b[pos..]);
            pos += 2;
        }
        int first = pos;
        while (aux.End - pos >= 2)
        {
            if (b.Length - pos < 2)
            {
                aux.Needed = pos == first ? pos + 2 : aux.End;
                break;
            }
            int block = BinaryPrimitives.ReadUInt16BigEndian(b[pos..]), len = block >> 4;
            if (len < 2 || len > aux.End - pos) break;
            aux.Last = len == aux.End - pos;
            if (len > b.Length - pos)
            {
                aux.Needed = aux.End;
                break;
            }
            if (len > 2)
            {
                if ((block & 15) == 1) (aux.SbrPos, aux.SbrSize) = (pos + 2, len - 2);
                else if ((block & 15) == 2) aux.ChanMode = b[pos + 2] >> 6;
            }
            pos += len;
        }
        return aux;
    }

    private static int FrameSize(ReadOnlySpan<byte> b, in Header h, in Plus aux, bool eof)
    {
        if (aux.Last) return b.Length >= aux.End ? aux.End : 0;
        if (aux.End != 0 && (eof && b.Length == aux.End || b.Length > aux.End && IsHeader(b[aux.End..]))) return aux.End;
        if (eof && b.Length == h.CoreSize) return b.Length;
        if (!eof && aux.End != 0 && b.Length < aux.End + HeaderSize) return 0;
        return b.Length > h.CoreSize && IsHeader(b[h.CoreSize..]) ? h.CoreSize : 0;
    }

    private static int FindFrame(ReadOnlySpan<byte> b, Sync sync, bool flush, out int start, out Header header, out Plus aux, ref int needed)
    {
        header = default;
        aux = default;
        int i = 0;
        for (; i <= b.Length - HeaderSize; i++)
            if (ReadHeader(b[i..], out header)) break;
        start = i;
        b = b[i..];
        needed = Math.Min(Window, Math.Max(64, b.Length * 2));
        if (b.Length < HeaderSize) return 0;

        int coreEnd = header.CoreSize, len;
        if (start != 0) sync = Sync.None;
        aux = ReadAux(b, header);
        // A matching final block length identifies its payload even when cut.
        if (flush && aux.Needed != 0 && aux.Last) return 0;
        // At the end a candidate may be incomplete, but a later frame can still be recovered before discarding it.
        bool incomplete = flush && (coreEnd > b.Length || aux.Needed != 0 && sync == Sync.Plus);
        if (!incomplete && (len = FrameSize(b, header, aux, flush)) != 0) return len;
        if (!flush)
        {
            int target = aux.Needed;
            if (target == 0 && aux.End != 0 && (b[coreEnd] != 255 || aux.End <= b.Length)) target = aux.End + HeaderSize;
            if (target == 0) target = coreEnd + HeaderSize;
            if (target > b.Length)
            {
                needed = target;
                return 0;
            }
        }

        // The word count excludes application-defined auxiliary data, even when the channel configuration flag is clear.
        int truncated = 0;
        for (i = sync == Sync.Core && coreEnd <= b.Length ? coreEnd : 1; i <= b.Length - HeaderSize; i++)
        {
            if (!ReadHeader(b[i..], out var next)) continue;
            if (i >= coreEnd)
            {
                if (incomplete) break; // Do not search inside the truncated auxiliary payload.
                if (next.CoreSize <= b.Length - i) return i;
                if (truncated == 0) truncated = i;
                continue;
            }
            var candidate = ReadAux(b[i..], next);
            len = FrameSize(b[i..], next, candidate, flush);
            if (len == 0) continue;
            // Inside a synchronised DRA+ core, require a complete block chain ending at the next header or exactly at the end.
            if (sync == Sync.Plus && (!candidate.Last || !(flush && i + len == b.Length) && !IsHeader(b[(i + len)..]))) continue;
            start += i;
            (header, aux) = (next, candidate);
            return len;
        }
        if (!flush || incomplete) return 0;
        if (truncated != 0) return truncated;
        // Check whether the remaining bytes could begin a truncated frame.
        Span<byte> tail = stackalloc byte[HeaderSize];
        for (i = Math.Max(i, coreEnd); i + 1 < b.Length; i++)
        {
            tail.Clear();
            ((ReadOnlySpan<byte>)[0x7f, 0xff, 0x01, 0xe0]).CopyTo(tail);
            b[i..].CopyTo(tail);
            if (IsHeader(tail)) return i;
        }
        return b.Length;
    }

    /// <summary>Whether the SBR payload of a mono frame carries parametric stereo.</summary>
    private bool ReadPs(ReadOnlySpan<byte> sbrData, int rate)
    {
        var br = new BitReader(sbrData.ToArray());
        int type = (int)br.Read(4);
        bool crc = type == 14;
        if (type != 13 && !crc || br.BitsLeft < (crc ? 11 : 1)) return _psStereo;
        bool hasHeader = (br.Peek(crc ? 11 : 1) & 1) != 0, ps = false;
        if (_sbr is null)
        {
            if (!hasHeader) return false; // delta frames need a previous header to locate the data
            _sbr = CodecRegistry.CreateStereoReader?.Invoke(rate);
            if (_sbr is null) return _psStereo; // without the AAC package
        }
        _sbr.ReadExtension(br, crc, sbrData.Length, ref ps);
        if (_sbr.Started)
        {
            if (ps && _sbr.PsStarted) _psStereo = true;
            else if (hasHeader && !ps)
            {
                _psStereo = false;
                _sbr.StopPs();
            }
        }
        return _psStereo;
    }

    private void SetFrameInfo(ReadOnlySpan<byte> frame, in Header h, in Plus aux)
    {
        int normal = h.Normal, lfe = h.Lfe, rate = Rates[h.RateIndex];
        bool plus = aux.Last && aux.End == frame.Length;
        // The supported SBR grid has 16 time slots; the frequency tables cover output rates up to 192 kHz.
        bool sbr = plus && aux.SbrSize != 0 && h.Samples == 1024 && rate <= 96000, readPs = sbr && aux.ChanMode < 0 && normal == 1 && lfe == 0;
        int mode = plus ? aux.ChanMode : -1;
        if (_sbr is not null && (!readPs || _sync != Sync.Plus || _sbr.SampleRate != 2 * rate)) (_sbr, _psStereo) = (null, false);
        if (readPs && ReadPs(frame.Slice(aux.SbrPos, aux.SbrSize), 2 * rate)) mode = 1;
        if (mode >= 2) (normal, lfe) = (5, 1); // mode 1 adds one normal channel
        else if (mode == 1) normal++;

        if (normal <= Layouts.Length && lfe <= 1 && (mode >= 2 || mode == 1 && normal == 2 || !h.Extended && (!h.AuxLayout || plus)))
            _par.ChannelLayout = ChannelLayout.FromMask(Layouts[normal - 1] | (lfe != 0 ? 8u : 0));
        else if (lfe == 0) _par.ChannelLayout = ChannelLayout.Unspecified(normal);
        else
        {
            // Speaker positions are application-defined. Keep the number of LFE channels.
            var map = new int[normal + lfe];
            Array.Fill(map, ChanUnknown);
            if (normal == 2 && mode == 1) (map[0], map[1]) = (0, 1);
            map[normal] = Lfe;
            if (lfe > 1) map[normal + 1] = Lfe2;
            _par.ChannelLayout = ChannelLayout.Custom(map);
        }
        _sync = plus ? Sync.Plus : Sync.Core;
        int shift = sbr ? 1 : 0;
        _par.SampleRate = rate << shift;
        _par.FrameSize = Duration = h.Samples << shift;
        _totalBytes += frame.Length;
        _totalTicks += TimeBase / rate * h.Samples;
        _par.BitRate = MathUtil.Rescale(_totalBytes, 8L * TimeBase, _totalTicks);
        Par = _par;
    }

    /// <summary>Keeps the timestamps of input packets in which a sync word could start.</summary>
    private void Remember(ReadOnlySpan<byte> data)
    {
        if (_input.Begin != _input.Current || _input is { Pts: FFConst.NoPts, Dts: FFConst.NoPts, Pos: < 0 } || !data.Contains((byte)0x7f)) return;
        if (_stamps.Count < Window) _stamps.Enqueue(_input);
    }

    private void TakeStamp(long offset, long end)
    {
        FrameStart = offset;
        FrameStamp = (FFConst.NoPts, FFConst.NoPts, -1, 0);
        while (_stamps.TryPeek(out var s) && s.Begin <= offset)
        {
            _stamps.Dequeue();
            if (offset < s.End) FrameStamp = (s.Pts, s.Dts, s.Pos, offset - s.Begin);
        }
        // A packet that ends inside this frame cannot hold the next sync word.
        while (_stamps.TryPeek(out var s) && s.End <= end) _stamps.Dequeue();
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        if (ReadHeader(frame, out var h) && h.CoreSize <= frame.Length)
        {
            var aux = ReadAux(frame, h);
            if (aux.Needed == 0 || !aux.Last && _sync != Sync.Plus)
            {
                SetFrameInfo(frame, h, aux);
                return;
            }
        }
        _sync = Sync.None;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int used = 0;
        bool flush = input.IsEmpty;
        frame = default;
        while (true)
        {
            int len;
            if (_size != 0 && (flush || _size >= _target))
            {
                long offset = _input.Current + used - _size;
                len = FindFrame(_buf.AsSpan(_begin, _size), _sync, flush, out int start, out var h, out var aux, ref _target);
                if (start != 0) _sync = Sync.None;
                if (len != 0)
                {
                    frame = _buf.AsSpan(_begin + start, len);
                    SetFrameInfo(frame, h, aux);
                    TakeStamp(offset + start, offset + start + len);
                    _begin += start + len;
                    _size -= start + len;
                    _target = HeaderSize;
                    return used;
                }
                if (flush) Reset();
                else if (start != 0 || _size == Window)
                {
                    if (start == 0)
                    {
                        start = _size - (MaxCore + MaxAux + HeaderSize); // keep every core that might still lack its successor
                        Log.Warn($"DRA sync lost, discarding {start} bytes");
                    }
                    _begin += start;
                    _size -= start;
                    _sync = Sync.None;
                    while (_stamps.TryPeek(out var s) && s.End <= offset + start) _stamps.Dequeue();
                }
            }
            if (used == input.Length)
            {
                if (flush) _sync = Sync.None;
                return used;
            }
            if (_size == 0) (_begin, _target) = (0, HeaderSize);
            len = Math.Min(input.Length - used, _target - _size);
            if (_begin != 0 && _begin + _size + len > _buf.Length)
            {
                _buf.AsSpan(_begin, _size).CopyTo(_buf);
                _begin = 0;
            }
            if (_begin + _size + len > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _begin + _size + len));
            if (used == 0) Remember(input);
            input.Slice(used, len).CopyTo(_buf.AsSpan(_begin + _size));
            _size += len;
            used += len;
        }
    }
}
