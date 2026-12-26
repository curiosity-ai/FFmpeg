// Port of the MPEG-4 systems (IOD, OD, SL) parsing of libavformat/mpegts.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

internal sealed partial class MpegTsDemuxer
{
    /// <summary>SLConfigDescr.</summary>
    private struct SlConfig
    {
        public bool UseAuStart, UseAuEnd, UseRandomAccess, UsePadding, UseTimestamps, UseIdle;
        public uint TimestampResolution;
        public int TimestampLength, OcrLength, AuLength, BitrateLength, PriorityLength, AuSeqLength, PacketSeqLength;
    }

    /// <summary>Mp4Descr.</summary>
    private sealed class Mp4Descriptor
    {
        public int EsId;
        public byte[] DecoderConfig = [];
        public SlConfig Sl;
    }

    /// <summary>MP4DescrParseContext; malformed input ends the parsing, the descriptors found so far remain valid.</summary>
    private ref struct Mp4DescriptorParser(ReadOnlySpan<byte> data, List<Mp4Descriptor> output)
    {
        private const int MaxLevel = 4, MaxCount = 16;
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos, _level;
        private Mp4Descriptor? _active;

        public void ParseIod() => Parse(_data.Length, 0x02);
        public void ParseOd() => ParseList(_data.Length);

        private int Get8() => _pos < _data.Length ? _data[_pos++] : 0;
        private int Get16() => Get8() << 8 | Get8();
        private uint Get32() => (uint)Get16() << 16 | (uint)Get16();

        private bool ParseList(int end)
        {
            while (_pos < end)
                if (!Parse(end, 0)) return false;
            return true;
        }

        private bool Parse(int end, int target)
        {
            int tag = Get8(), len = 0;
            for (int i = 0; i < 4; i++)
            {
                int c = Get8();
                len = len << 7 | c & 0x7f;
                if ((c & 0x80) == 0) break;
            }
            if (len <= 0 || len > end - _pos) return false;
            int next = _pos + len;
            bool ok = _level++ < MaxLevel && (target == 0 || tag == target);
            if (ok) ok = tag switch
            {
                0x02 => Skip(7) && ParseList(next),
                0x01 => len < 2 || (Get16() & 0x20) != 0 || ParseList(next),
                0x03 => ParseEs(next),
                0x04 => ParseConfig(next),
                0x06 => ParseSl(),
                _ => true,
            };
            _level--;
            _pos = next;
            return ok;
        }

        private bool Skip(int n)
        {
            _pos += n;
            return true;
        }

        private bool ParseEs(int end)
        {
            if (output.Count >= MaxCount) return false;
            var d = new Mp4Descriptor { EsId = Get16() };
            int flags = Get8();
            if ((flags & 0x80) != 0) _pos += 2;
            if ((flags & 0x40) != 0) _pos += Get8();
            if ((flags & 0x20) != 0) _pos += 2;
            output.Add(d);
            _active = d;
            if (!Parse(end, 0x04)) return false;
            bool ok = _pos >= end || Parse(end, 0x06);
            _active = null;
            return ok;
        }

        private readonly bool ParseConfig(int end)
        {
            if (_active is null) return false;
            _active.DecoderConfig = _data[_pos..end].ToArray();
            return true;
        }

        private bool ParseSl()
        {
            if (_active is null) return false;
            if (Get8() != 0) return true; // predefined configurations are not supported by FFmpeg either
            ref var sl = ref _active.Sl;
            int flags = Get8();
            (sl.UseAuStart, sl.UseAuEnd, sl.UseRandomAccess) = ((flags & 0x80) != 0, (flags & 0x40) != 0, (flags & 0x20) != 0);
            (sl.UsePadding, sl.UseTimestamps, sl.UseIdle) = ((flags & 8) != 0, (flags & 4) != 0, (flags & 2) != 0);
            sl.TimestampResolution = Get32();
            Get32();
            if (!Limited(out sl.TimestampLength, 63) || !Limited(out sl.OcrLength, 63) || !Limited(out sl.AuLength, 31)) return false;
            sl.BitrateLength = Get8();
            int lengths = Get16();
            (sl.PriorityLength, sl.AuSeqLength, sl.PacketSeqLength) = (lengths >> 12, lengths >> 7 & 31, lengths >> 2 & 31);
            return true;
        }

        private bool Limited(out int value, int max)
        {
            int v = Get8();
            value = Math.Min(v, max);
            return v <= max;
        }
    }

    /// <summary>read_sl_header: returns the number of header bytes.</summary>
    private static int ReadSlHeader(Pes pes, ReadOnlySpan<byte> data)
    {
        ref var sl = ref pes.Sl;
        var gb = new SlBits(data[..Math.Min(data.Length, 128)]);
        bool auStart = !sl.UseAuStart && !sl.UseAuEnd, idle = false, padding = false, bitrate = false, hasDts = false, hasCts = false, ocr = false;
        int paddingBits = 0;
        if (sl.UseAuStart) auStart = gb.Flag();
        if (sl.UseAuEnd) gb.Flag();
        if (sl.OcrLength > 0) ocr = gb.Flag();
        if (sl.UseIdle) idle = gb.Flag();
        if (sl.UsePadding) padding = gb.Flag();
        if (padding) paddingBits = (int)gb.Read(3);
        if (!idle && (!padding || paddingBits != 0))
        {
            gb.Skip(sl.PacketSeqLength);
            if (sl.PriorityLength != 0 && gb.Flag()) gb.Skip(sl.PriorityLength);
            if (ocr) gb.Skip(sl.OcrLength);
            if (auStart)
            {
                if (sl.UseRandomAccess) gb.Flag();
                gb.Skip(sl.AuSeqLength);
                if (sl.UseTimestamps) (hasDts, hasCts) = (gb.Flag(), gb.Flag());
            }
            if (sl.BitrateLength != 0) bitrate = gb.Flag();
            if (hasDts && gb.Left >= sl.TimestampLength) pes.Dts = (long)gb.Read(sl.TimestampLength);
            if (hasCts && gb.Left >= sl.TimestampLength) pes.Pts = (long)gb.Read(sl.TimestampLength);
            gb.Skip(sl.AuLength);
            if (bitrate) gb.Skip(sl.BitrateLength);
        }
        if (sl.TimestampLength != 0 && sl.TimestampResolution is > 0 and <= int.MaxValue) pes.Stream!.SetTimeBase(1, sl.TimestampResolution, sl.TimestampLength);
        return (gb.Position + 7) >> 3;
    }

    /// <summary>Minimal bit reader; bits past the end are zero and the position is clamped like get_bits.</summary>
    private ref struct SlBits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position { get; private set; }
        public readonly int Left => _data.Length * 8 - Position;
        public bool Flag() => Read(1) != 0;
        public void Skip(int n) => Position = Math.Min(Position + n, _data.Length * 8 + 8);
        public ulong Read(int n)
        {
            ulong v = 0;
            for (int i = 0; i < n; i++)
            {
                v <<= 1;
                if (Position >= _data.Length * 8 + 8) continue;
                if (Position < _data.Length * 8) v |= (uint)_data[Position >> 3] >> (7 - (Position & 7)) & 1;
                Position++;
            }
            return v;
        }
    }

    /// <summary>AV_CODEC_ID_MPEG4SYSTEMS: a fake codec id without descriptor.</summary>
    private const CodecId Mpeg4Systems = (CodecId)0x20001;

    private static CodecId ObjectType(int id) => id switch
    {
        0x01 or 0x02 => Mpeg4Systems,
        0x08 => CodecId.Mov_text,
        0x20 => CodecId.Mpeg4,
        0x21 => CodecId.H264,
        0x23 => CodecId.Hevc,
        0x33 => CodecId.Vvc,
        0x40 or 0x66 or 0x67 or 0x68 => CodecId.Aac,
        >= 0x60 and <= 0x65 => CodecId.Mpeg2video,
        0x69 or 0x6b => CodecId.Mp3,
        0x6a => CodecId.Mpeg1video,
        0x6c => CodecId.Mjpeg,
        0x6d => CodecId.Png,
        0x6e => CodecId.Jpeg2000,
        0xa3 => CodecId.Vc1,
        0xa4 => CodecId.Dirac,
        0xa5 => CodecId.Ac3,
        0xa6 => CodecId.Eac3,
        0xa9 => CodecId.Dts,
        0xad => CodecId.Opus,
        0xb1 => CodecId.Vp9,
        0xd0 => CodecId.Tscc2,
        0xd1 => CodecId.Evrc,
        0xdd => CodecId.Vorbis,
        0xe0 => CodecId.Dvd_subtitle,
        0xe1 => CodecId.Qcelp,
        _ => CodecId.None,
    };

    /// <summary>ff_mp4_read_dec_config_descr. The parameters inside an AudioSpecificConfig are left to the decoder.</summary>
    private static void ReadDecoderConfig(MediaStream st, ReadOnlySpan<byte> d)
    {
        if (d.Length < 13) return;
        st.Par.BitRate = BinaryPrimitives.ReadUInt32BigEndian(d[9..]);
        if (ObjectType(d[0]) is var id && id != CodecId.None) st.Par.CodecId = id;
        int p = 13, len = 0;
        if (p >= d.Length || d[p++] != 0x05) return;
        for (int i = 0; i < 4 && p < d.Length; i++)
        {
            int c = d[p++];
            len = len << 7 | c & 0x7f;
            if ((c & 0x80) == 0) break;
        }
        if (d[0] is 0x69 or 0x6b || len == 0 || len > d.Length - p) return;
        st.Par.ExtraData = d.Slice(p, len).ToArray();
    }

    /// <summary>m4sl_cb.</summary>
    private void OnMpeg4ObjectDescriptors(Filter f, ReadOnlySpan<byte> section)
    {
        int end = section.Length - 4;
        var r = new Reader(section);
        if (!ReadSectionHeader(ref r, end, out var h) || h.Tid != 0x05 || SkipIdentical(h, f)) return;
        var list = new List<Mp4Descriptor>();
        new Mp4DescriptorParser(section[r.Pos..end], list).ParseOd();
        foreach (var filter in _pids)
        {
            if (filter?.Pes?.Stream is not { } st) continue;
            foreach (var m in list)
            {
                if (m.EsId != filter.EsId) continue;
                filter.Pes.Sl = m.Sl;
                ReadDecoderConfig(st, m.DecoderConfig);
                if (st.Par.CodecId is CodecId.Aac or CodecId.H264 && st.Par.ExtraData.Length > 0) st.NeedParsing = ParseMode.None;
                st.Par.CodecType = CodecDescriptors.TryGet(st.Par.CodecId)?.Type ?? MediaType.Unknown;
                ParametersChanged(st);
            }
        }
    }
}
