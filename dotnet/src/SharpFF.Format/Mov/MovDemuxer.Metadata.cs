// Port of the metadata atoms of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private static byte[] ReadSize(IOReader pb, long n)
    {
        if (n is < 0 or > int.MaxValue) throw SharpFFException.InvalidData("invalid atom size");
        return RiffReader.ReadExtraData(pb, (int)n);
    }

    private static string FourCCString(uint t)
    {   // av_fourcc_make_string
        var sb = new StringBuilder(8);
        for (int i = 0; i < 4; i++, t >>= 8)
        {
            char c = (char)(t & 0xff);
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or ' ' or '-' or '_') sb.Append(c);
            else sb.Append('[').Append((int)c).Append(']');
        }
        return sb.ToString();
    }

    private static int PutUtf8(Span<byte> dst, int cp) => new Rune(cp).EncodeToUtf8(dst);

    /// <summary>mov_read_mac_string with the output capacity of mov_read_udta_string.</summary>
    private static string ReadMacString(IOReader pb, int len, int max)
    {
        var tmp = ReadUpTo(pb, len);
        var o = ArrayPool<byte>.Shared.Rent(tmp.Length * 3 + 4);
        int n = 0;
        foreach (byte b in tmp) n += PutUtf8(o.AsSpan(n), b < 0x80 ? b : MovMetaKey.MacToUnicode[b - 0x80]);
        string s = RiffReader.CString(o.AsSpan(0, Math.Min(n, max)));
        ArrayPool<byte>.Shared.Return(o);
        return s;
    }

    private static byte[] ReadUpTo(IOReader pb, long len)
    {
        if (pb.Length >= 0) len = Math.Min(len, Math.Max(0, pb.Length - pb.Position));
        return pb.ReadBytes((int)Math.Min(len, 1 << 28));
    }

    /// <summary>mov_read_compressor_name.</summary>
    private static string ReadCompressorName(IOReader pb, bool preferUtf8)
    {
        Span<byte> f = stackalloc byte[32], o = stackalloc byte[3 * 31];
        f.Clear();
        int size = pb.ReadExact(f), len = Math.Min((int)f[0], 31);
        if (size <= len) return "";
        var s = f.Slice(1, len);
        if (preferUtf8 && System.Text.Unicode.Utf8.IsValid(s)) return RiffReader.CString(s);
        int n = 0;
        foreach (byte b in s) n += PutUtf8(o[n..], b < 0x80 ? b : MovMetaKey.MacToUnicode[b - 0x80]);
        return RiffReader.CString(o[..n]);
    }

    /// <summary>Stream being parsed (get_curr_st), or null outside a trak.</summary>
    private MediaStream? CurrentStream => Streams.Count < 1 ? null : _currentItem != -1 ? Item(_currentItem)?.Stream : _trakIndex < 0 ? null : Streams[^1];
    private MediaStream? LastStream => Streams.Count < 1 ? null : Streams[^1];
    private static MovTrack Track(MediaStream st) => (MovTrack)st.Tag!;

    private void ReadCovr(IOReader pb, uint type, long len)
    {
        CodecId id;
        switch (type)
        {
            case 0xd: id = CodecId.Mjpeg; break;
            case 0xe: id = CodecId.Png; break;
            case 0x1b: id = CodecId.Bmp; break;
            default:
                Log.Warn($"Unknown cover type: 0x{type:x}.");
                pb.Skip(len);
                return;
        }
        long pos = pb.Position;
        var data = ReadUpTo(pb, len);
        if (data.Length == 0 && len > 0) throw new SharpFFException(ErrorCode.EndOfFile, "Error parsing cover art.");
        var st = NewStream();
        var pkt = new Packet { StreamIndex = st.Index, Flags = PacketFlags.Key, Position = pos };
        pkt.CopyFrom(data);
        st.AttachedPic = pkt;
        st.Disposition |= Disposition.AttachedPic;
        st.Par.CodecType = MediaType.Video;
        st.Tag = new MovTrack { Id = st.Id };
        if (data.Length >= 8 && id != CodecId.Bmp)
            id = data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]) ? CodecId.Png : CodecId.Mjpeg;
        st.Par.CodecId = id;
    }

    private void ReadLoci(IOReader pb, long len)
    {
        if (len < 4 + 2 + 1 + 1 + 4 + 4 + 4) throw SharpFFException.InvalidData("loci too short");
        pb.Skip(4);
        string language = Isom.Language(pb.ReadU16BE());
        len -= 6;
        // avio_get_str into a 101 byte buffer, then cut at 99 bytes on a character boundary
        var raw = new List<byte>(101);
        long used = 0;
        while (used < len)
        {
            used++;
            byte b = pb.ReadByte();
            if (b == 0) break;
            if (raw.Count < 100) raw.Add(b);
        }
        len -= used;
        int cut = Math.Min(raw.Count, 99);
        while (cut > 0 && cut < raw.Count && (raw[cut] & 0xc0) == 0x80) cut--;
        string place = Utf8Text.Decode([.. raw.Take(cut)]);
        if (len < 1) throw SharpFFException.InvalidData("place name too long");
        pb.Skip(1);
        if (--len < 12) throw SharpFFException.InvalidData($"loci too short ({len} bytes left, need at least 12)");
        int longitude = (int)pb.ReadU32BE(), latitude = (int)pb.ReadU32BE(), altitude = (int)pb.ReadU32BE();
        static long R(int v, double s) => (long)Math.Round(Math.Abs(v * (s / (1 << 16))), MidpointRounding.ToEven);
        long lat = R(latitude, 10000.0), lon = R(longitude, 10000.0), alt = R(altitude, 1000.0);
        string buf = string.Create(CultureInfo.InvariantCulture, $"{(latitude < 0 ? '-' : '+')}{lat / 10000:00}.{lat % 10000:0000}{(longitude < 0 ? '-' : '+')}{lon / 10000:000}.{lon % 10000:0000}{(altitude < 0 ? '-' : '+')}{alt / 1000:000}.{alt % 1000:000}/{place}");
        if (language.Length > 0 && language != "und") Meta.Set(Metadata, "location-" + language, buf);
        Meta.Set(Metadata, "location", buf);
    }

    /// <summary>mov_metadata_3gp: 3GPP TS 26.244 user data box or tnam, after its version and flags.</summary>
    private static void Read3gp(IOReader pb, long len, string key, Dictionary<string, string> metadata)
    {
        if (key == "date")
        {
            if (len >= 2) Meta.Set(metadata, key, pb.ReadU16BE().ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (len < 3 || len >= int.MaxValue / 2) return;
        string language = Isom.Language(pb.ReadU16BE());
        var d = ReadUpTo(pb, len - 2);
        if (d.Length == 0) return;
        string s;
        int rest;
        if (d[0] is 0xFE or 0xFF)
        {
            if (len - 2 < 2 || d.Length < 2) return;
            var u = d.AsSpan(2);
            int n = 0;
            while (n + 1 < u.Length && (u[n] | u[n + 1]) != 0) n += 2;
            s = (d[0] == 0xFE ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(u[..n]);
            rest = 2 + Math.Min(n + 2, u.Length);
        }
        else
        {
            int z = d.AsSpan().IndexOf((byte)0);
            s = Utf8Text.Decode(d.AsSpan(0, z < 0 ? d.Length : z));
            rest = z < 0 ? d.Length : z + 1;
        }
        Meta.Set(metadata, key, s);
        if (language.Length > 0 && language != "und") Meta.Set(metadata, $"{key}-{language}", s);
        if (rest < d.Length && key == "album" && d[rest] != 0) Meta.Set(metadata, "track", d[rest].ToString(CultureInfo.InvariantCulture));
    }

    private void ReadHmmt(IOReader pb, long len)
    {
        if (len < 2 || _ignoreChapters) return;
        uint n = pb.ReadU32BE();
        if (n > len / 4) throw SharpFFException.InvalidData("invalid HMMT count");
        for (int i = 0; i < n && !pb.Eof; i++) NewChapter(i, new Rational(1, 1000), (int)pb.ReadU32BE(), FFConst.NoPts, null);
        if (pb.Eof) throw SharpFFException.InvalidData("truncated HMMT");
    }

    private void ParseValue(IOReader pb, MetaParse kind, long len, string key)
    {
        string v;
        switch (kind)
        {
            case MetaParse.TrackOrDisc:
                pb.ReadU16BE();
                short current = (short)pb.ReadU16BE(), total = len >= 6 ? (short)pb.ReadU16BE() : (short)0;
                v = total == 0 ? $"{current}" : $"{current}/{total}";
                break;
            case MetaParse.Int8Padded:
                pb.Skip(3);
                v = $"{pb.ReadByte()}";
                break;
            case MetaParse.Int8: v = $"{pb.ReadByte()}"; break;
            default:
                pb.ReadByte();
                int genre = pb.ReadByte();
                if (genre < 1 || genre > IsomTables.Genres.Length) return;
                v = IsomTables.Genres[genre - 1];
                break;
        }
        Meta.Set(Metadata, key, v);
    }

    /// <summary>av_fourcc_make_string.</summary>
    private static string FourCc(uint tag)
    {
        string s = "";
        for (int i = 0; i < 4; i++, tag >>= 8)
            s += (char)(byte)tag is var c && (char.IsAsciiLetterOrDigit(c) || ". -_".Contains(c)) ? c : $"[{(byte)tag}]";
        return s;
    }

    /// <summary>mov_read_udta_string.</summary>
    private void ReadUdtaString(IOReader pb, MovAtom atom)
    {
        var metadata = _trakIndex >= 0 && _trakIndex < Streams.Count ? Streams[_trakIndex].Metadata : Metadata;
        if (atom.Type == Bytes.Tag("HMMT")) { ReadHmmt(pb, atom.Size); return; }
        if (atom.Type == Bytes.Tag("loci")) { ReadLoci(pb, atom.Size); return; }
        var info = MovMetaKey.Find(string.Create(4, atom.Type, static (d, t) => { for (int i = 0; i < 4; i++, t >>= 8) d[i] = (char)(t & 0xff); }));
        string? key = info.Key;
        bool raw = info.Raw;
        if (_exportXmp && atom.Type == Bytes.Tag("XMP_")) (key, raw) = ("xmp", true);
        uint dataType = 0, langcode = 0;
        string language = "";
        while (true)
        {
            long strSize;
            if (_itunesMetadata && atom.Size > 8)
            {
                int dataSize = (int)pb.ReadU32BE();
                uint tag = pb.ReadU32LE();
                if (tag != Bytes.Tag("data") || dataSize > atom.Size || dataSize < 16) return;
                dataType = pb.ReadU32BE();
                pb.ReadU32BE();
                strSize = dataSize - 16;
                atom.Size -= 16;
                bool covr = atom.Type == Bytes.Tag("covr");
                if (key is null && _foundHdlrMdta && _metaKeys.Length > 0)
                {
                    uint index = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(atom.Type);
                    if (index < _metaKeys.Length && index > 0) key = _metaKeys[index];
                    else if (!covr) Log.Warn($"The index of 'data' is out of range: {(int)index} < 1 or >= {_metaKeys.Length}.");
                }
                if (covr || key == "com.apple.quicktime.artwork")
                {
                    ReadCovr(pb, dataType, strSize);
                    atom.Size -= strSize;
                    if (atom.Size > 8) continue;
                    return;
                }
            }
            else if (atom.Size > 4 && (key is not null || _exportAll) && !_itunesMetadata && !raw)
            {
                strSize = pb.ReadU16BE();
                if (strSize > atom.Size)
                {
                    raw = true;
                    pb.Skip(-2);
                    Log.Warn("UDTA parsing failed retrying raw");
                    continue;
                }
                langcode = pb.ReadU16BE();
                language = Isom.Language(langcode);
                atom.Size -= 4;
                if (info.Tgp && strSize == 0 && langcode == 0)
                {
                    Read3gp(pb, atom.Size, key!, metadata);
                    return;
                }
            }
            else strSize = atom.Size;

            if (_exportAll) key ??= FourCc(atom.Type);
            if (key is null) return;
            if (atom.Size < 0 || strSize >= int.MaxValue / 2) throw SharpFFException.InvalidData("invalid metadata size");
            if (info.Parse != MetaParse.None)
            {
                ParseValue(pb, info.Parse, strSize, key);
                return;
            }
            string s;
            if (!raw && (dataType == 3 || dataType == 0 && (langcode < 0x400 || langcode == 0x7fff))) s = ReadMacString(pb, (int)strSize, (int)strSize * 2);
            else if (dataType == 21)
                s = (strSize switch
                {
                    1 => (sbyte)pb.ReadByte(), 2 => (short)pb.ReadU16BE(), 3 => (int)(pb.ReadU24BE() << 8) >> 8, 4 => (int)pb.ReadU32BE(), 8 => (long)pb.ReadU64BE(), _ => 0L,
                }).ToString(CultureInfo.InvariantCulture);
            else if (dataType == 22)
                s = (strSize switch
                {
                    1 => pb.ReadByte(), 2 => pb.ReadU16BE(), 3 => pb.ReadU24BE(), 4 => pb.ReadU32BE(), 8 => pb.ReadU64BE(), _ => 0UL,
                }).ToString(CultureInfo.InvariantCulture);
            else if (dataType == 23 && strSize >= 4)
            {
                float f = BitConverter.UInt32BitsToSingle(pb.ReadU32BE());
                s = float.IsNaN(f) ? float.IsNegative(f) ? "-nan" : "nan" : float.IsInfinity(f) ? f < 0 ? "-inf" : "inf"
                    : f == 0 ? float.IsNegative(f) ? "-0" : "0" : ((double)f).ToString("0.00000000e+00", CultureInfo.InvariantCulture);
            }
            else if (dataType > 1 && dataType != 4)
            {
                Log.Warn($"Skipping unhandled metadata {key} of type {dataType}");
                return;
            }
            else s = RiffReader.CString(ReadSize(pb, strSize));

            Meta.Set(metadata, key, _itunesMetadata && Meta.Get(metadata, key) is not null ? ";" + s : s, append: _itunesMetadata);
            if (language.Length > 0 && language != "und") Meta.Set(metadata, $"{key}-{language}", s);
            if (key == "encoder" && s.StartsWith("HandBrake "))
            {
                var v = s[10..].Split('.', ' ');
                if (v.Length >= 3 && int.TryParse(v[0], out int major) && int.TryParse(v[1], out int minor) && int.TryParse(v[2], out int micro))
                    _handbrakeVersion = 1000000 * major + 1000 * minor + micro;
            }
            atom.Size -= strSize;
            if (!(_itunesMetadata && atom.Size > 8)) return;
        }
    }

    private void ReadChpl(IOReader pb, MovAtom atom)
    {
        if (_ignoreChapters || (atom.Size -= 5) < 0) return;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        if (version != 0) pb.ReadU32BE();
        int n = pb.ReadByte();
        for (int i = 0; i < n; i++)
        {
            if (atom.Size < 9) return;
            long start = (long)pb.ReadU64BE();
            int len = pb.ReadByte();
            if ((atom.Size -= 9 + len) < 0) return;
            NewChapter(i, new Rational(1, 10000000), start, FFConst.NoPts, RiffReader.CString(ReadSize(pb, len)));
        }
    }

    private void ReadHdlr(IOReader pb, MovAtom atom)
    {
        pb.ReadU32BE();
        pb.ReadU32LE(); // component type
        uint type = pb.ReadU32LE();
        if (_trakIndex < 0)
        {   // meta not inside a trak
            if (type == Bytes.Tag("mdta")) _foundHdlrMdta = true;
            return;
        }
        var st = Streams[^1];
        if (type == Bytes.Tag("vide")) st.Par.CodecType = MediaType.Video;
        else if (type == Bytes.Tag("soun")) st.Par.CodecType = MediaType.Audio;
        else if (type == Bytes.Tag("m1a ")) st.Par.CodecId = CodecId.Mp2;
        else if (type == Bytes.Tag("subp") || type == Bytes.Tag("clcp")) st.Par.CodecType = MediaType.Subtitle;
        pb.Skip(12); // manufacturer, flags, flags mask
        long titleSize = atom.Size - 24;
        if (titleSize <= 0) return;
        var title = ReadSize(pb, titleSize);
        if (title[0] == 0) return;
        int off = !_isom && title[0] == titleSize - 1 ? 1 : 0;
        Meta.Set(st.Metadata, "handler_name", RiffReader.CString(title.AsSpan(off)), overwrite: false);
    }

    private static void ReadCreationTime(IOReader pb, Dictionary<string, string> metadata, int version)
    {
        long time;
        if (version == 1)
        {
            time = (long)pb.ReadU64BE();
            pb.ReadU64BE();
            if (time < 0) return;
        }
        else
        {
            time = pb.ReadU32BE();
            pb.ReadU32BE();
            if (time is > 0 and < 2082844800)
            {
                Log.Warn("Detected creation time before 1970, parsing as unix timestamp.");
                time += 2082844800;
            }
        }
        if (time == 0) return;
        time -= 2082844800;
        if (unchecked(time * 1000000) / 1000000 != time) return;
        // ff_dict_set_timestamp (av_dict_set_timestamp); years beyond 9999 cannot be formatted
        if (time > DateTimeOffset.MaxValue.ToUnixTimeSeconds() || time < DateTimeOffset.MinValue.ToUnixTimeSeconds()) return;
        Meta.Set(metadata, "creation_time", DateTimeOffset.FromUnixTimeSeconds(time).ToString("yyyy-MM-dd'T'HH:mm:ss'.000000Z'", CultureInfo.InvariantCulture));
    }
}
