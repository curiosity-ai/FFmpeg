// Port of the ISO 639-1 part of libavformat/avlanguage.c (LGPL-2.1-or-later).
using System.Collections.Frozen;
using SharpFF.Format.Mux;

namespace SharpFF.Format.Avi;

/// <summary>ff_convert_lang_to(lang, AV_LANG_ISO639_1).</summary>
internal static class TwoLetterLanguages
{
    /// <summary>Codes in table order; the deprecated ones at the end are accepted but never the result for another code.</summary>
    private const string Codes =
        "aa ab ae af ak am an ar as av ay az ba be bg bh bi bm bn bo br bs ca ce ch co cr cs cu cv cy da de dv dz ee el en " +
        "eo es et eu fa ff fi fj fo fr fy ga gd gl gn gu gv ha he hi ho hr ht hu hy hz ia id ie ig ii ik io is it iu ja jv " +
        "ka kg ki kj kk kl km kn ko kr ks ku kv kw ky la lb lg li ln lo lt lu lv mg mh mi mk ml mn mr ms mt my na nb nd ne " +
        "ng nl nn no nr nv ny oc oj om or os pa pi pl ps pt qu rm rn ro ru rw sa sc sd se sg si sk sl sm sn so sq sr ss st " +
        "su sv sw ta te tg th ti tk tl tn to tr ts tt tw ty ug uk ur uz ve vi vo wa wo xh yi yo za zh zu in iw ji jw mo sh";

    private static readonly FrozenDictionary<string, string> s_map = Build();

    private static FrozenDictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>();
        foreach (string code in Codes.Split(' '))
        {
            map.Add(code, code);
            if (Languages.ToBibliographic(code) is { } three) map.TryAdd(three, code);
        }
        return map.ToFrozenDictionary();
    }

    public static string? Convert(string language) => s_map.GetValueOrDefault(language) ??
        (Languages.ToBibliographic(language) is { } three ? s_map.GetValueOrDefault(three) : null);
}
