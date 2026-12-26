// Port of the AV_EF_* flags of libavcodec/defs.h and the err_detect option of libavcodec/options_table.h (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>The -err_detect flags. A decoder that is not told anything conceals or ignores what it can.</summary>
[Flags]
public enum ErrorDetection
{
    None = 0,
    /// <summary>Verify embedded CRCs.</summary>
    CrcCheck = 1,
    /// <summary>Detect deviations from the bitstream specification.</summary>
    Bitstream = 2,
    /// <summary>Detect improper bitstream length.</summary>
    Buffer = 4,
    /// <summary>Refuse the packet on errors that are concealed otherwise.</summary>
    Explode = 8,
    IgnoreErrors = 1 << 15,
    Careful = 1 << 16,
    Compliant = 1 << 17,
    Aggressive = 1 << 18,
}

public static class ErrorDetectionOption
{
    /// <summary>The value of the option err_detect: names or numbers with + and - between them; a leading sign changes the default.</summary>
    public static ErrorDetection Get(CodecOptions options, ErrorDetection def)
    {
        if (!options.TryGetValue("err_detect", out var s)) return def;
        var r = s.Length > 0 && s[0] is '+' or '-' ? def : ErrorDetection.None;
        for (int i = 0; i < s.Length;)
        {
            bool remove = s[i] == '-';
            if (s[i] is '+' or '-') i++;
            int end = i;
            while (end < s.Length && s[end] is not ('+' or '-')) end++;
            var f = s[i..end] switch
            {
                "crccheck" => ErrorDetection.CrcCheck,
                "bitstream" => ErrorDetection.Bitstream,
                "buffer" => ErrorDetection.Buffer,
                "explode" => ErrorDetection.Explode,
                "ignore_err" => ErrorDetection.IgnoreErrors,
                "careful" => ErrorDetection.Careful,
                "compliant" => ErrorDetection.Compliant | ErrorDetection.Careful,
                "aggressive" => ErrorDetection.Aggressive | ErrorDetection.Compliant | ErrorDetection.Careful,
                var n when int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) => (ErrorDetection)v,
                var n => throw SharpFFException.InvalidArgument($"Unable to parse \"err_detect\" option value \"{n}\""),
            };
            r = remove ? r & ~f : r | f;
            i = end;
        }
        return r;
    }
}
