// Port of libavcodec/ac3enc.c, ac3enc_float.c and ac3enc_template.c (LGPL-2.1-or-later).
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Ac3;

/// <summary>
/// AC-3 and E-AC-3 encoder (the float encoders "ac3" and "eac3" of FFmpeg). Per channel and block buffers are flat arrays
/// ordered [channel][block][coefficient]; channel 0 is the coupling channel.
/// </summary>
public sealed partial class Ac3Encoder : Encoder
{
    private const int MaxCoefs = 256, MaxBlocks = 6, MaxChannels = 7, BlockSize = 256, WindowSize = 512, MaxCplBands = 18;
    private const int Reuse = 0, New = 1, D15 = 1, D25 = 2, D45 = 3;
    private const int ExpDiffThreshold = 500;
    private const float CoefMax = (float)(16777215.0 / 16777216.0);

    private static readonly float[] s_window = Kbd.Window(5.0, BlockSize);

    /// <summary>AC3Block without the buffers.</summary>
    private sealed class Block
    {
        public bool NewRematrixing, CplInUse, NewCplStrategy, NewSnrOffsets;
        public int RematrixBands, CplChannels, NewCplLeak;
        public readonly bool[] Rematrix = new bool[4], InCpl = new bool[MaxChannels];
        public readonly byte[] NewCplCoords = new byte[MaxChannels], CplMasterExp = new byte[MaxChannels];
        public readonly int[] EndFreq = new int[MaxChannels];
    }

    private readonly Ac3EncoderOptions _opt;
    private readonly bool _eac3, _lfe, _hasCenter, _hasSurround, _rematrixing, _cplEnabled;
    private readonly int _bitstreamId, _bitstreamMode, _bitRate, _sampleRate, _blksCode, _blocks, _frameSizeMin, _frameSizeCode;
    private readonly int _fbw, _channels, _lfeChannel, _mode, _bandwidthCode;
    private readonly uint _crcInv0, _crcInv1;
    private readonly int _cplEnd, _cplSubbands, _cplBands, _frameBitsFixed;
    private readonly int[] _startFreq = new int[MaxChannels], _cplBandSizes = new int[MaxCplBands];
    private readonly bool[] _phaseFlags = new bool[MaxCplBands];
    private readonly Ac3BitAllocParameters _alloc;
    private const int SlowGainCode = 1, SlowDecayCode = 2, FastDecayCode = 1, FloorCode = 7, FastGainCode = 4;
    private readonly int _dbPerBitCode;

    private int _frameSize, _frameBits, _coarseSnr = 40;
    private readonly int[] _fineSnr = new int[MaxChannels];
    private long _bitsWritten, _samplesWritten;
    private bool _cplOn, _phaseFlagsInUse, _useFrameExpStrategy;
    private int _frameNumber;

    private readonly Block[] _block = new Block[MaxBlocks];
    private readonly Mdct _mdct = new(BlockSize, false, (float)(-2.0 / WindowSize));
    private readonly float[] _windowed = new float[WindowSize], _coef;
    private readonly float[][] _last, _input;
    private readonly int[] _fixed;
    private readonly byte[] _exp, _grouped, _cplExp, _cplMant;
    private byte[] _bap, _bap1;
    private readonly short[] _psd, _bandPsd, _mask, _qmant;
    private readonly byte[] _expStrategy = new byte[MaxChannels * MaxBlocks], _expRef = new byte[MaxChannels * MaxBlocks], _frameExpStrategy = new byte[MaxChannels];
    private readonly AudioFrameQueue _queue;

    public Ac3Encoder(CodecParameters par, Rational timeBase, CodecOptions options, bool eac3) : base(par, timeBase, options)
    {
        _eac3 = eac3;
        Par.CodecId = eac3 ? CodecId.Eac3 : CodecId.Ac3;
        if (Par.SampleFormat != SampleFormat.FltP) throw SharpFFException.InvalidArgument("the ac3 encoder accepts fltp");

        // set_channel_info
        ulong mask = Par.ChannelLayout.Mask;
        _lfe = (mask & 8) != 0;
        _channels = Par.ChannelLayout.Channels;
        _fbw = _channels - (_lfe ? 1 : 0);
        _lfeChannel = _lfe ? _fbw + 1 : -1;
        _mode = (mask & ~8UL) switch
        {
            0x4 => 1, 0x3 => 2, 0x7 => 3, 0x103 => 4, 0x107 => 5, 0x33 or 0x603 => 6, 0x37 or 0x607 => 7,
            _ => throw SharpFFException.InvalidArgument($"channel layout {Par.ChannelLayout.Describe()} is not supported"),
        };
        _hasCenter = (_mode & 1) != 0 && _mode != 1;
        _hasSurround = (_mode & 4) != 0;

        // validate_options
        _sampleRate = Par.SampleRate;
        _alloc.SrCode = _sampleRate switch { 48000 => 0, 44100 => 1, 32000 => 2, _ => throw SharpFFException.InvalidArgument($"sample rate {_sampleRate} is not supported") };
        _bitstreamId = eac3 ? 16 : 8;
        _opt = new(options, eac3, _mode, _channels);
        long bitRate = _opt.BitRate != 0 ? _opt.BitRate : _fbw switch { 1 => 96000, 2 => 192000, 3 => 320000, 4 => 384000, _ => 448000 };
        if (eac3) (_blksCode, _blocks, _frameSizeMin, _frameSizeCode) = SelectEac3Frame(bitRate);
        else
        {
            int best = 0;
            for (int i = 1; i < 19; i++)
                if (Math.Abs(Ac3Tables.BitRate[i] * 1000 - bitRate) < Math.Abs(Ac3Tables.BitRate[best] * 1000 - bitRate)) best = i;
            bitRate = Ac3Tables.BitRate[best] * 1000;
            _frameSizeCode = best << 1;
            _frameSizeMin = 2 * Ac3Tables.FrameSize[_frameSizeCode * 3 + _alloc.SrCode];
            (_blksCode, _blocks) = (3, 6);
        }
        Par.BitRate = bitRate;
        _bitRate = (int)bitRate;
        _frameSize = _frameSizeMin;
        if (!eac3 && (_opt.ExtendedBsi1 || _opt.ExtendedBsi2)) _bitstreamId = 6;
        _rematrixing = _opt.StereoRematrixing && _mode == 2;
        _cplEnabled = _opt.ChannelCoupling != 0 && _mode >= 2;

        Par.FrameSize = BlockSize * _blocks;
        Par.InitialPadding = BlockSize;
        Par.BlockAlign = 0;
        Par.BitsPerRawSample = 0;
        _bitstreamMode = _opt.AudioServiceType == 8 ? 7 : _opt.AudioServiceType;
        Par.AudioServiceType = _opt.AudioServiceType;
        _crcInv0 = CrcInverse(_frameSize);
        _crcInv1 = _alloc.SrCode == 1 ? CrcInverse(_frameSize + 2) : 0;

        // set_bandwidth
        for (int b = 0; b < MaxBlocks; b++) _block[b] = new();
        int cutoff = Math.Min(_opt.Cutoff, _sampleRate >> 1);
        _bandwidthCode = cutoff != 0 ? Math.Clamp((cutoff * 2 * MaxCoefs / _sampleRate - 73) / 3, 0, 60)
            : Ac3EncTables.Bandwidth[((_fbw - 1) * 3 + _alloc.SrCode) * 19 + _frameSizeCode / 2];
        foreach (var b in _block)
        {
            for (int ch = 1; ch <= _fbw; ch++) b.EndFreq[ch] = _bandwidthCode * 3 + 73;
            if (_lfe) b.EndFreq[_lfeChannel] = 7;
        }
        int cplStart = _opt.CplStart;
        if (_cplEnabled && cplStart == Ac3EncoderOptions.Auto)
        {
            cplStart = Ac3EncTables.CouplingStart[((_mode - 2) * 3 + _alloc.SrCode) * 19 + _frameSizeCode / 2];
            if (cplStart < 0)
            {
                if (_opt.ChannelCoupling == Ac3EncoderOptions.Auto) _cplEnabled = false;
                else cplStart = 15;
            }
        }
        if (_cplEnabled)
        {
            int endBand = _bandwidthCode / 4 + 3, startBand = Math.Clamp(cplStart, 0, Math.Min(endBand - 1, 15));
            _cplSubbands = endBand - startBand;
            _cplBands = 1;
            _cplBandSizes[0] = 12;
            for (int i = startBand + 1; i < endBand; i++)
            {
                if (Ac3Tables.DefaultCplBandStruct[i] != 0) _cplBandSizes[_cplBands - 1] += 12;
                else _cplBandSizes[_cplBands++] = 12;
            }
            _startFreq[0] = startBand * 12 + 37;
            _cplEnd = endBand * 12 + 37;
            foreach (var b in _block) b.EndFreq[0] = _cplEnd;
        }

        // bit_alloc_init
        _dbPerBitCode = eac3 ? 2 : 3;
        _alloc.SlowDecay = Ac3Tables.SlowDecay[SlowDecayCode];
        _alloc.FastDecay = Ac3Tables.FastDecay[FastDecayCode];
        _alloc.SlowGain = Ac3Tables.SlowGain[SlowGainCode];
        _alloc.DbPerBit = Ac3Tables.DbPerBit[_dbPerBitCode];
        _alloc.Floor = Ac3Tables.Floor[FloorCode];
        _frameBitsFixed = CountFrameBitsFixed();

        int cb = (_channels + 1) * _blocks, total = cb * MaxCoefs;
        (_coef, _fixed, _exp, _bap, _bap1) = (new float[total], new int[total], new byte[total], new byte[total], new byte[total]);
        (_psd, _qmant, _bandPsd, _mask, _grouped) = (new short[total], new short[total], new short[cb * 64], new short[cb * 64], new byte[cb * 128]);
        (_cplExp, _cplMant) = _cplEnabled ? (new byte[cb * 16], new byte[cb * 16]) : ([], []);
        (_last, _input) = (new float[_channels][], new float[_channels][]);
        for (int c = 0; c < _channels; c++) (_last[c], _input[c]) = (new float[BlockSize], new float[BlockSize * _blocks]);
        _queue = new(_sampleRate, timeBase, BlockSize);
    }

    private (int Code, int Blocks, int FrameSizeMin, int FrameSizeCode) SelectEac3Frame(long bitRate)
    {
        int code = 3, blocks = 0, samples = 0, max = 0, min = 0;
        for (; code >= 0; code--)
        {
            blocks = ((ReadOnlySpan<int>)[1, 2, 3, 6])[code];
            samples = BlockSize * blocks;
            max = 2048 * _sampleRate / samples * 16;
            min = (_sampleRate + (samples - 1)) / samples * 16;
            if (bitRate <= max) break;
        }
        if (bitRate < min || bitRate > max) throw SharpFFException.InvalidArgument($"invalid bit rate. must be {min} to {max} for this sample rate");
        int wpf = (int)(bitRate / 16 * samples / _sampleRate), best = 0;
        for (int i = 1; i < 19; i++)
            if (Math.Abs(Ac3Tables.BitRate[i] * 1000 - bitRate) < Math.Abs(Ac3Tables.BitRate[best] * 1000 - bitRate)) best = i;
        while (wpf > 1 && wpf * _sampleRate / (MaxBlocks * BlockSize) * 16 > bitRate) wpf--;
        return (code, blocks, 2 * wpf, best << 1);
    }

    private int Ix(int ch, int blk) => ch * _blocks + blk;
    private Span<float> Coef(int ch, int blk) => _coef.AsSpan(Ix(ch, blk) * MaxCoefs, MaxCoefs);
    private int Strategy(int ch, int blk) => _expStrategy[ch * MaxBlocks + blk];
    /// <summary>Offset of ref_bap[ch][blk] in the current bap buffer.</summary>
    private int BapOffset(int ch, int blk) => Ix(ch, _expRef[ch * MaxBlocks + blk]) * MaxCoefs;

    protected override void Encode(Frame frame)
    {
        if (frame.SampleCount > Par.FrameSize) throw SharpFFException.InvalidArgument("audio frame larger than the encoder frame size");
        _queue.Add(frame);
        EncodeFrame(frame);
        _frameNumber++;
    }

    protected override void Drain()
    {
        for (bool first = true; _queue.RemainingSamples > 0 && _queue.Used; first = false)
        {
            EncodeFrame(null);
            if (first) _frameNumber++;
        }
    }

    /// <summary>ff_ac3_encode_frame after queueing.</summary>
    private void EncodeFrame(Frame? frame)
    {
        if (_alloc.SrCode == 1 || _eac3) AdjustFrameSize();
        ApplyMdct(frame);
        _cplOn = _cplEnabled;
        ComputeCouplingStrategy();
        if (_cplOn) ApplyChannelCoupling();
        ComputeRematrixing();
        int first = _cplOn ? 0 : _blocks * MaxCoefs;
        Ac3EncDsp.FloatToFixed24(_fixed.AsSpan(first), _coef.AsSpan(first));
        ApplyRematrixing();

        Ac3EncDsp.ExtractExponents(_exp.AsSpan(first), _fixed.AsSpan(first));
        ComputeExpStrategy();
        EncodeExponents();
        CountFrameBits();
        int exponentBits = CountExponentBits();
        BitAllocMasking();
        if (!CbrBitAllocation(8 * _frameSize - (_frameBits + exponentBits)))
            throw SharpFFException.InvalidArgument("Bit allocation failed. Try increasing the bitrate.");
        GroupExponents();
        QuantizeMantissas();

        var pkt = NewPacket();
        WriteFrame(pkt.Alloc(_frameSize));
        pkt.Flags = PacketFlags.Key;
        _queue.Remove(Par.FrameSize, pkt);
        pkt.Dts = pkt.Pts;
        Output(pkt);
    }

    private void AdjustFrameSize()
    {
        while (_bitsWritten >= _bitRate && _samplesWritten >= _sampleRate)
        {
            _bitsWritten -= _bitRate;
            _samplesWritten -= _sampleRate;
        }
        _frameSize = _frameSizeMin + (_bitsWritten * _sampleRate < _samplesWritten * _bitRate ? 2 : 0);
        _bitsWritten += _frameSize * 8;
        _samplesWritten += BlockSize * _blocks;
    }

    private void ApplyMdct(Frame? frame)
    {
        int n = frame?.SampleCount ?? 0;
        var map = Ac3EncTables.ChannelMap.Slice(_mode * 12 + (_lfe ? 6 : 0), 6);
        ReadOnlySpan<float> window = s_window;
        Span<float> windowed = _windowed;
        for (int ch = 0; ch < _channels; ch++)
        {
            Span<float> input = _input[ch], prev = _last[ch];
            input[n..].Clear();
            if (n > 0) Bytes.Read(frame!.AudioData(map[ch])[..(n * 4)], input[..n]);
            for (int blk = 0; blk < _blocks; blk++)
            {
                var cur = input.Slice(blk * BlockSize, BlockSize);
                FloatDsp.Mul(windowed[..BlockSize], blk == 0 ? prev : input.Slice((blk - 1) * BlockSize, BlockSize), window);
                FloatDsp.MulReverse(windowed[BlockSize..], cur, window);
                _mdct.Transform(windowed, Coef(ch + 1, blk));
            }
            input[^BlockSize..].CopyTo(prev);
        }
    }

    /// <summary>ff_ac3_compute_coupling_strategy.</summary>
    private void ComputeCouplingStrategy()
    {
        bool gotCplSnr = false;
        int cplBlocks = 0;
        for (int blk = 0; blk < _blocks; blk++)
        {
            var b = _block[blk];
            b.CplChannels = _cplOn ? _fbw : 0;
            b.CplInUse = b.CplChannels > 1;
            if (!b.CplInUse) b.CplChannels = 0;
            for (int ch = 1; ch <= _fbw; ch++) b.InCpl[ch] = b.CplInUse;
            if (b.CplInUse) cplBlocks++;
            b.NewCplStrategy = blk == 0 || b.CplInUse != _block[blk - 1].CplInUse;
            b.NewCplLeak = b.NewCplStrategy ? 1 : 0;
            b.NewSnrOffsets = blk == 0 || b.CplInUse && !gotCplSnr;
            if (b.NewSnrOffsets && b.CplInUse) gotCplSnr = true;
        }
        if (cplBlocks == 0) _cplOn = false;
        for (int blk = 0; blk < _blocks; blk++)
            for (int ch = 1; ch <= _fbw; ch++)
                _block[blk].EndFreq[ch] = _block[blk].InCpl[ch] ? _startFreq[0] : _bandwidthCode * 3 + 73;
    }

    private static float CplCoord(float energyCh, float energyCpl)
    {
        float coord = 0.125f;
        if (energyCpl > 0) coord *= MathF.Sqrt(energyCh / energyCpl);
        return coord > CoefMax ? CoefMax : coord;
    }

    /// <summary>apply_channel_coupling. All blocks use coupling here, for every full bandwidth channel.</summary>
    private void ApplyChannelCoupling()
    {
        const int Stride = 16, ChStride = MaxChannels * Stride;
        Span<float> coords = stackalloc float[MaxBlocks * ChStride], energy = stackalloc float[MaxBlocks * ChStride];
        Span<int> fixedCoords = stackalloc int[ChStride];
        coords.Clear();
        energy.Clear();
        var sizes = _cplBandSizes.AsSpan(0, _cplBands);
        int first = _startFreq[0], cplStart = first - 1, count = (_cplSubbands * 12 + 1 + 31) & ~31;
        cplStart = Math.Min(256, cplStart + count) - count;

        _phaseFlagsInUse = false;
        if (_mode == 2)
        {
            Span<bool> phase = stackalloc bool[MaxCplBands];
            Span<Vector128<float>> sum = stackalloc Vector128<float>[MaxCplBands];
            phase.Fill(true);
            for (int blk = 0; blk < _blocks; blk++)
            {
                Span<float> l = Coef(1, blk), r = Coef(2, blk);
                var total = Ac3EncDsp.SumSquareButterfly(l[..first], r[..first]);
                for (int bnd = 0, i = first; bnd < sizes.Length; i += sizes[bnd++])
                {
                    sum[bnd] = Ac3EncDsp.SumSquareButterfly(l.Slice(i, sizes[bnd]), r.Slice(i, sizes[bnd]));
                    energy[blk * ChStride + Stride + bnd] = sum[bnd][0];
                    energy[blk * ChStride + 2 * Stride + bnd] = sum[bnd][1];
                    total += sum[bnd];
                }
                float max = Math.Max(total[0], total[1]);
                for (int bnd = 0; bnd < sizes.Length; bnd++)
                    phase[bnd] &= Math.Max(sum[bnd][0], sum[bnd][1]) > max / (1 << 14) && sum[bnd][3] / (1 << 4) > sum[bnd][2];
            }
            for (int bnd = 0; bnd < sizes.Length; bnd++) _phaseFlagsInUse |= _phaseFlags[bnd] = phase[bnd];
        }

        // coupling channel
        for (int blk = 0; blk < _blocks; blk++)
        {
            var all = Coef(0, blk);
            var cpl = all.Slice(cplStart, count);
            cpl.Clear();
            for (int ch = 1; ch <= _fbw; ch++) TensorPrimitives.Add(cpl, Coef(ch, blk).Slice(cplStart, count), cpl);
            if (_mode == 2)
                for (int bnd = 0, i = first; bnd < sizes.Length; i += sizes[bnd++])
                    if (_phaseFlags[bnd]) TensorPrimitives.Subtract(Coef(1, blk).Slice(i, sizes[bnd]), Coef(2, blk).Slice(i, sizes[bnd]), all.Slice(i, sizes[bnd]));
            TensorPrimitives.Clamp(cpl, -CoefMax, CoefMax, cpl);
        }

        int lastCh = _mode == 2 ? 0 : _fbw;
        for (int ch = 0; ch <= lastCh; ch++)
            for (int blk = 0; blk < _blocks; blk++)
            {
                var c = Coef(ch, blk);
                for (int bnd = 0, i = first; bnd < sizes.Length; i += sizes[bnd++])
                {
                    float e = 0;
                    foreach (float v in c.Slice(i, sizes[bnd])) e += v * v;
                    energy[blk * ChStride + ch * Stride + bnd] = e;
                }
            }

        for (int blk = 0; blk < _blocks; blk++)
        {
            var b = _block[blk];
            Array.Clear(b.NewCplCoords);
            for (int ch = 1; ch <= _fbw; ch++)
            {
                int o = blk * ChStride + ch * Stride;
                for (int bnd = 0; bnd < sizes.Length; bnd++) coords[o + bnd] = CplCoord(energy[o + bnd], energy[blk * ChStride + bnd]);
                if (blk == 0) { b.NewCplCoords[ch] = 1; continue; }
                float diff = 0;
                for (int bnd = 0; bnd < sizes.Length; bnd++) diff += Math.Abs(coords[o - ChStride + bnd] - coords[o + bnd]);
                if (diff / sizes.Length > 0.03) b.NewCplCoords[ch] = 1;
            }
        }

        // Coordinates over the blocks that reuse them. As in C, the next block visited is the one that ends the run of the
        // last channel, so other channels may keep the per block value.
        for (int bnd = 0; bnd < sizes.Length; bnd++)
            for (int blk = 0, blk1 = 0; blk < _blocks; blk = blk1)
                for (int ch = 1; ch <= _fbw; ch++)
                {
                    float eCpl = energy[blk * ChStride + bnd], eCh = energy[blk * ChStride + ch * Stride + bnd];
                    for (blk1 = blk + 1; blk1 < _blocks && _block[blk1].NewCplCoords[ch] == 0; blk1++)
                    {
                        eCpl += energy[blk1 * ChStride + bnd];
                        eCh += energy[blk1 * ChStride + ch * Stride + bnd];
                    }
                    coords[blk * ChStride + ch * Stride + bnd] = CplCoord(eCh, eCpl);
                }

        Span<byte> exps = stackalloc byte[ChStride];
        for (int blk = 0; blk < _blocks; blk++)
        {
            var b = _block[blk];
            Ac3EncDsp.FloatToFixed24(fixedCoords, coords.Slice(blk * ChStride, ChStride));
            Ac3EncDsp.ExtractExponents(exps, fixedCoords);
            for (int ch = 1; ch <= _fbw; ch++)
            {
                if (b.NewCplCoords[ch] == 0) continue;
                var e = exps.Slice(ch * Stride, sizes.Length);
                int min = e[0], max = e[0];
                foreach (byte x in e) (min, max) = (Math.Min(min, x), Math.Max(max, x));
                int master = Math.Max((max - 15 + 2) / 3, 0);
                while (min < master * 3) master--;
                b.CplMasterExp[ch] = (byte)master;
                int o = Ix(ch, blk) * Stride;
                for (int bnd = 0; bnd < e.Length; bnd++)
                {
                    int exp = Math.Clamp(e[bnd] - master * 3, 0, 15);
                    int mant = fixedCoords[ch * Stride + bnd] << (5 + exp + master * 3) >> 24;
                    _cplExp[o + bnd] = (byte)exp;
                    _cplMant[o + bnd] = (byte)(exp == 15 ? mant >> 1 : mant - 16);
                }
            }
        }

        if (!_eac3) return;
        // ff_eac3_set_cpl_states: coupling is used from the first block on
        for (int ch = 1; ch <= _fbw; ch++) _block[0].NewCplCoords[ch] = 2;
        _block[0].NewCplLeak = 2;
    }

    private void ComputeRematrixing()
    {
        if (_mode != 2) return;
        for (int blk = 0; blk < _blocks; blk++)
        {
            var b = _block[blk];
            b.NewRematrixing = blk == 0;
            b.RematrixBands = b.CplInUse ? 4 - (_startFreq[0] <= 61 ? 1 : 0) - (_startFreq[0] == 37 ? 1 : 0) : 4;
            if (!_rematrixing) continue;
            int coefs = Math.Min(b.EndFreq[1], b.EndFreq[2]);
            Span<float> l = Coef(1, blk), r = Coef(2, blk);
            for (int bnd = 0; bnd < b.RematrixBands; bnd++)
            {
                int start = Ac3Tables.RematrixBand[bnd], end = Math.Min(coefs, Ac3Tables.RematrixBand[bnd + 1]);
                var sum = Ac3EncDsp.SumSquareButterfly(l[start..end], r[start..end]);
                b.Rematrix[bnd] = Math.Min(sum[2], sum[3]) < Math.Min(sum[0], sum[1]);
                if (blk > 0 && b.Rematrix[bnd] != _block[blk - 1].Rematrix[bnd]) b.NewRematrixing = true;
            }
        }
    }

    private void ApplyRematrixing()
    {
        if (!_rematrixing) return;
        bool[] flags = _block[0].Rematrix;
        for (int blk = 0; blk < _blocks; blk++)
        {
            var b = _block[blk];
            if (b.NewRematrixing) flags = b.Rematrix;
            int coefs = Math.Min(b.EndFreq[1], b.EndFreq[2]);
            for (int bnd = 0; bnd < b.RematrixBands; bnd++)
            {
                if (!flags[bnd]) continue;
                int start = Ac3Tables.RematrixBand[bnd], n = Math.Min(coefs, Ac3Tables.RematrixBand[bnd + 1]) - start;
                Span<int> l = _fixed.AsSpan(Ix(1, blk) * MaxCoefs + start, n), r = _fixed.AsSpan(Ix(2, blk) * MaxCoefs + start, n);
                for (int i = 0; i < l.Length; i++)
                {
                    int a = l[i], c = r[i];
                    l[i] = (a + c) >> 1;
                    r[i] = (a - c) >> 1;
                }
            }
        }
    }
}

/// <summary>Encoder registration data.</summary>
internal static class Ac3Encoders
{
    /// <summary>ff_ac3_ch_layouts.</summary>
    private static readonly ChannelLayout[] s_layouts =
        [.. ((ulong[])[0x4, 0x3, 0x103, 0x7, 0x603, 0x33, 0x107, 0x607, 0x37, 0xC, 0xB, 0x10B, 0xF, 0x10F, 0x60F, 0x3F]).Select(ChannelLayout.FromMask)];

    public static EncoderInfo Info(string name, CodecId id) => new(name, id, (p, tb, o) => new Ac3Encoder(p, tb, o, id == CodecId.Eac3),
        SampleFormats: [SampleFormat.FltP], SampleRates: [48000, 44100, 32000], ChannelLayouts: s_layouts);
}
