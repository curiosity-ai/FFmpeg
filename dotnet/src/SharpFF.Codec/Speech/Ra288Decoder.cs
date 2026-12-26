// Port of libavcodec/ra288.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>RealAudio 2.0 (28.8K).</summary>
internal sealed class Ra288Decoder : Decoder
{
    private const int BlockSize = 5, Blocks = 32;
    private readonly float[] _spLpc = new float[36], _gainLpc = new float[10], _spHist = new float[111], _spRec = new float[37];
    private readonly float[] _gainHist = new float[38], _gainRec = new float[11], _out = new float[BlockSize * Blocks];

    public Ra288Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Par.ChannelLayout = ChannelLayout.Mono;
        Par.SampleFormat = SampleFormat.Flt;
        if (Par.SampleRate == 0) Par.SampleRate = 8000;
        if (Par.BlockAlign != 38) throw SharpFFException.NotSupported("unsupported block align");
    }

    private void DecodeBlock(float gain, int cb)
    {
        Span<float> buffer = stackalloc float[5];
        const int Block = 70 + 36, Gain = 28;
        _spHist.AsSpan(75, 36).CopyTo(_spHist.AsSpan(70));
        float sum = 32f;
        for (int i = 0; i < 10; i++) sum -= _gainHist[Gain + 9 - i] * _gainLpc[i];
        sum = Math.Clamp(sum, 0f, 60f);
        double sumsum = Math.Exp(sum * 0.1151292546497) * gain * (1.0 / (1 << 23));
        for (int i = 0; i < 5; i++) buffer[i] = (float)(Ra288Tables.Codetable[5 * cb + i] * sumsum);
        sum = Celp.Dot(buffer, buffer, 5);
        sum = (float)(sum > 5.0 / (1 << 24) ? sum : 5.0 / (1 << 24));
        _gainHist.AsSpan(Gain + 1, 9).CopyTo(_gainHist.AsSpan(Gain));
        _gainHist[Gain + 9] = (float)(10 * Math.Log10(sum) + (10 * Math.Log10((1 << 24) / 5.0) - 32));
        Celp.Synthesis(_spHist, Block, _spLpc, buffer, 5);
    }

    private static void BackwardFilter(float[] hist, float[] rec, ReadOnlySpan<float> window, float[] lpc, ReadOnlySpan<float> tab, int order, int n, int nonRec, int move)
    {
        Span<float> temp = stackalloc float[37];
        SpeechCommon.HybridWindow(order, n, nonRec, temp, hist, rec, window, 0.5625f);
        float err = 0;
        if (SpeechCommon.LpcCoefs(temp, 0, order, lpc, true, ref err)) FloatDsp.Mul(lpc, lpc, tab[..order]);
        hist.AsSpan(n, move).CopyTo(hist);
    }

    protected override void Decode(Packet packet)
    {
        var data = packet.Data;
        bool first = true;
        while (data.Length > 0)
        {
            if (data.Length < Par.BlockAlign) throw SharpFFException.InvalidData($"Error! Input buffer is too small [{data.Length}<{Par.BlockAlign}]");
            var gb = new BitReaderLE(data[..Par.BlockAlign]);
            for (int i = 0; i < Blocks; i++)
            {
                float gain = Ra288Tables.Amptable[(int)gb.Read(3)];
                DecodeBlock(gain, (int)gb.Read(6 + (i & 1)));
                _spHist.AsSpan(70 + 36, BlockSize).CopyTo(_out.AsSpan(i * BlockSize));
                if ((i & 7) != 3) continue;
                BackwardFilter(_spHist, _spRec, Ra288Tables.SynWindow, _spLpc, Ra288Tables.SynBwTab, 36, 40, 35, 70);
                BackwardFilter(_gainHist, _gainRec, Ra288Tables.GainWindow, _gainLpc, Ra288Tables.GainBwTab, 10, 8, 20, 28);
            }
            data = data[Par.BlockAlign..];
            MoreInPacket = data.Length > 0;
            var f = NewFrame();
            f.AllocAudio(SampleFormat.Flt, ChannelLayout.Mono, _out.Length, Par.SampleRate);
            Bytes.Write(_out, f.AudioData(0));
            SetTiming(f, packet);
            if (!first) f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
            first = false;
            Output(f);
        }
    }
}
