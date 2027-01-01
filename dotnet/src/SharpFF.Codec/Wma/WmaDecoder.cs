// Port of libavcodec/wmadec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Wma;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Wma
{
    /// <summary>Windows Media Audio 1 and 2.</summary>
    internal sealed class WmaDecoder : Decoder
    {
        private const int LspCoefs = 10, LspPowBits = 7;
        private static readonly float[] s_pow = PowTable();
        private static readonly Vlc s_expVlc = Vlc.Create(8, Aac.AacTables.ScalefactorBits, Aac.AacTables.ScalefactorCode);
        private static readonly Vlc s_hgainVlc = HgainVlc();

        private readonly WmaState _s;
        private readonly bool _useExpVlc, _useReservoir, _useVariable;
        private readonly int _channels, _frameLen, _frameLenBits, _blockAlign;
        private readonly Mdct[] _mdct;
        private readonly float[][] _windows;
        private readonly bool[][] _highCoded;
        private readonly int[][] _highValues;
        private readonly float[][] _exponents, _coefs1, _coefs, _out;
        private readonly float[] _maxExponent = [1, 1], _output = new float[2 * WmaState.BlockMaxSize];
        private readonly bool[] _coded = new bool[2], _expInit = new bool[2];
        private readonly int[] _expBsize = new int[2];
        private readonly byte[] _last = new byte[WmaState.MaxSuperframe + 64];
        private readonly float[] _lspCos = [], _lspPowE = [], _lspPowM1 = [], _lspPowM2 = [];
        private readonly float[] _overlap = new float[2 * WmaState.BlockMaxSize];

        private bool _resetBlocks = true, _msStereo, _checkSkip, _priming, _anyCoded, _hasCoefs;
        private int _blockBits, _nextBits, _prevBits, _blockLen, _blockNum, _blockPos, _bitLimit;
        private int _lastBitOffset, _lastLen, _noiseIndex, _pendingSamples, _superframeIndex, _recoverySkip;
        private uint _updateSkip;
        private long _clock;
        private (byte[]? Skip, bool Discard) _pending;

        private static float[] PowTable()
        {
            var t = new float[TableSize];
            for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(10, (i - 60) / 16.0);
            return t;
        }
        private const int TableSize = 156;

        private static Vlc HgainVlc()
        {
            ReadOnlySpan<byte> t = WmaTables.WmaHgainHufftab;
            var (len, sym) = (new sbyte[t.Length / 2], new int[t.Length / 2]);
            for (int i = 0; i < len.Length; i++) (sym[i], len[i]) = (t[2 * i], (sbyte)t[2 * i + 1]);
            return Vlc.FromLengths(9, len, sym, -18);
        }

        public WmaDecoder(CodecParameters par, CodecOptions options, bool v1) : base(par, options)
        {
            _blockAlign = Par.BlockAlign;
            if (_blockAlign <= 0) throw SharpFFException.InvalidArgument("block_align is not set");
            ReadOnlySpan<byte> extra = Par.ExtraData;
            int flags2 = v1 && extra.Length >= 4 ? BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]) : !v1 && extra.Length >= 6 ? BinaryPrimitives.ReadUInt16LittleEndian(extra[4..]) : 0;
            (_useExpVlc, _useReservoir, _useVariable) = ((flags2 & 1) != 0, (flags2 & 2) != 0, (flags2 & 4) != 0);
            // Fixes AVISynth's broken files.
            if (!v1 && extra.Length >= 8 && flags2 == 0xd) _useVariable = false;
            _s = new WmaState(Par, v1, flags2, _useExpVlc, _useVariable);
            (_channels, _frameLen, _frameLenBits) = (_s.Channels, _s.FrameLen, _s.FrameLenBits);
            _nextBits = _prevBits = _blockBits = _frameLenBits;
            _mdct = new Mdct[_s.NbBlockSizes];
            _windows = new float[_s.NbBlockSizes][];
            for (int i = 0; i < _mdct.Length; i++)
            {
                _mdct[i] = new Mdct(1 << (_frameLenBits - i), true, 1f / 32768f, true);
                _windows[i] = WmaCommon.SineWindow(_frameLenBits - i);
            }
            (_highCoded, _highValues) = (new bool[2][], new int[2][]);
            (_exponents, _coefs1, _coefs, _out) = (new float[2][], new float[2][], new float[2][], new float[2][]);
            for (int ch = 0; ch < 2; ch++)
            {
                (_highCoded[ch], _highValues[ch]) = (new bool[WmaState.HighBandMax], new int[WmaState.HighBandMax]);
                (_exponents[ch], _coefs1[ch], _coefs[ch], _out[ch]) = (new float[WmaState.BlockMaxSize], new float[WmaState.BlockMaxSize], new float[WmaState.BlockMaxSize], new float[2 * WmaState.BlockMaxSize]);
            }
            if (!_useExpVlc)
            {
                (_lspCos, _lspPowE, _lspPowM1, _lspPowM2) = (new float[_frameLen], new float[256], new float[1 << LspPowBits], new float[1 << LspPowBits]);
                float wdel = (float)(Math.PI / _frameLen);
                for (int i = 0; i < _frameLen; i++) _lspCos[i] = (float)(2.0f * Math.Cos(wdel * i));
                for (int i = 0; i < 256; i++) _lspPowE[i] = MathF.Pow(2, (float)((i - 126) * -0.25));
                float b = 1;
                for (int i = (1 << LspPowBits) - 1; i >= 0; i--)
                {
                    int m = (1 << LspPowBits) + i;
                    float a = (float)((float)m * (0.5 / (1 << LspPowBits)));
                    a = (float)(1 / Math.Sqrt(Math.Sqrt(a)));
                    _lspPowM1[i] = 2 * a - b;
                    _lspPowM2[i] = b - a;
                    b = a;
                }
            }
            Par.SampleFormat = SampleFormat.FltP;
            ResetState();
        }

        protected override void ResetState()
        {
            _rest.Unref();
            _pendingSamples = _lastBitOffset = _lastLen = 0;
            foreach (var o in _out) Array.Clear(o);
            SkipNextSamples(2 * _frameLen);
            _clock = FFConst.NoPts;
            _checkSkip = true;
            _superframeIndex = -1;
            _recoverySkip = 0;
            _updateSkip = 0;
            _pending = default;
            _priming = false;
        }

        private float PowM14(float x)
        {
            uint u = BitConverter.SingleToUInt32Bits(x);
            uint e = u >> 23 & 255, m = u >> (23 - LspPowBits) & ((1 << LspPowBits) - 1);
            float t = BitConverter.UInt32BitsToSingle((u << LspPowBits & ((1 << 23) - 1)) | (127 << 23));
            return _lspPowE[e] * (_lspPowM1[m] + _lspPowM2[m] * t);
        }

        private void DecodeExpLsp(ref BitReader gb, int ch)
        {
            Span<float> lsp = stackalloc float[LspCoefs];
            for (int i = 0; i < LspCoefs; i++) lsp[i] = WmaTables.WmaLspCodebook[i * 16 + (int)gb.Read(i is 0 or >= 8 ? 3 : 4)];
            int shift = _frameLenBits - _blockBits;
            float max = 0;
            Span<float> o = _exponents[ch].AsSpan(0, _blockLen);
            for (int i = 0; i < o.Length; i++)
            {
                float p = 0.5f, q = 0.5f, w = _lspCos[i << shift];
                for (int j = 1; j < LspCoefs; j += 2)
                {
                    q *= w - lsp[j - 1];
                    p *= w - lsp[j];
                }
                p *= p * (2.0f - w);
                q *= q * (2.0f + w);
                float v = PowM14(p + q);
                if (v > max) max = v;
                o[i] = v;
            }
            _maxExponent[ch] = max;
        }

        private void DecodeExpVlc(ref BitReader gb, int ch)
        {
            ushort[] bands = _s.ExponentBands[_frameLenBits - _blockBits];
            Span<float> o = _exponents[ch];
            int band = 0, pos = 0, last = 36;
            float max = 0;
            if (_s.Version == 1)
            {
                last = (int)gb.Read(5) + 10;
                max = s_pow[60 + last];
                Fill(o, max);
            }
            while (pos < _blockLen)
            {
                last += WmaCommon.ReadVlc(ref gb, s_expVlc) - 60;
                if ((uint)last + 60 >= (uint)s_pow.Length) throw SharpFFException.InvalidData("Exponent out of range");
                float v = s_pow[60 + last];
                if (v > max) max = v;
                Fill(o, v);
            }
            _maxExponent[ch] = max;

            void Fill(Span<float> o, float v)
            {
                int n = band < bands.Length ? bands[band++] : 0;
                if (n == 0) n = 4; // what Duff's device of the C code does
                n = Math.Min(n, o.Length - pos);
                o.Slice(pos, n).Fill(v);
                pos += n;
            }
        }

        private void Window(Span<float> o)
        {
            ReadOnlySpan<float> src = _output;
            int len = _blockLen;
            if (_blockBits <= _prevBits) FloatDsp.MulAdd(o[..len], src[..len], _windows[_frameLenBits - _blockBits].AsSpan(0, len), o[..len]);
            else
            {
                int l = 1 << _prevBits, n = (len - l) / 2;
                FloatDsp.MulAdd(o.Slice(n, l), src.Slice(n, l), _windows[_frameLenBits - _prevBits].AsSpan(0, l), o.Slice(n, l));
                src.Slice(n + l, n).CopyTo(o[(n + l)..]);
            }
            o = o.Slice(len, len);
            src = src.Slice(len, len);
            if (_blockBits <= _nextBits) FloatDsp.MulReverse(o, src, _windows[_frameLenBits - _blockBits].AsSpan(0, len));
            else
            {
                int l = 1 << _nextBits, n = (len - l) / 2;
                src[..n].CopyTo(o);
                FloatDsp.MulReverse(o.Slice(n, l), src.Slice(n, l), _windows[_frameLenBits - _nextBits].AsSpan(0, l));
                o.Slice(n + l, n).Clear();
            }
        }

        private int BlockSizeBits(ref BitReader gb, int n)
        {
            int v = (int)gb.Read(n);
            return v < _s.NbBlockSizes ? _frameLenBits - v : throw SharpFFException.InvalidData("Block length out of range");
        }

        /// <summary>wma_decode_block; true at the end of the frame.</summary>
        private bool DecodeBlock(ref BitReader gb)
        {
            int channels = _channels;
            if (_useVariable)
            {
                int n = MathUtil.Log2((uint)(_s.NbBlockSizes - 1)) + 1;
                if (_resetBlocks)
                {
                    _resetBlocks = false;
                    _prevBits = BlockSizeBits(ref gb, n);
                    _blockBits = BlockSizeBits(ref gb, n);
                }
                else (_prevBits, _blockBits) = (_blockBits, _nextBits);
                _nextBits = BlockSizeBits(ref gb, n);
            }
            else _nextBits = _prevBits = _blockBits = _frameLenBits;
            int bsize = _frameLenBits - _blockBits;
            if (bsize >= _s.NbBlockSizes) throw SharpFFException.InvalidData("block_len_bits not initialized to a valid value");
            _blockLen = 1 << _blockBits;
            if (_blockPos + _blockLen > _frameLen) throw SharpFFException.InvalidData("frame_len overflow");
            if (channels == 2) _msStereo = gb.ReadBit();
            bool any = false;
            for (int ch = 0; ch < channels; ch++) any |= _coded[ch] = gb.ReadBit();
            _anyCoded |= any;
            if (any) DecodeCoefs(ref gb, bsize);

            var mdct = _mdct[bsize];
            for (int ch = 0; ch < channels; ch++)
            {
                if (_coded[ch]) mdct.Transform(_coefs[ch].AsSpan(0, _blockLen), _output.AsSpan(0, 2 * _blockLen));
                else if (!(_msStereo && ch == 1)) Array.Clear(_output);
                Window(_out[ch].AsSpan(_frameLen / 2 + _blockPos - _blockLen / 2));
            }
            _blockNum++;
            _blockPos += _blockLen;
            return _blockPos >= _frameLen;
        }

        private void DecodeCoefs(ref BitReader gb, int bsize)
        {
            int channels = _channels, totalGain = 1;
            for (; ; )
            {
                if (_bitLimit - gb.Position < 7) throw SharpFFException.InvalidData("total_gain overread");
                int a = (int)gb.Read(7);
                totalGain += a;
                if (a != 127) break;
            }
            int coefBits = WmaCommon.TotalGainToBits(totalGain), high = _s.HighSizes[bsize];
            int[] highBands = _s.HighBands[bsize];
            Span<int> counts = stackalloc int[2];
            counts.Fill(_s.CoefsEnd[bsize] - _s.CoefsStart);
            if (_s.UseNoise)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    if (!_coded[ch]) continue;
                    for (int i = 0; i < high; i++)
                        if (_highCoded[ch][i] = gb.ReadBit()) counts[ch] -= highBands[i];
                }
                for (int ch = 0; ch < channels; ch++)
                {
                    if (!_coded[ch]) continue;
                    int val = int.MinValue;
                    for (int i = 0; i < high; i++)
                    {
                        if (!_highCoded[ch][i]) continue;
                        val = val == int.MinValue ? (int)gb.Read(7) - 19 : val + HgainDelta(ref gb);
                        _highValues[ch][i] = val;
                    }
                }
            }
            if (_blockBits == _frameLenBits || gb.ReadBit())
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    if (!_coded[ch]) continue;
                    if (_useExpVlc) DecodeExpVlc(ref gb, ch);
                    else DecodeExpLsp(ref gb, ch);
                    _expBsize[ch] = bsize;
                    _expInit[ch] = true;
                }
            }
            for (int ch = 0; ch < channels; ch++)
                if (_coded[ch] && !_expInit[ch]) throw SharpFFException.InvalidData("Exponents missing");
            for (int ch = 0; ch < channels; ch++)
            {
                if (_coded[ch])
                {
                    var c = _coefs1[ch].AsSpan(0, _blockLen);
                    c.Clear();
                    int end = WmaCommon.RunLevelDecode(ref gb, _s.CoefVlcs[ch == 1 && _msStereo ? 1 : 0], false, c, 0, counts[ch], _frameLenBits, coefBits);
                    if (end < 0) throw SharpFFException.InvalidData("overflow in spectral RLE");
                    _hasCoefs |= end > 0;
                }
                if (_s.Version == 1 && channels >= 2) gb.AlignToByte();
            }

            float norm = _s.MdctNorm(_blockLen);
            for (int ch = 0; ch < channels; ch++)
            {
                if (!_coded[ch]) continue;
                float mult = (float)(WmaCommon.Exp10(totalGain * 0.05) / _maxExponent[ch]);
                mult *= norm;
                if (_s.UseNoise) ScaleNoise(ch, bsize, mult, norm);
                else
                {
                    int start = _s.CoefsStart, n = counts[ch], esize = _expBsize[ch];
                    var o = _coefs[ch].AsSpan(0, _blockLen);
                    o[..start].Clear();
                    o[(start + n)..].Clear();
                    o = o.Slice(start, n);
                    if (esize == bsize) MulMul(o, _coefs1[ch].AsSpan(0, n), _exponents[ch].AsSpan(start, n), mult);
                    else
                    {
                        ReadOnlySpan<float> e = _exponents[ch], c = _coefs1[ch].AsSpan(0, n);
                        for (int i = 0; i < o.Length; i++) o[i] = c[i] * e[(i + start) << bsize >> esize] * mult;
                    }
                }
            }
            if (_msStereo && _coded[1])
            {
                if (!_coded[0])
                {
                    _coefs[0].AsSpan(0, _blockLen).Clear();
                    _coded[0] = true;
                }
                FloatDsp.Butterflies(_coefs[0].AsSpan(0, _blockLen), _coefs[1].AsSpan(0, _blockLen));
            }
        }

        private static int HgainDelta(ref BitReader gb)
        {
            int v = gb.ReadVlc(s_hgainVlc);
            return v;
        }

        /// <summary>o = a * b * m.</summary>
        private static void MulMul(Span<float> o, ReadOnlySpan<float> a, ReadOnlySpan<float> b, float m)
        {
            TensorPrimitives.Multiply(a, b, o);
            TensorPrimitives.Multiply(o, m, o);
        }

        private void ScaleNoise(int ch, int bsize, float mult, float norm)
        {
            float[] noise = _s.Noise;
            int[] bands = _s.HighBands[bsize];
            int esize = _expBsize[ch], n1 = _s.HighSizes[bsize], ni = _noiseIndex, c = 0, src = 0, last = 0;
            ReadOnlySpan<float> exp = _exponents[ch], coefs1 = _coefs1[ch];
            Span<float> o = _coefs[ch].AsSpan(0, _blockLen);
            Span<float> power = stackalloc float[WmaState.HighBandMax];
            const int Mask = WmaState.NoiseSize - 1;

            for (int i = 0; i < _s.CoefsStart; i++, ni = (ni + 1) & Mask) o[c++] = noise[ni] * exp[i << bsize >> esize] * mult;

            int e = _s.HighBandStart[bsize] << bsize >> esize;
            for (int j = 0; j < n1; j++)
            {
                int n = bands[j];
                if (_highCoded[ch][j])
                {
                    float e2 = 0;
                    for (int i = 0; i < n; i++)
                    {
                        float v = exp[e + (i << bsize >> esize)];
                        e2 += v * v;
                    }
                    power[j] = e2 / n;
                    last = j;
                }
                e += n << bsize >> esize;
            }

            e = _s.CoefsStart << bsize >> esize;
            for (int j = -1; j < n1; j++)
            {
                int n = j < 0 ? _s.HighBandStart[bsize] - _s.CoefsStart : bands[j];
                if (n > 0)
                {
                    var d = o.Slice(c, n);
                    if (j >= 0 && _highCoded[ch][j])
                    {
                        float m1 = (float)Math.Sqrt(power[j] / power[last]);
                        m1 = (float)(m1 * WmaCommon.Exp10(_highValues[ch][j] * 0.05));
                        m1 /= _maxExponent[ch] * _s.NoiseMult;
                        m1 *= norm;
                        if (bsize == esize && ni + n <= noise.Length) MulMul(d, noise.AsSpan(ni, n), exp.Slice(e, n), m1);
                        else
                            for (int i = 0; i < d.Length; i++) d[i] = noise[(ni + i) & Mask] * exp[e + (i << bsize >> esize)] * m1;
                    }
                    else
                    {
                        ReadOnlySpan<float> s = coefs1.Slice(src, n);
                        src += n;
                        if (bsize == esize && ni + n <= noise.Length)
                        {
                            TensorPrimitives.Add(s, noise.AsSpan(ni, n), d);
                            MulMul(d, d, exp.Slice(e, n), mult);
                        }
                        else
                            for (int i = 0; i < d.Length; i++) d[i] = (s[i] + noise[(ni + i) & Mask]) * exp[e + (i << bsize >> esize)] * mult;
                    }
                    ni = (ni + n) & Mask;
                    c += n;
                }
                e += n << bsize >> esize;
            }

            float tail = mult * exp[Math.Max(e + (-(1 << bsize) >> esize), 0)];
            for (int i = _blockLen - _s.CoefsEnd[bsize]; i > 0 && c < o.Length; i--, ni = (ni + 1) & Mask) o[c++] = noise[ni] * tail;
            _noiseIndex = ni;
        }

        private void Advance(long samples)
        {
            if (_clock != FFConst.NoPts) _clock = MathUtil.SatAdd(_clock, samples);
        }

        private void DecodeBlocks(ref BitReader gb)
        {
            int overlap = 0;
            (_blockNum, _blockPos, _anyCoded, _hasCoefs) = (0, 0, false, false);
            for (; ; )
            {
                bool end = DecodeBlock(ref gb);
                if (_recoverySkip >= _frameLen && _blockNum == 1) overlap = 1 << Math.Min(_prevBits, _blockBits);
                if (end) break;
            }
            if (overlap > 0)
            {
                _recoverySkip -= (_frameLen - overlap) / 2;
                Advance(overlap);
            }
            if (_checkSkip)
            {
                if (!_anyCoded || _hasCoefs)
                {
                    SkipNextSamples(_frameLen);
                    if (_useReservoir) Advance(2 * _frameLen);
                }
                _checkSkip = false;
            }
        }

        /// <summary>wma_decode_frame: one frame into <paramref name="f"/> at sample <paramref name="offset"/>; returns its length.</summary>
        private int DecodeFrame(ref BitReader gb, Frame f, int offset)
        {
            DecodeBlocks(ref gb);
            int skip = Math.Min(_recoverySkip, _frameLen), n = _frameLen - skip;
            _recoverySkip -= skip;
            for (int ch = 0; ch < _channels; ch++)
            {
                Span<float> o = _out[ch].AsSpan(0, 2 * _frameLen);
                Bytes.Write(o.Slice(skip, n), f.AudioData(ch)[(offset * 4)..]);
                o[_frameLen..].CopyTo(o);
                o[_frameLen..].Clear();
            }
            return n;
        }

        private bool DecodePending(int len)
        {
            for (int ch = 0; ch < _channels; ch++) _out[ch].AsSpan(0, len).CopyTo(_overlap.AsSpan(ch * WmaState.BlockMaxSize));
            _last.AsSpan(_lastLen, 64).Clear();
            bool ok = false;
            try
            {
                var gb = new BitReader(_last, _lastLen);
                _bitLimit = _lastLen * 8;
                gb.Skip(_lastBitOffset);
                DecodeBlocks(ref gb);
                ok = gb.Position <= _bitLimit;
            }
            catch (SharpFFException) { }
            _lastLen = 0;
            if (!ok)
                for (int ch = 0; ch < _channels; ch++) _overlap.AsSpan(ch * WmaState.BlockMaxSize, len).CopyTo(_out[ch]);
            return ok;
        }

        private int CompletedSamples() =>
            _frameLenBits - _blockBits >= _s.NbBlockSizes || _frameLenBits - _nextBits >= _s.NbBlockSizes ? 0 : (_frameLen - (1 << Math.Min(_blockBits, _nextBits))) >> 1;

        private bool TimeBaseValid => PacketTimeBase is { Num: > 0, Den: > 0 };

        private void SetFramePts(Frame f, bool priming)
        {
            Rational tb = new(1, Par.SampleRate);
            bool fine = (long)PacketTimeBase.Num * tb.Den < (long)tb.Num * PacketTimeBase.Den;
            if (_useReservoir) WmaTiming.SetFramePts(f, tb, PacketTimeBase, ref _clock, priming && fine ? Rounding.Down : Rounding.NearInf);
            else if (TimeBaseValid)
            {
                if (_clock == FFConst.NoPts) _clock = -(long)PendingSkipSamples;
                f.Pts = MathUtil.RescaleQRnd(_clock, tb, PacketTimeBase, fine ? Rounding.Zero : Rounding.NearInf);
                f.Duration = MathUtil.RescaleQ(f.SampleCount, tb, PacketTimeBase);
                if (f.Pts > long.MaxValue - f.Duration) f.Duration = 0;
                Advance(f.SampleCount);
            }
            f.BestEffortTimestamp = f.Pts != FFConst.NoPts ? f.Pts : f.PktDts;
        }

        /// <summary>defer_skip.</summary>
        private void DeferSkip(byte[]? skip)
        {
            if (skip is { Length: >= 10 }) _updateSkip = (uint)Math.Min((ulong)_updateSkip + BinaryPrimitives.ReadUInt32LittleEndian(skip), int.MaxValue);
        }

        /// <summary>apply_update, then output with the given trimming.</summary>
        private void Emit(Frame f, byte[]? side, bool discard, bool clearStart, bool clearEnd)
        {
            if (side is { Length: < 10 }) side = null;
            if (side is not null && (clearStart || clearEnd))
            {
                side = side.AsSpan().ToArray();
                if (clearStart) side.AsSpan(0, 4).Clear();
                if (clearEnd) side.AsSpan(4, 4).Clear();
                else BinaryPrimitives.WriteUInt32LittleEndian(side.AsSpan(4), Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(side.AsSpan(4)), (uint)f.SampleCount));
            }
            if (_updateSkip > 0)
            {
                uint skip = side is null ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(side);
                uint add = (uint)Math.Min(_updateSkip, Math.Max(f.SampleCount - (long)(skip != 0 ? skip : (uint)PendingSkipSamples), 0));
                if (skip != 0)
                {
                    side = side.AsSpan().ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(side, (uint)Math.Min((ulong)skip + add, int.MaxValue));
                }
                else SkipNextSamples((int)Math.Min((long)PendingSkipSamples + add, int.MaxValue));
                _updateSkip -= add;
            }
            PacketTrim = (side, discard);
            Output(f);
        }

        /// <summary>wma_hold_pending: samples of the last incomplete frame that no later packet can change.</summary>
        private int HoldPending()
        {
            if (_pendingSamples == 0)
            {
                int len = _recoverySkip >= _frameLen ? 0 : CompletedSamples();
                if (_lastLen > 0 && DecodePending(len)) len = _frameLen + CompletedSamples();
                _pendingSamples = Math.Max(len - _recoverySkip, 0);
            }
            return _pendingSamples;
        }

        private void CopyPending(Frame f)
        {
            for (int ch = 0; ch < _channels; ch++) Bytes.Write(_out[ch].AsSpan(_recoverySkip, _pendingSamples), f.AudioData(ch));
        }

        private Frame PendingFrame()
        {
            var f = NewFrame();
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, _pendingSamples, Par.SampleRate);
            CopyPending(f);
            (f.Pts, f.PktDts, f.Duration) = (FFConst.NoPts, FFConst.NoPts, 0);
            return f;
        }

        protected override void Drain()
        {
            if (_superframeIndex < 0 || HoldPending() == 0) return;
            var f = PendingFrame();
            _pendingSamples = 0;
            _superframeIndex = -1;
            SetFramePts(f, _priming);
            Emit(f, _pending.Skip, _pending.Discard, true, false);
            _pending = default;
        }

        /// <summary>What is left of a packet with several superframes.</summary>
        private readonly Packet _rest = new();

        protected override void Decode(Packet packet)
        {
            DecodeSuperframe(packet);
            if (packet.Size <= _blockAlign) return;
            _rest.Ref(packet);
            SkipSuperframe();
        }

        private void SkipSuperframe()
        {
            _rest.TrimStart(_blockAlign);
            _rest.Pts = _rest.Dts = FFConst.NoPts;
        }

        protected override bool DecodeRest()
        {
            if (_rest.Size == 0) return false;
            bool more = false;
            try
            {
                DecodeSuperframe(_rest);
                if (more = _rest.Size > _blockAlign) SkipSuperframe();
            }
            finally { if (!more) _rest.Unref(); }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            _rest.Unref();
            base.Dispose(disposing);
        }

        private void DecodeSuperframe(Packet packet)
        {
            byte[]? side = packet.SideData is null ? null : packet.GetSideData(PacketSideDataType.SkipSamples);
            bool discard = (packet.Flags & PacketFlags.Discard) != 0;
            if (packet.Size == 0)
            {
                if (side is not { Length: >= 10 }) return;
                if (_useReservoir)
                {
                    var s = new byte[10];
                    side.AsSpan(4, 4).CopyTo(s.AsSpan(4));
                    _pending.Skip = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(4)) != 0 ? s : null;
                }
                DeferSkip(side);
                return;
            }
            int size = _blockAlign;
            if (packet.Size < size) throw SharpFFException.InvalidData($"Input packet size too small ({packet.Size} < {size})");

            var pk = new BitReader(packet.PaddedData, size);
            int index = -1, starts = 0, bitOffset = 0, frames = 1, held = 0;
            bool lost = false;
            if (_useReservoir)
            {
                index = (int)pk.Read(4);
                starts = (int)pk.Read(4);
                bitOffset = (int)pk.Read(_s.ByteOffsetBits + 3);
                if (bitOffset > pk.BitsLeft) throw SharpFFException.InvalidData("Invalid last frame bit offset");
                lost = _pendingSamples > 0 || (_superframeIndex >= 0 && index != ((_superframeIndex + 1) & 15));
                if (starts == 0 && (lost || _lastLen == 0)) throw SharpFFException.InvalidData("No frame to complete");
                if (lost) held = HoldPending();
                frames = Math.Max(starts - 1, 0) + (_lastLen > 0 ? 1 : 0);
            }
            bool split = held > 0; // fftools set AV_CODEC_FLAG_COPY_OPAQUE
            int offset = split ? 0 : held;
            Frame? heldFrame = split ? PendingFrame() : null, frame = null;
            if (offset + frames * _frameLen > 0)
            {
                frame = NewFrame();
                frame.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, offset + frames * _frameLen, Par.SampleRate);
            }
            long heldClock = _clock;
            int heldSkip = _recoverySkip;
            bool priming = lost || _priming;
            long packetPts = WmaTiming.PacketPts(packet, PacketTimeBase, Par.SampleRate, priming ? Rounding.Down : _useReservoir ? Rounding.NearInf : Rounding.Zero);
            if (packetPts != FFConst.NoPts)
            {
                if (_useReservoir && !priming) _clock = MathUtil.SatSub(packetPts, _clock == FFConst.NoPts ? 2 * _frameLen : _frameLen + CompletedSamples());
                else if (_lastLen == 0) _clock = packetPts;
            }
            if (held > 0)
                for (int ch = 0; ch < _channels; ch++) _out[ch].AsSpan(_recoverySkip, held).CopyTo(_overlap.AsSpan(ch * WmaState.BlockMaxSize));
            if (lost)
            {
                if (held > 0 && !split) CopyPending(frame!);
                _recoverySkip = _frameLen + (held > 0 ? (_recoverySkip + held) % _frameLen : 0);
                foreach (var o in _out) Array.Clear(o);
            }
            try
            {
                if (_useReservoir)
                {
                    _superframeIndex = index;
                    if (_lastLen > 0)
                    {
                        if (_lastLen + ((bitOffset + 7) >> 3) > WmaState.MaxSuperframe) throw SharpFFException.InvalidData("Superframe too large");
                        int q = _lastLen, len = bitOffset;
                        for (; len > 7; len -= 8) _last[q++] = (byte)pk.Read(8);
                        if (len > 0) _last[q++] = (byte)(pk.Read(len) << (8 - len));
                        _last.AsSpan(q, 64).Clear();
                        var gb = new BitReader(_last, q);
                        _bitLimit = _lastLen * 8 + bitOffset;
                        gb.Skip(_lastBitOffset);
                        offset += DecodeFrame(ref gb, frame!, offset);
                        frames--;
                    }
                    else pk.Skip(bitOffset);
                    if (pk.Position >= WmaState.MaxSuperframe * 8) throw SharpFFException.InvalidData("Superframe too large");
                    _resetBlocks = true;
                }
                _bitLimit = size * 8;
                for (int i = 0; i < frames; i++) offset += DecodeFrame(ref pk, frame!, offset);
                if (starts > 0)
                {
                    int pos = pk.Position;
                    _lastBitOffset = pos & 7;
                    pos >>= 3;
                    int len = size - pos;
                    if (len is > WmaState.MaxSuperframe or < 0) throw SharpFFException.InvalidData($"len {len} invalid");
                    _lastLen = len;
                    packet.Data.Slice(pos, len).CopyTo(_last);
                }
                else _lastLen = 0;
            }
            catch (SharpFFException)
            {
                _lastLen = 0;
                if (held > 0)
                {
                    for (int ch = 0; ch < _channels; ch++) _overlap.AsSpan(ch * WmaState.BlockMaxSize, held).CopyTo(_out[ch].AsSpan(heldSkip));
                    (_clock, _recoverySkip) = (heldClock, heldSkip);
                }
                else _priming = false;
                if (frame is not null) Recycle(frame);
                if (heldFrame is not null) Recycle(heldFrame);
                throw;
            }

            var pending = _pending;
            bool defer = false, clearEnd = false;
            if (_useReservoir)
            {
                _pendingSamples = 0;
                _pending = (side is { Length: >= 10 } ? side.AsSpan().ToArray() : null, discard);
                if (offset == 0) defer = true;
                else if (_lastLen > 0 || CompletedSamples() > 0) clearEnd = true;
                else _pending.Skip = null;
            }
            _priming = priming && offset == (split ? 0 : held);
            if (held > 0 && _clock != FFConst.NoPts) _clock = MathUtil.SatSub(_clock, held);
            if (heldFrame is not null)
            {
                SetFramePts(heldFrame, priming);
                Emit(heldFrame, pending.Skip, pending.Discard, true, false);
            }
            if (frame is not null && offset > 0)
            {
                frame.SampleCount = offset;
                frame.PktDts = packet.Dts;
                frame.Pts = packet.Pts;
                frame.Duration = packet.Duration;
                SetFramePts(frame, priming);
                Emit(frame, side, discard, false, clearEnd);
            }
            else if (frame is not null) Recycle(frame);
            if (defer) DeferSkip(side);
        }
    }

    /// <summary>The timestamp helpers of wma_common.c.</summary>
    internal static class WmaTiming
    {
        /// <summary>ff_wma_packet_pts.</summary>
        public static long PacketPts(Packet p, Rational packetTb, int sampleRate, Rounding rounding)
        {
            long pts = p.Pts != FFConst.NoPts ? p.Pts : p.Dts;
            return pts == FFConst.NoPts || packetTb.Num <= 0 || packetTb.Den <= 0 ? FFConst.NoPts : MathUtil.RescaleQRnd(pts, packetTb, new(1, sampleRate), rounding);
        }

        /// <summary>ff_wma_set_frame_pts.</summary>
        public static void SetFramePts(Frame f, Rational tb, Rational packetTb, ref long clock, Rounding rounding)
        {
            if (packetTb.Num <= 0 || packetTb.Den <= 0) return;
            if (clock == FFConst.NoPts)
            {
                f.Pts = f.PktDts = f.BestEffortTimestamp = FFConst.NoPts;
                f.Duration = MathUtil.RescaleQ(f.SampleCount, tb, packetTb);
                return;
            }
            f.Pts = MathUtil.RescaleQRnd(clock, tb, packetTb, rounding);
            clock = MathUtil.SatAdd(clock, f.SampleCount);
            long next = MathUtil.RescaleQRnd(clock, tb, packetTb, rounding);
            f.Duration = f.Pts == FFConst.NoPts || next == FFConst.NoPts ? 0 : MathUtil.SatSub(next, f.Pts);
            f.BestEffortTimestamp = f.Pts != FFConst.NoPts ? f.Pts : f.PktDts;
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterWma()
        {
            CodecRegistry.Add(new DecoderInfo("wmav1", CodecId.Wmav1, static (p, o) => new WmaDecoder(p, o, true)));
            CodecRegistry.Add(new DecoderInfo("wmav2", CodecId.Wmav2, static (p, o) => new WmaDecoder(p, o, false)));
            CodecRegistry.Add(new DecoderInfo("wmalossless", CodecId.Wmalossless, static (p, o) => new WmaLosslessDecoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("wmapro", CodecId.Wmapro, static (p, o) => new WmaProDecoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("wmavoice", CodecId.Wmavoice, static (p, o) => new WmaVoiceDecoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("xma1", CodecId.Xma1, static (p, o) => new XmaDecoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("xma2", CodecId.Xma2, static (p, o) => new XmaDecoder(p, o)));
            CodecRegistry.Add(new EncoderInfo("wmav1", CodecId.Wmav1, static (p, t, o) => new WmaEncoder(p, t, o, true), SampleFormats: [SampleFormat.FltP]));
            CodecRegistry.Add(new EncoderInfo("wmav2", CodecId.Wmav2, static (p, t, o) => new WmaEncoder(p, t, o, false), SampleFormats: [SampleFormat.FltP]));
        }
    }
}
