// Port of the sample description parsing of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private static readonly uint s_ttmlMp4 = Bytes.Tag("stpp"), s_ttmlIsmv = Bytes.Tag("dfxp");

    /// <summary>mov_codec_id.</summary>
    private static CodecId FindCodecId(MediaStream st, uint format)
    {
        var par = st.Par;
        var id = RiffTags.GetId(IsomTables.AudioTags, format);
        if (id == CodecId.None && (format & 0xFFFF) is ('m' | 's' << 8) or ('T' | 'S' << 8))
            id = RiffTags.GetId(RiffTags.Audio, BinaryPrimitives.ReverseEndianness(format) & 0xFFFF);
        if (par.CodecType != MediaType.Video && id != CodecId.None) par.CodecType = MediaType.Audio;
        else if (par.CodecType != MediaType.Audio && format != 0 && format != Bytes.Tag("mp4s"))
        {   // skip old ASF MPEG-4 tag
            id = RiffTags.GetId(IsomTables.VideoTags, format);
            if (id == CodecId.None) id = RiffTags.GetId(RiffTags.Video, format);
            if (id != CodecId.None) par.CodecType = MediaType.Video;
            else if (par.CodecType == MediaType.Data || par.CodecType == MediaType.Subtitle && par.CodecId == CodecId.None)
            {
                id = RiffTags.GetId(IsomTables.SubtitleTags, format);
                if (id == CodecId.None && (format == s_ttmlMp4 || format == s_ttmlIsmv)) id = CodecId.Ttml;
                if (id != CodecId.None) par.CodecType = MediaType.Subtitle;
                else id = RiffTags.GetId(IsomTables.DataTags, format);
            }
        }
        par.CodecTag = format;
        return id;
    }

    private void ParseVideoEntry(IOReader pb, MediaStream st, MovTrack sc, SampleDescription? desc)
    {
        var par = st.Par;
        uint vendor = 0;
        if (_isom) pb.Skip(16);
        else
        {
            pb.ReadU32BE(); // version, revision
            vendor = pb.ReadU32LE();
            Meta.Set(st.Metadata, "vendor_id", FourCCString(vendor));
            pb.Skip(8); // temporal, spatial quality
        }
        par.Width = pb.ReadU16BE();
        par.Height = pb.ReadU16BE();
        pb.Skip(14); // resolution, data size, frames per sample
        string name = ReadCompressorName(pb, _isom || vendor == Bytes.Tag("FFMP"));
        if (name.Length > 0) Meta.Set(st.Metadata, "encoder", name);
        if (name.StartsWith("Planar Y'CbCr 8-bit 4:2:0", StringComparison.Ordinal))
        {   // the codec tag YV12 would trigger an UV swap
            par.CodecTag = Bytes.Tag("I420");
            par.Width &= ~1;
            par.Height &= ~1;
        }
        // Flash Media Server uses tag H.263 with Sorenson Spark
        if (par.CodecTag == Bytes.Tag("H263") && name.StartsWith("Sorenson H263", StringComparison.Ordinal)) par.CodecId = CodecId.Flv1;
        Span<uint> pal = stackalloc uint[256];
        pal.Clear();
        if (QtPalette.Read(par.CodecId, pb, out par.BitsPerCodedSample, pal) && desc is not null)
        {
            desc.Palette = new byte[1024];
            for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(desc.Palette.AsSpan(i * 4), pal[i]);
        }
    }

    private void ParseAudioEntry(IOReader pb, MediaStream st, MovTrack sc)
    {
        var par = st.Par;
        int version = pb.ReadU16BE();
        if (_isom) pb.Skip(6);
        else
        {
            pb.ReadU16BE();
            Meta.Set(st.Metadata, "vendor_id", FourCCString(pb.ReadU32LE()));
        }
        par.ChannelLayout = ChannelLayout.Unspecified(pb.ReadU16BE());
        par.BitsPerCodedSample = pb.ReadU16BE();
        sc.AudioCid = (short)pb.ReadU16BE();
        pb.ReadU16BE();
        par.SampleRate = (int)(pb.ReadU32BE() >> 16);

        bool qt = !_isom || Metadata.TryGetValue("compatible_brands", out var brands) && brands.Contains("qt  ") || sc.StsdVersion == 0 && version > 0;
        if (qt)
        {
            if (version == 1)
            {
                sc.SamplesPerFrame = pb.ReadU32BE();
                pb.ReadU32BE();
                sc.BytesPerFrame = pb.ReadU32BE();
                pb.ReadU32BE();
            }
            else if (version == 2)
            {
                pb.ReadU32BE();
                double rate = BitConverter.UInt64BitsToDouble(pb.ReadU64BE());
                if (!(rate is >= 0 and <= int.MaxValue)) throw SharpFFException.InvalidData("Invalid sample rate");
                par.SampleRate = (int)rate;
                par.ChannelLayout = ChannelLayout.Unspecified((int)pb.ReadU32BE());
                pb.ReadU32BE();
                par.BitsPerCodedSample = (int)pb.ReadU32BE();
                uint flags = pb.ReadU32BE();
                sc.BytesPerFrame = pb.ReadU32BE();
                sc.SamplesPerFrame = pb.ReadU32BE();
                if (par.CodecTag == Bytes.Tag("lpcm"))
                    par.CodecId = AudioUtil.PcmCodecId(par.BitsPerCodedSample, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0 ? -1 : 0);
            }
            if ((version == 0 || version == 1 && sc.AudioCid != -2) && par.CodecId is CodecId.Mp2 or CodecId.Mp3) st.NeedParsing = ParseMode.Full;
        }
        if (sc.Format == 0)
        {
            if (par.BitsPerCodedSample == 8) par.CodecId = FindCodecId(st, Bytes.Tag("raw "));
            else if (par.BitsPerCodedSample == 16) par.CodecId = FindCodecId(st, Bytes.Tag("twos"));
        }
        int ch = par.ChannelLayout.Channels;
        switch (par.CodecId)
        {
            case CodecId.Pcm_s8 or CodecId.Pcm_u8:
                if (par.BitsPerCodedSample == 16) par.CodecId = CodecId.Pcm_s16be;
                break;
            case CodecId.Pcm_s16le or CodecId.Pcm_s16be:
                bool be = par.CodecId == CodecId.Pcm_s16be;
                par.CodecId = par.BitsPerCodedSample switch
                {
                    8 => CodecId.Pcm_s8,
                    24 => be ? CodecId.Pcm_s24be : CodecId.Pcm_s24le,
                    32 => be ? CodecId.Pcm_s32be : CodecId.Pcm_s32le,
                    _ => par.CodecId,
                };
                break;
            // values for the old format before stsd version 1 appeared
            case CodecId.Mace3: (sc.SamplesPerFrame, sc.BytesPerFrame) = (6, (uint)(2 * ch)); break;
            case CodecId.Mace6: (sc.SamplesPerFrame, sc.BytesPerFrame) = (6, (uint)ch); break;
            case CodecId.Adpcm_ima_qt:
                (sc.SamplesPerFrame, sc.BytesPerFrame) = (64, (uint)(34 * ch));
                par.FrameSize = 64;
                break;
            case CodecId.Gsm: (sc.SamplesPerFrame, sc.BytesPerFrame) = (160, 33); break;
        }
        int bps = AudioUtil.BitsPerSample(par.CodecId);
        if (bps != 0 && (ulong)(bps >> 3) * (ulong)ch <= int.MaxValue)
        {
            par.BitsPerCodedSample = bps;
            sc.SampleSize = (uint)((bps >> 3) * ch);
        }
    }

    private void ParseSubtitleEntry(IOReader pb, MediaStream st, MovTrack sc, long size)
    {
        // ttxt stsd contains display flags, justification, colours, fonts and default styles
        if (st.Par.CodecTag != Bytes.Tag("mp4s") && st.Par.CodecTag != s_ttmlIsmv)
        {
            try { ReadGlbl(pb, new MovAtom(0, size)); }
            catch (SharpFFException) { }
        }
        st.Par.Width = sc.Width;
        st.Par.Height = sc.Height;
    }

    private static void ParseDataEntry(IOReader pb, MediaStream st, MovTrack sc, long size)
    {
        if (st.Par.CodecTag == Bytes.Tag("tmcd"))
        {
            var x = st.Par.ExtraData = ReadSize(pb, size);
            if (size <= 16) return;
            sc.TmcdFlags = BinaryPrimitives.ReadUInt32BigEndian(x.AsSpan(4));
            st.AvgFrameRate = new(BinaryPrimitives.ReadInt32BigEndian(x.AsSpan(8)), BinaryPrimitives.ReadInt32BigEndian(x.AsSpan(12)));
            sc.TmcdFrames = x[16];
            if (size > 30 && BinaryPrimitives.ReadUInt32BigEndian(x.AsSpan(22)) == 0x6E616D65 && size >= BinaryPrimitives.ReadUInt32BigEndian(x.AsSpan(18)) + 18L)
            {
                int len = BinaryPrimitives.ReadUInt16BigEndian(x.AsSpan(26));
                if (len > 0 && size >= len + 30 && x[30] != 0) Meta.Set(st.Metadata, "reel_name", RiffReader.CString(x.AsSpan(30, len)));
            }
        }
        else if (st.Par.CodecId == CodecId.Itut_t35)
        {
            int len = pb.ReadByte();
            if (len <= 0 || len >= size) throw SharpFFException.InvalidData("invalid T.35 identifier");
            st.Par.ExtraData = ReadSize(pb, len);
            long n = size - len - 1;
            if (n <= 0) return;
            string s = RiffReader.CString(ReadSize(pb, n));
            if (s.Length > 0) Meta.Set(st.Metadata, "description", s, overwrite: false);
        }
        else pb.Skip(size); // other codec type (rtp, mp4s ...)
    }

    private static void FinalizeAlac(CodecParameters par)
    {
        if (par.ExtraData.Length < 36) return;
        int ch = par.ExtraData[21];
        if (ch != 0 && par.ChannelLayout.Channels != ch) par.ChannelLayout = ChannelLayout.Unspecified(ch);
        par.SampleRate = Isom.AudioSampleRate(par);
    }

    private static int StsdSampleRate(MediaStream st, MovTrack sc)
    {
        var par = st.Par;
        int rate = Isom.AudioSampleRate(par);
        switch (par.CodecId)
        {
            case CodecId.Qcelp when par.CodecTag != Bytes.Tag("Qclp"): return 8000;
            case CodecId.Amr_nb: return 8000;
            case CodecId.Amr_wb: return 16000;
        }
        return par.CodecType == MediaType.Audio && rate == 0 && sc.TimeScale > 1 ? sc.TimeScale : rate;
    }

    private static void FinalizeStsdCodec(MediaStream st, MovTrack sc)
    {
        var par = st.Par;
        par.SampleRate = StsdSampleRate(st, sc);
        switch (par.CodecId)
        {
            case CodecId.Qcelp:
                par.ChannelLayout = ChannelLayout.Mono;
                sc.SamplesPerFrame = 160;
                if (sc.BytesPerFrame == 0) sc.BytesPerFrame = 35;
                break;
            case CodecId.Amr_nb or CodecId.Amr_wb:
                par.ChannelLayout = ChannelLayout.Mono;
                st.NeedParsing = ParseMode.Full; // a 3GPP sample can hold several frames
                break;
            case CodecId.Mp2 or CodecId.Mp3: par.CodecType = MediaType.Audio; break; // force type after stsd for m1a hdlr
            case CodecId.Ilbc:
                par.FrameSize = (int)sc.SamplesPerFrame;
                par.BlockAlign = (int)sc.BytesPerFrame;
                break;
            case CodecId.Gsm or CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav or CodecId.Mace3 or CodecId.Mace6 or CodecId.Qdm2: par.BlockAlign = (int)sc.BytesPerFrame; break;
            case CodecId.Alac: FinalizeAlac(par); break;
            case CodecId.Ac3 or CodecId.Eac3 or CodecId.Mpeg1video or CodecId.Vc1 or CodecId.Vp8 or CodecId.Vp9: st.NeedParsing = ParseMode.Full; break;
            case CodecId.Prores_raw or CodecId.Prores or CodecId.Apv or CodecId.Evc or CodecId.Lcevc or CodecId.Av1 or CodecId.H264: st.NeedParsing = ParseMode.Headers; break;
            case CodecId.Rawvideo when par.CodecTag == Bytes.Tag("uncv"): par.PixelFormat = UncvFormat(sc); break;
        }
    }

    private static bool SkipMultipleStsd(uint tag, uint format) =>
        tag != 0 && tag != format && !(tag == Bytes.Tag("AV1x") && format == Bytes.Tag("AVup")) && tag != Bytes.Tag("apcn") && tag != Bytes.Tag("apch")
        && tag != Bytes.Tag("dvpp") && tag != Bytes.Tag("dvcp") && tag != Bytes.Tag("jpeg");

    private void ReadStsdEntries(IOReader pb, MediaStream st, MovTrack sc, int entries)
    {
        int gamaTrc = -1;
        ulong alacMask = 0;
        bool alacMismatch = false;
        var par = st.Par;
        for (int n = 0; n < entries && !pb.Eof; n++)
        {
            int dref = 1;
            long start = pb.Position, size = pb.ReadU32BE();
            uint format = pb.ReadU32LE();
            if (size >= 16)
            {
                pb.Skip(6);
                dref = pb.ReadU16BE();
            }
            else if (size <= 7) throw SharpFFException.InvalidData($"invalid size {size} in stsd");
            if (SkipMultipleStsd(par.CodecTag, format))
            {
                Log.Warn("multiple fourcc not supported");
                pb.Skip(size - (pb.Position - start));
                sc.StsdCount++;
                continue;
            }
            sc.PseudoStreamId = par.CodecTag != 0 ? -1 : n;
            sc.DrefId = dref;
            sc.Format = format;
            sc.StsdGamaTrc = 2;
            sc.StsdColrTrc = 0;
            par.CodecId = FindCodecId(st, format);
            if (par.CodecType == MediaType.Video) ParseVideoEntry(pb, st, sc, sc.Stsd?[n]);
            else if (par.CodecType == MediaType.Audio)
            {
                ParseAudioEntry(pb, st, sc);
                if (par.SampleRate < 0) throw SharpFFException.InvalidData($"Invalid sample rate {par.SampleRate}");
                if (par.ChannelLayout.Channels < 0) throw SharpFFException.InvalidData($"Invalid channels {par.ChannelLayout.Channels}");
            }
            else if (par.CodecType == MediaType.Subtitle) ParseSubtitleEntry(pb, st, sc, size - (pb.Position - start));
            else ParseDataEntry(pb, st, sc, size - (pb.Position - start));

            // extra atoms at the end (wave, alac, damr, avcC, hvcC, SMI ...)
            var a = new MovAtom(Bytes.Tag("stsd"), size - (pb.Position - start));
            if (a.Size > 8) ReadDefault(pb, a);
            else if (a.Size > 0) pb.Skip(a.Size);
            par = st.Par; // replaced by iacb

            // use gama only when colr does not specify the transfer, like QuickTime does
            if (sc.StsdColrTrc != 0) sc.StsdGamaTrc = 2;
            if (gamaTrc < 0) gamaTrc = sc.StsdGamaTrc;
            else if (gamaTrc != sc.StsdGamaTrc) gamaTrc = 2;

            switch (par.CodecId)
            {
                case CodecId.H264:
                    if (par.ExtraData.Length == 0 && QtPalette.IsAvci(par.CodecTag)) par.ExtraData = QtPalette.AvciExtraData(par.Width, par.FieldOrder);
                    break;
                case CodecId.Dvvideo:
                    // the 1080p DVCPRO HD tags signal progressive scan without a fiel atom
                    if (par.FieldOrder == FieldOrder.Unknown && (par.CodecTag == Bytes.Tag("dvh2") || par.CodecTag == Bytes.Tag("dvh3"))) par.FieldOrder = FieldOrder.Progressive;
                    break;
                case CodecId.Alac:
                    FinalizeAlac(par);
                    if (entries > 1)
                    {   // retain speakers only when the ALAC descriptions agree
                        ulong mask = par.ChannelLayout.Order == ChannelOrder.Native ? par.ChannelLayout.Mask : 0;
                        if (n == 0) alacMask = mask;
                        else if (mask != alacMask) alacMismatch = true;
                    }
                    break;
            }
            if (sc.Stsd is not null)
            {
                var d = sc.Stsd[n];
                d.SampleRate = StsdSampleRate(st, sc);
                d.FrameSize = par.FrameSize;
                d.ExtraData = par.ExtraData;
                if (par.CodecId == CodecId.Vorbis) d.Vorbis = SharpFF.Codec.Vorbis.VorbisPacketParser.Create(d.ExtraData);
                par.ExtraData = [];
            }
            sc.StsdCount++;
        }
        if (par.CodecId == CodecId.Alac && alacMismatch) par.ChannelLayout = ChannelLayout.Unspecified(par.ChannelLayout.Channels);
        // only when every sample description has the same gamma, and nothing else (e.g. vpcC) set the transfer
        if (gamaTrc is 4 or 5 && par.ColorTransfer == 2) par.ColorTransfer = gamaTrc;
        CheckEof(pb, "STSD");
    }

    private static void CheckEof(IOReader pb, string atom)
    {
        if (!pb.Eof) return;
        Log.Warn($"reached eof, corrupted {atom} atom");
        throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
    }

    private void ReadStsd(IOReader pb, MovAtom atom)
    {
        if (CurrentStream is not { } st) return;
        var sc = Track(st);
        if (sc.Stsd is not null) throw SharpFFException.InvalidData("Duplicate stsd found in this track.");
        sc.StsdVersion = pb.ReadByte();
        pb.ReadU24BE();
        int entries = (int)pb.ReadU32BE();
        if (entries <= 0 || entries > atom.Size / 8 || entries > 1024) throw SharpFFException.InvalidData($"invalid STSD entries {entries}");
        sc.Stsd = new SampleDescription[entries];
        for (int i = 0; i < entries; i++) sc.Stsd[i] = new SampleDescription();
        try { ReadStsdEntries(pb, st, sc, entries); }
        catch (SharpFFException)
        {
            sc.Stsd = null;
            sc.StsdCount = 0;
            throw;
        }
        st.Par.ExtraData = sc.Stsd[0].ExtraData; // the first description is the initial extradata
        FinalizeStsdCodec(st, sc);
    }
}
