// Port of libavformat/flvenc.c (metadata), avc.c, vpcc.c (codec configuration records) (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Format.Riff;
using FFmpeg.Util;
using static FFmpeg.Format.Flv.FlvConst;

namespace FFmpeg.Format.Flv;

internal sealed partial class FlvMuxer
{
    private void WriteMetadata(uint ts)
    {
        bool sizes = (_flags & FlagNoDurationFilesize) == 0;
        using var m = new MemoryStream();
        using var pb = new IOWriter(m, leaveOpen: true);
        long tag = IO.Position, body = tag + 11;
        int count = (_video is null ? 0 : 4) + (_audio is null ? 0 : 5) + (_data is null ? 0 : 1) + (sizes ? 2 : 0);

        void Number(string name, double v)
        {
            PutString(pb, name);
            PutDouble(pb, v);
        }
        void Extra(string name, double v, out long offset)
        {
            PutString(pb, name);
            offset = body + pb.Position;
            PutDouble(pb, v);
            count++;
        }
        void Bool(string name, bool v)
        {
            PutString(pb, name);
            pb.WriteByte(Amf.Bool);
            pb.WriteByte(v ? (byte)1 : (byte)0);
        }

        pb.WriteByte(Amf.String);
        PutString(pb, "onMetaData");
        pb.WriteByte(Amf.MixedArray);
        int countPos = (int)pb.Position;
        pb.WriteU32BE(0);
        if (sizes)
        {
            PutString(pb, "duration");
            _durationOffset = body + pb.Position;
            PutDouble(pb, FFConst.NoPts / 1000000); // unknown so far, corrected by the trailer
        }
        if (_video is { } v)
        {
            Number("width", v.Width);
            Number("height", v.Height);
            Number("videodatarate", v.BitRate / 1024.0);
            if (_frameRate != 0)
            {
                Number("framerate", _frameRate);
                count++;
            }
            Number("videocodecid", v.CodecTag);
        }
        if (_audio is { } a)
        {
            Number("audiodatarate", a.BitRate / 1024.0);
            Number("audiosamplerate", a.SampleRate);
            Number("audiosamplesize", a.CodecId == CodecId.Pcm_u8 ? 8 : 16);
            Bool("stereo", a.ChannelLayout.Channels == 2);
            Number("audiocodecid", a.CodecTag);
        }
        if (_data is not null) Number("datastream", 0);
        foreach (var (k, value) in RiffWriter.MuxMetadata(this))
        {
            if (k is "width" or "height" or "videodatarate" or "framerate" or "videocodecid" or "audiodatarate" or "audiosamplerate" or "audiosamplesize" or "stereo" or "audiocodecid" or
                "duration" or "onMetaData" or "datasize" or "lasttimestamp" or "totalframes" or "hasAudio" or "hasVideo" or "hasCuePoints" or "hasMetadata" or "hasKeyframes") continue;
            PutString(pb, k);
            pb.WriteByte(Amf.String);
            PutString(pb, value);
            count++;
        }
        if (sizes)
        {
            PutString(pb, "filesize");
            _filesizeOffset = body + pb.Position;
            PutDouble(pb, 0);
        }
        if ((_flags & FlagKeyframeIndex) != 0)
        {
            Bool("hasVideo", _video is not null);
            Bool("hasKeyframes", true);
            Bool("hasAudio", _audio is not null);
            Bool("hasMetadata", true);
            Bool("canSeekToEnd", true);
            count += 5;
            Extra("datasize", 0, out _dataSizeOffset);
            Extra("videosize", 0, out _videoSizeOffset);
            Extra("audiosize", 0, out _audioSizeOffset);
            Extra("lasttimestamp", 0, out _lastTimestampOffset);
            Extra("lastkeyframetimestamp", 0, out _lastKeyTimestampOffset);
            Extra("lastkeyframelocation", 0, out _lastKeyLocationOffset);
            PutString(pb, "keyframes");
            pb.WriteByte(Amf.Object);
            count++;
            _keyframesInfoOffset = body + pb.Position;
        }
        PutEnd(pb);
        Finish(pb, m);
        var data = m.GetBuffer().AsSpan(0, (int)m.Length);
        BinaryPrimitives.WriteInt32BigEndian(data[countPos..], count);
        _metadataSizePos = tag + 1;
        _metadataTotalSize = data.Length;
        _metadataTotalSizePos = body + data.Length;
        WriteTag(TagMeta, ts, 0, data);
    }

    /// <summary>flv_write_metadata_packet: the color information of enhanced FLV, once per stream.</summary>
    private void WriteMetadataPacket(CodecParameters par, long ts, int stream)
    {
        if (_metadataWritten[stream] || par.CodecId is not (CodecId.Hevc or CodecId.Av1 or CodecId.Vp9 or CodecId.Vvc)) return;
        _metadataWritten[stream] = true;
        var light = par.SideData.Find(static s => s.Type == PacketSideDataType.ContentLightLevel)?.Data;
        var display = par.SideData.Find(static s => s.Type == PacketSideDataType.MasteringDisplayMetadata)?.Data;
        using var m = new MemoryStream();
        using var pb = new IOWriter(m, leaveOpen: true);
        void Number(string name, double v)
        {
            PutString(pb, name);
            PutDouble(pb, v);
        }
        void Begin(string name)
        {
            PutString(pb, name);
            pb.WriteByte(Amf.Object);
        }
        static double Get(byte[] d, int i) => (double)BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(i * 8)) / BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(i * 8 + 4));

        pb.WriteByte(IsExHeader | PacketMetadata | FrameVideoInfoCmd);
        PutFourCc(pb, par.CodecId);
        pb.WriteByte(Amf.String);
        PutString(pb, "colorInfo");
        pb.WriteByte(Amf.Object);
        Begin("colorConfig");
        if (par.ColorTransfer != 2) Number("transferCharacteristics", par.ColorTransfer);
        if (par.ColorSpace != 2) Number("matrixCoefficients", par.ColorSpace);
        if (par.ColorPrimaries != 2) Number("colorPrimaries", par.ColorPrimaries);
        PutEnd(pb);
        if (light is { Length: >= 8 })
        {
            Begin("hdrCll");
            Number("maxFall", BinaryPrimitives.ReadUInt32LittleEndian(light.AsSpan(4)));
            Number("maxCLL", BinaryPrimitives.ReadUInt32LittleEndian(light));
            PutEnd(pb);
        }
        if (display is { Length: >= 88 } d && (d[80] | d[84]) != 0)
        {
            Begin("hdrMdcv");
            if (d[80] != 0)
                for (int i = 0; i < 8; i++) Number(s_primaryKeys[i], Get(d, i));
            if (d[84] != 0)
            {
                Number("maxLuminance", Get(d, 9));
                Number("minLuminance", Get(d, 8));
            }
            PutEnd(pb);
        }
        PutEnd(pb);
        WriteTag(TagVideo, ts, _reserved, Finish(pb, m));
    }

    private static readonly string[] s_primaryKeys = ["redX", "redY", "greenX", "greenY", "blueX", "blueY", "whitePointX", "whitePointY"];

    // ---------------------------------------------------------------- codec configuration

    private static void WriteVideoConfig(IOWriter pb, CodecParameters par)
    {
        var d = par.ExtraData;
        switch (par.CodecId)
        {
            case CodecId.H264: WriteAvcc(pb, d); break;
            case CodecId.Mpeg4: pb.Write(d); break;
            case CodecId.Vp9: WriteVpcc(pb, par); break;
            case CodecId.Hevc:
                if (d.Length < 6) break;
                if (IsAnnexB(d)) throw FFmpegException.NotSupported("hevc in Annex B format in FLV");
                pb.Write(d);
                break;
            case CodecId.Vvc:
                if (d.Length < 6) break;
                if (IsAnnexB(d)) throw FFmpegException.NotSupported("vvc in Annex B format in FLV");
                pb.Write(d);
                break;
            case CodecId.Av1:
                if (d.Length == 0) break;
                if ((d[0] & 0x80) == 0) throw FFmpegException.NotSupported("av1 without av1C extradata in FLV");
                if (d[0] == 0x81 && d.Length >= 4) pb.Write(d);
                break;
        }
    }

    private static bool IsAnnexB(ReadOnlySpan<byte> d) => d.StartsWith("\0\0\0\x01"u8) || d.StartsWith("\0\0\x01"u8);

    private ReadOnlySpan<byte> ToMp4(ReadOnlySpan<byte> d)
    {
        int max = d.Length + d.Length / 3 + 8;
        if (_nalBuffer.Length < max) _nalBuffer = new byte[max * 2];
        return _nalBuffer.AsSpan(0, ToMp4(d, _nalBuffer));
    }

    /// <summary>ff_nal_parse_units: Annex B to 4 byte lengths.</summary>
    private static int ToMp4(ReadOnlySpan<byte> d, Span<byte> dst)
    {
        int n = 0, i = d.IndexOf("\0\0\x01"u8);
        while (i >= 0)
        {
            d = d[(i + 3)..];
            i = d.IndexOf("\0\0\x01"u8);
            var nal = i < 0 ? d : d[..i];
            // empty units (start code directly followed by zeros up to the end) disappear only at the end of the data
            if (d.IsEmpty) break;
            nal = nal.TrimEnd((byte)0);
            BinaryPrimitives.WriteInt32BigEndian(dst[n..], nal.Length);
            nal.CopyTo(dst[(n + 4)..]);
            n += 4 + nal.Length;
        }
        return n;
    }

    /// <summary>ff_isom_write_avcc: writes nothing when the data is invalid.</summary>
    private static void WriteAvcc(IOWriter pb, ReadOnlySpan<byte> d)
    {
        if (d.Length <= 6) return;
        if (!IsAnnexB(d))
        {
            pb.Write(d);
            return;
        }
        var units = new byte[d.Length * 2 + 8];
        var u = units.AsSpan(0, ToMp4(d, units));
        List<byte[]> sps = [], pps = [], ext = [];
        while (u.Length > 4)
        {
            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(u), (uint)u.Length - 4);
            u = u[4..];
            var nal = u[..size];
            var list = size == 0 ? null : (nal[0] & 31) switch { 7 => sps, 8 => pps, 13 => ext, _ => null };
            if (list is not null)
            {
                list.Add(nal.ToArray());
                if (size > ushort.MaxValue || list.Count >= (list == sps ? 32 : 256)) return;
            }
            u = u[size..];
        }
        if (sps.Count == 0 || pps.Count == 0 || sps[0].Length < 4) return;
        var s = sps[0];
        pb.WriteByte(1);
        pb.Write(s.AsSpan(1, 3));
        pb.WriteByte(0xff); // 4 byte lengths
        pb.WriteByte((byte)(0xe0 | sps.Count));
        Units(pb, sps);
        pb.WriteByte((byte)pps.Count);
        Units(pb, pps);
        if (s[1] is 66 or 77 or 88) return;
        int chroma = 1, luma = 0, chromaDepth = 0;
        if (s[1] is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134)
        {
            // the first bytes cannot contain an emulation prevention byte before these fields unless the ids are absurd
            var gb = new BitReader(Unescape(s.AsSpan(4)));
            gb.ReadUe();
            chroma = (int)gb.ReadUe();
            if (chroma == 3) gb.ReadBit();
            luma = (int)gb.ReadUe();
            chromaDepth = (int)gb.ReadUe();
        }
        pb.WriteByte((byte)(0xfc | chroma));
        pb.WriteByte((byte)(0xf8 | luma));
        pb.WriteByte((byte)(0xf8 | chromaDepth));
        pb.WriteByte((byte)ext.Count);
        Units(pb, ext);

        static void Units(IOWriter pb, List<byte[]> units)
        {
            foreach (var n in units)
            {
                pb.WriteU16BE((ushort)n.Length);
                pb.Write(n);
            }
        }
        static byte[] Unescape(ReadOnlySpan<byte> s)
        {
            var o = new List<byte>(s.Length);
            for (int i = 0, zeros = 0; i < s.Length; i++)
            {
                if (zeros >= 2 && s[i] == 3) { zeros = 0; continue; }
                zeros = s[i] == 0 ? zeros + 1 : 0;
                o.Add(s[i]);
            }
            return [.. o];
        }
    }

    /// <summary>ff_isom_write_vpcc: the profile and level come from the parameters.</summary>
    private static void WriteVpcc(IOWriter pb, CodecParameters par)
    {
        if (par.PixelFormat == PixelFormat.None) return;
        var desc = PixelFormats.Get(par.PixelFormat);
        int depth = desc.Comp[0].Depth;
        int sub = (desc.Log2ChromaW, desc.Log2ChromaH) switch { (1, 1) => par.ChromaLocation == 1 ? 0 : 1, (1, 0) => 2, (0, 0) => 3, _ => -1 };
        if (sub < 0) return;
        int profile = par.Profile != -99 ? par.Profile : (sub <= 1 ? 0 : 1) + (depth == 8 ? 0 : 2);
        pb.WriteByte(1);
        pb.WriteU24BE(0);
        pb.WriteByte((byte)profile);
        pb.WriteByte((byte)(par.Level != -99 ? par.Level : Vp9Level((long)par.Width * par.Height)));
        pb.WriteByte((byte)(depth << 4 | sub << 1 | (par.ColorRange == ColorRange.Jpeg ? 1 : 0)));
        pb.WriteByte((byte)par.ColorPrimaries);
        pb.WriteByte((byte)par.ColorTransfer);
        pb.WriteByte((byte)par.ColorSpace);
        pb.WriteU16BE(0);
    }

    /// <summary>get_vp9_level without a frame rate.</summary>
    private static int Vp9Level(long size) => size switch
    {
        <= 0 => 0,
        <= 36864 => 10,
        <= 73728 => 11,
        <= 122880 => 20,
        <= 245760 => 21,
        <= 552960 => 30,
        <= 983040 => 31,
        <= 2228224 => 40,
        <= 8912896 => 50,
        <= 35651584 => 60,
        _ => 0,
    };
}
