namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterAudioDynamics()
    {
        Add("acompressor", static () => new CompressorFilter(false));
        Add("sidechaincompress", static () => new CompressorFilter(true));
        Add("agate", static () => new GateFilter(false));
        Add("sidechaingate", static () => new GateFilter(true));
        Add("alimiter", static () => new LimiterFilter());
        Add("compand", static () => new CompandFilter());
        Add("speechnorm", static () => new SpeechNormFilter());
        Add("dynaudnorm", static () => new DynAudNormFilter());
        Add("deesser", static () => new DeesserFilter());
        Add("mcompand", static () => new MultibandCompandFilter());
        Add("adynamicsmooth", static () => new DynamicSmoothFilter());
        Add("adynamicequalizer", static () => new DynamicEqualizerFilter());
    }

    static partial void RegisterAudioEffects()
    {
        Add("afftdn", static () => new FftDenoiseFilter());
        Add("anlmdn", static () => new NlmDenoiseFilter());
        Add("dialoguenhance", static () => new DialogueEnhanceFilter());
        Add("adrc", static () => new AdrcFilter());
        Add("apsyclip", static () => new PsyClipFilter());
        Add("aspectralstats", static () => new SpectralStatsFilter());
        Add("afftfilt", static () => new FftFilterFilter());
        Add("hdcd", static () => new HdcdFilter());
        Add("adeclick", static () => new DeclickFilter(false));
        Add("adeclip", static () => new DeclickFilter(true));
        Add("afir", static () => new FirFilter());
        Add("firequalizer", static () => new FirEqualizerFilter());
        Add("aiir", static () => new IirFilter());
        Add("afwtdn", static () => new WaveletDenoiseFilter());
        Add("headphone", static () => new HeadphoneFilter());
        Add("surround", static () => new SurroundFilter());
        Add("arnndn", static () => new RnnDenoiseFilter());
        Add("aphasemeter", static () => new PhaseMeterFilter());
        Add("afdelaysrc", static () => new FractionalDelaySource());
        Add("hilbert", static () => new HilbertSource());
        Add("sinc", static () => new SincSource());
        Add("afirsrc", static () => new FirSource());
        Add("afireqsrc", static () => new FirEqualizerSource());
        Add("anoisesrc", static () => new NoiseSource());
        Add("amultiply", static () => new MultiplyFilter());
        Add("acrossover", static () => new CrossoverFilter());
        Add("acrossfade", static () => new CrossFadeFilter());
        Add("aderivative", static () => new DerivativeFilter(false));
        Add("aintegral", static () => new DerivativeFilter(true));
        Add("atilt", static () => new TiltFilter());
        Add("aeval", static () => new EvalFilter());
        Add("aevalsrc", static () => new EvalSource());
        Add("extrastereo", static () => new ExtraStereoFilter());
        Add("crossfeed", static () => new CrossfeedFilter());
        Add("dcshift", static () => new DcShiftFilter());
        Add("tremolo", static () => new TremoloFilter());
        Add("vibrato", static () => new VibratoFilter());
        Add("acontrast", static () => new ContrastFilter());
        Add("chorus", static () => new ChorusFilter());
        Add("flanger", static () => new FlangerFilter());
        Add("aphaser", static () => new PhaserFilter());
        Add("adelay", static () => new DelayFilter());
        Add("acrusher", static () => new CrusherFilter());
        Add("adecorrelate", static () => new DecorrelateFilter());
        Add("adenorm", static () => new DenormFilter());
        Add("aemphasis", static () => new EmphasisFilter());
        Add("aexciter", static () => new ExciterFilter());
        Add("apulsator", static () => new PulsatorFilter());
        Add("asoftclip", static () => new SoftClipFilter());
        Add("haas", static () => new HaasFilter());
        Add("stereotools", static () => new StereoToolsFilter());
        Add("stereowiden", static () => new StereoWidenFilter());
        Add("virtualbass", static () => new VirtualBassFilter());
        Add("crystalizer", static () => new CrystalizerFilter());
        Add("compensationdelay", static () => new CompensationDelayFilter());
        Add("asubboost", static () => new SubBoostFilter());
        Add("asubcut", static () => new SuperCutFilter(SuperCut.SubCut));
        Add("asupercut", static () => new SuperCutFilter(SuperCut.SuperCut));
        Add("asuperpass", static () => new SuperCutFilter(SuperCut.SuperPass));
        Add("asuperstop", static () => new SuperCutFilter(SuperCut.SuperStop));
        Add("afreqshift", static () => new FrequencyShiftFilter(false));
        Add("aphaseshift", static () => new FrequencyShiftFilter(true));
        Add("anequalizer", static () => new NEqualizerFilter());
        Add("superequalizer", static () => new SuperEqualizerFilter());
        Add("arls", static () => new ArlsFilter());
        Add("anlms", static () => new AnlmsFilter(false));
        Add("anlmf", static () => new AnlmsFilter(true));
        Add("aap", static () => new AapFilter());
        Add("earwax", static () => new EarwaxFilter());
        Add("channelmap", static () => new ChannelMapFilter());
        Add("channelsplit", static () => new ChannelSplitFilter());
        Add("amerge", static () => new AMergeFilter());
        Add("join", static () => new JoinFilter());
        Add("apad", static () => new AudioPadFilter());
        Add("asetnsamples", static () => new SetSamplesFilter());
        Add("asetrate", static () => new SetRateFilter());
    }

    static partial void RegisterAudioAnalysis()
    {
        Add("silencedetect", static () => new SilenceDetectFilter());
        Add("silenceremove", static () => new SilenceRemoveFilter());
        Add("volumedetect", static () => new VolumeDetectFilter());
        Add("asdr", static () => new SdrFilter(0));
        Add("asisdr", static () => new SdrFilter(1));
        Add("apsnr", static () => new SdrFilter(2));
        Add("axcorrelate", static () => new CrossCorrelateFilter());
        Add("drmeter", static () => new DrMeterFilter());
        Add("ebur128", static () => new Ebur128Filter());
        Add("replaygain", static () => new ReplayGainFilter());
        Add("astats", static () => new StatsFilter());
    }
}
