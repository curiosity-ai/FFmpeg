// Port of the parts of libavutil/dict.c that decide the order of the entries (LGPL-2.1-or-later).
namespace SharpFF.Format;

/// <summary>AVDictionary on a Dictionary: case-insensitive keys, and the last entry takes the place of a removed one.</summary>
public static class Meta
{
    /// <summary>av_dict_get.</summary>
    public static string? Get(Dictionary<string, string> d, string key) => Find(d, key) is { } k ? d[k] : null;

    private static string? Find(Dictionary<string, string> d, string key)
    {
        foreach (var k in d.Keys) if (k.Equals(key, StringComparison.OrdinalIgnoreCase)) return k;
        return null;
    }

    /// <summary>av_dict_set.</summary>
    public static void Set(Dictionary<string, string> d, string key, string value, bool append = false, bool overwrite = true)
    {
        if (Find(d, key) is { } old)
        {
            if (!overwrite) return;
            if (append) value = d[old] + value;
            Remove(d, old);
        }
        d.Add(key, value);
    }

    /// <summary>av_dict_set with a null value.</summary>
    public static void Remove(Dictionary<string, string> d, string key)
    {
        if (Find(d, key) is not { } old) return;
        var all = d.ToList();
        all[all.FindIndex(e => e.Key == old)] = all[^1];
        all.RemoveAt(all.Count - 1);
        d.Clear();
        foreach (var (k, v) in all) d.Add(k, v);
    }
}
