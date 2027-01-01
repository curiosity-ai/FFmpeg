// Port of the packet writing of libavformat/movenc.c, of ff_mov_packet_samples in libavformat/isom.c and of libavformat/rawutils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics.Tensors;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Codec.Pcm;
using SharpFF.Codec.Vorbis;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        if (Has(MovFlags.EmptyMoov)) return null;
        if (st.Par.CodecId == CodecId.Aac && IsAdts(pkt.Data)) return new AdtsToAscFilter(st.Par);
        return st.Par.CodecId == CodecId.Vp9 ? new Vp9SuperframeFilter() : null;
    }

    private static bool IsAdts(ReadOnlySpan<byte> d) => d.Length > 2 && d[0] == 0xFF && (d[1] & 0xF0) == 0xF0;

    /// <summary>mov_packet_uses_stbl.</summary>
    private bool UsesStbl => !Has(MovFlags.Fragment) || Has(MovFlags.HybridFragmented) || !_moovWritten && !Has(MovFlags.EmptyMoov);

    /// <summary>mov_write_packet.</summary>
    public override void WritePacket(Packet pkt)
    {
        if (_flushError is not null) throw _flushError;
        var t = _streamTracks[pkt.StreamIndex];
        if (t.Par.CodecId == CodecId.Timed_id3)
        {
            WriteEventMessage(pkt, t.St!);
            return;
        }
        var par = t.Par;
        if (pkt.Size != 0 && par.CodecId is CodecId.Amr_nb or CodecId.Amr_wb) CheckAmr(par.CodecId, pkt.Data);
        if (t.Iamf is { } iamf)
        {
            if (iamf.Add(pkt, Streams[pkt.StreamIndex]) is not { } sample) return;
            pkt = sample;
        }
        if (t.Cover is not null)
        {
            if (t.Frames == 1) Log.Warn($"Got more than one picture in stream {pkt.StreamIndex}, ignoring.");
            if (t.Frames++ == 0) t.Cover.Ref(pkt);
            return;
        }
        if (pkt.Size != 0)
        {
            for (int i = 0; i < _tracks.Count; i++) if (_tracks[i].Par.CodecId == CodecId.Mov_text && pkt.Dts != FFConst.NoPts) EndSubtitles(i, pkt);
            if (t.Mode == Mode.Mov && par.CodecType == MediaType.Video)
            {
                int reshuffled = t.UnalignedRgb ? Reshuffle(par, pkt, out var restore) : NoRestore(out restore);
                if (par.PixelFormat == PixelFormat.Pal8 && !t.PaletteDone) t.PaletteDone = GetPalette(pkt, reshuffled == 2 ? restore : default, t.Palette);
                else if (par.CodecId == CodecId.Rawvideo && par.PixelFormat is PixelFormat.Gray or PixelFormat.Monob)
                {
                    if (reshuffled != 0) TensorPrimitives.OnesComplement(_pkt.Data, _pkt.Data);
                    else
                    {
                        var d = _pkt.Alloc(pkt.Size);
                        _pkt.CopyProps(pkt);
                        TensorPrimitives.OnesComplement(pkt.Data, d);
                        reshuffled = 1;
                    }
                }
                if (reshuffled != 0)
                {
                    _pkt.StreamIndex = pkt.StreamIndex;
                    WriteSingle(_pkt);
                    _pkt.Unref();
                    t.Frames++;
                    return;
                }
            }
        }
        WriteSingle(pkt);
        t.Frames++;
    }

    private static int NoRestore(out ReadOnlySpan<byte> palette)
    {
        palette = default;
        return 0;
    }

    /// <summary>ff_reshuffle_raw_rgb: rows aligned to 16 bits, into _pkt. 0 = unchanged, 2 = the source ends with a palette.</summary>
    private int Reshuffle(CodecParameters par, Packet pkt, out ReadOnlySpan<byte> palette)
    {
        palette = default;
        long bpc = par.BitsPerCodedSample != 15 ? par.BitsPerCodedSample : 16, min = par.Width * bpc + 7 >> 3, wanted = (par.Width * bpc + 15 >> 4) * 2;
        if (par.Height <= 0 || min <= 0 || wanted <= 0 || wanted * par.Height > int.MaxValue - 1024) throw SharpFFException.InvalidArgument("invalid raw video size");
        bool hasPalette = bpc == 8 && pkt.Size == min * par.Height + 1024;
        int size = hasPalette ? (int)min * par.Height : pkt.Size, stride = size / par.Height, copy = (int)Math.Min(wanted, stride);
        if (pkt.Size == wanted * par.Height || size != stride * par.Height) return 0;
        var d = _pkt.Alloc((int)wanted * par.Height);
        _pkt.CopyProps(pkt);
        for (int y = 0; y < par.Height; y++)
        {
            var row = d.Slice(y * (int)wanted, (int)wanted);
            pkt.Data.Slice(y * stride, copy).CopyTo(row);
            row[copy..].Clear();
        }
        if (hasPalette) palette = pkt.Data[^1024..];
        return hasPalette ? 2 : 1;
    }

    /// <summary>ff_get_packet_palette.</summary>
    private static bool GetPalette(Packet pkt, ReadOnlySpan<byte> trailing, uint[] palette)
    {
        var src = trailing;
        if (pkt.GetSideData(PacketSideDataType.Palette) is { } sd) src = sd.Length == 1024 ? sd : throw SharpFFException.InvalidData("Invalid palette side data");
        if (src.IsEmpty) return false;
        for (int i = 0; i < 256; i++) palette[i] = BinaryPrimitives.ReadUInt32LittleEndian(src[(i * 4)..]);
        return true;
    }

    private static ReadOnlySpan<byte> AmrNbSizes => [13, 14, 16, 18, 20, 21, 27, 32, 6, 0, 0, 0, 0, 0, 0, 1];
    private static ReadOnlySpan<byte> AmrWbSizes => [18, 24, 33, 37, 41, 47, 51, 59, 61, 6, 0, 0, 0, 0, 1, 1];

    /// <summary>ff_amr_check_frame_block for one channel.</summary>
    private static void CheckAmr(CodecId id, ReadOnlySpan<byte> d)
    {
        int size = (id == CodecId.Amr_nb ? AmrNbSizes : AmrWbSizes)[d[0] >> 3 & 15];
        if (size == 0 || size > d.Length && id != CodecId.Amr_nb || size < d.Length) throw SharpFFException.InvalidData("Invalid or unsupported AMR packet");
    }

    /// <summary>mov_write_emsg_tag.</summary>
    private void WriteEventMessage(Packet pkt, MediaStream st)
    {
        long pos = Begin(IO, "emsg");
        IO.WriteU32BE(0x1000000); // version and flags
        IO.WriteU32BE((uint)st.TimeBase.Den);
        IO.WriteU64BE((ulong)pkt.Pts);
        IO.WriteU32BE(uint.MaxValue); // duration
        IO.WriteU32BE(0); // id
        IO.Write("https://aomedia.org/emsg/ID3\0\0"u8);
        IO.Write(pkt.Data);
        End(IO, pos);
    }

    /// <summary>Ends the subtitle of a track that a packet with this time follows.</summary>
    private void EndSubtitles(int index, Packet pkt)
    {
        var t = _tracks[index];
        long dts = MathUtil.RescaleQ(pkt.Dts, Streams[pkt.StreamIndex].TimeBase, new(1, (int)t.Timescale));
        if (t.DtsShift != FFConst.NoPts) dts += t.DtsShift;
        long end = t.StartDts != FFConst.NoPts ? t.StartDts + t.TrackDuration : 0;
        for (bool written = false; end < dts; written = true)
        {
            long previous = end;
            bool splitting = false;
            if (!written && (t.Entry == 0 || !t.LastIsSubtitleEnd))
            {
                if (t.StartDts != FFConst.NoPts) end = t.StartDts + t.TrackDuration;
            }
            else if (pkt.StreamIndex == index && dts - end >= int.MaxValue)
            {
                end += int.MaxValue - 1;
                splitting = true;
            }
            else break;
            WriteSubtitleEnd(index, t.DtsShift != FFConst.NoPts ? end - t.DtsShift : end);
            t.LastIsSubtitleEnd = true;
            if (t.StartDts != FFConst.NoPts) end = t.StartDts + t.TrackDuration;
            if (splitting && end <= previous) throw SharpFFException.InvalidData($"Subtitle gap splitting did not advance DTS in stream {index}");
        }
    }

    private void WriteSubtitleEnd(int index, long dts)
    {
        using var end = new Packet();
        end.Alloc(2).Clear();
        (end.Pts, end.Dts, end.StreamIndex) = (dts, dts, index);
        WriteSingle(end);
    }

    /// <summary>check_pkt.</summary>
    private static void CheckPacket(Track t, Packet pkt, bool shifted)
    {
        long previous;
        if (t.Entry != 0) previous = t.Cluster[t.Entry - 1].Dts;
        else if (t.StartDts != FFConst.NoPts && !t.FragDiscont) previous = t.StartDts + t.TrackDuration;
        else (previous, shifted) = (pkt.Dts, true);
        if (t.DtsShift != FFConst.NoPts && !shifted) previous -= t.DtsShift;
        ulong duration = (ulong)(pkt.Dts - previous);
        if (pkt.Dts < previous || duration >= int.MaxValue)
        {
            Log.Warn($"Packet duration: {(long)duration} / dts: {pkt.Dts} in stream {pkt.StreamIndex} is out of range");
            pkt.Dts = previous + 1;
            pkt.Pts = FFConst.NoPts;
        }
        if (pkt.Duration is < 0 or > int.MaxValue) throw SharpFFException.InvalidArgument($"Application provided duration: {pkt.Duration} in stream {pkt.StreamIndex} is invalid");
    }

    /// <summary>mov_get_start_delay: how much later this stream starts than the earliest audio or video stream.</summary>
    private long StartDelay(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        long start = Start(st, pkt.Pts), first = start;
        for (int i = 0; i < Streams.Count; i++)
        {
            var o = Streams[i];
            var t = _streamTracks[i];
            if (i == pkt.StreamIndex || o.Par.CodecType is not (MediaType.Audio or MediaType.Video) || IsCover(o)) continue;
            long pts;
            if (t.StartDts != FFConst.NoPts)
            {
                if (t.StartCts == FFConst.NoPts) continue;
                pts = t.StartDts + t.StartCts;
            }
            else if (PeekQueued?.Invoke(i) is { Pts: not FFConst.NoPts } next) pts = next.Pts;
            else continue;
            first = Math.Min(first, MathUtil.RescaleQ(Start(o, pts), o.TimeBase, st.TimeBase));
        }
        return start - first;

        static long Start(MediaStream st, long pts)
        {
            if (st.Par is { CodecType: MediaType.Audio, InitialPadding: > 0, SampleRate: > 0 } p) pts += MathUtil.RescaleQ(p.InitialPadding, new(1, p.SampleRate), st.TimeBase);
            return Math.Max(pts, 0);
        }
    }

    /// <summary>mov_write_single_packet.</summary>
    private void WriteSingle(Packet pkt)
    {
        var t = _streamTracks[pkt.StreamIndex];
        var par = t.Par;
        CheckPacket(t, pkt, false);
        if (Has(MovFlags.FragDiscont))
        {
            foreach (var x in _streamTracks) x.FragDiscont = true;
            _flags &= ~MovFlags.FragDiscont;
        }
        if (Has(MovFlags.NegativeCtsOffsets))
        {
            if (t.DtsShift == FFConst.NoPts)
            {
                t.DtsShift = pkt.Pts - pkt.Dts;
                if (_useEditList == 0 && !Has(MovFlags.Fragment) && AvoidNegativeTs != 2 && par.CodecType == MediaType.Video && StartDelay(pkt) is < int.MaxValue / 2 and var delay)
                {
                    t.StartDelay = delay;
                    t.DtsShift -= delay;
                }
            }
            pkt.Dts += t.DtsShift;
        }
        if (par.CodecId is CodecId.Mp4als or CodecId.Aac or CodecId.Av1 or CodecId.Flac && pkt.SideData is not null
            && pkt.GetSideData(PacketSideDataType.NewExtradata) is { Length: > 0 } side && (pkt.Size == 0 || t.Vos.Length == 0)) t.ExtraData[t.StsdIndex] = side;
        if (pkt.Size == 0)
        {
            if (t.StartDts == FFConst.NoPts && t.FragDiscont)
            {
                t.StartDts = pkt.Dts;
                t.StartDtsExplicit = true;
                t.StartCts = pkt.Pts != FFConst.NoPts ? pkt.Pts - pkt.Dts : 0;
                t.DtsShiftFinal |= pkt.Pts != FFConst.NoPts;
            }
            return;
        }
        if (Has(MovFlags.Fragment))
        {
            long duration = t.Entry != 0 ? MathUtil.RescaleQ(pkt.Dts - t.Cluster[0].Dts, Streams[pkt.StreamIndex].TimeBase, new(1, 1000000)) : 0;
            if ((_maxFragmentDuration != 0 && duration >= _maxFragmentDuration || _maxFragmentSize != 0 && _mdatSize + pkt.Size >= _maxFragmentSize
                || Has(MovFlags.FragKeyframe) && par.CodecType == MediaType.Video && t.Entry != 0 && pkt.IsKey || Has(MovFlags.FragEveryFrame)) && duration >= _minFragmentDuration)
            {
                long shift = t.DtsShift;
                if (t.Entry != 0 && !t.EndTrimmed)
                {
                    SetEnd(t, pkt.Pts, pkt.Dts, pkt.Flags);
                    t.EndReliable = true;
                }
                AutoFlush(false, false);
                if (shift != FFConst.NoPts) pkt.Dts += t.DtsShift - shift;
            }
        }
        WriteSample(t, pkt);
    }

    /// <summary>The track lasts until the packet that follows it.</summary>
    private static void SetEnd(Track t, long pts, long dts, PacketFlags flags)
    {
        t.TrackDuration = dts - t.StartDts;
        t.EndPts = pts != FFConst.NoPts ? pts : dts;
        if ((flags & PacketFlags.Discard) == 0) t.ElstEndPts = t.EndPts;
    }

    /// <summary>mov_cts_out_of_range.</summary>
    private bool CtsOutOfRange(Packet pkt)
    {
        if (pkt.Pts == FFConst.NoPts) return false;
        long d = Has(MovFlags.NegativeCtsOffsets) ? pkt.Pts - pkt.Dts : pkt.Dts - pkt.Pts;
        return d != (int)d;
    }

    /// <summary>mov_drop_start_delay.</summary>
    private static void DropStartDelay(Track t, Packet pkt)
    {
        long delay = t.StartDelay;
        if (delay == 0) return;
        foreach (ref var e in t.Entries)
        {
            e.Dts += delay;
            e.Cts -= (int)delay;
        }
        if (t.StartDts != FFConst.NoPts) t.StartDts += delay;
        if (t.StartCts != FFConst.NoPts) t.StartCts -= delay;
        t.DtsShift += delay;
        t.StartDelay = 0;
        pkt.Dts += delay;
        Log.Warn($"Composition offsets too large, dropping the start delay of stream {pkt.StreamIndex}");
    }

    /// <summary>ff_mov_write_packet.</summary>
    private void WriteSample(Track t, Packet pkt)
    {
        var par = t.Par;
        var id = par.CodecId;
        CheckPacket(t, pkt, true);
        if (CtsOutOfRange(pkt)) DropStartDelay(t, pkt);
        if (CtsOutOfRange(pkt)) throw SharpFFException.NotSupported("pts/dts pair unsupported");
        if (id == CodecId.Dvvideo && par.Height == 720 && t.Entry == 0 && !_moovWritten && t.Mode == Mode.Mov && _strict >= 0
            && (t.Tag == Fcc("dvhq") || t.Tag == Fcc("dvhp") || t.Tag == Fcc("dvh4")) && pkt.Size > 80 * 5 + 48 + 3 && (pkt.Data[80 * 5 + 48 + 3] & 0x1f) == 0x18)
        {
            if (pkt.Data[3] >> 7 != 0) t.Tag = Fcc("dvhq");
            else if (t.Tag != Fcc("dvh4")) t.Tag = Fcc("dvhp");
        }

        var pb = IO;
        if (Has(MovFlags.Fragment))
        {
            if (_moovWritten || Has(MovFlags.EmptyMoov))
            {
                if (_fragInterleave != 0 && _fragmentNumber > 0 && t.Entry - t.EntriesFlushed >= _fragInterleave) FlushInterleaved(t);
                pb = (t.Mdat ??= new()).IO;
            }
            else pb = (_mdat ??= new()).IO;
        }
        else if (_mode == Mode.Avif) pb = (_mdat ??= new()).IO;

        int size = pkt.Size, samples = 1;
        long coded = 0;
        if (id is CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav)
        {
            int blocks = size / t.SampleSize;
            if (size == 0 || size != blocks * t.SampleSize) throw SharpFFException.InvalidData($"Packet size {size} is not a multiple of the block align {t.SampleSize}");
            coded = (long)blocks * par.FrameSize;
            if (par.FrameSize <= 0 || coded > int.MaxValue) throw SharpFFException.InvalidData("invalid frame size");
            samples = (int)coded;
        }
        else if (t.SampleSize != 0) samples = size / t.SampleSize;
        if (samples < 1) throw SharpFFException.NotSupported("fatal error, input packet contains no samples");

        if (t.ExtraData[0].Length == 0)
        {
            if (par.ExtraData.Length > 0 && !IsAvci(t.Tag) && id != CodecId.Dnxhd) t.ExtraData[0] = par.ExtraData;
            else if (id is CodecId.Dnxhd or CodecId.H264 or CodecId.Hevc or CodecId.Vvc or CodecId.Vp9 or CodecId.Evc or CodecId.Lcevc or CodecId.Truehd && !IsAvci(t.Tag)) t.ExtraData[0] = pkt.Data.ToArray();
        }
        int previousStsd = t.StsdIndex;
        if (size != 0 && pkt.SideData is not null && pkt.GetSideData(PacketSideDataType.NewExtradata) is { Length: > 0 } extra)
        {
            t.StsdIndex = t.ExtraData.FindIndex(x => x.AsSpan().SequenceEqual(extra));
            if (t.StsdIndex < 0)
            {
                t.StsdIndex = t.ExtraData.Count;
                t.ExtraData.Add(extra);
            }
        }

        long next = pkt.Dts - t.StartDts;
        if (t.EndTrimmed && next > t.TrackDuration)
        {
            t.FragDiscont = true;
            if (t.Entry != 0 && !UsesStbl) AutoFlush(true, false);
        }
        else if (t.Entry != 0 && t.EndTrimmed && next == t.TrackDuration) t.Cluster[t.Entry - 1].Flags |= EndTrun;

        if (id == CodecId.Vorbis && (t.SampleCount == 0 || previousStsd != t.StsdIndex)) t.Vorbis = VorbisPacketParser.Create(t.Vos);
        if (id == CodecId.Aac && IsAdts(pkt.Data))
        {
            if (t.Frames == 0) throw new SharpFFException(ErrorCode.Failed, "Malformed AAC bitstream detected: use the audio bitstream filter 'aac_adtstoasc' to fix it ('-bsf:a aac_adtstoasc' option with ffmpeg)");
            Log.Warn("aac bitstream error");
        }

        var vos = t.Vos;
        if (id == CodecId.H264 && vos.Length > 0 && vos[0] != 1 && !IsAvci(t.Tag)
            || id is CodecId.Hevc or CodecId.Vvc && vos.Length > 6 && NalUnits.HasStartCode(vos) || id == CodecId.Lcevc && vos.Length > 0 && vos[0] != 1)
        {
            size = NalUnits.Split(pkt.Data, _nals);
            if (t.Encryption is { Parses: true } parsed) size = parsed.WriteParsed(pb, pkt, id == CodecId.Hevc && t.Tag == Fcc("hvc1"));
            else if (t.Encryption is { } enc) enc.WriteAnnexB(pb, pkt.Data, _nals);
            else if (id == CodecId.Hevc && t.Tag == Fcc("hvc1"))
            {
                // the parameter sets are in the configuration record only
                size = 0;
                foreach (var r in _nals)
                {
                    var nal = pkt.Data[r];
                    if ((nal[0] >> 1 & 0x3f) is >= 32 and <= 34) continue;
                    pb.WriteU32BE((uint)nal.Length);
                    pb.Write(nal);
                    size += 4 + nal.Length;
                }
            }
            else NalUnits.Write(pb, pkt.Data, _nals);
        }
        else if (id == CodecId.Av1 && t.Encryption is null)
        {
            size = Av1Obus.Filter(pb, pkt.Data);
            if (_mode == Mode.Avif && _itemSizes[pkt.StreamIndex] == 0) _itemSizes[pkt.StreamIndex] = (uint)size;
        }
        else if (id == CodecId.Apv)
        {
            (t.Apv ??= new()).Add(pkt.Data);
            pb.WriteU32BE((uint)size);
            pb.Write(pkt.Data);
            size += 4;
        }
        else if (id is CodecId.Ac3 or CodecId.Eac3)
        {
            if (!HandleEac3(pkt, t)) return;
            size = pkt.Size;
            if (t.Encryption is { } enc) enc.WritePacket(pb, pkt.Data);
            else pb.Write(pkt.Data);
        }
        else if (id == CodecId.Eia_608)
        {
            var d = pkt.Data;
            size = 8;
            for (int i = 0; i < d.Length; i += 3) if (d[i] == 0xFC) size += 2;
            pb.WriteU32BE((uint)size);
            pb.WriteTag("cdat");
            for (int i = 0; i + 2 < d.Length; i += 3) if (d[i] == 0xFC) pb.Write(d.Slice(i + 1, 2));
        }
        else if (t.Encryption is { } enc)
        {
            WriteEncrypted(pb, t, enc, pkt, ref size);
            if (size == 0 && id == CodecId.Av1) return;
        }
        else pb.Write(pkt.Data);

        if (t.Entry == t.Cluster.Length) Array.Resize(ref t.Cluster, Math.Max(1024, t.Entry * 2));
        ref var e = ref t.Cluster[t.Entry];
        e = new() { Pos = pb.Position - size, StsdIndex = t.StsdIndex, Samples = samples, SamplesInChunk = samples, Size = (uint)size, Dts = pkt.Dts, Pts = pkt.Pts };
        if (t.Entry == 0 && t.StartDts != FFConst.NoPts)
        {
            if (!t.FragDiscont)
            {
                // the previous fragment already promised this time
                e.Dts = t.StartDts + t.TrackDuration;
                if (LocalSidx || _mode == Mode.Ism) pkt.Pts = pkt.Dts + t.EndPts - e.Dts;
            }
            else
            {
                t.EndPts = t.ElstEndPts = FFConst.NoPts;
                t.FragDiscont = false;
            }
        }
        if (t.Entry == 0 && t.StartDts == FFConst.NoPts && _useEditList == 0 && AvoidNegativeTs == 2) e.Dts = t.StartDts = 0;
        if (t.StartDts == FFConst.NoPts)
        {
            t.StartDts = pkt.Dts;
            if (t.FragDiscont)
            {
                t.StartDtsExplicit = true;
                t.StartDts = _useEditList != 0 ? pkt.Dts - pkt.Pts : 0;
                t.FragDiscont = false;
            }
            else if (pkt.Dts != 0 && _moovWritten)
                Log.Warn($"Track {pkt.StreamIndex} starts with a nonzero dts {pkt.Dts}, while the moov already has been written. Set the delay_moov flag to handle this case.");
        }

        long duration = SampleDuration(t, pkt, samples, coded);
        t.TrackDuration = pkt.Dts - t.StartDts + pkt.Duration;
        t.LastIsSubtitleEnd = false;

        if (pkt.Pts == FFConst.NoPts)
        {
            Log.Warn("pts has no value");
            pkt.Pts = pkt.Dts;
        }
        long cts = pkt.Pts - pkt.Dts;
        t.Ctts |= cts != 0;
        e.Cts = (int)cts;
        if (t.StartCts == FFConst.NoPts || pkt.Dts <= 0 && t.StartCts > cts) t.StartCts = cts;
        long end = e.Dts + e.Cts + duration;
        t.EndPts = t.EndPts == FFConst.NoPts ? end : Math.Max(t.EndPts, end);
        if ((pkt.Flags & PacketFlags.Discard) == 0) t.ElstEndPts = t.EndPts;

        if (id == CodecId.Vc1) ParseVc1(t, pkt);
        else if (id == CodecId.Truehd)
        {
            var d = pkt.Data;
            int length = d.Length < 8 ? 0 : (BinaryPrimitives.ReadUInt16BigEndian(d) & 0xFFF) * 2;
            if (length >= 8 && length <= d.Length && BinaryPrimitives.ReadUInt32BigEndian(d[4..]) == 0xF8726FBA)
            {
                e.Flags |= Sync;
                t.HasKeyframes++;
            }
        }
        else if (pkt.IsKey)
        {
            if (_mode == Mode.Mov && id == CodecId.Mpeg2video && t.Entry > 0) e.Flags = Mpeg2Flags(pkt.Data);
            else e.Flags = Sync;
            t.Stps |= (e.Flags & PartialSync) != 0;
            if ((e.Flags & Sync) != 0) t.HasKeyframes++;
        }
        if ((pkt.Flags & PacketFlags.Disposable) != 0)
        {
            e.Flags |= Disposable;
            t.HasDisposable = true;
        }
        if (t.Entry == 0) t.Prft = pkt.SideData is not null && pkt.GetSideData(PacketSideDataType.Prft) is { Length: 16 } prft ? (BinaryPrimitives.ReadInt64LittleEndian(prft), I32(prft, 2)) : default;
        t.Entry++;
        t.SampleCount += samples;
        _mdatSize += size;
    }

    /// <summary>The part of ff_mov_write_packet that handles trimmed audio: changes pkt.Duration and returns the presented duration.</summary>
    private long SampleDuration(Track t, Packet pkt, int samples, long coded)
    {
        t.EndTrimmed = false;
        var par = t.Par;
        var sd = pkt.SideData is null ? null : pkt.GetSideData(PacketSideDataType.SkipSamples);
        if (sd is { Length: < 10 }) sd = null;
        if (sd is null && coded == 0)
        {
            if (t.Vorbis is not null) PacketSamples(t, par, pkt);
            return pkt.Duration;
        }
        var id = par.CodecId;
        var tb = t.St!.TimeBase;
        int rate = par.SampleRate;
        long discard = sd is null ? 0 : (uint)I32(sd, 1), duration;
        if (coded != 0)
        {
            if (sd is null && pkt.Duration == coded && (long)tb.Num * rate == tb.Den) coded = 0;
            else if (discard == 0 && pkt.Duration > 0) discard = Math.Max(coded - MathUtil.RescaleQ(pkt.Duration, tb, new(1, rate)), 0);
        }
        else if (discard != 0 || pkt.Duration == 0)
        {
            if (t.Iamf is not null) coded = par.FrameSize; // a sample has one frame of each substream
            else if (t.SampleSize != 0 && !t.AudioVbr) coded = samples;
            else
            {
                var p = par;
                if (t.StsdIndex != 0)
                {
                    p = par.Clone();
                    p.ExtraData = t.Vos;
                    if (id != CodecId.Aac) p.SampleRate = Isom.AudioSampleRate(p);
                    else if (Mpeg4AudioConfig.TryParse(p.ExtraData, true, out var cfg) && cfg is { FrameLength: > 0, SampleRate: > 0 })
                    {
                        p.SampleRate = cfg.ExtSampleRate != 0 ? cfg.ExtSampleRate : cfg.SampleRate;
                        p.FrameSize = cfg.ObjectType is not (AudioObjectType.ErAacEld or AudioObjectType.Usac) && cfg.ExtSampleRate > cfg.SampleRate
                            ? (int)Math.Min(MathUtil.Rescale(cfg.FrameLength, cfg.ExtSampleRate, cfg.SampleRate), int.MaxValue) : cfg.FrameLength;
                    }
                    rate = p.SampleRate;
                }
                coded = PacketSamples(t, p, pkt);
            }
        }
        else if (t.Vorbis is not null) PacketSamples(t, par, pkt);
        if (coded <= 0) return pkt.Duration;

        bool trimmed = false, shortSample = id == CodecId.Adpcm_ima_qt || id is CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav && !UsesStbl;
        var sampleTb = new Rational(1, rate);
        duration = Math.Max(MathUtil.RescaleQ(coded, sampleTb, tb), pkt.Duration);
        if (_useEditList != 0 && !shortSample) pkt.Duration = duration;
        if (discard != 0 && discard <= coded)
        {
            duration = MathUtil.RescaleQ(coded - discard, sampleTb, tb);
            trimmed = duration > 0;
        }
        if (shortSample || trimmed && (_useEditList == 0 || !UsesStbl)) pkt.Duration = duration;
        t.EndTrimmed = trimmed && !UsesStbl;
        return duration;
    }

    /// <summary>ff_mov_packet_samples.</summary>
    private static long PacketSamples(Track t, CodecParameters par, Packet pkt)
    {
        var d = pkt.Data;
        long n = 0;
        switch (par.CodecId)
        {
            case CodecId.G723_1:
                for (int pos = 0; pos < d.Length; n += 240)
                {
                    pos += Math.Max(1, par.ChannelLayout.Channels) * (d[pos] & 3) switch { 0 => 24, 1 => 20, 2 => 4, _ => 1 };
                    if (pos <= d.Length) continue;
                    n = 0;
                    break;
                }
                break;
            case CodecId.Opus:
                n = Math.Max(0, OpusPacket.Samples(d));
                if (n > 0) n = MathUtil.Rescale(n, par.SampleRate, 48000);
                break;
            case CodecId.Flac when d.Length >= 7:
            {
                int code = d[2] >> 4, pos = 5;
                if (code is 6 or 7)
                {
                    for (int i = 0x40; (d[4] & 0x80) != 0 && (d[4] & i) != 0; i >>= 1) pos++;
                    if (pos + 2 <= d.Length) n = (code == 6 ? d[pos] : BinaryPrimitives.ReadUInt16BigEndian(d[pos..])) + 1;
                }
                else n = code >= 8 ? 256 << (code - 8) : code >= 2 ? 576 << (code - 2) : code != 0 ? 192 : 0;
                break;
            }
            case CodecId.Alac when d.Length >= 7 && par.ExtraData.Length >= 16:
                n = BinaryPrimitives.ReadUInt32BigEndian(par.ExtraData.AsSpan(12));
                if ((d[2] & 0x10) != 0) n = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(d[3..]) >> 1 | (d[2] & 1u) << 31, n);
                break;
            case CodecId.Dts: n = par.FrameSize; break;
            case CodecId.Vorbis when t.Vorbis is not null:
                n = t.Vorbis.PacketDuration(d, out int header);
                if (header is 1 or 5) t.Vorbis = null;
                break;
        }
        return n > 0 ? n : AudioUtil.FrameDuration(par, d.Length);
    }

    /// <summary>mov_parse_mpeg2_frame.</summary>
    private static uint Mpeg2Flags(ReadOnlySpan<byte> d)
    {
        bool closed = false;
        for (int p = 0; p < d.Length;)
        {
            int i = d[p..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
            if (i < 0 || (p += i + 3) >= d.Length - 4) break;
            if (d[p] == 0xb8) closed = (d[p + 4] >> 6 & 1) != 0;
            else if (d[p] == 0) return (d[p + 1] << 2 | d[p + 2] >> 6) == 0 || closed ? Sync : PartialSync;
        }
        return 0;
    }

    /// <summary>mov_parse_vc1_frame.</summary>
    private static void ParseVc1(Track t, Packet pkt)
    {
        var d = pkt.Data;
        bool seq = false, entry = false, key = pkt.IsKey;
        for (int start = Vc1Marker(d, 0); start < d.Length; start = Vc1Marker(d, start + 4))
        {
            if (d[start + 3] == 0x0F) seq = true;
            else if (d[start + 3] == 0x0E) entry = true;
            else if (d[start + 3] == 0x0B) t.Vc1Slices = true;
        }
        if (t.Entry == 0 && t.Vc1FirstSeen) t.Vc1FirstFragWritten = true;
        if (t.Entry == 0 && !t.Vc1FirstFragWritten) (t.Vc1FirstSeq, t.Vc1FirstEntry, t.Vc1FirstSeen) = (seq, entry, true);
        else if (seq && !t.Vc1PacketSeq || entry && !t.Vc1PacketEntry)
        {
            foreach (ref var e in t.Entries) e.Flags &= ~Sync;
            t.HasKeyframes = 0;
            t.Vc1PacketSeq |= seq;
            t.Vc1PacketEntry |= entry;
            if (!t.Vc1FirstFragWritten && (!seq || t.Vc1FirstSeq) && (!entry || t.Vc1FirstEntry))
            {
                t.Cluster[0].Flags |= Sync;
                t.HasKeyframes = 1;
            }
        }
        if (t.Vc1PacketSeq && t.Vc1PacketEntry) key = seq && entry;
        else if (t.Vc1PacketSeq) key = seq;
        else if (t.Vc1PacketEntry) key = entry;
        if (!key) return;
        t.Cluster[t.Entry].Flags |= Sync;
        t.HasKeyframes++;
    }

    private void WriteHevcRecord(IOWriter pb, Track t, string box, bool lhvc)
    {
        _units.Reset();
        try { HevcConfig.Write(_units.IO, t.Vos, t.Tag == Fcc("hvc1"), lhvc); }
        catch (SharpFFException e)
        {
            Log.Warn(e.Message);
            if (lhvc) return;
            _units.Reset();
        }
        pb.WriteU32BE((uint)_units.Length + 8);
        pb.WriteTag(box);
        pb.Write(_units.Data);
    }
}
