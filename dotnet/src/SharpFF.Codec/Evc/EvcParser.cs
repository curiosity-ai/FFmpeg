// Port of libavcodec/evc_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Evc;

/// <summary>Always gets whole access units.</summary>
internal sealed class EvcParser : Parser
{
    private readonly EvcUnits _units = new();
    private byte[] _extraData = [];
    private bool _extraDataParsed;

    public EvcParser() => PictureType = PictureType.None;

    public override void Configure(CodecParameters par)
    {
        if (!_extraDataParsed) _extraData = par.ExtraData;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = ReadUnits(input) ? input : default;
        return input.Length;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame) => ReadUnits(frame);

    /// <summary>parse_nal_units.</summary>
    private bool ReadUnits(ReadOnlySpan<byte> d)
    {
        IsKey = false;
        try
        {
            if (_extraData.Length > 0 && !_extraDataParsed)
            {
                _extraDataParsed = true;
                try { ReadExtraData(_extraData); }
                catch (SharpFFException) { }
            }
            while (!d.IsEmpty)
            {
                if (d.Length < EvcNal.LengthSize) return false;
                uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
                if (size == 0 || size > d.Length - EvcNal.LengthSize) return false;
                Unit(d.Slice(EvcNal.LengthSize, (int)size));
                d = d[(int)(EvcNal.LengthSize + size)..];
            }
            return true;
        }
        catch (SharpFFException)
        {
            return false;
        }
    }

    private void Unit(ReadOnlySpan<byte> unit)
    {
        int type = _units.Read(unit);
        if (type is not (EvcNal.Idr or EvcNal.NonIdr)) return;
        var s = _units.Sps!;
        Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Evc };
        (Par.Width, Par.Height) = ((int)(s.Width - s.CropLeft - s.CropRight), (int)(s.Height - s.CropTop - s.CropBottom));
        PictureType = _units.SliceType switch { 0 => PictureType.B, 1 => PictureType.P, 2 => PictureType.I, _ => PictureType.None };
        Par.Profile = s.Profile;
        if (!s.Timing) Par.FrameRate = new(0, 1);
        else if (s.UnitsInTick != 0 && s.TimeScale != 0) Par.FrameRate = Rational.Reduce(s.TimeScale, s.UnitsInTick, 1 << 30);
        IsKey = type == EvcNal.Idr;
    }

    /// <summary>evcC (decode_extradata).</summary>
    private void ReadExtraData(ReadOnlySpan<byte> d)
    {
        if (d[0] != 1 || d.Length < 18 || (d[16] & 3) == 2) return;
        int arrays = d[17];
        d = d[18..];
        for (int i = 0; i < arrays && d.Length >= 3; i++)
        {
            int type = d[0] & 0x3f, count = BinaryPrimitives.ReadUInt16BigEndian(d[1..]);
            d = d[3..];
            for (int j = 0; j < count && d.Length >= 2; j++)
            {
                int size = BinaryPrimitives.ReadUInt16BigEndian(d);
                if (size > d.Length - 2) return;
                if (type is EvcNal.Sps or EvcNal.Pps or EvcNal.Aps or EvcNal.Sei) Unit(d.Slice(2, size));
                d = d[(2 + size)..];
            }
        }
    }
}
