// Port of libavcodec/exif.c, parts of libavcodec/tiff_common.c and exif_attach_ifd of libavcodec/decode.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>EXIF data of images: becomes the display matrix, the tags and the EXIF side data of the frame.</summary>
public static class Exif
{
    private const int EntrySize = 12, IfdExtra = 6;
    private const int Byte = 1, Text = 2, Short = 3, Long = 4, Rational = 5, SByte = 6, Undefined = 7, SShort = 8, SLong = 9, SRational = 10, Float = 11, Double = 12, Ifd = 13;
    private const int MakerNote = 0x927c, OrientationTag = 0x112, ExifIfd = 0x8769, WidthTag = 0x100, HeightTag = 0x101, PixelX = 0xa002, PixelY = 0xa003;
    /// <summary>AV_FRAME_DATA_EXIF.</summary>
    public const int FrameSideDataType = 31;

    private static ReadOnlySpan<byte> Sizes => [0, 1, 1, 2, 4, 8, 1, 1, 2, 4, 8, 4, 8, 4];

    /// <summary>AVExifEntry. One of Numbers (two per rational), Reals, Bytes and Entries has the value.</summary>
    internal sealed class Entry
    {
        public int Id, Type, Count;
        public long[] Numbers = [];
        public double[] Reals = [];
        public byte[] Bytes = [], Lead = [];
        public List<Entry> Entries = [];
        public int PayloadSize => Count * Sizes[Type];
        public bool Has(int id, int type) => Id == id && Count > 0 && Type == type;
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        public readonly ReadOnlySpan<byte> Data = data;
        public int Pos;
        public bool Le;
        public readonly int Left => Data.Length - Pos;
        public void Seek(int pos) => Pos = Math.Clamp(pos, 0, Data.Length);

        private ReadOnlySpan<byte> Take(int n)
        {
            var s = Left < n ? default : Data.Slice(Pos, n);
            Pos = Left < n ? Data.Length : Pos + n;
            return s;
        }

        public int U16() => Take(2) is { Length: 2 } s ? Le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s) : 0;
        public int I32() => Take(4) is { Length: 4 } s ? Le ? BinaryPrimitives.ReadInt32LittleEndian(s) : BinaryPrimitives.ReadInt32BigEndian(s) : 0;
        public double F64() => Take(8) is { Length: 8 } s ? Le ? BinaryPrimitives.ReadDoubleLittleEndian(s) : BinaryPrimitives.ReadDoubleBigEndian(s) : 0;
        public byte[] Bytes(int n) => Take(n).ToArray();
    }

    /// <summary>The limits against directories that contain each other: those for guessed structures are separate.</summary>
    private sealed class Budget(int size)
    {
        public readonly int[] Entries = [size / EntrySize, size / EntrySize], Bytes = [size, size];
    }

    /// <summary>The data (with a TIFF header) without its orientation tag; null if it is damaged, empty if nothing is left.</summary>
    public static byte[]? WithoutOrientation(ReadOnlySpan<byte> d)
    {
        if (Parse(d) is not { } ifd) return null;
        int i = ifd.FindIndex(static e => e.Id == OrientationTag);
        if (i >= 0) ifd.RemoveAt(i);
        return ifd.Count > 0 ? Write(ifd) : [];
    }

    /// <summary>The headroom of Apple's gain maps, from the maker note; 0 if there is none.</summary>
    public static double AppleHeadroom(ReadOnlySpan<byte> d)
    {
        var note = Parse(d)?.Find(static e => e.Id == ExifIfd)?.Entries.Find(static e => e.Id == MakerNote)?.Entries;
        Entry? tag33 = note?.Find(static e => e.Id == 0x21), tag48 = note?.Find(static e => e.Id == 0x30);
        if (tag33 is null && tag48 is null || tag33 is not null and not { Type: SRational, Count: > 0 } || tag48 is not null and not { Type: SRational, Count: > 0 }) return 0;
        double a = Value(tag33), b = Value(tag48);
        return a < 1.0 ? b <= 0.01 ? -20.0 * b + 1.8 : -0.101 * b + 1.601 : b <= 0.01 ? -70.0 * b + 3.0 : -0.303 * b + 2.303;

        static double Value(Entry? e) => e is null ? 0 : e.Numbers[0] / (double)e.Numbers[1];
    }

    /// <summary>av_exif_parse_buffer for data with a TIFF header; null when it is damaged.</summary>
    internal static List<Entry>? Parse(ReadOnlySpan<byte> d)
    {
        var r = new Reader(d);
        if (d.Length < 8 || d[0] != d[1] || d[0] is not ((byte)'I' or (byte)'M')) return null;
        r.Le = d[0] == 'I';
        r.Pos = 2;
        if (r.U16() != 42) return null;
        r.Seek(r.I32());
        return ParseDirectories(ref r);
    }

    /// <summary>av_exif_parse_buffer with AV_EXIF_ASSUME_LE and av_exif_ifd_to_dict: a bare little endian directory. False when it is damaged.</summary>
    public static bool ReadTags(ReadOnlySpan<byte> d, Dictionary<string, string> tags)
    {
        var r = new Reader(d) { Le = true };
        if (ParseDirectories(ref r) is not { } ifd) return false;
        AddTags(ifd, "", tags);
        return true;
    }

    private static List<Entry>? ParseDirectories(ref Reader r)
    {
        var budget = new Budget(r.Data.Length);
        List<Entry> ifd = [];
        List<int> offsets = [r.Pos];
        int next = ParseList(ref r, 0, budget, ifd, 0);
        if (next < 0) return null;
        if (next == 0) return ifd;
        r.Seek(next);
        for (int tag = 0xfffc; tag > 0xffec; tag--) // more directories at the top level
        {
            if (offsets.Contains(next)) break;
            offsets.Add(next);
            List<Entry> extra = [];
            next = ParseList(ref r, 0, budget, extra, 1);
            if (next < 0) break;
            r.Seek(next);
            Set(ifd, new Entry { Id = tag, Type = Ifd, Count = 1, Entries = extra });
            if (next == 0 || r.Left <= 0) break;
        }
        return ifd;
    }

    /// <summary>exif_parse_ifd_list: the offset of the next directory, or -1.</summary>
    private static int ParseList(ref Reader r, int depth, Budget budget, List<Entry> ifd, int guess)
    {
        if (r.Left < 2) return -1;
        int n = r.U16();
        if (r.Left < n * EntrySize || n > 4096 || n > budget.Entries[guess]) return -1;
        budget.Entries[guess] -= n;
        for (int i = 0; i < n; i++)
        {
            var e = new Entry();
            ifd.Add(e);
            if (!ParseEntry(ref r, depth, budget, e, guess)) return -1;
        }
        return Math.Max(r.I32(), -1);
    }

    private static bool ParseEntry(ref Reader r, int depth, Budget budget, Entry e, int guess)
    {
        if (depth > 3) return false;
        int start = r.Pos;
        e.Id = r.U16();
        int type = r.U16(), count = r.I32(), payload = r.I32();
        bool ok = true;
        if (type != 0)
        {
            if (type > Ifd || (uint)count >= int.MaxValue / 8) return false;
            bool isIfd = type == Ifd || e.Id is ExifIfd or 0x8825 or 0xa005 or MakerNote;
            int lead = 0;
            if (isIfd)
            {
                if (payload == 0) goto end;
                r.Seek(payload);
                if (e.Id == MakerNote)
                {
                    lead = MakerNoteOffset(r.Data[r.Pos..]);
                    if (lead < 0) isIfd = false;
                }
            }
            if (isIfd)
            {
                (e.Type, e.Count) = (Ifd, 1);
                if (lead > 0) e.Lead = r.Bytes(lead);
                ok = ParseList(ref r, depth + 1, budget, e.Entries, guess | (e.Id == MakerNote ? 1 : 0)) >= 0;
                if (!ok)
                {
                    e.Entries.Clear();
                    isIfd = e.Id != MakerNote; // probably it was not a directory
                }
            }
            if (!isIfd)
            {
                (e.Type, e.Count, e.Lead) = (type == Ifd ? Undefined : type, count, []);
                r.Seek(count * Sizes[type] > 4 ? payload : start + 8);
                ok = ReadValues(ref r, budget, e, guess);
            }
        }
    end:
        r.Seek(start + EntrySize);
        return ok;
    }

    private static bool ReadValues(ref Reader r, Budget budget, Entry e, int guess)
    {
        long size = (long)Sizes[e.Type] * e.Count;
        if (size > r.Left || size > budget.Bytes[guess]) return false;
        budget.Bytes[guess] -= (int)size;
        switch (e.Type)
        {
            case Short or Long or SShort or SLong or Rational or SRational:
                e.Numbers = new long[e.Type is Rational or SRational ? 2 * e.Count : e.Count];
                foreach (ref long v in e.Numbers.AsSpan()) v = e.Type switch { Short => r.U16(), SShort => (short)r.U16(), Long => (uint)r.I32(), _ => r.I32() };
                return true;
            case Double or Float:
                e.Reals = new double[e.Count];
                foreach (ref double v in e.Reals.AsSpan()) v = e.Type == Double ? r.F64() : BitConverter.Int32BitsToSingle(r.I32());
                return true;
            default:
                e.Bytes = r.Bytes(e.Count);
                return true;
        }
    }

    /// <summary>exif_get_makernote_offset: the length of what precedes the directory in the maker note, or -1 if there is none.</summary>
    private static int MakerNoteOffset(ReadOnlySpan<byte> d)
    {
        if (d.Length < EntrySize) return -1;
        if (d.StartsWith("AOC\0"u8)) return 6;
        if (d.StartsWith("Apple iOS\0\0\u0001MM"u8)) return 14;
        if (d.StartsWith("QVC\0\0\0"u8)) return -1;
        if (d.StartsWith("FOVEON\0\0"u8)) return 10;
        if (d.StartsWith("FUJI"u8)) return -1;
        if (d.StartsWith("OLYMP\0"u8)) return 8;
        if (d.StartsWith("OLYMPUS\0II"u8)) return -1;
        if (d.StartsWith("Panasonic\0\0\0"u8)) return 12;
        if (d.StartsWith("SIGMA\0\0\0"u8)) return 10;
        if (d.StartsWith("SONY DSC \0\0\0"u8)) return 12;
        if (!d.StartsWith("Nikon\0"u8)) return 0;
        return d.Length < 14 || BinaryPrimitives.ReadUInt32BigEndian(d[10..]) is 0x4d4d002a or 0x49492a00 ? -1 : 8;
    }

    /// <summary>av_exif_set_entry.</summary>
    private static void Set(List<Entry> ifd, Entry e)
    {
        int i = ifd.FindIndex(x => x.Id == e.Id);
        if (i >= 0) ifd[i] = e; else ifd.Add(e);
    }

    // ---------------------------------------------------------------- tags

    /// <summary>av_exif_ifd_to_dict.</summary>
    private static void AddTags(List<Entry> ifd, string prefix, Dictionary<string, string> tags)
    {
        var c = CultureInfo.InvariantCulture;
        foreach (var e in ifd)
        {
            string key = prefix + (TagName(e.Id) ?? $"0x{e.Id:X4}");
            if (e.Type == Ifd)
            {
                AddTags(e.Entries, key + "/", tags);
                continue;
            }
            if (e.Type == Text)
            {
                int end = Array.IndexOf(e.Bytes, (byte)0);
                SetTag(tags, key, Encoding.UTF8.GetString(end < 0 ? e.Bytes : e.Bytes.AsSpan(0, end)));
                continue;
            }
            var sb = new StringBuilder();
            int columns = e.Type switch { Rational or SRational or Double or Float => 4, Undefined or Byte or SByte => 16, _ => 8 };
            for (int i = 0; i < e.Count && e.Type != 0; i++)
            {
                if (i > 0) sb.Append(i % columns != 0 ? ", " : "\n");
                switch (columns)
                {
                    case 8: sb.Append(c, $"{e.Numbers[i],7}"); break;
                    case 16: sb.Append(c, $"{(e.Type == SByte ? (sbyte)e.Bytes[i] : e.Bytes[i]),3}"); break;
                    default:
                        if (e.Reals.Length > 0) sb.Append(ShortReal(e.Reals[i]));
                        else sb.Append(c, $"{(int)e.Numbers[2 * i],7}:{(int)e.Numbers[2 * i + 1],-7}");
                        break;
                }
            }
            SetTag(tags, key, sb.ToString());
        }
    }

    /// <summary>av_dict_set: a tag replaces one that differs in case only, and the last tag moves to where that was.</summary>
    private static void SetTag(Dictionary<string, string> tags, string key, string value)
    {
        List<KeyValuePair<string, string>> all = [.. tags];
        int old = all.FindIndex(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (old >= 0)
        {
            all[old] = all[^1];
            all.RemoveAt(all.Count - 1);
            tags.Clear();
            foreach (var t in all) tags.Add(t.Key, t.Value);
        }
        tags.Add(key, value);
    }

    /// <summary>"%.15g".</summary>
    internal static string ShortReal(double v)
    {
        if (!double.IsFinite(v)) return double.IsNaN(v) ? double.IsNegative(v) ? "-nan" : "nan" : v > 0 ? "inf" : "-inf";
        if (v == 0) return double.IsNegative(v) ? "-0" : "0";
        string s = v.ToString("E14", CultureInfo.InvariantCulture);
        int at = s.IndexOf('E'), exp = int.Parse(s.AsSpan(at + 1), CultureInfo.InvariantCulture);
        if (exp is < -4 or >= 15) return $"{s[..at].TrimEnd('0').TrimEnd('.')}e{(exp < 0 ? '-' : '+')}{Math.Abs(exp):00}";
        s = v.ToString($"F{14 - exp}", CultureInfo.InvariantCulture);
        return s.Contains('.') ? s.TrimEnd('0').TrimEnd('.') : s;
    }

    private static string? TagName(int id) => id switch
    {
        0x0 => "GPSVersionID", 0x1 => "GPSLatitudeRef", 0x2 => "GPSLatitude", 0x3 => "GPSLongitudeRef", 0x4 => "GPSLongitude", 0x5 => "GPSAltitudeRef",
        0x6 => "GPSAltitude", 0x7 => "GPSTimeStamp", 0x8 => "GPSSatellites", 0x9 => "GPSStatus", 0xa => "GPSMeasureMode", 0xb => "GPSDOP", 0xc => "GPSSpeedRef",
        0xd => "GPSSpeed", 0xe => "GPSTrackRef", 0xf => "GPSTrack", 0x10 => "GPSImgDirectionRef", 0x11 => "GPSImgDirection", 0x12 => "GPSMapDatum",
        0x13 => "GPSDestLatitudeRef", 0x14 => "GPSDestLatitude", 0x15 => "GPSDestLongitudeRef", 0x16 => "GPSDestLongitude", 0x17 => "GPSDestBearingRef",
        0x18 => "GPSDestBearing", 0x19 => "GPSDestDistanceRef", 0x1a => "GPSDestDistance", 0x1b => "GPSProcessingMethod", 0x1c => "GPSAreaInformation",
        0x1d => "GPSDateStamp", 0x1e => "GPSDifferential", 0x100 => "ImageWidth", 0x101 => "ImageLength", 0x102 => "BitsPerSample", 0x103 => "Compression",
        0x106 => "PhotometricInterpretation", 0x112 => "Orientation", 0x115 => "SamplesPerPixel", 0x11c => "PlanarConfiguration", 0x212 => "YCbCrSubSampling",
        0x213 => "YCbCrPositioning", 0x11a => "XResolution", 0x11b => "YResolution", 0x128 => "ResolutionUnit", 0x111 => "StripOffsets", 0x116 => "RowsPerStrip",
        0x117 => "StripByteCounts", 0x201 => "JPEGInterchangeFormat", 0x202 => "JPEGInterchangeFormatLength", 0x12d => "TransferFunction", 0x13e => "WhitePoint",
        0x13f => "PrimaryChromaticities", 0x211 => "YCbCrCoefficients", 0x214 => "ReferenceBlackWhite", 0x132 => "DateTime", 0x10e => "ImageDescription",
        0x10f => "Make", 0x110 => "Model", 0x131 => "Software", 0x13b => "Artist", 0x8298 => "Copyright", 0x8773 => "InterColorProfile", 0x9000 => "ExifVersion",
        0xa000 => "FlashpixVersion", 0xa001 => "ColorSpace", 0x9101 => "ComponentsConfiguration", 0x9102 => "CompressedBitsPerPixel", 0xa002 => "PixelXDimension",
        0xa003 => "PixelYDimension", 0x927c => "MakerNote", 0x9286 => "UserComment", 0xa004 => "RelatedSoundFile", 0x9003 => "DateTimeOriginal",
        0x9004 => "DateTimeDigitized", 0x9290 => "SubSecTime", 0x9291 => "SubSecTimeOriginal", 0x9292 => "SubSecTimeDigitized", 0xa420 => "ImageUniqueID",
        0x829a => "ExposureTime", 0x829d => "FNumber", 0x8822 => "ExposureProgram", 0x8824 => "SpectralSensitivity", 0x8827 => "ISOSpeedRatings", 0x8828 => "OECF",
        0x9201 => "ShutterSpeedValue", 0x9202 => "ApertureValue", 0x9203 => "BrightnessValue", 0x9204 => "ExposureBiasValue", 0x9205 => "MaxApertureValue",
        0x9206 => "SubjectDistance", 0x9207 => "MeteringMode", 0x9208 => "LightSource", 0x9209 => "Flash", 0x920a => "FocalLength", 0x9214 => "SubjectArea",
        0xa20b => "FlashEnergy", 0xa20c => "SpatialFrequencyResponse", 0xa20e => "FocalPlaneXResolution", 0xa20f => "FocalPlaneYResolution",
        0xa210 => "FocalPlaneResolutionUnit", 0xa214 => "SubjectLocation", 0xa215 => "ExposureIndex", 0xa217 => "SensingMethod", 0xa300 => "FileSource",
        0xa301 => "SceneType", 0xa302 => "CFAPattern", 0xa401 => "CustomRendered", 0xa402 => "ExposureMode", 0xa403 => "WhiteBalance", 0xa404 => "DigitalZoomRatio",
        0xa405 => "FocalLengthIn35mmFilm", 0xa406 => "SceneCaptureType", 0xa407 => "GainControl", 0xa408 => "Contrast", 0xa409 => "Saturation",
        0xa40a => "Sharpness", 0xa40b => "DeviceSettingDescription", 0xa40c => "SubjectDistanceRange", 0x1000 => "RelatedImageFileFormat",
        0x1001 => "RelatedImageWidth", 0x1002 => "RelatedImageLength", 0xc4a5 => "PrintImageMatching", 0x8769 => "ExifIFD", 0x8825 => "GPSInfo",
        0xa005 => "InteropIFD", 0x190 => "GlobalParametersIFD", 0xc6f5 => "ProfileIFD",
        > 0xffec and <= 0xfffc => $"IFD{0xfffd - id}",
        _ => null,
    };

    // ---------------------------------------------------------------- writing

    private ref struct Writer(byte[] data)
    {
        public readonly byte[] Data = data;
        public int Pos;
        public void U16(int v) { BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(Pos), (ushort)v); Pos += 2; }
        public void U32(long v) { BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(Pos), (uint)v); Pos += 4; }
        public void Write(ReadOnlySpan<byte> s) { s.CopyTo(Data.AsSpan(Pos)); Pos += s.Length; }
    }

    private static int SizeOf(List<Entry> ifd)
    {
        long size = IfdExtra;
        foreach (var e in ifd) size += EntrySize + (e.Type == Ifd ? SizeOf(e.Entries) + e.Lead.Length : e.PayloadSize > 4 ? e.PayloadSize : 0);
        return checked((int)size);
    }

    /// <summary>av_exif_write with a TIFF header.</summary>
    private static byte[] Write(List<Entry> ifd)
    {
        var top = ifd.FindAll(static e => e.Id is not (> 0xffec and <= 0xfffc) || e.Type != Ifd);
        int size = 8 + SizeOf(top);
        for (int id = 0xfffc; id > 0xffec; id--) if (ifd.Find(e => e.Id == id && e.Type == Ifd) is { } x) size += SizeOf(x.Entries);
        var w = new Writer(new byte[size]);
        w.Write("II*\0"u8);
        w.U32(8);
        int next = 8 + WriteList(ref w, 0, top);
        for (int id = 0xfffc; id > 0xffec; id--)
        {
            if (ifd.Find(e => e.Id == id && e.Type == Ifd) is not { } x) continue;
            w.Pos -= 4;
            w.U32(next);
            w.Pos = next;
            next += WriteList(ref w, 0, x.Entries);
        }
        return w.Data;
    }

    /// <summary>exif_write_ifd; the position ends up after the entries. Returns the size.</summary>
    private static int WriteList(ref Writer w, int depth, List<Entry> ifd)
    {
        int start = w.Pos, offset = start + IfdExtra + EntrySize * ifd.Count;
        w.U16(ifd.Count);
        foreach (var e in ifd)
        {
            bool blob = e.Id == MakerNote && e.Type == Ifd;
            w.U16(e.Id);
            w.U16(blob ? Undefined : e.Type);
            w.U32(blob ? SizeOf(e.Entries) : e.Count);
            int here = w.Pos;
            if (e.Type == Ifd)
            {
                w.U32(offset);
                w.Pos = offset;
                w.Write(e.Lead);
                offset += WriteList(ref w, depth + 1, e.Entries) + e.Lead.Length;
            }
            else if (e.PayloadSize > 4)
            {
                w.U32(offset);
                w.Pos = offset;
                WriteValues(ref w, e);
                offset += e.PayloadSize;
            }
            else WriteValues(ref w, e);
            w.Pos = here + 4;
        }
        w.U32(depth != 0 ? offset : 0);
        return offset - start;
    }

    private static void WriteValues(ref Writer w, Entry e)
    {
        foreach (long v in e.Numbers) if (e.Type is Short or SShort) w.U16((int)v); else w.U32(v);
        foreach (double v in e.Reals)
            if (e.Type == Float) w.U32(BitConverter.SingleToUInt32Bits((float)v));
            else
            {
                ulong bits = BitConverter.DoubleToUInt64Bits(v);
                w.U32((uint)bits);
                w.U32((uint)(bits >> 32));
            }
        w.Write(e.Bytes);
    }

    // ---------------------------------------------------------------- frames

    /// <summary>ff_decode_exif_attach_ifd, or _buffer when the data is given: it stays as it is if it has no orientation.</summary>
    internal static void Attach(Frame f, List<Entry>? ifd, byte[]? data = null)
    {
        if (ifd is null) return;
        if (ifd.Find(static e => e.Has(OrientationTag, Short)) is { } o)
        {
            if (DisplayMatrix.FromExif((int)o.Numbers[0]) is { } m)
            {
                f.SideData ??= [];
                f.SideData.RemoveAll(static s => s.Type == DisplayMatrix.FrameSideDataType);
                f.SideData.Add(new(DisplayMatrix.FrameSideDataType, m));
                ifd = [.. ifd];
                ifd.RemoveAt(ifd.FindIndex(static e => e.Id == OrientationTag));
                data = null;
            }
            else Log.Warn("unable to attach displaymatrix from EXIF");
        }
        if (ifd.Count > 0) AddTags(ifd, "", f.Metadata ??= []);
        (f.SideData ??= []).Add(new(FrameSideDataType, data ?? Write(ifd)));
    }

    /// <summary>ff_exif_get_buffer with a TIFF header: the data to store with the frame, which describes its size and orientation.</summary>
    public static byte[]? ForFrame(Frame f)
    {
        byte[]? data = f.SideData?.Find(static s => s.Type == FrameSideDataType)?.Data, matrix = DisplayMatrix.Of(f);
        if (data is null && matrix is null) return null;
        var ifd = data is null ? [] : Parse(data);
        if (ifd is null)
        {
            Log.Warn("unable to attach EXIF metadata");
            return null;
        }
        return Sanitize(ifd, f, matrix) && ifd.Count > 0 ? Write(ifd) : data;
    }

    /// <summary>ff_exif_sanitize_ifd.</summary>
    private static bool Sanitize(List<Entry> ifd, Frame f, byte[]? matrix)
    {
        int orientation = matrix is null ? 1 : ToOrientation(matrix);
        if (orientation == 0)
        {
            Log.Warn("display matrix is singular");
            orientation = 1;
        }
        bool changed = false;
        bool Update(Entry? e, int value)
        {
            if (e is null) return false;
            changed |= e.Numbers[0] != value;
            e.Numbers[0] = value;
            return true;
        }
        void Add(List<Entry> to, int id, int type, int value)
        {
            changed = true;
            Set(to, new Entry { Id = id, Type = type, Count = 1, Numbers = [value] });
        }
        var sub = ifd.FindLast(static e => e.Id == ExifIfd && e.Type == Ifd)?.Entries;
        var (x, y) = (sub?.FindLast(static e => e.Has(PixelX, Short)), sub?.FindLast(static e => e.Has(PixelY, Short)));
        if (!Update(ifd.FindLast(static e => e.Has(OrientationTag, Short)), orientation) && orientation != 1) Add(ifd, OrientationTag, Short, orientation);
        if (!Update(ifd.FindLast(static e => e.Has(WidthTag, Long)), f.Width) && f.Width != 0) Add(ifd, WidthTag, Long, f.Width);
        if (!Update(ifd.FindLast(static e => e.Has(HeightTag, Long)), f.Height) && f.Height != 0) Add(ifd, HeightTag, Long, f.Height);
        bool addX = !Update(x, f.Width) && f.Width is > 0 and <= 0xffff, addY = !Update(y, f.Height) && f.Height is > 0 and <= 0xffff;
        if (!addX && !addY) return changed;
        var exif = ifd.Find(static e => e.Id == ExifIfd);
        if (exif is null) ifd.Add(exif = new Entry { Id = ExifIfd, Type = Ifd, Count = 1 });
        if (addX) Add(exif.Entries, PixelX, Short, f.Width);
        if (addY) Add(exif.Entries, PixelY, Short, f.Height);
        return changed;
    }

    /// <summary>av_exif_matrix_to_orientation.</summary>
    internal static int ToOrientation(ReadOnlySpan<byte> m)
    {
        double rotation = DisplayMatrix.RawRotation(m);
        if (!double.IsFinite(rotation)) return 0;
        bool flip = (long)DisplayMatrix.At(m, 0) * DisplayMatrix.At(m, 4) - (long)DisplayMatrix.At(m, 1) * DisplayMatrix.At(m, 3) < 0;
        int quarter = ((int)(rotation + 0.5) % 360 + 360) % 360 / 90;
        return flip ? quarter switch { 0 => 4, 1 => 7, 2 => 2, _ => 5 } : quarter switch { 0 => 1, 1 => 8, 2 => 3, _ => 6 };
    }
}
