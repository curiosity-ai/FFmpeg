// Port of the sample tables of libavformat/mov.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    /// <summary>Table storage for a count stored in the file, bounded by the bytes that can follow; grow with <see cref="Slot"/>.</summary>
    private static T[] Table<T>(IOReader pb, long count, int entrySize)
    {
        long max = pb.Length >= 0 ? Math.Max(0, pb.Length - pb.Position) / entrySize + 1 : 1 << 16;
        return new T[Math.Min(count, max)];
    }

    private static ref T Slot<T>(ref T[] a, int i)
    {
        if (i >= a.Length) Array.Resize(ref a, Math.Max(i + 1, a.Length * 2));
        return ref a[i];
    }

    private MovTrack? TableTrack(string atom)
    {
        if (_trakIndex >= 0) return LastStream is { } st ? Track(st) : null;
        Log.Warn($"{atom} outside TRAK");
        return null;
    }

    /// <summary>mov_read_dref: where the media data is. The parts that only mov_open_dref needs are skipped.</summary>
    private void ReadDref(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        pb.ReadU32BE();
        int entries = (int)pb.ReadU32BE();
        if (entries == 0 || entries > (atom.Size - 1) / 12 + 1 || (uint)entries >= uint.MaxValue / 120) throw SharpFFException.InvalidData("invalid DREF entry count");
        var paths = new List<string?>();
        for (int i = 0; i < entries; i++)
        {
            uint size = pb.ReadU32BE();
            long next = pb.Position;
            if (size < 12 || next > long.MaxValue - size) throw SharpFFException.InvalidData("invalid DREF entry size");
            next += size - 4;
            bool alias = pb.ReadU32BE() == 0x616c6973; // "alis", a macintosh alias record
            pb.ReadU32BE();
            if (alias && size > 150)
            {
                string? path = null;
                pb.Skip(10);
                int volumeLength = Math.Min((int)pb.ReadByte(), 27);
                var volume = ReadDrefText(pb, 27)[..volumeLength];
                pb.Skip(13);
                ReadDrefText(pb, 63);
                pb.Skip(36);
                for (short type = 0; type != -1 && pb.Position < next;)
                {
                    if (pb.Eof) throw EndOfFile();
                    type = (short)pb.ReadU16BE();
                    int len = (ushort)(pb.ReadU16BE() + 1 & ~1);
                    if (type == 0) ReadDrefText(pb, len);
                    else if (type != 2)
                    {
                        if (pb.SeekWouldFail(pb.Position + len)) throw EndOfFile();
                        pb.Skip(len);
                    }
                    else
                    {   // absolute path
                        ReadOnlySpan<byte> text = ReadDrefText(pb, len);
                        if (len > volumeLength && text.StartsWith(volume)) text = text[volumeLength..];
                        path = Utf8Text.Decode(text.TrimEnd((byte)0)).Replace(':', '/');
                    }
                }
                paths.Add(path);
            }
            pb.Seek(next);
        }
        Track(st).DataPaths = paths;
    }

    /// <summary>ffio_read_size.</summary>
    private static byte[] ReadDrefText(IOReader pb, int size)
    {
        var b = new byte[size];
        if (pb.ReadExact(b) != size) throw SharpFFException.InvalidData("truncated DREF atom");
        return b;
    }

    private void ReadStco(IOReader pb, MovAtom atom)
    {
        if (TableTrack("STCO") is not { } sc) return;
        pb.ReadU32BE();
        bool wide = atom.Type == Bytes.Tag("co64");
        long entries = Math.Min(pb.ReadU32BE(), Math.Max(0, (atom.Size - 8) / (wide ? 8 : 4)));
        if (entries == 0) return;
        if (sc.ChunkCount > 0)
        {
            Log.Warn("Ignoring duplicated STCO atom");
            return;
        }
        var t = Table<long>(pb, entries, wide ? 8 : 4);
        int i = 0;
        for (; i < entries && !pb.Eof; i++) Slot(ref t, i) = wide ? Math.Max(0, (long)pb.ReadU64BE()) : pb.ReadU32BE();
        (sc.ChunkOffsets, sc.ChunkCount) = (t, i);
        CheckEof(pb, "STCO");
    }

    private void ReadStsc(IOReader pb, MovAtom atom)
    {
        if (TableTrack("STSC") is not { } sc) return;
        pb.ReadU32BE();
        uint entries = pb.ReadU32BE();
        if (entries * 12L + 4 > atom.Size) throw SharpFFException.InvalidData("invalid STSC entry count");
        if (entries == 0) return;
        if (sc.Stsc.Length > 0)
        {
            Log.Warn("Ignoring duplicated STSC atom");
            return;
        }
        var t = Table<StscEntry>(pb, entries, 12);
        int count = 0;
        for (; count < entries && !pb.Eof; count++)
            Slot(ref t, count) = new StscEntry { First = (int)pb.ReadU32BE(), Count = (int)pb.ReadU32BE(), Id = (int)pb.ReadU32BE() };
        int total = count;
        for (int i = count - 1; i >= 0; i--)
        {
            ref var e = ref t[i];
            long min = i + 1;
            if (!(i + 1 < total && e.First >= t[i + 1].First || i > 0 && e.First <= t[i - 1].First || e.First < min || e.Count < 1 || e.Id < 1)) continue;
            Log.Warn($"STSC entry {i} is invalid (first={e.First} count={e.Count} id={e.Id})");
            if (i + 1 >= total)
            {
                if (e.Count == 0 && i > 0)
                {
                    total--;
                    continue;
                }
                e.First = (int)Math.Max(e.First, min);
                if (i > 0 && e.First <= t[i - 1].First) e.First = (int)Math.Min(t[i - 1].First + 1L, int.MaxValue);
                e.Count = Math.Max(e.Count, 1);
                e.Id = Math.Max(e.Id, 1);
                continue;
            }
            e.First = t[i + 1].First - 1; // replace this entry by the next valid
            e.Count = t[i + 1].Count;
            e.Id = t[i + 1].Id;
        }
        (sc.Stsc, sc.StscCount) = (t, total);
        CheckEof(pb, "STSC");
    }

    private void ReadStps(IOReader pb)
    {
        if (TableTrack("STPS") is not { } sc) return;
        pb.ReadU32BE();
        uint entries = pb.ReadU32BE();
        var t = Table<uint>(pb, entries, 4);
        int i = 0;
        for (; i < entries && !pb.Eof; i++) Slot(ref t, i) = pb.ReadU32BE();
        (sc.Stps, sc.StpsCount) = (t, i);
        CheckEof(pb, "STPS");
    }

    private void ReadStss(IOReader pb)
    {
        if (TableTrack("STSS") is not { } sc) return;
        var st = LastStream!;
        pb.ReadU32BE();
        uint entries = pb.ReadU32BE();
        if (entries == 0)
        {
            sc.KeyframeAbsent = true;
            if (st.NeedParsing == ParseMode.None && st.Par.CodecType == MediaType.Video) st.NeedParsing = ParseMode.Headers;
            return;
        }
        if (entries >= uint.MaxValue / 4) throw SharpFFException.InvalidData("invalid STSS entry count");
        var t = Table<int>(pb, entries, 4);
        int i = 0;
        for (; i < entries && !pb.Eof; i++) Slot(ref t, i) = (int)pb.ReadU32BE();
        (sc.Keyframes, sc.KeyframeCount) = (t, i);
        CheckEof(pb, "STSS");
    }

    private void ReadStsz(IOReader pb, MovAtom atom)
    {
        if (TableTrack("STSZ") is not { } sc) return;
        pb.ReadU32BE();
        uint size = 0;
        int field = 32;
        if (atom.Type == Bytes.Tag("stsz"))
        {
            size = pb.ReadU32BE();
            if (sc.SampleSize == 0) sc.SampleSize = size; // do not overwrite the value computed in stsd
            sc.StszSampleSize = size;
        }
        else
        {
            pb.ReadU24BE();
            field = pb.ReadByte();
        }
        uint entries = pb.ReadU32BE();
        sc.SampleCount = entries;
        if (size != 0) return;
        if (field is not (4 or 8 or 16 or 32)) throw SharpFFException.InvalidData($"Invalid sample field size {field}");
        if (entries == 0) return;
        if (entries >= (int.MaxValue - 4 - 8 * FFConst.InputPadding) / field) throw SharpFFException.InvalidData("invalid STSZ entry count");
        sc.SampleCount = 0;
        sc.SampleSizes = null;
        long bytes = (entries * (long)field + 4) >> 3;
        byte[] buf;
        try { buf = ReadSize(pb, bytes); }
        catch (SharpFFException)
        {
            if (pb.Length >= 0) pb.Seek(pb.Length); // the failing read consumes what is left
            Log.Warn("STSZ atom truncated");
            return;
        }
        var t = new uint[entries];
        long total = sc.DataSize;
        for (int i = 0; i < t.Length; i++)
            total += t[i] = field switch
            {
                4 => (uint)((i & 1) == 0 ? buf[i >> 1] >> 4 : buf[i >> 1] & 15),
                8 => buf[i],
                16 => BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(i * 2)),
                _ => BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(i * 4)),
            };
        sc.DataSize = total;
        (sc.SampleSizes, sc.SampleCount) = (t, entries);
    }

    private void ReadStts(IOReader pb)
    {
        if (TableTrack("STTS") is not { } sc) return;
        var st = LastStream!;
        pb.ReadU32BE();
        uint entries = pb.ReadU32BE();
        // C loses a second table that is not larger than the first one, because its size variable keeps the old value
        long bytes = Math.Min(entries, 1 << 20) * 8L;
        if (bytes > sc.SttsAllocated) sc.SttsAllocated = Math.Max(17 * bytes / 16 + 32, bytes);
        else if (entries != 0) throw new SharpFFException(ErrorCode.NoMemory, "duplicated STTS atom");
        sc.Stts = null;
        sc.SttsCount = 0;
        if (entries >= int.MaxValue / 8) throw new SharpFFException(ErrorCode.NoMemory, "invalid STTS entry count");
        var t = Table<SttsEntry>(pb, entries, 8);
        long duration = 0, totalSamples = 0, currentDts = 0, correctedDts = 0;
        int i = 0;
        for (; i < entries && !pb.Eof; i++)
        {
            uint count = pb.ReadU32BE(), delta = pb.ReadU32BE(), stored = delta;
            // some files store the unsigned deltas as int32 with negative values used to correct DTS delays
            if (delta > _maxSttsDelta)
            {
                int magnitude = (int)delta;
                Log.Warn($"Too large sample offset {delta} in stts entry {i} with count {count} in st:{st.Index}. Clipping to 1.");
                stored = 1;
                correctedDts = SatAdd(correctedDts, (magnitude < 0 ? magnitude : 1L) * count);
            }
            else correctedDts += (long)delta * count;
            currentDts += (long)stored * count;
            if (currentDts > correctedDts)
            {
                long drift = SatSub(currentDts, correctedDts) / Math.Max(count, 1);
                uint correction = stored > drift ? (uint)drift : stored - 1;
                currentDts -= (long)correction * count;
                stored -= correction;
            }
            Slot(ref t, i) = new(count, stored);
            duration += (long)stored * count;
            totalSamples += count;
        }
        (sc.Stts, sc.SttsCount) = (t, i);
        if (duration > 0 && duration <= long.MaxValue - sc.DurationForFps && totalSamples <= int.MaxValue - sc.FramesForFps)
        {
            sc.DurationForFps += duration;
            sc.FramesForFps += (int)totalSamples;
        }
        CheckEof(pb, "STTS");
        st.FrameCount = totalSamples;
        if (duration != 0) st.Duration = duration; // the media duration can't be shorter than the sample table
        if (duration == 0 && sc.SttsCount > 0 && st.Par.CodecType == MediaType.Data)
        {
            Log.Warn($"All samples in data stream index:id [{st.Index}:{sc.Id}] have zero duration, stream set to be discarded by default.");
            st.Discard = true;
        }
        sc.TrackEnd = duration;
    }

    private void ReadSdtp(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        pb.ReadU32BE();
        if (atom.Size - 4 is < 0 or > uint.MaxValue) throw SharpFFException.InvalidArgument("invalid SDTP size");
        Track(st).Sdtp = ReadUpTo(pb, atom.Size - 4);
    }

    private static void UpdateDtsShift(MovTrack sc, int duration)
    {
        if (duration < 0) sc.DtsShift = Math.Max(sc.DtsShift, duration == int.MinValue ? int.MaxValue : -duration);
    }

    private void ReadCtts(IOReader pb)
    {
        if (TableTrack("CTTS") is not { } sc) return;
        pb.ReadU32BE();
        uint entries = pb.ReadU32BE();
        if (entries == 0) return;
        if (entries >= uint.MaxValue / 8) throw SharpFFException.InvalidData("invalid CTTS entry count");
        var t = Table<CttsEntry>(pb, entries, 8);
        int n = 0;
        for (uint i = 0; i < entries && !pb.Eof; i++)
        {
            int count = (int)pb.ReadU32BE(), offset = (int)pb.ReadU32BE();
            if (count <= 0) continue;
            Slot(ref t, n++) = new((uint)count, offset);
            if (i + 2 < entries) UpdateDtsShift(sc, offset);
        }
        (sc.Ctts, sc.CttsCount) = (t, n);
        CheckEof(pb, "CTTS");
    }

    private void ReadSgpd(IOReader pb, MovAtom atom)
    {
        if (LastStream is not { } st) return;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        if (pb.ReadU32LE() != Bytes.Tag("sync")) return;
        uint length = version >= 1 ? pb.ReadU32BE() : 0;
        if (version >= 2) pb.ReadU32BE();
        uint count = pb.ReadU32BE();
        if (count > atom.Size) throw SharpFFException.InvalidData("invalid SGPD entry count");
        var t = new byte[count];
        for (int i = 0; i < t.Length && !pb.Eof; i++)
        {
            uint n = version >= 1 && length == 0 ? pb.ReadU32BE() : length;
            t[i] = (byte)(pb.ReadByte() & 0x3f);
            pb.Skip(n - 1);
        }
        Track(st).SgpdSync = t;
        CheckEof(pb, "SGPD");
    }

    private void ReadSbgp(IOReader pb)
    {
        if (LastStream is not { } st) return;
        int version = pb.ReadByte();
        pb.ReadU24BE();
        uint type = pb.ReadU32LE();
        bool rap = type == Bytes.Tag("rap ");
        if (!rap && type != Bytes.Tag("sync")) return;
        if (version == 1) pb.ReadU32BE();
        uint entries = pb.ReadU32BE();
        if (entries == 0) return;
        var t = Table<SbgpEntry>(pb, entries, 8);
        int i = 0;
        for (; i < entries && !pb.Eof; i++) Slot(ref t, i) = new(pb.ReadU32BE(), pb.ReadU32BE());
        var sc = Track(st);
        if (rap) (sc.RapGroup, sc.RapGroupCount) = (t, i);
        else (sc.SyncGroup, sc.SyncGroupCount) = (t, i);
        CheckEof(pb, "SBGP");
    }
}
