// Port of libavcodec/ac3enc.c: exponents, bit allocation and quantization (LGPL-2.1-or-later).
namespace SharpFF.Codec.Ac3;

public sealed partial class Ac3Encoder
{
    /// <summary>compute_exp_strategy.</summary>
    private void ComputeExpStrategy()
    {
        for (int ch = _cplOn ? 0 : 1; ch <= _fbw; ch++)
        {
            var strategy = _expStrategy.AsSpan(ch * MaxBlocks, _blocks);
            ReadOnlySpan<byte> exp = _exp.AsSpan(Ix(ch, 0) * MaxCoefs, _blocks * MaxCoefs);
            strategy[0] = New;
            int threshold = ch == 0 ? ExpDiffThreshold * (_cplEnd - _startFreq[0]) / MaxCoefs : ExpDiffThreshold;
            for (int blk = 1; blk < strategy.Length; blk++)
                strategy[blk] = (byte)(Ac3EncDsp.Sad256(exp[(blk * MaxCoefs)..], exp[((blk - 1) * MaxCoefs)..]) > threshold ? New : Reuse);

            // coarser exponents when they are sent often
            for (int blk = 0; blk < strategy.Length;)
            {
                int next = blk + 1;
                while (next < strategy.Length && strategy[next] == Reuse) next++;
                strategy[blk] = Ac3EncTables.ExpStrategyReuse[_blksCode * 6 + next - blk - 1];
                blk = next;
            }
        }
        if (_lfe)
        {
            var strategy = _expStrategy.AsSpan(_lfeChannel * MaxBlocks, _blocks);
            strategy.Clear();
            strategy[0] = D15;
        }
        if (!_eac3) return;
        // ff_eac3_get_frame_exp_strategy
        _useFrameExpStrategy = _blocks == 6;
        for (int ch = _cplOn ? 0 : 1; ch <= _fbw && _useFrameExpStrategy; ch++)
        {
            int index = Ac3EncTables.FrameExpStrategy(_expStrategy.AsSpan(ch * MaxBlocks, MaxBlocks));
            if (index < 0) _useFrameExpStrategy = false;
            else _frameExpStrategy[ch] = (byte)index;
        }
    }

    /// <summary>encode_exponents_blk_ch: buf[at] is the first exponent of the channel in the block.</summary>
    private static void EncodeExponents(Span<byte> buf, int at, int coefs, int strategy, bool isCpl)
    {
        int cpl = isCpl ? 1 : 0, groups = Ac3EncTables.ExponentGroups(isCpl, strategy, coefs) * 3;
        var exp = buf[at..];
        // for each group, the minimum exponent
        var min = buf[(at - cpl)..];
        switch (strategy)
        {
            case D25:
                for (int i = 1, k = 1 - cpl; i <= groups; i++, k += 2) min[i] = Math.Min(exp[k], exp[k + 1]);
                break;
            case D45:
                for (int i = 1, k = 1 - cpl; i <= groups; i++, k += 4) min[i] = Math.Min(Math.Min(exp[k], exp[k + 1]), Math.Min(exp[k + 2], exp[k + 3]));
                break;
        }
        if (!isCpl && exp[0] > 15) exp[0] = 15;

        // limit the differences to 2
        var e = exp[..(groups + 1)];
        int prev = e[0];
        for (int i = 1; i < e.Length; i++) e[i] = (byte)(prev = Math.Min(e[i], prev + 2));
        for (int i = e.Length - 2; i >= 0; i--) e[i] = (byte)(prev = Math.Min(e[i], prev + 2));
        if (isCpl) buf[at - 1] = (byte)(exp[0] & ~1);

        // the exponents the decoder will see
        switch (strategy)
        {
            case D25:
                for (int i = groups, k = groups * 2 - cpl; i > 0; i--, k -= 2) exp[k] = exp[k - 1] = min[i];
                break;
            case D45:
                for (int i = groups, k = groups * 4 - cpl; i > 0; i--, k -= 4) exp.Slice(k - 3, 4).Fill(min[i]);
                break;
        }
    }

    private void EncodeExponents()
    {
        for (int ch = _cplOn ? 0 : 1; ch <= _channels; ch++)
        {
            var strategy = _expStrategy.AsSpan(ch * MaxBlocks, _blocks);
            var refs = _expRef.AsSpan(ch * MaxBlocks, _blocks);
            for (int blk = 0; blk < strategy.Length;)
            {
                int next = blk;
                do refs[next++] = (byte)blk;
                while (next < strategy.Length && strategy[next] == Reuse);
                var exp = _exp.AsSpan(Ix(ch, blk) * MaxCoefs);
                Ac3EncDsp.ExponentMin(exp, next - blk - 1);
                EncodeExponents(exp, _startFreq[ch], _block[blk].EndFreq[ch] - _startFreq[ch], strategy[blk], ch == 0);
                blk = next;
            }
        }
    }

    private int Groups(int ch, int blk) => Ac3EncTables.ExponentGroups(ch == 0, Strategy(ch, blk), _block[blk].EndFreq[ch] - _startFreq[ch]);

    private int CountExponentBits()
    {
        int bits = 0;
        for (int ch = _cplOn ? 0 : 1; ch <= _channels; ch++)
            for (int blk = 0; blk < _blocks; blk++)
                if (Strategy(ch, blk) != Reuse) bits += 4 + Groups(ch, blk) * 7;
        return bits;
    }

    /// <summary>ac3_group_exponents: 3 differences in 7 bits.</summary>
    private void GroupExponents()
    {
        for (int ch = _cplOn ? 0 : 1; ch <= _channels; ch++)
            for (int blk = 0; blk < _blocks; blk++)
            {
                int strategy = Strategy(ch, blk);
                if (strategy == Reuse) continue;
                int size = strategy == D45 ? 4 : strategy;
                ReadOnlySpan<byte> exp = _exp.AsSpan(Ix(ch, blk) * MaxCoefs + _startFreq[ch] - (ch == 0 ? 1 : 0));
                var grouped = _grouped.AsSpan(Ix(ch, blk) * 128, Groups(ch, blk) + 1);
                int last = grouped[0] = exp[0];
                for (int i = 1, p = 1; i < grouped.Length; i++, p += 3 * size)
                {
                    int a = exp[p], b = exp[p + size], c = exp[p + 2 * size];
                    grouped[i] = (byte)(((a - last + 2) * 5 + b - a + 2) * 5 + c - b + 2);
                    last = c;
                }
            }
    }

    private int CountFrameBitsFixed()
    {
        int bits = 16; // sync info
        if (_eac3)
        {
            bits += 35 + 1 + 1 + 1;
            if (_blocks != 6) bits++;
            if (_blocks == 6) bits += 2;
            bits += 10;
            bits += _blocks * 2 * _fbw; // use_frame_exp_strategy is still 0 when C counts this
            if (_lfe) bits += _blocks;
            bits += _blksCode != 3 ? 1 : _fbw * 5;
            bits += 10;
            if (_blocks != 1) bits++;
        }
        else bits += 49 + ((ReadOnlySpan<int>)[0, 0, 2, 2, 2, 4, 2, 4])[_mode];
        for (int blk = 0; blk < _blocks; blk++)
        {
            if (_eac3) bits += 3;
            else
            {
                bits += 2 * _fbw + 1 + 1 + 2 * _fbw + (_lfe ? 1 : 0) + 1;
                if (blk == 0) bits += 2 + 2 + 2 + 2 + 3;
                bits += 3;
            }
        }
        return bits + 1 + 1 + 16;
    }

    private void CountFrameBits()
    {
        int bits = 0;
        if (_eac3)
        {
            if (_opt.Eac3MixingMetadata)
            {
                if (_mode > 2) bits += 2;
                if (_hasCenter) bits += 6;
                if (_hasSurround) bits += 6;
                if (_lfe) bits++;
                bits += 1 + 1 + 2;
                if (_mode < 2) bits++;
                bits++;
            }
            if (_opt.Eac3InfoMetadata)
            {
                bits += 3 + 1 + 1;
                if (_mode == 2) bits += 2 + 2;
                if (_mode >= 6) bits += 2;
                bits++;
                if (_opt.AudioProductionInfo) bits += 5 + 2 + 1;
                bits++;
            }
            if (_mode > 1)
            {
                bits++;
                for (int blk = 1; blk < _blocks; blk++) bits += _block[blk].NewCplStrategy ? 2 : 1;
            }
            if (_cplOn) bits += _useFrameExpStrategy ? 5 : 2 * _blocks;
        }
        else
        {
            if (_opt.AudioProductionInfo) bits += 7;
            if (_bitstreamId == 6)
            {
                if (_opt.ExtendedBsi1) bits += 14;
                if (_opt.ExtendedBsi2) bits += 14;
            }
        }

        for (int blk = 0; blk < _blocks; blk++)
        {
            var b = _block[blk];
            if (b.NewCplStrategy)
            {
                if (!_eac3) bits++;
                if (b.CplInUse)
                {
                    if (_eac3) bits++;
                    if (!_eac3 || _mode != 2) bits += _fbw;
                    if (_mode == 2) bits++;
                    bits += 4 + 4;
                    bits += _eac3 ? 1 : _cplSubbands - 1;
                }
            }
            if (b.CplInUse)
            {
                bool exist = false;
                for (int ch = 1; ch <= _fbw; ch++)
                {
                    if (!_eac3 || b.NewCplCoords[ch] != 2) bits++;
                    if (b.NewCplCoords[ch] == 0) continue;
                    exist = true;
                    bits += 2 + (4 + 4) * _cplBands;
                }
                if (_mode == 2 && _phaseFlagsInUse && exist) bits += _cplBands;
            }
            if (_mode == 2)
            {
                if (!_eac3 || blk > 0) bits++;
                if (b.NewRematrixing) bits += b.RematrixBands;
            }
            for (int ch = 1; ch <= _fbw; ch++)
                if (Strategy(ch, blk) != Reuse) bits += b.InCpl[ch] ? 2 : 6 + 2;
            if (!_eac3)
            {
                if (b.CplInUse) bits += 2;
                if (b.NewSnrOffsets) bits += 6 + (_channels + (b.CplInUse ? 1 : 0)) * (4 + 3);
            }
            if (b.CplInUse)
            {
                if (!_eac3 || b.NewCplLeak != 2) bits++;
                if (b.NewCplLeak != 0) bits += 3 + 3;
            }
        }
        _frameBits = _frameBitsFixed + bits;
    }

    private void BitAllocMasking()
    {
        int gain = Ac3Tables.FastGain[FastGainCode];
        for (int ch = _cplOn ? 0 : 1; ch <= _channels; ch++)
            for (int blk = 0; blk < _blocks; blk++)
            {
                if (Strategy(ch, blk) == Reuse) continue;
                int i = Ix(ch, blk), start = _startFreq[ch], end = _block[blk].EndFreq[ch];
                var band = _bandPsd.AsSpan(i * 64, 64);
                Ac3BitAlloc.CalcPsd(_exp.AsSpan(i * MaxCoefs, MaxCoefs), start, end, _psd.AsSpan(i * MaxCoefs, MaxCoefs), band);
                Ac3BitAlloc.CalcMask(_alloc, band, start, end, gain, ch == _lfeChannel, DbaMode.None, 0, default, default, default, _mask.AsSpan(i * 64, 64));
            }
    }

    /// <summary>bit_alloc: fills the current bap buffer and returns the mantissa bits. snr is 0..1023.</summary>
    private int BitAlloc(int snr)
    {
        snr = (snr - 240) * 4;
        Span<ushort> counts = stackalloc ushort[MaxBlocks * 16], one = stackalloc ushort[16];
        counts.Clear();
        for (int blk = 0; blk < MaxBlocks; blk++)
        {
            counts[blk * 16 + 1] = counts[blk * 16 + 2] = 2;
            counts[blk * 16 + 4] = 1;
        }
        for (int ch = _cplOn ? 0 : 1; ch <= _channels; ch++)
            for (int blk = 0; blk < _blocks;)
            {
                int i = Ix(ch, blk), start = _startFreq[ch], end = _block[blk].EndFreq[ch];
                var bap = _bap.AsSpan(i * MaxCoefs, MaxCoefs);
                Ac3BitAlloc.CalcBap(_mask.AsSpan(i * 64, 64), _psd.AsSpan(i * MaxCoefs, MaxCoefs), start, end, snr, _alloc.Floor, Ac3Tables.Bap, bap);
                one.Clear();
                Ac3EncDsp.UpdateBapCounts(one, bap[start..end]);
                do
                {
                    var c = counts.Slice(blk * 16, 16);
                    for (int k = 0; k < c.Length; k++) c[k] += one[k];
                    blk++;
                }
                while (blk < _blocks && Strategy(ch, blk) == Reuse);
            }
        return Ac3EncDsp.MantissaSize(counts);
    }

    /// <summary>cbr_bit_allocation: the largest SNR offset that fits; false when none does.</summary>
    private bool CbrBitAllocation(int bitsLeft)
    {
        if (bitsLeft < 0) return false;
        int snr = _coarseSnr << 4;
        if ((snr | _fineSnr[1]) == 1023 && BitAlloc(1023) <= bitsLeft) return true;
        while (snr >= 0 && BitAlloc(snr) > bitsLeft) snr -= 64;
        if (snr < 0) return false;
        (_bap, _bap1) = (_bap1, _bap);
        for (int step = 64; step > 0; step >>= 2)
            while (snr + step <= 1023 && BitAlloc(snr + step) <= bitsLeft)
            {
                snr += step;
                (_bap, _bap1) = (_bap1, _bap);
            }
        (_bap, _bap1) = (_bap1, _bap);
        _coarseSnr = snr >> 4;
        for (int ch = _cplOn ? 0 : 1; ch <= _channels; ch++) _fineSnr[ch] = snr & 0xF;
        return true;
    }

    /// <summary>AC3Mant: position of the open group per grouped bap, and how many mantissas it has.</summary>
    private struct Groups3
    {
        public int At1, At2, At4, Count1, Count2, Count4;
    }

    /// <summary>ac3_quantize_mantissas.</summary>
    private void QuantizeMantissas()
    {
        for (int blk = 0; blk < _blocks; blk++)
        {
            var m = new Groups3();
            for (int ch = 1; ch <= _channels; ch++)
            {
                Quantize(ref m, ch, blk);
                if (ch == 1 && _cplOn) Quantize(ref m, 0, blk);
            }
        }
    }

    /// <summary>quantize_mantissas_blk_ch.</summary>
    private void Quantize(ref Groups3 groups, int ch, int blk)
    {
        var m = groups;
        int start = _startFreq[ch], n = _block[blk].EndFreq[ch] - start, at = Ix(ch, blk) * MaxCoefs + start, refAt = BapOffset(ch, blk) + start;
        ReadOnlySpan<int> coef = _fixed.AsSpan(at, n);
        ReadOnlySpan<byte> exp = _exp.AsSpan(refAt, n), bap = _bap.AsSpan(refAt, n);
        Span<short> all = _qmant, qmant = all.Slice(at, n);
        for (int i = 0; i < coef.Length; i++)
        {
            int c = coef[i], e = exp[i], v = bap[i];
            switch (v)
            {
                case 0: break;
                case 1:
                    v = Sym(c, e, 3);
                    if (m.Count1 == 0) { m.At1 = at + i; v *= 9; m.Count1 = 1; }
                    else
                    {
                        all[m.At1] += (short)(m.Count1 == 1 ? 3 * v : v);
                        m.Count1 = m.Count1 == 1 ? 2 : 0;
                        v = 128;
                    }
                    break;
                case 2:
                    v = Sym(c, e, 5);
                    if (m.Count2 == 0) { m.At2 = at + i; v *= 25; m.Count2 = 1; }
                    else
                    {
                        all[m.At2] += (short)(m.Count2 == 1 ? 5 * v : v);
                        m.Count2 = m.Count2 == 1 ? 2 : 0;
                        v = 128;
                    }
                    break;
                case 3: v = Sym(c, e, 7); break;
                case 4:
                    v = Sym(c, e, 11);
                    if (m.Count4 == 0) { m.At4 = at + i; v *= 11; m.Count4 = 1; }
                    else { all[m.At4] += (short)v; m.Count4 = 0; v = 128; }
                    break;
                case 5: v = Sym(c, e, 15); break;
                case 14: v = Asym(c, e, 14); break;
                case 15: v = Asym(c, e, 16); break;
                default: v = Asym(c, e, v - 1); break;
            }
            qmant[i] = (short)v;
        }
        groups = m;

        static int Sym(int c, int e, int levels) => (((levels * c) >> (24 - e)) + levels) >> 1;
        static int Asym(int c, int e, int bits) => Math.Min((((c << e) >> (24 - bits)) + 1) >> 1, (1 << (bits - 1)) - 1);
    }
}
