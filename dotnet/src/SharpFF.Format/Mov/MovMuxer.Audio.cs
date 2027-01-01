// Port of the audio sample descriptions of libavformat/movenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    // AC-3

    /// <summary>struct eac3_info, for one independent substream.</summary>
    private sealed class Eac3Info
    {
        public Packet? Pkt;
        public bool Eof, Done;
        public int NumBlocks, DataRate, BitRateCode = -1, Fscod, Bsid, Bsmod, Acmod, NumDepSub, ChanLoc, Complexity;
        public bool Lfe;
    }

    /// <summary>
    /// handle_eac3: collects the fields of dac3/dec3 and joins frames of fewer than six blocks. False when the packet was consumed.
    /// </summary>
    private bool HandleEac3(Packet pkt, Track t)
    {
        var info = t.Eac3 ??= new();
        if (info.Eof) return pkt.Size > 0;
        if (!Ac3Header.TryParse(pkt.Data, out var h))
        {
            if (t.Entry != 0) throw SharpFFException.InvalidData("invalid AC-3 frame");
            Log.Warn("Dropping invalid packet from start of the stream");
            return false;
        }
        info.DataRate = (ushort)Math.Max(info.DataRate, h.BitRate / 1000);
        info.BitRateCode = Math.Max(info.BitRateCode, h.BitRateCode);
        info.Complexity = h.ComplexityIndex;
        int blocks = h.NumBlocks;
        if (!info.Done)
        {
            if (h.FrameType != Ac3Header.Dependent && info.Bsid != 0) info.Done = true;
            else
            {
                (info.Fscod, info.Bsid, info.Bsmod, info.Acmod, info.Lfe) = (h.SrCode, h.BitstreamId, h.BitstreamMode, h.ChannelMode, h.Lfe);
                if (t.Par.CodecId == CodecId.Ac3) info.Done = true;
                else
                    for (int size = h.FrameSize; size != pkt.Size; size += h.FrameSize)
                    {
                        if (size > pkt.Size || !Ac3Header.TryParse(pkt.Data[size..], out h)) throw SharpFFException.InvalidData("invalid E-AC-3 frame");
                        if (h.FrameType != Ac3Header.Dependent) throw SharpFFException.InvalidArgument("unexpected E-AC-3 substream");
                        info.NumDepSub++;
                        if (h.ChannelMapPresent)
                        {
                            for (int j = 0; j < 8; j++) if ((h.ChannelMap >> (10 - j) & 1) != 0) info.ChanLoc |= 1 << j;
                            if ((h.ChannelMap >> 1 & 1) != 0) info.ChanLoc |= 1 << 8;
                        }
                        else info.ChanLoc |= h.ChannelMode;
                    }
            }
        }
        if (info.NumBlocks == 0 && blocks == 6) return pkt.Size > 0;
        if (info.NumBlocks + blocks > 6) throw SharpFFException.InvalidData("invalid number of E-AC-3 blocks");
        if (info.NumBlocks == 0)
        {
            (info.Pkt ??= new()).Ref(pkt);
            info.NumBlocks = blocks;
            return false;
        }
        var p = info.Pkt!;
        long duration = pkt.Duration;
        var joined = new Packet();
        var data = joined.Alloc(p.Size + pkt.Size);
        joined.CopyProps(p);
        p.Data.CopyTo(data);
        pkt.Data.CopyTo(data[p.Size..]);
        if (pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } sd)
        {
            joined.SetSideData(PacketSideDataType.SkipSamples, sd);
            if (t.Par.FrameSize != 0) duration = Math.Max(MathUtil.RescaleQ(t.Par.FrameSize, new(1, t.Par.SampleRate), t.St!.TimeBase), duration);
        }
        joined.Duration = p.Duration + duration;
        p.MoveFrom(joined);
        info.NumBlocks += blocks;
        if (info.NumBlocks != 6) return false;
        pkt.MoveFrom(p);
        info.NumBlocks = 0;
        return true;
    }

    private static void WriteAc3(IOWriter pb, Track t)
    {
        if (t.Eac3 is not { Done: true } i) throw SharpFFException.InvalidArgument("Cannot write moov atom before AC3 packets. Set the delay_moov flag to fix this.");
        if (i.Bsid > 8) throw SharpFFException.InvalidArgument($"RealAudio AC-3/DolbyNet with bsid {i.Bsid} is not defined by the ISOBMFF specification in ETSI TS 102 366!");
        if (i.BitRateCode < 0) throw SharpFFException.InvalidArgument($"No valid AC3 bit rate code for data rate of {i.DataRate}!");
        pb.WriteU32BE(11);
        pb.WriteTag("dac3");
        pb.WriteU24BE((uint)(i.Fscod << 22 | i.Bsid << 17 | i.Bsmod << 14 | i.Acmod << 11 | (i.Lfe ? 1 << 10 : 0) | i.BitRateCode << 5));
    }

    private static void WriteEac3(IOWriter pb, Track t)
    {
        if (t.Eac3 is not { } i) throw SharpFFException.InvalidArgument("Cannot write moov atom before EAC3 packets parsed.");
        Span<byte> buf = stackalloc byte[16];
        var w = new BitWriter(buf);
        w.Write(13, (uint)i.DataRate & 0x1fff);
        w.Write(3, 0);
        w.Write(2, (uint)i.Fscod);
        w.Write(5, (uint)i.Bsid);
        w.Write(2, 0);
        w.Write(3, (uint)i.Bsmod);
        w.Write(3, (uint)i.Acmod);
        w.WriteBit(i.Lfe);
        w.Write(3, 0);
        w.Write(4, (uint)i.NumDepSub & 15);
        if (i.NumDepSub == 0) w.Write(1, 0);
        else w.Write(9, (uint)i.ChanLoc);
        if (i.Complexity != 0)
        {
            w.Write(8, 1);
            w.Write(8, (uint)i.Complexity);
        }
        w.Flush();
        int size = w.BytesWritten;
        pb.WriteU32BE((uint)size + 8);
        pb.WriteTag("dec3");
        pb.Write(buf[..size]);
    }

    // esds

    private static void PutDescriptor(IOWriter pb, int tag, int size)
    {
        pb.WriteByte((byte)tag);
        for (int i = 3; i > 0; i--) pb.WriteByte((byte)(size >> (7 * i) | 0x80));
        pb.WriteByte((byte)(size & 0x7f));
    }

    private static uint AverageBitRate(Track t)
    {
        if (t.TrackDuration == 0) return 0;
        ulong size = 0;
        foreach (ref readonly var e in t.Entries) size += e.Size;
        return (uint)(size * 8 * t.Timescale / (ulong)t.TrackDuration);
    }

    /// <summary>calculate_mpeg4_bit_rates.</summary>
    private static (uint Buffer, uint Max, uint Avg) BitRates(Track t)
    {
        long max = 0, avg = 0, buffer = 0;
        bool props = false;
        if (t.St is not null && SideOf(t, PacketSideDataType.CpbProperties) is { Length: >= 32 } sd)
        {
            props = true;
            (max, avg, buffer) = (BinaryPrimitives.ReadInt64LittleEndian(sd), BinaryPrimitives.ReadInt64LittleEndian(sd.AsSpan(16)), BinaryPrimitives.ReadInt64LittleEndian(sd.AsSpan(24)));
        }
        uint a = AverageBitRate(t);
        if (a == 0) a = (uint)(avg != 0 ? avg : t.Par.BitRate != 0 ? t.Par.BitRate : max);
        uint m = (uint)Math.Max(t.Par.BitRate, a), b = 0;
        if (props)
        {
            if (avg == 0) a = 0;
            m = (uint)Math.Max(m, max);
            b = (uint)(buffer / 8);
        }
        return (b, m, a);
    }

    private void WriteEsds(IOWriter pb, Track t)
    {
        var par = t.Par;
        var (buffer, max, avg) = BitRates(t);
        bool mp2 = t.Mode == Mode.Mp4 && par.CodecId == CodecId.Mp2;
        scoped Span<byte> asc = stackalloc byte[8];
        scoped ReadOnlySpan<byte> dsi = t.Vos;
        if (mp2)
        {
            var w = new BitWriter(asc);
            int sfi = 0, ch = par.ChannelLayout.Channels;
            while (sfi < 13 && Mpeg4AudioConfig.SampleRates[sfi] != par.SampleRate) sfi++;
            w.Write(5, 31);
            w.Write(6, 1);
            w.Write(4, sfi < 13 ? (uint)sfi : 15);
            if (sfi == 13) w.Write(24, (uint)par.SampleRate);
            w.Write(4, ch <= 2 ? (uint)ch : 0);
            w.Write(1, 0);
            w.Flush();
            dsi = asc[..w.BytesWritten];
        }
        else if (par.CodecId is not (CodecId.Aac or CodecId.Mp4als or CodecId.Mpeg4 or CodecId.Vorbis or CodecId.Dvd_subtitle)) dsi = default;
        int info = dsi.Length != 0 ? 5 + dsi.Length : 0;
        long pos = Begin(pb, "esds");
        pb.WriteU32BE(0);
        PutDescriptor(pb, 3, 3 + 5 + 13 + info + 5 + 1);
        pb.WriteU16BE(0);
        pb.WriteByte(0);
        PutDescriptor(pb, 4, 13 + info);
        if (mp2) pb.WriteByte(0x40);
        else if (par.CodecId is CodecId.Mp2 or CodecId.Mp3 && par.SampleRate > 24000) pb.WriteByte(0x6B);
        else pb.WriteByte((byte)RiffTags.GetTag(IsomTables.ObjectTypes, par.CodecId));
        pb.WriteByte((byte)(par.CodecId == CodecId.Dvd_subtitle ? 0x38 << 2 | 1 : par.CodecType == MediaType.Audio ? 0x15 : 0x11));
        pb.WriteU24BE(buffer & 0xffffff);
        pb.WriteU32BE(max);
        pb.WriteU32BE(avg);
        if (dsi.Length != 0)
        {
            PutDescriptor(pb, 5, dsi.Length);
            pb.Write(dsi);
        }
        PutDescriptor(pb, 6, 1);
        pb.WriteByte(2);
        End(pb, pos);
    }

    private static void WriteBtrt(IOWriter pb, Track t)
    {
        var (buffer, max, avg) = BitRates(t);
        if ((max | avg | buffer) == 0) return;
        pb.WriteU32BE(20);
        pb.WriteTag("btrt");
        pb.WriteU32BE(buffer);
        pb.WriteU32BE(max);
        pb.WriteU32BE(avg);
    }

    // The other codec specific boxes

    private static bool PcmLeGt16(CodecId id) => id is CodecId.Pcm_s24le or CodecId.Pcm_s32le or CodecId.Pcm_f32le or CodecId.Pcm_f64le;
    private static bool PcmBeGt16(CodecId id) => id is CodecId.Pcm_s24be or CodecId.Pcm_s32be or CodecId.Pcm_f32be or CodecId.Pcm_f64be;

    private static void WriteAmr(IOWriter pb, Track t)
    {
        pb.WriteU32BE(17);
        pb.WriteTag(t.Mode == Mode.Mov ? "samr" : "damr");
        pb.WriteTag("FFMP");
        pb.WriteByte(0);
        pb.WriteU16BE((ushort)(t.Par.CodecId == CodecId.Amr_wb ? 0x83FF : 0x81FF));
        pb.WriteByte(0);
        pb.WriteByte(1);
    }

    private static void WriteDfla(IOWriter pb, Track t)
    {
        if (t.Vos.Length != 34) throw SharpFFException.InvalidData("invalid FLAC extradata");
        pb.WriteU32BE(12 + 4 + 34);
        pb.WriteTag("dfLa");
        pb.WriteU32BE(0);
        pb.WriteU32BE(0x80000000 | 34);
        pb.Write(t.Vos);
    }

    private static void WriteMhac(IOWriter pb, Track t)
    {
        if (t.Vos.Length is 0 or > ushort.MaxValue) throw SharpFFException.InvalidArgument("mhaC: missing extradata");
        var par = t.St!.Par;
        long pos = Begin(pb, "mhaC");
        pb.WriteByte(1);
        pb.WriteByte((byte)(par.Profile * 5 + par.Level));
        int layout = 0;
        if (par.ChannelLayout.Order == ChannelOrder.Native)
            for (int i = 0; i < MovDemuxer.CicpLayouts.Length && layout == 0; i++)
                if (MovDemuxer.CicpLayouts[i] != 0 && MovDemuxer.CicpLayouts[i] == par.ChannelLayout.Mask) layout = i;
        pb.WriteByte((byte)layout);
        pb.WriteU16BE((ushort)t.Vos.Length);
        pb.Write(t.Vos);
        End(pb, pos);
    }

    private static void WriteDops(IOWriter pb, Track t)
    {
        var d = t.Vos;
        if (d.Length < 19) throw SharpFFException.InvalidData("invalid extradata size");
        if (t.Mode == Mode.Mov)
        {
            pb.WriteU32BE((uint)d.Length + 8);
            pb.WriteTag("wave");
            pb.Write(d);
            return;
        }
        long pos = Begin(pb, "dOps");
        int channels = d[9], map = d[18];
        pb.WriteByte(0);
        pb.WriteByte((byte)channels);
        pb.WriteU16BE(BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(10)));
        pb.WriteU32BE(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(12)));
        pb.WriteU16BE(BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(16)));
        pb.WriteByte((byte)map);
        if (map != 0)
        {
            if (d.Length < 21 + channels) throw SharpFFException.InvalidData("invalid extradata size");
            pb.Write(d.AsSpan(19, 2 + channels));
        }
        End(pb, pos);
    }

    private static void WriteDmlp(IOWriter pb, Track t)
    {
        var d = t.Vos;
        if (d.Length < 20) throw SharpFFException.InvalidArgument("Cannot write moov atom before TrueHD packets. Set the delay_moov flag to fix this.");
        int length = (BinaryPrimitives.ReadUInt16BigEndian(d) & 0xfff) * 2;
        if (length < 20 || length > d.Length || BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4)) != 0xF8726FBA) throw SharpFFException.InvalidData("invalid TrueHD access unit");
        pb.WriteU32BE(18);
        pb.WriteTag("dmlp");
        pb.Write(d.AsSpan(8, 4));
        pb.WriteU16BE((ushort)(BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(18)) << 1));
        pb.WriteU32BE(0);
    }

    private static void WriteSa3d(IOWriter pb, Track t)
    {
        if (Meta.Get(t.St!.Metadata, "SA3D") is not { } s) return;
        int order = -1, ambi = 0, extra = 0;
        if (ChannelLayout.TryParse(s, out var l) && l.Channels == t.St.Par.ChannelLayout.Channels && l.Order is ChannelOrder.Ambisonic or ChannelOrder.Custom)
        {
            while (ambi < l.Channels && l.ChannelAt(ambi) == ChannelLayout.ChanAmbisonicBase + ambi) ambi++;
            order = (int)Math.Sqrt(ambi) - 1;
            extra = l.Channels - ambi;
            if (ambi == 0 || (order + 1) * (order + 1) != ambi || extra != 0 && (extra != 2 || l.IndexOf(0) < 0 || l.IndexOf(1) < 0)) order = -1;
        }
        if (order < 0)
        {
            Log.Error($"Invalid SA3D layout: \"{s}\"");
            return;
        }
        long pos = Begin(pb, "SA3D");
        pb.WriteByte(0);
        pb.WriteByte((byte)(extra != 0 ? 0x80 : 0));
        pb.WriteU32BE((uint)order);
        pb.WriteU16BE(0);
        pb.WriteU32BE((uint)l.Channels);
        for (int i = 0; i < l.Channels; i++)
            pb.WriteU32BE((uint)(i < ambi ? l.ChannelAt(i) - ChannelLayout.ChanAmbisonicBase : l.ChannelAt(i) + ambi));
        End(pb, pos);
    }

    private static void WriteChan(IOWriter pb, Track t)
    {
        if (t.MultichannelAsMono) return;
        if (!MovChannels.GetLayoutTag(t.Par, out uint tag, out uint bitmap, out var desc))
        {
            Log.Warn("not writing 'chan' tag due to lack of channel information");
            return;
        }
        if (tag == 0xFFFF0000) return;
        if (tag == (100 << 16 | 1) && t.MonoAsFc) (tag, bitmap, desc) = (0, 0, [3]);
        int n = tag != 0 ? 0 : t.Par.ChannelLayout.Channels;
        pb.WriteU32BE((uint)(24 + n * 20));
        pb.WriteTag("chan");
        pb.WriteU32BE(0);
        pb.WriteU32BE(tag);
        pb.WriteU32BE(bitmap);
        pb.WriteU32BE((uint)n);
        for (int i = 0; i < n; i++)
        {
            pb.WriteU32BE(desc[i]);
            Fill(pb, 16);
        }
    }

    private void WriteWave(IOWriter pb, Track t)
    {
        var id = t.Par.CodecId;
        long pos = Begin(pb, "wave");
        if (id is CodecId.Qdmc or CodecId.Vorbis)
        {
            pb.Write(t.Vos);
            End(pb, pos);
            return;
        }
        if (id != CodecId.Qdm2)
        {
            pb.WriteU32BE(12);
            pb.WriteTag("frma");
            pb.WriteU32LE(t.Tag);
        }
        if (id == CodecId.Aac)
        {
            pb.WriteU32BE(12);
            pb.WriteTag("mp4a");
            pb.WriteU32BE(0);
            WriteEsds(pb, t);
        }
        else if (PcmLeGt16(id) || PcmBeGt16(id))
        {
            pb.WriteU32BE(10);
            pb.WriteTag("enda");
            pb.WriteU16BE((ushort)(PcmLeGt16(id) ? 1 : 0));
        }
        else if (id is CodecId.Amr_nb or CodecId.Amr_wb) WriteAmr(pb, t);
        else if (id == CodecId.Ac3) Attempt(() => WriteAc3(pb, t));
        else if (id == CodecId.Eac3) Attempt(() => WriteEac3(pb, t));
        else if (id is CodecId.Alac or CodecId.Qdm2) pb.Write(t.Vos);
        else if (id is CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav)
        {
            long p = pb.Position;
            pb.WriteU32BE(0);
            pb.WriteU32LE(t.Tag);
            t.Par.CodecTag = BinaryPrimitives.ReverseEndianness((ushort)(t.Tag >> 16));
            bool ok = true;
            try { RiffWriter.WriteWavHeader(pb, t.Par); }
            catch (SharpFFException e) // C leaves the size at 0 and goes on
            {
                Log.Error(e.Message);
                ok = false;
            }
            if (ok) End(pb, p);
        }
        pb.WriteU32BE(8);
        pb.WriteU32BE(0);
        End(pb, pos);
    }

    /// <summary>mov_get_lpcm_flags.</summary>
    private static uint LpcmFlags(CodecId id) => id switch
    {
        CodecId.Pcm_f32be or CodecId.Pcm_f64be => 11,
        CodecId.Pcm_f32le or CodecId.Pcm_f64le => 9,
        CodecId.Pcm_u8 => 10,
        CodecId.Pcm_s16be or CodecId.Pcm_s24be or CodecId.Pcm_s32be => 14,
        CodecId.Pcm_s8 or CodecId.Pcm_s16le or CodecId.Pcm_s24le or CodecId.Pcm_s32le => 12,
        _ => 0,
    };

    /// <summary>get_samples_per_packet: the constant duration of the samples, or 0.</summary>
    private static int SamplesPerPacket(Track t)
    {
        if (!t.AudioVbr) return 1;
        if (t.Entry == 0) return 0;
        int first = ClusterDuration(t, 0);
        for (int i = 1; i < t.Entry; i++) if (ClusterDuration(t, i) != first) return 0;
        return first;
    }

    private static void WriteChnl(IOWriter pb, Track t)
    {
        var layout = t.Par.ChannelLayout;
        int config = MovChannels.ConfigFromLayout(layout);
        byte[] positions = [];
        if (config == 0) positions = MovChannels.PositionsFromLayout(layout) ?? throw SharpFFException.NotSupported($"unsupported channel layout {layout}");
        long pos = Begin(pb, "chnl");
        pb.WriteU32BE(0);
        pb.WriteByte(1);
        pb.WriteByte((byte)config);
        if (config != 0) pb.WriteU64BE(0);
        else pb.Write(positions);
        End(pb, pos);
    }

    private void WriteAudio(IOWriter pb, Track t)
    {
        var par = t.Par;
        var id = par.CodecId;
        int channels = par.ChannelLayout.Channels, version = 0;
        bool mov = t.Mode == Mode.Mov;
        uint tag = t.Tag;
        bool pcmTag = tag == Fcc("ipcm") || tag == Fcc("fpcm"), amr = id is CodecId.Amr_nb or CodecId.Amr_wb;
        if (mov)
        {
            if (par.SampleRate > 65535 || channels == 0 || id == CodecId.Eac3 || channels > 2)
            {
                if (LpcmFlags(id) != 0) tag = Fcc("lpcm");
                version = 2;
            }
            else if (t.AudioVbr || PcmLeGt16(id) || PcmBeGt16(id) || id is CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav or CodecId.Qdm2) version = 1;
        }
        else if (t.Mode == Mode.Mp4 && par.SampleRate > 65535 && pcmTag) version = 1;

        long pos = pb.Position;
        pb.WriteU32BE(0);
        pb.WriteU32LE(_encrypt ? Fcc("enca") : tag);
        pb.WriteU32BE(0);
        pb.WriteU16BE(0);
        pb.WriteU16BE(1);
        pb.WriteU16BE((ushort)version);
        pb.WriteU16BE(0);
        pb.WriteU32BE(0);
        if (version == 2)
        {
            pb.WriteU16BE(3);
            pb.WriteU16BE(16);
            pb.WriteU16BE(0xfffe);
            pb.WriteU16BE(0);
            pb.WriteU32BE(0x00010000);
            pb.WriteU32BE(72);
            pb.WriteU64BE((ulong)BitConverter.DoubleToInt64Bits(par.SampleRate));
            pb.WriteU32BE((uint)channels);
            pb.WriteU32BE(0x7F000000);
            pb.WriteU32BE(id >= CodecId.Pcm_s16le && id < CodecId.Adpcm_ima_qt ? (uint)AudioUtil.BitsPerSample(id) : 0);
            pb.WriteU32BE(LpcmFlags(id));
            pb.WriteU32BE((uint)t.SampleSize);
            pb.WriteU32BE((uint)SamplesPerPacket(t));
        }
        else
        {
            uint rate = (uint)par.SampleRate;
            if (mov)
            {
                pb.WriteU16BE((ushort)channels);
                pb.WriteU16BE((ushort)(id is CodecId.Pcm_u8 or CodecId.Pcm_s8 ? 8 : id == CodecId.Adpcm_g726 ? par.BitsPerCodedSample : 16));
                pb.WriteU16BE((ushort)(t.AudioVbr ? 0xfffe : 0));
            }
            else
            {
                pb.WriteU16BE((ushort)(t.Iamf is not null ? 0 : amr ? 2 : channels));
                pb.WriteU16BE((ushort)(id is CodecId.Flac or CodecId.Alac ? par.BitsPerRawSample : 16));
                pb.WriteU16BE(0);
                while (rate > 65535) rate >>= 1;
            }
            pb.WriteU16BE(0);
            if (id == CodecId.Truehd) pb.WriteU32BE((uint)par.SampleRate);
            else
            {
                pb.WriteU16BE((ushort)(t.Iamf is not null ? 0 : id == CodecId.Opus ? 48000 : rate));
                pb.WriteU16BE(0);
            }
        }
        if (mov && version == 1)
        {
            pb.WriteU32BE((uint)(PcmLeGt16(id) || PcmBeGt16(id) ? 1 : id == CodecId.Amr_nb ? 160 : id == CodecId.Amr_wb ? 320 : par.FrameSize));
            pb.WriteU32BE((uint)(t.SampleSize / channels));
            pb.WriteU32BE((uint)t.SampleSize);
            pb.WriteU32BE(2);
        }

        if (mov && (id is CodecId.Aac or CodecId.Ac3 or CodecId.Eac3 or CodecId.Amr_nb or CodecId.Amr_wb or CodecId.Alac or CodecId.Adpcm_ms
            or CodecId.Adpcm_ima_wav or CodecId.Qdm2 or CodecId.Qdmc or CodecId.Vorbis || (PcmLeGt16(id) || PcmBeGt16(id)) && version == 1)) WriteWave(pb, t);
        else if (t.Tag == Fcc("mp4a")) WriteEsds(pb, t);
        else if (t.Iamf is not null) WriteIacb(pb, t);
        else if (amr) WriteAmr(pb, t);
        else if (id == CodecId.Ac3) WriteAc3(pb, t);
        else if (id == CodecId.Eac3) WriteEac3(pb, t);
        else if (id == CodecId.Alac) pb.Write(t.Vos);
        else if (id == CodecId.Wmapro)
        {
            long p = Begin(pb, "wfex");
            RiffWriter.WriteWavHeader(pb, t.St!.Par, WavHeaderFlags.ForceWaveFormatEx);
            End(pb, p);
        }
        else if (id == CodecId.Flac) WriteDfla(pb, t);
        else if (id == CodecId.Opus) WriteDops(pb, t);
        else if (id == CodecId.Truehd) WriteDmlp(pb, t);
        else if (id == CodecId.Mpegh_3d_audio) WriteMhac(pb, t);
        else if (tag == Fcc("ipcm") || tag == Fcc("fpcm"))
        {
            if (par.SampleRate > 65535)
            {
                pb.WriteU32BE(16);
                pb.WriteTag("srat");
                pb.WriteU32BE(0);
                pb.WriteU32BE((uint)par.SampleRate);
            }
            if (channels > 1) WriteChnl(pb, t);
            pb.WriteU32BE(14);
            pb.WriteTag("pcmC");
            pb.WriteU32BE(0);
            pb.WriteByte((byte)(id is CodecId.Pcm_f32le or CodecId.Pcm_f64le or CodecId.Pcm_s16le or CodecId.Pcm_s24le or CodecId.Pcm_s32le ? 1 : 0));
            pb.WriteByte((byte)(par.BitsPerRawSample != 0 ? par.BitsPerRawSample : AudioUtil.ExactBitsPerSample(id)));
        }
        else if (t.Vos.Length > 0 && (t.Mode != Mode.Mp4 || id != CodecId.Mp3)) WriteGlbl(pb, t);

        if (t.Mode == Mode.Mp4) WriteSa3d(pb, t);
        if (mov) WriteChan(pb, t);
        t.Encryption?.WriteSinf(pb, t.Tag, _encryptionKid);
        if (_writeBtrt != 0) WriteBtrt(pb, t);
        if (t.Mode == Mode.Mp4) t.EntryVersion = version;
        End(pb, pos);
    }
}
