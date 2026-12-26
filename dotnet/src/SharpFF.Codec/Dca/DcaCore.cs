// Port of the bitstream part of libavcodec/dca_core.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

/// <summary>DCACoreDecoder: core substream with the XCH, XXCH, X96 and XBR extensions.</summary>
internal sealed partial class DcaCore
{
    private const int MaxChannels = 7, Subbands = 32, Subbands96 = 64, SubbandSamples = 8, AdpcmCoeffs = 4, LfeHistory = 8, AbitsMax = 26, CodeBooks = 10;
    private enum Header { Core, Xch, Xxch }

    /// <summary>One bank of per band sample lines (each with 4 samples of ADPCM history in front).</summary>
    private struct Bank
    {
        public int[] Data;
        public int Bands, Stride;
        /// <summary>Largest supported number of PCM blocks.</summary>
        public int Blocks;
        /// <summary>Position of the first sample of a band.</summary>
        public readonly int At(int ch, int band) => (ch * Bands + band) * Stride + AdpcmCoeffs;

        public void Alloc(int bands, int blocks, bool keepHistory)
        {
            if (Data is null || blocks > Blocks)
            {
                (Bands, Blocks, Stride) = (bands, blocks, blocks + AdpcmCoeffs);
                Data = new int[MaxChannels * bands * Stride];
            }
            if (!keepHistory) EraseHistory();
        }

        public readonly void EraseHistory()
        {
            if (Data is null) return;
            for (int i = 0; i < MaxChannels * Bands; i++) Data.AsSpan(i * Stride, AdpcmCoeffs).Clear();
        }
    }

    private static ReadOnlySpan<sbyte> ChannelSpeaker =>
    [
        C, -1, -1, -1, -1, L, R, -1, -1, -1, L, R, -1, -1, -1, L, R, -1, -1, -1, L, R, -1, -1, -1,
        C, L, R, -1, -1, L, R, Cs, -1, -1, C, L, R, Cs, -1, L, R, Ls, Rs, -1, C, L, R, Ls, Rs,
    ];
    private static ReadOnlySpan<byte> ModeMask => [1, 6, 6, 6, 6, 7, 6 | 1 << Cs, 7 | 1 << Cs, 6 | 1 << Ls | 1 << Rs, 7 | 1 << Ls | 1 << Rs];
    private static ReadOnlySpan<byte> BlockCodeBits => [7, 10, 12, 13, 15, 17, 19];

    private readonly DcaDecoder _dca;
    private bool _xxchCrc, _x96Crc;
    private DcaCoreHeader _h;
    public int SampleRate, BitRate, FrameSize;
    public int ChMask;
    public int Channels { get; private set; }
    private int _subframes, _audioMode;
    private readonly int[] _nsubbands = new int[MaxChannels], _vqStart = new int[MaxChannels], _jointIndex = new int[MaxChannels], _transSel = new int[MaxChannels],
        _scaleSel = new int[MaxChannels], _allocSel = new int[MaxChannels], _jointScaleSel = new int[MaxChannels];
    private readonly int[,] _quantSel = new int[MaxChannels, CodeBooks], _scaleAdj = new int[MaxChannels, CodeBooks];

    private readonly int[] _nssf = new int[16];
    private readonly bool[] _predMode = new bool[MaxChannels * Subbands96];
    private readonly short[] _predIndex = new short[MaxChannels * Subbands96];
    private readonly byte[] _abits = new byte[MaxChannels * Subbands96];
    private readonly byte[] _transMode = new byte[16 * MaxChannels * Subbands];
    private readonly int[] _scales = new int[MaxChannels * Subbands * 2], _jointScales = new int[MaxChannels * Subbands96];

    private bool _dmixEmbedded;
    private int _dmixType;
    private readonly int[] _dmixCoeff = new int[4 * 6];

    private int _extMask, _xchPos, _xxchPos, _x96Pos;
    private int _xxchMaskBits, _xxchCoreMask, _xxchSpkrMask, _xxchScaleInv;
    private bool _xxchDmixEmbedded;
    private readonly int[] _xxchDmixMask = new int[2], _xxchDmixCoeff = new int[2 * 32];
    private int _x96Rev, _x96Channels, _x96Start, _x96Rand = 1;
    private int _x96HighRes;

    private Bank _sub, _sub96;
    private readonly int[] _lfe = new int[LfeHistory + 64];

    public DcaCore(DcaDecoder dca) => _dca = dca;

    private static int ReadScale(ref BitReader gb, ref int index, int sel)
    {
        var table = sel > 5 ? DcaTables.DcaScaleFactorQuant7 : DcaTables.DcaScaleFactorQuant6;
        if (sel < 5) index += gb.ReadVlc(DcaVlc.ScaleFactor[sel]);
        else index = (int)gb.Read(sel + 1);
        if ((uint)index >= (uint)table.Length) throw Bad("scale factor index");
        return (int)table[index];
    }

    private static int ReadJointScale(ref BitReader gb, int sel)
    {
        int index = 64 + (sel < 5 ? gb.ReadVlc(DcaVlc.ScaleFactor[sel]) : (int)gb.Read(sel + 1));
        if ((uint)index >= (uint)DcaTables.DcaJointScaleFactors.Length) throw Bad("joint scale factor index");
        return (int)DcaTables.DcaJointScaleFactors[index];
    }

    private void ParseCodingHeader(ref BitReader gb, Header header, int xchBase)
    {
        int headerSize = 0, headerPos = gb.Position;
        if (gb.BitsLeft < 0) throw Bad("core header");
        switch (header)
        {
            case Header.Core:
                _subframes = (int)gb.Read(4) + 1;
                Channels = (int)gb.Read(3) + 1;
                if (Channels != DcaTables.DcaChannels[_audioMode]) throw Bad("number of primary audio channels");
                ChMask = ModeMask[_audioMode] | (_h.LfePresent != 0 ? 1 << Lfe1 : 0);
                break;
            case Header.Xch:
                Channels = DcaTables.DcaChannels[_audioMode] + 1;
                ChMask |= 1 << Cs;
                break;
            default:
                headerSize = (int)gb.Read(7) + 1;
                if (_xxchCrc) CheckCrc(_dca, gb, headerPos, headerPos + headerSize * 8, "XXCH channel set header");
                int nch = (int)gb.Read(3) + 1;
                if (nch > 2) throw Unsupported($"{nch} XXCH channels");
                Channels = DcaTables.DcaChannels[_audioMode] + nch;
                _xxchSpkrMask = (int)gb.Read(_xxchMaskBits - Cs) << Cs;
                if (PopCount(_xxchSpkrMask) != nch || (_xxchCoreMask & _xxchSpkrMask) != 0) throw Bad("XXCH speaker layout mask");
                ChMask = _xxchCoreMask | _xxchSpkrMask;
                _xxchDmixEmbedded = false;
                if (gb.ReadBit())
                {
                    _xxchDmixEmbedded = gb.ReadBit();
                    int index = (int)gb.Read(6) * 4 - DmixTableOffset - 3;
                    if ((uint)index >= InvDmixTableSize) throw Bad("XXCH downmix scale index");
                    _xxchScaleInv = (int)DcaTables.DcaInvDmixtable[index];
                    for (int ch = 0; ch < nch; ch++)
                    {
                        int mask = (int)gb.Read(_xxchMaskBits);
                        if ((mask & _xxchCoreMask) != mask) throw Bad("XXCH downmix channel mapping mask");
                        _xxchDmixMask[ch] = mask;
                    }
                    int at = 0;
                    for (int ch = 0; ch < nch; ch++)
                        for (int n = 0; n < _xxchMaskBits; n++)
                        {
                            if ((_xxchDmixMask[ch] & 1 << n) == 0) continue;
                            int code = (int)gb.Read(7), sign = (code >> 6) - 1;
                            code &= 63;
                            if (code != 0)
                            {
                                index = code * 4 - 3;
                                if (index >= DmixTableSize) throw Bad("XXCH downmix coefficient index");
                                _xxchDmixCoeff[at++] = (DcaTables.DcaDmixtable[index] ^ sign) - sign;
                            }
                            else _xxchDmixCoeff[at++] = 0;
                        }
                }
                break;
        }

        for (int ch = xchBase; ch < Channels; ch++)
        {
            _nsubbands[ch] = (int)gb.Read(5) + 2;
            if (_nsubbands[ch] > Subbands) throw Bad("subband activity count");
        }
        for (int ch = xchBase; ch < Channels; ch++) _vqStart[ch] = (int)gb.Read(5) + 1;
        for (int ch = xchBase; ch < Channels; ch++)
        {
            int n = (int)gb.Read(3);
            if (n != 0 && header == Header.Xxch) n += xchBase - 1;
            if (n > Channels) throw Bad("joint intensity coding index");
            _jointIndex[ch] = n;
        }
        for (int ch = xchBase; ch < Channels; ch++) _transSel[ch] = (int)gb.Read(2);
        for (int ch = xchBase; ch < Channels; ch++) if ((_scaleSel[ch] = (int)gb.Read(3)) == 7) throw Bad("scale factor code book");
        for (int ch = xchBase; ch < Channels; ch++) if ((_allocSel[ch] = (int)gb.Read(3)) == 7) throw Bad("bit allocation quantizer select");
        for (int n = 0; n < CodeBooks; n++)
            for (int ch = xchBase; ch < Channels; ch++) _quantSel[ch, n] = (int)gb.Read(DcaTables.DcaQuantIndexSelNbits[n]);
        for (int n = 0; n < CodeBooks; n++)
            for (int ch = xchBase; ch < Channels; ch++)
                if (_quantSel[ch, n] < DcaTables.DcaQuantIndexGroupSize[n]) _scaleAdj[ch, n] = (int)DcaTables.DcaScaleFactorAdj[(int)gb.Read(2)];

        if (header == Header.Xxch) SeekTo(ref gb, headerPos + headerSize * 8, "end of XXCH channel set header");
        else if (_h.CrcPresent) gb.Skip(16);
    }

    private void ParseSubframeHeader(ref BitReader gb, int sf, Header header, int xchBase)
    {
        if (gb.BitsLeft < 0) throw Bad("subframe header");
        if (header == Header.Core)
        {
            _nssf[sf] = (int)gb.Read(2) + 1;
            gb.Skip(3);
        }
        for (int ch = xchBase; ch < Channels; ch++)
            for (int band = 0; band < _nsubbands[ch]; band++) _predMode[ch * Subbands96 + band] = gb.ReadBit();
        for (int ch = xchBase; ch < Channels; ch++)
            for (int band = 0; band < _nsubbands[ch]; band++)
                if (_predMode[ch * Subbands96 + band]) _predIndex[ch * Subbands96 + band] = (short)gb.Read(12);
        for (int ch = xchBase; ch < Channels; ch++)
        {
            int sel = _allocSel[ch];
            for (int band = 0; band < _vqStart[ch]; band++)
            {
                int abits = sel < 5 ? gb.ReadVlc(DcaVlc.BitAllocation[sel]) : (int)gb.Read(sel - 1);
                if ((uint)abits > AbitsMax) throw Bad("bit allocation index");
                _abits[ch * Subbands96 + band] = (byte)abits;
            }
        }
        for (int ch = xchBase; ch < Channels; ch++)
        {
            var mode = _transMode.AsSpan((sf * MaxChannels + ch) * Subbands, Subbands);
            mode.Clear();
            if (_nssf[sf] > 1)
                for (int band = 0; band < _vqStart[ch]; band++)
                    if (_abits[ch * Subbands96 + band] != 0) mode[band] = (byte)gb.ReadVlc(DcaVlc.TransitionMode[_transSel[ch]]);
        }
        for (int ch = xchBase; ch < Channels; ch++)
        {
            int sel = _scaleSel[ch], index = 0, band = 0;
            var scales = _scales.AsSpan(ch * Subbands * 2, Subbands * 2);
            for (; band < _vqStart[ch]; band++)
            {
                if (_abits[ch * Subbands96 + band] != 0)
                {
                    scales[2 * band] = ReadScale(ref gb, ref index, sel);
                    if (_transMode[(sf * MaxChannels + ch) * Subbands + band] != 0) scales[2 * band + 1] = ReadScale(ref gb, ref index, sel);
                }
                else scales[2 * band] = 0;
            }
            for (; band < _nsubbands[ch]; band++) scales[2 * band] = ReadScale(ref gb, ref index, sel);
        }
        ParseJointScales(ref gb, xchBase, Channels);
        if (_h.DrcPresent && header == Header.Core) gb.Skip(8);
        if (_h.CrcPresent) gb.Skip(16);
    }

    private void ParseJointScales(ref BitReader gb, int first, int end)
    {
        for (int ch = first; ch < end; ch++)
            if (_jointIndex[ch] != 0 && (_jointScaleSel[ch] = (int)gb.Read(3)) == 7) throw Bad("joint scale factor code book");
        for (int ch = first; ch < end; ch++)
        {
            int src = _jointIndex[ch] - 1;
            if (src >= 0)
                for (int band = _nsubbands[ch]; band < _nsubbands[src]; band++) _jointScales[ch * Subbands96 + band] = ReadJointScale(ref gb, _jointScaleSel[ch]);
        }
    }

    private static void ReadBlockCodes(ref BitReader gb, scoped Span<int> audio, int abits)
    {
        int bits = BlockCodeBits[abits - 1];
        uint c1 = gb.Read(bits), c2 = gb.Read(bits), levels = DcaTables.DcaQuantLevels[abits];
        int offset = ((int)levels - 1) / 2;
        audio = audio[..8];
        for (int n = 0; n < 4; n++)
        {
            uint d1 = c1 / levels, d2 = c2 / levels;
            audio[n] = (int)(c1 - d1 * levels) - offset;
            audio[n + 4] = (int)(c2 - d2 * levels) - offset;
            (c1, c2) = (d1, d2);
        }
        if ((c1 | c2) != 0) throw Bad("block codes");
    }

    /// <summary>extract_audio; true when Huffman codes were used.</summary>
    private bool ExtractAudio(ref BitReader gb, scoped Span<int> audio, int abits, int ch)
    {
        audio = audio[..8];
        if (abits == 0)
        {
            audio.Clear();
            return false;
        }
        if (abits <= CodeBooks)
        {
            int sel = _quantSel[ch, abits - 1];
            var books = DcaVlc.QuantIndex[abits - 1];
            if (sel < books.Length)
            {
                var vlc = books[sel];
                for (int i = 0; i < 8; i++) audio[i] = gb.ReadVlc(vlc);
                return true;
            }
            if (abits <= 7)
            {
                ReadBlockCodes(ref gb, audio, abits);
                return false;
            }
        }
        for (int i = 0; i < 8; i++) audio[i] = gb.ReadSigned(abits - 3);
        return false;
    }

    private void InverseAdpcm(in Bank bank, int ch, int start, int end, int ofs, int len)
    {
        for (int band = start; band < end; band++)
        {
            if (!_predMode[ch * Subbands96 + band]) continue;
            var c = DcaTables.DcaAdpcmVb.Slice(_predIndex[ch * Subbands96 + band] * 4, 4);
            var p = bank.Data.AsSpan(bank.At(ch, band) + ofs - AdpcmCoeffs, len + AdpcmCoeffs);
            long c0 = c[0], c1 = c[1], c2 = c[2], c3 = c[3];
            for (int j = 4; j < p.Length; j++)
            {
                long pred = p[j - 1] * c0 + p[j - 2] * c1 + p[j - 3] * c2 + p[j - 4] * c3;
                p[j] = DcaDsp.Clip23(p[j] + DcaDsp.Clip23(DcaDsp.Norm(pred, 13)));
            }
        }
    }

    private void DecodeJoint(in Bank bank, int first, int end, int ofs, int len)
    {
        for (int ch = first; ch < end; ch++)
        {
            int src = _jointIndex[ch] - 1;
            if (src < 0) continue;
            for (int band = _nsubbands[ch]; band < _nsubbands[src]; band++)
            {
                int scale = _jointScales[ch * Subbands96 + band];
                var d = bank.Data.AsSpan(bank.At(ch, band) + ofs, len);
                var s = bank.Data.AsSpan(bank.At(src, band) + ofs, len);
                for (int j = 0; j < d.Length; j++) d[j] = DcaDsp.Clip23(DcaDsp.Mul(s[j], scale, 17));
            }
        }
    }

    private int StepSize(int abits) => (int)(BitRate == 3 ? DcaTables.DcaLosslessQuant[abits] : DcaTables.DcaLossyQuant[abits]);

    private void ParseSubframeAudio(ref BitReader gbIn, int sf, Header header, int xchBase, ref int subPos, ref int lfePos)
    {
        Span<int> audio = stackalloc int[16];
        int nsamples = _nssf[sf] * SubbandSamples;
        if (subPos + nsamples > _h.PcmBlocks) throw Bad("subband sample buffer size");
        if (gbIn.BitsLeft < 0) throw Bad("subframe");
        var gb = gbIn;
        Span<int> vq = stackalloc int[Subbands];
        for (int ch = xchBase; ch < Channels; ch++)
        {
            for (int band = _vqStart[ch]; band < _nsubbands[ch]; band++) vq[band] = (int)gb.Read(10);
            for (int band = _vqStart[ch]; band < _nsubbands[ch]; band++)
            {
                var coeff = DcaTables.DcaHighFreqVq.Slice(vq[band] * 32, nsamples);
                int scale = _scales[(ch * Subbands + band) * 2];
                var d = _sub.Data.AsSpan(_sub.At(ch, band) + subPos, nsamples);
                for (int j = 0; j < d.Length; j++) d[j] = DcaDsp.Clip23((coeff[j] * scale + 8) >> 4);
            }
        }
        if (_h.LfePresent != 0 && header == Header.Core)
        {
            int n = 2 * _h.LfePresent * _nssf[sf];
            for (int i = 0; i < n; i++) audio[i] = gb.ReadSigned(8);
            int index = (int)gb.Read(8);
            if (index >= DcaTables.DcaScaleFactorQuant7.Length) throw Bad("LFE scale factor index");
            int scale = DcaDsp.Mul(4697620, (int)DcaTables.DcaScaleFactorQuant7[index], 23);
            for (int i = 0; i < n; i++) _lfe[lfePos++] = DcaDsp.Clip23(audio[i] * scale >> 4);
        }
        int ofs = subPos;
        for (int ssf = 0; ssf < _nssf[sf]; ssf++)
        {
            for (int ch = xchBase; ch < Channels; ch++)
            {
                if (gb.BitsLeft < 0) throw Bad("subframe");
                for (int band = 0; band < _vqStart[ch]; band++)
                {
                    int abits = _abits[ch * Subbands96 + band];
                    bool huffman = ExtractAudio(ref gb, audio, abits, ch);
                    int trans = _transMode[(sf * MaxChannels + ch) * Subbands + band];
                    int scale = _scales[(ch * Subbands + band) * 2 + (trans == 0 || ssf < trans ? 0 : 1)];
                    if (huffman) scale = DcaDsp.Clip23((int)((long)_scaleAdj[ch, abits - 1] * scale >> 22));
                    DcaDsp.Dequantize(_sub.Data.AsSpan(_sub.At(ch, band) + ofs, 8), audio, StepSize(abits), scale, false);
                }
            }
            if ((ssf == _nssf[sf] - 1 || _h.SyncSsf) && gb.Read(16) != 0xffff) throw Bad("DSYNC");
            ofs += SubbandSamples;
        }
        for (int ch = xchBase; ch < Channels; ch++) InverseAdpcm(_sub, ch, 0, _nsubbands[ch], subPos, nsamples);
        DecodeJoint(_sub, xchBase, Channels, subPos, nsamples);
        subPos = ofs;
        gbIn = gb;
    }

    private void ParseFrameData(ref BitReader gb, Header header, int xchBase)
    {
        ParseCodingHeader(ref gb, header, xchBase);
        int subPos = 0, lfePos = LfeHistory;
        for (int sf = 0; sf < _subframes; sf++)
        {
            ParseSubframeHeader(ref gb, sf, header, xchBase);
            ParseSubframeAudio(ref gb, sf, header, xchBase, ref subPos, ref lfePos);
        }
        for (int ch = xchBase; ch < Channels; ch++)
        {
            int n = _nsubbands[ch];
            if (_jointIndex[ch] != 0) n = Math.Max(n, _nsubbands[_jointIndex[ch] - 1]);
            for (int band = 0; band < Subbands; band++) SaveHistory(_sub, ch, band, band < n);
        }
    }

    private void SaveHistory(in Bank bank, int ch, int band, bool active)
    {
        var s = bank.Data.AsSpan(bank.At(ch, band) - AdpcmCoeffs, AdpcmCoeffs + _h.PcmBlocks);
        if (active) s[^AdpcmCoeffs..].CopyTo(s); else s.Clear();
    }

    private void ParseXch(ref BitReader gb)
    {
        if ((ChMask & 1 << Cs) != 0) throw Bad("XCH speaker layout");
        ParseFrameData(ref gb, Header.Xch, Channels);
        SeekTo(ref gb, FrameSize * 8, "end of XCH frame");
    }

    private void ParseXxch(ref BitReader gb)
    {
        int pos = gb.Position;
        if (gb.Read(32) != SyncXxch) throw Bad("XXCH sync word");
        int headerSize = (int)gb.Read(6) + 1;
        CheckCrc(_dca, gb, pos + 32, pos + headerSize * 8, "XXCH frame header");
        _xxchCrc = gb.ReadBit();
        _xxchMaskBits = (int)gb.Read(5) + 1;
        if (_xxchMaskBits <= Cs) throw Bad("number of bits for XXCH speaker mask");
        if (gb.Read(2) != 0) throw Unsupported("XXCH channel sets");
        int frameSize = (int)gb.Read(14) + 1;
        _xxchCoreMask = (int)gb.Read(_xxchMaskBits);
        int mask = ChMask;
        if ((mask & 1 << Ls) != 0 && (_xxchCoreMask & 1 << Lss) != 0) mask = (mask & ~(1 << Ls)) | 1 << Lss;
        if ((mask & 1 << Rs) != 0 && (_xxchCoreMask & 1 << Rss) != 0) mask = (mask & ~(1 << Rs)) | 1 << Rss;
        if (mask != _xxchCoreMask) throw Bad("XXCH core speaker activity mask");
        SeekTo(ref gb, pos + headerSize * 8, "end of XXCH frame header");
        ParseFrameData(ref gb, Header.Xxch, Channels);
        SeekTo(ref gb, pos + headerSize * 8 + frameSize * 8, "end of XXCH channel set");
    }

    private void ParseXbrSubframe(ref BitReader gb, int first, int end, scoped ReadOnlySpan<int> nsubbands, bool transition, int sf, ref int subPos)
    {
        if (subPos + _nssf[sf] * SubbandSamples > _h.PcmBlocks) throw Bad("subband sample buffer size");
        if (gb.BitsLeft < 0) throw Bad("XBR subframe");
        Span<int> bits = stackalloc int[MaxChannels], scaleBits = stackalloc int[MaxChannels];
        Span<int> alloc = stackalloc int[MaxChannels * Subbands], scales = stackalloc int[MaxChannels * Subbands * 2], audio = stackalloc int[8];
        alloc.Clear();
        scales.Clear();
        for (int ch = first; ch < end; ch++) bits[ch] = (int)gb.Read(2) + 2;
        for (int ch = first; ch < end; ch++)
            for (int band = 0; band < nsubbands[ch]; band++)
                if ((alloc[ch * Subbands + band] = (int)gb.Read(bits[ch])) > AbitsMax) throw Bad("XBR bit allocation index");
        for (int ch = first; ch < end; ch++) if ((scaleBits[ch] = (int)gb.Read(3)) == 0) throw Bad("number of bits for XBR scale factor index");
        for (int ch = first; ch < end; ch++)
        {
            var table = _scaleSel[ch] > 5 ? DcaTables.DcaScaleFactorQuant7 : DcaTables.DcaScaleFactorQuant6;
            for (int band = 0; band < nsubbands[ch]; band++)
            {
                if (alloc[ch * Subbands + band] == 0) continue;
                int count = transition && _transMode[(sf * MaxChannels + ch) * Subbands + band] != 0 ? 2 : 1;
                for (int k = 0; k < count; k++)
                {
                    int index = (int)gb.Read(scaleBits[ch]);
                    if (index >= table.Length) throw Bad("XBR scale factor index");
                    scales[(ch * Subbands + band) * 2 + k] = (int)table[index];
                }
            }
        }
        int ofs = subPos;
        for (int ssf = 0; ssf < _nssf[sf]; ssf++)
        {
            for (int ch = first; ch < end; ch++)
            {
                if (gb.BitsLeft < 0) throw Bad("XBR subframe");
                for (int band = 0; band < nsubbands[ch]; band++)
                {
                    int abits = alloc[ch * Subbands + band];
                    if (abits > 7)
                        for (int i = 0; i < 8; i++) audio[i] = gb.ReadSigned(abits - 3);
                    else if (abits > 0) ReadBlockCodes(ref gb, audio, abits);
                    else continue;
                    int trans = transition ? _transMode[(sf * MaxChannels + ch) * Subbands + band] : 0;
                    DcaDsp.Dequantize(_sub.Data.AsSpan(_sub.At(ch, band) + ofs, 8), audio, (int)DcaTables.DcaLosslessQuant[abits],
                        scales[(ch * Subbands + band) * 2 + (trans == 0 || ssf < trans ? 0 : 1)], true);
                }
            }
            if ((ssf == _nssf[sf] - 1 || _h.SyncSsf) && gb.Read(16) != 0xffff) throw Bad("XBR-DSYNC");
            ofs += SubbandSamples;
        }
        subPos = ofs;
    }

    private void ParseXbr(ref BitReader gb)
    {
        int pos = gb.Position;
        if (gb.Read(32) != SyncXbr) throw Bad("XBR sync word");
        int headerSize = (int)gb.Read(6) + 1;
        CheckCrc(_dca, gb, pos + 32, pos + headerSize * 8, "XBR frame header");
        int sets = (int)gb.Read(2) + 1;
        Span<int> sizes = stackalloc int[4], channels = stackalloc int[4], nsubbands = stackalloc int[4 * 8];
        for (int i = 0; i < sets; i++) sizes[i] = (int)gb.Read(14) + 1;
        bool transition = gb.ReadBit();
        for (int i = 0, ch2 = 0; i < sets; i++)
        {
            channels[i] = (int)gb.Read(3) + 1;
            int bandBits = (int)gb.Read(2) + 5;
            for (int ch = 0; ch < channels[i]; ch++, ch2++)
                if ((nsubbands[ch2] = (int)gb.Read(bandBits) + 1) > Subbands) throw Bad("number of active XBR subbands");
        }
        SeekTo(ref gb, pos + headerSize * 8, "end of XBR frame header");
        for (int i = 0, first = 0; i < sets; i++)
        {
            pos = gb.Position;
            if (first + channels[i] <= Channels)
                for (int sf = 0, subPos = 0; sf < _subframes; sf++) ParseXbrSubframe(ref gb, first, first + channels[i], nsubbands, transition, sf, ref subPos);
            first += channels[i];
            SeekTo(ref gb, pos + sizes[i] * 8, "end of XBR channel set");
        }
    }

    private void ParseX96SubframeAudio(ref BitReader gb, int sf, int first, ref int subPos)
    {
        int nsamples = _nssf[sf] * SubbandSamples;
        if (subPos + nsamples > _h.PcmBlocks) throw Bad("X96 subband sample buffer size");
        if (gb.BitsLeft < 0) throw Bad("X96 subframe");
        for (int ch = first; ch < _x96Channels; ch++)
            for (int band = _x96Start; band < _nsubbands[ch]; band++)
            {
                var d = _sub96.Data.AsSpan(_sub96.At(ch, band) + subPos, nsamples);
                int scale = _scales[ch * Subbands * 2 + band];
                switch (_abits[ch * Subbands96 + band])
                {
                    case 0:
                        if (scale <= 1) d.Clear();
                        else for (int n = 0; n < d.Length; n++)
                        {
                            _x96Rand = 1103515245 * _x96Rand + 12345;
                            d[n] = DcaDsp.Mul((_x96Rand & 0x7fffffff) - 0x40000000, scale, 31);
                        }
                        break;
                    case 1:
                        for (int at = 0; at < nsamples; at += 16)
                        {
                            var vq = DcaTables.DcaHighFreqVq.Slice((int)gb.Read(10) * 32, 32);
                            for (int n = 0; n < Math.Min(nsamples - at, 16); n++) d[at + n] = DcaDsp.Clip23((vq[n] * scale + 8) >> 4);
                        }
                        break;
                }
            }
        Span<int> audio = stackalloc int[8];
        int ofs = subPos;
        for (int ssf = 0; ssf < _nssf[sf]; ssf++)
        {
            for (int ch = first; ch < _x96Channels; ch++)
            {
                if (gb.BitsLeft < 0) throw Bad("X96 subframe");
                for (int band = _x96Start; band < _nsubbands[ch]; band++)
                {
                    int abits = _abits[ch * Subbands96 + band] - 1;
                    if (abits < 1) continue;
                    ExtractAudio(ref gb, audio, abits, ch);
                    DcaDsp.Dequantize(_sub96.Data.AsSpan(_sub96.At(ch, band) + ofs, 8), audio, StepSize(abits), _scales[ch * Subbands * 2 + band], false);
                }
            }
            if ((ssf == _nssf[sf] - 1 || _h.SyncSsf) && gb.Read(16) != 0xffff) throw Bad("X96-DSYNC");
            ofs += SubbandSamples;
        }
        for (int ch = first; ch < _x96Channels; ch++) InverseAdpcm(_sub96, ch, _x96Start, _nsubbands[ch], subPos, nsamples);
        DecodeJoint(_sub96, first, _x96Channels, subPos, nsamples);
        subPos = ofs;
    }

    private void ParseX96SubframeHeader(ref BitReader gb, int first)
    {
        if (gb.BitsLeft < 0) throw Bad("X96 subframe header");
        for (int ch = first; ch < _x96Channels; ch++)
            for (int band = _x96Start; band < _nsubbands[ch]; band++) _predMode[ch * Subbands96 + band] = gb.ReadBit();
        for (int ch = first; ch < _x96Channels; ch++)
            for (int band = _x96Start; band < _nsubbands[ch]; band++)
                if (_predMode[ch * Subbands96 + band]) _predIndex[ch * Subbands96 + band] = (short)gb.Read(12);
        for (int ch = first; ch < _x96Channels; ch++)
        {
            int sel = _allocSel[ch], abits = 0;
            for (int band = _x96Start; band < _nsubbands[ch]; band++)
            {
                if (sel < 7) abits += gb.ReadVlc(DcaVlc.QuantIndex[5 + 2 * _x96HighRes][sel]);
                else abits = (int)gb.Read(3 + _x96HighRes);
                if (abits < 0 || abits > 7 + 8 * _x96HighRes) throw Bad("X96 bit allocation index");
                _abits[ch * Subbands96 + band] = (byte)abits;
            }
        }
        for (int ch = first; ch < _x96Channels; ch++)
            for (int band = _x96Start, index = 0; band < _nsubbands[ch]; band++) _scales[ch * Subbands * 2 + band] = ReadScale(ref gb, ref index, _scaleSel[ch]);
        ParseJointScales(ref gb, first, _x96Channels);
        if (_h.CrcPresent) gb.Skip(16);
    }

    private void ParseX96FrameData(ref BitReader gb, bool exss, int first)
    {
        int headerSize = 0, pos = gb.Position;
        if (gb.BitsLeft < 0) throw Bad("X96 header");
        if (exss)
        {
            headerSize = (int)gb.Read(7) + 1;
            if (_x96Crc) CheckCrc(_dca, gb, pos, pos + headerSize * 8, "X96 channel set header");
        }
        _x96HighRes = gb.ReadBit1();
        _x96Start = _x96Rev < 8 ? (int)gb.Read(5) : Subbands;
        if (_x96Rev < 8 && _x96Start > 27) throw Bad("X96 subband start index");
        for (int ch = first; ch < _x96Channels; ch++) if ((_nsubbands[ch] = (int)gb.Read(6) + 1) < Subbands) throw Bad("X96 subband activity count");
        for (int ch = first; ch < _x96Channels; ch++)
        {
            int n = (int)gb.Read(3);
            if (n != 0 && first != 0) n += first - 1;
            if (n > _x96Channels) throw Bad("X96 joint intensity coding index");
            _jointIndex[ch] = n;
        }
        for (int ch = first; ch < _x96Channels; ch++) if ((_scaleSel[ch] = (int)gb.Read(3)) >= 6) throw Bad("X96 scale factor code book");
        for (int ch = first; ch < _x96Channels; ch++) _allocSel[ch] = (int)gb.Read(3);
        for (int n = 0; n < 6 + 4 * _x96HighRes; n++)
            for (int ch = first; ch < _x96Channels; ch++) _quantSel[ch, n] = (int)gb.Read(DcaTables.DcaQuantIndexSelNbits[n]);
        if (exss) SeekTo(ref gb, pos + headerSize * 8, "end of X96 channel set header");
        else if (_h.CrcPresent) gb.Skip(16);

        for (int sf = 0, subPos = 0; sf < _subframes; sf++)
        {
            ParseX96SubframeHeader(ref gb, first);
            ParseX96SubframeAudio(ref gb, sf, first, ref subPos);
        }
        for (int ch = first; ch < _x96Channels; ch++)
        {
            int n = _nsubbands[ch];
            if (_jointIndex[ch] != 0) n = Math.Max(n, _nsubbands[_jointIndex[ch] - 1]);
            for (int band = 0; band < Subbands96; band++) SaveHistory(_sub96, ch, band, band >= _x96Start && band < n);
        }
    }

    private void ReadX96Revision(ref BitReader gb)
    {
        _x96Rev = (int)gb.Read(4);
        if (_x96Rev is < 1 or > 8) throw Bad("X96 revision");
    }

    private void ParseX96(ref BitReader gb)
    {
        ReadX96Revision(ref gb);
        _x96Channels = Channels;
        _sub96.Alloc(Subbands96, _h.PcmBlocks, _h.PredictorHistory);
        ParseX96FrameData(ref gb, false, 0);
        SeekTo(ref gb, FrameSize * 8, "end of X96 frame");
    }

    private void ParseX96Exss(ref BitReader gb)
    {
        int pos = gb.Position;
        if (gb.Read(32) != SyncX96) throw Bad("X96 sync word");
        int headerSize = (int)gb.Read(6) + 1;
        CheckCrc(_dca, gb, pos + 32, pos + headerSize * 8, "X96 frame header");
        ReadX96Revision(ref gb);
        _x96Crc = gb.ReadBit();
        int sets = (int)gb.Read(2) + 1;
        Span<int> sizes = stackalloc int[4], channels = stackalloc int[4];
        for (int i = 0; i < sets; i++) sizes[i] = (int)gb.Read(12) + 1;
        for (int i = 0; i < sets; i++) channels[i] = (int)gb.Read(3) + 1;
        SeekTo(ref gb, pos + headerSize * 8, "end of X96 frame header");
        _sub96.Alloc(Subbands96, _h.PcmBlocks, _h.PredictorHistory);
        _x96Channels = 0;
        for (int i = 0, first = 0; i < sets; i++)
        {
            pos = gb.Position;
            if (first + channels[i] <= Channels)
            {
                _x96Channels = first + channels[i];
                ParseX96FrameData(ref gb, true, first);
            }
            first += channels[i];
            SeekTo(ref gb, pos + sizes[i] * 8, "end of X96 channel set");
        }
    }

    private bool ParseAuxData(ref BitReader gb)
    {
        if (gb.BitsLeft < 0) return false;
        gb.Skip(6);
        gb.Skip(-gb.Position & 31);
        if (gb.Read(32) != SyncRev1Aux) return false;
        int pos = gb.Position;
        if (gb.ReadBit()) gb.Skip(47);
        if (_dmixEmbedded = gb.ReadBit())
        {
            _dmixType = (int)gb.Read(3);
            if (_dmixType >= DmixTypeCount) return false;
            int n = DcaTables.DcaDmixPrimaryNch[_dmixType] * (DcaTables.DcaChannels[_audioMode] + (_h.LfePresent != 0 ? 1 : 0));
            for (int i = 0; i < n; i++)
            {
                int code = (int)gb.Read(9), sign = (code >> 8) - 1, index = code & 0xff;
                if (index >= DmixTableSize) return false;
                _dmixCoeff[i] = (DcaTables.DcaDmixtable[index] ^ sign) - sign;
            }
        }
        gb.Skip(-gb.Position & 7);
        gb.Skip(16);
        try { CheckCrc(_dca, gb, pos, gb.Position, "auxiliary data"); }
        catch (SharpFFException) { return false; }
        return true;
    }

    /// <summary>parse_optional_info: auxiliary data and the positions of the extensions, found by their sync words from the end of the frame.</summary>
    private void ParseOptionalInfo(ref BitReader gb, ReadOnlySpan<byte> data, int size)
    {
        if (_h.TsPresent) gb.Skip(32);
        if (!_h.AuxPresent) _dmixEmbedded = false;
        else if (!ParseAuxData(ref gb))
        {
            if (_dca.Exploding) throw Bad("auxiliary data");
            _dmixEmbedded = false;
        }
        if (!_h.ExtAudioPresent || _dca.CoreOnly) return;
        int pos = Math.Min(FrameSize / 4, size / 4) - 1, last = gb.Position / 32;
        uint sync = _h.ExtAudioType switch { 0 => SyncXch, 2 => SyncX96, 6 => SyncXxch, _ => 0 };
        if (sync == 0 || (sync != SyncX96 && _dca.RequestLayout != 0)) return;
        for (uint next = 0; pos >= last && pos >= 0; pos--)
        {
            uint w = BinaryPrimitives.ReadUInt32BigEndian(data[(pos * 4)..]);
            if (w == sync)
            {
                int dist = FrameSize - pos * 4;
                if (sync == SyncXch)
                {
                    int n = (int)(next >> 22) + 1;
                    if (n >= 96 && (n == dist || n - 1 == dist) && (next >> 15 & 0x7f) == 8) { _xchPos = pos * 32 + 49; return; }
                }
                else if (sync == SyncX96)
                {
                    int n = (int)(next >> 20) + 1;
                    if (n >= 96 && n == dist) { _x96Pos = pos * 32 + 44; return; }
                }
                else
                {
                    int n = (int)(next >> 26) + 1;
                    if (n >= 11 && n <= size - pos * 4 && Crc.Crc16Ccitt.Update(0xffff, data.Slice((pos + 1) * 4, n - 4)) == 0) { _xxchPos = pos * 32; return; }
                }
            }
            next = w;
        }
    }

    /// <summary>ff_dca_core_parse. data must be padded.</summary>
    public void Parse(ReadOnlySpan<byte> data, int size)
    {
        _extMask = _xchPos = _xxchPos = _x96Pos = 0;
        var gb = new BitReader(data, size);
        DcaCoreHeader h = default;
        if (h.Parse(ref gb) is { } error) throw Bad(error);
        _h = h;
        (SampleRate, BitRate, FrameSize, _audioMode) = (h.SampleRate, (int)DcaTables.DcaBitRates[h.BrCode], h.FrameSize, h.AudioMode);
        _sub.Alloc(Subbands, h.PcmBlocks, h.PredictorHistory);
        ParseFrameData(ref gb, Header.Core, 0);
        ParseOptionalInfo(ref gb, data, size);
        FrameSize = Math.Min(FrameSize, size);
    }

    /// <summary>ff_dca_core_parse_exss. core is the core frame, exss the extension substream; both padded.</summary>
    public void ParseExtensions(ReadOnlySpan<byte> core, int coreSize, ReadOnlySpan<byte> exss, in DcaExss.Asset a, bool hasAsset)
    {
        int mask = hasAsset ? a.ExtensionMask : 0;
        if (_dca.RequestLayout == 0)
        {
            int ext = 0;
            try
            {
                if ((mask & ExssXxch) != 0)
                {
                    ext = ExssXxch;
                    var gb = new BitReader(exss[a.XxchOffset..], a.XxchSize);
                    ParseXxch(ref gb);
                }
                else if (_xxchPos != 0 || _xchPos != 0)
                {
                    var gb = new BitReader(core, coreSize);
                    gb.Skip(_xxchPos != 0 ? _xxchPos : _xchPos);
                    if (_xxchPos != 0)
                    {
                        ext = CssXxch;
                        ParseXxch(ref gb);
                    }
                    else
                    {
                        ext = CssXch;
                        ParseXch(ref gb);
                    }
                }
                _extMask |= ext;
            }
            catch (SharpFFException e) when (!_dca.Exploding)
            {
                Log.Warn(e.Message);
                Channels = DcaTables.DcaChannels[_audioMode];
                ChMask = ModeMask[_audioMode] | (_h.LfePresent != 0 ? 1 << Lfe1 : 0);
            }
        }
        if ((mask & ExssXbr) != 0)
            try
            {
                var gb = new BitReader(exss[a.XbrOffset..], a.XbrSize);
                ParseXbr(ref gb);
                _extMask |= ExssXbr;
            }
            catch (SharpFFException e) when (!_dca.Exploding) { Log.Warn(e.Message); }
        if ((_dca.PacketMask & DcaDecoder.PacketXll) != 0) return;
        try
        {
            if ((mask & ExssX96) != 0)
            {
                var gb = new BitReader(exss[a.X96Offset..], a.X96Size);
                ParseX96Exss(ref gb);
                _extMask |= ExssX96;
            }
            else if (_x96Pos != 0)
            {
                var gb = new BitReader(core, coreSize);
                gb.Skip(_x96Pos);
                ParseX96(ref gb);
                _extMask |= CssX96;
            }
        }
        catch (SharpFFException e) when (!_dca.Exploding) { Log.Warn(e.Message); }
    }

    /// <summary>ff_dca_core_flush.</summary>
    public void Flush()
    {
        _sub.EraseHistory();
        _sub96.EraseHistory();
        Array.Clear(_lfe, 0, LfeHistory);
        EraseDspHistory();
    }

    /// <summary>ff_dca_core_map_spkr.</summary>
    public int MapSpeaker(int spkr) =>
        (ChMask & 1 << spkr) != 0 ? spkr : spkr == Lss && (ChMask & 1 << Ls) != 0 ? Ls : spkr == Rss && (ChMask & 1 << Rs) != 0 ? Rs : -1;
}
