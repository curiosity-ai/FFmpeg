// Port of libavcodec/gsmdec.c, msgsmdec.c and gsmdec_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>GSM 06.10 full rate, plain (33 byte frames) and Microsoft packed (two frames in 41 .. 65 bytes).</summary>
internal sealed class GsmDecoder : Decoder
{
    private const int FrameSize = 160, BlockSize = 33, MsBlockSize = 65, MsnMinBlockSize = 41;
    /// <summary>ff_gsm_apcm_bits: row of apcm_bits per mode and subframe.</summary>
    private static ReadOnlySpan<byte> ApcmRows =>
    [
        10, 10, 10, 10, 10, 10, 10, 6, 10, 10, 7, 5, 10, 8, 5, 5, 9, 5, 5, 5, 5, 5, 5, 1, 5, 5, 2, 0, 5, 3, 0, 0, 4, 0, 0, 0,
    ];

    private readonly bool _ms;
    private readonly short[] _ref = new short[280], _out = new short[2 * FrameSize];
    private readonly int[] _v = new int[9], _lar = new int[16];
    private int _larIdx, _msr;

    public GsmDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _ms = Par.CodecId == CodecId.Gsm_ms;
        Par.ChannelLayout = ChannelLayout.Mono;
        if (Par.SampleRate == 0) Par.SampleRate = 8000;
        Par.SampleFormat = SampleFormat.S16;
        Par.FrameSize = _ms ? 2 * FrameSize : FrameSize;
        if (!_ms) Par.BlockAlign = BlockSize;
        else if (Par.BlockAlign == 0) Par.BlockAlign = MsBlockSize;
        else if (Par.BlockAlign < MsnMinBlockSize || Par.BlockAlign > MsBlockSize || (Par.BlockAlign - MsnMinBlockSize) % 3 != 0)
            throw SharpFFException.InvalidData($"Invalid block alignment {Par.BlockAlign}");
    }

    protected override void ResetState()
    {
        Array.Clear(_ref);
        Array.Clear(_v);
        Array.Clear(_lar);
        _larIdx = _msr = 0;
    }

    protected override void Decode(Packet packet)
    {
        var data = packet.Data;
        bool first = true;
        while (data.Length > 0)
        {
            if (data.Length < Par.BlockAlign) throw SharpFFException.InvalidData("Packet is too small");
            if (_ms)
            {
                int mode = (MsBlockSize - Par.BlockAlign) / 3;
                var gb = new Reader(data[..Math.Min(data.Length, MsBlockSize)], true);
                DecodeBlock(_out, ref gb, mode);
                DecodeBlock(_out.AsSpan(FrameSize), ref gb, mode);
            }
            else
            {
                var gb = new Reader(data, false);
                if (gb.Read(4) != 0xd) Log.Warn("Missing GSM magic!");
                DecodeBlock(_out, ref gb, 0);
            }
            data = data[Par.BlockAlign..];
            MoreInPacket = data.Length > 0;
            var f = NewFrame();
            f.AllocAudio(SampleFormat.S16, ChannelLayout.Mono, Par.FrameSize, Par.SampleRate);
            Bytes.Write(_out.AsSpan(0, Par.FrameSize), f.AudioData(0));
            SetTiming(f, packet);
            if (!first) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            first = false;
            Output(f);
        }
    }

    /// <summary>Either bit order; the largest field has 7 bits.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data, bool le)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private ulong _acc;
        private int _n, _pos;

        public int Read(int n)
        {
            if (_n < n)
            {
                uint v = 0;
                if (_data.Length - _pos >= 4) v = le ? BinaryPrimitives.ReadUInt32LittleEndian(_data[_pos..]) : BinaryPrimitives.ReadUInt32BigEndian(_data[_pos..]);
                else
                    for (int i = 0; i < 4 && _pos + i < _data.Length; i++) v |= (uint)_data[_pos + i] << (le ? 8 * i : 24 - 8 * i);
                _pos += 4;
                _acc = le ? _acc | (ulong)v << _n : _acc << 32 | v;
                _n += 32;
            }
            int mask = (1 << n) - 1;
            _n -= n;
            if (!le) return (int)(_acc >> _n) & mask;
            int r = (int)_acc & mask;
            _acc >>= n;
            return r;
        }
    }

    private static int Mult(int a, int b) => (a * b + (1 << 14)) >> 15;
    private static int LogArea(int coded, int factor, int offset) => Mult((coded << 10) - offset, factor) * 2;

    private static int Rrp(int filtered)
    {
        int abs = Math.Abs(filtered);
        if (abs < 11059) abs <<= 1;
        else if (abs < 20070) abs += 11059;
        else abs = (abs >> 2) + 26112;
        return filtered < 0 ? -abs : abs;
    }

    private void DecodeBlock(Span<short> samples, ref Reader gb, int mode)
    {
        var lar = _lar.AsSpan(8 * _larIdx, 8);
        lar[0] = LogArea(gb.Read(6), 13107, 1 << 15);
        lar[1] = LogArea(gb.Read(6), 13107, 1 << 15);
        lar[2] = LogArea(gb.Read(5), 13107, (1 << 14) + 2048 * 2);
        lar[3] = LogArea(gb.Read(5), 13107, (1 << 14) - 2560 * 2);
        lar[4] = LogArea(gb.Read(4), 19223, (1 << 13) + 94 * 2);
        lar[5] = LogArea(gb.Read(4), 17476, (1 << 13) - 1792 * 2);
        lar[6] = LogArea(gb.Read(3), 31454, (1 << 12) - 341 * 2);
        lar[7] = LogArea(gb.Read(3), 29708, (1 << 12) - 1144 * 2);
        for (int i = 0; i < 4; i++)
        {
            int pos = 120 + 40 * i;
            int lag = Math.Clamp(gb.Read(7), 40, 120), gain = GsmTables.GsmLongTermGainTab[gb.Read(2)], offset = gb.Read(2);
            var dst = _ref.AsSpan(pos, 40);
            var src = _ref.AsSpan(pos - lag, 40);
            for (int j = 0; j < dst.Length; j++) dst[j] = (short)Mult(gain, src[j]);
            var bits = GsmTables.ApcmBits.Slice(13 * ApcmRows[4 * mode + i], 13);
            var tab = GsmTables.GsmDequantTab.Slice(8 * gb.Read(6), 8);
            for (int j = 0; j < 13; j++) dst[offset + 3 * j] += tab[GsmTables.GsmRequantTab[8 * bits[j] + gb.Read(bits[j])]];
        }
        _ref.AsSpan(160, 120).CopyTo(_ref);
        ShortTermSynth(samples, _ref.AsSpan(120, 160));
        int msr = _msr;
        foreach (ref short s in samples[..160])
        {
            msr = MathUtil.ClipInt16(s + Mult(msr, 28180));
            s = (short)(MathUtil.ClipInt16(msr * 2) & ~7);
        }
        _msr = msr;
    }

    private void ShortTermSynth(Span<short> dst, ReadOnlySpan<short> src)
    {
        Span<int> rrp = stackalloc int[8];
        ReadOnlySpan<int> lar = _lar.AsSpan(8 * _larIdx, 8), prev = _lar.AsSpan(8 * (_larIdx ^ 1), 8);
        for (int i = 0; i < 8; i++) rrp[i] = Rrp((prev[i] >> 2) + (prev[i] >> 1) + (lar[i] >> 2));
        Filter(dst[..13], src[..13], rrp);
        for (int i = 0; i < 8; i++) rrp[i] = Rrp((prev[i] >> 1) + (lar[i] >> 1));
        Filter(dst[13..27], src[13..27], rrp);
        for (int i = 0; i < 8; i++) rrp[i] = Rrp((prev[i] >> 2) + (lar[i] >> 1) + (lar[i] >> 2));
        Filter(dst[27..40], src[27..40], rrp);
        for (int i = 0; i < 8; i++) rrp[i] = Rrp(lar[i]);
        Filter(dst[40..160], src[40..160], rrp);
        _larIdx ^= 1;
    }

    private void Filter(Span<short> dst, ReadOnlySpan<short> src, ReadOnlySpan<int> rrp)
    {
        int[] v = _v;
        for (int n = 0; n < dst.Length; n++)
        {
            int x = src[n];
            for (int i = 7; i >= 0; i--)
            {
                x -= Mult(rrp[i], v[i]);
                v[i + 1] = v[i] + Mult(rrp[i], x);
            }
            v[0] = x;
            dst[n] = (short)x;
        }
    }
}
