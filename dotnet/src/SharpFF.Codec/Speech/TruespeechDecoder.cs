// Port of libavcodec/truespeech.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using static SharpFF.Codec.Speech.TruespeechTables;

namespace SharpFF.Codec.Speech;

/// <summary>DSP Group TrueSpeech: 32 byte blocks of 240 samples.</summary>
internal sealed class TruespeechDecoder : Decoder
{
    private readonly short[] _vector = new short[8], _tmp1 = new short[8], _tmp2 = new short[8], _tmp3 = new short[8];
    private readonly short[] _cvector = new short[8], _newvec = new short[60], _filters = new short[32];
    private readonly int[] _offset1 = new int[2], _offset2 = new int[4], _pulseOff = new int[4], _pulsePos = new int[4], _pulseVal = new int[4];
    private readonly int[] _filtbuf = new int[146], _prevfilt = new int[8];
    private bool _flag;
    private int _filtval;
    private short[] _out = new short[240];

    public TruespeechDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (Par.ChannelLayout.Channels != 1) throw SharpFFException.NotSupported($"Channel count {Par.ChannelLayout.Channels}");
        Par.ChannelLayout = ChannelLayout.Mono;
        Par.SampleFormat = SampleFormat.S16;
    }

    protected override void Decode(Packet packet)
    {
        int blocks = packet.Size / 32;
        if (blocks == 0) throw SharpFFException.InvalidData($"Too small input buffer ({packet.Size} bytes), need at least 32 bytes");
        if (_out.Length < blocks * 240) _out = new short[blocks * 240];
        for (int j = 0; j < blocks; j++)
        {
            ReadBlock(packet.Data.Slice(32 * j, 32));
            CorrelateFilter();
            MergeFilters();
            for (int i = 0; i < 4; i++)
            {
                var o = _out.AsSpan(240 * j + 60 * i, 60);
                TwoPointFilter(i);
                PlacePulses(o, i);
                _filtbuf.AsSpan(60, 86).CopyTo(_filtbuf);
                for (int k = 0; k < 60; k++)
                {
                    _filtbuf[k + 86] = o[k] + _newvec[k] - (o[k] >> 3);
                    o[k] += _newvec[k];
                }
                Synth(o, i);
            }
            for (int i = 0; i < 8; i++) _prevfilt[i] = _cvector[i];
        }
        var f = NewFrame();
        f.AllocAudio(SampleFormat.S16, ChannelLayout.Mono, blocks * 240, Par.SampleRate);
        Bytes.Write(_out.AsSpan(0, blocks * 240), f.AudioData(0));
        SetTiming(f, packet);
        Output(f);
    }

    private void ReadBlock(ReadOnlySpan<byte> input)
    {
        Span<byte> buf = stackalloc byte[32];
        for (int i = 0; i < 32; i += 4) BinaryPrimitives.WriteUInt32BigEndian(buf[i..], BinaryPrimitives.ReadUInt32LittleEndian(input[i..]));
        var gb = new BitReader(buf);
        _vector[7] = TsCb7[(int)gb.Read(3)];
        _vector[6] = TsCb6[(int)gb.Read(3)];
        _vector[5] = TsCb5[(int)gb.Read(3)];
        _vector[4] = TsCb4[(int)gb.Read(4)];
        _vector[3] = TsCb3[(int)gb.Read(4)];
        _vector[2] = TsCb2[(int)gb.Read(4)];
        _vector[1] = TsCb1[(int)gb.Read(5)];
        _vector[0] = TsCb0[(int)gb.Read(5)];
        _flag = gb.ReadBit();
        _offset1[0] = (int)gb.Read(4) << 4;
        for (int i = 3; i >= 0; i--) _offset2[i] = (int)gb.Read(7);
        _offset1[1] = (int)gb.Read(4);
        _pulseVal[1] = (int)gb.Read(14);
        _pulseVal[0] = (int)gb.Read(14);
        _offset1[1] |= (int)gb.Read(4) << 4;
        _pulseVal[3] = (int)gb.Read(14);
        _pulseVal[2] = (int)gb.Read(14);
        for (int i = 0; i < 4; i++)
        {
            _offset1[0] |= gb.ReadBit1() << i;
            _pulsePos[i] = (int)gb.Read(27);
            _pulseOff[i] = (int)gb.Read(4);
        }
    }

    private void CorrelateFilter()
    {
        Span<short> tmp = stackalloc short[8];
        for (int i = 0; i < 8; i++)
        {
            _cvector.AsSpan(0, i).CopyTo(tmp);
            for (int j = 0; j < i; j++) _cvector[j] += (short)((tmp[i - j - 1] * _vector[i] + 0x4000) >> 15);
            _cvector[i] = (short)((8 - _vector[i]) >> 3);
        }
        for (int i = 0; i < 8; i++) _cvector[i] = (short)((_cvector[i] * TsDecay9941000[i]) >> 15);
        _filtval = _vector[0];
    }

    private void MergeFilters()
    {
        for (int i = 0; i < 8; i++)
        {
            int c = _cvector[i], p = _prevfilt[i];
            _filters[i] = _flag ? (short)((c * 10923 + p * 21846 + 16384) >> 15) : (short)p;
            _filters[i + 8] = _flag ? (short)((c * 21846 + p * 10923 + 16384) >> 15) : (short)c;
            _filters[i + 16] = _filters[i + 24] = (short)c;
        }
    }

    private void TwoPointFilter(int quart)
    {
        int t = _offset2[quart];
        if (t == 127)
        {
            Array.Clear(_newvec);
            return;
        }
        Span<short> tmp = stackalloc short[146 + 60];
        for (int i = 0; i < 146; i++) tmp[i] = (short)_filtbuf[i];
        int off = Math.Clamp(t / 25 + _offset1[quart >> 1] + 18, 0, 145), p = 145 - off;
        int f0 = TsOrder2Coeffs[t % 25 * 2], f1 = TsOrder2Coeffs[t % 25 * 2 + 1];
        for (int i = 0; i < 60; i++) _newvec[i] = tmp[146 + i] = (short)((tmp[p + i] * f0 + tmp[p + i + 1] * f1 + 0x2000) >> 14);
    }

    private void PlacePulses(Span<short> o, int quart)
    {
        Span<short> tmp = stackalloc short[7];
        o.Clear();
        int val = _pulseVal[quart];
        for (int i = 0; i < 7; i++, val >>= 2) tmp[6 - i] = TsPulseScales[_pulseOff[quart] * 4 + (val & 3)];
        int n = 0;
        Place(o, 0, _pulsePos[quart] >> 15, 30, 3, tmp, ref n);
        Place(o, 30, _pulsePos[quart] & 0x7FFF, 0, 4, tmp, ref n);

        static void Place(Span<short> o, int start, int coef, int p, int count, ReadOnlySpan<short> tmp, ref int n)
        {
            for (int i = start; i < start + 30 && count > 0; i++)
            {
                int t = TsPulseValues[p++];
                if (coef >= t) coef -= t;
                else
                {
                    o[i] = tmp[n++];
                    p += 30;
                    count--;
                }
            }
        }
    }

    private void Synth(Span<short> o, int quart)
    {
        Span<int> t = stackalloc int[8];
        ReadOnlySpan<short> f = _filters.AsSpan(quart * 8, 8);
        Span<short> h = _tmp1.AsSpan(0, 8);
        for (int i = 0; i < 60; i++)
        {
            int sum = 0;
            for (int k = 0; k < 8; k++) sum += h[k] * f[k];
            o[i] = (short)Math.Clamp(o[i] + ((sum + 0x800) >> 12), -0x7FFE, 0x7FFE);
            Push(h, o[i]);
        }
        for (int i = 0; i < 8; i++) t[i] = (TsDecay3564[i] * f[i]) >> 15;
        h = _tmp2.AsSpan(0, 8);
        for (int i = 0; i < 60; i++)
        {
            int sum = 0;
            for (int k = 0; k < 8; k++) sum += h[k] * t[k];
            Push(h, o[i]);
            o[i] += (short)(-sum >> 12);
        }
        for (int i = 0; i < 8; i++) t[i] = (TsDecay34[i] * f[i]) >> 15;
        h = _tmp3.AsSpan(0, 8);
        for (int i = 0; i < 60; i++)
        {
            int sum = o[i] * (1 << 12);
            for (int k = 0; k < 8; k++) sum += h[k] * t[k];
            Push(h, (short)Math.Clamp((sum + 0x800) >> 12, -0x7FFE, 0x7FFE));
            sum = ((h[1] * (_filtval - (_filtval >> 2))) >> 4) + sum;
            sum -= sum >> 3;
            o[i] = (short)Math.Clamp((sum + 0x800) >> 12, -0x7FFE, 0x7FFE);
        }
    }

    private static void Push(Span<short> h, short v)
    {
        h[..7].CopyTo(h[1..]);
        h[0] = v;
    }
}
