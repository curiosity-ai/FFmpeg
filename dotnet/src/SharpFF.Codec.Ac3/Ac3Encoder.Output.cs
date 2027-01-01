// Port of libavcodec/ac3enc.c and eac3enc.c: bitstream output (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Ac3;

public sealed partial class Ac3Encoder
{
    private const uint Crc16Poly = 0x18005;

    private void WriteFrame(Span<byte> frame)
    {
        var w = new BitWriter(frame);
        if (_eac3) WriteEac3Header(ref w); else WriteAc3Header(ref w);
        for (int blk = 0; blk < _blocks; blk++) WriteBlock(ref w, blk);
        w.Flush();
        frame[w.BytesWritten..].Clear();

        // output_frame_end
        uint crc2;
        if (_eac3) crc2 = Crc.Crc16Ansi.Update(0, frame[2..^2]);
        else
        {
            int size58 = FrameSize58(frame.Length);
            uint crc1 = BinaryPrimitives.ReverseEndianness((ushort)Crc.Crc16Ansi.Update(0, frame[4..size58]));
            crc1 = MulPoly(frame.Length > _frameSizeMin ? _crcInv1 : _crcInv0, crc1);
            BinaryPrimitives.WriteUInt16BigEndian(frame[2..], (ushort)crc1);
            crc2 = Crc.Crc16Ansi.Update(0, frame[size58..^2]);
        }
        crc2 = BinaryPrimitives.ReverseEndianness((ushort)crc2);
        if (crc2 == 0x0B77)
        {   // never write a sync word: flip crcrsv
            frame[^3] ^= 1;
            crc2 ^= 0x8005;
        }
        BinaryPrimitives.WriteUInt16BigEndian(frame[^2..], (ushort)crc2);
    }

    private static int FrameSize58(int size) => ((size >> 2) + (size >> 4)) << 1;
    private static uint CrcInverse(int frameSize) => PowPoly(Crc16Poly >> 1, (uint)(8 * FrameSize58(frameSize) - 16));

    private static uint MulPoly(uint a, uint b)
    {
        uint c = 0;
        for (; a != 0; a >>= 1)
        {
            if ((a & 1) != 0) c ^= b;
            b <<= 1;
            if ((b & 0x10000) != 0) b ^= Crc16Poly;
        }
        return c;
    }

    private static uint PowPoly(uint a, uint n)
    {
        uint r = 1;
        for (; n != 0; n >>= 1)
        {
            if ((n & 1) != 0) r = MulPoly(r, a);
            a = MulPoly(a, a);
        }
        return r;
    }

    private void WriteAc3Header(ref BitWriter w)
    {
        w.Write(16, 0x0b77);
        w.Write(16, 0); // crc1
        w.Write(2, (uint)_alloc.SrCode);
        w.Write(6, (uint)(_frameSizeCode + (_frameSize - _frameSizeMin) / 2));
        w.Write(5, (uint)_bitstreamId);
        w.Write(3, (uint)_bitstreamMode);
        w.Write(3, (uint)_mode);
        if (_hasCenter) w.Write(2, (uint)_opt.CenterMix);
        if (_hasSurround) w.Write(2, (uint)_opt.SurroundMix);
        if (_mode == 2) w.Write(2, (uint)_opt.DolbySurroundMode);
        w.WriteBit(_lfe);
        w.Write(5, (uint)-_opt.DialogueLevel);
        w.Write(2, 0); // no compression control word, no language code
        w.WriteBit(_opt.AudioProductionInfo);
        if (_opt.AudioProductionInfo)
        {
            w.Write(5, (uint)(_opt.MixingLevel - 80));
            w.Write(2, (uint)_opt.RoomType);
        }
        w.Write(1, (uint)_opt.Copyright);
        w.Write(1, (uint)_opt.Original);
        if (_bitstreamId == 6)
        {
            w.WriteBit(_opt.ExtendedBsi1);
            if (_opt.ExtendedBsi1)
            {
                w.Write(2, (uint)_opt.PreferredDownmix);
                w.Write(3, (uint)_opt.LtRtCenter);
                w.Write(3, (uint)_opt.LtRtSurround);
                w.Write(3, (uint)_opt.LoRoCenter);
                w.Write(3, (uint)_opt.LoRoSurround);
            }
            w.WriteBit(_opt.ExtendedBsi2);
            if (_opt.ExtendedBsi2)
            {
                w.Write(2, (uint)_opt.DolbySurroundExMode);
                w.Write(2, (uint)_opt.DolbyHeadphoneMode);
                w.Write(1, (uint)_opt.AdConverterType);
                w.Write(9, 0);
            }
        }
        else w.Write(2, 0); // no time codes
        w.Write(1, 0); // no additional bit stream info
    }

    /// <summary>eac3_output_frame_header.</summary>
    private void WriteEac3Header(ref BitWriter w)
    {
        w.Write(16, 0x0b77);
        w.Write(5, 0); // independent stream, substream 0
        w.Write(11, (uint)(_frameSize / 2 - 1));
        w.Write(2, (uint)_alloc.SrCode);
        w.Write(2, (uint)_blksCode);
        w.Write(3, (uint)_mode);
        w.WriteBit(_lfe);
        w.Write(5, (uint)_bitstreamId);
        w.Write(5, (uint)-_opt.DialogueLevel);
        w.Write(1, 0); // no compression gain
        w.WriteBit(_opt.Eac3MixingMetadata);
        if (_opt.Eac3MixingMetadata)
        {
            if (_mode > 2) w.Write(2, (uint)_opt.PreferredDownmix);
            if (_hasCenter)
            {
                w.Write(3, (uint)_opt.LtRtCenter);
                w.Write(3, (uint)_opt.LoRoCenter);
            }
            if (_hasSurround)
            {
                w.Write(3, (uint)_opt.LtRtSurround);
                w.Write(3, (uint)_opt.LoRoSurround);
            }
            if (_lfe) w.Write(1, 0);
            w.Write(4, 0); // no program scale, ext program scale, mixing parameters
            if (_mode < 2) w.Write(1, 0); // no pan info
            w.Write(1, 0); // no frame mix config info
        }
        w.WriteBit(_opt.Eac3InfoMetadata);
        if (_opt.Eac3InfoMetadata)
        {
            w.Write(3, (uint)_bitstreamMode);
            w.Write(1, (uint)_opt.Copyright);
            w.Write(1, (uint)_opt.Original);
            if (_mode == 2)
            {
                w.Write(2, (uint)_opt.DolbySurroundMode);
                w.Write(2, (uint)_opt.DolbyHeadphoneMode);
            }
            if (_mode >= 6) w.Write(2, (uint)_opt.DolbySurroundExMode);
            w.WriteBit(_opt.AudioProductionInfo);
            if (_opt.AudioProductionInfo)
            {
                w.Write(5, (uint)(_opt.MixingLevel - 80));
                w.Write(2, (uint)_opt.RoomType);
                w.Write(1, (uint)_opt.AdConverterType);
            }
            w.Write(1, 0);
        }
        if (_blocks != 6) w.WriteBit(_frameNumber % 6 == 0); // converter sync flag
        w.Write(1, 0); // no additional bit stream info

        // audio frame header
        if (_blocks == 6)
        {
            w.WriteBit(!_useFrameExpStrategy);
            w.Write(1, 0); // no AHT
        }
        w.Write(10, 0); // one snr offset strategy, no transient pre-noise, block switch, dither, bit allocation, gain, dba, skip, spx
        if (_mode > 1)
        {
            w.WriteBit(_block[0].CplInUse);
            for (int blk = 1; blk < _blocks; blk++)
            {
                w.WriteBit(_block[blk].NewCplStrategy);
                if (_block[blk].NewCplStrategy) w.WriteBit(_block[blk].CplInUse);
            }
        }
        int first = _cplOn ? 0 : 1;
        if (_useFrameExpStrategy)
            for (int ch = first; ch <= _fbw; ch++) w.Write(5, _frameExpStrategy[ch]);
        else
            for (int blk = 0; blk < _blocks; blk++)
                for (int ch = first; ch <= _fbw; ch++) w.Write(2, (uint)Strategy(ch, blk));
        if (_lfe)
            for (int blk = 0; blk < _blocks; blk++) w.Write(1, (uint)Strategy(_lfeChannel, blk));
        if (_blocks != 6) w.Write(1, 0); // converter exponent strategy
        else
            for (int ch = 1; ch <= _fbw; ch++) w.Write(5, _useFrameExpStrategy ? _frameExpStrategy[ch] : 0u);
        w.Write(6, (uint)_coarseSnr);
        w.Write(4, (uint)_fineSnr[1]);
        if (_blocks > 1) w.Write(1, 0); // no block start info
    }

    /// <summary>output_audio_block.</summary>
    private void WriteBlock(ref BitWriter w, int blk)
    {
        var b = _block[blk];
        int first = b.CplInUse ? 0 : 1;
        if (!_eac3)
        {
            w.Write(_fbw, 0); // block switch
            w.Write(_fbw, (1u << _fbw) - 1); // dither
        }
        w.Write(1, 0); // no dynamic range codes
        if (_eac3) w.Write(1, 0); // no spectral extension

        if (!_eac3) w.WriteBit(b.NewCplStrategy);
        if (b.NewCplStrategy)
        {
            if (!_eac3) w.WriteBit(b.CplInUse);
            if (b.CplInUse)
            {
                if (_eac3) w.Write(1, 0); // no enhanced coupling
                if (!_eac3 || _mode != 2)
                    for (int ch = 1; ch <= _fbw; ch++) w.WriteBit(b.InCpl[ch]);
                if (_mode == 2) w.WriteBit(_phaseFlagsInUse);
                int start = (_startFreq[0] - 37) / 12, end = (_cplEnd - 37) / 12;
                w.Write(4, (uint)start);
                w.Write(4, (uint)(end - 3));
                if (_eac3) w.Write(1, 0); // default band structure
                else
                    for (int bnd = start + 1; bnd < end; bnd++) w.Write(1, Ac3Tables.DefaultCplBandStruct[bnd]);
            }
        }
        if (b.CplInUse)
        {
            bool exist = false;
            for (int ch = 1; ch <= _fbw; ch++)
            {
                if (!_eac3 || b.NewCplCoords[ch] != 2) w.Write(1, b.NewCplCoords[ch]);
                if (b.NewCplCoords[ch] == 0) continue;
                exist = true;
                w.Write(2, b.CplMasterExp[ch]);
                for (int bnd = 0, o = Ix(ch, blk) * 16; bnd < _cplBands; bnd++) w.Write(8, (uint)(_cplExp[o + bnd] << 4 | _cplMant[o + bnd]));
            }
            if (_mode == 2 && _phaseFlagsInUse && exist)
                for (int bnd = 0; bnd < _cplBands; bnd++) w.WriteBit(_phaseFlags[bnd]);
        }
        if (_mode == 2)
        {
            if (!_eac3 || blk > 0) w.WriteBit(b.NewRematrixing);
            if (b.NewRematrixing)
                for (int bnd = 0; bnd < b.RematrixBands; bnd++) w.WriteBit(b.Rematrix[bnd]);
        }

        if (!_eac3)
        {
            for (int ch = first; ch <= _fbw; ch++) w.Write(2, (uint)Strategy(ch, blk));
            if (_lfe) w.Write(1, (uint)Strategy(_lfeChannel, blk));
        }
        for (int ch = 1; ch <= _fbw; ch++)
            if (Strategy(ch, blk) != Reuse && !b.InCpl[ch]) w.Write(6, (uint)_bandwidthCode);

        for (int ch = first; ch <= _channels; ch++)
        {
            if (Strategy(ch, blk) == Reuse) continue;
            ReadOnlySpan<byte> grouped = _grouped.AsSpan(Ix(ch, blk) * 128, Groups(ch, blk) + 1);
            w.Write(4, (uint)(grouped[0] >> (ch == 0 ? 1 : 0)));
            foreach (byte g in grouped[1..]) w.Write(7, g);
            if (ch != _lfeChannel && ch != 0) w.Write(2, 0); // gain range
        }

        if (!_eac3)
        {
            w.WriteBit(blk == 0);
            if (blk == 0)
            {
                w.Write(2, SlowDecayCode);
                w.Write(2, FastDecayCode);
                w.Write(2, SlowGainCode);
                w.Write(2, (uint)_dbPerBitCode);
                w.Write(3, FloorCode);
            }
            w.WriteBit(b.NewSnrOffsets);
            if (b.NewSnrOffsets)
            {
                w.Write(6, (uint)_coarseSnr);
                for (int ch = first; ch <= _channels; ch++)
                {
                    w.Write(4, (uint)_fineSnr[ch]);
                    w.Write(3, FastGainCode);
                }
            }
        }
        else w.Write(1, 0); // no converter snr offset
        if (b.CplInUse)
        {
            if (!_eac3 || b.NewCplLeak != 2) w.Write(1, (uint)b.NewCplLeak);
            if (b.NewCplLeak != 0) w.Write(6, 0); // fast and slow leak
        }
        if (!_eac3) w.Write(2, 0); // no delta bit allocation, no skipped data

        for (int ch = 1; ch <= _channels; ch++)
        {
            WriteMantissas(ref w, ch, blk);
            if (ch == 1 && b.CplInUse) WriteMantissas(ref w, 0, blk);
        }
    }

    private void WriteMantissas(ref BitWriter output, int ch, int blk)
    {
        var w = output;
        int start = _startFreq[ch], n = _block[blk].EndFreq[ch] - start;
        ReadOnlySpan<short> q = _qmant.AsSpan(Ix(ch, blk) * MaxCoefs + start, n);
        ReadOnlySpan<byte> bap = _bap.AsSpan(BapOffset(ch, blk) + start, n), table = Ac3EncDsp.BapBits;
        for (int i = 0; i < q.Length; i++)
        {
            int b = bap[i], v = q[i];
            if (b == 0) continue;
            if (b is 1 or 2 or 4)
            {
                if (v != 128) w.Write(b == 1 ? 5 : 7, (uint)v);
            }
            else
            {
                int bits = table[b & 15];
                w.Write(bits, (uint)v & ((1u << bits) - 1));
            }
        }
        output = w;
    }
}
