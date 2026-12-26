// Port of libavcodec/g728dec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>ITU G.728 low delay CELP, 5 bytes and 20 samples per frame.</summary>
internal sealed class G728Decoder : Decoder
{
    private const int Idim = 5, Lpc = 50, LpcLg = 10, LpcW = 10, Nfrsz = 20, Nonr = 35, NonrLg = 20, Nsbsz = 105, Nsbgsz = 34, Nupdate = 4;
    private const float Goff = 32f, Atten = 0.75f;
    private static readonly float[] s_gqDb = new float[8], s_yDb = new float[128], s_wnr = new float[Nsbsz], s_wnrg = new float[Nsbgsz], s_facv = new float[Lpc];

    private readonly float[] _a = new float[Lpc], _sb = new float[Nsbsz], _sbg = new float[Nsbgsz], _gp = new float[LpcLg], _atmp = new float[Lpc];
    private readonly float[] _rexp = new float[Lpc + 1], _rexpg = new float[LpcLg + 1], _r = new float[Lpc + 1];
    private float[] _out = new float[2 * Nfrsz];
    private float _alpha;
    private bool _valid;

    static G728Decoder()
    {
        for (int i = 0; i < 8; i++) s_gqDb[i] = 10f * MathF.Log10(Ra288Tables.Amptable[i] * Ra288Tables.Amptable[i]);
        Span<float> cby = stackalloc float[Idim];
        for (int i = 0; i < 128; i++)
        {
            for (int j = 0; j < Idim; j++) cby[j] = Ra288Tables.Codetable[Idim * i + j] * (1f / (1 << 11));
            s_yDb[i] = 10f * MathF.Log10(Celp.Dot(cby, cby, Idim) / Idim);
        }
        for (int i = 0; i < Nsbsz; i++) s_wnr[i] = Ra288Tables.G728Wnr[Nsbsz - 1 - i] * (1f / (1 << 15));
        for (int i = 0; i < Nsbgsz; i++) s_wnrg[i] = Ra288Tables.G728Wnrg[Nsbgsz - 1 - i] * (1f / (1 << 15));
        for (int i = 0; i < Lpc; i++) s_facv[i] = Ra288Tables.G728Facv[i] * (1f / (1 << 14));
    }

    public G728Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Par.SampleFormat = SampleFormat.Flt;
        if (Par.SampleRate == 0) Par.SampleRate = 8000;
        Par.ChannelLayout = ChannelLayout.Mono;
        Init();
    }

    private void Init()
    {
        foreach (var x in (float[][])[_a, _sb, _sbg, _gp, _atmp, _rexp, _rexpg, _r]) Array.Clear(x);
        _gp[0] = -1f;
        _sbg.AsSpan(Nsbgsz - Nupdate).Fill(-Goff);
        (_valid, _alpha) = (false, 0);
    }

    protected override void Decode(Packet packet)
    {
        int frames = packet.Size / 5;
        if (frames == 0) throw SharpFFException.InvalidData("packet too small");
        if (_out.Length < frames * Nfrsz) _out = new float[frames * Nfrsz];
        var gb = new BitReader(packet.Data);
        for (int i = 0; i < frames; i++) DecodeFrame(ref gb, _out.AsSpan(i * Nfrsz, Nfrsz));
        var f = NewFrame();
        f.AllocAudio(SampleFormat.Flt, ChannelLayout.Mono, frames * Nfrsz, Par.SampleRate);
        Bytes.Write(_out.AsSpan(0, frames * Nfrsz), f.AudioData(0));
        SetTiming(f, packet);
        Output(f);
    }

    private void DecodeFrame(ref BitReader gb, Span<float> dst)
    {
        Span<float> et = stackalloc float[Idim], gptmp = stackalloc float[LpcLg];
        gptmp.Clear();
        int gstate = Nsbgsz - 2;
        for (int idx = 0; idx < Nupdate; idx++)
        {
            float gainDb = 0;
            for (int i = 0; i < LpcLg; i++) gainDb -= _gp[i] * _sbg[gstate - i];
            gainDb = Math.Clamp(gainDb, -Goff, 28f);
            int si = (int)gb.Read(7), ig = (int)gb.Read(3);
            float gain = MathF.Pow(10f, (gainDb + Goff) * .05f) * Ra288Tables.Amptable[ig] * (1f / (1 << 11));
            for (int i = 0; i < Idim; i++) et[i] = Ra288Tables.Codetable[Idim * si + i] * gain;
            int pos = Nsbsz - Nfrsz + idx * Idim;
            Celp.Synthesis(_sb, pos, _a, et, Idim);
            for (int i = 0; i < Idim; i++)
            {
                _sb[pos + i] = Math.Clamp(_sb[pos + i], -4095f, 4095f);
                dst[idx * Idim + i] = _sb[pos + i] * (1f / (1 << 12));
            }
            float g = s_gqDb[ig] + s_yDb[si] + gainDb;
            _sbg[++gstate] = -Goff > g ? -Goff : g;
            if (idx == 0)
            {
                if (_valid)
                {
                    SpeechCommon.LpcCoefs(_r.AsSpan(1), LpcW, Lpc, _atmp, false, ref _alpha);
                    FloatDsp.Mul(_atmp, _atmp, s_facv);
                }
                SpeechCommon.HybridWindow(LpcLg, Nupdate, NonrLg, _r, _sbg, _rexpg, s_wnrg, Atten);
                if (_r[LpcLg] != 0f)
                {
                    SpeechCommon.LpcCoefs(_r, 0, LpcLg, gptmp, false, ref _alpha);
                    FloatDsp.Mul(_gp, gptmp, Ra288Tables.GainBwTab[..LpcLg]);
                }
                _sbg.AsSpan(Nupdate, LpcLg + NonrLg).CopyTo(_sbg);
                gstate = Nsbgsz - 1 - Nupdate;
            }
            else if (idx == 1 && _valid) _atmp.CopyTo(_a, 0);
        }
        SpeechCommon.HybridWindow(Lpc, Nfrsz, Nonr, _r, _sb, _rexp, s_wnr, Atten);
        _valid = _r[Lpc] != 0f;
        if (_valid) SpeechCommon.LpcCoefs(_r, 0, LpcW, _atmp, false, ref _alpha);
        _sb.AsSpan(Nfrsz, Lpc + Nonr).CopyTo(_sb);
    }
}
