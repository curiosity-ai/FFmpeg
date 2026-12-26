// Port of the codec configuration atoms of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private static ReadOnlySpan<byte> Ac3Layouts => [0x03, 0x04, 0x03, 0x07, 0x03, 0x07, 0x03, 0x07]; // front channels of ff_ac3_channel_layout_tab
    private static ulong Ac3Mask(int acmod, int lfe) =>
        Ac3Layouts[acmod] | (acmod switch { 4 or 5 => 0x100UL, 6 or 7 => 0x600UL, _ => 0 }) | (lfe != 0 ? 8UL : 0);

    /// <summary>av_packet_side_data_new on coded_side_data.</summary>
    private static void SetCoded(CodecParameters par, int type, byte[] data)
    {
        int i = par.SideData.FindIndex(s => s.Type == type);
        if (i >= 0) par.SideData[i] = new SideData(type, data);
        else par.SideData.Add(new SideData(type, data));
    }

    private static void SetServiceType(CodecParameters par, int bsmod, int acmod, int lfe)
    {
        par.ChannelLayout = ChannelLayout.FromMask(Ac3Mask(acmod, lfe));
        if (par.ChannelLayout.Channels > 1 && bsmod == 7) bsmod = 8; // AV_AUDIO_SERVICE_TYPE_KARAOKE
        var d = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(d, bsmod);
        SetCoded(par, PacketSideDataType.AudioServiceType, d);
    }

    private void ReadDac3(IOReader pb)
    {
        if (LastStream is not { } st) return;
        int v = (int)pb.ReadU24BE();
        SetServiceType(st.Par, v >> 14 & 7, v >> 11 & 7, v >> 10 & 1);
    }

    private void ReadDec3(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size is < 5 or > 1 << 30) throw SharpFFException.InvalidData("invalid dec3 size");
        var x = st.Par.ExtraData = ReadSize(pb, atom.Size);
        int v = x[2] << 16 | x[3] << 8 | x[4];
        SetServiceType(st.Par, v >> 12 & 0x1f, v >> 9 & 7, v >> 8 & 1);
    }

    private static ReadOnlySpan<int> DtsProfiles =>
        [-99, 20, 30, 30, 40, 50, 50, 50, 50, 50, 50, 50, 50, 50, 60, 60, 60, 60, 70, 20, 50, 60];
    private static ReadOnlySpan<ulong> DtsChannels =>
    [
        0x4, 0x3, 0x600, 0x8, 0x100, 0x5000, 0x30, 0x2000, 0x800, 0xc0, 0x180000000, 0x3UL << 41, 0x800000000, 0x3UL << 36, 0x10000, 0x28000,
    ];

    private void ReadDdts(IOReader pb)
    {
        var d = ReadSize(pb, 20);
        if (LastStream is not { } st) return;
        var gb = new BitReader(d);
        st.Par.SampleRate = (int)gb.Read(32);
        if (st.Par.SampleRate <= 0) throw SharpFFException.InvalidData($"Invalid sample rate {st.Par.SampleRate}");
        gb.Skip(32);
        st.Par.BitRate = gb.Read(32);
        st.Par.BitsPerCodedSample = (int)gb.Read(8);
        int duration = (int)gb.Read(2), construction = (int)gb.Read(5);
        gb.Skip(22);
        int representation = (int)gb.Read(3), code = (int)gb.Read(16);
        st.Par.FrameSize = 512 << duration;
        st.Par.Profile = construction <= 21 ? DtsProfiles[construction] : -99;
        ulong mask = 0;
        for (int i = 0; i < 16; i++) if ((code >> i & 1) != 0) mask |= DtsChannels[i];
        if (mask != 0) st.Par.ChannelLayout = ChannelLayout.FromMask(mask);
        else if (representation is 2 or 3) st.Par.ChannelLayout = ChannelLayout.Stereo;
    }

    private void ReadChan(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st || atom.Size < 16) return;
        pb.Skip(4);
        try
        {
            if (st.Par.CodecId == CodecId.Alac)
            {   // the sample entry channel count may be a placeholder
                ChannelLayout l = default;
                MovChannels.ReadChan(pb, ref l, atom.Size - 4, 255);
                if (l.Order != ChannelOrder.Unspecified) st.Par.ChannelLayout = l;
            }
            else MovChannels.ReadChan(pb, ref st.Par.ChannelLayout, atom.Size - 4, 0);
        }
        catch (SharpFFException) { }
    }

    private void ReadChnl(IOReader pb, MovAtom atom)
    {
        long end = SatAdd(pb.Position, atom.Size);
        if (LastStream is not { } st) return;
        int version = pb.ReadByte();
        uint flags = pb.ReadU24BE();
        if (version > 1 || flags != 0)
        {
            Log.Warn($"Unsupported 'chnl' box with version {version}, flags: 0x{flags:x}");
            return;
        }
        try { MovChannels.ReadChnl(pb, ref st.Par.ChannelLayout, version); }
        catch (SharpFFException) { }
        if (pb.Position != end) pb.Seek(end);
    }

    private void ReadWfex(IOReader pb, MovAtom atom)
    {
        if (CurrentStream is { } st) RiffReader.ReadWavHeader(pb, st.Par, atom.Size);
    }

    private void ReadAdpcmWfex(IOReader pb, MovAtom atom)
    {
        if (CurrentStream is not { } st || st.Par.CodecId != CodecId.Adpcm_ms) return;
        var par = new CodecParameters();
        try { RiffReader.ReadWavHeader(pb, par, atom.Size); }
        catch (SharpFFException) { return; }
        if (par.CodecId == CodecId.Adpcm_ms && par.ExtraData.Length > 0) st.Par.ExtraData = par.ExtraData;
    }

    private void InvalidClap()
    {
        if (Explode) throw SharpFFException.InvalidData("Invalid clap box");
        Log.Warn("Invalid clap box");
    }

    private void ReadClap(IOReader pb)
    {
        if (CurrentStream is not { } st) return;
        int w = st.Par.Width, h = st.Par.Height;
        if ((w == 0 || h == 0) && Item(_currentItem) is { } item) (w, h) = (item.Width, item.Height);
        if (w == 0 || h == 0) { InvalidClap(); return; }
        var aw = new Rational((int)pb.ReadU32BE(), (int)pb.ReadU32BE());
        var ah = new Rational((int)pb.ReadU32BE(), (int)pb.ReadU32BE());
        var ho = new Rational((int)pb.ReadU32BE(), (int)pb.ReadU32BE());
        var vo = new Rational((int)pb.ReadU32BE(), (int)pb.ReadU32BE());
        Rational half = new(1, 2), one = new(1, 1);
        if (aw.Num < 0 || aw.Den <= 0 || ah.Num < 0 || ah.Den <= 0 || ho.Den <= 0 || vo.Den <= 0
            || Rational.Compare(new(w, 1), aw) < 0 || Rational.Compare(new(h, 1), ah) < 0) { InvalidClap(); return; }
        var px = new Rational(w - 1, 1) * half + ho;
        var py = new Rational(h - 1, 1) * half + vo;
        aw = (aw - one) * half;
        ah = (ah - one) * half;
        long left = (long)(px - aw).ToDouble(), right = (long)(px + aw).ToDouble(), top = (long)(py - ah).ToDouble(), bottom = (long)(py + ah).ToDouble();
        if (top < 0 || bottom < 0 || bottom > h - 1 || left < 0 || right < 0 || right > w - 1) { InvalidClap(); return; }
        bottom = h - 1 - bottom;
        right = w - 1 - right;
        if ((left | right | top | bottom) == 0) return;
        if (left + right >= w || top + bottom >= h) { InvalidClap(); return; }
        var d = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(d, (uint)top);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), (uint)bottom);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(8), (uint)left);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), (uint)right);
        SetCoded(st.Par, PacketSideDataType.FrameCropping, d);
    }

    private void ReadPasp(IOReader pb)
    {
        int num = (int)pb.ReadU32BE(), den = (int)pb.ReadU32BE();
        if (LastStream is not { } st || den == 0) return;
        (Track(st).HSpacing, Track(st).VSpacing) = (num, den);
    }

    private void SetLittleEndian()
    {
        if (CurrentStream is not { } st) return;
        st.Par.CodecId = st.Par.CodecId switch
        {
            CodecId.Pcm_s16be => CodecId.Pcm_s16le,
            CodecId.Pcm_s24be => CodecId.Pcm_s24le,
            CodecId.Pcm_s32be => CodecId.Pcm_s32le,
            CodecId.Pcm_f32be => CodecId.Pcm_f32le,
            CodecId.Pcm_f64be => CodecId.Pcm_f64le,
            var c => c,
        };
    }

    private void ReadPcmc(IOReader pb, MovAtom atom)
    {
        if (atom.Size < 6 || pb.ReadU32BE() != 0) throw SharpFFException.InvalidData("Unsupported 'pcmC' box");
        int flags = pb.ReadByte(), bits = pb.ReadByte();
        if (CurrentStream is not { } st) return;
        uint fmt = Track(st).Format;
        st.Par.CodecId = (fmt == Bytes.Tag("fpcm"), fmt == Bytes.Tag("ipcm"), bits) switch
        {
            (true, _, 32) => CodecId.Pcm_f32be,
            (true, _, 64) => CodecId.Pcm_f64be,
            (_, true, 16) => CodecId.Pcm_s16be,
            (_, true, 24) => CodecId.Pcm_s24be,
            (_, true, 32) => CodecId.Pcm_s32be,
            _ => throw SharpFFException.InvalidData($"invalid pcm_sample_size {bits} for {FourCCString(fmt)}"),
        };
        if ((flags & 1) != 0) SetLittleEndian();
        st.Par.BitsPerCodedSample = AudioUtil.BitsPerSample(st.Par.CodecId);
    }

    private void ReadColr(IOReader pb, MovAtom atom)
    {
        var st = CurrentStream;
        var item = st is null ? Item(_currentItem) : null;
        if (st is null && item is null) return;
        uint type = FourCC(ReadSize(pb, 4));
        if (type == Bytes.Tag("prof"))
        {
            var icc = ReadSize(pb, atom.Size - 4);
            if (st is null)
            {
                item!.Icc = icc;
                return;
            }
            SetCoded(st.Par, PacketSideDataType.IccProfile, icc);
            Track(st).StsdColrTrc = 1;
            return;
        }
        if (type != Bytes.Tag("nclx") && type != Bytes.Tag("nclc"))
        {
            Log.Warn($"unsupported color_parameter_type {FourCCString(type)}");
            return;
        }
        if (st is null) return;
        int pri = pb.ReadU16BE(), trc = pb.ReadU16BE(), mat = pb.ReadU16BE();
        if (type == Bytes.Tag("nclx")) st.Par.ColorRange = pb.ReadByte() >> 7 != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        if (pri is not ((>= 1 and <= 12 and not 3) or 22 or 256)) pri = 2;
        if (trc is not ((>= 1 and <= 18 and not 3) or 256)) trc = 2;
        if (mat is 3 or > 17) mat = 2;
        st.Par.ColorPrimaries = pri;
        st.Par.ColorTransfer = trc;
        Track(st).StsdColrTrc = trc != 2 ? 1 : 0;
        st.Par.ColorSpace = mat;
    }

    private static uint FourCC(ReadOnlySpan<byte> d) => BinaryPrimitives.ReadUInt32LittleEndian(d);

    private void ReadGama(IOReader pb, MovAtom atom)
    {
        if (CurrentStream is not { } st || atom.Size < 4) return;
        double gamma = pb.ReadU32BE() / 65536.0;
        if (Math.Abs(gamma - 2.2) < 0.01) Track(st).StsdGamaTrc = 4;
        else if (Math.Abs(gamma - 2.8) < 0.01) Track(st).StsdGamaTrc = 5;
    }

    private void ReadFiel(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size < 2) throw SharpFFException.InvalidData("invalid fiel size");
        int v = pb.ReadU16BE();
        st.Par.FieldOrder = v switch
        {
            0x0201 => FieldOrder.TT, 0x0206 => FieldOrder.BB, 0x0209 => FieldOrder.TB, 0x020E => FieldOrder.BT,
            _ => v >> 8 == 1 ? FieldOrder.Progressive : FieldOrder.Unknown,
        };
        if (st.Par.FieldOrder == FieldOrder.Unknown && v != 0) Log.Error($"Unknown MOV field order 0x{v:x4}");
    }

    /// <summary>mov_realloc_extradata + mov_read_atom_into_extradata: appends the box including its header. Returns the old size.</summary>
    private static int AppendExtraData(IOReader pb, MovAtom atom, CodecParameters par)
    {
        int old = par.ExtraData.Length;
        if (atom.Size < 0 || old + atom.Size + 8 + FFConst.InputPadding > int.MaxValue) throw SharpFFException.InvalidData("extradata too large");
        var payload = ReadSize(pb, atom.Size);
        var x = new byte[old + 8 + payload.Length];
        par.ExtraData.CopyTo(x, 0);
        BinaryPrimitives.WriteUInt32BigEndian(x.AsSpan(old), (uint)(atom.Size + 8));
        BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(old + 4), atom.Type);
        payload.CopyTo(x, old + 8);
        par.ExtraData = x;
        return old;
    }

    private void ReadExtraFor(IOReader pb, MovAtom atom, CodecId id)
    {
        if (LastStream is { } st && st.Par.CodecId == id) AppendExtraData(pb, atom, st.Par);
    }

    private void ReadAvid(IOReader pb, MovAtom atom)
    {
        ReadExtraFor(pb, atom, CodecId.Avui);
        ReadExtraFor(pb, atom, CodecId.Dnxhd);
    }

    private void ReadTargaY216(IOReader pb, MovAtom atom)
    {
        ReadExtraFor(pb, atom, CodecId.Targa_y216);
        if (LastStream is { Par.ExtraData: { Length: >= 40 } x } st)
            (st.Par.Height, st.Par.Width) = (x[36] << 8 | x[37], x[38] << 8 | x[39]);
    }

    private void ReadAres(IOReader pb, MovAtom atom)
    {
        if (LastStream is { } st)
        {
            var par = st.Par;
            if (par.CodecTag == Bytes.Tag("AVin") && par.CodecId == CodecId.H264 && atom.Size > 11)
            {   // AVID AVCI50: force a width of 1440 to select the correct SPS and PPS
                pb.Skip(10);
                if (pb.ReadU16BE() is 0xd4d or 0xd4e) par.Width = 1440;
                return;
            }
            if ((par.CodecTag == Bytes.Tag("AVd1") || par.CodecTag == Bytes.Tag("AVj2") || par.CodecTag == Bytes.Tag("AVdn")) && atom.Size >= 24)
            {
                pb.Skip(12);
                int num = (int)pb.ReadU32BE(), den = (int)pb.ReadU32BE();
                if (num <= 0 || den <= 0) return;
                uint mode = pb.ReadU32BE();
                if (mode == 2 && den >= int.MaxValue / 2) return;
                if (mode is 1 or 2) st.State.DisplayAspectRatio = new(num, mode == 2 ? den * 2 : den);
                return;
            }
        }
        ReadAvid(pb, atom);
    }

    private void ReadAclr(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st || st.Par.CodecId == CodecId.H264) return;
        if (atom.Size != 16)
        {
            Log.Warn($"aclr not decoded - unexpected size {atom.Size}");
            return;
        }
        int old = AppendExtraData(pb, atom, st.Par);
        switch (st.Par.ExtraData[old + 19])
        {
            case 1: st.Par.ColorRange = ColorRange.Mpeg; break;
            case 2: st.Par.ColorRange = ColorRange.Jpeg; break;
            case var v: Log.Warn($"ignored unknown aclr value ({v})"); break;
        }
    }

    private void ReadWave(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size is < 0 or > 1 << 30) throw SharpFFException.InvalidData("invalid wave size");
        var par = st.Par;
        if (par.CodecId is CodecId.Qdm2 or CodecId.Qdmc or CodecId.Speex or CodecId.Opus or CodecId.Vorbis)
        {   // pass the entire wave payload to the decoder
            par.ExtraData = ReadSize(pb, atom.Size);
            if (par.CodecId == CodecId.Opus)
            {
                if (par.ExtraData.Length < 19) throw SharpFFException.InvalidData("invalid OpusHead");
                par.InitialPadding = BinaryPrimitives.ReadUInt16LittleEndian(par.ExtraData.AsSpan(10));
            }
            return;
        }
        if (atom.Size <= 8) { pb.Skip(atom.Size); return; }
        if (par.CodecId == CodecId.Alac && atom.Size >= 24)
        {
            ulong buffer = pb.ReadU64BE();
            atom.Size -= 8;
            if ((uint)buffer == 0x66726D61 && (long)(buffer >> 32) <= atom.Size && buffer >> 32 >= 8)
            {   // frma
                pb.Skip(-8);
                atom.Size += 8;
            }
            else if (par.ExtraData.Length == 0)
            {
                var x = par.ExtraData = new byte[36];
                x[3] = 36;
                "alac"u8.CopyTo(x.AsSpan(4));
                BinaryPrimitives.WriteUInt64BigEndian(x.AsSpan(12), buffer);
                pb.ReadExact(x.AsSpan(20, 16));
                pb.Skip(atom.Size - 24);
                return;
            }
        }
        ReadDefault(pb, atom);
    }

    /// <summary>mov_read_glbl: the atom payload is the extradata.</summary>
    private void ReadGlbl(IOReader pb, MovAtom atom)
    {
        if (CurrentStream is not { } st) return;
        if (atom.Size is < 0 or > 1 << 30) throw SharpFFException.InvalidData("invalid extradata size");
        if (atom.Type == Bytes.Tag("vvcC"))
        {
            pb.Skip(4);
            atom.Size -= 4;
        }
        if (atom.Size >= 10)
        {   // files of legacy libavformat versions wrap a whole fiel atom inside of a glbl atom
            uint size = pb.ReadU32BE(), type = pb.ReadU32LE();
            if (pb.Eof) throw SharpFFException.InvalidData("truncated extradata");
            pb.Skip(-8);
            if (type == Bytes.Tag("fiel") && size == atom.Size)
            {
                ReadDefault(pb, atom);
                return;
            }
        }
        if (st.Par.ExtraData.Length > 1)
        {
            Log.Warn("ignoring multiple glbl");
            return;
        }
        st.Par.ExtraData = ReadSize(pb, atom.Size);
        if (atom.Type == Bytes.Tag("hvcC") && st.Par.CodecTag == Bytes.Tag("dvh1")) st.Par.CodecId = CodecId.Hevc;
    }

    private void ReadDvc1(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        if (atom.Size is >= 1 << 28 or < 7) throw SharpFFException.InvalidData("invalid dvc1 size");
        if ((pb.ReadByte() & 0xf0) != 0xc0) return;
        pb.Skip(6);
        st.Par.ExtraData = ReadSize(pb, atom.Size - 7);
    }

    private void ReadTref(IOReader pb, MovAtom atom, bool single)
    {
        if (LastStream is not { } st) return;
        if (single && atom.Size > 4) throw SharpFFException.NotSupported($"Only a single tref of type {FourCCString(atom.Type)} is supported");
        if (atom.Size < 4) throw SharpFFException.InvalidData("invalid tref size");
        AddRef(Track(st), atom.Type, pb.ReadU32BE());
    }

    private static void AddRef(MovTrack sc, uint name, uint id)
    {
        var tag = sc.FindRef(name);
        if (tag is null) sc.Tref.Add(tag = new TrackReference(name));
        if (!tag.Ids.Contains(id)) tag.Ids.Add(id);
    }

    private void ReadStrf(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st || atom.Size <= 40) return;
        if (atom.Size > 1 << 30) throw SharpFFException.InvalidData("invalid strf size");
        pb.Skip(40);
        st.Par.ExtraData = ReadSize(pb, atom.Size - 40);
    }

    /// <summary>ff_mpa_cicp_channel_layout_masks.</summary>
    internal static ReadOnlySpan<ulong> CicpLayouts =>
    [
        0, 0x4, 0x3, 0x7, 0x107, 0x607, 0x60F, 0x6CF, 0, 0x103, 0x603, 0x70F, 0x63F, 0x1F80003FFFF, 0x560F, 0x80001563F, 0x2D60F, 0x2FE0F, 0x2FE3F, 0x2D63F,
    ];

    private void ReadMhac(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { Par.CodecType: MediaType.Audio } st || pb.ReadByte() != 1) return;
        int level = pb.ReadByte();
        (st.Par.Profile, st.Par.Level) = ((level - 1) / 5, (level - 1) % 5 + 1);
        int layout = pb.ReadByte(), size = pb.ReadU16BE();
        if (size != 0) st.Par.ExtraData = RiffReader.ReadExtraData(pb, size);
        if (layout == 0 || layout >= CicpLayouts.Length) Log.Warn($"Unknown referenceChannelLayout value: {layout}");
        else st.Par.ChannelLayout = ChannelLayout.FromMask(CicpLayouts[layout]);
    }
}
