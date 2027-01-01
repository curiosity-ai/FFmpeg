// Port of openh264 codec/encoder/core/src/{encoder_ext,encoder,nal_encap,wels_preprocess,ref_list_mgr_svc}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using SharpFF.Util;

namespace SharpFF.Codec.OpenH264;

/// <summary>Whether the source differs a lot from the picture before.</summary>
internal enum SceneChange
{
    None, Medium, Large,
}

/// <summary>What became of an input picture.</summary>
internal enum FrameResult
{
    Skipped, Predicted, Idr,
}

/// <summary>Codes one picture after the other into NAL units with start codes.</summary>
internal sealed partial class FrameEncoder
{
    private const int NalSlice = 1, NalIdr = 5, NalSequence = 7, NalPicture = 8;
    /// <summary>The first pictures after an IDR picture do not start a new scene.</summary>
    private const int SceneDelay = 16;

    private readonly Settings _s;
    private readonly Mb[] _mbs;
    private readonly RateControl _rate;
    private readonly Analysis _analysis;
    private readonly MbEncoder _encoder;
    private readonly List<Slice> _slices = [];
    private readonly MbCache _cache = new();

    private Picture _source, _lastSource, _rec, _reference;
    private bool _forceIdr = true;
    private int _frameIndex, _frameNum, _idrId;
    private long _time = -1;

    /// <summary>Space the reference has for the picture before (raw bits) and after adding emulation prevention bytes.</summary>
    private readonly int _capacity;
    private readonly byte[] _raw, _output;
    private int _rawPosition, _size, _headerSize;

    public FrameEncoder(Settings settings)
    {
        _s = settings;
        int width = settings.MbWidth, height = settings.MbHeight;
        _mbs = new Mb[width * height];
        for (int i = 0; i < _mbs.Length; i++) _mbs[i] = new() { Index = i, X = i % width, Y = i / width };
        _source = new(width * 16, height * 16);
        _lastSource = new(width * 16, height * 16);
        _rec = new(width * 16, height * 16);
        _reference = new(width * 16, height * 16);
        _rate = new(settings);
        _analysis = new(settings);
        _encoder = new(settings, _cache, _mbs, _rec, _analysis);

        const int messages = 128, sequence = 32, pictures = 2 * 16, largestMbs = 800;
        _capacity = messages + sequence + pictures + ((3 * _mbs.Length * 128 + largestMbs + 3) & ~3);
        // CABAC is not stopped at the limit, only the finished slice is refused.
        _raw = new byte[_capacity * 2 + 4096];
        _output = new byte[_capacity];
    }

    /// <summary>The coded picture. An IDR picture starts with <see cref="HeaderSize"/> bytes of parameter sets.</summary>
    public ReadOnlySpan<byte> Output => _output.AsSpan(0, _size);
    public int HeaderSize => _headerSize;

    /// <summary>Makes the next picture an IDR picture.</summary>
    public void ForceIdr()
    {
        _forceIdr = true;
        _rate.RestartWindow();
    }

    /// <summary>Writes only the parameter sets.</summary>
    public ReadOnlySpan<byte> EncodeHeaders()
    {
        _rawPosition = _size = 0;
        WriteHeaders();
        return Output;
    }

    /// <param name="frame">8 bit 4:2:0.</param>
    public FrameResult Encode(Frame frame)
    {
        _time = _time < 0 ? 0 : _time + (int)(1000.0 / _s.FrameRate);
        bool idr = _forceIdr || (_s.Parameters.IntraPeriod != 0 && 1 + (uint)_frameIndex >= _s.Parameters.IntraPeriod);
        Load(frame);
        if (!idr && _analysis.IsSceneChange(_source, _lastSource) && _frameIndex >= SceneDelay) idr = true;
        _rate.UpdateWindow(_time);
        _rawPosition = _size = _headerSize = 0;
        if (_rate.ShouldSkip(_time) && !idr)
        {
            _rate.Skipped();
            return FrameResult.Skipped;
        }

        if (idr)
        {
            WriteHeaders();
            _headerSize = _size;
            _idrId = _idrId < 65535 ? _idrId + 1 : 0;
            _frameNum = _frameIndex = 0;
            _forceIdr = false;
        }
        else
        {
            _frameIndex++;
            _frameNum = (_frameNum + 1) & ((1 << ParameterSets.FrameNumBits) - 1);
            _analysis.Compare(_source, _lastSource);
        }
        _source.IsIntra = _rec.IsIntra = idr;
        _analysis.Measure(_rate, _source, idr, _reference.MbTypes);
        _rate.StartPicture(idr, SceneChange.None, _time);
        _encoder.StartPicture(_source, _rec, _reference, _lastSource);

        int slices = EncodeSlices(idr);
        if (_s.Parameters.LoopFilter) LoopFilter.Run(_rec, _mbs, _s.MbWidth);
        _rate.EndPicture(idr, _slices, slices, _size - _headerSize);
        _rec.ExtendBorders();
        (_rec, _reference) = (_reference, _rec);
        (_source, _lastSource) = (_lastSource, _source);
        return idr ? FrameResult.Idr : FrameResult.Predicted;
    }

    /// <summary>Copies the picture and fills it up to whole macroblocks: with black, not with the edge pixels.</summary>
    private void Load(Frame frame)
    {
        int width = _s.Parameters.Width & ~1, height = _s.Parameters.Height & ~1;
        LoadPlane(frame, 0, _source.Y, _source.Stride, width, height, _source.Width, _source.Height, 0);
        LoadPlane(frame, 1, _source.U, _source.StrideUv, width >> 1, height >> 1, _source.Width >> 1, _source.Height >> 1, 128);
        LoadPlane(frame, 2, _source.V, _source.StrideUv, width >> 1, height >> 1, _source.Width >> 1, _source.Height >> 1, 128);
    }

    private void LoadPlane(Frame frame, int plane, int to, int stride, int width, int height, int fullWidth, int fullHeight, byte fill)
    {
        for (int y = 0; y < fullHeight; y++, to += stride)
        {
            var row = _source.Data.AsSpan(to, fullWidth);
            if (y >= height)
            {
                row.Fill(fill);
                continue;
            }
            frame.Row(plane, y, width).CopyTo(row);
            if (width < fullWidth) row[width..].Fill(fill);
        }
    }

    private void WriteHeaders()
    {
        var bits = new BitWriter(_raw, _rawPosition);
        ParameterSets.WriteSequence(ref bits, _s);
        AddNal(NalSequence, bits.Position);
        bits = new BitWriter(_raw, _rawPosition);
        ParameterSets.WritePicture(ref bits, _s);
        AddNal(NalPicture, bits.Position);
    }

    /// <summary>Appends the raw bytes up to <paramref name="end"/> to the output.</summary>
    private void AddNal(int type, int end)
    {
        ReadOnlySpan<byte> payload = _raw.AsSpan(_rawPosition, end - _rawPosition);
        int needed = payload.Length + 5;
        // The room the reference asks for.
        if (_capacity - _size < needed + (needed >> 1)) throw new SharpFFException(ErrorCode.Unknown, "EncodeFrame failed: the coded picture is too large");
        var to = _output.AsSpan(_size);
        ReadOnlySpan<byte> start = [0, 0, 0, 1, (byte)(3 << 5 | type)];
        start.CopyTo(to);
        to = to[start.Length..];
        while (true)
        {
            int i = payload.IndexOf<byte>([0, 0]);
            if (i < 0 || i + 2 >= payload.Length) break;
            payload[..(i + 2)].CopyTo(to);
            to = to[(i + 2)..];
            payload = payload[(i + 2)..];
            if (payload[0] > 3) continue;
            to[0] = 3;
            to = to[1..];
        }
        payload.CopyTo(to);
        _size = _output.Length - to.Length + payload.Length;
        _rawPosition = end;
    }
}
