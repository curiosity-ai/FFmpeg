// Port of the GeoTIFF part of libavcodec/tiff.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>Names and values of GeoTIFF keys; the tables are in TiffGeoTables.g.cs.</summary>
internal static partial class TiffGeo
{
    public const int Doubles = 34736, Ascii = 34737;

    public struct Tag
    {
        public int Key, Type, Count, Offset;
        public string? Value;
    }

    /// <summary>get_geokey_name and get_geokey_type.</summary>
    public static (string? Name, int Type) Name(int key)
    {
        foreach (var (first, keys) in s_keys)
            if (key >= first && key - first < keys.Length) return keys[key - first];
        return (null, -1);
    }

    private static string? At(string[] codes, int first, int value) => value >= first && value - first < codes.Length ? codes[value - first] : null;

    /// <summary>get_geokey_val.</summary>
    public static string? Value(int key, int v)
    {
        if (v == 0) return "undefined";
        if (v == 32767) return "User-Defined";
        return key switch
        {
            1024 => At(s_gtModelType, GtModelTypeFirst, v),
            1025 => At(s_gtRasterType, GtRasterTypeFirst, v),
            2052 or 3076 or 4099 => At(s_linearUnit, LinearUnitFirst, v),
            2054 or 2060 => At(s_angularUnit, AngularUnitFirst, v),
            2048 => At(s_gcsType, GcsTypeFirst, v) ?? At(s_gcseType, GcseTypeFirst, v),
            2050 => At(s_geodeticDatum, GeodeticDatumFirst, v) ?? At(s_geodeticDatumE, GeodeticDatumEFirst, v),
            2056 => At(s_ellipsoid, EllipsoidFirst, v),
            2051 => At(s_primeMeridian, PrimeMeridianFirst, v),
            3072 => s_projCsType.GetValueOrDefault(v),
            3074 => s_projection.GetValueOrDefault(v),
            3075 => At(s_coordTrans, CoordTransFirst, v),
            4096 => At(s_vertCs, VertCsFirst, v) ?? At(s_orthoVertCs, OrthoVertCsFirst, v),
            _ => null,
        };
    }
}

internal sealed partial class TiffDecoder
{
    private TiffGeo.Tag[] _geo = [];

    private static string Text(ReadOnlySpan<byte> s)
    {
        int end = s.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? s : s[..end]);
    }

    private void ReadGeoDirectory(ref Reader gb, uint type, uint count)
    {
        if (_geo.Length != 0) throw SharpFFException.NotSupported("Multiple geo key directories");
        if (!AddTag(ref gb, "GeoTIFF_Version", type, 1) || !AddTag(ref gb, "GeoTIFF_Key_Revision", type, 2, ".")) return;
        uint n = Math.Min(gb.U16(), count / 4 - 1);
        if (n == 0 || gb.Left < n * 8) throw SharpFFException.InvalidData("GeoTIFF key directory");
        _geo = new TiffGeo.Tag[n];
        foreach (ref var t in _geo.AsSpan())
        {
            (t.Key, t.Type, t.Count) = ((int)gb.U16(), (int)gb.U16(), (int)gb.U16());
            int v = (int)gb.U16();
            if (t.Type == 0) t.Value = TiffGeo.Value(t.Key, v) ?? $"Unknown-{v}"; else t.Offset = v;
        }
    }

    private void ReadGeoValues(ref Reader gb, int type, uint count)
    {
        bool text = type == TiffGeo.Ascii;
        if (!text && (count >= int.MaxValue / 8 || gb.Left < count * 8)) throw SharpFFException.InvalidData("GeoTIFF parameters");
        int start = gb.Pos;
        foreach (ref var t in _geo.AsSpan())
        {
            if (t.Type != type) continue;
            if (t.Count == 0 || t.Offset + t.Count > count) { Log.Warn($"Invalid GeoTIFF key {t.Key}"); continue; }
            if (text)
            {
                gb.Seek((uint)(start + t.Offset));
                if (gb.Left < t.Count || t.Value is not null) throw SharpFFException.InvalidData("GeoTIFF text");
                t.Value = Text(gb.Data.Slice(gb.Pos, t.Count - 1)); // the last byte is the delimiter "|"
                continue;
            }
            if (t.Value is not null) { Log.Warn($"Duplicate GeoTIFF key {t.Key}"); continue; }
            gb.Pos = start + 8 * t.Offset;
            var sb = new StringBuilder();
            for (int i = 0; i < t.Count; i++) sb.Append(i > 0 ? ", " : "").Append(Exif.ShortReal(gb.Double()));
            t.Value = sb.ToString();
        }
    }

    private void AddGeoTags()
    {
        foreach (var t in _geo)
        {
            var (name, type) = TiffGeo.Name(t.Key);
            if (name is null) Log.Warn($"Unknown or unsupported GeoTIFF key {t.Key}");
            else if (type != t.Type) Log.Warn($"Type of GeoTIFF key {t.Key} is wrong");
            else if (t.Value is null) _tags?.Remove(name);
            else (_tags ??= [])[name] = t.Value;
        }
    }
}
