// Port of libavfilter/af_ashowinfo.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class AudioShowInfoFilter : Filter
{
    private readonly StringBuilder _s = new();

    public AudioShowInfoFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);
    protected internal override bool MetadataOnly => true;

    protected override void OnFrame(int pad, Frame f)
    {
        uint sum = 0;
        _s.Clear();
        for (int i = 0; i < f.PlaneCount; i++)
        {
            var d = f.AudioData(i);
            uint c = Adler32.Update(0, d);
            sum = i == 0 ? c : Adler32.Update(sum, d);
            _s.Append(CultureInfo.InvariantCulture, $"{c:X8} ");
        }
        Info($"n:{In.FrameCount} pts:{CFormat.Timestamp(f.Pts)} pts_time:{CFormat.Time(f.Pts, In.TimeBase)} fmt:{f.SampleFormat.Name} channels:{f.ChannelLayout.Channels} " +
            $"chlayout:{f.ChannelLayout} rate:{f.SampleRate} nb_samples:{f.SampleCount} checksum:{sum:X8} plane_checksums: [ {_s}]");
        if (f.SideData is { } l) foreach (var s in l) Info("  side data - " + (s.Type == DownmixInfo.MatrixSideDataType ? DescribeMatrix(s.Data, f.ChannelLayout) : Describe(s)));
        Send(0, f);
    }

    private static string DescribeMatrix(ReadOnlySpan<byte> d, ChannelLayout layout)
    {
        if (DownmixInfo.Matrix(d) is not { } m || m.Length != 2 * layout.Channels) return "downmix matrix: invalid data";
        var s = new StringBuilder("downmix matrix: downmix type - ").Append(BinaryPrimitives.ReadInt32LittleEndian(d) switch { 1 => "Lo/Ro", 2 => "Lt/Rt", _ => "Dolby Pro Logic II" });
        for (int i = 0; i < 2; i++)
        {
            s.Append(i == 0 ? "\n[FL] = { " : ",\n[FR] = { ");
            for (int j = 0; j < layout.Channels; j++) s.Append('.').Append(ChannelLayout.ChannelName(layout.ChannelAt(j))).Append(" = ").Append(CFormat.F(m[i * layout.Channels + j])).Append(", ");
            s.Append('}');
        }
        return s.ToString();
    }

    private static string Describe(SideData s)
    {
        var d = s.Data;
        int I(int at) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(at));
        string D(int at) => CFormat.F(BinaryPrimitives.ReadDoubleLittleEndian(d.AsSpan(at)));
        switch (s.Type)
        {
            case 3: // matrix encoding
                return "matrix encoding: " + (d.Length < 4 ? "invalid data" : I(0) switch
                {
                    0 => "none", 1 => "Dolby Surround", 2 => "Dolby Pro Logic II", 3 => "Dolby Pro Logic IIx", 4 => "Dolby Pro Logic IIz", 5 => "Dolby EX", 6 => "Dolby Headphone", _ => "unknown",
                });
            case 4: // downmix info
                if (d.Length < 48) return "downmix: invalid data";
                return $"downmix: preferred downmix type - {I(0) switch { 1 => "Lo/Ro", 2 => "Lt/Rt", 3 => "Dolby Pro Logic II", _ => "unknown" }}" +
                    $" Mix levels: center {D(8)} ({D(16)} ltrt) - surround {D(24)} ({D(32)} ltrt) - lfe {D(40)}";
            case 5: // replay gain
                if (d.Length < 16) return "replaygain: invalid data";
                string Gain(int at) => I(at) == int.MinValue ? "unknown" : CFormat.F(I(at) / 100000.0f);
                string Peak(int at) => I(at) == 0 ? "unknown" : CFormat.F((uint)I(at) / 100000.0f);
                return $"replaygain: track gain - {Gain(0)}, track peak - {Peak(4)}, album gain - {Gain(8)}, album peak - {Peak(12)}, ";
            case 10: // audio service type
                return "audio service type: " + (d.Length < 4 ? "invalid data" : I(0) switch
                {
                    0 => "Main Audio Service", 1 => "Effects", 2 => "Visually Impaired", 3 => "Hearing Impaired", 4 => "Dialogue", 5 => "Commentary", 6 => "Emergency", 7 => "Voice Over", 8 => "Karaoke",
                    _ => "unknown",
                });
            default: return $"unknown side data type: {s.Type}, size {d.Length} bytes";
        }
    }
}
