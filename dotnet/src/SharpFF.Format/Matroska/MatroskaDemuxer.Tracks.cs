// Port of the track parsing of libavformat/matroskadec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Format.Mov;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed partial class MatroskaDemuxer
{
    private const ulong TypeVideo = 1, TypeAudio = 2, TypeSubtitle = 0x11, TypeMetadata = 0x21;
    private static readonly Rational s_ns = new(1, 1000000000);

    private static void SetCoded(MediaStream st, int type, byte[] data)
    {
        int i = st.Par.SideData.FindIndex(s => s.Type == type);
        if (i >= 0) st.Par.SideData[i] = new(type, data);
        else st.Par.SideData.Add(new(type, data));
    }

    /// <summary>matroska_parse_content_encodings: the base64 key id of an encrypted track, or null.</summary>
    private static string? ParseEncodings(MkvTrack t)
    {
        if (t.Encodings.Count > 1) Log.Warn("Multiple combined encodings not supported");
        if (t.Encodings.Count != 1) return null;
        var e = t.Encodings[0];
        string? key = null;
        if (e.Type != 0)
        {
            if (e.KeyId is { Length: > 0 }) key = Convert.ToBase64String(e.KeyId);
            else e.Scope = 0;
        }
        else if (e.Algo is not (MkvCompression.Zlib or MkvCompression.Lzo or MkvCompression.HeaderStrip))
        {
            e.Scope = 0;
            Log.Warn("Unsupported encoding type");
        }
        else if (t.PrivateSize > 0 && (e.Scope & 2) != 0)
        {
            using var p = new Packet();
            t.CodecPrivate = MkvCompression.Decode(e, t.Private, p) ? p.Data.ToArray() : [];
            t.PrivateSize = t.CodecPrivate.Length;
        }
        t.NeedsDecoding = e.Type == 0 && (e.Scope & 1) != 0 && (e.Algo != MkvCompression.HeaderStrip || e.Settings is { Length: > 0 });
        return key;
    }

    private static int AacRateIndex(int rate)
    {
        for (int i = 0; i < Mpeg4AudioConfig.SampleRates.Length; i++) if (Mpeg4AudioConfig.SampleRates[i] == rate) return i;
        return 16;
    }

    /// <summary>matroska_parse_flac: offset of the extradata in the codec private data.</summary>
    private static int ParseFlac(MkvTrack t)
    {
        var p = t.Private;
        if (p.Length < 42 || (p[4] & 0x7f) != 0)
        {
            Log.Warn("Invalid FLAC private data");
            t.PrivateSize = 0;
            return 0;
        }
        t.PrivateSize = 42;
        p = p[42..];
        while (p.Length >= 4)
        {
            int type = p[0] & 0x7f, size = p[1] << 16 | p[2] << 8 | p[3];
            p = p[4..];
            if (size > p.Length) break;
            if (type == 4 && VorbisComment(p[..size], "WAVEFORMATEXTENSIBLE_CHANNEL_MASK") is { } v)
            {
                ulong mask = ParseNumber(v);
                if (mask != 0 && (mask & ~0x3ffffUL) == 0) t.Stream!.Par.ChannelLayout = ChannelLayout.FromMask(mask);
                else Log.Warn("Invalid value of WAVEFORMATEXTENSIBLE_CHANNEL_MASK");
            }
            p = p[size..];
        }
        return 8;
    }

    /// <summary>The value of one tag of a Vorbis comment block.</summary>
    private static string? VorbisComment(ReadOnlySpan<byte> d, string key)
    {
        if (d.Length < 8) return null;
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(d);
        if (n > d.Length - 8) return null;
        d = d[(int)(4 + n)..];
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(d);
        d = d[4..];
        string? found = null;
        while (count-- > 0 && d.Length >= 4)
        {
            n = BinaryPrimitives.ReadUInt32LittleEndian(d);
            d = d[4..];
            if (n > d.Length) break;
            string s = Utf8Text.Decode(d[..(int)n]);
            d = d[(int)n..];
            if (s.Length > key.Length && s[key.Length] == '=' && s.StartsWith(key, StringComparison.OrdinalIgnoreCase)) found = s[(key.Length + 1)..];
        }
        return found;
    }

    /// <summary>strtol with base 0, for non-negative numbers.</summary>
    private static ulong ParseNumber(string s)
    {
        s = s.Trim();
        int radix = 10;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) (radix, s) = (16, s[2..]);
        else if (s.StartsWith('0')) radix = 8;
        ulong v = 0;
        foreach (char c in s)
        {
            int d = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : 99;
            if (d >= radix || v > long.MaxValue / 16) break;
            v = v * (uint)radix + (uint)d;
        }
        return v;
    }

    private FieldOrder MapFieldOrder(ulong order)
    {
        // a bug of the Matroska muxer of FFmpeg 3.0 to 3.2: Lavf57.36 to Lavf57.51 swapped BT and TB
        bool swapped = false;
        if (MuxingApp is { } app && app.StartsWith("Lavf57.", StringComparison.Ordinal))
        {
            var p = app[7..].Split('.');
            swapped = p.Length >= 2 && int.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out int minor) && minor is >= 36 and <= 51
                && ParseNumber(p[1].TrimStart('0')) >= 100;
        }
        return order switch
        {
            0 => FieldOrder.Progressive,
            1 => FieldOrder.TT,
            6 => FieldOrder.BB,
            14 => swapped ? FieldOrder.TB : FieldOrder.BT,
            9 => swapped ? FieldOrder.BT : FieldOrder.TB,
            _ => FieldOrder.Unknown,
        };
    }

    // ---------------------------------------------------------------- video side data

    private static void PutRational(Span<byte> d, Rational r)
    {
        BinaryPrimitives.WriteInt32LittleEndian(d, r.Num);
        BinaryPrimitives.WriteInt32LittleEndian(d[4..], r.Den);
    }

    private static void ParseColor(MediaStream st, MkvVideo v)
    {
        if (v.Color is not { } c) return;
        var par = st.Par;
        if (c.Matrix != 3) par.ColorSpace = (int)c.Matrix;
        if (c.Primaries is not (0 or 3)) par.ColorPrimaries = (int)c.Primaries;
        if (c.Transfer is not (0 or 3)) par.ColorTransfer = (int)c.Transfer;
        if (c.Range is 1 or 2) par.ColorRange = (ColorRange)c.Range;
        if (c.SitingHorz is 1 or 2 && c.SitingVert is 1 or 2)
            par.ChromaLocation = (c.SitingHorz, c.SitingVert) switch { (1, 2) => 1, (2, 2) => 2, (1, 1) => 3, _ => 4 };
        if (c.MaxCll != 0 && c.MaxFall != 0)
        {
            var d = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(d, (uint)c.MaxCll);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), (uint)c.MaxFall);
            SetCoded(st, PacketSideDataType.ContentLightLevel, d);
        }
        bool primaries = Array.TrueForAll(c.Chroma, static x => x > 0);
        bool luminance = c.MaxLuminance > c.MinLuminance && c.MinLuminance >= 0 && c.HasMinLuminance;
        if (!primaries && !luminance) return;
        var m = new byte[88];
        for (int i = 0; i < 10; i++) PutRational(m.AsSpan(i * 8), new(0, 1));
        if (primaries)
        {
            for (int i = 0; i < 8; i++) PutRational(m.AsSpan(i * 8), Rational.FromDouble(c.Chroma[i], int.MaxValue));
            m[80] = 1;
        }
        if (luminance)
        {
            PutRational(m.AsSpan(64), Rational.FromDouble(c.MinLuminance, int.MaxValue));
            PutRational(m.AsSpan(72), Rational.FromDouble(c.MaxLuminance, int.MaxValue));
            m[84] = 1;
        }
        SetCoded(st, PacketSideDataType.MasteringDisplayMetadata, m);
    }

    private static void ParseProjection(MediaStream st, MkvVideo v)
    {
        var priv = v.ProjectionPrivate ?? [];
        if (priv.Length > 0 && priv[0] != 0) return;
        uint l = 0, t = 0, r = 0, b = 0, padding = 0;
        int projection;
        switch (v.ProjectionType)
        {
            case 0:
                CreateDisplayMatrix(st, v);
                return;
            case 1:
                if (priv.Length == 20)
                {
                    t = BinaryPrimitives.ReadUInt32BigEndian(priv.AsSpan(4));
                    b = BinaryPrimitives.ReadUInt32BigEndian(priv.AsSpan(8));
                    l = BinaryPrimitives.ReadUInt32BigEndian(priv.AsSpan(12));
                    r = BinaryPrimitives.ReadUInt32BigEndian(priv.AsSpan(16));
                    if (b >= uint.MaxValue - t || r >= uint.MaxValue - l) throw SharpFFException.InvalidData("Invalid bounding rectangle coordinates");
                }
                else if (priv.Length != 0) throw SharpFFException.InvalidData("Unknown spherical metadata");
                projection = (l | t | r | b) != 0 ? 2 : 0;
                break;
            case 2:
                if (priv.Length != 12) throw SharpFFException.InvalidData("Unknown spherical metadata");
                if (BinaryPrimitives.ReadUInt32BigEndian(priv.AsSpan(4)) != 0) return;
                projection = 1;
                padding = BinaryPrimitives.ReadUInt32BigEndian(priv.AsSpan(8));
                break;
            default: return;
        }
        var d = new byte[36];
        ReadOnlySpan<uint> f = [(uint)projection, (uint)(int)(v.Yaw * 65536), (uint)(int)(v.Pitch * 65536), (uint)(int)(v.Roll * 65536), l, t, r, b, padding];
        for (int i = 0; i < 9; i++) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(i * 4), f[i]);
        SetCoded(st, PacketSideDataType.Spherical, d);
    }

    private static void CreateDisplayMatrix(MediaStream st, MkvVideo v)
    {
        if (v.Pitch == 0 && v.Yaw == 0 && v.Roll == 0) return;
        if (v.Pitch != 0 || v.Yaw is not (0 or 180 or -180) || double.IsNaN(v.Roll))
        {
            Log.Warn($"Ignoring non-2D rectangular projection in stream {st.Index}");
            return;
        }
        bool flip = v.Yaw != 0;
        // the roll is counter-clockwise, and the yaw rotation is applied first
        double rad = -(v.Roll * (flip ? 1 : -1)) * Math.PI / 180, c = Math.Cos(rad), s = Math.Sin(rad);
        Span<int> m = [(int)(c * 65536), (int)(-s * 65536), 0, (int)(s * 65536), (int)(c * 65536), 0, 0, 0, 1 << 30];
        if (flip) for (int i = 0; i < 9; i += 3) m[i] = -m[i];
        var d = new byte[36];
        for (int i = 0; i < 9; i++) BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(i * 4), m[i]);
        SetCoded(st, PacketSideDataType.Displaymatrix, d);
    }

    private void ParseBlockAdditionMappings(MediaStream st, MkvTrack t)
    {
        int t35 = 0;
        foreach (var m in t.Mappings)
            if (m.Type == 4 && t35++ != 0 && (m.ExtraData?.Length ?? 0) < 4) throw SharpFFException.InvalidData("One or more maps for BlockAddIDType 4 lack extradata");
        foreach (var m in t.Mappings)
            switch (m.Type)
            {
                case 0 or 1:
                    if (_strict && m.Value != 1) throw SharpFFException.InvalidData("Invalid Block Addition Value");
                    break;
                case 4: break;
                case 0x64766343 or 0x64767643: // dvcC, dvvC
                    SetCoded(st, PacketSideDataType.DoviConf, MovDemuxer.DoviConfig(m.ExtraData.AsSpan(0, Math.Min(m.ExtraData?.Length ?? 0, 24))));
                    break;
                case 0x68766345: // hvcE
                    if (m.ExtraData is not { Length: >= 23 }) throw SharpFFException.InvalidData("Invalid hvcE size");
                    SetCoded(st, PacketSideDataType.HevcConf, m.ExtraData);
                    break;
                default:
                    if (_strict && m.Value < 2) throw SharpFFException.InvalidData("Invalid Block Addition value");
                    break;
            }
    }

    // ---------------------------------------------------------------- codecs

    /// <summary>get_qt_codec; normalizes private data that starts with the fourcc instead of its size.</summary>
    private static CodecId GetQtCodec(MkvTrack t, out uint fourcc)
    {
        var tags = t.Type == TypeVideo ? IsomTables.VideoTags : IsomTables.AudioTags;
        if (RiffTags.GetId(tags, BinaryPrimitives.ReadUInt32LittleEndian(t.CodecPrivate)) != CodecId.None)
        {
            var d = new byte[t.PrivateSize + 4];
            BinaryPrimitives.WriteInt32BigEndian(d, d.Length);
            t.Private.CopyTo(d.AsSpan(4));
            (t.CodecPrivate, t.PrivateSize) = (d, d.Length);
        }
        fourcc = BinaryPrimitives.ReadUInt32LittleEndian(t.CodecPrivate.AsSpan(4));
        return RiffTags.GetId(tags, fourcc);
    }

    /// <summary>mka_parse_audio_codec: false when the track is skipped.</summary>
    private bool ParseAudioCodec(MkvTrack t, CodecParameters par, ref int extraOffset)
    {
        var a = t.Audio;
        if (t.CodecId == "A_MS/ACM" && t.PrivateSize >= 14)
        {
            RiffReader.ReadWavHeader(t.Private.ToArray(), par);
            extraOffset = Math.Min(t.PrivateSize, 18);
            return true;
        }
        if (t.CodecId == "A_QUICKTIME" && t.PrivateSize >= 32)
        {
            var id = GetQtCodec(t, out uint fourcc);
            int bits = BinaryPrimitives.ReadUInt16BigEndian(t.CodecPrivate.AsSpan(26));
            uint raw = Bytes.Tag("raw "), twos = Bytes.Tag("twos"), sowt = Bytes.Tag("sowt");
            if (fourcc == 0 && bits is 8 or 16)
            {
                if (fourcc == 0) fourcc = bits == 8 ? raw : twos;
                id = RiffTags.GetId(IsomTables.AudioTags, fourcc);
            }
            if ((fourcc == twos || fourcc == sowt) && bits == 8) id = CodecId.Pcm_s8;
            (par.CodecId, par.CodecTag) = (id, fourcc);
            return true;
        }
        byte[]? extra = null;
        switch (par.CodecId)
        {
            case CodecId.Pcm_s16be:
                par.CodecId = a.BitDepth switch { 8 => CodecId.Pcm_u8, 24 => CodecId.Pcm_s24be, 32 => CodecId.Pcm_s32be, _ => par.CodecId };
                break;
            case CodecId.Pcm_s16le:
                par.CodecId = a.BitDepth switch { 8 => CodecId.Pcm_u8, 24 => CodecId.Pcm_s24le, 32 => CodecId.Pcm_s32le, _ => par.CodecId };
                break;
            case CodecId.Pcm_f32le when a.BitDepth == 64:
                par.CodecId = CodecId.Pcm_f64le;
                break;
            case CodecId.Aac when t.PrivateSize == 0:
                string s = t.CodecId!;
                int profile = s.Contains("MAIN", StringComparison.Ordinal) ? 1 : s.Contains("LC", StringComparison.Ordinal) ? 2 : s.Contains("SSR", StringComparison.Ordinal) ? 3 : 4;
                int sri = AacRateIndex((int)a.SampleRate);
                byte b0 = (byte)(profile << 3 | (sri & 0x0E) >> 1), b1 = (byte)((sri & 1) << 7 | (int)a.Channels << 3);
                extra = s.Contains("SBR", StringComparison.Ordinal) ? [b0, b1, 0x56, 0xE5, (byte)(0x80 | AacRateIndex((int)a.OutSampleRate) << 3)] : [b0, b1];
                break;
            case CodecId.Alac when t.PrivateSize > 0:
                // only the magic cookie is stored: add atom size, tag and version
                extra = new byte[12 + t.PrivateSize];
                BinaryPrimitives.WriteInt32BigEndian(extra, extra.Length);
                "alac"u8.CopyTo(extra.AsSpan(4));
                t.Private.CopyTo(extra.AsSpan(12));
                break;
            case CodecId.Tta:
                if (a.Channels > ushort.MaxValue || a.BitDepth > ushort.MaxValue) return Explode ? throw SharpFFException.InvalidData("Too large audio channel number or bitdepth") : false;
                if (!(a.OutSampleRate is >= 0 and <= int.MaxValue)) throw SharpFFException.InvalidData("invalid TTA sample rate");
                extra = new byte[22];
                "TTA1"u8.CopyTo(extra);
                BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(4), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(6), (ushort)a.Channels);
                BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(8), (ushort)a.BitDepth);
                BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(10), (uint)a.OutSampleRate);
                BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(14), (uint)MathUtil.Rescale((long)(SegmentDuration * TimeScale), (long)a.OutSampleRate, FFConst.TimeBase * 1000L));
                break;
            case CodecId.Ra_144:
                (a.OutSampleRate, a.Channels) = (8000, 1);
                break;
            case CodecId.Ra_288 or CodecId.Cook or CodecId.Atrac3 or CodecId.Sipr:
                if (t.PrivateSize == 0) break;
                ParseRealAudio(t, par, ref extraOffset);
                break;
            case CodecId.Atrac1:
                if (a.Channels > 8) throw SharpFFException.InvalidData("invalid ATRAC1 channel count");
                par.BlockAlign = (int)a.Channels * 212;
                break;
            case CodecId.Flac when t.PrivateSize > 0:
                extraOffset = ParseFlac(t);
                break;
            case CodecId.Wavpack when t.PrivateSize < 2:
                extra = [0x10, 0x04]; // assume version 4.10
                break;
        }
        if (extra is not null) par.ExtraData = extra;
        return true;
    }

    private static void ParseRealAudio(MkvTrack t, CodecParameters par, ref int extraOffset)
    {
        var a = t.Audio;
        var p = t.Private;
        if (p.Length < 46) throw SharpFFException.InvalidData("invalid RealAudio private data");
        int flavor = BinaryPrimitives.ReadUInt16BigEndian(p[22..]);
        a.CodedFrameSize = BinaryPrimitives.ReadInt32BigEndian(p[24..]);
        a.SubPacketH = BinaryPrimitives.ReadUInt16BigEndian(p[40..]);
        a.FrameSize = BinaryPrimitives.ReadUInt16BigEndian(p[42..]);
        a.SubPacketSize = BinaryPrimitives.ReadUInt16BigEndian(p[44..]);
        if (a.CodedFrameSize <= 0 || a.SubPacketH <= 0 || a.FrameSize <= 0) throw SharpFFException.InvalidData("invalid RealAudio private data");
        if (par.CodecId == CodecId.Ra_288)
        {
            if ((a.SubPacketH & 1) != 0 || 2 * a.FrameSize != (long)a.SubPacketH * a.CodedFrameSize) throw SharpFFException.InvalidData("invalid RealAudio private data");
            par.BlockAlign = a.CodedFrameSize;
            t.PrivateSize = 0;
        }
        else
        {
            if (par.CodecId == CodecId.Sipr)
            {
                if (flavor > 3) throw SharpFFException.InvalidData("invalid SIPR flavor");
                a.SubPacketSize = MkvCompression.SiprSubPacketSize[flavor];
                par.BitRate = flavor switch { 0 => 6504, 1 => 8496, 2 => 5000, _ => 16000 };
            }
            else if (a.SubPacketSize <= 0 || a.FrameSize % a.SubPacketSize != 0) throw SharpFFException.InvalidData("invalid RealAudio private data");
            par.BlockAlign = a.SubPacketSize;
            extraOffset = 78;
        }
        if (par.BlockAlign <= 0 || (long)a.SubPacketH * a.FrameSize > int.MaxValue || a.FrameSize * a.SubPacketH < par.BlockAlign)
            throw SharpFFException.InvalidData("invalid RealAudio private data");
        a.Buf = new byte[a.SubPacketH * a.FrameSize];
    }

    private bool ParseAudio(MkvTrack t, MediaStream st, ref int extraOffset)
    {
        var par = st.Par;
        var a = t.Audio;
        var sti = st.State;
        if (!ParseAudioCodec(t, par, ref extraOffset)) return false;
        par.CodecType = MediaType.Audio;
        par.SampleRate = (int)a.OutSampleRate;
        // the layout may be already set by codec private checks above
        if (par.ChannelLayout.Channels <= 0)
        {
            if (a.Channels > int.MaxValue) throw SharpFFException.NotSupported("channel count");
            par.ChannelLayout = ChannelLayout.Unspecified((int)a.Channels);
        }
        if (par.BitsPerCodedSample == 0) par.BitsPerCodedSample = (int)a.BitDepth;
        if (par.CodecId is CodecId.Mp3 or CodecId.Mlp or CodecId.Truehd) st.NeedParsing = ParseMode.Full;
        else if (par.CodecId != CodecId.Aac) st.NeedParsing = ParseMode.Headers;
        if (par.CodecId == CodecId.Aac && a.OutSampleRate == a.SampleRate) t.SbrCoreRate = par.SampleRate;
        if (t.CodecDelay > 0)
        {
            par.InitialPadding = (int)MathUtil.RescaleQ((long)t.CodecDelay, s_ns, new(1, par.SampleRate));
            sti.SkipSamples = par.InitialPadding;
        }
        if (t.SeekPreroll > 0) par.SeekPreroll = (int)MathUtil.RescaleQ((long)t.SeekPreroll, s_ns, new(1, par.SampleRate));
        return true;
    }

    private void ParseVideoCodec(MkvTrack t, CodecParameters par, ref int extraOffset)
    {
        if (t.CodecId == "V_MS/VFW/FOURCC" && t.PrivateSize >= 40)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(t.CodecPrivate);
            // extradata is padded to an even length, yet the size field contains the real length
            if ((size & 1) != 0 && size == t.PrivateSize - 1) t.PrivateSize--;
            t.MsCompat = true;
            par.BitsPerCodedSample = BinaryPrimitives.ReadUInt16LittleEndian(t.CodecPrivate.AsSpan(14));
            par.CodecTag = BinaryPrimitives.ReadUInt32LittleEndian(t.CodecPrivate.AsSpan(16));
            par.CodecId = RiffTags.GetId(RiffTags.Video, par.CodecTag);
            if (par.CodecId == CodecId.None) par.CodecId = RiffTags.GetId(IsomTables.VideoTags, par.CodecTag);
            extraOffset = 40;
            return;
        }
        if (t.CodecId == "V_QUICKTIME" && t.PrivateSize >= 21)
        {
            var id = GetQtCodec(t, out uint fourcc);
            if (id == CodecId.None && fourcc == Bytes.Tag("SMI "))
            {
                fourcc = Bytes.Tag("SVQ3");
                id = RiffTags.GetId(IsomTables.VideoTags, fourcc);
            }
            par.CodecId = id;
            if (id == CodecId.None) Log.Warn("mov FourCC not found");
            if (t.PrivateSize >= 86)
            {
                using var b = new IOReader(new MemoryStream(t.CodecPrivate!, 82, t.PrivateSize - 82));
                var pal = new uint[256];
                if (QtPalette.Read(id, b, out par.BitsPerCodedSample, pal))
                {
                    t.HasPalette = true;
                    t.Palette = new byte[1024];
                    for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(t.Palette.AsSpan(i * 4), pal[i]);
                }
            }
            par.CodecTag = fourcc;
            return;
        }
        switch (par.CodecId)
        {
            case CodecId.Rv10 or CodecId.Rv20 or CodecId.Rv30 or CodecId.Rv40:
                extraOffset = 26;
                break;
            case CodecId.Prores when t.PrivateSize == 4:
                par.CodecTag = BinaryPrimitives.ReadUInt32LittleEndian(t.CodecPrivate);
                break;
            case CodecId.Vp9:
                t.PrivateSize = 0; // nothing in it is needed, and it must not be exported as extradata
                break;
        }
    }

    private void ParseVideo(MkvTrack t, MediaStream st, ref int extraOffset)
    {
        var par = st.Par;
        var v = t.Video;
        if (v.ColorSpace is { Length: 4 }) par.CodecTag = BinaryPrimitives.ReadUInt32LittleEndian(v.ColorSpace);
        ParseVideoCodec(t, par, ref extraOffset);
        par.CodecType = MediaType.Video;
        (par.Width, par.Height) = ((int)v.PixelWidth, (int)v.PixelHeight);
        if (v.Interlaced == 1) par.FieldOrder = MapFieldOrder(v.FieldOrder);
        else if (v.Interlaced == 2) par.FieldOrder = FieldOrder.Progressive;

        ulong wMul = 1, hMul = 1;
        if (v.StereoMode is > 0 and < 15)
        {
            var s = MkvCodecTags.Stereo3D[v.StereoMode];
            if (s.HalfWidth) wMul = 2;
            if (s.HalfHeight) hMul = 2;
        }
        const ulong none = ulong.MaxValue, max = long.MaxValue;
        if (v.DisplayUnit < 4 && v.DisplayWidth is not (0 or none) && v.DisplayHeight is not (0 or none)
            && v.CroppedHeight < max / v.DisplayWidth / wMul && v.CroppedWidth < max / v.DisplayHeight / hMul)
            st.SampleAspectRatio = Rational.Reduce((long)(v.CroppedHeight * v.DisplayWidth * wMul), (long)(v.CroppedWidth * v.DisplayHeight * hMul));
        if (v.CroppedWidth != v.PixelWidth || v.CroppedHeight != v.PixelHeight)
        {
            var d = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(d, (uint)v.CropT);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), (uint)v.CropB);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(8), (uint)v.CropL);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), (uint)v.CropR);
            SetCoded(st, PacketSideDataType.FrameCropping, d);
        }
        if (par.CodecId != CodecId.Hevc) st.NeedParsing = ParseMode.Headers;

        if (t.DefaultDuration != 0)
        {
            uint div = t.DefaultDuration <= long.MaxValue ? 1u : 2;
            st.AvgFrameRate = Rational.Reduce(1000000000 / div, (long)(t.DefaultDuration / div), 30000);
            if (st.AvgFrameRate.Num < st.AvgFrameRate.Den * 1000L && st.AvgFrameRate.Num > st.AvgFrameRate.Den * 5L) st.RealFrameRate = st.AvgFrameRate;
        }
        if (v.StereoMode is > 0 and < 15) Meta.Set(st.Metadata, "stereo_mode", MkvCodecTags.StereoModes[v.StereoMode]);
        if (v.AlphaMode != 0) Meta.Set(st.Metadata, "alpha_mode", "1");
        // if we have a virtual track, mark the real tracks
        foreach (var plane in t.Planes)
        {
            if (plane.Type >= 3) continue;
            var real = Tracks.Find(x => x.Uid == plane.Uid && x.Stream is not null);
            if (real is not null) Meta.Set(real.Stream!.Metadata, "stereo_mode", $"{(plane.Type switch { 0 => "left", 1 => "right", _ => "background" })}_{st.Index}");
        }
        if (v.StereoMode < 15 && MkvCodecTags.Stereo3D[v.StereoMode].Type >= 0)
        {   // AVStereo3D: type, flags, view, primary eye, baseline, disparity adjustment, horizontal field of view
            var d = new byte[36];
            d[0] = (byte)MkvCodecTags.Stereo3D[v.StereoMode].Type;
            d[4] = MkvCodecTags.Stereo3D[v.StereoMode].Invert ? (byte)1 : (byte)0;
            PutRational(d.AsSpan(20), new(0, 1));
            PutRational(d.AsSpan(28), new(0, 1));
            SetCoded(st, PacketSideDataType.Stereo3d, d);
        }
        ParseColor(st, v);
        ParseProjection(st, v);
    }

    private static void ParseSubtitle(MkvTrack t, MediaStream st)
    {
        var par = st.Par;
        if (par.CodecId == CodecId.Arib_caption && t.PrivateSize == 3)
        {
            int component = t.CodecPrivate![0], data = t.CodecPrivate[1] << 8 | t.CodecPrivate[2];
            if (data == 8 && component is >= 0x30 and <= 0x37) par.Profile = 0;
            else if (data == 0x12 && component == 0x87) par.Profile = 1;
            t.PrivateSize = 0;
        }
        else if (par.CodecId == CodecId.Webvtt)
            st.Disposition |= t.CodecId switch
            {
                "D_WEBVTT/CAPTIONS" => Disposition.Captions, "D_WEBVTT/DESCRIPTIONS" => Disposition.Descriptions, "D_WEBVTT/METADATA" => Disposition.Metadata,
                _ => 0,
            };
    }

    private static bool TrustDefaultDuration(MkvTrack t, CodecParameters par) => t.DefaultDuration != 0
        && !(t.Audio.SampleRate == 8000 && par.CodecId == CodecId.Ac3 && (t.Audio.SampleRate != par.SampleRate || par.FrameSize == 0));

    /// <summary>mka_setup_exact_timestamps: timestamps in samples, from the packet lengths, when the container's clock is coarser than a sample.</summary>
    private static void SetupExactTimestamps(MkvTrack t, MediaStream st)
    {
        var par = st.Par;
        int rate = par.CodecId == CodecId.Opus ? 48000 : par.SampleRate, samples = 0;
        if (t.MsCompat || t.Audio.Buf is not null || st.NeedParsing is ParseMode.Full or ParseMode.FullRaw || rate <= 0) return;
        if (Rational.Compare(st.TimeBase, new(1, rate)) <= 0) return;
        switch (par.CodecId)
        {
            case CodecId.Opus: break;
            case CodecId.Vorbis: return; // packets mix block sizes, so no grid places a packet after a seek
            case CodecId.Aac:
                if (!Mpeg4AudioConfig.TryParse(par.ExtraData, true, out var cfg) || cfg.SampleRate <= 0) return;
                int frameRate = cfg.ObjectType == AudioObjectType.ErAacEld && cfg.Sbr == 1 ? cfg.ExtSampleRate : cfg.SampleRate;
                if (cfg.FrameLength <= 0 || frameRate <= 0 || (long)cfg.FrameLength * rate % frameRate != 0) return;
                samples = (int)((long)cfg.FrameLength * rate / frameRate);
                break;
            default:
                if (TrustDefaultDuration(t, par)) samples = (int)MathUtil.Rescale((long)t.DefaultDuration, rate, 1000000000);
                if (samples <= 0) return;
                break;
        }
        t.ExactAudio = true;
        t.PacketSamples = samples;
        t.TickTb = st.TimeBase;
        t.NextPts = t.GridOrigin = FFConst.NoPts;
        t.TsTolerance = MathUtil.RescaleQRnd(1, t.TickTb, new(1, rate), Rounding.Up);
        t.CodecDelayTb = MathUtil.RescaleQ((long)t.CodecDelay, s_ns, new(1, rate));
        st.SetTimeBase(1, rate);
    }

    private void CheckDimensions(MkvTrack t)
    {
        var v = t.Video;
        if (t.DefaultDuration == 0 && v.FrameRate > 0)
        {
            double d = 1000000000 / v.FrameRate;
            if (d is <= ulong.MaxValue and >= 0) t.DefaultDuration = (ulong)d;
        }
        ulong none = v.PixelWidth != 0 || v.PixelHeight != 0 ? 0u : 1;
        if (_strict && (v.PixelWidth == 0 || v.PixelHeight == 0) || v.CropL >= int.MaxValue - v.CropR || v.CropT >= int.MaxValue - v.CropB || v.CropL + v.CropR >= v.PixelWidth + none || v.CropT + v.CropB >= v.PixelHeight + none)
            throw SharpFFException.InvalidData($"Invalid coded dimensions {v.PixelWidth}x{v.PixelHeight} [{v.CropL}, {v.CropR}, {v.CropT}, {v.CropB}].");
        v.CroppedWidth = v.PixelWidth - v.CropL - v.CropR;
        v.CroppedHeight = v.PixelHeight - v.CropT - v.CropB;
        if (v.DisplayUnit != 0) return;
        if (v.DisplayWidth == ulong.MaxValue) v.DisplayWidth = v.CroppedWidth;
        if (v.DisplayHeight == ulong.MaxValue) v.DisplayHeight = v.CroppedHeight;
    }

    private void ParseTracks()
    {
        foreach (var t in Tracks)
        {
            if (t.Type is not (TypeVideo or TypeAudio or TypeSubtitle or TypeMetadata) || t.CodecId is not { } codec) continue;
            char c = codec.Length > 0 ? codec[0] : '\0';
            if (!(t.Type switch { TypeAudio => c == 'A', TypeVideo => c == 'V', _ => c is 'D' or 'S' })) continue;
            if (!(t.Audio.SampleRate is >= 0 and <= int.MaxValue)) t.Audio.SampleRate = 8000;
            if (t.Type == TypeVideo) CheckDimensions(t);
            else if (t.Type == TypeAudio && t.Audio.OutSampleRate == 0) t.Audio.OutSampleRate = t.Audio.SampleRate;
            string? keyId = ParseEncodings(t);

            var st = t.Stream = NewStream();
            var par = st.Par;
            foreach (var (str, id) in MkvCodecTags.Mkv)
                if (codec.StartsWith(str, StringComparison.Ordinal))
                {
                    par.CodecId = id;
                    break;
                }
            if (t.FlagDefault != 0) st.Disposition |= Disposition.Default;
            if (t.FlagForced != 0) st.Disposition |= Disposition.Forced;
            if (t.FlagComment != 0) st.Disposition |= Disposition.Comment;
            if (t.FlagHearingImpaired != 0) st.Disposition |= Disposition.HearingImpaired;
            if (t.FlagVisualImpaired != 0) st.Disposition |= Disposition.VisualImpaired;
            if (t.HasFlagOriginal) st.Disposition |= t.FlagOriginal != 0 ? Disposition.Original : Disposition.Dub;
            if (keyId is not null) Meta.Set(st.Metadata, "enc_key_id", keyId);
            if (t.Language != "und") Meta.Set(st.Metadata, "language", t.Language!);
            if (t.Name is not null) Meta.Set(st.Metadata, "title", t.Name);
            if (t.TimeScale < 0.01) t.TimeScale = 1.0;
            if (TimeScale * t.TimeScale > uint.MaxValue) throw SharpFFException.InvalidData("invalid TimestampScale");
            st.SetTimeBase((long)(uint)(TimeScale * t.TimeScale), 1000000000);
            t.CodecDelayTb = MathUtil.RescaleQ((long)t.CodecDelay, s_ns, st.TimeBase);

            ulong type = par.CodecId == CodecId.Webvtt ? TypeSubtitle : t.Type;
            int extraOffset = 0;
            switch (type)
            {
                case TypeAudio:
                    if (!ParseAudio(t, st, ref extraOffset)) continue;
                    break;
                case TypeVideo:
                    ParseVideo(t, st, ref extraOffset);
                    break;
                case TypeSubtitle:
                    ParseSubtitle(t, st);
                    par.CodecType = MediaType.Subtitle;
                    if (t.FlagTextDescriptions != 0) st.Disposition |= Disposition.Descriptions;
                    break;
            }
            if (par.CodecId == CodecId.None) Log.Warn($"Unknown/unsupported AVCodecID {codec}.");
            if (par.ExtraData.Length == 0 && t.PrivateSize > extraOffset) par.ExtraData = t.Private[extraOffset..].ToArray();
            if (type == TypeAudio && _bestFit) SetupExactTimestamps(t, st);
            ParseBlockAdditionMappings(st, t);
        }
    }
}
