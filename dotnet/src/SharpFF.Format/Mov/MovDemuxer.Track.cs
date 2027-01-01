// Port of the movie and track header atoms of libavformat/mov.c (LGPL-2.1-or-later).
using System.Globalization;
using System.IO.Compression;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private void ReadFtyp(IOReader pb, MovAtom atom)
    {
        var type = ReadSize(pb, 4);
        if (Streams.Count > 0) return; // duplicate
        string brand = RiffReader.CString(type);
        if (brand != "qt  ") _isom = true;
        Meta.Set(Metadata, "major_brand", brand);
        Meta.Set(Metadata, "minor_version", pb.ReadU32BE().ToString(CultureInfo.InvariantCulture));
        long n = atom.Size - 8;
        if (n < 0 || n >= int.MaxValue) throw SharpFFException.InvalidData("invalid ftyp size");
        Meta.Set(Metadata, "compatible_brands", RiffReader.CString(ReadSize(pb, n)));
    }

    private void ReadMoov(IOReader pb, MovAtom atom)
    {
        if (_foundMoov)
        {
            Log.Warn("Found duplicated MOOV Atom. Skipped it");
            pb.Skip(atom.Size);
            return;
        }
        if (_bestFit && HasMvex(pb, atom.Size))
        {
            Log.Verbose("Could not rule out fragments, disabling best_fit_ts.");
            _bestFit = false;
        }
        ReadDefault(pb, atom);
        _foundMoov = true;
    }

    private void ReadCmov(IOReader pb, MovAtom atom)
    {
        pb.ReadU32BE();
        if (pb.ReadU32LE() != Bytes.Tag("dcom")) throw SharpFFException.InvalidData("invalid cmov");
        if (pb.ReadU32LE() != Bytes.Tag("zlib")) throw SharpFFException.InvalidData("unknown compression for cmov atom !");
        pb.ReadU32BE();
        if (pb.ReadU32LE() != Bytes.Tag("cmvd")) throw SharpFFException.InvalidData("invalid cmov");
        long len = pb.ReadU32BE();
        if (len > int.MaxValue - 64) throw SharpFFException.InvalidData("invalid cmov size");
        var src = ReadSize(pb, atom.Size - 24);
        var ms = new MemoryStream();
        try
        {
            using var z = new ZLibStream(new MemoryStream(src), CompressionMode.Decompress);
            Span<byte> tmp = stackalloc byte[4096];
            for (int n; (n = z.Read(tmp)) > 0;)
            {
                if (ms.Length + n > len) throw SharpFFException.InvalidData("cmov larger than announced");
                ms.Write(tmp[..n]);
            }
        }
        catch (InvalidDataException e) { throw SharpFFException.InvalidData("invalid compressed moov: " + e.Message); }
        len = ms.Length;
        ms.Position = 0;
        using var sub = new IOReader(ms);
        ReadDefault(sub, new MovAtom(Bytes.Tag("moov"), len));
    }

    private void ReadMvhd(IOReader pb)
    {
        int version = pb.ReadByte();
        pb.ReadU24BE();
        ReadCreationTime(pb, Metadata, version);
        _timeScale = (int)pb.ReadU32BE();
        if (_timeScale <= 0)
        {
            Log.Error($"Invalid mvhd time scale {_timeScale}, defaulting to 1");
            _timeScale = 1;
        }
        _ = version == 1 ? (long)pb.ReadU64BE() : pb.ReadU32BE();
        pb.ReadU32BE();
        pb.ReadU16BE();
        pb.Skip(10);
        for (int i = 0; i < 9; i++) _movieMatrix[i] = (int)pb.ReadU32BE();
        pb.Skip(28);
    }

    private void ReadMdhd(IOReader pb)
    {
        if (LastStream is not { } st) return;
        var sc = Track(st);
        if (sc.TimeScale != 0) throw SharpFFException.InvalidData("Multiple mdhd?");
        int version = pb.ReadByte();
        if (version > 1) throw SharpFFException.NotSupported($"mdhd version {version}");
        pb.ReadU24BE();
        ReadCreationTime(pb, st.Metadata, version);
        sc.TimeScale = (int)pb.ReadU32BE();
        if (sc.TimeScale <= 0)
        {
            Log.Error($"Invalid mdhd time scale {sc.TimeScale}, defaulting to 1");
            sc.TimeScale = 1;
        }
        long d = version == 1 ? (long)pb.ReadU64BE() : pb.ReadU32BE();
        st.Duration = d == (version == 1 ? -1 : uint.MaxValue) ? 0 : d;
        if (Isom.Language(pb.ReadU16BE()) is { Length: > 0 } lang) Meta.Set(st.Metadata, "language", lang);
        pb.ReadU16BE();
    }

    private void ReadVmhd(IOReader pb)
    {
        pb.ReadU32BE();
        int mode = pb.ReadU16BE();
        if (LastStream is not { Par.CodecType: MediaType.Video } st) return;
        st.Par.AlphaMode = mode switch { 0x100 => 2, 0x102 => 1, _ => 0 };
        if (mode is not (0 or 0x40 or 0x100 or 0x102)) Log.Warn($"Unhandled graphics mode: 0x{mode:x}");
    }

    private void ReadTkhd(IOReader pb)
    {
        if (LastStream is not { } st) return;
        var sc = Track(st);
        // each trak has exactly one tkhd
        if (st.Id != -1) throw SharpFFException.InvalidData("duplicate tkhd");
        int version = pb.ReadByte();
        if ((pb.ReadU24BE() & 1) != 0) st.Disposition |= Disposition.Default;
        pb.Skip(version == 1 ? 16 : 8);
        sc.Id = st.Id = (int)pb.ReadU32BE();
        pb.ReadU32BE();
        pb.Skip(version == 1 ? 8 : 4); // duration in the movie timebase
        pb.Skip(16);
        Span<int> m = stackalloc int[9], res = stackalloc int[9];
        res.Clear();
        for (int i = 0; i < 9; i++) m[i] = (int)pb.ReadU32BE();
        int width = (int)pb.ReadU32BE(), height = (int)pb.ReadU32BE();
        sc.Width = width >> 16;
        sc.Height = height >> 16;
        // apply the moov display matrix after the tkhd one; fixed point 16.16, and 2.30 for the last column
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                for (int e = 0; e < 3; e++)
                    res[i * 3 + j] = unchecked(res[i * 3 + j] + (int)((long)m[i * 3 + e] * _movieMatrix[e * 3 + j] >> (e == 2 ? 30 : 16)));
        if (!res.SequenceEqual([1 << 16, 0, 0, 0, 1 << 16, 0, 0, 0, 1 << 30])) sc.DisplayMatrix = res.ToArray();
        if (width == 0 || height == 0 || sc.DisplayMatrix is not { } dm) return;
        double dx = double.Hypot(dm[0], dm[3]), dy = double.Hypot(dm[1], dm[4]);
        if (dx > 1 && dy > 1 && dx < 1 << 24 && dy < 1 << 24 && Math.Abs(dx / dy - 1.0) > 0.01)
            st.SampleAspectRatio = Rational.FromDouble(dx / dy, int.MaxValue);
    }

    private void ReadIlst(IOReader pb, MovAtom atom)
    {
        _itunesMetadata = true;
        ReadDefault(pb, atom);
        _itunesMetadata = false;
    }

    private void ReadKeys(IOReader pb, MovAtom atom)
    {
        if (atom.Size < 8) return;
        pb.Skip(4);
        uint count = pb.ReadU32BE();
        atom.Size -= 8;
        if (count > atom.Size / 8) throw SharpFFException.InvalidData($"The 'keys' atom with the invalid key count: {count}");
        var keys = new List<string?> { null };
        for (uint i = 1; i <= count; i++)
        {
            uint size = pb.ReadU32BE(), type = pb.ReadU32LE();
            if (size < 8 || size > atom.Size)
            {
                _metaKeys = [.. keys, null];
                throw SharpFFException.InvalidData($"The key# {i} in meta has invalid size:{size}");
            }
            atom.Size -= size;
            size -= 8;
            if (type == Bytes.Tag("mdta")) keys.Add(RiffReader.CString(ReadSize(pb, size)));
            else
            {
                pb.Skip(size);
                keys.Add(null);
            }
        }
        _metaKeys = [.. keys];
    }

    private void ReadMeta(IOReader pb, MovAtom atom)
    {
        var (keys, mdta) = (_metaKeys, _foundHdlrMdta);
        (_metaKeys, _foundHdlrMdta) = ([], false);
        try
        {
            while (atom.Size > 8)
            {
                if (pb.Eof) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
                uint tag = pb.ReadU32LE();
                atom.Size -= 4;
                if (tag != Bytes.Tag("hdlr")) continue;
                pb.Skip(-8);
                atom.Size += 8;
                ReadDefault(pb, atom);
                break;
            }
        }
        finally { (_metaKeys, _foundHdlrMdta) = (keys, mdta); }
    }

    /// <summary>ff_itunes_parse_smpb.</summary>
    private static bool ParseSmpb(string s, out long priming, out long remainder, out long samples)
    {
        Span<ulong> v = stackalloc ulong[4];
        (priming, remainder, samples) = (0, 0, 0);
        int p = 0;
        for (int i = 0; i < 4; i++)
        {
            while (p < s.Length && (s[p] == ' ' || s[p] is >= '\t' and <= '\r')) p++;
            int start = p;
            if (p + 1 < s.Length && s[p] == '0' && s[p + 1] is 'x' or 'X') return false;
            while (p < s.Length && p - start < 16 && char.IsAsciiHexDigit(s[p])) p++;
            if (p == start || p < s.Length && char.IsAsciiHexDigit(s[p])) return false;
            v[i] = ulong.Parse(s.AsSpan(start, p - start), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (i > 0 && v[i] > 1UL << 40) return false;
        }
        (priming, remainder, samples) = ((long)v[1], (long)v[2], (long)v[3]);
        return true;
    }

    /// <summary>mov_read_custom: a '----' iTunes atom.</summary>
    private void ReadCustom(IOReader pb, MovAtom atom)
    {
        long end = SatAdd(pb.Position, atom.Size);
        if (LastStream is not { } st) return;
        string? key = null, val = null, mean = null;
        for (int i = 0; i < 3; i++)
        {
            if (end - pb.Position <= 12) break;
            uint len = pb.ReadU32BE(), tag = pb.ReadU32LE();
            pb.Skip(4);
            if (len < 12 || len - 12 > end - pb.Position) break;
            len -= 12;
            if (tag == Bytes.Tag("mean") && mean is null) mean = RiffReader.CString(ReadSize(pb, len));
            else if (tag == Bytes.Tag("name") && key is null) key = RiffReader.CString(ReadSize(pb, len));
            else if (tag == Bytes.Tag("data") && len > 4)
            {
                pb.Skip(4);
                if (val is not null) break;
                val = RiffReader.CString(ReadSize(pb, len - 4));
            }
            else break;
        }
        if (mean is not null && key is not null && val is not null)
        {
            if (key == "iTunSMPB" && ParseSmpb(val, out long priming, out long remainder, out long samples) && st.Par.SampleRate > 0)
            {
                var tb = new Rational(1, st.Par.SampleRate);
                var stored = Track(st).StoredTimeScale is > 0 and var t ? new Rational(1, t) : st.TimeBase; // the counts are in the clock of the file
                if (priming is > 0 and < 16384) st.Par.InitialPadding = (int)MathUtil.RescaleQ(priming, stored, tb);
                if (remainder > 0)
                {
                    long duration = MathUtil.RescaleQ(st.Duration, st.TimeBase, tb);
                    remainder = MathUtil.RescaleQ(remainder, stored, tb);
                    samples = MathUtil.RescaleQ(samples, stored, tb);
                    if (duration > remainder && duration > samples)
                    {
                        st.State.FirstDiscardSample = duration - remainder;
                        st.State.LastDiscardSample = duration;
                    }
                }
            }
            if (mean == "com.apple.iTunes" && key == "DISCSUBTITLE") Meta.Set(Metadata, "disc_subtitle", val);
            else if (key != "cdec") Meta.Set(Metadata, key, val);
        }
        else Log.Verbose($"Unhandled or malformed custom metadata of size {atom.Size}");
        pb.Seek(end);
    }

    private void FixTimeScale(MovTrack sc)
    {
        if (sc.TimeScale > 0) return;
        Log.Warn($"stream {sc.FfIndex}, timescale not set");
        sc.TimeScale = _timeScale > 0 ? _timeScale : 1;
    }

    private void ReadTrak(IOReader pb, MovAtom atom)
    {
        var st = NewStream();
        st.Id = -1;
        st.Par.CodecType = MediaType.Data;
        var sc = new MovTrack { FfIndex = st.Index, LastEditDts = FFConst.NoPts, LastShownDts = FFConst.NoPts, Current = new(-1, 0) };
        st.Tag = sc;
        _trakIndex = st.Index;
        ReadDefault(pb, atom);
        _trakIndex = -1;

        // stsc refers to a chunk not described in stco; overlook it when there are no samples
        if (sc.ChunkCount == 0 && sc.SttsCount == 0 && sc.StscCount != 0)
        {
            sc.StscCount = 0;
            sc.Stsc = [];
        }
        if (sc.ChunkCount != 0 && (sc.SttsCount == 0 || sc.StscCount == 0 || sc.SampleSize == 0 && sc.SampleCount == 0)
            || sc.SampleCount != 0 && (sc.ChunkCount == 0 || sc.SampleSize == 0 && sc.SampleSizes is null))
        {
            Log.Error($"stream {st.Index}, missing mandatory atoms, broken header");
            return;
        }
        if (sc.StscCount > 0 && (uint)sc.Stsc[sc.StscCount - 1].First > (uint)sc.ChunkCount)
            throw SharpFFException.InvalidData($"stream {st.Index}, contradictionary STSC and STCO");
        FixTimeScale(sc);
        if (_bestFit) FitSampleTable(st, sc);
        st.SetTimeBase(1, sc.TimeScale);
        sc.MediaDuration = st.Duration;
        BuildIndex(st, sc);
        sc.StblIndexEntries = st.PacketIndex.Count;
        UpdateSampleDurations(st, sc);
        if (sc.Iamf is not null) UpdateIamfStreams(st, sc);
        if (sc.DataPaths is { } paths && (uint)(sc.DrefId - 1) < (uint)paths.Count && paths[sc.DrefId - 1] is { } path)
            Log.Warn($"Skipped opening external track: stream {st.Index}, alias: path='{path}'. External tracks are not supported.");
        else sc.Readable = true;

        var par = st.Par;
        if (par.CodecType == MediaType.Video)
        {
            if (sc.HSpacing != 0 && sc.VSpacing != 0) st.SampleAspectRatio = Rational.Reduce(sc.HSpacing, sc.VSpacing);
            if (st.SampleAspectRatio.Num == 0 && par.Width != 0 && par.Height != 0 && sc.Height != 0 && sc.Width != 0
                && (par.Width != sc.Width || par.Height != sc.Height))
                st.SampleAspectRatio = Rational.Reduce((long)par.Height * sc.Width, (long)par.Width * sc.Height);
            bool constant = sc.SttsCount != 0 && sc.TtsCount != 0;
            for (int i = 1; sc.SttsCount != 0 && i + 1 < sc.TtsCount && constant; i++) constant = sc.Tts[i].Duration == sc.Tts[0].Duration;
            if (constant) st.RealFrameRate = Rational.Reduce(sc.TimeScale, sc.Tts[0].Duration);
        }
        // let the decoder set them, if there is one
        if (par.CodecId is CodecId.H261 or CodecId.H263 or CodecId.Mpeg4 && CodecRegistry.FindDecoder(par.CodecId) is not null) (par.Width, par.Height) = (0, 0);
        // MP3 packets of varying duration could need a parser
        if (par.CodecId == CodecId.Mp3 && sc.TimeScale == par.SampleRate)
            for (int i = 1; sc.SttsCount != 0 && i < sc.TtsCount; i++)
                if (sc.Tts[i].Duration != sc.Tts[0].Duration) { st.NeedParsing = ParseMode.Full; break; }

        sc.ChunkOffsets = [];
        sc.SampleSizes = null;
        sc.Keyframes = null;
        sc.Stps = [];
        sc.RapGroup = sc.SyncGroup = null;
        sc.SgpdSync = null;
    }
}
