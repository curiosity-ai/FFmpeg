// Port of kvazaar src/kvazaar.c and the frame level of src/encoderstate.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Codec.Kvazaar;

/// <summary>
/// The encoder: orders the pictures, chooses their type and references, and encodes them. C encodes several frames at the same time (owf); here
/// one follows the other, but the results come out with the same delay, on which the rate control depends.
/// </summary>
internal sealed class KvazaarEncoder
{
    private readonly EncoderControl _control;
    private readonly Config _cfg;
    private readonly InputBuffer _input;
    private readonly RateControl _rate;
    private readonly CtuEncoder _ctus;
    private readonly StateNode _tree;
    private readonly FrameState[] _frames;
    private readonly RoiReader? _roi;
    private readonly byte[] _varianceBlock = new byte[64 * 64];
    private int _current, _output, _started, _done;

    public PicturePool Pool { get; }

    public KvazaarEncoder(Config cfg)
    {
        _control = new EncoderControl(cfg);
        _cfg = cfg;
        Pool = new PicturePool(cfg.Width, cfg.Height);
        _input = new InputBuffer(cfg);
        _rate = new RateControl(_control);
        _ctus = new CtuEncoder(_control, _rate);
        _tree = new StateNode(_control);
        if (cfg.RoiFile != null) _roi = new RoiReader(cfg.RoiFile, cfg.RoiBinary);
        _frames = new FrameState[_control.Owf + 1];
        for (int i = 0; i < _frames.Length; i++) _frames[i] = new FrameState(_control, Pool);
        for (int i = 0; i < _frames.Length; i++) _frames[i].Previous = _frames[(i + _frames.Length - 1) % _frames.Length];
    }

    /// <summary>VPS, SPS and PPS.</summary>
    public byte[] ParameterSets()
    {
        var stream = new BitStream();
        Headers.WriteParameterSets(stream, _control);
        return stream.Written.ToArray();
    }

    /// <summary>
    /// kvazaar_encode: takes a picture from the pool, or null at the end, and returns a frame that is done, if there is one. Its contents are
    /// valid until the next call.
    /// </summary>
    public FrameState? Encode(Picture? picture)
    {
        FrameState frame = _frames[_current];
        if (!frame.Prepared) Prepare(frame);
        Picture? next = _input.Feed(picture, _done != 0 || _cfg.RateAlgorithm != RateAlgorithm.Oba, ref frame.GopOffset);
        if (next != null)
        {
            EncodeFrame(frame, next);
            _started++;
        }
        if (_done == _started) return null;
        if (!frame.Done) _current = (_current + 1) % _frames.Length;
        FrameState output = _frames[_output];
        if ((output.Done || picture != null && _current != _output) && !(frame.Num == 0 && _cfg.RateAlgorithm == RateAlgorithm.Oba)) return null;
        (output.Done, output.Prepared) = (true, false);
        _done++;
        _output = (_output + 1) % _frames.Length;
        return output;
    }

    /// <summary>kvz_encoder_prepare: takes over the references of the frame before.</summary>
    private void Prepare(FrameState f)
    {
        f.Prepared = true;
        FrameState previous = f.Previous;
        // Only the very first frame has none before it.
        if (_started == 0)
        {
            (f.Num, f.Poc, f.IrapPoc) = (0, 0, 0);
            return;
        }
        if (previous != f)
        {
            f.Refs.CopyFrom(previous.Refs);
            CreateReferenceLists(f);
        }
        if (_cfg.GopLength == 0 || previous.Poc == 0 || _cfg.Gop[previous.GopOffset].IsRef)
        {
            CodedPicture rec = previous.Rec!;
            for (int i = 0; i < f.Refs.Count; i++) rec.RefPocs[i] = f.Refs[i].Poc;
            rec.Poc = previous.Poc;
            for (int list = 0; list < 2; list++) previous.RefLists[list].CopyTo(rec.RefLists[list], 0);
            f.Refs.Add(rec);
        }
        if (f.Source != null) Pool.Return(f.Source);
        f.Source = null;
        int number = previous.Num + 1, poc = previous.Poc + 1;
        Pool.Release(f.Rec);
        f.Rec = null;
        (f.Num, f.Poc, f.IrapPoc) = (number, poc, previous.IrapPoc);
    }

    /// <summary>kvz_encode_one_frame.</summary>
    private void EncodeFrame(FrameState f, Picture source)
    {
        InitFrame(f, source);
        _ctus.Encode(f, _tree);
        f.Stream.Clear();
        Headers.WriteFrame(_control, f, _tree);

        ulong bits = (ulong)f.Stream.Bits;
        f.StreamLength = (uint)(bits / 8);
        f.TotalBits = (f.Num > 0 ? f.Previous.TotalBits : f.TotalBits) + bits;
        if (_cfg.RateAlgorithm == RateAlgorithm.Oba) _rate.Update(f);
        if (f.GopOffset != 0) f.GopBits = f.Previous.GopBits;
        f.GopBits += bits;
        f.Done = false;
    }

    private void InitFrame(FrameState f, Picture source)
    {
        f.Source = source;
        f.Rec = Pool.RentCoded();
        (f.Rec.Pts, f.Rec.Dts) = (source.Pts, source.Dts);
        if (_roi != null) (f.Roi, f.RoiWidth, f.RoiHeight) = _roi.Read();
        else f.Roi = null;
        if (_cfg.ErpAqp) AddSphereWeights(f);
        if (_cfg.Vaq != 0) FindVarianceOffsets(f);
        f.HasQpDeltas = _cfg.TargetBitrate > 0 || f.Roi != null || _cfg.SetQpInCu || _cfg.Vaq != 0;

        // The last frame of the same GOP layer that C does not encode at the same time.
        FrameState previous = f.Previous;
        int parallel = Math.Min(_control.Owf, f.Num);
        while (--parallel > 0 && _cfg.Gop[f.GopOffset].Layer != _cfg.Gop[previous.GopOffset].Layer) previous = previous.Previous;
        f.PreviousOfLayer = parallel == 0 ? f : previous;

        SetOrder(f);
        f.NalType = f.IsIrap
            ? f.Num == 0 || _cfg.IntraPeriod == 1 || _cfg.GopLength == 0 || _cfg.LowDelay || !_cfg.OpenGop ? NalType.IdrWRadl : NalType.Cra
            : f.Poc < f.IrapPoc ? NalType.RaslR : NalType.TrailR;
        RemoveReferences(f);
        CreateReferenceLists(f);
        f.SliceType = f.IsIrap ? SliceType.I : f.RefCounts[1] > 0 ? SliceType.B : SliceType.P;

        if (_cfg.TargetBitrate > 0 && f.Num > _control.Owf) _rate.NormalizeWeights(f);
        f.FrameBits = 0;
        if (_cfg.RateAlgorithm == RateAlgorithm.Oba) _rate.SetPictureOba(f);
        else _rate.SetPicture(f);
    }

    /// <summary>Sets the picture order count, and whether the picture is a random access point.</summary>
    private void SetOrder(FrameState f)
    {
        int period = _cfg.IntraPeriod, length = _cfg.GopLength;
        bool closed = false;
        if (f.Num == 0) f.Poc = 0;
        else if (length != 0 && !_cfg.LowDelay)
        {
            int number = f.Num - 1;
            closed = period > 0 && !_cfg.OpenGop;
            if (closed) number %= period + 1;
            f.Poc = closed && number == period ? 0 : number - number % length + _cfg.Gop[f.GopOffset].PocOffset;
        }
        else f.Poc = period > 0 ? f.Num % period : f.Num;
        f.IsIrap = f.Num == 0 || f.Poc == 0 || !closed && period > 0 && f.Poc % period == 0;
        if (f.IsIrap) f.IrapPoc = f.Poc;
    }

    /// <summary>encoder_state_remove_refs.</summary>
    private void RemoveReferences(FrameState f)
    {
        GopPicture? gop = _cfg.GopLength != 0 ? _cfg.Gop[f.GopOffset] : null;
        int target = f.NalType == NalType.IdrWRadl ? 0 : gop != null ? gop.RefNeg.Length + gop.RefPos.Length : _cfg.RefFrames;
        if (gop == null || target == 0)
        {
            while (f.Refs.Count > target) f.Refs.RemoveAt(f.Refs.Count - 1);
            return;
        }
        for (int i = f.Refs.Count - 1; i >= 0; i--)
        {
            int poc = f.Refs[i].Poc;
            bool used = Array.IndexOf(gop.RefNeg, f.Poc - poc) >= 0 || Array.IndexOf(gop.RefPos, poc - f.Poc) >= 0;
            if (poc < f.IrapPoc && f.IrapPoc < f.Poc) used = false;
            if (_cfg.IntraPeriod > 0 && poc < f.IrapPoc - _cfg.IntraPeriod) used = false;
            if (!used) f.Refs.RemoveAt(i);
        }
    }

    /// <summary>kvz_encoder_create_ref_lists: L0 has the pictures before this one, L1 those after it, or without reordering the same as L0.</summary>
    private void CreateReferenceLists(FrameState f)
    {
        byte[] l0 = f.RefLists[0], l1 = f.RefLists[1];
        int before = 0, after = 0;
        Array.Fill(l0, (byte)255);
        Array.Fill(l1, (byte)255);
        for (int i = 0; i < f.Refs.Count; i++)
        {
            int poc = f.Refs[i].Poc;
            if (poc < f.Poc) Insert(f.Refs, l0, before++, i, false);
            else if (poc > f.Poc) Insert(f.Refs, l1, after++, i, true);
        }
        f.RefCounts[0] = before;
        f.RefCounts[1] = after;
        if (!_cfg.Bipred || _cfg.GopLength != 0 && !_cfg.LowDelay) return;
        l0.AsSpan(0, before).CopyTo(l1.AsSpan(after));
        f.RefCounts[1] += before;

        static void Insert(ReferenceList refs, byte[] list, int count, int index, bool ascending)
        {
            int poc = refs[index].Poc, j = count;
            for (; j > 0 && (ascending ? poc < refs[list[j - 1]].Poc : poc > refs[list[j - 1]].Poc); j--) list[j] = list[j - 1];
            list[j] = (byte)index;
        }
    }

    // ---- Where to spend bits ----

    /// <summary>init_erp_aqp_roi: rows near the poles of an equirectangular picture are worth less.</summary>
    private void AddSphereWeights(FrameState f)
    {
        int rows = _control.HeightInLcu, width = f.Roi != null ? f.RoiWidth : 1, height = _cfg.Height;
        var roi = new sbyte[rows * width];
        double total = 0.0;
        for (int y = 0; y < height; y++) total += Weight(y, height);
        for (int row = 0; row < rows; row++)
        {
            int start = row * 64, count = Math.Min(64, height - start);
            double weight = 0.0;
            for (int y = start; y < start + count; y++) weight += Weight(y, height);
            weight = weight * height / (total * count);
            int delta = (int)Math.Round(-3.0 * Math.Log2(weight), MidpointRounding.AwayFromZero);
            for (int x = 0; x < width; x++)
                roi[row * width + x] = (sbyte)(f.Roi != null ? Math.Clamp(f.Roi[row * f.RoiHeight / rows * width + x] + delta, -51, 51) : delta);
        }
        (f.Roi, f.RoiWidth, f.RoiHeight) = (roi, width, rows);

        static double Weight(int y, int h) => Math.Cos((y - 0.5 * h + 0.5) * (Math.PI / h));
    }

    /// <summary>Variance adaptive quantisation: the QP offset of a CTU depends on its variance and that of the picture.</summary>
    private void FindVarianceOffsets(FrameState f)
    {
        Picture source = f.Source!;
        double strength = _cfg.Vaq * 0.1, all = 0;
        for (int plane = 0; plane < 3; plane++)
            all += Pixels.Variance(source.Plane(plane).AsSpan(0, source.PlaneStride(plane) * source.PlaneHeight(plane)));
        for (int id = 0; id < _control.LcuCount; id++)
        {
            double variance = 0;
            for (int plane = 0; plane < 3; plane++)
            {
                int size = plane == 0 ? 64 : 32, x0 = id % _control.WidthInLcu * size, y0 = id / _control.WidthInLcu * size, stride = source.PlaneStride(plane);
                byte[] pixels = source.Plane(plane);
                int width = Math.Min(size, stride - x0), rows = source.PlaneHeight(plane);
                for (int y = 0; y < size; y++)
                {
                    int row = Math.Min(y0 + y, rows - 1) * stride + x0;
                    Span<byte> line = _varianceBlock.AsSpan(y * size, size);
                    pixels.AsSpan(row, width).CopyTo(line);
                    line[width..].Fill(pixels[row + width - 1]);
                }
                variance += Pixels.Variance(_varianceBlock.AsSpan(0, size * size));
            }
            f.AqOffsets[id] = strength * (Math.Log(variance) - Math.Log(all));
        }
    }
}

/// <summary>Reads a file with QP offsets, one map per frame: width, height and the values, as text or as binary numbers.</summary>
internal sealed class RoiReader(string file, bool binary)
{
    private readonly byte[] _data = File.ReadAllBytes(file);
    private int _position;

    public (sbyte[] Offsets, int Width, int Height) Read()
    {
        if (!binary) SkipSpace();
        // Starts again after the last map.
        if (_position >= _data.Length) _position = 0;
        int width = binary ? Binary() : Text(), height = binary ? Binary() : Text();
        if (width is <= 0 or > 10000 || height is <= 0 or > 10000) throw Invalid($"Invalid ROI size: {width}x{height}.");
        var offsets = new sbyte[width * height];
        for (int i = 0; i < offsets.Length; i++)
        {
            if (binary && _position >= _data.Length) throw Invalid("Reading ROI file failed.");
            offsets[i] = binary ? (sbyte)_data[_position++] : (sbyte)Math.Clamp(Text(), -51, 51);
        }
        return (offsets, width, height);
    }

    private static SharpFFException Invalid(string message) => new(ErrorCode.InvalidData, message);

    private void SkipSpace()
    {
        while (_position < _data.Length && char.IsWhiteSpace((char)_data[_position])) _position++;
    }

    private int Text()
    {
        SkipSpace();
        int start = _position;
        while (_position < _data.Length && (char.IsAsciiDigit((char)_data[_position]) || _position == start && _data[_position] is (byte)'-' or (byte)'+')) _position++;
        if (!int.TryParse(_data.AsSpan(start, _position - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value)) throw Invalid("Reading ROI file failed.");
        return value;
    }

    private int Binary()
    {
        if (_position + 4 > _data.Length) throw Invalid("Failed to read ROI size.");
        _position += 4;
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(_position - 4));
    }
}
