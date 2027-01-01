// Port of the VP9, HDR, spherical, FLAC, Opus and related atoms of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private void ReadTmcdRef(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st || (atom.Size & 3) != 0) throw SharpFFException.InvalidData("invalid tmcd reference");
        for (long i = 0; i < atom.Size >> 2; i++)
        {
            if (pb.Eof) throw SharpFFException.InvalidData("truncated tmcd reference");
            AddRef(Track(st), atom.Type, pb.ReadU32BE());
        }
    }

    private void ReadChap(IOReader pb, MovAtom atom)
    {
        _chapterTracks.Clear();
        for (long i = 0; i < atom.Size / 4 && !pb.Eof; i++) _chapterTracks.Add(pb.ReadU32BE());
    }

    private void ReadWide(IOReader pb, MovAtom atom)
    {
        if (atom.Size < 8) return;
        if (pb.ReadU32BE() != 0)
        {   // 0 sized mdat atom... use the 'wide' atom size
            pb.Skip(atom.Size - 4);
            return;
        }
        uint type = pb.ReadU32LE();
        atom.Size -= 8;
        if (type != Bytes.Tag("mdat")) pb.Skip(atom.Size);
        else if (atom.Size != 0) _foundMdat = true;
    }

    private static int KnownPrimaries(int v) => v is (>= 1 and <= 12 and not 3) or 22 or 256 ? v : 2;
    private static int KnownTransfer(int v) => v is (>= 1 and <= 18 and not 3) or 256 ? v : 2;

    private void ReadVpcc(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size < 5) throw SharpFFException.InvalidData("Empty VP Codec Configuration box");
        int version = pb.ReadByte();
        if (version != 1)
        {
            Log.Warn($"Unsupported VP Codec Configuration box version {version}");
            return;
        }
        pb.Skip(5);
        int range = pb.ReadByte(), pri = pb.ReadByte(), trc = pb.ReadByte(), space = pb.ReadByte();
        if (pb.ReadU16BE() != 0) throw SharpFFException.InvalidData("invalid vpcC");
        st.Par.ColorRange = (range & 1) != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        st.Par.ColorPrimaries = KnownPrimaries(pri);
        st.Par.ColorTransfer = KnownTransfer(trc);
        st.Par.ColorSpace = space is 3 or > 17 ? 2 : space;
    }

    private static void PutRational(Span<byte> d, int num, int den)
    {
        BinaryPrimitives.WriteInt32LittleEndian(d, num);
        BinaryPrimitives.WriteInt32LittleEndian(d[4..], den);
    }

    /// <summary>AVMasteringDisplayMetadata: primaries[3][2], white point[2], min and max luminance, two flags.</summary>
    private static byte[] ReadMastering(IOReader pb, ReadOnlySpan<byte> order, int chromaDen, int maxDen, int minDen)
    {
        var d = new byte[88];
        for (int i = 0; i < 4; i++)
        {
            PutRational(d.AsSpan(order[i] * 16), pb.ReadU16BE(), chromaDen);
            PutRational(d.AsSpan(order[i] * 16 + 8), pb.ReadU16BE(), chromaDen);
        }
        PutRational(d.AsSpan(72), (int)pb.ReadU32BE(), maxDen);
        PutRational(d.AsSpan(64), (int)pb.ReadU32BE(), minDen);
        d[80] = d[84] = 1;
        return d;
    }

    private MovTrack NeedTrack() => LastStream is { } st ? Track(st) : throw SharpFFException.InvalidData("atom outside a track");

    private void ReadSmdm(IOReader pb, MovAtom atom)
    {
        var sc = NeedTrack();
        if (atom.Size < 5) throw SharpFFException.InvalidData("Empty Mastering Display Metadata box");
        if (pb.ReadByte() != 0 || sc.Mastering is not null) return;
        pb.Skip(3);
        sc.Mastering = ReadMastering(pb, [0, 1, 2, 3], 1 << 16, 1 << 8, 1 << 14);
    }

    private void ReadMdcv(IOReader pb, MovAtom atom)
    {
        var sc = NeedTrack();
        if (atom.Size < 24) throw SharpFFException.InvalidData("Invalid Mastering Display Color Volume box");
        sc.Mastering ??= ReadMastering(pb, [1, 2, 0, 3], 50000, 10000, 10000);
    }

    private void ReadColl(IOReader pb, MovAtom atom)
    {
        var sc = NeedTrack();
        if (atom.Size < 5) throw SharpFFException.InvalidData("Empty Content Light Level box");
        if (pb.ReadByte() != 0) return;
        pb.Skip(3);
        ReadLight(pb, sc);
    }

    private void ReadClli(IOReader pb, MovAtom atom)
    {
        var sc = NeedTrack();
        if (atom.Size < 4) throw SharpFFException.InvalidData("Empty Content Light Level Info box");
        ReadLight(pb, sc);
    }

    private static void ReadLight(IOReader pb, MovTrack sc)
    {
        if (sc.ContentLight is not null) return;
        var d = sc.ContentLight = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(d, pb.ReadU16BE());
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), pb.ReadU16BE());
    }

    private void ReadAmve(IOReader pb, MovAtom atom)
    {
        var sc = NeedTrack();
        if (atom.Size < 6) throw SharpFFException.InvalidData("Empty Ambient Viewing Environment Info box");
        if (sc.Ambient is not null) return;
        var d = sc.Ambient = new byte[24];
        PutRational(d, (int)pb.ReadU32BE(), 10000);
        PutRational(d.AsSpan(8), pb.ReadU16BE(), 50000);
        PutRational(d.AsSpan(16), pb.ReadU16BE(), 50000);
    }

    private void ReadSt3d(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        var sc = Track(st);
        if (atom.Size < 5 || sc.Stereo3D is not null) throw SharpFFException.InvalidData("invalid stereoscopic video box");
        pb.Skip(4);
        int mode = pb.ReadByte();
        if (mode > 2)
        {
            Log.Warn($"Unknown st3d mode value {mode}");
            return;
        }
        // AVStereo3D: type, flags, view, primary eye, baseline, disparity adjustment, horizontal field of view
        (sc.Stereo3D = NewStereo())[0] = (byte)(mode switch { 1 => 2, 2 => 1, _ => 0 });
    }

    private static byte[] NewStereo()
    {
        var d = new byte[36];
        PutRational(d.AsSpan(20), 0, 1);
        PutRational(d.AsSpan(28), 0, 1);
        return d;
    }

    /// <summary>The children of a box: the body reads each one completely.</summary>
    private static void Children(IOReader pb, long size, string name, Action<uint, int> body)
    {
        while (size > 0)
        {
            int n = (int)pb.ReadU32BE();
            if (n < 8 || n > size) throw SharpFFException.InvalidData($"Invalid child size in {name} box");
            body(pb.ReadU32LE(), n);
            size -= n;
        }
    }

    private void ReadVexu(IOReader pb, MovAtom atom)
    {
        if (Streams.Count < 1) return;
        if (atom.Size < 8) throw SharpFFException.InvalidData("Empty video extension usage box");
        var sc = NeedTrack();
        Children(pb, atom.Size, "vexu", (tag, size) =>
        {
            if (tag == Bytes.Tag("proj")) ReadVexuProjection(pb, sc, size - 8);
            else if (tag == Bytes.Tag("eyes")) ReadEyes(pb, sc, size - 8);
            else if (tag == Bytes.Tag("pack")) ReadPack(pb, sc, size - 8);
            else pb.Skip(size - 8);
        });
    }

    private static void ReadVexuProjection(IOReader pb, MovTrack sc, int size)
    {
        if (size < 16 || (int)pb.ReadU32BE() < 16) throw SharpFFException.InvalidData("Invalid size for proj box");
        if (pb.ReadU32LE() != Bytes.Tag("prji")) throw SharpFFException.InvalidData("Invalid child box of proj box");
        if (pb.ReadU32LE() != 0) throw SharpFFException.NotSupported("prji version");
        uint tag = pb.ReadU32LE();
        var d = new byte[36];
        d[0] = tag == Bytes.Tag("rect") ? (byte)4 : tag == Bytes.Tag("equi") ? (byte)0 : tag == Bytes.Tag("hequ") ? (byte)3 : tag == Bytes.Tag("fish") ? (byte)5
            : tag == Bytes.Tag("prim") ? (byte)6 : throw SharpFFException.InvalidData("Invalid projection type in prji box");
        sc.Spherical = d;
    }

    private static void ReadEyes(IOReader pb, MovTrack sc, int size)
    {
        int flags = 0, view = 3, eye = 0, disparity = 0, den = 1;
        uint baseline = 0;
        bool found = false;
        Children(pb, size, "eyes", (tag, n) =>
        {
            if (tag == Bytes.Tag("stri"))
            {
                int v = Flag(n);
                if ((v & 8) != 0) flags |= 1;
                view = (v & 3) switch { 3 => 0, 1 => 1, 2 => 2, _ => view };
                found |= (v & 3) != 0;
            }
            else if (tag == Bytes.Tag("hero"))
            {
                int v = Flag(n);
                if (v <= 2) eye = v;
            }
            else if (tag == Bytes.Tag("cams")) baseline = Nested(n, "blin");
            else if (tag == Bytes.Tag("cmfy")) (disparity, den) = ((int)Nested(n, "dadj"), 10000);
            else pb.Skip(n - 8);
        });
        if (!found) return;
        var d = sc.Stereo3D ??= NewStereo();
        if (d[0] == 0) d[0] = 8;
        (d[4], d[8], d[12]) = ((byte)flags, (byte)view, (byte)eye);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(16), baseline);
        PutRational(d.AsSpan(20), disparity, den);

        int Flag(int n)
        {
            if (n != 13) throw SharpFFException.InvalidData("Invalid size of stri or hero box");
            pb.Skip(4);
            return pb.ReadByte();
        }

        uint Nested(int n, string child)
        {
            if (n != 24 || pb.ReadU32BE() != 16 || pb.ReadU32LE() != Bytes.Tag(child)) throw SharpFFException.InvalidData($"Invalid {child} box");
            pb.Skip(4);
            return pb.ReadU32BE();
        }
    }

    private static void ReadPack(IOReader pb, MovTrack sc, int size)
    {
        int type = 0;
        Children(pb, size, "pack", (tag, n) =>
        {
            if (tag != Bytes.Tag("pkin"))
            {
                pb.Skip(n - 8);
                return;
            }
            if (n != 16) throw SharpFFException.InvalidData("Invalid size of pkin box");
            pb.Skip(4);
            uint value = pb.ReadU32LE();
            if (value == Bytes.Tag("side")) type = 1;
            else if (value == Bytes.Tag("over")) type = 2;
            else if (value != 0) pb.Skip(n - 8);
        });
        if (type != 0) (sc.Stereo3D ??= NewStereo())[0] = (byte)type;
    }

    private void ReadHfov(IOReader pb, MovAtom atom)
    {
        if (Streams.Count < 1) return;
        if (atom.Size != 4) throw SharpFFException.InvalidData("Invalid size of hfov box");
        PutRational((NeedTrack().Stereo3D ??= NewStereo()).AsSpan(28), (int)pb.ReadU32BE(), 1000);
    }

    private void ReadSv3d(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size < 8) throw SharpFFException.InvalidData("Empty spherical video box");
        int size = (int)pb.ReadU32BE();
        if (size <= 12 || size > atom.Size) throw SharpFFException.InvalidData("invalid svhd size");
        if (pb.ReadU32LE() != Bytes.Tag("svhd") || pb.ReadByte() != 0) return;
        pb.Skip(3 + size - 12);
        if ((int)pb.ReadU32BE() > atom.Size) throw SharpFFException.InvalidData("invalid proj size");
        if (pb.ReadU32LE() != Bytes.Tag("proj")) return;
        if ((int)pb.ReadU32BE() > atom.Size) throw SharpFFException.InvalidData("invalid prhd size");
        if (pb.ReadU32LE() != Bytes.Tag("prhd") || pb.ReadByte() != 0) return;
        pb.Skip(3);
        int yaw = (int)pb.ReadU32BE(), pitch = (int)pb.ReadU32BE(), roll = (int)pb.ReadU32BE();
        if ((int)pb.ReadU32BE() > atom.Size) throw SharpFFException.InvalidData("invalid projection size");
        uint tag = pb.ReadU32LE(), t = 0, b = 0, l = 0, r = 0, padding = 0;
        if (pb.ReadByte() != 0) return;
        pb.Skip(3);
        int projection;
        if (tag == Bytes.Tag("cbmp"))
        {
            if (pb.ReadU32BE() != 0) return;
            projection = 1;
            padding = pb.ReadU32BE();
        }
        else if (tag == Bytes.Tag("equi"))
        {
            (t, b, l, r) = (pb.ReadU32BE(), pb.ReadU32BE(), pb.ReadU32BE(), pb.ReadU32BE());
            if (b >= uint.MaxValue - t || r >= uint.MaxValue - l) throw SharpFFException.InvalidData("Invalid bounding rectangle coordinates");
            projection = (l | t | r | b) != 0 ? 2 : 0;
        }
        else return;
        // AVSphericalMapping: projection, yaw, pitch, roll, bounds (left, top, right, bottom), padding
        var d = Track(st).Spherical = new byte[36];
        ReadOnlySpan<uint> v = [(uint)projection, (uint)yaw, (uint)pitch, (uint)roll, l, t, r, b, padding];
        for (int i = 0; i < 9; i++) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(i * 4), v[i]);
    }

    private void ReadUuid(IOReader pb, MovAtom atom)
    {
        if (atom.Size is < 16 or >= int.MaxValue) throw SharpFFException.InvalidData("invalid uuid size");
        if (Streams.Count < 1) return;
        var uuid = ReadSize(pb, 16);
        ReadOnlySpan<byte> isml = [0xa5, 0xd4, 0x0b, 0x30, 0xe8, 0x14, 0x11, 0xdd, 0xba, 0x2f, 0x08, 0x00, 0x20, 0x0c, 0x9a, 0x66];
        ReadOnlySpan<byte> xmp = [0xbe, 0x7a, 0xcf, 0xcb, 0x97, 0xa9, 0x42, 0xe8, 0x9c, 0x71, 0x99, 0x94, 0x91, 0xe3, 0xaf, 0xac];
        if (_exportXmp && uuid.AsSpan().SequenceEqual(xmp)) Meta.Set(Metadata, "xmp", Riff.RiffReader.CString(ReadSize(pb, atom.Size - 16)));
        if (!uuid.AsSpan().SequenceEqual(isml)) return;
        long len = atom.Size - 16;
        if (len < 4) throw SharpFFException.InvalidData("invalid manifest");
        pb.Skip(4);
        string s = Encoding.Latin1.GetString(ReadSize(pb, len - 4));
        const string key = "systemBitrate=\"";
        for (int i = 0; (i = s.IndexOf(key, i, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            i += key.Length;
            int e = i;
            while (e < s.Length && char.IsAsciiDigit(s[e])) e++;
            _bitRates.Add(e < s.Length && s[e] == '"' && long.TryParse(s.AsSpan(i, e - i), NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : 0);
        }
    }

    private void ReadFree(IOReader pb, MovAtom atom)
    {
        if (atom.Size < 8) return;
        var d = ReadSize(pb, Math.Min(16, atom.Size));
        if (!_foundMoov && !_foundMdat && d.AsSpan().StartsWith("Anevia\x1A\x1A"u8) && _useMfraFor == -1) _useMfraFor = MfraPts;
    }

    private void ReadDfla(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size is < 42 or > 1 << 30 || pb.ReadByte() != 0) throw SharpFFException.InvalidData("invalid FLAC specific box");
        pb.ReadU24BE();
        uint header = pb.ReadU32BE();
        if ((header & 0x7fffffff) != 34) throw SharpFFException.InvalidData("STREAMINFO must be first FLACMetadataBlock");
        st.Par.ExtraData = ReadSize(pb, 34);
        st.Par.SampleRate = Isom.AudioSampleRate(st.Par);
        if (header >> 31 == 0) Log.Warn("non-STREAMINFO FLACMetadataBlock(s) ignored");
    }

    private void ReadDops(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size is < 11 or > 1 << 30 || st.Par.ExtraData.Length > 0 || pb.ReadByte() != 0) throw SharpFFException.InvalidData("invalid Opus specific box");
        var body = ReadSize(pb, atom.Size - 1);
        var x = new byte[atom.Size + 8];
        "OpusHead"u8.CopyTo(x);
        x[8] = 1;
        body.CopyTo(x, 9);
        // the box is big endian, OpusHead is little endian
        x.AsSpan(10, 2).Reverse();
        x.AsSpan(12, 4).Reverse();
        x.AsSpan(16, 2).Reverse();
        st.Par.ExtraData = x;
        st.Par.InitialPadding = BinaryPrimitives.ReadUInt16LittleEndian(x.AsSpan(10));
        st.Par.SeekPreroll = 3840; // 80 ms at 48 kHz
    }

    private void ReadDmlp(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size < 10) throw SharpFFException.InvalidData("invalid dmlp size");
        uint info = pb.ReadU32BE();
        int bits = (int)(info >> 28);
        uint map = (info & 0x1FFF) != 0 ? info & 0x1FFF : info >> 15 & 0x1F;
        st.Par.FrameSize = 40 << (bits & 7);
        st.Par.SampleRate = bits == 15 ? 0 : ((bits & 8) != 0 ? 44100 : 48000) << (bits & 7);
        ulong mask = 0;
        for (int i = 0; i < 13; i++) if ((map >> i & 1) != 0) mask |= TrueHdMask(i);
        st.Par.ChannelLayout = ChannelLayout.FromMask(mask);
    }

    /// <summary>thd_layout of libavcodec/mlp_parse.c.</summary>
    private static ulong TrueHdMask(int i) => i switch
    {
        0 => 0x3, 1 => 0x4, 2 => 0x8, 3 => 0x600, 4 => 0x5000, 5 => 0xc0, 6 => 0x30, 7 => 0x100, 8 => 0x800,
        9 => 0x3UL << 33, 10 => 0x3UL << 31, 11 => 0x2000, _ => 0x800000000,
    };

    private void ReadHvce(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size < 23) throw SharpFFException.InvalidData("invalid hvcE size");
        SetCoded(st.Par, PacketSideDataType.HevcConf, ReadSize(pb, atom.Size));
    }

    private void ReadLhvc(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st || st.Par.ExtraData.Length == 0) return;
        if (atom.Size < 6 || st.Par.ExtraData.Length < 23) throw SharpFFException.InvalidData("invalid lhvC size");
        byte[] buf;
        try { buf = ReadSize(pb, atom.Size); }
        catch (SharpFFException)
        {
            Log.Warn("lhvC atom truncated");
            return;
        }
        var x = new byte[st.Par.ExtraData.Length + buf.Length - 6];
        st.Par.ExtraData.CopyTo(x, 0);
        buf.AsSpan(6).CopyTo(x.AsSpan(st.Par.ExtraData.Length));
        x[22] += buf[5];
        st.Par.ExtraData = x;
        st.Disposition |= Disposition.Multilayer;
    }

    /// <summary>ff_isom_parse_dvcc_dvvc: AVDOVIDecoderConfigurationRecord.</summary>
    private void ReadDvcc(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        SetCoded(st.Par, PacketSideDataType.DoviConf, DoviConfig(ReadSize(pb, Math.Min(atom.Size, 24))));
    }

    internal static byte[] DoviConfig(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4) throw SharpFFException.InvalidData("invalid Dolby Vision configuration");
        int v = b[2] << 8 | b[3];
        var d = new byte[9];
        (d[0], d[1], d[2], d[3], d[4], d[5], d[6]) = (b[0], b[1], (byte)(v >> 9 & 0x7f), (byte)(v >> 3 & 0x3f), (byte)(v >> 2 & 1), (byte)(v >> 1 & 1), (byte)(v & 1));
        if (b.Length >= 5) (d[7], d[8]) = ((byte)(b[4] >> 4), (byte)(b[4] >> 2 & 3));
        return d;
    }

    private void ReadKind(IOReader pb, MovAtom atom)
    {
        if (atom.Size < 6) throw SharpFFException.InvalidData("invalid kind size");
        if (LastStream is not { } st) return;
        if (pb.ReadU32BE() != 0) throw SharpFFException.InvalidData("Unsupported 'kind' box");
        var d = ReadUpTo(pb, atom.Size - 4);
        int z = d.AsSpan().IndexOf((byte)0);
        if (z < 0 || z + 1 >= d.Length || d.AsSpan(z + 1).IndexOf((byte)0) < 0) throw SharpFFException.InvalidData("invalid 'kind' box");
        string scheme = Utf8Text.Decode(d.AsSpan(0, z)), value = Riff.RiffReader.CString(d.AsSpan(z + 1));
        if (!scheme.StartsWith("urn:mpeg:dash:role:2011", StringComparison.Ordinal)) return;
        ReadOnlySpan<(string, Disposition)> map =
        [
            ("caption", Disposition.HearingImpaired | Disposition.Captions), ("commentary", Disposition.Comment),
            ("description", Disposition.VisualImpaired | Disposition.Descriptions), ("dub", Disposition.Dub), ("forced-subtitle", Disposition.Forced),
        ];
        foreach (var (s, disp) in map) if (value.StartsWith(s, StringComparison.Ordinal)) st.Disposition |= disp;
    }

    /// <summary>mov_read_SA3D: ambisonic audio box.</summary>
    private void ReadSa3d(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size < 16) throw SharpFFException.InvalidData("SA3D audio box too small");
        if (pb.ReadByte() != 0) return;
        int type = pb.ReadByte();
        if ((type & 0x7f) != 0) return;
        int extra = (type >> 7) * 2, order = (int)pb.ReadU32BE();
        if (pb.ReadByte() != 0 || pb.ReadByte() != 0) return;
        int count = (int)pb.ReadU32BE();
        if (order is < 0 or > 31 || count != (order + 1) * (order + 1) + extra) return;
        var map = new int[count];
        for (int i = 0; i < count; i++)
        {
            uint ch = pb.ReadU32BE();
            if (ch >= count) return;
            map[i] = ch >= count - extra ? (int)(ch - (count - extra)) : 0x400 + (int)ch;
        }
        st.Par.ChannelLayout = MovChannels.Canonical(map);
    }
}
