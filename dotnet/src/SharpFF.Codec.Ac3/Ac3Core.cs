// Port of libavcodec/ac3dec.c, ac3dec_float.c and the downmix of ac3dsp.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Ac3;

/// <summary>User options of the decoder (the part of AC3DecodeContext that survives a flush).</summary>
internal sealed class Ac3Options
{
    public int DownmixChannels; // 0 = none, 1 = mono, 2 = stereo
    public int TargetLevel;
    public float DrcScale = 1f;
    public bool HeavyCompression, ConsistentNoise;
}

/// <summary>AC3DecodeContext: everything a flush clears. Decodes frames into <see cref="Pcm"/>.</summary>
internal sealed partial class Ac3Core(Ac3Options opt)
{
    public ErrorDetection Detect { get; init; }
    public const int MaxChannels = 7, Eac3MaxChannels = 16, MaxCoefs = 256, BlockSize = 256, MaxBlocks = 6, FrameSamples = MaxBlocks * BlockSize;
    private const int MaxCplBands = 18, SpxMaxBands = 17, FrameBufferSize = 32768;
    private const int ExpReuse = 0, ExpD45 = 3;

    private static readonly float[] s_window = Kbd.Window(5.0, 256);
    private static readonly float[] s_dynamicRange = RangeTable(5, 3, 0x1F, 0x20, 5), s_heavyRange = RangeTable(4, 4, 0xF, 0x10, 4);
    private static ReadOnlySpan<float> ScaleFactors =>
    [
        1f, 0.5f, 0.25f, 0.125f, 0.0625f, 0.03125f, 0.015625f, 0.0078125f, 0.00390625f, 0.001953125f, 0.0009765625f, 0.00048828125f, 0.000244140625f, 0.0001220703125f,
        1f / (1 << 14), 1f / (1 << 15), 1f / (1 << 16), 1f / (1 << 17), 1f / (1 << 18), 1f / (1 << 19), 1f / (1 << 20), 1f / (1 << 21), 1f / (1 << 22), 1f / (1 << 23), 1f / (1 << 24),
        0, 0, 0, 0, 0, 0, 0, // exponents are at most 24; pads the table to a power of two
    ];

    private static float[] RangeTable(int shift, int sign, int mask, int one, int bias)
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = MathF.ScaleB(1f, (i >> shift) - ((i >> 7) << sign) - bias) * ((i & mask) | one);
        return t;
    }

    private readonly Mdct _tx128 = new(128, true), _tx256 = new(256, true);
    private readonly float[] _downmix = new float[2 * MaxChannels];
    private readonly Lfg _lfg = new(0);

    // bit stream information
    private Eac3FrameType _frameType;
    private int _substreamId, _superframeSize, _frameSize, _bitstreamId, _bitstreamMode, _channelMode;
    private bool _lfeOn, _eac3;
    public int BitRate, PrevBitRate, SampleRate, NumBlocks, ExtensionTypeA;
    private IntPair _dialogNormalization, _compressionExists;
    private int _channelMap, _preferredDownmix, _centerMix, _centerMixLtRt, _surroundMix, _surroundMixLtRt, _lfeMixLevel;
    private bool _lfeMixExists;
    private int _dolbySurround, _dolbySurroundEx, _dolbyHeadphone;
    private readonly float[] _levelGain = new float[2];

    // frame syntax
    private int _snrOffsetStrategy;
    private bool _blockSwitchSyntax, _ditherSyntax, _bitAllocSyntax, _fastGainSyntax, _dbaSyntax, _skipSyntax;

    // coupling
    private readonly bool[] _cplInUse = new bool[MaxBlocks], _cplStrategyExists = new bool[MaxBlocks], _inCpl = new bool[MaxChannels], _firstCplCoords = new bool[MaxChannels];
    private readonly bool[] _phaseFlags = new bool[MaxCplBands];
    private readonly byte[] _cplBandStruct = new byte[MaxCplBands], _cplBandSizes = new byte[MaxCplBands + 4];
    private readonly int[] _cplCoords = new int[MaxChannels * MaxCplBands];
    private bool _phaseFlagsInUse, _firstCplLeak;
    private int _numCplBands;

    // channels
    private int _fbwChannels, _channels, _lfeCh, _outputMode, _prevOutputMode, _outChannels;
    private bool _downmixed;
    private readonly float[] _dynamicRange = new float[2], _heavyRange = new float[2];
    private readonly int[] _startFreq = new int[MaxChannels], _endFreq = new int[MaxChannels];
    private int _numRematrixBands;
    private readonly bool[] _rematrix = new bool[4];

    // exponents and bit allocation, [channel * 256 + bin]; channel 0 is the coupling channel
    private readonly int[] _numExpGroups = new int[MaxChannels], _expStrategy = new int[MaxBlocks * MaxChannels];
    private readonly byte[] _dexps = new byte[MaxChannels * MaxCoefs], _bap = new byte[MaxChannels * MaxCoefs];
    private Ac3BitAllocParameters _ba;
    private readonly int[] _snrOffset = new int[MaxChannels], _fastGain = new int[MaxChannels], _dbaSegments = new int[MaxChannels];
    private readonly short[] _psd = new short[MaxChannels * MaxCoefs], _bandPsd = new short[MaxChannels * 50], _mask = new short[MaxChannels * 50];
    private readonly DbaMode[] _dbaMode = new DbaMode[MaxChannels];
    private readonly byte[] _dbaOffsets = new byte[MaxChannels * 8], _dbaLengths = new byte[MaxChannels * 8], _dbaValues = new byte[MaxChannels * 8];
    private readonly bool[] _dither = new bool[MaxChannels], _blockSwitch = new bool[MaxChannels];

    private readonly float[] _coeffs = new float[MaxChannels * MaxCoefs], _transform = new float[MaxChannels * MaxCoefs];
    private readonly float[] _delay = new float[Eac3MaxChannels * BlockSize], _tmp = new float[BlockSize];
    private readonly byte[] _input = new byte[FrameBufferSize + 64];

    /// <summary>output_buffer (16 channels of 1536 samples) followed by output (16 blocks used for channels that are not output and for error concealment).</summary>
    public readonly float[] Pcm = new float[Eac3MaxChannels * FrameSamples + Eac3MaxChannels * BlockSize];
    private const int OutputBase = Eac3MaxChannels * FrameSamples;
    /// <summary>Offsets into <see cref="Pcm"/>.</summary>
    private readonly int[] _outPtr = new int[MaxChannels];
    public readonly int[] ExtendedMap = new int[Eac3MaxChannels];
    public ulong LayoutMask;
    public int AudioServiceType;
    public bool Damaged;

    public int MatrixEncoding
    {
        get
        {
            if (_channelMode != (_outputMode & ~OutputLfe)) return 0;
            if (_channelMode == 2) return _dolbySurround == 2 ? 1 : _dolbyHeadphone == 2 ? 6 : 0; // DOLBY, DOLBYHEADPHONE
            return _channelMode < 6 ? 0 : _dolbySurroundEx switch { 2 => 5, 3 => 4, _ => 0 };      // DOLBYEX, DPLIIZ
        }
    }

    /// <summary>Whether frames carry the downmix levels as side data.</summary>
    public bool HasDownmixInfo => _channelMode > 2 && (_outputMode & ~OutputLfe) > 2;

    public DownmixInfo GetDownmixInfo()
    {
        var g = Ac3Tables.GainLevels;
        return new(_preferredDownmix switch { 1 => DownmixType.LtRt, 2 => DownmixType.LoRo, 3 => DownmixType.ProLogic2, _ => DownmixType.Unknown },
            g[_centerMix], g[_centerMixLtRt], g[_surroundMix], g[_surroundMixLtRt], _lfeMixExists ? Ac3Tables.GainLevelsLfe[_lfeMixLevel] : 0);
    }

    private const int OutputLfe = 8;

    private static Span<T> Row<T>(T[] a, int ch) => a.AsSpan(ch * 256, 256);

    // ---------------------------------------------------------------- frame

    /// <summary>parse_frame_header.</summary>
    private Ac3Error ParseFrameHeader(ref BitReader br)
    {
        var err = Ac3Header.Parse(ref br, out var h);
        if (err != Ac3Error.None) return err;
        _ba.SrCode = h.SrCode;
        _bitstreamId = h.BitstreamId;
        _bitstreamMode = h.BitstreamMode;
        _channelMode = h.ChannelMode;
        _lfeOn = h.LfeOn;
        _ba.SrShift = h.SrShift;
        SampleRate = h.SampleRate;
        BitRate = h.BitRate;
        _channels = h.Channels;
        _fbwChannels = _channels - (_lfeOn ? 1 : 0);
        _lfeCh = _fbwChannels + 1;
        _frameSize = h.FrameSize;
        _superframeSize += h.FrameSize;
        _preferredDownmix = 0;
        if (h.BitstreamId <= 10) (_centerMix, _surroundMix) = (h.CenterMixLevel, h.SurroundMixLevel);
        _centerMixLtRt = _surroundMixLtRt = 4; // -3.0 dB
        _lfeMixExists = false;
        NumBlocks = h.NumBlocks;
        _frameType = h.FrameType;
        _substreamId = h.SubstreamId;
        _dolbySurround = h.DolbySurroundMode;
        _dolbySurroundEx = _dolbyHeadphone = 0;
        if (_lfeOn)
        {
            _startFreq[_lfeCh] = 0;
            _endFreq[_lfeCh] = 7;
            _numExpGroups[_lfeCh] = 2;
            _inCpl[_lfeCh] = false;
        }
        if (_bitstreamId > 10)
        {
            _eac3 = true;
            return ParseEac3Header(ref br, h);
        }
        _eac3 = false;
        _snrOffsetStrategy = 2;
        _blockSwitchSyntax = _ditherSyntax = _bitAllocSyntax = _dbaSyntax = _skipSyntax = true;
        _fastGainSyntax = _firstCplLeak = false;
        _usesAht.AsSpan().Clear();
        ParseVolume(h, true);
        return Ac3Error.None;
    }

    private void ParseVolume(in Ac3Header h, bool storeExists)
    {
        for (int i = 0; i < (_channelMode != 0 ? 1 : 2); i++)
        {
            _dialogNormalization[i] = h.DialogNormalization[i] == 0 ? -31 : h.DialogNormalization[i];
            if (opt.TargetLevel != 0) _levelGain[i] = MathF.Pow(2f, (opt.TargetLevel - _dialogNormalization[i]) / 6f);
            if (storeExists) _compressionExists[i] = h.CompressionExists[i];
            if (h.CompressionExists[i] != 0) _heavyRange[i] = s_heavyRange[h.HeavyDynamicRange[i]];
        }
    }

    /// <summary>ac3_decode_frame up to the output; returns the number of bytes consumed.</summary>
    public int DecodeFrame(ReadOnlySpan<byte> padded, int size, out bool got)
    {
        got = false;
        _superframeSize = 0;
        int start = Ac3Header.FindSyncWord(padded, size);
        if (start < 0) throw SharpFFException.InvalidData("no AC-3 sync word");
        if (start > 10) return start;
        int bufSize = Math.Min(size - start, FrameBufferSize), pos = 0;
        var src = padded.Slice(start, bufSize);
        Span<byte> input = _input;
        if (bufSize >= 2 && src[0] == 0x77 && src[1] == 0x0B)
            for (int i = 0; i + 1 < bufSize; i += 2) (input[i], input[i + 1]) = (src[i + 1], src[i]);
        else src.CopyTo(input);
        if (opt.ConsistentNoise) _lfg.InitFromData(input[..bufSize]);

        bool independent = false;
        int skip = 0;
        ReadOnlySpan<byte> channelMap;
        while (true)
        {
            var br = new BitReader(input.Slice(pos), bufSize);
            var err = ParseFrameHeader(ref br);
            switch (err)
            {
                case Ac3Error.None:
                    if (_frameSize > bufSize) { Log.Error("incomplete frame"); err = Ac3Error.FrameSize; }
                    else if ((Detect & (ErrorDetection.CrcCheck | ErrorDetection.Careful)) != 0 && Crc.Crc16Ansi.Update(0, input[(pos + 2)..(pos + _frameSize)]) != 0)
                    {
                        Log.Error("frame CRC mismatch");
                        if ((Detect & ErrorDetection.Explode) != 0) throw SharpFFException.InvalidData("frame CRC mismatch");
                        err = Ac3Error.Crc;
                    }
                    break;
                case Ac3Error.Sync: throw SharpFFException.InvalidData("frame sync error");
                case Ac3Error.FrameType:
                    if (_substreamId != 0) return bufSize; // unsupported substream
                    Log.Error("invalid frame type");
                    break;
                case Ac3Error.ChannelMap: throw SharpFFException.InvalidData("invalid channel map");
                case Ac3Error.Unsupported: throw SharpFFException.NotSupported("E-AC-3 with a reduced sampling rate");
                default: Log.Error($"invalid AC-3 header: {err}"); break;
            }
            bool bad = err != Ac3Error.None;
            if (_frameType == Eac3FrameType.Dependent && !independent)
            {
                Log.Warn("Ignoring dependent frame without independent frame.");
                return Math.Min(size, _frameSize);
            }

            if (!bad || _channels != 0 && _outChannels != _channels) ConfigureOutput();
            else if (_channels == 0) throw SharpFFException.InvalidData("unable to determine channel mode");
            LayoutMask = Ac3Header.LayoutMasks[_outputMode & ~OutputLfe] | ((_outputMode & OutputLfe) != 0 ? 8UL : 0);
            AudioServiceType = _bitstreamMode == 7 && _channels > 1 ? 8 : _bitstreamMode;

            channelMap = Ac3Tables.DecChannelMap.Slice(((_outputMode & ~OutputLfe) * 2 + (_lfeOn ? 1 : 0)) * 6, 6);
            int offset = _frameType == Eac3FrameType.Dependent ? MaxChannels : 0;
            bad = DecodeBlocks(ref br, channelMap, offset, bad);
            Damaged = bad;

            if (bufSize > _frameSize)
            {
                if (bufSize - _frameSize <= 16) skip = bufSize - _frameSize;
                else
                {
                    if (!Ac3Header.TryParse(input[(pos + _frameSize)..(pos + bufSize)], out var next)) throw SharpFFException.InvalidData("invalid header after the frame");
                    if (next.FrameType == Eac3FrameType.Dependent)
                    {
                        if (next.NumBlocks != NumBlocks || SampleRate != next.SampleRate) Log.Warn("Ignoring non-compatible dependent frame.");
                        else
                        {
                            pos += _frameSize;
                            bufSize -= _frameSize;
                            _prevOutputMode = _outputMode;
                            PrevBitRate = BitRate;
                            independent = true;
                            continue;
                        }
                    }
                }
            }
            break;
        }

        for (int ch = 0; ch < Eac3MaxChannels; ch++) ExtendedMap[ch] = ch;
        if (_frameType == Eac3FrameType.Dependent) MapDependentChannels(channelMap);
        got = true;
        return Math.Min(size, (_superframeSize == 0 ? _frameSize : _superframeSize) + skip);
    }

    /// <summary>Output channels and mode for the current header.</summary>
    private void ConfigureOutput()
    {
        _outChannels = _channels;
        _outputMode = _channelMode | (_lfeOn ? OutputLfe : 0);
        if (_channels > 1 && opt.DownmixChannels == 1) (_outChannels, _outputMode) = (1, 1);
        else if (_channels > 2 && opt.DownmixChannels == 2) (_outChannels, _outputMode) = (2, 2);
        if (NeedsDownmix) SetDownmixCoeffs();
    }

    private bool NeedsDownmix => _channels != _outChannels && !((_outputMode & OutputLfe) != 0 && _fbwChannels == _outChannels);

    /// <summary>Decodes all blocks of a frame; damaged blocks repeat the last good one. Returns true on error.</summary>
    private bool DecodeBlocks(ref BitReader br, ReadOnlySpan<byte> map, int offset, bool bad)
    {
        Span<int> output = stackalloc int[MaxChannels];
        for (int ch = 0; ch < MaxChannels; ch++) output[ch] = _outPtr[ch] = OutputBase + (ch + offset) * BlockSize;
        for (int ch = 0; ch < _channels; ch++)
            if (ch < _outChannels) _outPtr[map[ch]] = (ch + offset) * FrameSamples;
        for (int blk = 0; blk < NumBlocks; blk++)
        {
            if (!bad && !DecodeAudioBlock(ref br, blk, offset))
            {
                Log.Error("error decoding the audio block");
                bad = true;
            }
            if (bad)
                for (int ch = 0; ch < _outChannels; ch++) Block(output[ch]).CopyTo(Block((ch + offset) * FrameSamples + BlockSize * blk));
            for (int ch = 0; ch < _outChannels; ch++) output[ch] = _outPtr[map[ch]];
            for (int ch = 0; ch < _outChannels; ch++)
                if (ch == 0 || map[ch] != 0) _outPtr[map[ch]] += BlockSize;
        }
        for (int ch = 0; ch < _outChannels; ch++) Block(output[ch]).CopyTo(Block(OutputBase + (ch + offset) * BlockSize)); // for error concealment in the next frame
        return bad;
    }

    private Span<float> Block(int offset) => Pcm.AsSpan(offset, BlockSize);

    private void MapDependentChannels(ReadOnlySpan<byte> channelMap)
    {
        ulong layout = Ac3Header.LayoutMasks[_prevOutputMode & ~OutputLfe] | ((_prevOutputMode & OutputLfe) != 0 ? 8UL : 0);
        int coded = Ac3Tables.Channels[_outputMode & ~OutputLfe] + (_lfeOn ? 1 : 0), extend = 0;
        var locations = Ac3Tables.ChannelMapLocations;
        for (int i = 0; i < 16; i++)
            if ((_channelMap & 1 << (15 - i)) != 0) layout |= locations[2 * i + 1];
        if (BitOperations.PopCount(layout) > Eac3MaxChannels) throw SharpFFException.InvalidData("too many channels coded");
        LayoutMask = layout;
        for (int i = 0; i < 16; i++)
        {
            if ((_channelMap & 1 << (15 - i)) == 0) continue;
            for (ulong m = locations[2 * i + 1]; m != 0 && extend < coded; m &= m - 1)
                ExtendedMap[BitOperations.PopCount(layout & ((m & (0 - m)) - 1))] = MaxChannels + channelMap[extend++];
        }
    }

    /// <summary>set_downmix_coeffs: stereo coefficients from the frame header (section 7.8.2).</summary>
    private void SetDownmixCoeffs()
    {
        const float minus3Db = 0.70710678118654752440f;
        var g = Ac3Tables.GainLevels;
        var d = Ac3Tables.DefaultCoeffs;
        float cmix = g[_centerMix], smix = g[_surroundMix];
        Span<float> m0 = _downmix.AsSpan(0, MaxChannels), m1 = _downmix.AsSpan(MaxChannels, MaxChannels);
        for (int i = 0; i < _fbwChannels; i++) (m0[i], m1[i]) = (g[d[(_channelMode * 5 + i) * 2]], g[d[(_channelMode * 5 + i) * 2 + 1]]);
        if (_channelMode > 1 && (_channelMode & 1) != 0) m0[1] = m1[1] = cmix;
        if (_channelMode is 4 or 5) m0[_channelMode - 2] = m1[_channelMode - 2] = (float)(smix * 0.70710678118654752440);
        if (_channelMode is 6 or 7) m0[_channelMode - 4] = m1[_channelMode - 3] = smix;
        float n0 = 0, n1 = 0;
        for (int i = 0; i < _fbwChannels; i++) { n0 += m0[i]; n1 += m1[i]; }
        n0 = 1f / n0;
        n1 = 1f / n1;
        for (int i = 0; i < _fbwChannels; i++) { m0[i] *= n0; m1[i] *= n1; }
        if (_outputMode == 1)
            for (int i = 0; i < _fbwChannels; i++) m0[i] = (m0[i] + m1[i]) * minus3Db;
    }

    // ---------------------------------------------------------------- audio block

    /// <summary>decode_audio_block; false when the bit stream is invalid.</summary>
    private bool DecodeAudioBlock(ref BitReader br, int blk, int offset)
    {
        int fbw = _fbwChannels;
        bool differentTransforms = false;
        Span<byte> stages = stackalloc byte[MaxChannels];
        stages.Clear();

        if (_blockSwitchSyntax)
            for (int ch = 1; ch <= fbw; ch++)
            {
                _blockSwitch[ch] = br.ReadBit();
                if (_blockSwitch[ch] != _blockSwitch[1]) differentTransforms = true;
            }
        if (_ditherSyntax)
            for (int ch = 1; ch <= fbw; ch++) _dither[ch] = br.ReadBit();

        for (int i = _channelMode == 0 ? 1 : 0; i >= 0; i--)
        {
            if (br.ReadBit())
            {
                // asymmetric application of DRC when drc_scale > 1: amplification of quiet sounds is enhanced
                int bits = (int)br.Read(8);
                float range = s_dynamicRange[bits];
                _dynamicRange[i] = bits <= 127 || opt.DrcScale <= 1f ? MathF.Pow(range, opt.DrcScale) : range;
            }
            else if (blk == 0) _dynamicRange[i] = 1f;
        }

        if (_eac3 && (blk == 0 || br.ReadBit()))
        {
            _spxInUse = br.ReadBit();
            if (_spxInUse && !SpxStrategy(ref br, blk)) return false;
        }
        if (!_eac3 || !_spxInUse)
        {
            _spxInUse = false;
            _usesSpx.AsSpan(1, fbw).Clear();
            _firstSpxCoords.AsSpan(1, fbw).Fill(true);
        }
        if (_spxInUse) SpxCoordinates(ref br);

        if (_eac3 ? _cplStrategyExists[blk] : br.ReadBit())
        {
            if (!CouplingStrategy(ref br, blk, stages)) return false;
        }
        else if (!_eac3)
        {
            if (blk == 0) return Fail("new coupling strategy must be present in block 0");
            _cplInUse[blk] = _cplInUse[blk - 1];
        }
        bool cpl = _cplInUse[blk];
        int first = cpl ? 0 : 1;
        if (cpl && !CouplingCoordinates(ref br, blk)) return false;

        if (_channelMode == 2)
        {
            if (_eac3 && blk == 0 || br.ReadBit())
            {
                _numRematrixBands = 4;
                if (cpl && _startFreq[0] <= 61) _numRematrixBands -= 1 + (_startFreq[0] == 37 ? 1 : 0);
                else if (_spxInUse && _spxSrcStart <= 61) _numRematrixBands--;
                for (int b = 0; b < _numRematrixBands; b++) _rematrix[b] = br.ReadBit();
            }
            else if (blk == 0)
            {
                Log.Warn("new rematrixing strategy not present in block 0");
                _numRematrixBands = 0;
            }
        }

        if (!ReadExponents(ref br, blk, first, stages)) return false;
        if (!ReadBitAllocation(ref br, blk, first, stages)) return false;
        if (_skipSyntax && br.ReadBit()) br.Skip(8 * (int)br.Read(9)); // unused dummy data

        DecodeTransformCoeffs(ref br, blk);
        if (_channelMode == 2) Rematrix();

        for (int ch = 1; ch <= _channels; ch++) // headroom, dynamic range
        {
            int audio = _channelMode == 0 && ch <= 2 ? 2 - ch : 0;
            float gain = opt.HeavyCompression && _compressionExists[audio] != 0 ? _heavyRange[audio] : _dynamicRange[audio];
            if (opt.TargetLevel != 0) gain *= _levelGain[audio];
            gain *= 1f / 4194304f;
            FloatDsp.MulScalar(Row(_transform, ch), Row(_coeffs, ch), gain);
        }
        if (_spxInUse) ApplySpectralExtension();

        // The order of downmix and MDCT depends on block switching: coefficients of long and short transforms cannot be mixed.
        bool downmix = NeedsDownmix;
        if (differentTransforms)
        {
            if (_downmixed)
            {   // the delay samples have already been downmixed
                _downmixed = false;
                UpmixDelay();
            }
            Imdct(_channels, offset);
            if (downmix) Downmix(Pcm, _outPtr, 256);
        }
        else
        {
            Span<int> rows = stackalloc int[MaxChannels];
            if (downmix)
            {
                for (int i = 0; i < MaxChannels - 1; i++) rows[i] = (i + 1) * 256;
                Downmix(_transform, rows, 256);
            }
            if (downmix && !_downmixed)
            {
                _downmixed = true;
                for (int i = 0; i < MaxChannels; i++) rows[i] = i * 256;
                Downmix(_delay, rows, 128);
            }
            Imdct(_outChannels, offset);
        }
        return true;
    }

    private static bool Fail(string message)
    {
        Log.Error(message);
        return false;
    }

    /// <summary>decode_band_structure; returns the number of bands.</summary>
    private static int BandStructure(ref BitReader br, int blk, bool eac3, int start, int end, ReadOnlySpan<byte> defaults, Span<byte> sizes, Span<byte> bands)
    {
        int n = end - start;
        if (blk == 0) defaults.CopyTo(bands);
        bands = bands[(start + 1)..];
        if (!eac3 || br.ReadBit())
            for (int i = 0; i < n - 1; i++) bands[i] = (byte)br.Read(1);
        int count = 0;
        sizes[0] = 12;
        for (int i = 1; i < n; i++)
            if (bands[i - 1] != 0) sizes[count] += 12;
            else sizes[++count] = 12;
        return count + 1;
    }

    private bool CouplingStrategy(ref BitReader br, int blk, scoped Span<byte> stages)
    {
        int fbw = _fbwChannels;
        stages.Fill(3);
        if (!_eac3) _cplInUse[blk] = br.ReadBit();
        if (!_cplInUse[blk])
        {
            _inCpl.AsSpan(1, fbw).Clear();
            _firstCplCoords.AsSpan(1, fbw).Fill(true);
            _firstCplLeak = _eac3;
            _phaseFlagsInUse = false;
            return true;
        }
        if (_channelMode < 2) return Fail("coupling not allowed in mono or dual-mono");
        if (_eac3 && br.ReadBit()) return Fail("Enhanced coupling is not implemented");
        if (_eac3 && _channelMode == 2) _inCpl[1] = _inCpl[2] = true;
        else
            for (int ch = 1; ch <= fbw; ch++) _inCpl[ch] = br.ReadBit();
        if (_channelMode == 2) _phaseFlagsInUse = br.ReadBit();
        int start = (int)br.Read(4), end = _spxInUse ? (_spxSrcStart - 37) / 12 : (int)br.Read(4) + 3;
        if (start >= end) return Fail($"invalid coupling range ({start} >= {end})");
        _startFreq[0] = start * 12 + 37;
        _endFreq[0] = end * 12 + 37;
        _numCplBands = BandStructure(ref br, blk, _eac3, start, end, Ac3Tables.DefaultCplBandStruct, _cplBandSizes, _cplBandStruct);
        return true;
    }

    private bool CouplingCoordinates(ref BitReader br, int blk)
    {
        bool any = false;
        for (int ch = 1; ch <= _fbwChannels; ch++)
        {
            if (!_inCpl[ch]) { _firstCplCoords[ch] = true; continue; }
            if (_eac3 && _firstCplCoords[ch] || br.ReadBit())
            {
                _firstCplCoords[ch] = false;
                any = true;
                int master = 3 * (int)br.Read(2);
                for (int b = 0; b < _numCplBands; b++)
                {
                    int exp = (int)br.Read(4), mant = (int)br.Read(4);
                    _cplCoords[ch * MaxCplBands + b] = (exp == 15 ? mant << 22 : (mant + 16) << 21) >> (exp + master);
                }
            }
            else if (blk == 0) return Fail("new coupling coordinates must be present in block 0");
        }
        if (_channelMode == 2 && any)
            for (int b = 0; b < _numCplBands; b++) _phaseFlags[b] = _phaseFlagsInUse && br.ReadBit();
        return true;
    }

    private bool ReadExponents(ref BitReader br, int blk, int first, scoped Span<byte> stages)
    {
        int fbw = _fbwChannels;
        var strategy = _expStrategy.AsSpan(blk * MaxChannels, MaxChannels);
        for (int ch = first; ch <= _channels; ch++)
        {
            if (!_eac3) strategy[ch] = (int)br.Read(ch == _lfeCh ? 1 : 2);
            if (strategy[ch] != ExpReuse) stages[ch] = 3;
        }
        for (int ch = 1; ch <= fbw; ch++) // channel bandwidth
        {
            _startFreq[ch] = 0;
            if (strategy[ch] == ExpReuse) continue;
            int prev = _endFreq[ch];
            if (_inCpl[ch]) _endFreq[ch] = _startFreq[0];
            else if (_usesSpx[ch]) _endFreq[ch] = _spxSrcStart;
            else
            {
                int code = (int)br.Read(6);
                if (code > 60) return Fail($"bandwidth code = {code} > 60");
                _endFreq[ch] = code * 3 + 73;
            }
            int group = 3 << (strategy[ch] - 1);
            _numExpGroups[ch] = (_endFreq[ch] + group - 4) / group;
            if (blk > 0 && _endFreq[ch] != prev) stages.Fill(3);
        }
        if (first == 0 && strategy[0] != ExpReuse) _numExpGroups[0] = (_endFreq[0] - _startFreq[0]) / (3 << (strategy[0] - 1));

        for (int ch = first; ch <= _channels; ch++)
        {
            if (strategy[ch] == ExpReuse) continue;
            var dexps = Row(_dexps, ch);
            byte abs = (byte)(br.Read(4) << (ch == 0 ? 1 : 0));
            dexps[0] = abs;
            if (!DecodeExponents(ref br, strategy[ch], _numExpGroups[ch], abs, dexps[(_startFreq[ch] + (ch != 0 ? 1 : 0))..])) return false;
            if (ch != 0 && ch != _lfeCh) br.Skip(2); // gainrng
        }
        return true;
    }

    /// <summary>decode_exponents (section 7.1.3).</summary>
    private static bool DecodeExponents(ref BitReader br, int strategy, int groups, int prev, Span<byte> dst)
    {
        int size = strategy + (strategy == ExpD45 ? 1 : 0), at = 0;
        Span<byte> d = stackalloc byte[256];
        int n = groups * 3;
        for (int i = 0; i < n; i += 3)
        {
            int acc = (int)br.Read(7);
            if (acc >= 125) return Fail($"expacc {acc} is out-of-range");
            (d[i], d[i + 1], d[i + 2]) = ((byte)(acc / 25), (byte)(acc % 25 / 5), (byte)(acc % 5));
        }
        dst = dst[..(n * size)];
        for (int i = 0; i < n; i++)
        {
            prev += d[i] - 2;
            if ((uint)prev > 24) return Fail($"exponent {prev} is out-of-range");
            for (int j = 0; j < size; j++) dst[at++] = (byte)prev;
        }
        return true;
    }

    private static void Raise(ref byte stage, byte to) => stage = Math.Max(stage, to);

    private bool ReadBitAllocation(ref BitReader br, int blk, int first, scoped Span<byte> stages)
    {
        if (_bitAllocSyntax)
        {
            if (br.ReadBit())
            {
                _ba.SlowDecay = Ac3Tables.SlowDecay[(int)br.Read(2)] >> _ba.SrShift;
                _ba.FastDecay = Ac3Tables.FastDecay[(int)br.Read(2)] >> _ba.SrShift;
                _ba.SlowGain = Ac3Tables.SlowGain[(int)br.Read(2)];
                _ba.DbPerBit = Ac3Tables.DbPerBit[(int)br.Read(2)];
                _ba.Floor = Ac3Tables.Floor[(int)br.Read(3)];
                for (int ch = first; ch <= _channels; ch++) Raise(ref stages[ch], 2);
            }
            else if (blk == 0) return Fail("new bit allocation info must be present in block 0");
        }

        // signal-to-noise ratio offsets and fast gains
        if (!_eac3 || blk == 0)
        {
            if (_snrOffsetStrategy != 0 && br.ReadBit())
            {
                int snr = 0, csnr = ((int)br.Read(6) - 15) << 4;
                for (int ch = first; ch <= _channels; ch++)
                {
                    if (ch == first || _snrOffsetStrategy == 2) snr = (csnr + (int)br.Read(4)) << 2;
                    if (blk != 0 && _snrOffset[ch] != snr) Raise(ref stages[ch], 1);
                    _snrOffset[ch] = snr;
                    if (!_eac3) ReadFastGain(ref br, blk, ch, stages);
                }
            }
            else if (!_eac3 && blk == 0) return Fail("new snr offsets must be present in block 0");
        }
        if (_fastGainSyntax && br.ReadBit())
        {
            for (int ch = first; ch <= _channels; ch++) ReadFastGain(ref br, blk, ch, stages);
        }
        else if (_eac3 && blk == 0)
        {
            for (int ch = first; ch <= _channels; ch++) _fastGain[ch] = Ac3Tables.FastGain[4];
        }
        if (_frameType == Eac3FrameType.Independent && br.ReadBit()) br.Skip(10); // converter snr offset

        if (first == 0) // coupling leak
        {
            if (_firstCplLeak || br.ReadBit())
            {
                int fl = (int)br.Read(3), sl = (int)br.Read(3);
                if (blk != 0 && (fl != _ba.CplFastLeak || sl != _ba.CplSlowLeak)) Raise(ref stages[0], 2);
                (_ba.CplFastLeak, _ba.CplSlowLeak) = (fl, sl);
            }
            else if (!_eac3 && blk == 0) return Fail("new coupling leak info must be present in block 0");
            _firstCplLeak = false;
        }

        if (_dbaSyntax && br.ReadBit()) // delta bit allocation
        {
            for (int ch = first; ch <= _fbwChannels; ch++)
            {
                _dbaMode[ch] = (DbaMode)br.Read(2);
                if (_dbaMode[ch] == DbaMode.Reserved) return Fail("delta bit allocation strategy reserved");
                Raise(ref stages[ch], 2);
            }
            for (int ch = first; ch <= _fbwChannels; ch++)
            {
                if (_dbaMode[ch] != DbaMode.New) continue;
                _dbaSegments[ch] = (int)br.Read(3) + 1;
                for (int seg = 0; seg < _dbaSegments[ch]; seg++)
                {
                    _dbaOffsets[ch * 8 + seg] = (byte)br.Read(5);
                    _dbaLengths[ch * 8 + seg] = (byte)br.Read(4);
                    _dbaValues[ch * 8 + seg] = (byte)br.Read(3);
                }
            }
        }
        else if (blk == 0) _dbaMode.AsSpan(0, _channels + 1).Fill(DbaMode.None);

        for (int ch = first; ch <= _channels; ch++)
        {
            if (stages[ch] == 0) continue;
            Span<short> psd = Row(_psd, ch), bandPsd = _bandPsd.AsSpan(ch * 50, 50), mask = _mask.AsSpan(ch * 50, 50);
            if (stages[ch] > 2) Ac3BitAlloc.CalcPsd(Row(_dexps, ch), _startFreq[ch], _endFreq[ch], psd, bandPsd);
            if (stages[ch] > 1 && !Ac3BitAlloc.CalcMask(_ba, bandPsd, _startFreq[ch], _endFreq[ch], _fastGain[ch], ch == _lfeCh, _dbaMode[ch], _dbaSegments[ch],
                _dbaOffsets.AsSpan(ch * 8, 8), _dbaLengths.AsSpan(ch * 8, 8), _dbaValues.AsSpan(ch * 8, 8), mask)) return Fail("error in bit allocation");
            Ac3BitAlloc.CalcBap(mask, psd, _startFreq[ch], _endFreq[ch], _snrOffset[ch], _ba.Floor, _usesAht[ch] ? Ac3Tables.Hebap : Ac3Tables.Bap, Row(_bap, ch));
        }
        return true;
    }

    private void ReadFastGain(ref BitReader br, int blk, int ch, scoped Span<byte> stages)
    {
        int prev = _fastGain[ch];
        _fastGain[ch] = Ac3Tables.FastGain[(int)br.Read(3)];
        if (blk != 0 && prev != _fastGain[ch]) Raise(ref stages[ch], 2);
    }

    // ---------------------------------------------------------------- transform coefficients

    /// <summary>Grouped mantissas for 3, 5 and 11-level quantization, shared by all channels of a block.</summary>
    private struct MantissaGroups
    {
        public int B1, B2, B4, B1M0, B1M1, B2M0, B2M1, B4M;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DitherMantissa(Lfg lfg) => (int)((lfg.Next() >> 8) * 181 >> 8) - 5931008;

    /// <summary>ac3_decode_transform_coeffs_ch (section 7.3).</summary>
    private void DecodeMantissas(ref BitReader reader, int ch, ref MantissaGroups groups)
    {
        int end = _endFreq[ch];
        ReadOnlySpan<byte> baps = Row(_bap, ch), exps = Row(_dexps, ch);
        var coeffs = Row(_coeffs, ch);
        var scale = ScaleFactors;
        bool dither = ch != 0 && _dither[ch]; // the extracted channels of the coupling channel are dithered individually
        var br = reader;
        var m = groups;
        var lfg = _lfg;
        for (int i = _startFreq[ch]; i < end; i++)
        {
            int bap = baps[i], mantissa;
            switch (bap)
            {
                case 0:
                    mantissa = dither ? DitherMantissa(lfg) : 0;
                    break;
                case 1:
                    if (m.B1 == 2) { m.B1 = 1; mantissa = m.B1M1; }
                    else if (m.B1 == 1) { m.B1 = 0; mantissa = m.B1M0; }
                    else
                    {
                        var t = Ac3Tables.Bap1Mantissas.Slice((int)br.Read(5) * 3, 3);
                        (mantissa, m.B1M1, m.B1M0, m.B1) = (t[0], t[1], t[2], 2);
                    }
                    break;
                case 2:
                    if (m.B2 == 2) { m.B2 = 1; mantissa = m.B2M1; }
                    else if (m.B2 == 1) { m.B2 = 0; mantissa = m.B2M0; }
                    else
                    {
                        var t = Ac3Tables.Bap2Mantissas.Slice((int)br.Read(7) * 3, 3);
                        (mantissa, m.B2M1, m.B2M0, m.B2) = (t[0], t[1], t[2], 2);
                    }
                    break;
                case 3:
                    mantissa = Ac3Tables.Bap3Mantissas[(int)br.Read(3)];
                    break;
                case 4:
                    if (m.B4 != 0) { m.B4 = 0; mantissa = m.B4M; }
                    else
                    {
                        var t = Ac3Tables.Bap4Mantissas.Slice((int)br.Read(7) * 2, 2);
                        (mantissa, m.B4M, m.B4) = (t[0], t[1], 1);
                    }
                    break;
                case 5:
                    mantissa = Ac3Tables.Bap5Mantissas[(int)br.Read(4)];
                    break;
                default:
                    int bits = Ac3Tables.Quantization[Math.Min(bap, 15)];
                    mantissa = br.ReadSigned(bits) << (24 - bits);
                    break;
            }
            coeffs[i] = mantissa * scale[exps[i] & 31];
        }
        reader = br;
        groups = m;
    }

    private void DecodeChannel(ref BitReader br, int blk, int ch, ref MantissaGroups m)
    {
        if (!_usesAht[ch]) { DecodeMantissas(ref br, ch, ref m); return; }
        if (blk == 0) DecodeAhtMantissas(ref br, ch); // mantissas for all blocks are encoded in the first one
        var coeffs = Row(_coeffs, ch);
        ReadOnlySpan<byte> exps = Row(_dexps, ch);
        for (int bin = _startFreq[ch], end = _endFreq[ch]; bin < end; bin++) coeffs[bin] = _preMantissa![(ch * 256 + bin) * 6 + blk] * ScaleFactors[exps[bin] & 31];
    }

    private void DecodeTransformCoeffs(ref BitReader br, int blk)
    {
        bool gotCpl = false;
        MantissaGroups m = default;
        for (int ch = 1; ch <= _channels; ch++)
        {
            DecodeChannel(ref br, blk, ch, ref m);
            int end = _endFreq[ch];
            if (_inCpl[ch]) // the coupling channel comes right after the first coupled channel
            {
                if (!gotCpl)
                {
                    DecodeChannel(ref br, blk, 0, ref m);
                    Uncouple(blk);
                    gotCpl = true;
                }
                end = _endFreq[0];
            }
            Row(_coeffs, ch)[end..].Clear();
        }
    }

    /// <summary>calc_transform_coeffs_cpl (section 7.4.3).</summary>
    private void Uncouple(int blk)
    {
        bool aht = _usesAht[0];
        ReadOnlySpan<byte> bap = aht ? _cplAhtBap : Row(_bap, 0), exps = Row(_dexps, 0);
        ReadOnlySpan<float> src = Row(_coeffs, 0);
        int start = _startFreq[0];
        for (int band = 0; band < _numCplBands; band++)
        {
            int end = start + _cplBandSizes[band];
            for (int ch = 1; ch <= _fbwChannels; ch++)
            {
                if (!_inCpl[ch]) continue;
                float coord = _cplCoords[ch * MaxCplBands + band] * (1f / (1 << 23));
                bool dither = _dither[ch], negate = ch == 2 && _phaseFlags[band];
                var dst = Row(_coeffs, ch);
                for (int bin = start; bin < end; bin++)
                {
                    float c = src[bin];
                    if (bap[bin] == 0)
                        c = !dither ? 0 : (aht ? _preMantissa![(ch * 256 + bin) * 6 + blk] : DitherMantissa(_lfg)) * ScaleFactors[exps[bin] & 31];
                    c *= coord;
                    dst[bin] = negate && (dither || bap[bin] != 0) ? -c : c;
                }
            }
            start = end;
        }
    }

    /// <summary>do_rematrixing (section 7.5.4).</summary>
    private void Rematrix()
    {
        int end = Math.Min(_endFreq[1], _endFreq[2]);
        var bands = Ac3Tables.RematrixBand;
        for (int b = 0; b < _numRematrixBands; b++)
        {
            int from = bands[b], to = Math.Min(end, bands[b + 1]);
            if (_rematrix[b] && from < to) FloatDsp.Butterflies(Row(_coeffs, 1)[from..to], Row(_coeffs, 2)[from..to]);
        }
    }

    // ---------------------------------------------------------------- output

    /// <summary>do_imdct (section 7.9.4).</summary>
    private void Imdct(int channels, int offset)
    {
        Span<float> tmp = _tmp;
        for (int ch = 1; ch <= channels; ch++)
        {
            ReadOnlySpan<float> x = Row(_transform, ch);
            var delay = Row(_delay, ch - 1 + offset);
            var dst = Block(_outPtr[ch - 1]);
            if (_blockSwitch[ch])
            {
                _tx128.Transform(x, tmp[..128], 2);
                FloatDsp.MulWindow(dst, delay, tmp, s_window, 128);
                _tx128.Transform(x[1..], delay[..128], 2);
            }
            else
            {
                _tx256.Transform(x, tmp);
                FloatDsp.MulWindow(dst, delay, tmp, s_window, 128);
                tmp[128..].CopyTo(delay);
            }
        }
    }

    /// <summary>ac3_upmix_delay.</summary>
    private void UpmixDelay()
    {
        switch (_channelMode)
        {
            case 0 or 2: Row(_delay, 0).CopyTo(Row(_delay, 1)); break;
            case 6: Row(_delay, 3).Clear(); goto case 4;
            case 4: Row(_delay, 2).Clear(); break;
            case 7: Row(_delay, 4).Clear(); goto case 5;
            case 5: Row(_delay, 3).Clear(); goto case 3;
            case 3:
                Row(_delay, 1).CopyTo(Row(_delay, 2));
                Row(_delay, 1).Clear();
                break;
        }
    }

    /// <summary>ff_ac3dsp_downmix: mixes the full-bandwidth channels at the given offsets into the first one or two.</summary>
    private void Downmix(float[] data, ReadOnlySpan<int> rows, int len)
    {
        int n = _fbwChannels, o0 = rows[0], o1 = rows[1], w = Vector<float>.Count;
        bool stereo = _outChannels == 2;
        ReadOnlySpan<float> m0 = _downmix.AsSpan(0, MaxChannels), m1 = _downmix.AsSpan(MaxChannels, MaxChannels);
        rows = rows[..n];
        for (int i = 0; i < len; i += w)
        {
            Vector<float> v0 = default, v1 = default;
            for (int j = 0; j < rows.Length; j++)
            {
                var s = new Vector<float>(data, rows[j] + i);
                v0 += s * m0[j];
                if (stereo) v1 += s * m1[j];
            }
            v0.CopyTo(data, o0 + i);
            if (stereo) v1.CopyTo(data, o1 + i);
        }
    }
}
