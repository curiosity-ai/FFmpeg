// Port of the EBML parser of libavformat/matroskadec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed partial class MatroskaDemuxer
{
    // Return values of the parser, as in C: 0 = go on, 1 = EBML_STOP element found, 2 = NEEDS_CHECKING, 3 = LEVEL_ENDED, negative = error.
    // Errors are ordinary here because every one of them is followed by a resync, so they are not exceptions.
    private const int NeedsChecking = 2, LevelEnded = 3, ErrInvalid = -1, ErrIO = -2, ErrEof = -3, ErrNoSys = -4, ErrArg = -5;
    private const ulong UnknownLength = ulong.MaxValue;
    private const int MaxDepth = 16, SkipThreshold = 1024 * 1024, UnknownEquiv = 50 * 1024;

    private struct Level
    {
        public ulong Start, Length;
    }

    private struct Level1Element
    {
        public long Pos;
        public uint Id;
        public bool Parsed;
    }

    private readonly Level[] _levels = new Level[MaxDepth];
    private int _numLevels, _unknownCount;
    private uint _currentId;
    private long _resyncPos, _segmentStart;
    private bool _done;
    private readonly Level1Element[] _level1 = new Level1Element[64];
    private int _numLevel1;

    private static SharpFFException Error(int code) => code switch
    {
        ErrIO => new SharpFFException(ErrorCode.IO, "Matroska: input/output error"),
        ErrEof => new SharpFFException(ErrorCode.EndOfFile, "Matroska: unexpected end of file"),
        ErrNoSys => SharpFFException.NotSupported("Matroska: elements nested too deeply"),
        _ => SharpFFException.InvalidData("Matroska: invalid data"),
    };

    private static int IdBytes(uint id) => (MathUtil.Log2(id) + 7) / 8;

    private static bool IsLevel1(uint id) => id is MkvId.Info or MkvId.Tracks or MkvId.Cues or MkvId.Tags or MkvId.Seekhead or MkvId.Attachments
        or MkvId.Cluster or MkvId.Chapters;

    /// <summary>avio_seek that reports failure instead of throwing.</summary>
    private bool TrySeek(long pos)
    {
        if (pos < 0) return false;
        try
        {
            IO.Seek(pos);
            return !IO.Eof; // a short seek behind the end fails
        }
        catch (SharpFFException) // outside the buffer of an unseekable input
        {
            return false;
        }
    }

    /// <summary>matroska_reset_status: prepares for the parsing of level 1 elements.</summary>
    private int ResetStatus(uint id, long position)
    {
        int err = 0;
        if (position >= 0) err = TrySeek(position) ? 0 : ErrIO;
        else position = IO.Position;
        (_currentId, _numLevels, _unknownCount, _resyncPos) = (id, 1, 0, position);
        if (id != 0) _resyncPos -= IdBytes(id);
        return err;
    }

    private int Resync(long lastPos)
    {
        // when seeking back is impossible, go on from the current position
        if (lastPos < IO.Position) TrySeek(lastPos + 1);
        uint id = IO.ReadU32BE();
        while (!IO.Eof)
        {
            if (IsLevel1(id))
            {
                ResetStatus(id, -1);
                // an error occurred: do not discard valid data beyond the designated end of the segment
                _levels[0].Length = UnknownLength;
                return 0;
            }
            id = id << 8 | IO.ReadByte();
        }
        _done = true;
        return ErrEof;
    }

    /// <summary>ebml_read_num: bytes read, negative on error.</summary>
    private int ReadNum(int maxSize, out ulong number, bool eofForbidden)
    {
        number = 0;
        ulong total = IO.ReadByte();
        if (IO.Eof) return eofForbidden ? ErrIO : ErrEof;
        int log = MathUtil.Log2((uint)total), read = 8 - log;
        if (total == 0 || read > maxSize) return ErrInvalid;
        total ^= 1u << log;
        for (int n = 1; n < read; n++) total = total << 8 | IO.ReadByte();
        if (IO.Eof) return ErrIO;
        number = total;
        return read;
    }

    /// <summary>ebml_read_num on a block in memory.</summary>
    private static int ReadNum(ReadOnlySpan<byte> d, out ulong number)
    {
        number = 0;
        if (d.IsEmpty) return ErrIO;
        ulong total = d[0];
        int log = MathUtil.Log2((uint)total), read = 8 - log;
        if (total == 0) return ErrInvalid;
        if (read > d.Length) return ErrIO;
        total ^= 1u << log;
        for (int n = 1; n < read; n++) total = total << 8 | d[n];
        number = total;
        return read;
    }

    private int ReadLength(out ulong length)
    {
        int res = ReadNum(8, out length, true);
        if (res > 0 && length + 1 == 1UL << (7 * res)) length = UnknownLength;
        return res;
    }

    private int ReadUInt(int size, out ulong v)
    {
        v = 0;
        while (size-- > 0) v = v << 8 | IO.ReadByte();
        return NeedsChecking;
    }

    /// <summary>Reads size bytes; null and the end of file flag when the input is too short.</summary>
    private byte[]? ReadExactly(int size)
    {
        if (size == 0) return [];
        long left = IO.Remaining(size);
        if (left < size)
        {
            if (left > 0) IO.Skip(left);
            IO.ReadByte(); // sets Eof
            return null;
        }
        if (left != long.MaxValue || size <= 1 << 20)
        {
            var b = new byte[size];
            return IO.ReadExact(b) == size ? b : null;
        }
        // unknown input length: do not trust the size for the allocation
        var d = new byte[1 << 20];
        for (int n = 0; ;)
        {
            int got = IO.ReadExact(d.AsSpan(n));
            n += got;
            if (n == size) return d;
            if (n < d.Length) return null;
            Array.Resize(ref d, (int)Math.Min(size, d.Length * 2L));
        }
    }

    private int ReadIntoPacket(Packet pkt, int size, long pos)
    {
        pkt.Position = pos;
        long left = IO.Remaining(size);
        if (left >= size && (left != long.MaxValue || size <= 1 << 20)) return IO.ReadExact(pkt.Alloc(size)) == size ? 0 : NeedsChecking;
        if (ReadExactly(size) is not { } b) return NeedsChecking;
        pkt.CopyFrom(b);
        return 0;
    }

    /// <summary>ebml_parse_nest.</summary>
    private int ParseNest(EbmlTable syntax, object? data)
    {
        if (data is not null)
        {
            foreach (var s in syntax.Items)
            {
                if (s.SetU is not null) s.SetU(data, s.DefU);
                else if (s.SetF is not null) s.SetF(data, s.DefF);
                else if (s.DefS is not null) s.SetS!(data, s.DefS);
            }
            if (_levels[_numLevels - 1].Length == 0)
            {
                _numLevels--;
                return 0;
            }
        }
        int res;
        do res = Parse(syntax, data); while (res == 0);
        return res == LevelEnded ? 0 : res;
    }

    /// <summary>matroska_find_level1_elem: index of the bookkeeping entry, or -1.</summary>
    private int FindLevel1(uint id, long pos)
    {
        int bits = MathUtil.Log2(id);
        if (id == 0 || (bits + 7) / 8 != 8 - bits % 8 || id == MkvId.Cluster) return -1;
        for (int i = 0; i < _numLevel1; i++)
            if (_level1[i].Id == id && (_level1[i].Pos == pos || id is not (MkvId.Seekhead or MkvId.Tags))) return i;
        if (_numLevel1 >= _level1.Length) return -1;
        _level1[_numLevel1] = new() { Id = id };
        return _numLevel1++;
    }

    /// <summary>ebml_parse: parses one element with the syntax of the current level; data is null to skip the contents.</summary>
    private int Parse(EbmlTable table, object? data)
    {
        var pb = IO;
        long pos = pb.Position, posAlt;
        int res, updatePos = 1, levelCheck = 0;
        int level = _numLevels - 1;

        if (_currentId == 0)
        {
            res = ReadNum(4, out ulong id64, false);
            if (res < 0)
            {
                if (_live && pb.Eof && res == ErrEof) return 1; // parsing ends at the end of a live file
                if (pb.Eof && res == ErrEof && level >= 0 && pos == pb.Position && _levels[level].Length == UnknownLength)
                {   // unknown-length levels automatically end at the end of the file
                    _numLevels--;
                    return LevelEnded;
                }
                return res;
            }
            _currentId = (uint)id64 | 1u << 7 * res;
            posAlt = pos + res;
        }
        else
        {
            posAlt = pos;
            pos -= IdBytes(_currentId);
        }

        uint id = _currentId;
        var syntax = table.Find(id);
        if (syntax is null && id is not (MkvId.EbmlVoid or MkvId.EbmlCrc32))
        {
            if (level >= 0 && _levels[level].Length == UnknownLength)
                // unknown-length levels end when an element from an upper level in the hierarchy is encountered
                for (var p = table.Parent; p is not null; p = p.Parent)
                    if (p.Find(id) is not null)
                    {
                        _numLevels--;
                        return LevelEnded;
                    }
            updatePos = 0; // do not update the resync position as an error might have happened
        }
        var type = syntax?.Type ?? EbmlType.None;
        if (data is not null && syntax?.Enter is not null)
        {
            if (id == MkvId.Trackentry && Tracks.Count >= Options.GetInt("max_streams", 1000)) return ErrArg;
            data = syntax.Enter(data);
        }
        if (type == EbmlType.Stop) return 1;

        _currentId = 0;
        if ((res = ReadLength(out ulong length)) < 0) return res;
        posAlt += res;
        if (level >= 0)
        {
            ref var l = ref _levels[level];
            if (length != UnknownLength && l.Length != UnknownLength)
            {
                ulong end = (ulong)posAlt + length, levelEnd = l.Start + l.Length;
                if (end == levelEnd) levelCheck = LevelEnded;
                else if (end > levelEnd) return ErrInvalid;
            }
            else if (length == UnknownLength)
            {
                if (l.Length != UnknownLength) return ErrInvalid;
                if (id != MkvId.Cluster && type is EbmlType.Level1 or EbmlType.Nest) updatePos = -1; // against the specification, tried nevertheless
            }
        }
        ulong max = type switch
        {
            EbmlType.None => UnknownLength - 1,
            EbmlType.UInt or EbmlType.SInt or EbmlType.Float => 8,
            EbmlType.Str => 0x1000000,
            EbmlType.Bin or EbmlType.Packet => 0x10000000,
            _ => UnknownLength,
        };
        if (length > max) return ErrInvalid;

        if (!pb.CanSeek)
        {   // skipped data cannot be checked again: many unknown elements in a row, or a big one, are taken for lost synchronisation
            if (updatePos != 0) _unknownCount = 0;
            else
            {
                long dist = unchecked((long)length) + UnknownEquiv * _unknownCount++;
                if (_unknownCount > 3) dist += posAlt - _resyncPos;
                if (dist > SkipThreshold) return ErrInvalid;
            }
        }
        if (updatePos > 0) _resyncPos = pos;

        if (data is null && length != UnknownLength) type = EbmlType.None;
        switch (type)
        {
            case EbmlType.UInt:
            case EbmlType.SInt:
                res = 0;
                ulong u = syntax!.DefU;
                if (length != 0)
                {
                    res = ReadUInt((int)length, out u);
                    if (type == EbmlType.SInt) u = (ulong)((long)(u << (64 - 8 * (int)length)) >> (64 - 8 * (int)length));
                }
                syntax.SetU!(data!, u);
                break;
            case EbmlType.Float:
                res = length == 0 ? 0 : NeedsChecking;
                if (length is not (0 or 4 or 8)) return ErrInvalid;
                syntax!.SetF!(data!, length switch
                {
                    0 => syntax.DefF,
                    4 => BitConverter.UInt32BitsToSingle(pb.ReadU32BE()),
                    _ => BitConverter.UInt64BitsToDouble(pb.ReadU64BE()),
                });
                break;
            case EbmlType.Str:
                res = 0;
                if (length == 0 && syntax!.DefS is not null) syntax.SetS!(data!, syntax.DefS);
                else if (ReadExactly((int)length) is { } s) syntax!.SetS!(data!, RiffReader.CString(s));
                else res = NeedsChecking;
                break;
            case EbmlType.Bin:
                res = 0;
                if (ReadExactly((int)length) is { } b) syntax!.SetB!(data!, b);
                else res = NeedsChecking;
                break;
            case EbmlType.Packet:
                var pkt = syntax!.Target!(data!);
                res = ReadIntoPacket(pkt, (int)length, posAlt);
                if (res != 0) pkt.Unref();
                break;
            case EbmlType.Level1:
            case EbmlType.Nest:
                if (_numLevels >= MaxDepth) return ErrNoSys;
                _levels[_numLevels++] = new() { Start = (ulong)posAlt, Length = length };
                if (id == MkvId.Segment) _segmentStart = posAlt;
                if (id == MkvId.Cues) _cuesDeferred = 0;
                if (type == EbmlType.Level1 && FindLevel1(id, pos) is >= 0 and var e)
                {
                    if (_level1[e].Pos == 0) _level1[e].Pos = pos;
                    _level1[e].Parsed = true;
                }
                if ((res = ParseNest(syntax!.Children!, data)) != 0) return res;
                break;
            default:
                res = 0;
                if (length != 0)
                {
                    if (length > int.MaxValue || length > 1 && pb.Remaining((long)length) < (long)length) return ErrIO;
                    pb.Skip((long)length - 1);
                    pb.ReadByte(); // the end of file flag tells whether the element was skipped completely
                    res = NeedsChecking;
                }
                break;
        }
        if (res != 0 && (res != NeedsChecking || pb.Eof)) return res is NeedsChecking or ErrEof ? ErrIO : res;

        if (data is not null) syntax?.Count?.Invoke(data);
        if (levelCheck == LevelEnded)
        {
            pos = pb.Position;
            while (_numLevels > 0 && (ulong)pos == unchecked(_levels[_numLevels - 1].Start + _levels[_numLevels - 1].Length)) _numLevels--;
        }
        return levelCheck;
    }
}
