// Port of read_usac_sbr_data in libavcodec/aacsbr_template.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal sealed partial class SbrContext
{
    /// <summary>The last header was a USAC header, which allows eight envelopes.</summary>
    private bool _usac;

    /// <summary>ff_aac_sbr_decode_usac_data: reads the SBR data of a SCE or CPE.</summary>
    public void ReadUsac(ref BitReader br, in UsacSbrHeader defaults, int sampleRate, ElementType type, bool independent)
    {
        _reset = false;
        _usac = true;
        SampleRate = sampleRate;
        _type = (int)type;
        bool info = independent || br.ReadBit(), header = info && (independent || br.ReadBit());
        if (info)
        {
            _ampResHeader = br.ReadBit();
            _spectrum = _spectrum with { XoverBand = (int)br.Read(4) }; // does not cause a reset by itself
            br.Skip(1); // bs_sbr_preprocessing
        }
        if (header)
        {
            if (br.ReadBit())
            {
                int oldLimiterBands = _limiterBands;
                var d = defaults;
                SetSpectrum(new(d.StartFreq, d.StopFreq, _spectrum.XoverBand, d.FreqScale, d.AlterScale, d.NoiseBands));
                (_limiterBands, _limiterGains, _interpolate, _smoothing) = (d.LimiterBands, d.LimiterGains, d.Interpolate, !d.SmoothingMode);
                if (_limiterBands != oldLimiterBands && !_reset) MakeLimiterTable();
            }
            else ReadHeader(ref br, true);
            _start = true;
        }
        // Save some state from the previous frame.
        (_kxOld, _mOld, _pushed) = (_kx, _m, true);
        if (_reset) Rebuild();
        _ready = true;
        if (type == ElementType.Cpe ? ReadPairData(ref br, 16, independent) : ReadSingleData(ref br, 16, independent)) return;
        TurnOff();
        throw SharpFFException.InvalidData("invalid USAC SBR data");
    }
}
