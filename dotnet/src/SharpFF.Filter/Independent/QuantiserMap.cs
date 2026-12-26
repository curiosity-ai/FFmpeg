// The quantisers of a decoded frame, for the deblocking filters. Independent implementation (LGPL-2.1-or-later), not derived from a GPL file of FFmpeg.
// Sources: libavutil/video_enc_params.h (LGPL) for the layout of the side data; the scale was measured (dotnet/licences/independent-filters.md).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>One quantiser per macroblock, from the side data that decoders attach with "-export_side_data venc_params".</summary>
internal sealed class QuantiserMap(int width, int height)
{
    private const int HeaderSize = 64, H264 = 1, Mpeg2 = 2;
    private readonly int _columns = (width + 15) >> 4, _rows = (height + 15) >> 4;
    private byte[] _values = [];

    /// <summary>False when nothing is known about the quantisers.</summary>
    public bool Known { get; private set; }

    /// <summary>
    /// Reads the quantisers of a frame. Those of B frames are often larger, which makes the strength of the filter flicker: without
    /// <paramref name="bFrames"/> the ones of the last other frame are used for them.
    /// </summary>
    public bool Update(Frame f, bool bFrames)
    {
        if (f.PictureType == PictureType.B && !bFrames) return Known;
        Known = false;
        if (f.SideData?.Find(static s => s.Type == VideoEncodingParameters.SideDataType)?.Data is not { } d) return false;
        int blocks = BinaryPrimitives.ReadInt32LittleEndian(d), type = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(24)), all = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(28));
        if (type is not (Mpeg2 or H264)) throw SharpFFException.NotSupported($"The filter cannot use quantisers of type {type}");
        if (blocks != 0 && blocks != _columns * _rows) throw SharpFFException.NotSupported("The filter needs one quantiser for each macroblock");
        if (_values.Length == 0) _values = new byte[_columns * _rows];
        for (int i = 0; i < _values.Length; i++)
        {
            int q = all + (blocks == 0 ? 0 : VideoEncodingParameters.Delta(d, i));
            _values[i] = (byte)Math.Clamp(type == Mpeg2 ? q >> 1 : q, 0, 255);
        }
        return Known = true;
    }

    /// <summary>The quantiser at luma sample (x, y); positions beyond the picture take the nearest one.</summary>
    public int At(int x, int y) => Math.Max(1, (int)_values[Math.Min(y >> 4, _rows - 1) * _columns + Math.Min(x >> 4, _columns - 1)]);

    /// <summary>The mean quantiser of the picture, rounded.</summary>
    public int Average()
    {
        long sum = 0;
        foreach (byte v in _values) sum += v;
        return (int)((sum + _values.Length / 2) / _values.Length);
    }
}
