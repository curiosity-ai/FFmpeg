// Port of libavformat/matroskaenc.c, the Tracks element (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Mov;
using SharpFF.Format.Mux;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed partial class MatroskaMuxer
{
    private const int Av1Reserve = (3138 + 7) / 8 + 100, AacReserve = 320;

    private void WriteTracks()
    {
        if (_attachments == Streams.Count) return;
        _trackList.Buffer = StartCrcMaster();
        Span<int> defaults = [-1, -1, -1];
        string mode = Options.GetValueOrDefault("default_mode", "passthrough");
        if (mode is not ("passthrough" or "2"))
        {
            Span<int> first = [-1, -1, -1];
            for (int i = Streams.Count - 1; i >= 0; i--)
            {
                int k = Streams[i].Par.CodecType switch { MediaType.Video => 0, MediaType.Audio => 1, MediaType.Subtitle => 2, _ => -1 };
                if (k < 0) continue;
                first[k] = i;
                if ((Streams[i].Disposition & Disposition.Default) != 0) defaults[k] = i;
            }
            for (int k = 0; k < (mode is "infer_no_subs" or "1" ? 2 : 3); k++) defaults[k] = Math.Max(defaults[k], first[k]);
        }
        foreach (var st in Streams)
            if (st.Par.CodecType != MediaType.Attachment) WriteTrack(_trackList.Buffer.IO, st, _tracks[st.Index], (st.Disposition & Disposition.Default) != 0 || defaults.Contains(st.Index));
        EndCrcMasterTentatively(ref _trackList, MkvId.Tracks);
    }

    private static string? FindTag((string Str, CodecId Id)[] table, CodecId id)
    {
        foreach (var (s, i) in table) if (i == id) return s;
        return null;
    }

    private void DefaultDuration(Track t, IOWriter io, Rational duration)
    {
        long den = duration.Den * _scale, num = 1000000000L * duration.Num;
        Ebml.UInt(io, MkvId.Trackdefaultduration, (ulong)(num / duration.Den));
        t.DefaultDurationLow = (ulong)(num / den);
        t.DefaultDurationHigh = t.DefaultDurationLow + (num % den != 0 ? 1u : 0);
    }

    private void WriteTrack(IOWriter io, MediaStream st, Track t, bool isDefault)
    {
        const int video = 1, audio = 2, subtitle = 0x11, metadata = 0x21;
        var par = st.Par;
        bool native = false, qt = false;
        int subType = subtitle;
        var master = Ebml.StartMaster(io, MkvId.Trackentry);
        Ebml.UInt(io, MkvId.Tracknumber, (ulong)t.Num);
        Ebml.Uid(io, MkvId.Trackuid, t.Uid);
        Ebml.UInt(io, MkvId.Trackflaglacing, 0);
        if (Meta.Get(st.Metadata, "title") is { } title) Ebml.String(io, MkvId.Trackname, title);
        string language = Meta.Get(st.Metadata, "language") is { Length: > 0 } l ? l : "und";
        if (language.Length == 3) language = Languages.ToBibliographic(language) ?? language;
        Ebml.String(io, MkvId.Tracklanguage, language);
        if (!isDefault) Ebml.UInt(io, MkvId.Trackflagdefault, 0);
        var disp = st.Disposition;
        if ((disp & Disposition.Forced) != 0) Ebml.UInt(io, MkvId.Trackflagforced, 1);

        if (webm)
        {
            string id;
            if (par.CodecId != CodecId.Webvtt)
                id = FindTag(MkvCodecTags.WebM, par.CodecId) ?? throw SharpFFException.InvalidArgument("Only VP8 or VP9 or AV1 video and Vorbis or Opus audio and WebVTT subtitles are supported for WebM.");
            else if ((disp & Disposition.Captions) != 0) id = "D_WEBVTT/CAPTIONS";
            else if ((disp & Disposition.Descriptions) != 0) (id, subType) = ("D_WEBVTT/DESCRIPTIONS", metadata);
            else if ((disp & Disposition.Metadata) != 0) (id, subType) = ("D_WEBVTT/METADATA", metadata);
            else id = "D_WEBVTT/SUBTITLES";
            native = true;
            Ebml.String(io, MkvId.Codecid, id);
        }
        else
        {
            if ((disp & Disposition.Comment) != 0) Ebml.UInt(io, MkvId.Trackflagcommentary, 1);
            if ((disp & Disposition.HearingImpaired) != 0) Ebml.UInt(io, MkvId.Trackflaghearingimpaired, 1);
            if ((disp & Disposition.VisualImpaired) != 0) Ebml.UInt(io, MkvId.Trackflagvisualimpaired, 1);
            if ((disp & (Disposition.Original | Disposition.Dub)) is Disposition.Original or Disposition.Dub) Ebml.UInt(io, MkvId.Trackflagoriginal, (disp & Disposition.Original) != 0 ? 1u : 0);
            if (par.CodecId == CodecId.Rawvideo && par.CodecTag == 0)
            {
                if (Options.GetInt("allow_raw_vfw", 0) == 0) throw SharpFFException.InvalidArgument("Raw RGB is not supported Natively in Matroska, use allow_raw_vfw");
            }
            else if (par.CodecId != CodecId.Jpeg2000 && FindTag(MkvCodecTags.Mkv, par.CodecId) is { } id)
            {
                Ebml.String(io, MkvId.Codecid, id);
                native = true;
            }
        }

        switch (par.CodecType)
        {
            case MediaType.Video:
                _haveVideo = true;
                Ebml.UInt(io, MkvId.Tracktype, video);
                var rate = st.AvgFrameRate is { Num: > 0, Den: > 0 } ? st.AvgFrameRate : st.RealFrameRate;
                if (rate is { Num: > 0, Den: > 0 }) DefaultDuration(t, io, rate.Invert());
                bool noVfw = RiffTags.GetTag(RiffTags.Video, par.CodecId) == 0 && par.CodecId != CodecId.Rawvideo;
                if (!native && RiffTags.GetTag(IsomTables.VideoTags, par.CodecId) != 0 && (noVfw || par.CodecId is CodecId.Svq1 or CodecId.Svq3 or CodecId.Cinepak))
                {
                    qt = true;
                    Ebml.String(io, MkvId.Codecid, "V_QUICKTIME");
                }
                else if (!native)
                {
                    Ebml.String(io, MkvId.Codecid, "V_MS/VFW/FOURCC");
                    t.WriteDts = true;
                    AvoidNegativeTsUsePts = false;
                }
                WriteVideo(io, st);
                break;
            case MediaType.Audio:
                int rateHz = par.SampleRate, output = 0;
                if (par.InitialPadding != 0)
                {
                    long delay = MathUtil.RescaleQ(par.InitialPadding, new(1, par.SampleRate), s_ns);
                    if (delay < 0) throw SharpFFException.InvalidArgument("Initial padding is invalid");
                    Ebml.UInt(io, MkvId.Codecdelay, (ulong)delay);
                    t.TsOffset = MathUtil.RescaleQ(par.InitialPadding, new(1, par.SampleRate), st.TimeBase);
                    st.LowestTsAllowed = -t.TsOffset;
                }
                if (par.CodecId == CodecId.Opus) Ebml.UInt(io, MkvId.Seekpreroll, 80000000);
                else if (par.CodecId == CodecId.Aac) output = AacSampleRates(par.ExtraData, ref rateHz);
                Ebml.UInt(io, MkvId.Tracktype, audio);
                int samples = AudioUtil.FrameDuration(par, 0);
                if (samples == 0) samples = par.FrameSize;
                if (samples != 0) DefaultDuration(t, io, new(samples, par.SampleRate));
                if (!native) Ebml.String(io, MkvId.Codecid, "A_MS/ACM");
                var info = Ebml.StartMaster(io, MkvId.Trackaudio, 6 + 4 * 9);
                Ebml.UInt(io, MkvId.Audiochannels, (ulong)par.ChannelLayout.Channels);
                t.SampleRateOffset = io.Position;
                Ebml.Float(io, MkvId.Audiosamplingfreq, rateHz);
                if (output != 0) Ebml.Float(io, MkvId.Audiooutsamplingfreq, output);
                int depth = AudioUtil.BitsPerSample(par.CodecId);
                if (depth == 0 && par.CodecId != CodecId.Adpcm_g726) depth = par.BitsPerRawSample != 0 ? par.BitsPerRawSample : par.SampleFormat == SampleFormat.None ? 0 : par.SampleFormat.BytesPerSample * 8;
                if (depth == 0) depth = par.BitsPerCodedSample;
                if (depth != 0) Ebml.UInt(io, MkvId.Audiobitdepth, (ulong)depth);
                Ebml.EndMaster(io, info);
                break;
            case MediaType.Subtitle:
                if (!native) throw new SharpFFException(ErrorCode.NotImplemented, $"Subtitle codec {CodecDescriptors.GetName(par.CodecId)} is not supported.");
                if (!webm && (disp & Disposition.Descriptions) != 0) Ebml.UInt(io, MkvId.Trackflagtextdescriptions, 1);
                Ebml.UInt(io, MkvId.Tracktype, (ulong)subType);
                break;
            default: throw SharpFFException.InvalidArgument("Only audio, video, and subtitles are supported for Matroska.");
        }

        WriteBlockAdditionMapping(io, par, t);
        if (!webm || par.CodecId != CodecId.Webvtt)
        {
            t.CodecPrivateOffset = io.Position;
            int reserve = AssembleCodecPrivate(par, par.ExtraData, native, qt);
            t.CodecPrivateSize = _tmp.Data.Length + reserve;
            PutCodecPrivate(io, t.CodecPrivateSize, _tmp.Data);
            _tmp.Reset();
        }
        Ebml.EndMaster(io, master);
    }

    /// <summary>get_aac_sample_rates. Returns the output sample rate.</summary>
    private int AacSampleRates(ReadOnlySpan<byte> extradata, ref int sampleRate)
    {
        if (!Mpeg4AudioConfig.TryParse(extradata, true, out var cfg))
        {
            if (extradata.Length > 0 || !_seekable) throw SharpFFException.InvalidArgument("Error parsing AAC extradata, unable to determine samplerate.");
            return sampleRate; // comes with the first packet
        }
        sampleRate = cfg.SampleRate;
        return cfg.ExtSampleRate;
    }

    // CodecPrivate

    /// <summary>mkv_assemble_codecprivate into _tmp; returns the number of bytes to reserve for later.</summary>
    private int AssembleCodecPrivate(CodecParameters par, ReadOnlySpan<byte> ex, bool native, bool qt)
    {
        var io = _tmp.IO;
        if (native) return NativeCodecPrivate(io, par, ex);
        if (par.CodecType == MediaType.Video)
        {
            if (qt)
            {
                if (par.CodecTag == 0) par.CodecTag = RiffTags.GetTag(IsomTables.VideoTags, par.CodecId);
                if (RiffTags.GetId(IsomTables.VideoTags, par.CodecTag) == par.CodecId
                    && (ex.Length < 8 || RiffTags.GetId(IsomTables.VideoTags, BinaryPrimitives.ReadUInt32LittleEndian(ex[4..])) != par.CodecId))
                {
                    io.WriteU32BE((uint)(0x5a + ex.Length));
                    io.WriteU32LE(par.CodecTag);
                    Ebml.Fill(io, 0, 0x5a - 8);
                }
                io.Write(ex);
                return 0;
            }
            if (par.CodecTag == 0) par.CodecTag = RiffTags.GetTag(RiffTags.Video, par.CodecId);
            if (par.CodecTag == 0 && par.CodecId != CodecId.Rawvideo) throw SharpFFException.InvalidArgument($"No bmp codec tag found for codec {CodecDescriptors.GetName(par.CodecId)}");
            RiffWriter.WriteBmpHeader(io, par, false, false, Options.GetInt("flipped_raw_rgb", 0) != 0);
        }
        else if (par.CodecType == MediaType.Audio)
        {
            uint tag = RiffTags.GetTag(RiffTags.Audio, par.CodecId);
            if (tag == 0) throw SharpFFException.InvalidArgument($"No wav codec tag found for codec {CodecDescriptors.GetName(par.CodecId)}");
            if (par.CodecTag == 0) par.CodecTag = tag;
            RiffWriter.WriteWavHeader(io, par, WavHeaderFlags.ForceWaveFormatEx);
        }
        return 0;
    }

    private int NativeCodecPrivate(IOWriter io, CodecParameters par, ReadOnlySpan<byte> ex)
    {
        switch (par.CodecId)
        {
            case CodecId.Vorbis or CodecId.Theora:
                Span<Range> h = stackalloc Range[3];
                if (!Xiph.SplitHeaders(ex, par.CodecId == CodecId.Vorbis ? 30 : 42, h)) throw SharpFFException.InvalidData("Extradata corrupt.");
                io.WriteByte(2);
                for (int i = 0; i < 2; i++)
                {
                    int n = ex[h[i]].Length;
                    Ebml.Fill(io, 255, n / 255);
                    io.WriteByte((byte)(n % 255));
                }
                foreach (var r in h) io.Write(ex[r]);
                break;
            case CodecId.Av1:
                if (ex.Length == 0) return Av1Reserve;
                Av1Obus.WriteAv1C(io, ex, true);
                break;
            case CodecId.Flac when !webm: WriteFlacPrivate(io, par, ex); break;
            case CodecId.Wavpack when !webm:
                if (ex.Length == 2) io.Write(ex);
                else io.WriteU16LE(0x410);
                break;
            case CodecId.H264 when !webm: NalUnits.WriteAvcC(io, ex); break;
            case CodecId.Hevc when !webm: HevcConfig.Write(io, ex, false); break;
            case CodecId.Vvc when !webm: VvcConfig.Write(io, ex, false); break;
            case CodecId.Alac when !webm:
                if (ex.Length < 36) throw SharpFFException.InvalidData("Invalid extradata found, ALAC expects a 36-byte QuickTime atom.");
                io.Write(ex[12..]);
                break;
            case CodecId.Aac when !webm:
                if (ex.Length == 0) return AacReserve;
                io.Write(ex);
                break;
            case CodecId.Arib_caption when !webm:
                io.Write(par.Profile switch { 0 => [0x30, 0, 8], 1 => [0x87, 0, 0x12], _ => throw SharpFFException.InvalidData("Unset/unknown ARIB caption profile") });
                break;
            case CodecId.Prores when !webm && RiffTags.GetId(IsomTables.VideoTags, par.CodecTag) == CodecId.Prores: io.WriteU32LE(par.CodecTag); break;
            case CodecId.Tta: break;
            default: io.Write(ex); break;
        }
        return 0;
    }

    /// <summary>put_flac_codecpriv.</summary>
    internal static void WriteFlacPrivate(IOWriter io, CodecParameters par, ReadOnlySpan<byte> ex)
    {
        ulong mask = par.ChannelLayout.Order == ChannelOrder.Native ? par.ChannelLayout.Mask : 0;
        bool comment = par.ChannelLayout.Order == ChannelOrder.Native && (mask & ~0x3ffffUL) == 0 && mask is not (0x4 or 0x3 or 0x7 or 0x33 or 0x607 or 0x60f or 0x70f or 0x63f);
        if (ex.Length < 34) throw SharpFFException.InvalidData("FLAC extradata too short");
        io.Write("fLaC"u8);
        io.WriteU32BE(comment ? 0x22u : 0x80000022u);
        io.Write(ex[..34]);
        if (!comment) return;
        string s = "WAVEFORMATEXTENSIBLE_CHANNEL_MASK=0x" + mask.ToString("x", CultureInfo.InvariantCulture);
        io.WriteByte(0x84);
        io.WriteU24BE((uint)(4 + 4 + 4 + 4 + s.Length));
        io.WriteU32LE(4);
        io.WriteTag("Lavf");
        io.WriteU32LE(1);
        io.WriteU32LE((uint)s.Length);
        io.WriteTag(s);
    }

    private static void PutCodecPrivate(IOWriter io, int maxSize, ReadOnlySpan<byte> d)
    {
        if (maxSize == 0) return;
        int total = 2 + Ebml.LengthSize((ulong)maxSize) + maxSize, used = 0;
        if (d.Length > 0)
        {
            int lengthSize = Ebml.LengthSize((ulong)d.Length);
            used = 2 + lengthSize + d.Length;
            if (used + 1 == total)
            {   // a void element cannot take a single byte
                lengthSize++;
                used++;
            }
            Ebml.Id(io, MkvId.Codecprivate);
            Ebml.Length(io, (ulong)d.Length, lengthSize);
            io.Write(d);
        }
        if (used < total) Ebml.Void(io, total - used);
    }

    /// <summary>mkv_update_codecprivate.</summary>
    private void UpdateCodecPrivate(byte[] ex, CodecParameters par, IOWriter io, Track t, int alternativeSize)
    {
        try { AssembleCodecPrivate(par, ex, true, false); }
        catch
        {
            _tmp.Reset();
            throw;
        }
        var d = _tmp.Data;
        if (d.Length > t.CodecPrivateSize)
        {
            if (alternativeSize == 0)
            {
                _tmp.Reset();
                throw SharpFFException.InvalidData("no space for the new extradata");
            }
            d = d[..alternativeSize];
        }
        io.Seek(t.CodecPrivateOffset);
        PutCodecPrivate(io, t.CodecPrivateSize, d);
        _tmp.Reset();
        if (par.ExtraData.Length == 0) par.ExtraData = ex;
    }

    private void WriteBlockAdditionMapping(IOWriter io, CodecParameters par, Track t)
    {
        if (_seekable)
        {
            t.MappingOffset = io.Position;
            Ebml.UInt(io, MkvId.Trackmaxblkaddid, 0);
            if (par.CodecType == MediaType.Video) Ebml.Void(io, 3 + 4 + 4);
        }
        if (Side(par, PacketSideDataType.DoviConf) is not { Length: >= 9 } dovi) return;
        if (dovi[2] <= 10)
        {
            Mapping("Dolby Vision configuration", dovi[2] > 7 ? 0x64767643u : 0x64766343u, DoviRecord(dovi));
        }
        if (Side(par, PacketSideDataType.HevcConf) is not { } hvc) return;
        Mapping("HEVC enhancement-layer configuration", 0x68766345, hvc);
        t.MaxBlockAddId = Math.Max(t.MaxBlockAddId, 1);

        void Mapping(string name, uint type, byte[] d)
        {
            var m = Ebml.StartMaster(io, MkvId.Trackblkaddmapping, (ulong)(2 + 1 + name.Length + 2 + 1 + 4 + 2 + Ebml.LengthSize((ulong)d.Length) + d.Length));
            Ebml.String(io, MkvId.Blkaddidname, name);
            Ebml.UInt(io, MkvId.Blkaddidtype, type);
            Ebml.Binary(io, MkvId.Blkaddidextradata, d);
            Ebml.EndMaster(io, m);
        }
    }

    /// <summary>ff_isom_put_dvcc_dvvc.</summary>
    internal static byte[] DoviRecord(ReadOnlySpan<byte> c)
    {
        var d = new byte[24];
        int v = (c[2] & 0x7f) << 9 | (c[3] & 0x3f) << 3 | (c[4] != 0 ? 4 : 0) | (c[5] != 0 ? 2 : 0) | (c[6] != 0 ? 1 : 0);
        (d[0], d[1], d[2], d[3], d[4]) = (c[0], c[1], (byte)(v >> 8), (byte)v, (byte)((c[7] & 15) << 4 | (c[8] & 3) << 2));
        return d;
    }

    // Video

    internal static byte[]? Side(CodecParameters par, int type)
    {
        foreach (var s in par.SideData) if (s.Type == type) return s.Data;
        return null;
    }

    private void WriteVideo(IOWriter io, MediaStream st)
    {
        var par = st.Par;
        long w = par.Width, h = par.Height;
        var e = _tree;
        e.Open(MkvId.Trackvideo);
        e.UInt(MkvId.Videopixelwidth, (ulong)w);
        e.UInt(MkvId.Videopixelheight, (ulong)h);
        if (par.FieldOrder == FieldOrder.Progressive) e.UInt(MkvId.Videoflaginterlaced, 2);
        else if (par.FieldOrder != FieldOrder.Unknown)
        {
            e.UInt(MkvId.Videoflaginterlaced, 1);
            if (!webm) e.UInt(MkvId.Videofieldorder, par.FieldOrder switch { FieldOrder.TT => 1u, FieldOrder.BB => 6, FieldOrder.TB => 9, _ => 14 });
        }
        var (wDiv, hDiv) = WriteStereoMode(st);
        if (par.CodecId is CodecId.Vp8 or CodecId.Vp9
            && (par.PixelFormat != PixelFormat.None && PixelFormats.Get(par.PixelFormat).Has(PixFmtFlags.Alpha)
                || (Meta.Get(st.Metadata, "alpha_mode") ?? Meta.Get(Metadata, "alpha_mode")) is { } alpha && ParseInt(alpha) != 0)) e.UInt(MkvId.Videoalphamode, 1);
        if (Side(par, PacketSideDataType.FrameCropping) is { Length: 16 } crop)
        {
            uint top = Get(crop, 0), bottom = Get(crop, 1), left = Get(crop, 2), right = Get(crop, 3);
            if ((long)left + right >= w || (long)top + bottom >= h) throw SharpFFException.InvalidArgument("Invalid cropping dimensions in stream side data");
            if (bottom != 0) e.UInt(MkvId.Videopixelcropb, bottom);
            if (top != 0) e.UInt(MkvId.Videopixelcropt, top);
            if (left != 0) e.UInt(MkvId.Videopixelcropl, left);
            if (right != 0) e.UInt(MkvId.Videopixelcropr, right);
            w -= left + right;
            h -= top + bottom;
        }
        bool divided = wDiv != 1 || hDiv != 1;
        var sar = st.SampleAspectRatio;
        if (sar.Num != 0)
        {
            long dw = MathUtil.Rescale(w, sar.Num, sar.Den);
            if (dw > int.MaxValue) throw SharpFFException.InvalidArgument("Overflow in display width");
            if (divided || dw != w && webm) Display(dw / wDiv, h / hDiv);
            else if (dw != w)
            {
                var dar = Rational.Reduce(w * sar.Num, h * sar.Den, 1024 * 1024);
                Display(dar.Num, dar.Den);
                e.UInt(MkvId.Videodisplayunit, 3);
            }
        }
        else if (divided) Display(w / wDiv, h / hDiv);
        else if (!webm) e.UInt(MkvId.Videodisplayunit, 4);
        if (par.CodecId == CodecId.Rawvideo) e.Binary(MkvId.Videocolorspace, BitConverter.GetBytes(par.CodecTag));
        WriteColor(par);
        WriteProjection(par);
        e.Write(io);

        void Display(long dw, long dh)
        {
            e.UInt(MkvId.Videodisplaywidth, (ulong)dw);
            e.UInt(MkvId.Videodisplayheight, (ulong)dh);
        }
    }

    private static uint Get(byte[] d, int i) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(i * 4));
    private static double GetQ(byte[] d, int i) => (double)(int)Get(d, i * 2) / (int)Get(d, i * 2 + 1);

    /// <summary>strtol(s, NULL, 0) for the numbers that occur in tags.</summary>
    private static long ParseInt(string s)
    {
        int n = s.AsSpan().TrimStart().IndexOfAnyExceptInRange('0', '9');
        var t = s.AsSpan().TrimStart();
        return long.TryParse(n < 0 ? t : t[..n], NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : 0;
    }

    /// <summary>mkv_write_stereo_mode; returns the divisors of the display size.</summary>
    private (int W, int H) WriteStereoMode(MediaStream st)
    {
        int mode;
        if ((Meta.Get(st.Metadata, "stereo_mode") ?? Meta.Get(Metadata, "stereo_mode")) is { } tag)
        {
            mode = Array.IndexOf(MkvCodecTags.StereoModes, tag);
            if (mode < 0) mode = ParseInt(tag) is >= 0 and < 15 and var n ? (int)n : throw SharpFFException.InvalidArgument("The specified stereo mode is not valid.");
        }
        else
        {
            if (Side(st.Par, PacketSideDataType.Stereo3d) is not { Length: >= 8 } d) return (1, 1);
            int type = (int)Get(d, 0);
            bool invert = (Get(d, 1) & 1) != 0;
            mode = Array.FindLastIndex(MkvCodecTags.Stereo3D, x => x.Type == type && x.Invert == invert);
            if (mode < 0) return (1, 1);
        }
        var m = MkvCodecTags.Stereo3D[mode];
        // like C, this tests all modes from this one on
        if (webm && !Array.Exists(MkvCodecTags.Stereo3D[mode..], static x => x.WebM)) throw SharpFFException.InvalidArgument("The specified stereo mode is not valid for WebM.");
        _tree.UInt(MkvId.Videostereomode, (ulong)mode);
        return (m.HalfWidth ? 2 : 1, m.HalfHeight ? 2 : 1);
    }

    private void WriteColor(CodecParameters par)
    {
        var e = _tree;
        e.Open(MkvId.Videocolor);
        if (par.ColorTransfer is not 2 and < 19) e.UInt(MkvId.Videocolortransfercharacteristics, (ulong)par.ColorTransfer);
        if (par.ColorSpace is not 2 and < 18) e.UInt(MkvId.Videocolormatrixcoeff, (ulong)par.ColorSpace);
        if (par.ColorPrimaries is not 2 and < 23) e.UInt(MkvId.Videocolorprimaries, (ulong)par.ColorPrimaries);
        if (par.ColorRange != ColorRange.Unspecified) e.UInt(MkvId.Videocolorrange, (ulong)par.ColorRange);
        if (par.ChromaLocation is > 0 and <= 4)
        {
            int p = par.ChromaLocation - 1;
            e.UInt(MkvId.Videocolorchromasitinghorz, (ulong)((p & 1) + 1));
            e.UInt(MkvId.Videocolorchromasitingvert, (ulong)((p >> 1 ^ (p < 4 ? 1 : 0)) + 1));
        }
        if (Side(par, PacketSideDataType.ContentLightLevel) is { Length: >= 8 } cll)
        {
            e.UInt(MkvId.Videocolormaxcll, Get(cll, 0));
            e.UInt(MkvId.Videocolormaxfall, Get(cll, 1));
        }
        if (Side(par, PacketSideDataType.MasteringDisplayMetadata) is { Length: >= 88 } md)
        {
            e.Open(MkvId.Videocolormasteringmeta);
            if (Get(md, 20) != 0)
            {
                ReadOnlySpan<uint> ids = [MkvId.VideocolorRx, MkvId.VideocolorRy, MkvId.VideocolorGx, MkvId.VideocolorGy, MkvId.VideocolorBx, MkvId.VideocolorBy, MkvId.VideocolorWhitex, MkvId.VideocolorWhitey];
                for (int i = 0; i < 8; i++) e.Float(ids[i], GetQ(md, i));
            }
            if (Get(md, 21) != 0)
            {
                e.Float(MkvId.VideocolorLuminancemax, GetQ(md, 9));
                e.Float(MkvId.VideocolorLuminancemin, GetQ(md, 8));
            }
            e.CloseOrDiscard();
        }
        e.CloseOrDiscard();
    }

    private void WriteProjection(CodecParameters par)
    {
        double yaw = 0, pitch = 0, roll = 0;
        var e = _tree;
        e.Open(MkvId.Videoprojection);
        if (Side(par, PacketSideDataType.Spherical) is { Length: >= 36 } s && Get(s, 0) is 0 or 1 or 2)
        {
            uint type = Get(s, 0);
            var d = new byte[type == 1 ? 12 : 20];
            if (type == 1) BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(8), Get(s, 8));
            else if (type == 2)
            {   // top, bottom, left, right
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), Get(s, 5));
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(8), Get(s, 7));
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(12), Get(s, 4));
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(16), Get(s, 6));
            }
            e.UInt(MkvId.Videoprojectiontype, type == 1 ? 2u : 1);
            e.Binary(MkvId.Videoprojectionprivate, d);
            (yaw, pitch, roll) = ((int)Get(s, 1) / 65536.0, (int)Get(s, 2) / 65536.0, (int)Get(s, 3) / 65536.0);
        }
        else if (Side(par, PacketSideDataType.Displaymatrix) is { Length: >= 36 } m) Rotation(m, ref yaw, ref roll);
        if (yaw != 0) e.Float(MkvId.Videoprojectionposeyaw, yaw);
        if (pitch != 0) e.Float(MkvId.Videoprojectionposepitch, pitch);
        if (roll != 0) e.Float(MkvId.Videoprojectionposeroll, roll);
        e.CloseOrDiscard();
    }

    /// <summary>mkv_handle_rotation: only rotations with an optional horizontal flip.</summary>
    private static void Rotation(byte[] m, ref double yaw, ref double roll)
    {
        long a = (int)Get(m, 0), b = (int)Get(m, 1), c = (int)Get(m, 3), d = (int)Get(m, 4);
        bool affine = Get(m, 2) == 0 && Get(m, 5) == 0 && (a != 0 || b != 0);
        if (affine && a == d && -b == c) yaw = 0;
        else if (affine && -a == d && b == c) yaw = 180;
        else return;
        roll = 180 / Math.PI * Math.Atan2(c, d);
    }
}
