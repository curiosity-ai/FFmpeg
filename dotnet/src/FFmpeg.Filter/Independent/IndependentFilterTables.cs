namespace FFmpeg.Filter;

/// <summary>
/// Options of filters that FFmpeg has under the GPL and that are implemented here without that code. The text follows doc/filters.texi and the
/// output of "ffmpeg -h filter=NAME", in the format described in FilterTables.g.cs. See dotnet/licences/independent-filters.md.
/// </summary>
internal static class IndependentFilterTables
{
    public const string Filters = """
cover_rect		0 12	cover,,6,,0,0,,	mode,,2,,0,1,mode,1	:mode,cover,0	:mode,blur,1
find_rect		0 12	object,,6,,0,0,,	threshold,,4,,0,1,,0.5	mipmaps,,2,,1,5,,3	xmin,,2,,0,2147483647,,0	ymin,,2,,0,2147483647,,0	xmax,,2,,0,2147483647,,2147483647	ymax,,2,,0,2147483647,,2147483647	discard,,18,,0,1,,0
fspp	g	0 4 5 6 7 8 12 13 14 31 32 71	quality,,2,,4,5,,4	qp,,2,,0,64,,0	strength,,2,,-15,32,,0	use_bframe_qp,,18,,0,1,,0
hqdn3d	i	0 4 5 6 7 12 13 14 31 32 45 47 49 60 62 64 66 68 70 123 125 127 129 131 133 151 153	luma_spatial,,5,T,0,1.7976931348623157e+308,,0	chroma_spatial,,5,T,0,1.7976931348623157e+308,,0	luma_tmp,,5,T,0,1.7976931348623157e+308,,0	chroma_tmp,,5,T,0,1.7976931348623157e+308,,0
kerndeint		0 1 25 26 27 28 118 119 120 121	thresh,,2,,0,255,,10	map,,18,,0,1,,0	order,,18,,0,1,,0	sharp,,18,,0,1,,0	twoway,,18,,0,1,,0
mcdeint		0 5	mode,,2,,0,3,mode,0	parity,,2,,-1,1,parity,1	qp,,2,,-2147483648,2147483647,,1	:mode,fast,0	:mode,medium,1	:mode,slow,2	:mode,extra_slow,3	:parity,tff,0	:parity,bff,1
mpdecimate		0 4 5 6 7 12 13 14 31 32 33 45 47 49 60 62 64 66 68 70 71 73 75 77 78 79 81 83 85 87 89 91 93 95 97 123 125 127 129 131 133 135 137 151 153 185 187	max,,2,,-2147483648,2147483647,,0	keep,,2,,0,2147483647,,0	hi,,2,,-2147483648,2147483647,,768	lo,,2,,-2147483648,2147483647,,320	frac,,4,,0,1,,0.33	mode,,2,,0,1,,0	min,,2,,1,2147483647,,1
owdenoise	g	0 4 5 6 7 31 33 45 47 49 60 62 64 66 68 70 78 79 123 125 127 129 131 133 151 153	depth,,2,,8,16,,8	luma_strength,,5,,0,1000,,1	ls,luma_strength,5,,0,1000,,1	chroma_strength,,5,,0,1000,,1	cs,chroma_strength,5,,0,1000,,1
pp7	g	0 4 5 6 7 8 12 13 14 31 32 71	qp,,2,,0,64,,0	mode,,2,,0,2,mode,2	:mode,hard,0	:mode,soft,1	:mode,medium,2
pullup		0 4 5 6 7 8 12 13 14 31 32 138	jl,,2,,0,2147483647,,1	jr,,2,,0,2147483647,,1	jt,,2,,1,2147483647,,4	jb,,2,,1,2147483647,,4	sb,,18,,0,1,,0	mp,,2,,0,2,mp,0	:mp,y,0	:mp,u,1	:mp,v,2
sab	g	0 4 5 6 7	luma_radius,,4,,0.1,4,,1	lr,luma_radius,4,,0.1,4,,1	luma_pre_filter_radius,,4,,0.1,2,,1	lpfr,luma_pre_filter_radius,4,,0.1,2,,1	luma_strength,,4,,0.1,100,,1	ls,luma_strength,4,,0.1,100,,1	chroma_radius,,4,,-0.9,4,,-0.9	cr,chroma_radius,4,,-0.9,4,,-0.9	chroma_pre_filter_radius,,4,,-0.9,2,,-0.9	cpfr,chroma_pre_filter_radius,4,,-0.9,2,,-0.9	chroma_strength,,4,,-0.9,100,,-0.9	cs,chroma_strength,4,,-0.9,100,,-0.9
smartblur	g	0 4 5 6 7 8 31 33 78 79	luma_radius,,4,,0.1,5,,1	lr,luma_radius,4,,0.1,5,,1	luma_strength,,4,,-1,1,,1	ls,luma_strength,4,,-1,1,,1	luma_threshold,,2,,-30,30,,0	lt,luma_threshold,2,,-30,30,,0	chroma_radius,,4,,-0.9,5,,-0.9	cr,chroma_radius,4,,-0.9,5,,-0.9	chroma_strength,,4,,-2,1,,-2	cs,chroma_strength,4,,-2,1,,-2	chroma_threshold,,2,,-31,30,,-31	ct,chroma_threshold,2,,-31,30,,-31	alpha_radius,,4,,-0.9,5,,-0.9	ar,alpha_radius,4,,-0.9,5,,-0.9	alpha_strength,,4,,-2,1,,-2	as,alpha_strength,4,,-2,1,,-2	alpha_threshold,,2,,-31,30,,-31	at,alpha_threshold,2,,-31,30,,-31
spp	g	0 4 5 6 7 8 12 13 14 31 32 60 62 64 66 68 70 71 73 75	quality,,2,T,0,6,,3	qp,,2,,0,63,,0	mode,,2,,0,1,mode,0	use_bframe_qp,,18,,0,1,,0	:mode,hard,0	:mode,soft,1
uspp	g	0 5 6 8 12 14	quality,,2,,0,8,,3	qp,,2,,0,63,,0	use_bframe_qp,,18,,0,1,,0	codec,,6,,0,0,,snow
vaguedenoiser	g	0 4 5 6 7 8 12 13 14 30 31 32 33 45 47 49 60 62 64 66 68 70 71 73 75 77 78 79 81 83 85 87 89 91 93 95 97 111 113 123 125 127 129 131 133 135 137 138 151 153 161 163 166 168 173 181 185 187	threshold,,4,,0,1.7976931348623157e+308,,2	method,,2,,0,2,method,2	nsteps,,2,,1,32,,6	percent,,4,,0,100,,85	planes,,2,,0,15,,15	type,,2,,0,1,type,0	:method,hard,0	:method,soft,1	:method,garrote,2	:type,universal,0	:type,bayes,1
""";
}
