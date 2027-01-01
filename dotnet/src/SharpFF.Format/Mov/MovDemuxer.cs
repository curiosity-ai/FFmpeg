// Port of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

/// <summary>
/// QuickTime / ISO base media demuxer. Samples stay in a compact coded index; edit lists are mapped over it as ranges
/// (never by rewriting the index) and read through a cursor.
/// </summary>
internal sealed partial class MovDemuxer : Demuxer
{
    private const int MfraDts = 1, MfraPts = 2;
    private bool _isom, _foundMoov, _foundMdat, _moovRetry, _itunesMetadata, _foundHdlrMdta;
    private bool _ignoreEditList, _ignoreChapters, _bestFit, _exportXmp, _exportAll, _useTfdt = true, _seekIndividually = true, _interleavedRead = true;
    private int _timeScale, _trakIndex = -1, _depth, _useMfraFor = -1, _handbrakeVersion;
    private uint _maxSttsDelta = uint.MaxValue - 480000;
    private long _nextRootAtom, _continuedAt;
    private readonly int[] _movieMatrix = new int[9];
    private string?[] _metaKeys = [];
    private readonly List<uint> _chapterTracks = [];
    private readonly List<long> _bitRates = [];

    public override DemuxerFlags Flags => DemuxerFlags.NoByteSeek | DemuxerFlags.SeekToPts | DemuxerFlags.ShowIds;

    internal static int Probe(ReadOnlySpan<byte> buf)
    {
        long offset = 0;
        int score = 0, moov = -1;
        while (offset + 8 <= buf.Length)
        {
            var p = buf[(int)offset..];
            long size = BinaryPrimitives.ReadUInt32BigEndian(p);
            int min = 8;
            if (size == 1 && offset + 16 <= buf.Length)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(p[8..]);
                min = 16;
            }
            else if (size == 0) size = buf.Length - offset;
            if (size < min)
            {
                offset += 4;
                continue;
            }
            var tag = p.Slice(4, 4);
            if (tag.SequenceEqual("moov"u8)) moov = (int)offset + 4;
            if (tag.SequenceEqual("ftyp"u8) && p.Length >= 12 && (p.Slice(8, 4).SequenceEqual("jp2 "u8) || p.Slice(8, 4).SequenceEqual("jpx "u8) || p.Slice(8, 4).SequenceEqual("jxl "u8)))
                score = Math.Max(score, 5);
            else if (tag.SequenceEqual("moov"u8) || tag.SequenceEqual("mdat"u8) || tag.SequenceEqual("pnot"u8) || tag.SequenceEqual("udta"u8) || tag.SequenceEqual("ftyp"u8))
                score = 100;
            else if (tag.SequenceEqual("ediw"u8) || tag.SequenceEqual("wide"u8) || tag.SequenceEqual("free"u8) || tag.SequenceEqual("junk"u8) || tag.SequenceEqual("pict"u8))
                score = Math.Max(score, 95);
            else if (tag.SequenceEqual((ReadOnlySpan<byte>)[0x82, 0x82, 0x7f, 0x7d])) score = Math.Max(score, 45);
            else if (tag.SequenceEqual("skip"u8) || tag.SequenceEqual("uuid"u8) || tag.SequenceEqual("prfl"u8)) score = Math.Max(score, 50);
            if (size > long.MaxValue - offset) break;
            offset += size;
        }
        if (score > 50 && moov != -1)
            for (int i = moov; i < buf.Length - 16; i += 2)
                // a media handler for MPEG means a MOV-packed MPEG-PS
                if (buf.Slice(i, 4).SequenceEqual("hdlr"u8) && buf.Slice(i + 8, 8).SequenceEqual("mhlrMPEG"u8)) return 5;
        return score;
    }

    /// <summary>mov_default_parse_table; false for atoms whose content is skipped.</summary>
    private bool Parse(IOReader pb, MovAtom a)
    {
        switch (BinaryPrimitives.ReverseEndianness(a.Type))
        {
            case A.dinf or A.edts or A.mdia or A.minf or A.mvex or A.stbl or A.tref or A.udta or A.sinf or A.schi: ReadDefault(pb, a); break;
            case A.ACLR: ReadAclr(pb, a); break;
            case A.APRG or A.AALP: ReadAvid(pb, a); break;
            case A.ARES: ReadAres(pb, a); break;
            case A.avss: ReadExtraFor(pb, a, CodecId.Cavs); break;
            case A.mhaC: ReadMhac(pb, a); break;
            case A.av1C or A.glbl or A.avcC or A.hvcC or A.vvcC or A.evcC or A.lvcC or A.apvC: ReadGlbl(pb, a); break;
            case A.chpl: ReadChpl(pb, a); break;
            case A.co64 or A.stco: ReadStco(pb, a); break;
            case A.colr: ReadColr(pb, a); break;
            case A.gama: ReadGama(pb, a); break;
            case A.ctts: ReadCtts(pb); break;
            case A.DpxE: ReadExtraFor(pb, a, CodecId.R10k); break;
            case A.elst: ReadElst(pb, a); break;
            case A.enda: if ((pb.ReadU16BE() & 0xff) == 1) SetLittleEndian(); break;
            case A.fiel: ReadFiel(pb, a); break;
            case A.adrm: throw SharpFFException.NotSupported("Audible DRM");
            case A.ftyp: ReadFtyp(pb, a); break;
            case A.dref: ReadDref(pb, a); break;
            case A.hdlr: ReadHdlr(pb, a); break;
            case A.ilst: ReadIlst(pb, a); break;
            case A.jp2h: ReadExtraFor(pb, a, CodecId.Jpeg2000); break;
            case A.mdat: if (a.Size != 0) _foundMdat = true; break;
            case A.mdhd: ReadMdhd(pb); break;
            case A.vmhd: ReadVmhd(pb); break;
            case A.meta: ReadMeta(pb, a); break;
            case A.moof: ReadMoof(pb, a); break;
            case A.moov: ReadMoov(pb, a); break;
            case A.mvhd: ReadMvhd(pb); break;
            case A.SMI: ReadExtraFor(pb, a, CodecId.Svq3); break;
            case A.alac: ReadExtraFor(pb, a, CodecId.Alac); break;
            case A.pasp: ReadPasp(pb); break;
            case A.clap: ReadClap(pb); break;
            case A.cdsc or A.rndr or A.sbas: ReadTref(pb, a, true); break;
            case A.vdep: ReadTref(pb, a, false); break;
            case A.sidx: ReadSidx(pb, a); break;
            case A.uncC: ReadUncC(pb, a); break;
            case A.cmpd: ReadCmpd(pb, a); break;
            case A.pitm: ReadPitm(pb); break;
            case A.idat: (_idatOffset, _idatSize) = (pb.Position, a.Size); break;
            case A.iloc: ReadIloc(pb, a); break;
            case A.iinf: ReadIinf(pb, a); break;
            case A.iref: ReadIref(pb, a); break;
            case A.iprp: ReadIprp(pb, a); break;
            case A.ispe: ReadIspe(pb); break;
            case A.irot: ReadIrot(pb); break;
            case A.imir: ReadImir(pb); break;
            case A.auxC: ReadAuxC(pb, a); break;
            case A.frma: ReadFrma(pb); break;
            case A.senc: ReadSenc(pb); break;
            case A.saiz: ReadSaiz(pb); break;
            case A.saio: ReadSaio(pb); break;
            case A.pssh: ReadPssh(pb); break;
            case A.schm: ReadSchm(pb, a); break;
            case A.tenc: ReadTenc(pb, a); break;
            case A.stps: ReadStps(pb); break;
            case A.strf: ReadStrf(pb, a); break;
            case A.stsc: ReadStsc(pb, a); break;
            case A.stsd: ReadStsd(pb, a); break;
            case A.stss: ReadStss(pb); break;
            case A.stsz or A.stz2: ReadStsz(pb, a); break;
            case A.stts: ReadStts(pb); break;
            case A.sdtp: ReadSdtp(pb, a); break;
            case A.tkhd: ReadTkhd(pb); break;
            case A.tfdt: ReadTfdt(pb); break;
            case A.tfhd: ReadTfhd(pb); break;
            case A.trak: ReadTrak(pb, a); break;
            case A.traf: ReadTraf(pb, a); break;
            case A.tmcd: ReadTmcdRef(pb, a); break;
            case A.chap: ReadChap(pb, a); break;
            case A.trex: ReadTrex(pb); break;
            case A.trun: ReadTrun(pb, a); break;
            case A.wave: ReadWave(pb, a); break;
            case A.esds: if (LastStream is { } es) Isom.ReadEsds(es, pb); break;
            case A.dac3: ReadDac3(pb); break;
            case A.dec3: ReadDec3(pb, a); break;
            case A.ddts: ReadDdts(pb); break;
            case A.wide: ReadWide(pb, a); break;
            case A.wfex: ReadWfex(pb, a); break;
            case A.ms2: ReadAdpcmWfex(pb, a); break;
            case A.cmov: ReadCmov(pb, a); break;
            case A.chan: ReadChan(pb, a); break;
            case A.chnl: ReadChnl(pb, a); break;
            case A.dvc1: ReadDvc1(pb, a); break;
            case A.sgpd: ReadSgpd(pb, a); break;
            case A.sbgp: ReadSbgp(pb); break;
            case A.uuid: ReadUuid(pb, a); break;
            case A.Cin: ReadTargaY216(pb, a); break;
            case A.free: ReadFree(pb, a); break;
            case A.custom: ReadCustom(pb, a); break;
            case A.dfLa: ReadDfla(pb, a); break;
            case A.st3d: ReadSt3d(pb, a); break;
            case A.sv3d: ReadSv3d(pb, a); break;
            case A.vexu: ReadVexu(pb, a); break;
            case A.hfov: ReadHfov(pb, a); break;
            case A.dOps: ReadDops(pb, a); break;
            case A.dmlp: ReadDmlp(pb, a); break;
            case A.SmDm: ReadSmdm(pb, a); break;
            case A.CoLL: ReadColl(pb, a); break;
            case A.vpcC: ReadVpcc(pb, a); break;
            case A.mdcv: ReadMdcv(pb, a); break;
            case A.clli: ReadClli(pb, a); break;
            case A.dvcC or A.dvvC or A.dvwC: ReadDvcc(pb, a); break;
            case A.hvcE: ReadHvce(pb, a); break;
            case A.kind: ReadKind(pb, a); break;
            case A.SA3D: ReadSa3d(pb, a); break;
            case A.pcmC: ReadPcmc(pb, a); break;
            case A.amve: ReadAmve(pb, a); break;
            case A.lhvC: ReadLhvc(pb, a); break;
            case A.iacb: ReadIacb(pb, a); break;
            case A.srat: ReadSrat(pb, a); break;
            default: return false;
        }
        return true;
    }

    private void ReadSrat(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { Par.CodecType: MediaType.Audio } st || atom.Size < 8 || !_isom) return;
        pb.ReadU32BE();
        int rate = (int)pb.ReadU32BE();
        if (rate > 0) st.Par.SampleRate = rate;
    }

    private static readonly uint s_root = Bytes.Tag("root"), s_moov = Bytes.Tag("moov"), s_udta = Bytes.Tag("udta"), s_ilst = Bytes.Tag("ilst"),
        s_trak = Bytes.Tag("trak"), s_mdat = Bytes.Tag("mdat"), s_free = Bytes.Tag("free"), s_hoov = Bytes.Tag("hoov"), s_moof = Bytes.Tag("moof"),
        s_meta = Bytes.Tag("meta"), s_keys = Bytes.Tag("keys"), s_tmcd = Bytes.Tag("tmcd");

    /// <summary>mov_read_default: iterate over the child atoms.</summary>
    private void ReadDefault(IOReader pb, MovAtom atom)
    {
        if (_depth > 10) throw SharpFFException.InvalidData("Atoms too deeply nested");
        _depth++;
        try { ReadChildren(pb, atom); }
        finally { _depth--; }
    }

    private void ReadChildren(IOReader pb, MovAtom atom)
    {
        long total = 0;
        if (atom.Size < 0) atom.Size = long.MaxValue;
        while (total <= atom.Size - 8)
        {
            int header = 8;
            var a = new MovAtom { Size = pb.ReadU32BE(), Type = pb.ReadU32LE() };
            if (pb.Eof) break;
            if ((a.Type == s_free && _moovRetry || a.Type == s_hoov) && a.Size >= 8)
            {
                pb.Skip(4);
                uint type = pb.ReadU32LE();
                if (pb.Eof) break;
                pb.Skip(-8);
                if (type == Bytes.Tag("mvhd") || type == Bytes.Tag("cmov"))
                {
                    Log.Error("Detected moov in a free or hoov atom.");
                    a.Type = s_moov;
                }
            }
            if (atom.Type != s_root && atom.Type != s_moov && (a.Type == s_trak || a.Type == s_mdat))
            {
                Log.Error("Broken file, trak/mdat not at top-level");
                pb.Skip(-8);
                return;
            }
            total += 8;
            if (a.Size == 1 && total + 8 <= atom.Size)
            {
                a.Size = (long)pb.ReadU64BE() - 8;
                total += 8;
                header += 8;
            }
            if (a.Size == 0) a.Size = atom.Size - total + 8;
            if (a.Size < 0 || (a.Size -= 8) < 0) break;
            a.Size = Math.Min(a.Size, atom.Size - total);

            long start = pb.Position;
            if (a.Type == s_moof) _moofOffset = start - header;
            bool parsed = Parse(pb, a);
            if (!parsed && (atom.Type == s_udta || atom.Type == s_ilst))
            {   // container is user data
                ReadUdtaString(pb, a);
                parsed = true;
            }
            if (!parsed && _foundHdlrMdta && atom.Type == s_meta && a.Type == s_keys && _metaKeys.Length == 0)
            {
                ReadKeys(pb, a);
                parsed = true;
            }
            if (!parsed) pb.Skip(a.Size);
            else
            {
                bool oneByOne = !pb.CanSeek || _fragsComplete || (FormatFlags & FormatFlags.IgnoreIndex) != 0;
                if (atom.Type == s_root && _foundMoov && _foundMdat && a.Size <= long.MaxValue - start
                    && (oneByOne || start + a.Size == pb.Length))
                {
                    if (oneByOne) _nextRootAtom = start + a.Size;
                    return;
                }
                long left = a.Size - pb.Position + start;
                if (left < 0) Log.Warn($"overread end of atom '{FourCCString(a.Type)}' by {-left} bytes");
                if (left != 0 && left <= long.MaxValue - pb.Position) pb.Skip(left); // avio_skip refuses to go further, which C ignores
            }
            total += a.Size;
        }
        if (total < atom.Size && atom.Size < 0x7ffff) pb.Skip(atom.Size - total);
    }

    private bool Option(string name, bool def) => Options.GetInt(name, def ? 1 : 0) != 0;

    public override void ReadHeader()
    {
        _ignoreEditList = Option("ignore_editlist", false);
        _bestFit = Option("best_fit_ts", false);
        _exportXmp = Option("export_xmp", false);
        _exportAll = Option("export_all", false);
        _ignoreChapters = Option("ignore_chapters", false);
        InitEncryption();
        _useTfdt = Option("use_tfdt", true);
        _seekIndividually = Option("seek_streams_individually", true);
        _interleavedRead = Option("interleaved_read", true);
        if (Options.TryGetValue("use_mfra_for", out var mf)) _useMfraFor = mf switch { "auto" => -1, "dts" => MfraDts, "pts" => MfraPts, _ => int.Parse(mf, CultureInfo.InvariantCulture) };
        _maxSttsDelta = (uint)Options.GetLong("max_stts_delta", _maxSttsDelta);
        _movieMatrix[0] = _movieMatrix[4] = 1 << 16; // replaced by the mvhd matrix, which precedes the tracks
        _movieMatrix[8] = 1 << 30;

        var pb = IO;
        pb.Keep(1 << 16); // C can go back in a file that fits into its buffer, also when the input cannot seek
        var root = new MovAtom(s_root, pb.CanSeek ? pb.Length : long.MaxValue);
        ReadDefault(pb, root);
        if (pb.CanSeek && !_foundMoov && !(_foundIloc && _foundIinf))
        {
            _moovRetry = true;
            pb.Seek(0);
            ReadDefault(pb, root);
        }
        if (!_foundMoov && !_foundIloc && !_foundIinf) throw SharpFFException.InvalidData("moov atom not found");
        if (_foundIloc && _foundIinf) ParseHeifItems();
        _foundIloc = _foundIinf = true;

        foreach (var st in Streams) UpdateEditTimeline(st, Track(st));
        if (pb.CanSeek)
        {
            if (_chapterTracks.Count > 0 && !_ignoreChapters) ReadChapters();
            foreach (var st in Streams)
                if (st.Par.CodecTag == s_tmcd) ReadTimecodeTrack(st);
                else if (st.Par.CodecTag == Bytes.Tag("rtmd")) ReadRtmdTrack(st);
        }
        DataIsBehind = Streams.Exists(s => s.PacketIndex.Count > 0 && !pb.CanReach(s.PacketIndex[0].Pos));
        AddReferenceGroups(Bytes.Tag("cdsc"), Bytes.Tag("rndr"));
        ExportTimecodes();
        AddLcevcGroups();
        AddDolbyVisionGroups();

        foreach (var st in Streams)
        {
            var sc = Track(st);
            var par = st.Par;
            FixTimeScale(sc);
            if (sc.Stsd is { Length: > 0 } && sc.Iamf is null)
            {   // the decoder starts with the extradata of the first sample
                var desc = (st.PacketIndex.Count > 0 ? SampleDesc(sc, sc.Current.Index) : null) ?? sc.Stsd[0];
                sc.LastStsd = desc;
                if (sc.StsdCount > 1 && desc.SampleRate > 0)
                {
                    par.SampleRate = desc.SampleRate;
                    if (desc.FrameSize > 0) par.FrameSize = desc.FrameSize;
                }
                if (desc != sc.Stsd[0])
                {
                    par.ExtraData = desc.ExtraData;
                    if (par.CodecId == CodecId.Alac) FinalizeAlac(par);
                }
            }
            if (par.CodecType == MediaType.Audio && par.CodecId == CodecId.Aac && (sc.RangeCount == 0 || sc.TailRange <= 1)) st.State.SkipSamples = par.InitialPadding;
            if (par.CodecType == MediaType.Video && sc.FramesForFps > 0 && sc.DurationForFps > 0)
                st.AvgFrameRate = Rational.Reduce(sc.TimeScale * (long)sc.FramesForFps, sc.DurationForFps);
            if (par.CodecType == MediaType.Subtitle)
            {
                if (par.Width <= 0 || par.Height <= 0) (par.Width, par.Height) = (sc.Width, sc.Height);
                if (par.CodecId == CodecId.Dvd_subtitle && par.ExtraData.Length == 64) par.ExtraData = DvdPalette(par.ExtraData);
            }
            if (_handbrakeVersion is > 0 and <= 10002 && par.CodecId == CodecId.Mp3) st.NeedParsing = ParseMode.Full;
        }
        if (_trex.Count > 0 || _useMfraFor > 0)
            foreach (var st in Streams)
            {
                var sc = Track(st);
                if (sc.DurationForFps <= 0) continue;
                st.Par.BitRate = MathUtil.Rescale(sc.DataSize, sc.TimeScale * 8L, sc.DurationForFps);
                if (st.Par.BitRate == long.MinValue) st.Par.BitRate = 0;
            }
        for (int i = 0; i < _bitRates.Count && i < Streams.Count; i++) if (_bitRates[i] != 0) Streams[i].Par.BitRate = _bitRates[i];

        foreach (var st in Streams) st.State.Info ??= new();
        RfpsCalculate();
        foreach (var st in Streams)
        {
            if (st.Par.CodecType != MediaType.Video) continue;
            var sc = Track(st);
            if (sc.DisplayMatrix is { } m)
            {
                var d = new byte[36];
                for (int i = 0; i < 9; i++) BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(i * 4), m[i]);
                SetCoded(st.Par, PacketSideDataType.Displaymatrix, d);
            }
            if (sc.Stereo3D is { } s3) SetCoded(st.Par, PacketSideDataType.Stereo3d, s3);
            if (sc.Spherical is { } sp) SetCoded(st.Par, PacketSideDataType.Spherical, sp);
            if (sc.Mastering is { } md) SetCoded(st.Par, PacketSideDataType.MasteringDisplayMetadata, md);
            if (sc.ContentLight is { } cl) SetCoded(st.Par, PacketSideDataType.ContentLightLevel, cl);
            if (sc.Ambient is { } am) SetCoded(st.Par, PacketSideDataType.AmbientViewingEnvironment, am);
        }
        FixStreamIds();
        foreach (var f in _frags) if (f.MoofOffset <= _moofOffset) f.HeadersRead = true;
    }

    /// <summary>ff_dvdclut_yuv_to_rgb and ff_dvdclut_palette_extradata_cat.</summary>
    private static byte[] DvdPalette(ReadOnlySpan<byte> x)
    {
        var sb = new StringBuilder("palette: ");
        for (int i = 0; i < 16; i++)
        {
            int y = x[i * 4 + 1], cr = x[i * 4 + 2] - 128, cb = x[i * 4 + 3] - 128;
            // YUV_TO_RGB1_CCIR and YUV_TO_RGB2_CCIR
            static int Fix(double v) => (int)(v * 1024 + 0.5);
            int ra = Fix(1.40200 * 255.0 / 224.0) * cr + 512, ga = -Fix(0.34414 * 255.0 / 224.0) * cb - Fix(0.71414 * 255.0 / 224.0) * cr + 512, ba = Fix(1.77200 * 255.0 / 224.0) * cb + 512;
            int l = (y - 16) * Fix(255.0 / 219.0);
            int r = Math.Clamp((l + ra - 1024) >> 10, 0, 255), g = Math.Clamp((l + ga - 1024) >> 10, 0, 255), b = Math.Clamp((l + ba - 1024) >> 10, 0, 255);
            sb.Append(CultureInfo.InvariantCulture, $"{r << 16 | g << 8 | b:x6}").Append(i != 15 ? ", " : "\n");
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private void ReadChapters()
    {
        foreach (uint id in _chapterTracks)
        {
            if (FindTrack(id) is not { } st)
            {
                Log.Error("Referenced QT chapter track not found");
                continue;
            }
            var sc = Track(st);
            var index = st.PacketIndex;
            long pos = IO.Position;
            if (st.Par.CodecType == MediaType.Video)
            {
                int first = FirstSample(sc);
                st.Disposition |= Disposition.AttachedPic | Disposition.TimedThumbnails;
                if (st.AttachedPic is null && first < index.Count)
                {
                    IO.Seek(index[first].Pos);
                    var pic = new Packet();
                    if (IO.ReadPacket(pic, index[first].Size))
                    {
                        pic.StreamIndex = st.Index;
                        pic.Flags |= PacketFlags.Key;
                        st.AttachedPic = pic;
                    }
                }
            }
            else
            {
                st.Par.CodecType = MediaType.Data;
                st.Par.CodecId = CodecId.Bin_data;
                st.Discard = true;
                for (int chapter = 0; sc.Current.Index < index.Count; chapter++, NextSample(sc))
                {   // the chapters of each edit, at their presentation time
                    int edit = CurrentEdit(sc), i = sc.Current.Index;
                    var s = index[i];
                    long start = s.Timestamp, end = i + 1 < index.Count ? index[i + 1].Timestamp : st.Duration;
                    if (edit >= 0)
                    {
                        ref var e = ref sc.Ranges[edit];
                        long offset = SatSub(e.PresentationStart, e.MediaStart);
                        if (i + 1 >= index.Count || end > e.MediaEnd) end = e.MediaEnd;
                        if (end <= e.MediaStart || start >= e.MediaEnd) continue;
                        start = SatAdd(Math.Max(start, e.MediaStart), offset);
                        end = SatAdd(end, offset);
                    }
                    else if (end < start) end = FFConst.NoPts;
                    if (IO.CanSeek && s.Pos > IO.Length) break;
                    IO.Seek(s.Pos);
                    int len = IO.ReadU16BE();
                    if (len > s.Size - 2) continue;
                    NewChapter(chapter, st.TimeBase, start, end, ChapterTitle(ReadUpTo(IO, len)));
                }
            }
            RewindSamples(sc);
            IO.Seek(pos);
        }
    }

    private static string ChapterTitle(ReadOnlySpan<byte> d)
    {
        if (d.Length < 2) return RiffReader.CString(d);
        int bom = d[0] << 8 | d[1];
        if (bom is not (0xfeff or 0xfffe)) return RiffReader.CString(d);
        string s = (bom == 0xfeff ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(d[2..]);
        int z = s.IndexOf('\0');
        return z < 0 ? s : s[..z];
    }

    private void ReadRtmdTrack(MediaStream st)
    {
        int first = FirstSample(Track(st));
        if (first >= st.PacketIndex.Count) return;
        long pos = IO.Position;
        IO.Seek(st.PacketIndex[first].Pos + 13);
        int hh = IO.ReadByte(), mm = IO.ReadByte(), ss = IO.ReadByte(), drop = IO.ReadByte(), ff = IO.ReadByte();
        Meta.Set(st.Metadata, "timecode", $"{hh:00}:{mm:00}:{ss:00}{(drop != 0 ? ';' : ':')}{ff:00}");
        IO.Seek(pos);
    }

    private void ReadTimecodeTrack(MediaStream st)
    {
        var sc = Track(st);
        var rate = st.AvgFrameRate;
        int first = FirstSample(sc), frames = sc.TmcdFrames;
        if (first >= st.PacketIndex.Count || rate.Num == 0 || rate.Den == 0 || frames == 0) return;
        long pos = IO.Position;
        IO.Seek(st.PacketIndex[first].Pos);
        long value = IO.ReadU32BE();
        IO.Seek(pos);
        // 60 fps content has 30 frames but a rate of 60: multiply the frame number with the quotient
        int rounded = (int)((rate.Num + rate.Den / 2L) / rate.Den);
        if (frames == rate.Num / rate.Den) frames = rounded;
        value = MathUtil.Rescale(value, rounded, frames);
        if (Timecode(rate, (int)value, (sc.TmcdFlags & 1) != 0, (sc.TmcdFlags & 2) != 0, (sc.TmcdFlags & 4) != 0) is { } s) Meta.Set(st.Metadata, "timecode", s);
    }

    /// <summary>av_timecode_init and av_timecode_make_string with a frame number.</summary>
    internal static string? Timecode(Rational rate, long frame, bool drop, bool max24, bool allowNegative)
    {
        if (rate.Num <= 0 || rate.Den <= 0) return null;
        long fpsL = (rate.Num + rate.Den / 2L) / rate.Den;
        if (fpsL is 0 or > int.MaxValue) return null;
        int fps = (int)fpsL;
        if (drop && fps % 30 != 0) return null;
        if (drop)
        {
            int n = (int)frame, dropped = fps / 30 * 2, per10 = fps / 30 * 17982, d = n / per10, m = n % per10;
            frame = unchecked((int)(n + 9U * (uint)dropped * (uint)d + (uint)(dropped * ((m - dropped) / (per10 / 10)))));
        }
        bool neg = false;
        if (frame < 0)
        {
            frame = -frame;
            neg = allowNegative;
        }
        long ff = frame % fps, ss = frame / fps % 60, mm = frame / (fps * 60L) % 60, hh = frame / (fps * 3600L);
        if (max24) hh %= 24;
        string w = fps > 10000 ? "00000" : fps > 1000 ? "0000" : fps > 100 ? "000" : fps > 10 ? "00" : "0";
        return $"{(neg ? "-" : "")}{hh:00}:{mm:00}:{ss:00}{(drop ? ';' : ':')}{ff.ToString(w, CultureInfo.InvariantCulture)}";
    }

    /// <summary>mov_parse_tmcd_streams and export_orphan_timecode.</summary>
    private void ExportTimecodes()
    {
        foreach (var st in Streams)
        {
            if (st.Par.CodecTag != s_tmcd) continue;
            var tc = Meta.Get(st.Metadata, "timecode");
            var group = new StreamGroup(StreamGroupType.TrackReference, st.Id);
            foreach (var other in Streams)
            {
                if (Track(other).FindRef(s_tmcd) is not { } r || !r.Ids.Contains((uint)st.Id)) continue;
                if (group.StreamIndexes.Contains(other.Index)) continue;
                group.StreamIndexes.Add(other.Index);
                if (tc is not null) Meta.Set(other.Metadata, "timecode", tc, overwrite: false);
            }
            if (group.StreamIndexes.Count == 0) continue;
            group.StreamIndexes.Add(st.Index);
            StreamGroups.Add(group);
        }
        foreach (var st in Streams)
        {
            if (st.Par.CodecTag != s_tmcd || Streams.Exists(s => Track(s).FindRef(s_tmcd) is { } r && r.Ids.Contains((uint)st.Id))) continue;
            if (Meta.Get(st.Metadata, "timecode") is not { } tc) continue;
            Meta.Set(Metadata, "timecode", tc);
            break;
        }
    }

    /// <summary>mov_find_reference_track.</summary>
    private MediaStream? ReferencedStream(MediaStream st, TrackReference tag, int first = 0)
    {
        for (int i = first; i < Streams.Count; i++) if (i != st.Index && tag.Ids.Contains((uint)Streams[i].Id)) return Streams[i];
        return null;
    }

    /// <summary>mov_parse_cdsc_and_rndr_streams.</summary>
    private void AddReferenceGroups(params ReadOnlySpan<uint> tags)
    {
        if (Streams.Count <= 1) return;
        foreach (var st in Streams)
            foreach (uint name in tags)
            {
                if (Track(st).FindRef(name) is not { } tag) continue;
                if (ReferencedStream(st, tag) is not { } target)
                {
                    Log.Warn("Failed to find referenced stream");
                    continue;
                }
                StreamGroups.Add(new StreamGroup(StreamGroupType.TrackReference, target.Id) { StreamIndexes = { target.Index, st.Index } });
            }
    }

    private void NoBaseStream(string kind)
    {
        string text = $"Failed to find base {kind} stream";
        if (Explode) throw SharpFFException.InvalidData(text);
        Log.Warn(text);
    }

    /// <summary>mov_parse_lcevc_streams.</summary>
    private void AddLcevcGroups()
    {
        if (Streams.Count <= 1) return;
        foreach (var st in Streams)
        {
            if (st.Par.CodecId != CodecId.Lcevc || Track(st).FindRef(Bytes.Tag("sbas")) is not { } tag) continue;
            var group = new StreamGroup(StreamGroupType.Lcevc, st.Id) { Width = st.Par.Width, Height = st.Par.Height };
            for (int next = 0; ReferencedStream(st, tag, next) is { } b; next = b.Index + 1) group.StreamIndexes.Add(b.Index);
            if (group.StreamIndexes.Count == 0)
            {
                NoBaseStream("stream for LCEVC");
                continue;
            }
            group.EnhancementIndex = group.StreamIndexes.Count;
            group.StreamIndexes.Add(st.Index);
            StreamGroups.Add(group);
        }
    }

    /// <summary>mov_parse_dovi_streams: profile 7 with the enhancement layer in its own track.</summary>
    private void AddDolbyVisionGroups()
    {
        if (Streams.Count <= 1) return;
        foreach (var st in Streams)
        {
            if (st.Par.CodecId != CodecId.Hevc || Track(st).FindRef(Bytes.Tag("vdep")) is not { } tag) continue;
            if (st.Par.CodecTag != Bytes.Tag("dvhe") && st.Par.CodecTag != Bytes.Tag("dvh1")) continue;
            if (st.Par.SideData.Find(static s => s.Type == PacketSideDataType.DoviConf) is not { Data: [_, _, 7, _, not 0, not 0, 0, ..] }) continue;
            if (ReferencedStream(st, tag) is not { } b)
            {
                NoBaseStream("layer for Dolby Vision EL");
                continue;
            }
            StreamGroups.Add(new StreamGroup(StreamGroupType.DolbyVision, st.Id) { StreamIndexes = { b.Index, st.Index }, EnhancementIndex = 1, Width = b.Par.Width, Height = b.Par.Height });
        }
    }
}
