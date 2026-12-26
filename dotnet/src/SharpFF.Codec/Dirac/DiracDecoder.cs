// Port of libavcodec/diracdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Dirac;

/// <summary>Dirac and SMPTE VC-2: data units, the picture buffer and the order of the output.</summary>
internal sealed class DiracDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    private const int MaxReferences = 8, MaxDelayed = 5, MaxPictures = 14;

    /// <summary>parse_info: "BBCD", parse code, size of the unit and of the one before.</summary>
    private const int UnitHeader = 13;
    private const int SequenceHeaderCode = 0x00, EndOfSequenceCode = 0x10, AuxiliaryCode = 0x20;

    /// <summary>Rows and samples (before the first one) that a frame has around the picture.</summary>
    private const int Border = 16;

    private readonly DiracPicture[] _pictures = CreatePictures();
    private readonly List<DiracPicture> _references = new(MaxReferences + 1), _delayed = new(MaxDelayed + 1);
    private readonly DiracPlane[] _planes = [new(), new(), new()];
    private readonly DiracCoefficients _coefficients = new();
    private readonly DiracMotion _motion = new();
    private readonly DiracWavelet _wavelet = new();
    private PtsCorrection _timestamps = new();

    private DiracSequenceHeader _sequence;
    private bool _hasSequence;
    private int _shiftX, _shiftY;
    /// <summary>Number of the next picture to output, or -1.</summary>
    private long _next = -1;
    private DiracPicture? _current;

    private static DiracPicture[] CreatePictures()
    {
        var spare = new Stack<byte[]>();
        var r = new DiracPicture[MaxPictures];
        for (int i = 0; i < r.Length; i++) r[i] = new(spare);
        return r;
    }

    protected override void Decode(Packet packet)
    {
        if (packet.Size == 0) return;
        ReleaseUnused();
        _current = null;
        try
        {
            DecodeUnits(packet);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            throw SharpFFException.InvalidData("damaged picture");
        }
        if (_current is { } picture) Reorder(picture, packet.Dts);
    }

    protected override void Drain()
    {
        while (_delayed.Count > 0)
        {
            ReleaseUnused();
            Show(TakeFirst(), FFConst.NoPts);
        }
    }

    protected override void ResetState()
    {
        EndSequence();
        _next = -1;
        _timestamps = new();
    }

    protected override void Dispose(bool disposing)
    {
        EndSequence();
        base.Dispose(disposing);
    }

    // ---- picture buffer and output ----

    /// <summary>free_sequence_buffers.</summary>
    private void EndSequence()
    {
        foreach (var p in _pictures) Release(p);
        _references.Clear();
        _delayed.Clear();
        _hasSequence = false;
    }

    private void Release(DiracPicture p)
    {
        if (p.Frame is null) return;
        Recycle(p.Frame);
        p.Detach();
    }

    private void ReleaseUnused()
    {
        foreach (var p in _pictures) if (!p.IsReference && !p.IsDelayed) Release(p);
    }

    private void Reorder(DiracPicture current, long dts)
    {
        if (current.Number > _next)
        {
            var due = Take(_delayed, (uint)_next);
            current.IsDelayed = true;
            // With too many of them, the first one goes out before its turn.
            if (_delayed.Count == MaxDelayed) due = Take(_delayed, _delayed.Min(static p => p.Number));
            _delayed.Add(current);
            if (due is null) return;
            _next = due.Number + 1L;
            Show(due, dts);
        }
        else if (current.Number == _next)
        {
            _next = current.Number + 1L;
            Show(current, dts);
        }
    }

    /// <summary>remove_frame.</summary>
    private static DiracPicture? Take(List<DiracPicture> list, uint number)
    {
        int i = list.Count - 1;
        while (i >= 0 && list[i].Number != number) i--;
        if (i < 0) return null;
        var picture = list[i];
        list.RemoveAt(i);
        return picture;
    }

    /// <summary>The delayed picture with the lowest number.</summary>
    private DiracPicture TakeFirst()
    {
        int first = 0;
        for (int i = 1; i < _delayed.Count; i++) if (_delayed[i].Number < _delayed[first].Number) first = i;
        var picture = _delayed[first];
        _delayed.RemoveAt(first);
        return picture;
    }

    private void Show(DiracPicture picture, long dts)
    {
        picture.IsDelayed = false;
        if ((picture.Frame!.Flags & FrameFlags.Discard) != 0) return;
        var f = NewFrame();
        f.Ref(picture.Frame);
        f.PktDts = dts;
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, dts);
        Output(f);
    }

    /// <summary>
    /// get_buffer_with_edge. The lines are as long as in C: blocks at the right border can reach into the next line, and then the
    /// length matters.
    /// </summary>
    private void Allocate(DiracPicture picture, Packet packet)
    {
        int unit = 64 << _shiftX >> (_coefficients.SampleSize == 4 ? 1 : 0);
        var f = NewFrame();
        f.AllocVideo(Par.PixelFormat, MathUtil.Align(Par.Width + 2 * Border, unit), Par.Height + 2 * Border + 2, pool: Pictures);
        (f.Width, f.Height) = (Par.Width, Par.Height);
        for (int i = 0; i < 3; i++) f.Planes[i].Offset += (Border >> (i > 0 ? _shiftY : 0)) * f.Planes[i].Stride + 32;
        ImageUtil.SetProps(f, Par);
        SetTiming(f, packet);
        picture.Attach(f);
    }

    // ---- data units ----

    private void DecodeUnits(Packet packet)
    {
        var data = packet.PaddedData;
        int at = 0, size = packet.Size;
        while (true)
        {
            int found = at + UnitHeader < size ? data[at..(size - UnitHeader + 3)].IndexOf("BBCD"u8) : -1;
            if (found < 0) return;
            at += found;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 5)..]);
            if (length > size - at || length == 0)
            {
                at += 4;
                continue;
            }
            DecodeUnit(packet, at, (int)length);
            at += (int)length;
        }
    }

    /// <summary>dirac_decode_data_unit.</summary>
    private void DecodeUnit(Packet packet, int at, int size)
    {
        if (size < UnitHeader) throw SharpFFException.InvalidData("data unit too short");
        var data = packet.PaddedData[(at + UnitHeader)..];
        int code = packet.PaddedData[at + 4];
        var r = new DiracBitReader(data, 8 * (size - UnitHeader));
        if (code == SequenceHeaderCode)
        {
            if (!_hasSequence) StartSequence(r);
        }
        else if (code == EndOfSequenceCode) EndSequence();
        else if (code == AuxiliaryCode)
        {
            if (data[0] == 1 && IsOldSchroedinger(data[1..])) _coefficients.OldDeltaQuant = true;
        }
        else if ((code & 8) != 0)
        {
            var (array, offset) = packet.Storage;
            DecodePicture(packet, code, ref r, array, offset + at + UnitHeader);
        }
    }

    private void StartSequence(DiracBitReader r)
    {
        var h = DiracSequenceHeader.Parse(r);
        const int block = 1 << DiracPlane.MaxLevels;
        if (((long)h.Width + block - 1 & -block) * ((long)h.Height + block - 1 & -block) * 5 > int.MaxValue) throw SharpFFException.InvalidData("picture too large");
        ImageUtil.SetDimensions(Par, h.Width, h.Height);
        Par.SampleAspectRatio = IsValid(h.SampleAspectRatio) ? h.SampleAspectRatio : new(0, 1);
        (Par.PixelFormat, Par.FrameRate, Par.Profile, Par.Level) = (h.PixelFormat, h.FrameRate, h.Profile, h.Level);
        (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace) = (h.ColorRange, h.ColorPrimaries, h.ColorTransfer, h.ColorSpace);
        _sequence = h;
        var format = PixelFormats.Get(h.PixelFormat);
        (_shiftX, _shiftY) = (format.Log2ChromaW, format.Log2ChromaH);
        _coefficients.SampleSize = h.BitDepth > 8 ? 4 : 2;
        for (int i = 0; i < 3; i++)
        {
            var (sx, sy) = i > 0 ? (_shiftX, _shiftY) : (0, 0);
            _planes[i].Allocate(Par.Width >> sx, Par.Height >> sy, sx, sy, _coefficients.SampleSize);
        }
        _hasSequence = true;
    }

    /// <summary>av_image_check_sar.</summary>
    private bool IsValid(Rational sar)
    {
        if (sar.Den <= 0 || sar.Num < 0) return false;
        if (sar.Num == 0 || sar.Num == sar.Den) return true;
        return (sar.Num < sar.Den ? (long)Par.Width * sar.Num / sar.Den : (long)Par.Height * sar.Den / sar.Num) > 0;
    }

    /// <summary>sscanf "Schroedinger %d.%d.%d" with a version of at most 1.0.7.</summary>
    private static bool IsOldSchroedinger(ReadOnlySpan<byte> s)
    {
        var name = "Schroedinger"u8;
        if (!s.StartsWith(name)) return false;
        s = s[name.Length..];
        Span<int> version = stackalloc int[3];
        for (int i = 0; i < 3; i++)
        {
            if (i > 0)
            {
                if (s[0] != '.') return false;
                s = s[1..];
            }
            s = s.TrimStart(" \t\n\v\f\r"u8);
            int n = s[0] is (byte)'-' or (byte)'+' ? 1 : 0;
            while (n < s.Length && char.IsAsciiDigit((char)s[n])) n++;
            if (!int.TryParse(Encoding.ASCII.GetString(s[..n]), out version[i])) return false;
            s = s[n..];
        }
        return version is [1, 0, <= 7];
    }

    // ---- pictures ----

    private void DecodePicture(Packet packet, int code, ref DiracBitReader r, byte[] array, int start)
    {
        if (!_hasSequence) throw SharpFFException.InvalidData("Dropping frame without sequence header");
        var picture = Array.FindLast(_pictures, static p => p.Frame is null) ?? throw SharpFFException.InvalidData("framelist full");
        int references = code & 3;
        if (references == 3) throw SharpFFException.InvalidData("num_refs of 3");
        bool arithmetic = (code & 0x48) == 0x08, lowDelay = (code & 0x88) == 0x88, highQuality = (code & 0xF8) == 0xE8, dcPrediction = (code & 0x28) == 0x08;
        picture.IsReference = (code & 0x0C) == 0x0C;
        picture.IsDelayed = false;
        // VC-2 low delay has another parse code than Dirac low delay.
        if (lowDelay && !highQuality && (code & 0xF8) != 0xC8 && !(_sequence.VersionMinor == 2 && code == 0x88)) throw SharpFFException.InvalidData("Invalid low delay flag");

        Allocate(picture, packet);
        picture.Frame!.PictureType = (PictureType)(references + 1);
        picture.Frame.IsKey = references == 0;
        _current = picture;

        var (first, second) = ReadPictureHeader(packet, picture, ref r, references);
        if (references > 0)
        {
            _motion.ReadParameters(ref r, _planes, references, _shiftX, _shiftY);
            _motion.ReadBlocks(ref r, array, start, _planes[0]);
        }
        _coefficients.ReadParameters(ref r, references > 0, lowDelay, highQuality, Par.Width, Par.Height);
        foreach (var p in _planes)
        {
            p.SetLevels(_coefficients.Levels, _coefficients.SampleSize);
            if (p != _planes[0]) p.SetBlocks(_planes[0], _shiftX, _shiftY);
            else p.SetBlocks(p, 0, 0);
        }

        if (lowDelay)
        {
            if (!highQuality) foreach (var p in _planes) p.ClearCoefficients();
            if (!_coefficients.NoResidual) _coefficients.DecodeSlices(_planes, ref r, highQuality, dcPrediction);
        }
        for (int i = 0; i < 3; i++)
        {
            var p = _planes[i];
            if (!_coefficients.NoResidual && !lowDelay) _coefficients.DecodePlane(p, ref r, array, start, arithmetic);
            _wavelet.Start(p, _coefficients.Wavelet, _coefficients.Levels, _coefficients.SampleSize);
            var target = picture.Frame.Planes[i];
            if (references == 0)
            {
                PutIntra(p, target);
                continue;
            }
            first!.Prepare(i, p.Width, p.Height, _motion.Precision > 0);
            second?.Prepare(i, p.Width, p.Height, _motion.Precision > 0);
            _motion.Predict(p, i, first, second, _shiftX, _shiftY, _wavelet, target);
        }
    }

    private void PutIntra(DiracPlane p, FramePlane target)
    {
        for (int y = 0; y < p.Height; y += 16)
        {
            _wavelet.Advance(y + 16);
            var dst = target.Buffer!.Span[(target.Offset + y * target.Stride)..];
            var src = p.Coefficients.AsSpan(p.Origin + y * p.CoefficientStride);
            int rows = Math.Min(16, p.Height - y);
            if (_coefficients.SampleSize == 2) DiracDsp.Put8(dst, target.Stride, src, p.CoefficientStride, p.Width, rows);
            else DiracDsp.Put16(dst, target.Stride, src, p.CoefficientStride, p.Width, rows, _sequence.BitDepth);
        }
    }

    /// <summary>The start of dirac_decode_picture_header: finds the references and brings the list of them up to date.</summary>
    private (DiracPicture? First, DiracPicture? Second) ReadPictureHeader(Packet packet, DiracPicture picture, ref DiracBitReader r, int references)
    {
        uint number = picture.Number = r.ReadLong(32);
        if (_next < 0) _next = number;
        DiracPicture? first = null, second = null;
        for (int i = 0; i < references; i++)
        {
            // The closest one if the right one has not come. Without any, an empty one.
            uint wanted = number + (uint)r.ReadSe();
            DiracPicture? best = null;
            long distance = long.MaxValue;
            foreach (var p in _references)
                if (Math.Abs(p.Number - (long)wanted) is var d && d < distance) (best, distance) = (p, d);
            if (best is null)
            {
                best = Array.Find(_pictures, static p => p.Frame is null) ?? throw SharpFFException.InvalidData("Reference could not be allocated");
                Allocate(best, packet);
            }
            if (i == 0) first = best;
            else second = best;
        }

        if (!picture.IsReference) return (first, second);
        uint retired = number + (uint)r.ReadSe();
        if (retired != number && Take(_references, retired) is { } old) old.IsReference = false;
        if (_references.Count == MaxReferences) Take(_references, _references[0].Number)!.IsReference = false;
        _references.Add(picture);
        return (first, second);
    }
}
