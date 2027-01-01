// Port of libavcodec/mlpdec.c and mlpdsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Mlp;
using SharpFF.Util;
using static SharpFF.Codec.Mlp.MlpCommon;

namespace SharpFF.Codec.Mlp
{
    /// <summary>MLP and TrueHD. As in C, at most the first three substreams are decoded (no 16 channel Atmos objects).</summary>
    internal sealed class MlpDecoder : Decoder
    {
        private struct Filter
        {
            public int Order, Shift;
            /// <summary>Newest value first.</summary>
            public readonly int[] State = new int[MaxFirOrder], Coeff = new int[MaxFirOrder];
            public Filter() { }
        }

        private struct Channel
        {
            public Filter Fir = new(), Iir = new();
            public int HuffOffset, SignHuffOffset, Codebook, HuffLsbs;
            public Channel() { }
        }

        private sealed class Substream
        {
            public bool RestartSeen, EndOfStream, NoiseType, DataCheck, ParityPresent;
            public int MinChannel, MaxChannel, MaxMatrixChannel, MatrixEncoding, PrevMatrixEncoding, NoiseShift, ParamFlags, Matrices, BlockSize, BlockPos, Length;
            public uint CodedChannels, NoiseSeed, LosslessCheck = uint.MaxValue;
            public ulong Mask;
            public readonly int[] ChAssign = new int[MaxChannels], MatrixOutCh = new int[MaxMatrices], MatrixNoiseShift = new int[MaxMatrices], QuantStep = new int[MaxChannels],
                OutputShift = new int[MaxChannels], MatrixCoeff = new int[MaxMatrices * MaxChannels];
            public readonly bool[] LsbBypass = new bool[MaxMatrices];
            public readonly Channel[] Channels = [new(), new(), new(), new(), new(), new(), new(), new()];
        }

        private static ReadOnlySpan<byte> ThdChannelOrder => [0, 1, 2, 3, 9, 10, 12, 14, 6, 7, 4, 5, 8, 11, 33, 34, 31, 32, 13, 35];
        private static ReadOnlySpan<sbyte> NoiseTable =>
        [
            30, 51, 22, 54, 3, 7, -4, 38, 14, 55, 46, 81, 22, 58, -3, 2, 52, 31, -7, 51, 15, 44, 74, 30, 85, -17, 10, 33, 18, 80, 28, 62,
            10, 32, 23, 69, 72, 26, 35, 17, 73, 60, 8, 56, 2, 6, -2, -5, 51, 4, 11, 50, 66, 76, 21, 44, 33, 47, 1, 26, 64, 48, 57, 40,
            38, 16, -10, -28, 92, 22, -18, 29, -10, 5, -13, 49, 19, 24, 70, 34, 61, 48, 30, 14, -6, 25, 58, 33, 42, 60, 67, 17, 54, 17, 22, 30,
            67, 44, -9, 50, -11, 43, 40, 32, 59, 82, 13, 49, -14, 55, 60, 36, 48, 49, 31, 47, 15, 12, 4, 65, 1, 23, 29, 39, 45, -2, 84, 69,
            0, 72, 37, 57, 27, 41, -15, -16, 35, 31, 14, 61, 24, 0, 27, 24, 16, 41, 55, 34, 53, 9, 56, 12, 25, 29, 53, 5, 20, -20, -8, 20,
            13, 28, -3, 78, 38, 16, 11, 62, 46, 29, 21, 24, 46, 65, 43, -23, 89, 18, 74, 21, 38, -12, 19, 12, -19, 8, 15, 33, 4, 57, 9, -8,
            36, 35, 26, 28, 7, 83, 63, 79, 75, 11, 3, 87, 37, 47, 34, 40, 39, 19, 20, 42, 27, 34, 39, 77, 13, 42, 59, 64, 45, -1, 32, 37,
            45, -5, 53, -6, 7, 36, 50, 23, 6, 32, 9, -21, 18, 71, 27, 52, -25, 31, 35, 42, -1, 68, 63, 52, 26, 43, 66, 37, 41, 25, 40, 70,
        ];

        private static readonly Vlc[] s_vlc = [.. Enumerable.Range(0, 3).Select(static t =>
        {
            var len = new byte[18];
            var code = new uint[18];
            for (int i = 0; i < 18; i++) (code[i], len[i]) = (HuffmanTables[(t * 18 + i) * 2], HuffmanTables[(t * 18 + i) * 2 + 1]);
            return Vlc.Create(9, len, code);
        })];

        private readonly bool _mlp;
        private readonly ulong _downmix;
        private bool _paramsValid, _reorder;
        private int _substreams, _substreamInfo, _maxDecoded, _unitSize, _unitSizePow2, _matrixChanged;
        private readonly Substream[] _sub = [new(), new(), new(), new()];
        private readonly int[] _filterChanged = new int[2 * MaxChannels];
        private readonly sbyte[] _noise = new sbyte[MaxBlockSizePow2];
        private readonly byte[] _bypassed = new byte[MaxBlockSize * MaxChannels];
        private readonly int[] _samples = new int[MaxBlockSize * MaxChannels], _packed = new int[MaxBlockSize * MaxChannels], _filterBuffer = new int[2 * (MaxBlockSize + MaxFirOrder)];

        public MlpDecoder(CodecParameters par, CodecOptions options) : base(par, options)
        {
            _mlp = par.CodecId == CodecId.Mlp;
            if (options.TryGetValue("downmix", out var s))
            {
                if (!ChannelLayout.TryParse(s, out var l)) throw SharpFFException.InvalidArgument($"Unable to parse \"downmix\" option value \"{s}\"");
                if (l.Mask is 3 or 0x60000000 or 0x607 or 0x60f) _downmix = l.Mask; else Log.Warn("Invalid downmix layout");
            }
        }

        private static SharpFFException Bad(string what) => SharpFFException.InvalidData("MLP: invalid " + what);

        private bool ReadMajorSync(ReadOnlySpan<byte> d, out int headerSize)
        {
            headerSize = 0;
            if (!MlpHeader.TryParse(d, out var h)) return false;
            if (h.Bits1 == 0 || h.Bits2 > h.Bits1 || (h.SampleRate2 != 0 && h.SampleRate2 != h.SampleRate1) || h.SampleRate1 is 0 or > 192000 ||
                h.AccessUnitSize > MaxBlockSize || h.Substreams == 0 || h.Substreams > (_mlp ? 2 : MaxSubstreams)) return false;
            headerSize = h.Size;
            (_unitSize, _unitSizePow2, _substreams, _substreamInfo) = (h.AccessUnitSize, h.AccessUnitSizePow2, h.Substreams, h.SubstreamInfo);
            if (!_mlp && _substreams == 4 && _substreamInfo >> 7 == 1) Par.Profile = 30; // AV_PROFILE_TRUEHD_ATMOS
            _maxDecoded = Math.Min(_substreams - 1, 2);
            (Par.SampleRate, Par.FrameSize, Par.BitsPerRawSample, Par.SampleFormat) = (h.SampleRate1, h.AccessUnitSize, h.Bits1, h.Bits1 > 16 ? SampleFormat.S32 : SampleFormat.S16);
            _paramsValid = true;
            foreach (var s in _sub) s.RestartSeen = false;
            if (_mlp)
            {
                if (h.StreamType != SyncMlp) return false;
                if (h.Substreams > 1) _sub[0].Mask = Stereo;
                _sub[h.Substreams > 1 ? 1 : 0].Mask = h.LayoutMlp;
            }
            else
            {
                if (h.StreamType != SyncTrueHd) return false;
                _sub[1].Mask = h.Layout1;
                if ((h.Channels1 == 2 && h.Channels2 == 2) || h.Substreams > 1) _sub[0].Mask = Stereo;
                if (h.Substreams == 1 && h.Channels1 == 1 && h.Channels2 == 1) _sub[0].Mask = Fc;
                if (h.Substreams > 2) _sub[2].Mask = h.Layout2 != 0 ? h.Layout2 : h.Layout1;
                if (h.Substreams == 2 && (_downmix == 0 || BitOperations.PopCount(_downmix) > 2)) _sub[1].Mask = h.Layout2;
            }
            _reorder = h.ChannelArrangement is >= 18 and <= 20;
            foreach (var s in _sub) s.MatrixEncoding = 0;
            if (!_mlp)
            {
                if (h.Substreams > 2 && (h.Layout2 & (Sl | Sr)) == (Sl | Sr) && h.Modifier2 == 2) _sub[2].MatrixEncoding = 5; // AV_MATRIX_ENCODING_DOLBYEX
                if (h.Substreams > 1 && (h.Layout1 & (Sl | Sr)) == (Sl | Sr) && h.Modifier1 == 2) _sub[1].MatrixEncoding = 5;
                _sub[0].MatrixEncoding = h.Modifier0 switch { 1 => 1, 2 => 6, _ => 0 };
            }
            return true;
        }

        // The checked reader of C stops 8 bits after the end of the substream and gives the bits found there again and again.
        // A damaged block decoded that way still changes parameters and filter states.
        private int _lastPosition;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint Read(ref BitReader gb, int n)
        {
            uint r = gb.Read(n);
            if (gb.Position > _lastPosition) gb.Seek(_lastPosition);
            return r;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ReadSigned(ref BitReader gb, int n)
        {
            int r = gb.ReadSigned(n);
            if (gb.Position > _lastPosition) gb.Seek(_lastPosition);
            return r;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool ReadBit(ref BitReader gb)
        {
            bool r = gb.ReadBit();
            if (gb.Position > _lastPosition) gb.Seek(_lastPosition);
            return r;
        }

        private void Skip(ref BitReader gb, int n) => gb.Seek(Math.Min(gb.Position + n, _lastPosition));

        private bool ReadRestartHeader(ref BitReader gb, ReadOnlySpan<byte> buf, int substr)
        {
            var s = _sub[substr];
            int start = gb.Position;
            if (Read(ref gb, 13) != 0x31ea >> 1) return false;
            bool noise = ReadBit(ref gb);
            if (_mlp && noise) return false;
            Skip(ref gb, 16);
            int min = (int)Read(ref gb, 4), max = (int)Read(ref gb, 4), matrix = (int)Read(ref gb, 4);
            if (matrix > (_mlp ? 5 : 7) || (matrix > 5 && !noise) || max + 1 > MaxChannels || max + 1 < min) return false;
            (s.MinChannel, s.MaxChannel, s.MaxMatrixChannel, s.NoiseType) = (min, max, matrix, noise);
            s.CodedChannels = ((1u << (max - min + 1)) - 1) << min;
            if (_downmix != 0 && (_downmix & s.Mask) == _downmix && _maxDecoded > substr) _maxDecoded = substr;
            s.NoiseShift = (int)Read(ref gb, 4);
            s.NoiseSeed = Read(ref gb, 23);
            Skip(ref gb, 19);
            s.DataCheck = ReadBit(ref gb);
            byte check = (byte)Read(ref gb, 8);
            if (substr == _maxDecoded && s.LosslessCheck != uint.MaxValue && Xor32To8(s.LosslessCheck) != check) Log.Warn("MLP: lossless check failed");
            Skip(ref gb, 16);
            Array.Clear(s.ChAssign);
            for (int ch = 0; ch <= matrix; ch++)
            {
                int a = (int)Read(ref gb, 6);
                if (!_mlp)
                {   // thd_channel_layout_extract_channel, then its position in the native order
                    int bit = -1, index = a;
                    if (BitOperations.PopCount(s.Mask) > a)
                        foreach (byte c in ThdChannelOrder)
                            if ((s.Mask >> c & 1) != 0 && index-- == 0)
                            {
                                bit = c;
                                break;
                            }
                    a = bit < 0 ? -1 : BitOperations.PopCount(s.Mask & ((1UL << bit) - 1));
                }
                if ((uint)a > (uint)matrix) return false;
                s.ChAssign[a] = ch;
            }
            if (RestartChecksum(buf, gb.Position - start) != Read(ref gb, 8)) Log.Error("MLP: restart header checksum error");
            (s.ParamFlags, s.Matrices, s.BlockSize, s.LosslessCheck) = (0xff, 0, 8, 0);
            Array.Clear(s.OutputShift);
            Array.Clear(s.QuantStep);
            for (int ch = min; ch <= max; ch++)
            {
                ref var c = ref s.Channels[ch];
                (c.Fir.Order, c.Iir.Order, c.Fir.Shift, c.Iir.Shift) = (0, 0, 0, 0);
                (c.HuffOffset, c.SignHuffOffset, c.Codebook, c.HuffLsbs) = (0, -(1 << 23), 0, 24);
            }
            if (substr != _maxDecoded) return true;
            if (Par.ChannelLayout.Mask != s.Mask) Par.ChannelLayout = ChannelLayout.FromMask(s.Mask);
            if (_mlp && _reorder)
            {
                var a = s.ChAssign;
                if (s.Mask is (Quad | Lfe) or L50Back) (a[2], a[3], a[4]) = (a[4], a[2], a[3]);
                else if (s.Mask == L51Back) (a[2], a[3], a[4], a[5]) = (a[4], a[5], a[2], a[3]);
            }
            return true;
        }

        private bool ReadFilter(ref BitReader gb, ref Filter f, int channel, int type)
        {
            if (_filterChanged[channel * 2 + type]++ > 1) return false;
            int order = (int)Read(ref gb, 4);
            if (order > (type == 1 ? MaxIirOrder : MaxFirOrder)) return false;
            f.Order = order;
            if (order == 0) return true;
            f.Shift = (int)Read(ref gb, 4);
            int bits = (int)Read(ref gb, 5), shift = (int)Read(ref gb, 3);
            if (bits is < 1 or > 16 || bits + shift > 16) return false;
            for (int i = 0; i < order; i++) f.Coeff[i] = ReadSigned(ref gb, bits) << shift;
            if (!ReadBit(ref gb)) return true;
            if (type == 0) return false;
            bits = (int)Read(ref gb, 4);
            shift = (int)Read(ref gb, 4);
            for (int i = 0; i < order; i++) f.State[i] = bits != 0 ? ReadSigned(ref gb, bits) << shift : 0;
            return true;
        }

        private bool ReadMatrices(ref BitReader gb, Substream s)
        {
            if (_matrixChanged++ > 1) return false;
            s.Matrices = (int)Read(ref gb, 4);
            bool ok = s.Matrices <= (_mlp ? 6 : 8);
            Array.Clear(s.MatrixCoeff);
            for (int m = 0; ok && m < s.Matrices; m++)
            {
                s.MatrixOutCh[m] = (int)Read(ref gb, 4);
                int frac = (int)Read(ref gb, 4);
                s.LsbBypass[m] = ReadBit(ref gb);
                if (s.MatrixOutCh[m] > s.MaxMatrixChannel || frac > 14)
                {
                    ok = false;
                    break;
                }
                int max = s.MaxMatrixChannel + (s.NoiseType ? 0 : 2);
                for (int ch = 0; ch <= max; ch++) s.MatrixCoeff[m * MaxChannels + ch] = ReadBit(ref gb) ? ReadSigned(ref gb, frac + 2) << (14 - frac) : 0;
                s.MatrixNoiseShift[m] = s.NoiseType ? (int)Read(ref gb, 4) : 0;
            }
            if (ok) return true;
            s.Matrices = 0;
            Array.Clear(s.MatrixOutCh);
            return false;
        }

        private bool ReadChannel(ref BitReader gb, Substream s, int ch)
        {
            ref var c = ref s.Channels[ch];
            if ((s.ParamFlags & ParamFir) != 0 && ReadBit(ref gb) && !ReadFilter(ref gb, ref c.Fir, ch, 0)) return false;
            if ((s.ParamFlags & ParamIir) != 0 && ReadBit(ref gb) && !ReadFilter(ref gb, ref c.Iir, ch, 1)) return false;
            if (c.Fir.Order + c.Iir.Order > 8 || (c.Fir.Order != 0 && c.Iir.Order != 0 && c.Fir.Shift != c.Iir.Shift)) return false;
            if (c.Fir.Order == 0 && c.Iir.Order != 0) c.Fir.Shift = c.Iir.Shift;
            if ((s.ParamFlags & ParamHuffOffset) != 0 && ReadBit(ref gb)) c.HuffOffset = ReadSigned(ref gb, 15);
            c.Codebook = (int)Read(ref gb, 2);
            c.HuffLsbs = (int)Read(ref gb, 5);
            if (c.Codebook == 0 || c.HuffLsbs <= 24) return true;
            c.HuffLsbs = 0;
            return false;
        }

        private bool ReadParams(ref BitReader gb, Substream s)
        {
            int recompute = 0;
            if ((s.ParamFlags & ParamPresence) != 0 && ReadBit(ref gb)) s.ParamFlags = (int)Read(ref gb, 8);
            if ((s.ParamFlags & ParamBlockSize) != 0 && ReadBit(ref gb))
            {
                s.BlockSize = (int)Read(ref gb, 9);
                if (s.BlockSize < 8 || s.BlockSize > _unitSize)
                {
                    s.BlockSize = 0;
                    return false;
                }
            }
            if ((s.ParamFlags & ParamMatrix) != 0 && ReadBit(ref gb) && !ReadMatrices(ref gb, s)) return false;
            if ((s.ParamFlags & ParamOutShift) != 0 && ReadBit(ref gb))
                for (int ch = 0; ch <= s.MaxMatrixChannel; ch++) s.OutputShift[ch] = Math.Max(ReadSigned(ref gb, 4), 0);
            if ((s.ParamFlags & ParamQuantStep) != 0 && ReadBit(ref gb))
                for (int ch = 0; ch <= s.MaxChannel; ch++)
                {
                    s.QuantStep[ch] = (int)Read(ref gb, 4);
                    recompute |= 1 << ch;
                }
            bool ok = true;
            for (int ch = s.MinChannel; ok && ch <= s.MaxChannel; ch++)
                if (ReadBit(ref gb))
                {
                    recompute |= 1 << ch;
                    ok = ReadChannel(ref gb, s, ch);
                }
            for (int ch = 0; ch <= s.MaxChannel; ch++)
            {
                if ((recompute & 1 << ch) == 0) continue;
                ref var c = ref s.Channels[ch];
                if (c.Codebook > 0 && c.HuffLsbs < s.QuantStep[ch])
                {
                    ok = false;
                    s.QuantStep[ch] = 0;
                }
                // calculate_sign_huff
                int lsb = c.HuffLsbs - s.QuantStep[ch], shift = lsb + (c.Codebook != 0 ? 2 - c.Codebook : -1);
                c.SignHuffOffset = c.HuffOffset - (c.Codebook > 0 ? 7 << lsb : 0) - (shift >= 0 ? 1 << shift : 0);
            }
            return ok;
        }

        private void ReadBlock(ref BitReader gb, Substream s)
        {
            if (s.DataCheck) gb.Skip(16);
            if (s.BlockPos + s.BlockSize > _unitSize) throw Bad("block (too many samples in frame)");
            _bypassed.AsSpan(s.BlockPos * MaxChannels, s.BlockSize * MaxChannels).Clear();
            ReadSamples(ref gb, s);
            for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++) FilterChannel(s, ch);
            s.BlockPos += s.BlockSize;
            if (s.DataCheck) gb.Skip(8);
        }

        /// <summary>read_huff_channels for a block that goes on after the end of the substream.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReadSamplesPastEnd(ref BitReader gb, Substream s)
        {
            for (int n = 0; n < s.BlockSize; n++)
            {
                int row = (s.BlockPos + n) * MaxChannels;
                for (int m = 0; m < s.Matrices; m++) if (s.LsbBypass[m]) _bypassed[row + m] = (byte)Read(ref gb, 1);
                for (int ch = s.MinChannel; ch <= s.MaxChannel; ch++)
                {
                    ref var c = ref s.Channels[ch];
                    int r = 0, l = c.HuffLsbs - s.QuantStep[ch];
                    if (c.Codebook > 0)
                    {
                        if ((r = gb.ReadVlc(s_vlc[c.Codebook - 1])) < 0) throw Bad("Huffman code");
                        if (gb.Position > _lastPosition) gb.Seek(_lastPosition);
                    }
                    if (l > 0) r = (r << l) + (int)Read(ref gb, l);
                    _samples[row + ch] = (r + c.SignHuffOffset) << s.QuantStep[ch];
                }
            }
        }

        /// <summary>read_huff_channels for all samples of a block.</summary>
        private void ReadSamples(ref BitReader gbIn, Substream s)
        {
            var gb = gbIn;
            int count = s.MaxChannel - s.MinChannel + 1, bypass = 0;
            Span<int> book = stackalloc int[MaxChannels], lsbs = stackalloc int[MaxChannels], offset = stackalloc int[MaxChannels], step = stackalloc int[MaxChannels];
            for (int i = 0; i < count; i++)
            {
                ref var c = ref s.Channels[s.MinChannel + i];
                step[i] = s.QuantStep[s.MinChannel + i];
                (book[i], lsbs[i], offset[i]) = (c.Codebook, Math.Max(c.HuffLsbs - step[i], 0), c.SignHuffOffset);
            }
            for (int m = 0; m < s.Matrices; m++) if (s.LsbBypass[m]) bypass |= 1 << m;
            Vlc v0 = s_vlc[0], v1 = s_vlc[1], v2 = s_vlc[2];
            for (int n = 0; n < s.BlockSize; n++)
            {
                int row = (s.BlockPos + n) * MaxChannels;
                for (int b = bypass; b != 0; b &= b - 1) _bypassed[row + BitOperations.TrailingZeroCount(b)] = (byte)gb.ReadBit1();
                var d = _samples.AsSpan(row + s.MinChannel, count);
                for (int i = 0; i < d.Length; i++)
                {
                    int r = 0;
                    if (book[i] > 0 && (r = gb.ReadVlc(book[i] == 1 ? v0 : book[i] == 2 ? v1 : v2)) < 0)
                    {
                        if (gb.Position > _lastPosition) ReadSamplesPastEnd(ref gbIn, s);
                        throw Bad("Huffman code");
                    }
                    int l = lsbs[i];
                    if (l > 0) r = (r << l) + (int)gb.Read(l);
                    d[i] = (r + offset[i]) << step[i];
                }
            }
            if (gb.Position > _lastPosition) ReadSamplesPastEnd(ref gbIn, s);
            else gbIn = gb;
        }

        private void FilterChannel(Substream s, int channel)
        {
            ref var c = ref s.Channels[channel];
            int n = s.BlockSize, fo = c.Fir.Order, io = c.Iir.Order, shift = c.Fir.Shift, mask = -1 << s.QuantStep[channel];
            if (n == 0) return;
            Span<int> fir = _filterBuffer.AsSpan(0, n + MaxFirOrder), iir = _filterBuffer.AsSpan(MaxBlockSize + MaxFirOrder, n + MaxFirOrder);
            // Unlike C the buffers grow upwards (oldest sample first), so the coefficients are reversed
            for (int i = 0; i < MaxFirOrder; i++) (fir[i], iir[i]) = (c.Fir.State[7 - i], c.Iir.State[7 - i]);
            var data = _samples.AsSpan(s.BlockPos * MaxChannels + channel, (n - 1) * MaxChannels + 1);
            if (fo + io == 0)
            {
                for (int i = 0; i < n; i++)
                {
                    int r = data[i * MaxChannels] & mask;
                    data[i * MaxChannels] = r;
                    (fir[8 + i], iir[8 + i]) = (r, r);
                }
            }
            else
            {
                Span<long> f = stackalloc long[8], g = stackalloc long[8];
                f.Clear();
                g.Clear();
                for (int i = 0; i < fo; i++) f[i] = c.Fir.Coeff[i];
                for (int i = 0; i < io; i++) g[i] = c.Iir.Coeff[i];
                long f0 = f[0], f1 = f[1], f2 = f[2], f3 = f[3], f4 = f[4], f5 = f[5], f6 = f[6], f7 = f[7], g0 = g[0], g1 = g[1], g2 = g[2], g3 = g[3];
                for (int i = 0; i < n; i++)
                {
                    var a = fir.Slice(i, 9);
                    var b = iir.Slice(i, 9);
                    long acc = a[7] * f0 + a[6] * f1 + a[5] * f2 + a[4] * f3;
                    if (fo > 4) acc += a[3] * f4 + a[2] * f5 + a[1] * f6 + a[0] * f7;
                    if (io > 0) acc += b[7] * g0 + b[6] * g1 + b[5] * g2 + b[4] * g3;
                    acc >>= shift;
                    int r = (int)(acc + data[i * MaxChannels]) & mask;
                    a[8] = r;
                    b[8] = (int)(r - acc);
                    data[i * MaxChannels] = r;
                }
            }
            for (int i = 0; i < MaxFirOrder; i++) (c.Fir.State[i], c.Iir.State[i]) = (fir[n + 7 - i], iir[n + 7 - i]);
        }

        private void GenerateNoise(Substream s)
        {
            uint seed = s.NoiseSeed;
            if (!s.NoiseType)
            {
                for (int i = 0, at = s.MaxMatrixChannel + 1; i < s.BlockPos; i++, at += MaxChannels)
                {
                    uint shr7 = (ushort)(seed >> 7);
                    _samples[at] = (sbyte)(seed >> 15) << s.NoiseShift;
                    _samples[at + 1] = (sbyte)shr7 << s.NoiseShift;
                    seed = seed << 16 ^ shr7 ^ shr7 << 5;
                }
            }
            else
                for (int i = 0; i < _unitSizePow2; i++)
                {
                    uint shr15 = (byte)(seed >> 15);
                    _noise[i] = NoiseTable[(int)shr15];
                    seed = seed << 8 ^ shr15 ^ shr15 << 5;
                }
            s.NoiseSeed = seed;
        }

        /// <summary>ff_mlp_rematrix_channel.</summary>
        private void Rematrix(Substream s, int m)
        {
            int dest = s.MatrixOutCh[m], index = s.Matrices - m, step = 2 * index + 1, noiseShift = s.MatrixNoiseShift[m], mask = -1 << s.QuantStep[dest];
            ReadOnlySpan<int> coeff = s.MatrixCoeff.AsSpan(m * MaxChannels, MaxChannels);
            var c = Vector256.Create(coeff);
            var ch = (c.AsUInt64() >>> 32).AsInt32();
            var data = _samples.AsSpan(0, s.BlockPos * MaxChannels);
            var lsb = _bypassed.AsSpan(0, data.Length);
            for (int i = 0; i < data.Length; i += MaxChannels)
            {
                var row = data.Slice(i, MaxChannels);
                long acc = 0;
                if (Avx2.IsSupported)
                {
                    var v = Vector256.Create((ReadOnlySpan<int>)row);
                    acc = Vector256.Sum(Avx2.Multiply(v, c) + Avx2.Multiply((v.AsUInt64() >>> 32).AsInt32(), ch));
                }
                else
                    for (int k = 0; k < row.Length; k++) acc += (long)row[k] * coeff[k];
                if (noiseShift != 0)
                {
                    index &= _unitSizePow2 - 1;
                    acc += _noise[index] << (noiseShift + 7);
                    index += step;
                }
                row[dest] = ((int)(acc >> 14) & mask) + lsb[i + m];
            }
        }

        private Frame OutputFrame(Substream s)
        {
            int channels = s.MaxMatrixChannel + 1, n = s.BlockPos;
            if (Par.ChannelLayout.Channels != channels) throw Bad("channel count");
            if (n == 0) throw Bad("frame (no samples)");
            GenerateNoise(s);
            for (int m = 0; m < s.Matrices; m++) Rematrix(s, m);
            bool s32 = Par.SampleFormat == SampleFormat.S32;
            var f = NewFrame();
            f.AllocAudio(Par.SampleFormat, Par.ChannelLayout, n, Par.SampleRate);
            var o = _packed.AsSpan(0, n * channels);
            uint check = s.LosslessCheck;
            for (int c = 0; c < channels; c++)
            {
                int mat = s.ChAssign[c], shift = s.OutputShift[mat];
                for (int i = 0, at = mat, d = c; i < n; i++, at += MaxChannels, d += channels)
                {
                    int v = _samples[at] << shift;
                    check ^= (uint)(v & 0xffffff) << mat;
                    o[d] = s32 ? v << 8 : v >> 8;
                }
            }
            s.LosslessCheck = check;
            var bytes = f.AudioData(0);
            if (s32) Bytes.Write(o, bytes);
            else
                for (int i = 0; i < o.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes[(2 * i)..], (short)o[i]);
            if (s.MatrixEncoding != s.PrevMatrixEncoding)
            {
                (f.SideData ??= new(1)).Add(new(3, [(byte)s.MatrixEncoding, 0, 0, 0]));
                s.PrevMatrixEncoding = s.MatrixEncoding;
            }
            return f;
        }

        protected override void Decode(Packet packet)
        {
            for (int pos = 0; pos < packet.Size;)
            {
                pos += DecodeUnit(packet.PaddedData[pos..], packet.Size - pos, packet, out var f);
                if (f is null) continue;
                if (pos == 0 || f.SampleRate == 0) throw Bad("access unit");
                MoreInPacket = pos < packet.Size;
                SetTiming(f, packet);
                if (_unitOffset++ > 0) (f.Pts, f.PktDts) = (FFConst.NoPts, FFConst.NoPts);
                Output(f);
            }
            _unitOffset = 0;
        }

        private int _unitOffset;

        /// <summary>read_access_unit; returns the bytes consumed.</summary>
        private int DecodeUnit(ReadOnlySpan<byte> data, int size, Packet packet, out Frame? frame)
        {
            frame = null;
            if (size < 4) throw Bad("access unit size");
            int length = (BinaryPrimitives.ReadUInt16BigEndian(data) & 0xfff) * 2;
            if (length < 4 || length > size) throw Bad("access unit length");
            int header = 4, substreamHeader = 0;
            bool major = false;
            if (length >= 8 && BinaryPrimitives.ReadUInt32BigEndian(data[4..]) >> 1 == 0xf8726fba >> 1)
            {
                if (!ReadMajorSync(data[4..length], out int n)) throw Invalidate("major sync");
                major = true;
                header += n;
            }
            if (!_paramsValid) return length;
            int start = 0;
            var gb = new BitReader(data[header..], length - header);
            for (int i = 0; i < _substreams; i++)
            {
                bool extra = gb.ReadBit(), nonRestart = gb.ReadBit(), check = gb.ReadBit();
                gb.Skip(1);
                int end = (int)gb.Read(12) * 2;
                substreamHeader += 2;
                if (extra)
                {
                    if (_mlp) throw Invalidate("substream header");
                    gb.Skip(16);
                    substreamHeader += 2;
                }
                if (length < header + substreamHeader || nonRestart == major) throw Invalidate("substream header");
                end = Math.Min(end, length - header - substreamHeader);
                if (end < start) throw Invalidate("substream end");
                if (i > _maxDecoded) continue;
                (_sub[i].ParityPresent, _sub[i].Length) = (check, end - start);
                start = end;
            }
            int parity = Parity(data[..4]) ^ Parity(data.Slice(header, substreamHeader));
            if (((parity >> 4 ^ parity) & 15) != 15) throw Invalidate("parity");
            var buf = data[(header + substreamHeader)..];
            for (int i = 0; i <= _maxDecoded; i++)
            {
                DecodeSubstream(buf, i, packet);
                buf = buf[_sub[i].Length..];
            }
            frame = OutputFrame(_sub[_maxDecoded]);
            frame.IsKey = major;
            for (int i = 0; i <= _maxDecoded; i++)
            {
                var s = _sub[i];
                if (!s.EndOfStream) continue;
                (s.LosslessCheck, s.EndOfStream, _paramsValid) = (uint.MaxValue, false, false);
            }
            return length;
        }

        private SharpFFException Invalidate(string what)
        {
            _paramsValid = false;
            return Bad(what);
        }

        private void DecodeSubstream(ReadOnlySpan<byte> buf, int index, Packet packet)
        {
            var s = _sub[index];
            var gb = new BitReader(buf, s.Length);
            int bits = s.Length * 8;
            _lastPosition = bits + 8;
            _matrixChanged = 0;
            Array.Clear(_filterChanged);
            s.BlockPos = 0;
            do
            {
                if (gb.ReadBit())
                {
                    if (gb.ReadBit())
                    {
                        if (!ReadRestartHeader(ref gb, buf, index)) return;
                        s.RestartSeen = true;
                    }
                    if (!s.RestartSeen || !ReadParams(ref gb, s)) return;
                }
                if (!s.RestartSeen) return;
                int channels = Par.ChannelLayout.Channels, info8 = _substreamInfo >> 4 & 7;
                if (((channels == 6 && (_substreamInfo >> 2 & 3) != 3) || (channels == 8 && info8 is not (7 or 6 or 3))) &&
                    index > 0 && index < _maxDecoded && s.MinChannel <= _sub[index - 1].MaxChannel) return;
                if (index != _maxDecoded && (s.CodedChannels & _sub[_maxDecoded].CodedChannels) != 0) return;
                ReadBlock(ref gb, s);
                if (gb.Position >= bits) throw Bad("substream length");
            } while (!gb.ReadBit());

            gb.Skip(-gb.Position & 15);
            if (bits - gb.Position >= 32)
            {
                if (gb.Read(16) != 0xD234) throw Bad("end of stream marker");
                int shorten = (int)gb.Read(16);
                if (!_mlp && (shorten & 0x2000) != 0)
                {
                    int padding = Math.Min(shorten & 0x1FFF, s.BlockPos);
                    if (packet.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } sd)
                    {
                        uint end = BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(4));
                        if (end <= s.BlockPos) padding -= Math.Min(padding, (int)end);
                    }
                    s.BlockPos -= padding;
                }
                else if (_mlp && shorten != 0xD234) throw Bad("end of stream marker");
                s.EndOfStream = true;
            }
            if (s.ParityPresent)
            {
                if (bits - gb.Position != 16) throw Bad("substream length");
                var d = buf[..(s.Length - 2)];
                if ((gb.Read(8) ^ Parity(d)) != 0xa9) Log.Error("MLP: substream parity check failed");
                if (gb.Read(8) != Checksum8(d)) Log.Error("MLP: substream checksum failed");
            }
            if (gb.Position != bits) throw Bad("substream length");
        }

        protected override void ResetState()
        {
            _paramsValid = false;
            for (int i = 0; i <= _maxDecoded; i++) (_sub[i].LosslessCheck, _sub[i].PrevMatrixEncoding) = (uint.MaxValue, 0);
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterMlp()
        {
            CodecRegistry.Add(new DecoderInfo("mlp", CodecId.Mlp, static (p, o) => new MlpDecoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("truehd", CodecId.Truehd, static (p, o) => new MlpDecoder(p, o)));
            CodecRegistry.Add(new EncoderInfo("mlp", CodecId.Mlp, static (p, t, o) => new MlpEncoder(p, t, o, true),
                SampleFormats: MlpEncoder.Formats, SampleRates: MlpEncoder.Rates, ChannelLayouts: MlpEncoder.MlpLayouts));
            CodecRegistry.Add(new EncoderInfo("truehd", CodecId.Truehd, static (p, t, o) => new MlpEncoder(p, t, o, false),
                SampleFormats: MlpEncoder.Formats, SampleRates: MlpEncoder.Rates, ChannelLayouts: MlpEncoder.ThdLayouts));
        }

        static partial void ParseMlp()
        {
            ParserRegistry.Add(CodecId.Mlp, static () => new MlpParser());
            ParserRegistry.Add(CodecId.Truehd, static () => new MlpParser());
        }
    }
}
