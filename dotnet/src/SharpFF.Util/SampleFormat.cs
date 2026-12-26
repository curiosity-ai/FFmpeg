// Port of libavutil/samplefmt.{c,h} (LGPL-2.1-or-later).
namespace SharpFF.Util;

/// <summary>AVSampleFormat; values identical to C.</summary>
public enum SampleFormat { None = -1, U8, S16, S32, Flt, Dbl, U8P, S16P, S32P, FltP, DblP, S64, S64P, Dsd }

public static class SampleFormats
{
    private static readonly string[] s_names = ["u8", "s16", "s32", "flt", "dbl", "u8p", "s16p", "s32p", "fltp", "dblp", "s64", "s64p", "dsd"];

    extension(SampleFormat f)
    {
        public string Name => (uint)f < (uint)s_names.Length ? s_names[(int)f] : "none";
        public bool IsPlanar => f is SampleFormat.U8P or SampleFormat.S16P or SampleFormat.S32P or SampleFormat.FltP or SampleFormat.DblP or SampleFormat.S64P;
        public int BytesPerSample => f switch
        {
            SampleFormat.U8 or SampleFormat.U8P or SampleFormat.Dsd => 1,
            SampleFormat.S16 or SampleFormat.S16P => 2,
            SampleFormat.S32 or SampleFormat.S32P or SampleFormat.Flt or SampleFormat.FltP => 4,
            SampleFormat.Dbl or SampleFormat.DblP or SampleFormat.S64 or SampleFormat.S64P => 8,
            _ => 0,
        };
        public SampleFormat ToPacked() => f switch
        {
            SampleFormat.U8P => SampleFormat.U8, SampleFormat.S16P => SampleFormat.S16, SampleFormat.S32P => SampleFormat.S32,
            SampleFormat.FltP => SampleFormat.Flt, SampleFormat.DblP => SampleFormat.Dbl, SampleFormat.S64P => SampleFormat.S64, _ => f,
        };
        public SampleFormat ToPlanar() => f switch
        {
            SampleFormat.U8 => SampleFormat.U8P, SampleFormat.S16 => SampleFormat.S16P, SampleFormat.S32 => SampleFormat.S32P,
            SampleFormat.Flt => SampleFormat.FltP, SampleFormat.Dbl => SampleFormat.DblP, SampleFormat.S64 => SampleFormat.S64P, _ => f,
        };
    }

    public static SampleFormat FromName(string name) => (SampleFormat)Array.IndexOf(s_names, name);
}
