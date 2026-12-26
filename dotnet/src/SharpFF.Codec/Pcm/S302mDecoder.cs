// Port of libavcodec/s302m.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.DolbyE;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

/// <summary>SMPTE 302M: AES3 audio in MPEG-TS, with samples whose least significant bit comes first. They can hold Dolby E instead of PCM.</summary>
internal sealed class S302mDecoder : Decoder
{
    private const int HeaderSize = 4, Pcm = 32, DolbyEType = 0x1C;
    private enum NonPcm { Copy, Drop, DecodeElseCopy, DecodeElseDrop }

    private int _channels, _bits;
    /// <summary>Type of the data in the samples, -1 if not known yet, and size of its words, 0 for PCM.</summary>
    private int _type = -1, _wordBits;
    private NonPcm _mode;
    private readonly CodecOptions _innerOptions = [];
    private DolbyEDecoder? _inner;
    private readonly Packet _innerPacket = new();
    private readonly Frame _innerFrame = new();
    private bool _formatSet;
    private PtsCorrection _timestamps = new();

    public S302mDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _mode = NonPcm.DecodeElseDrop;
        if (options.TryGetValue("non_pcm_mode", out var mode))
            _mode = mode switch
            {
                "copy" => NonPcm.Copy, "drop" => NonPcm.Drop, "decode_copy" => NonPcm.DecodeElseCopy, "decode_drop" => NonPcm.DecodeElseDrop,
                _ => options.GetInt("non_pcm_mode", 3) is >= 0 and <= 3 and var m ? (NonPcm)m : throw SharpFFException.InvalidArgument("non_pcm_mode is out of range"),
            };
        if (options.TryGetValue("non_pcm_options", out var inner))
            foreach (var option in inner.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                int at = option.IndexOf('=');
                if (at <= 0) throw SharpFFException.InvalidArgument($"invalid non_pcm_options: {inner}");
                _innerOptions[option[..at]] = option[(at + 1)..];
            }
    }

    protected override void ResetState()
    {
        _inner?.Flush();
        _timestamps = new();
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0 || _mode == NonPcm.Drop && _type is not (-1 or Pcm)) return;
        bool discard = (pkt.Flags & PacketFlags.Discard) != 0;
        if (discard && _type == Pcm) return;
        ReadOnlySpan<byte> data = pkt.Data;
        ReadHeader(data);
        data = data[HeaderSize..];

        int offset = -1, bits = 0;
        if (_type == -1 || _inner is not null)
        {
            if (!Inspect(data, out offset, out bits)) return;
            if (_type != Pcm && _inner is null && _mode > NonPcm.Drop && !OpenInner() && _mode == NonPcm.Drop) return;
        }

        var f = NewFrame();
        try
        {
            if (_inner is not null)
            {
                if (!DecodeInner(pkt, data, offset, bits, f, discard)) return;
            }
            else UnpackPcm(data, f);
            SetTiming(f, pkt);
            f.BestEffortTimestamp = _timestamps.Guess(f.Pts, f.PktDts);
            f.IsKey = true;
            Output(f);
            f = null;
        }
        finally
        {
            if (f is not null) Recycle(f);
        }
    }

    private void ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length <= HeaderSize) throw SharpFFException.InvalidData("frame is too short");
        uint h = BinaryPrimitives.ReadUInt32BigEndian(data);
        int channels = (int)(h >> 14 & 3) * 2 + 2, bits = (int)(h >> 4 & 3) * 4 + 16;
        if (HeaderSize + (h >> 16) != data.Length || bits > 24) throw SharpFFException.InvalidData("frame has invalid header");
        if (_channels == 0) _channels = channels;
        else if (_channels != channels) throw SharpFFException.InvalidData("number of channels changes");
        if (_bits == 0) _bits = bits;
        else if (_bits != bits) throw SharpFFException.InvalidData("sample size changes");
    }

    private int BlockSize => (_bits + 4) / 4;

    // ---------------------------------------------------------------- PCM

    private void UnpackPcm(ReadOnlySpan<byte> data, Frame f)
    {
        int bits = _wordBits != 0 ? _wordBits : _bits;
        if (!_formatSet)
        {
            Par.BitsPerRawSample = bits;
            Par.SampleFormat = bits > 16 ? SampleFormat.S32 : SampleFormat.S16;
            Par.ChannelLayout = _channels switch
            {
                2 => ChannelLayout.Stereo, 4 => ChannelLayout.FromMask(0x33), 6 => ChannelLayout.FromMask(0x3F), _ => ChannelLayout.FromMask(0x6000003F),
            };
            Par.SampleRate = 48000;
            _formatSet = true;
        }
        int samples = 2 * (data.Length / BlockSize) / _channels;
        if (samples == 0) throw SharpFFException.InvalidData("frame without samples");
        f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, samples, Par.SampleRate);
        Par.BitRate = 48000 * _channels * (bits + 4) + 32 * 48000 / samples;
        int bytes = bits > 16 ? 4 : 2;
        Unpack(data[..(samples * _channels / 2 * BlockSize)], f.AudioData(0)[..(samples * _channels * bytes)], bytes == 4 ? Words.Int32 : Words.Int16);
    }

    private enum Words { Int16, Int32, BigEndian16, BigEndian24 }

    private static ReadOnlySpan<byte> OutOrder => [2, 3, 6, 7, 10, 11, 14, 15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        3, 2, 7, 6, 11, 10, 15, 14, 0, 0, 0, 0, 0, 0, 0, 0, 3, 2, 1, 7, 6, 5, 11, 10, 9, 15, 14, 13, 0, 0, 0, 0];

    /// <summary>
    /// Pairs of samples, each followed by four flag bits, which are dropped. Two pairs (four samples) at a time: reverses the bits of
    /// each byte, takes each sample to the top of an int, and stores the bytes of those in the order asked for.
    /// </summary>
    private void Unpack(ReadOnlySpan<byte> s, Span<byte> d, Words words)
    {
        int block = BlockSize, stored = words switch { Words.Int32 => 16, Words.BigEndian24 => 12, _ => 8 };
        // The bytes of both samples of a pair (8: any), and factors that take them to the top
        var (first, factors) = _bits switch
        {
            16 => (Vector64.Create((byte)8, 8, 0, 1, 2, 3, 4, 8), Vector128.Create(1, 1 << 12, 1, 1 << 12)),
            20 => (Vector64.Create((byte)0, 1, 2, 8, 3, 4, 5, 8), Vector128.Create(1 << 12)),
            _ => (Vector64.Create((byte)8, 0, 1, 2, 3, 4, 5, 6), Vector128.Create(1, 1 << 4, 1, 1 << 4)),
        };
        var bytes = Vector128.Create(first, first + Vector64.Create((byte)block));
        var mask = Vector128.Create(-1 << 32 - (_wordBits != 0 ? _wordBits : _bits));
        var order = Vector128.Create(OutOrder[(16 * (int)words)..]);
        Span<byte> last = stackalloc byte[32];
        while (s.Length >= block)
        {
            if (s.Length >= 16 && d.Length >= 16)
            {
                Four(Vector128.Create(s), bytes, factors, mask, order).CopyTo(d);
                s = s[(2 * block)..];
                d = d[stored..];
                continue;
            }
            int n = Math.Min(2, s.Length / block);
            last.Clear();
            s[..(n * block)].CopyTo(last);
            Four(Vector128.Create((ReadOnlySpan<byte>)last), bytes, factors, mask, order).CopyTo(last);
            last[..(n * stored / 2)].CopyTo(d);
            s = s[(n * block)..];
            d = d[(n * stored / 2)..];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Four(Vector128<byte> v, Vector128<byte> bytes, Vector128<int> factors, Vector128<int> mask, Vector128<byte> order) =>
        Vector128.ShuffleNative((Vector128.ShuffleNative(ReverseBits(v), bytes).AsInt32() * factors & mask).AsByte(), order);

    /// <summary>Reverses the bits of each byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ReverseBits(Vector128<byte> v)
    {
        var low = Vector128.Create((byte)15);
        var table = Vector128.Create((byte)0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15);
        return (Vector128.ShuffleNative(table, v & low).AsUInt16() << 4).AsByte() | Vector128.ShuffleNative(table, (v.AsUInt16() >> 4).AsByte() & low);
    }

    /// <summary>Reverses the bits of each byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ReverseBits(ulong v)
    {
        v = v >> 1 & 0x5555555555555555 | (v & 0x5555555555555555) << 1;
        v = v >> 2 & 0x3333333333333333 | (v & 0x3333333333333333) << 2;
        return v >> 4 & 0x0f0f0f0f0f0f0f0f | (v & 0x0f0f0f0f0f0f0f0f) << 4;
    }

    // ---------------------------------------------------------------- other data

    /// <summary>IS_NONPCMSYNC: size of the words if the last bytes are the two sync words of SMPTE 337, else 0.</summary>
    private static int SyncBits(int bits, ulong state) => bits switch
    {
        16 => (state & 0xFFFF0FFFF0) == 0x4E1F0F8720 ? 16 : 0,
        20 => (state & 0x0FFFF00FFFF0) == 0x04E1F00F8720 ? 16 : (state & 0xFFFFF0FFFFF0) == 0x4E1F60F872A0 ? 20 : 0,
        _ => (state & 0x0FFFFF00FFFFF0) == 0x04E1F600F872A0 ? 20 : (state & 0xFFFFFF0FFFFFF0) == 0x7E1F690F872A50 ? 24 : 0,
    };

    /// <summary>s302m_non_pcm_inspect: finds out what the samples are, and where the data begins and how many bits it has; false to drop the packet.</summary>
    private bool Inspect(ReadOnlySpan<byte> data, out int offset, out int length)
    {
        (offset, length) = (-1, 0);
        if (_channels == 2)
        {
            int pair = (_bits + 4) * 2 / 8, sync = 0, at = 0;
            if (data.Length < 2 * pair) return false;
            ulong state = 0;
            while (sync == 0 && at < data.Length)
            {
                state = state << 8 | data[at++];
                sync = SyncBits(_bits, state);
            }
            if (sync != 0)
            {
                if (data.Length - at < pair)
                {
                    Log.Error("truncated non-pcm frame detected");
                    return false;
                }
                _wordBits = sync;
                var br = new BitReader(data.Slice(at, pair));
                br.Skip(_bits - 16);
                int type = (int)(Reverse(br.Read(5)) >> 27);
                if (_type == -1) _type = type;
                else if (_type != type) return false;
                if (_mode == NonPcm.Copy) return true;
                if (_mode == NonPcm.Drop) return false;
                br.Skip(15);
                length = (int)(Reverse(br.Read(_bits)) >> 32 - sync);
                offset = at + pair;
                return true;
            }
        }
        if (_type != -1) return false;
        _type = Pcm;
        return true;
    }

    private static uint Reverse(uint v) => (uint)(BinaryPrimitives.ReverseEndianness(ReverseBits((ulong)v)) >> 32);

    /// <summary>s302m_setup_non_pcm_handling: false, and another mode, if there is no decoder for the data.</summary>
    private bool OpenInner()
    {
        if (_type == DolbyEType)
        {
            _inner = new(new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Dolby_e }, _innerOptions);
            return true;
        }
        Log.Error($"decode of non-pcm data type {_type} is not supported");
        _mode = _mode == NonPcm.DecodeElseCopy ? NonPcm.Copy : NonPcm.Drop;
        return false;
    }

    /// <summary>False if there is no frame because the packet is to be discarded.</summary>
    private bool DecodeInner(Packet pkt, ReadOnlySpan<byte> data, int offset, int bits, Frame f, bool discard)
    {
        var inner = _inner!;
        int words = bits / _wordBits, bytes = _wordBits + 7 >> 3;
        words += words & 1;
        int size = (_bits + 4) * 2 / 8 * (words / 2);
        if (offset < 0 || offset >= data.Length || offset + size > data.Length) throw SharpFFException.InvalidData("non-pcm data is cut off");
        Unpack(data.Slice(offset, size), _innerPacket.Alloc(words * bytes), bytes == 2 ? Words.BigEndian16 : Words.BigEndian24);
        _innerPacket.CopyProps(pkt);
        inner.Send(_innerPacket);
        if (!inner.TryReceive(_innerFrame)) return discard ? false : throw SharpFFException.InvalidData("no non-pcm frame");

        if (!_formatSet)
        {
            (Par.SampleFormat, Par.SampleRate, Par.ChannelLayout) = (inner.Par.SampleFormat, inner.Par.SampleRate, inner.Par.ChannelLayout);
            _formatSet = true;
        }
        else if (Par.SampleFormat != inner.Par.SampleFormat || Par.SampleRate != inner.Par.SampleRate || !Par.ChannelLayout.Equals(_innerFrame.ChannelLayout))
            throw SharpFFException.InvalidData("varying non-pcm stream parameters not supported");
        f.MoveFrom(_innerFrame);
        f.SideData?.Clear(); // SetTiming adds that of the packet again
        return true;
    }
}
