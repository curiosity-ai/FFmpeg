namespace FFmpeg.Filter;

/// <summary>
/// Options of filters that FFmpeg has under the GPL and that are implemented here without that code. The text follows doc/filters.texi and the
/// output of "ffmpeg -h filter=NAME", in the format described in FilterTables.g.cs. See dotnet/licences/independent-filters.md.
/// </summary>
internal static class IndependentFilterTables
{
    public const string Filters = """
hqdn3d	i	0 4 5 6 7 12 13 14 31 32 45 47 49 60 62 64 66 68 70 123 125 127 129 131 133 151 153	luma_spatial,,5,T,0,1.7976931348623157e+308,,0	chroma_spatial,,5,T,0,1.7976931348623157e+308,,0	luma_tmp,,5,T,0,1.7976931348623157e+308,,0	chroma_tmp,,5,T,0,1.7976931348623157e+308,,0
mpdecimate		0 4 5 6 7 12 13 14 31 32 33 45 47 49 60 62 64 66 68 70 71 73 75 77 78 79 81 83 85 87 89 91 93 95 97 123 125 127 129 131 133 135 137 151 153 185 187	max,,2,,-2147483648,2147483647,,0	keep,,2,,0,2147483647,,0	hi,,2,,-2147483648,2147483647,,768	lo,,2,,-2147483648,2147483647,,320	frac,,4,,0,1,,0.33	mode,,2,,0,1,,0	min,,2,,1,2147483647,,1
""";
}
