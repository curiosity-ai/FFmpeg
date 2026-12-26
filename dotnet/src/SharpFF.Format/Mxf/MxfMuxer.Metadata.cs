// Port of the metadata writers of libavformat/mxfenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Core;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

internal sealed partial class MxfMuxer
{
    private sealed record PackageInfo(string? Name, SetId Type, int Instance, PackageInfo? Reference);

    private int DescriptorCount => _containers > 1 ? _containers + 1 : _containers;

    private static int BerLength(long len) => len < 128 ? 1 : (BitOperations.Log2((ulong)len) >> 3) + 2;

    private void WriteBer(long len)
    {
        int size = BerLength(len);
        if (size == 1)
        {
            IO.WriteByte((byte)len);
            return;
        }
        IO.WriteByte((byte)(0x80 + --size));
        while (size-- > 0) IO.WriteByte((byte)(len >> 8 * size));
    }

    private void WriteBer4(int len)
    {
        IO.WriteByte(0x83);
        IO.WriteU24BE((uint)len & 0xFFFFFF);
    }

    private void WriteFill(int size)
    {
        IO.WriteUid(MxfTables.KlvFillKey);
        WriteBer4(size - 20);
        IO.Fill(0, size - 20);
    }

    private static int FillSize(long size)
    {
        int pad = Kag - (int)(size & Kag - 1);
        return pad < 20 ? pad + Kag : pad & Kag - 1;
    }

    private void WriteKlvFill()
    {
        if (FillSize(IO.Position) is not 0 and var pad) WriteFill(pad);
    }

    private void WriteUuid(SetId type, int value)
    {
        IO.WriteU64BE((ulong)(MxfTables.ProductUid >> 64));
        IO.WriteU16BE(0x92ff);
        IO.WriteU16BE((ushort)type);
        IO.WriteU32BE((uint)value);
    }

    private void WriteUmid(int type)
    {
        Span<byte> b = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(b, MxfTables.UmidUl);
        IO.Write(b[..13]);
        IO.WriteU24BE(_instance);
        IO.Write(_umid.AsSpan(0, 15));
        IO.WriteByte((byte)type);
    }

    private void WriteRefsCount(int n)
    {
        IO.WriteU32BE((uint)n);
        IO.WriteU32BE(16);
    }

    private void Tag(int tag, int size)
    {
        IO.WriteU16BE((ushort)tag);
        IO.WriteU16BE((ushort)size);
    }

    private void Tag32(int tag, uint v) { Tag(tag, 4); IO.WriteU32BE(v); }
    private void Tag32(int tag, int v) => Tag32(tag, (uint)v);
    private void Tag64(int tag, ulong v) { Tag(tag, 8); IO.WriteU64BE(v); }
    private void Tag16(int tag, int v) { Tag(tag, 2); IO.WriteU16BE((ushort)v); }
    private void Tag8(int tag, int v) { Tag(tag, 1); IO.WriteByte((byte)v); }
    private void TagUid(int tag, UInt128 v) { Tag(tag, 16); IO.WriteUid(v); }
    private void TagUuid(int tag, SetId type, int value) { Tag(tag, 16); WriteUuid(type, value); }

    private void TagRational(int tag, int num, int den)
    {
        Tag(tag, 8);
        IO.WriteU32BE((uint)num);
        IO.WriteU32BE((uint)den);
    }

    private static int Utf16TagLength(string? s) => s is null || s.Length + 1 >= 32767 ? 0 : 4 + 2 * (s.Length + 1);

    private void TagUtf16(int tag, string s)
    {
        if (Utf16TagLength(s) == 0) return;
        Tag(tag, 2 * (s.Length + 1));
        IO.WriteStr16BE(s);
    }

    private void SetKey(uint value)
    {
        Span<byte> b = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(b, MxfTables.HeaderMetadataKey);
        IO.Write(b[..13]);
        IO.WriteU24BE(value);
    }

    private void WritePrimerPack()
    {
        bool avc = false, mastering = false, ffv1 = false, j2k = false, sub = false, rgba = false;
        for (int i = 0; i < _t.Length; i++)
        {
            var par = Streams[i].Par;
            avc |= par.CodecId == CodecId.H264 && _t[i].SubDescriptor != 0;
            mastering |= par.SideData.Exists(static s => s.Type == PacketSideDataType.MasteringDisplayMetadata);
            ffv1 |= par.CodecId == CodecId.Ffv1;
            j2k |= par.CodecId == CodecId.Jpeg2000;
            sub |= _t[i].SubDescriptor != 0;
            rgba |= _t[i].DescriptorKey == MxfTables.RgbaDescriptorKey;
        }
        bool Used(int tag) => tag switch
        {
            0x4406 or 0x5001 or 0x5003 => _comments,
            0x8100 => sub,
            0x3401 or 0x3406 or 0x3407 => rgba,
            >= 0x8200 and <= 0x8202 => avc,
            >= 0x8301 and <= 0x8304 => mastering,
            >= 0xDFD9 and <= 0xDFDB => ffv1,
            >= 0x8401 and <= 0x840C => j2k,
            _ => true,
        };
        int n = 0;
        foreach (var (tag, _) in MxfTables.LocalTags) if (Used(tag)) n++;
        IO.WriteUid(MxfTables.PrimerPackKey);
        WriteBer(n * 18 + 8);
        IO.WriteU32BE((uint)n);
        IO.WriteU32BE(18);
        foreach (var (tag, uid) in MxfTables.LocalTags)
        {
            if (!Used(tag)) continue;
            IO.WriteU16BE((ushort)tag);
            IO.WriteUid(uid);
        }
    }

    private void WriteContainerRefs()
    {
        WriteRefsCount(DescriptorCount);
        foreach (var t in _t)
        {
            if (t.ElementKey[15] != (t.Index == EssenceIndex.S436m ? 1 : 0)) continue;
            IO.WriteUid(t.Container);
            if (_containers == 1) break;
        }
        if (_containers > 1) IO.WriteUid(MxfTables.MultipleDescUl);
    }

    private void WriteOperationalPattern() =>
        IO.WriteUid(IsOpAtom ? MxfTables.OpatomUl : MxfTables.Op1aUl & ~(UInt128)0xFF00 | (UInt128)(_t.Length > 1 ? 9 : 1) << 8);

    private void WritePreface()
    {
        SetKey(0x012f00);
        WriteBer(138 + 16L * DescriptorCount);
        TagUuid(0x3C0A, SetId.Preface, 0);
        Tag64(0x3B02, _timestamp);
        Tag16(0x3B05, 259);
        Tag32(0x3B07, 1);
        Tag(0x3B06, 24);
        WriteRefsCount(1);
        WriteUuid(SetId.Identification, 0);
        TagUuid(0x3B03, SetId.ContentStorage, 0);
        Tag(0x3B09, 16);
        WriteOperationalPattern();
        Tag(0x3B0A, 8 + 16 * DescriptorCount);
        WriteContainerRefs();
        Tag(0x3B0B, 8);
        WriteRefsCount(0);
    }

    private void TagVersion(int tag)
    {
        Tag(tag, 10);
        foreach (int v in BitExact ? [0, 0, 0, 0, 0] : (ReadOnlySpan<int>)[63, 24, 100, 0, 0]) IO.WriteU16BE((ushort)v);
    }

    private void WriteIdentification()
    {
        string company = Meta.Get(Metadata, "company_name") ?? "FFmpeg", product = Meta.Get(Metadata, "product_name") ?? (IsOpAtom ? "OPAtom Muxer" : "OP1a Muxer");
        string platform = BitExact ? "Lavf" : "Lavf linux", version = Meta.Get(Metadata, "product_version") ?? (BitExact ? "0.0.0" : "63.24.100");
        SetKey(0x013000);
        WriteBer(100 + Utf16TagLength(company) + Utf16TagLength(product) + Utf16TagLength(platform) + Utf16TagLength(version));
        TagUuid(0x3C0A, SetId.Identification, 0);
        TagUuid(0x3C09, SetId.Identification, 1);
        TagUtf16(0x3C01, company);
        TagUtf16(0x3C02, product);
        TagVersion(0x3C03);
        TagUtf16(0x3C04, version);
        TagUtf16(0x3C08, platform);
        TagUid(0x3C05, MxfTables.ProductUid);
        Tag64(0x3C06, _timestamp);
        TagVersion(0x3C07);
    }

    private void WriteContentStorage(PackageInfo[] packages)
    {
        SetKey(0x011800);
        WriteBer(60 + 16 * packages.Length);
        TagUuid(0x3C0A, SetId.ContentStorage, 0);
        Tag(0x1901, 16 * packages.Length + 8);
        WriteRefsCount(packages.Length);
        foreach (var p in packages) WriteUuid(p.Type, p.Instance);
        Tag(0x1902, 24);
        WriteRefsCount(1);
        WriteUuid(SetId.EssenceContainerData, 0);
    }

    /// <summary>Track, sequence and the component; stream -1 is the timecode track.</summary>
    private void WriteTrack(int stream, PackageInfo package)
    {
        bool timecode = stream < 0;
        SetKey(0x013b00);
        WriteBer(80);
        TagUuid(0x3C0A, SetId.Track, _trackInstance);
        Tag32(0x4801, stream + 2);
        Tag(0x4804, 4);
        if (package.Type == SetId.MaterialPackage || timecode) IO.WriteU32BE(0);
        else IO.Write(_t[stream].ElementKey.AsSpan(12));
        if (timecode && IsOpAtom) TagRational(0x4B01, _tcRate.Num, _tcRate.Den);
        else TagRational(0x4B01, _tb.Den, _tb.Num);
        Tag64(0x4B02, 0);
        TagUuid(0x4803, SetId.Sequence, _trackInstance);

        SetKey(0x010f00);
        WriteBer(80);
        TagUuid(0x3C0A, SetId.Sequence, _trackInstance);
        CommonFields();
        Tag(0x1001, 24);
        WriteRefsCount(1);
        WriteUuid(timecode ? SetId.TimecodeComponent : SetId.SourceClip, _trackInstance);

        if (timecode)
        {
            SetKey(0x011400);
            WriteBer(75);
            TagUuid(0x3C0A, SetId.TimecodeComponent, _trackInstance);
            CommonFields();
            Tag64(0x1501, (ulong)_tcStart);
            Tag16(0x1502, _tcBase);
            Tag8(0x1503, _tcDrop ? 1 : 0);
            return;
        }
        SetKey(0x011100);
        WriteBer(108);
        TagUuid(0x3C0A, SetId.SourceClip, _trackInstance);
        CommonFields();
        Tag64(0x1201, 0);
        Tag(0x1101, 32);
        if (package.Reference is null) IO.Fill(0, 32);
        else WriteUmid(package.Reference.Instance);
        Tag32(0x1102, package.Type == SetId.SourcePackage && package.Reference is null ? 0 : stream + 2);

        void CommonFields()
        {
            var par = timecode ? null : Streams[stream].Par;
            TagUid(0x0201, timecode ? MxfTables.Smpte12mTimecodeTrackDataUl
                : MxfTables.FindById(MxfTables.DataDefinition, (int)(par!.CodecId == CodecId.Eia_608 ? MediaType.Data : par.CodecType)).Uid);
            Tag64(0x0202, (ulong)(!timecode && IsOpAtom && par!.CodecType == MediaType.Audio ? _bodyOffset / _unitBytes : _duration));
        }
    }

    private void WriteMultiDescriptor()
    {
        SetKey(0x014400);
        WriteBer(64 + 16L * _t.Length);
        TagUuid(0x3C0A, SetId.MultipleDescriptor, 0);
        TagRational(0x3001, _tb.Den, _tb.Num);
        TagUid(0x3004, _containers > 1 ? MxfTables.MultipleDescUl : _t[0].Container);
        Tag(0x3F01, 16 * _t.Length + 8);
        WriteRefsCount(_t.Length);
        for (int i = 0; i < _t.Length; i++) WriteUuid(SetId.SubDescriptor, i);
    }

    // ---------------------------------------------------------------- descriptors

    /// <summary>The key and a length to be filled in by EndSet.</summary>
    private long BeginSet(UInt128 key)
    {
        IO.WriteUid(key);
        WriteBer4(0);
        return IO.Position;
    }

    private void EndSet(long start)
    {
        long end = IO.Position;
        IO.Seek(start - 4);
        WriteBer4((int)(end - start));
        IO.Seek(end);
    }

    private long GenericDescriptor(int i, UInt128 key)
    {
        var par = Streams[i].Par;
        long pos = BeginSet(key);
        TagUuid(0x3C0A, SetId.SubDescriptor, i);
        Tag32(0x3006, i + 2);
        if (!IsD10 && par.CodecId is CodecId.Pcm_s16le or CodecId.Pcm_s24le && !IsD10) TagRational(0x3001, par.SampleRate, 1);
        else TagRational(0x3001, _tb.Den, _tb.Num);
        TagUid(0x3004, _t[i].Container);
        return pos;
    }

    private int ChromaLocation(CodecParameters par, PixFmtDescriptor desc)
    {
        const int Left = 1, Center = 2, TopLeft = 3;
        if (par.ChromaLocation != 0) return par.ChromaLocation;
        if (desc.Log2ChromaH == 0) return TopLeft;
        if (desc.Log2ChromaW != 1 || desc.Log2ChromaH != 1) return 0;
        if (par.FieldOrder is FieldOrder.Unknown or FieldOrder.Progressive && par.CodecId is CodecId.Mjpeg or CodecId.Mpeg1video) return Center;
        return par.FieldOrder != FieldOrder.Progressive && par.CodecId == CodecId.Mpeg2video ? Left : 0;
    }

    private void PictureDescriptor(int i)
    {
        var (par, t) = (Streams[i].Par, _t[i]);
        var desc = PixelFormats.Get(par.PixelFormat);
        int lace = t.Interlaced ? 1 : 0, depth = desc.Comp[0].Depth;
        long pos = GenericDescriptor(i, t.DescriptorKey);
        if (t.Primaries == 2) t.Primaries = par.ColorPrimaries;
        if (t.Trc == 2) t.Trc = par.ColorTransfer;
        if (t.Space == 2) t.Space = par.ColorSpace;
        if (t.Range == ColorRange.Unspecified) t.Range = par.ColorRange;
        UInt128 primaries = MxfTables.FindById(MxfTables.ColorPrimaries, t.Primaries).Uid, trc = MxfTables.FindById(MxfTables.ColorTrc, t.Trc).Uid,
            space = MxfTables.FindById(MxfTables.ColorSpace, t.Space).Uid;
        int width = par.Width, height = par.Height;
        if (par.CodecId == CodecId.Dvvideo) width = height == 1080 ? 1920 : height == 720 ? 1280 : width;
        int displayWidth = width;
        if (par.CodecId is CodecId.Mpeg2video or CodecId.H264 || par.CodecId == CodecId.Dnxhd && t.Cid >= 1270) (width, height) = ((width + 15) / 16 * 16, (height + 15) / 16 * 16);
        Tag32(0x3203, width);
        Tag32(0x3202, height >> lace);
        if (IsD10)
        {
            Tag32(0x3216, 0);
            Tag32(0x3213, 0);
            Tag32(0x3214, 0);
        }
        Tag32(0x3205, displayWidth);
        Tag32(0x3204, par.Height >> lace);
        Tag32(0x3206, 0);
        Tag32(0x3207, 0);
        Tag32(0x3209, displayWidth);
        int displayHeight = (par.Width, par.Height) switch { (720, 608) => 576, (720, 512) => t.Interlaced ? 486 : 480, _ => par.Height };
        Tag32(0x3208, displayHeight >> lace);
        Tag32(0x320A, 0);
        Tag32(0x320B, par.Height - displayHeight >> lace);
        if (t.Interlaced) Tag32(0x3217, t.DisplayF2Offset);
        if (t.J2k is { Depth: not 0 }) depth = t.J2k.Depth;
        if (t.DescriptorKey == MxfTables.RgbaDescriptorKey)
        {
            Tag(0x3401, 16);
            if (t.J2k is not null && t.J2k.Layout[0] != 0) IO.Write(t.J2k.Layout);
            else
            {
                Span<byte> rgb = [(byte)'R', (byte)depth, (byte)'G', (byte)depth, (byte)'B', (byte)depth, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
                IO.Write(rgb);
            }
            if (!desc.Has(PixFmtFlags.Float) && !(par.CodecId == CodecId.Dnxhd && t.Range == ColorRange.Unspecified))
            {
                uint max = (uint)((1UL << depth) - 1), min = 0;
                if (t.Range == ColorRange.Mpeg) (max, min) = (235u << depth - 8, 16u << depth - 8);
                Tag32(0x3406, max);
                Tag32(0x3407, min);
            }
        }
        else
        {
            Tag32(0x3301, depth);
            Tag32(0x3302, 1 << desc.Log2ChromaW);
            Tag32(0x3308, 1 << desc.Log2ChromaH);
            // top left, left, top, center
            Tag8(0x3303, IsD10 ? 0 : ChromaLocation(par, desc) switch { 3 => 0, 1 => 6, 4 => 1, 2 => 3, _ => 0xff });
            Tag16(0x3307, 0);
            if (t.Range != ColorRange.Unspecified)
            {
                var (black, white, color) = t.Range == ColorRange.Mpeg ? (1 << depth - 4, 235 << depth - 8, (14 << depth - 4) + 1) : (0, (1 << depth) - 1, 1 << depth);
                Tag32(0x3304, black);
                Tag32(0x3305, white);
                Tag32(0x3306, color);
            }
        }
        if (t.SignalStandard != 0) Tag8(0x3215, t.SignalStandard);
        Tag8(0x320C, lace);
        int f1 = 0, f2 = 0, progressive = 0;
        if (par.Width == 720 || par.Width == 704 && par.Height is 480 or 576 && par.Width == 704)
        {
            bool dv = par.CodecId == CodecId.Dvvideo;
            (f1, f2, progressive) = par.Height switch
            {
                576 => (23, dv ? 335 : 336, 45), 608 => (7, 320, 13), 480 => (23, dv ? 285 : 286, 45), 486 => (21, 283, 0), 512 => (7, 270, 13), _ => (0, 0, 0),
            };
        }
        else if (par.Height == 720 && par.Width is 1280 or 960 && par.Height == 720) progressive = 26;
        else if (par.Height == 1080 && par.Width is 1920 or 1440 or 1280 && par.Height == 1080) (f1, f2, progressive) = (21, 584, 42);
        if (!t.Interlaced) (f1, f2) = (progressive, 0);
        Tag(0x320D, 16);
        IO.WriteU32BE(2);
        IO.WriteU32BE(4);
        IO.WriteU32BE((uint)f1);
        IO.WriteU32BE((uint)f2);
        TagRational(0x320E, t.Aspect.Num, t.Aspect.Den);
        if (primaries != 0) TagUid(0x3219, primaries);
        if (trc != 0) TagUid(0x3210, trc);
        if (space != 0) TagUid(0x321A, space);
        TagUid(0x3201, t.Codec);
        if (par.SideData.Find(static s => s.Type == PacketSideDataType.MasteringDisplayMetadata)?.Data is { Length: >= 88 } m)
        {
            if (m[80] != 0)
            {
                Tag(0x8301, 12);
                for (int k = 0; k < 6; k++) IO.WriteU16BE((ushort)Math.Clamp(Mastering(m, k, 50000), 0, 65535));
                Tag(0x8302, 4);
                for (int k = 6; k < 8; k++) IO.WriteU16BE((ushort)Math.Clamp(Mastering(m, k, 50000), 0, 65535));
            }
            if (m[84] != 0)
            {
                Tag32(0x8303, (uint)Mastering(m, 9, 10000));
                Tag32(0x8304, (uint)Mastering(m, 8, 10000));
            }
        }
        if (t.Interlaced && t.FieldDominance != 0) Tag8(0x3212, t.FieldDominance);
        if (t.SubDescriptor != 0)
        {
            Tag(0x8100, 24);
            WriteRefsCount(1);
            WriteUuid(t.SubDescriptor, 0);
        }
        if (t.DescriptorKey == MxfTables.MpegvideoDescriptorKey)
        {
            Tag32(0x8000, t.BitRate);
            Tag8(0x8007, par.Profile << 4 | par.Level | (par.Profile == 0 ? 0x80 : 0));
            Tag8(0x8003, t.LowDelay);
            Tag8(0x8004, t.SeqClosedGop);
            Tag16(0x8006, t.MaxGop);
            Tag16(0x8008, t.BPictures);
        }
        EndSet(pos);
        if (t.SubDescriptor == SetId.AvcSubDescriptor)
        {
            pos = BeginSet(MxfTables.AvcSubdescriptorKey);
            TagUuid(0x3C0A, SetId.AvcSubDescriptor, 0);
            Tag8(0x8200, 0xFF);
            Tag8(0x8201, par.Profile);
            Tag8(0x8202, par.Level);
            EndSet(pos);
        }
        else if (t.SubDescriptor == SetId.Ffv1SubDescriptor)
        {
            pos = BeginSet(MxfTables.Ffv1SubdescriptorKey);
            TagUuid(0x3C0A, SetId.Ffv1SubDescriptor, 0);
            if (par.ExtraData.Length != 0)
            {
                Tag(0xDFDB, par.ExtraData.Length);
                IO.Write(par.ExtraData);
            }
            Tag16(0xDFDA, t.Version);
            if (par.ExtraData.Length != 0) Tag16(0xDFD9, t.Micro);
            EndSet(pos);
        }
        else if (t.J2k is { } j)
        {
            pos = BeginSet(MxfTables.Jpeg2000SubdescriptorKey);
            TagUuid(0x3C0A, SetId.Jpeg2000SubDescriptor, 0);
            Tag(0x8401, 2);
            IO.Write(j.Header.AsSpan(0, 2));
            for (int k = 0; k < 8; k++)
            {
                Tag(0x8402 + k, 4);
                IO.Write(j.Header.AsSpan(2 + 4 * k, 4));
            }
            Tag16(0x840A, j.Components);
            Tag(0x840B, 8 + 3 * j.Components);
            IO.WriteU32BE((uint)j.Components);
            IO.WriteU32BE(3);
            IO.Write(j.ComponentSizes.AsSpan(0, 3 * j.Components));
            if (j.Layout[0] != 0)
            {
                Tag(0x840C, 16);
                IO.Write(j.Layout);
            }
            EndSet(pos);
        }
    }

    private static long Mastering(ReadOnlySpan<byte> m, int i, int den) =>
        MathUtil.Rescale(BinaryPrimitives.ReadInt32LittleEndian(m[(8 * i)..]), den, BinaryPrimitives.ReadInt32LittleEndian(m[(8 * i + 4)..]));

    private void SoundDescriptor(int i, UInt128 key, bool wave)
    {
        var par = Streams[i].Par;
        long pos = GenericDescriptor(i, key);
        if (IsOpAtom) Tag64(0x3002, (ulong)(_bodyOffset / _unitBytes));
        Tag8(0x3D02, 1);
        TagRational(0x3D03, par.SampleRate, 1);
        if (IsD10) Tag8(0x3D04, 0);
        Tag32(0x3D07, IsD10 && _channelCount != -1 ? _channelCount : par.ChannelLayout.Channels);
        Tag32(0x3D01, AudioUtil.BitsPerSample(par.CodecId));
        if (wave)
        {
            Tag16(0x3D0A, par.BlockAlign);
            Tag32(0x3D09, par.BlockAlign * par.SampleRate);
        }
        EndSet(pos);
    }

    private void WriteDescriptor(int i)
    {
        switch (_t[i].Index)
        {
            case EssenceIndex.Aes3: SoundDescriptor(i, MxfTables.Aes3DescriptorKey, true); break;
            case EssenceIndex.Wav: SoundDescriptor(i, MxfTables.WavDescriptorKey, true); break;
            case EssenceIndex.D10Audio: SoundDescriptor(i, MxfTables.GenericSoundDescriptorKey, false); break;
            case EssenceIndex.S436m: EndSet(GenericDescriptor(i, MxfTables.S436mAncDescriptorKey)); break;
            default: PictureDescriptor(i); break;
        }
    }

    // ---------------------------------------------------------------- packages

    private int WriteUserComments()
    {
        int count = 0;
        foreach (var (key, value) in Metadata)
        {
            if (!key.StartsWith("comment_", StringComparison.OrdinalIgnoreCase)) continue;
            if (_taggedValues >= ushort.MaxValue) break;
            string name = key[8..];
            int nameSize = Utf16TagLength(name), size = 13 + Utf16TagLength(value);
            if (nameSize == 0 || size == 13) continue;
            SetKey(0x013f00);
            WriteBer(24 + nameSize + size);
            TagUuid(0x3C0A, SetId.TaggedValue, _taggedValues);
            TagUtf16(0x5001, name);
            Tag(0x5003, size);
            IO.Write([0x4c, 0x00, 0x02, 0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x06, 0x0e, 0x2b, 0x34, 0x01, 0x04, 0x01, 0x01]);
            IO.WriteStr16LE(value);
            _taggedValues++;
            count++;
        }
        return count;
    }

    private void WritePackage(PackageInfo p)
    {
        int tracks = _t.Length + 1, name = Utf16TagLength(p.Name), comments = 0;
        long extra = _comments ? 12 : 0;
        if (p.Type == SetId.MaterialPackage)
        {
            if (_comments) comments = WriteUserComments();
            SetKey(0x013600);
            WriteBer(92 + name + 16 * tracks + 16 * comments + extra);
        }
        else
        {
            SetKey(0x013700);
            WriteBer(112 + name + 16 * tracks + extra);
        }
        TagUuid(0x3C0A, p.Type, p.Instance);
        Tag(0x4401, 32);
        WriteUmid(p.Instance);
        if (name != 0) TagUtf16(0x4402, p.Name!);
        Tag64(0x4405, _timestamp);
        Tag64(0x4404, _timestamp);
        Tag(0x4403, tracks * 16 + 8);
        WriteRefsCount(tracks);
        for (int i = 0; i < tracks; i++) WriteUuid(SetId.Track, _trackInstance + i);
        if (_comments)
        {
            Tag(0x4406, comments * 16 + 8);
            WriteRefsCount(comments);
            for (int i = 0; i < comments; i++) WriteUuid(SetId.TaggedValue, _taggedValues - comments + i);
        }
        if (p.Type == SetId.SourcePackage && p.Instance == 1)
        {
            if (_t.Length > 1)
            {
                TagUuid(0x4701, SetId.MultipleDescriptor, 0);
                WriteMultiDescriptor();
            }
            else TagUuid(0x4701, SetId.SubDescriptor, 0);
        }
        else if (p.Type == SetId.SourcePackage && p.Instance == 2)
        {
            TagUuid(0x4701, SetId.TapeDescriptor, 0);
            SetKey(0x012e00);
            WriteBer(20);
            TagUuid(0x3C0A, SetId.TapeDescriptor, 0);
        }
        WriteTrack(-1, p);
        _trackInstance++;
        for (int i = 0; i < _t.Length; i++)
        {
            WriteTrack(i, p);
            _trackInstance++;
            if (p.Type == SetId.SourcePackage && p.Instance == 1) WriteDescriptor(i);
        }
    }

    private void WriteHeaderMetadata()
    {
        string? file = Meta.Get(Metadata, "file_package_name"), reel = Meta.Get(Metadata, "reel_name");
        foreach (var st in Streams) file ??= Meta.Get(st.Metadata, "file_package_name");
        PackageInfo? tape = reel is null ? null : new(reel, SetId.SourcePackage, 2, null);
        PackageInfo source = new(file, SetId.SourcePackage, 1, tape), material = new(Meta.Get(Metadata, "material_package_name"), SetId.MaterialPackage, 0, source);
        PackageInfo[] packages = tape is null ? [material, source] : [material, source, tape];
        WritePreface();
        WriteIdentification();
        WriteContentStorage(packages);
        _trackInstance = 0;
        foreach (var p in packages) WritePackage(p);
        SetKey(0x012300);
        WriteBer(72);
        TagUuid(0x3C0A, SetId.EssenceContainerData, 0);
        Tag(0x2701, 32);
        WriteUmid(1);
        Tag32(0x3F07, 1);
        Tag32(0x3F06, 2);
    }

    // ---------------------------------------------------------------- partitions and index

    private int SliceCount => _unitBytes == 0 && _t.Length > 1 ? 1 : 0;
    private int EntrySize => 11 + 4 * SliceCount;
    private int MaxEntries => (ushort.MaxValue - 8) / EntrySize;
    private int DeltaCount => _t.Length + (IsOpAtom ? 0 : 1);
    private int IndexHeaderSize => 85 + 12 + 6 * DeltaCount;

    private void WriteIndexHeader(long start, int duration)
    {
        IO.WriteUid(MxfTables.IndexTableSegmentKey);
        WriteBer4(IndexHeaderSize + (duration != 0 ? 12 + duration * EntrySize : 0));
        TagUuid(0x3C0A, SetId.IndexTableSegment, (int)start);
        TagRational(0x3F0B, _tb.Den, _tb.Num);
        Tag64(0x3F0C, (ulong)start);
        Tag64(0x3F0D, (ulong)duration);
        Tag32(0x3F05, _unitBytes);
        Tag32(0x3F06, 2);
        Tag32(0x3F07, 1);
        Tag8(0x3F08, SliceCount);
        Tag(0x3F09, 8 + DeltaCount * 6);
        IO.WriteU32BE((uint)DeltaCount);
        IO.WriteU32BE(6);
        if (!IsOpAtom) IO.Fill(0, 6);
        int delta = 0;
        for (int i = 0; i < _t.Length; i++)
        {
            var t = _t[i];
            IO.WriteByte((byte)t.TemporalReordering);
            IO.WriteByte((byte)(_unitBytes == 0 && i != 0 ? 1 : 0));
            if (_unitBytes != 0) IO.WriteU32BE((uint)t.SliceOffset);
            else if (i == 0) IO.WriteU32BE(IsOpAtom ? 0u : Kag);
            else
            {
                IO.WriteU32BE((uint)delta);
                delta += t.ElementSize;
            }
        }
    }

    private void WriteIndexSegments()
    {
        if (_editUnits == 0 && _unitBytes == 0) return;
        if (_unitBytes != 0)
        {
            WriteIndexHeader(_lastIndexed, 0);
            return;
        }
        var t = _t[0];
        int key = _lastKey, previous = 0, max = MaxEntries;
        for (int i = 0; i < _editUnits; i++)
        {
            if (i % max == 0)
            {
                int n = Math.Min(_editUnits - i, max);
                if (i != 0) WriteKlvFill();
                WriteIndexHeader(_lastIndexed + i, n);
                Tag(0x3F0A, 8 + n * EntrySize);
                IO.WriteU32BE((uint)n);
                IO.WriteU32BE((uint)EntrySize);
            }
            ref var e = ref _index[i];
            int temporal = 0;
            if ((e.Flags & 0x33) == 0)
            {
                t.MaxGop = Math.Max(t.MaxGop, i - _lastKey);
                _lastKey = key;
                key = i;
            }
            if (t.TemporalReordering != 0)
            {
                int number = i - key;
                if (number != e.TemporalRef)
                {
                    int j = key;
                    while (j < _editUnits && number != _index[j].TemporalRef) j++;
                    temporal = Offset(j - key - number);
                }
            }
            IO.WriteByte((byte)temporal);
            if ((e.Flags & 0x30) == 0x30)
            {
                t.BPictures = Math.Max(t.BPictures, i - previous);
                IO.WriteByte((byte)Offset(_lastKey - i));
            }
            else
            {
                IO.WriteByte((byte)Offset(key - i));
                if ((e.Flags & 0x20) == 0x20) _lastKey = key;
                previous = i;
            }
            if ((e.Flags & 0x33) == 0 && (e.Flags & 0x40) != 0 && temporal == 0) e.Flags |= 0x80;
            IO.WriteByte(e.Flags);
            IO.WriteU64BE((ulong)e.Offset);
            if (SliceCount != 0) IO.WriteU32BE(e.SliceOffset);
        }
        _lastKey = key - _editUnits;
        _lastIndexed += _editUnits;
        _editUnits = 0;

        static int Offset(int v) => v is >= -128 and <= 127 ? v : throw SharpFFException.NotSupported("MXF index offset out of range");
    }

    private void WritePartition(int bodySid, int indexSid, UInt128 key, bool metadata, bool record = true)
    {
        long indexBytes = 0, offset = IO.Position;
        if (_unitBytes == 0 && _editUnits != 0)
        {
            int segments = 1 + (_editUnits - 1) / MaxEntries, header = 20 + IndexHeaderSize + 12;
            indexBytes = (long)segments * header + (long)_editUnits * EntrySize + (long)(segments - 1) * FillSize(header + MaxEntries * EntrySize);
        }
        else if (_unitBytes != 0 && indexSid != 0) indexBytes = 20 + IndexHeaderSize;
        if (indexBytes != 0) indexBytes += FillSize(indexBytes);
        bool body = key == MxfTables.BodyPartitionKey && record;
        if (body) _bodies.Add(offset);
        IO.WriteUid(key);
        WriteBer4(88 + 16 * DescriptorCount);
        IO.WriteU16BE(1);
        IO.WriteU16BE(3);
        IO.WriteU32BE(Kag);
        IO.WriteU64BE((ulong)offset);
        IO.WriteU64BE((ulong)(body && _bodies.Count > 1 ? _bodies[^2] : key == MxfTables.FooterPartitionKey && _bodies.Count != 0 ? _bodies[^1] : 0));
        IO.WriteU64BE((ulong)_footer);
        long headerSize = IO.Position;
        IO.WriteU64BE(0);
        IO.WriteU64BE((ulong)indexBytes);
        IO.WriteU32BE(indexBytes != 0 ? (uint)indexSid : 0);
        IO.WriteU64BE((ulong)(bodySid != 0 && _editUnits != 0 && _bodies.Count != 0 && !IsOpAtom ? _bodyOffset : 0));
        IO.WriteU32BE((uint)bodySid);
        WriteOperationalPattern();
        WriteContainerRefs();
        if (!metadata) return;
        WriteKlvFill();
        long start = IO.Position;
        WritePrimerPack();
        WriteKlvFill();
        WriteHeaderMetadata();
        long pos = IO.Position;
        IO.Seek(headerSize);
        IO.WriteU64BE((ulong)(pos - start + FillSize(pos)));
        IO.Seek(pos);
    }
}
