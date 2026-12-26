// Port of the PSI/SI writer of libavformat/mpegtsenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Parsers;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

internal sealed partial class MpegTsMuxer
{
    private const int SectionLength = 1020;

    /// <summary>Append-only view of a section body. The backing span is larger than any section that can be sent.</summary>
    private ref struct SectionWriter(Span<byte> data)
    {
        private readonly Span<byte> _d = data;
        public int Length;

        public void Byte(int v) => _d[Length++] = (byte)v;
        public void U16(int v)
        {
            BinaryPrimitives.WriteUInt16BigEndian(_d[Length..], (ushort)v);
            Length += 2;
        }
        public void Bytes(scoped ReadOnlySpan<byte> b)
        {
            b.CopyTo(_d[Length..]);
            Length += b.Length;
        }
        /// <summary>put_registration_descriptor.</summary>
        public void Registration(scoped ReadOnlySpan<byte> tag)
        {
            U16(0x0504);
            Bytes(tag);
        }
        public readonly void PatchLength12(int at, int bits) => BinaryPrimitives.WriteUInt16BigEndian(_d[at..], (ushort)(bits | Length - at - 2));
        public readonly void PatchLength8(int at) => _d[at] = (byte)(Length - at - 1);
        public readonly ReadOnlySpan<byte> Written => _d[..Length];
    }

    /// <summary>The MPEG extension descriptor that links a stream and its LCEVC enhancement.</summary>
    private void LcevcDescriptor(ref SectionWriter w, TsStream ts, int type)
    {
        if (type == 0x36)
        {
            var c = LcevcConfig.ParsePartial(ts.St.Par.ExtraData);
            w.Bytes([0x3f, 5, 23, (byte)ts.St.Id, (byte)(c.Profile << 4 | c.Level),
                (byte)(c.SubLevel << 6 | (c.ProcessedPlanes ? 32 : 0) | (c.PictureType ? 16 : 0) | (c.FieldType ? 8 : 0)), 0xC0]);
            return;
        }
        w.Bytes([0x3f, (byte)(2 + ts.Groups.Count), 24, (byte)ts.Groups.Count]);
        foreach (var g in ts.Groups) w.Byte(Streams[g.StreamIndexes[g.EnhancementIndex]].Id);
    }

    /// <summary>encode_str8: length byte and text; UTF-8 is announced when the text needs it.</summary>
    private static byte[] EncodeString(string s)
    {
        byte[] d = Encoding.UTF8.GetBytes(s);
        bool utf8 = s.Length > 0 && s[0] >= 0x20 && d.Length != s.Length;
        if (d.Length > (utf8 ? 254 : 255)) throw SharpFFException.InvalidArgument("Too long service or provider name");
        return utf8 ? [(byte)(d.Length + 1), 0x15, .. d] : [(byte)d.Length, .. d];
    }

    /// <summary>mpegts_write_section1 and mpegts_write_section.</summary>
    private void WriteSection(Section s, int tid, int id, ReadOnlySpan<byte> body, int version)
    {
        int total = 8 + body.Length + 4;
        if (total > 1024) return;
        Span<byte> section = stackalloc byte[total];
        section[0] = (byte)tid;
        BinaryPrimitives.WriteUInt16BigEndian(section[1..], (ushort)((tid is 0x42 or 0x40 ? 0xF000 : 0xB000) | body.Length + 9));
        BinaryPrimitives.WriteUInt16BigEndian(section[3..], (ushort)id);
        section[5] = (byte)(0xC1 | version << 1);
        section[6] = section[7] = 0;
        body.CopyTo(section[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(section[^4..], Crc.Crc32Ieee.Update(uint.MaxValue, section[..^4]));

        Span<byte> packet = stackalloc byte[PacketSize];
        ReadOnlySpan<byte> rest = section;
        for (bool first = true; rest.Length > 0; first = false)
        {
            packet[0] = SyncByte;
            packet[1] = (byte)(s.Pid >> 8 | (first ? 0x40 : 0));
            packet[2] = (byte)s.Pid;
            s.Cc = s.Cc + 1 & 15;
            packet[3] = (byte)(0x10 | s.Cc);
            int q = 4;
            if (s.Discontinuity)
            {
                packet[3] |= 0x20;
                packet[q++] = 1;
                packet[q++] = 0x80;
                s.Discontinuity = false;
            }
            if (first) packet[q++] = 0;
            int n = Math.Min(PacketSize - q, rest.Length);
            rest[..n].CopyTo(packet[q..]);
            packet[(q + n)..].Fill(Stuffing);
            WriteTsPacket(packet);
            rest = rest[n..];
        }
    }

    private void WritePat()
    {
        var w = new SectionWriter(stackalloc byte[SectionLength]);
        if ((_flags & TsFlags.Nit) != 0)
        {
            w.U16(0);
            w.U16(_nit.Pid);
        }
        foreach (var s in _services)
        {
            if (w.Length > SectionLength - 4) break;
            w.U16(s.Id);
            w.U16(0xE000 | s.Pmt.Pid);
        }
        WriteSection(_pat, 0x00, _tsId, w.Written, _tablesVersion);
    }

    private void WriteSdt()
    {
        var w = new SectionWriter(stackalloc byte[SectionLength]);
        w.U16(_networkId);
        w.Byte(0xFF);
        foreach (var s in _services)
        {
            w.U16(s.Id);
            w.Byte(0xFC);
            int list = w.Length;
            w.U16(0);
            w.Byte(0x48); // service_descriptor
            int len = w.Length;
            w.Byte(0);
            w.Byte(_serviceType);
            w.Bytes(s.Provider);
            w.Bytes(s.Name);
            w.PatchLength8(len);
            w.PatchLength12(list, 4 << 13);
        }
        WriteSection(_sdt, 0x42, _tsId, w.Written, _tablesVersion);
    }

    private void WriteNit()
    {
        var w = new SectionWriter(stackalloc byte[SectionLength]);
        w.U16(0xF000 | _networkName[0] + 2);
        w.Byte(0x40); // network_name_descriptor
        w.Bytes(_networkName);
        int loop = w.Length;
        w.U16(0);
        w.U16(_tsId);
        w.U16(_networkId);
        int desc = w.Length;
        w.U16(0);
        w.Byte(0x41); // service_list_descriptor
        w.Byte(3 * _services.Length);
        foreach (var s in _services)
        {
            w.U16(s.Id);
            w.Byte(_serviceType);
        }
        w.PatchLength12(desc, 0xF000);
        w.PatchLength12(loop, 0xF000);
        WriteSection(_nit, 0x40, _networkId, w.Written, _tablesVersion);
    }

    /// <summary>get_dvb_stream_type and get_m2ts_stream_type.</summary>
    private int StreamType(TsStream ts)
    {
        var par = ts.St.Par;
        bool systemB = (_flags & TsFlags.SystemB) != 0;
        if (_m2ts)
            return ts.Codec switch
            {
                CodecId.Mpeg2video => 0x02, CodecId.H264 => 0x1B, CodecId.Vc1 => 0xEA, CodecId.Hevc => 0x24, CodecId.Lcevc => 0x36,
                CodecId.Pcm_bluray => 0x80, CodecId.Ac3 => 0x81, CodecId.Dts => par.ChannelLayout.Channels > 6 ? 0x85 : 0x82, CodecId.Truehd => 0x83,
                CodecId.Eac3 => 0x84, CodecId.Hdmv_pgs_subtitle => 0x90, CodecId.Hdmv_text_subtitle => 0x92,
                _ => 0x06,
            };
        return ts.Codec switch
        {
            CodecId.Mpeg1video or CodecId.Mpeg2video => 0x02, CodecId.Mpeg4 => 0x10, CodecId.H264 => 0x1B, CodecId.Hevc => 0x24, CodecId.Vvc => 0x33,
            CodecId.Lcevc => 0x36, CodecId.Cavs => 0x42, CodecId.Avs2 => 0xD2, CodecId.Avs3 => 0xD4, CodecId.Dirac => 0xD1, CodecId.Vc1 => 0xEA,
            CodecId.Mp2 or CodecId.Mp3 => par.SampleRate is > 0 and < 32000 ? 0x04 : 0x03,
            CodecId.Aac => (_flags & TsFlags.Latm) != 0 ? 0x11 : 0x0F, CodecId.Aac_latm => 0x11,
            CodecId.Ac3 => systemB ? 0x06 : 0x81, CodecId.Eac3 => systemB ? 0x06 : 0x87, CodecId.Dts => 0x82, CodecId.Truehd => 0x83,
            CodecId.Timed_id3 => 0x15, CodecId.Klv when par.Profile == 0 => 0x15,
            _ => 0x06,
        };
    }

    private void WritePmt(Service service)
    {
        var w = new SectionWriter(stackalloc byte[2048]);
        w.U16(0xE000 | service.PcrPid);
        w.U16(0);
        if (_m2ts)
        {
            w.Registration("HDMV"u8);
            w.Bytes([0x88, 0x04, 0x0F, 0xFF, 0xFC, 0xFC]); // hdmv_copy_control_descriptor
        }
        w.PatchLength12(2, 0xF000);
        foreach (var ts in _streams)
        {
            if (!service.Has(ts)) continue;
            if (ts.Codec == CodecId.Dra && ts.DraConfig < 0) continue; // announced once the first frame gives the descriptor
            if (w.Length > SectionLength - 32)
            {
                Log.Error($"The PMT section cannot fit stream {ts.St.Index} and all following streams.");
                break;
            }
            int type = StreamType(ts);
            w.Byte(type);
            w.U16(0xE000 | ts.Pid);
            int desc = w.Length;
            w.U16(0);
            byte[]? language = ts.St.Metadata.TryGetValue("language", out var l) && Encoding.UTF8.GetByteCount(l) >= 3 ? Encoding.UTF8.GetBytes(l) : null;
            bool ok = true;
            switch (ts.Type)
            {
                case MediaType.Audio: ok = AudioDescriptors(ref w, ts, language); break;
                case MediaType.Subtitle: ok = SubtitleDescriptors(ref w, ts, language ?? [.. "und"u8]); break;
                case MediaType.Video:
                    if (type == 0xD1) w.Registration("drac"u8);
                    else if (type == 0xEA) w.Registration("VC-1"u8);
                    else if (type == 0x24) w.Registration("HEVC"u8);
                    else if (type is 0x42 or 0xD2 or 0xD4) w.Registration("AVSV"u8);
                    if (ts.Groups.Count > 0) LcevcDescriptor(ref w, ts, type);
                    break;
                case MediaType.Data:
                    if (ts.Codec == CodecId.Klv) w.Registration("KLVA"u8);
                    else if (ts.Codec == CodecId.Smpte_2038) w.Registration("VANC"u8);
                    else if (ts.Codec == CodecId.Timed_id3) w.Bytes([0x26, 13, 0xFF, 0xFF, .. "ID3 "u8, 0xFF, .. "ID3 "u8, 0, 0xF]);
                    break;
            }
            w.PatchLength12(desc, 0xF000);
            if (!ok) Log.Error("The PMT section cannot fit all descriptors.");
        }
        if (service.Dirty) (service.Version, service.Dirty) = (service.Version + 1 & 31, false);
        WriteSection(service.Pmt, 0x02, service.Id, w.Written, service.Version);
    }

    private bool AudioDescriptors(ref SectionWriter w, TsStream ts, byte[]? language)
    {
        if (ts.Codec == CodecId.Dra)
        {
            w.Registration("DRA1"u8);
            w.Byte(0xA0);
            w.Byte(2);
            w.U16(ts.DraConfig);
        }
        if (ts.Codec == CodecId.Ac3) w.Registration("AC-3"u8);
        if (ts.Codec == CodecId.Eac3) w.Registration("EAC3"u8);
        if ((_flags & TsFlags.SystemB) != 0)
        {
            if (ts.Codec == CodecId.Ac3)
            {
                ReadOnlySpan<byte> body = ts.Ac3Descriptor ?? [0];
                w.Byte(0x6A);
                w.Byte(body.Length);
                w.Bytes(body);
            }
            else if (ts.Codec == CodecId.Eac3) w.Bytes([0x7A, 1, 0]);
        }
        if (ts.Codec == CodecId.S302m) w.Registration("BSSD"u8);
        if (ts.Codec == CodecId.Opus)
        {
            if (w.Length > SectionLength - 10) return false;
            w.Registration("Opus"u8);
            w.Bytes([0x7F, 2, 0x80, (byte)OpusChannels(ts.St.Par)]);
        }
        const Disposition Special = Disposition.CleanEffects | Disposition.HearingImpaired | Disposition.VisualImpaired;
        var disposition = ts.St.Disposition;
        if (language is null && (disposition & Special) == 0) return true;
        int kind = (disposition & Disposition.CleanEffects) != 0 ? 1 : (disposition & Disposition.HearingImpaired) != 0 ? 2 : (disposition & Disposition.VisualImpaired) != 0 ? 3 : 0;
        ReadOnlySpan<byte> p = language ?? "und"u8;
        int start = w.Length, count = 0;
        bool ok = true;
        w.U16(0x0A00); // ISO_639_language_descriptor
        while (count < 252)
        {
            if (w.Length > SectionLength - 4)
            {
                ok = false;
                break;
            }
            int next = p.IndexOf((byte)',');
            if (p.Length == 3 || next == 3)
            {
                w.Bytes(p[..3]);
                w.Byte(kind);
                count += 4;
            }
            if (next < 0) break;
            p = p[(next + 1)..];
        }
        if (count == 0) w.Length = start;
        else w.PatchLength8(start + 1);
        return ok;
    }

    private static int OpusChannels(CodecParameters par)
    {
        ReadOnlySpan<byte> coupled = [1, 0, 1, 1, 2, 2, 2, 3, 3];
        int ch = par.ChannelLayout.Channels;
        ReadOnlySpan<byte> e = par.ExtraData;
        if (e.Length < 19 ? ch <= 2 : e[18] == 0 && ch <= 2) return ch;
        if (e.Length >= 21 + ch && e[18] == 1 && ch is >= 1 and <= 8)
        {
            ReadOnlySpan<byte> map = ch switch
            {
                3 => [0, 2, 1], 5 => [0, 4, 1, 2, 3], 6 => [0, 4, 1, 2, 3, 5], 7 => [0, 4, 1, 2, 3, 5, 6], 8 => [0, 6, 1, 2, 3, 4, 5, 7],
                _ => Identity[..ch],
            };
            var actual = e.Slice(21, ch);
            if (e[19] == ch - coupled[ch] && e[20] == coupled[ch] && actual.SequenceEqual(map)) return ch;
            if (ch >= 2 && e[19] == ch && e[20] == 0 && actual.SequenceEqual(Identity[..ch])) return ch | 0x80;
        }
        Log.Error("Unsupported Opus channel mapping");
        return 0xFF;
    }

    private static ReadOnlySpan<byte> Identity => [0, 1, 2, 3, 4, 5, 6, 7];

    private static bool SubtitleDescriptors(ref SectionWriter w, TsStream ts, ReadOnlySpan<byte> language)
    {
        ReadOnlySpan<byte> extra = ts.St.Par.ExtraData;
        bool hearing = (ts.St.Disposition & Disposition.HearingImpaired) != 0, ok = true;
        int copied = 0;
        switch (ts.Codec)
        {
            case CodecId.Dvb_subtitle:
            {
                w.Byte(0x59);
                int len = w.Length;
                w.Byte(0);
                while (language.Length >= 3)
                {
                    if (SectionLength - w.Length < 8)
                    {
                        ok = false;
                        break;
                    }
                    w.Bytes(language[..3]);
                    language = language[Math.Min(4, language.Length)..];
                    if (extra.Length - copied >= 5)
                    {
                        int type = extra[copied + 4];
                        if (extra.Length == 5 && hearing && (type & 0xF0) == 0x10) type = 0x20 | type & 0x0F;
                        w.Byte(type);
                        w.Bytes(extra.Slice(copied, 4));
                        copied += 5;
                        continue;
                    }
                    w.Byte(hearing ? 0x20 : 0x10);
                    if (extra.Length == 4 && copied == 0)
                    {
                        w.Bytes(extra);
                        copied += 4;
                    }
                    else w.Bytes([0, 1, 0, 1]); // composition and ancillary page
                }
                w.PatchLength8(len);
                break;
            }
            case CodecId.Dvb_teletext:
            {
                w.Byte(0x56);
                int len = w.Length;
                w.Byte(0);
                while (language.Length >= 3 && w.Length < SectionLength - 6)
                {
                    w.Bytes(language[..3]);
                    language = language[Math.Min(4, language.Length)..];
                    if (extra.Length - 1 > copied)
                    {
                        w.Bytes(extra.Slice(copied, 2));
                        copied += 2;
                    }
                    else w.U16(0x0800); // initial page
                }
                w.PatchLength8(len);
                break;
            }
            case CodecId.Arib_caption:
                if (ts.St.Par.Profile is not (0 or 1)) Log.Error($"Unset/unknown ARIB caption profile {ts.St.Par.Profile} utilized!");
                else if (ts.St.Par.Profile == 0) w.Bytes([0x52, 1, 0x30, 0xFD, 3, 0x00, 0x08, 0x3D]);
                else w.Bytes([0x52, 1, 0x87, 0xFD, 3, 0x00, 0x12, 0x3D]);
                break;
        }
        return ok;
    }
}
