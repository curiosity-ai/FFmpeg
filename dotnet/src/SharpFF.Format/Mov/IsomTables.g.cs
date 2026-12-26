// Port of the tables of libavformat/isom.c, isom_tags.c, avlanguage.c and id3v1.c (LGPL-2.1-or-later). Generated from the C sources.
#nullable enable
using SharpFF.Codec;
using SharpFF.Format.Riff;

namespace SharpFF.Format.Mov;

internal static partial class IsomTables
{
    /// <summary>ff_mp4_obj_type.</summary>
    internal static readonly CodecTag[] ObjectTypes =
    [
        new(CodecId.Mov_text, 0x00000008), new(CodecId.Mpeg4, 0x00000020), new(CodecId.H264, 0x00000021), new(CodecId.Hevc, 0x00000023),
        new(CodecId.Vvc, 0x00000033), new(CodecId.Aac, 0x00000040), new(CodecId.Mp4als, 0x00000040), new(CodecId.Mpeg2video, 0x00000061),
        new(CodecId.Mpeg2video, 0x00000060), new(CodecId.Mpeg2video, 0x00000062), new(CodecId.Mpeg2video, 0x00000063), new(CodecId.Mpeg2video, 0x00000064),
        new(CodecId.Mpeg2video, 0x00000065), new(CodecId.Aac, 0x00000066), new(CodecId.Aac, 0x00000067), new(CodecId.Aac, 0x00000068),
        new(CodecId.Mp3, 0x00000069), new(CodecId.Mp2, 0x00000069), new(CodecId.Mpeg1video, 0x0000006A), new(CodecId.Mp3, 0x0000006B),
        new(CodecId.Mjpeg, 0x0000006C), new(CodecId.Png, 0x0000006D), new(CodecId.Jpeg2000, 0x0000006E), new(CodecId.Vc1, 0x000000A3),
        new(CodecId.Dirac, 0x000000A4), new(CodecId.Ac3, 0x000000A5), new(CodecId.Eac3, 0x000000A6), new(CodecId.Dts, 0x000000A9),
        new(CodecId.Opus, 0x000000AD), new(CodecId.Vp9, 0x000000B1), new(CodecId.Tscc2, 0x000000D0), new(CodecId.Evrc, 0x000000D1),
        new(CodecId.Vorbis, 0x000000DD), new(CodecId.Dvd_subtitle, 0x000000E0), new(CodecId.Qcelp, 0x000000E1),
    ];

    /// <summary>ff_codec_movsubtitle_tags.</summary>
    internal static readonly CodecTag[] SubtitleTags =
    [
        new(CodecId.Mov_text, 0x74786574), new(CodecId.Mov_text, 0x67337874), new(CodecId.Eia_608, 0x38303663),
    ];

    /// <summary>ff_codec_movdata_tags.</summary>
    internal static readonly CodecTag[] DataTags =
    [
        new(CodecId.Bin_data, 0x646D7067), new(CodecId.Bin_data, 0x646D6A64), new(CodecId.Bin_data, 0x69676264), new(CodecId.Itut_t35, 0x35337469),
    ];

    /// <summary>ff_codec_movvideo_tags.</summary>
    internal static readonly CodecTag[] VideoTags =
    [
        new(CodecId.Rawvideo, 0x20776172), new(CodecId.Rawvideo, 0x32767579), new(CodecId.Rawvideo, 0x79757632), new(CodecId.Rawvideo, 0x73767579),
        new(CodecId.Rawvideo, 0x38303376), new(CodecId.Rawvideo, 0x38303476), new(CodecId.Rawvideo, 0x30313476), new(CodecId.Rawvideo, 0x3535354C),
        new(CodecId.Rawvideo, 0x3536354C), new(CodecId.Rawvideo, 0x35363542), new(CodecId.Rawvideo, 0x47423432), new(CodecId.Rawvideo, 0x41524742),
        new(CodecId.Rawvideo, 0x41424752), new(CodecId.Rawvideo, 0x52474241), new(CodecId.Rawvideo, 0x67363162), new(CodecId.Rawvideo, 0x72383462),
        new(CodecId.Rawvideo, 0x61343662), new(CodecId.Rawvideo, 0x67627862), new(CodecId.Rawvideo, 0x67727862), new(CodecId.Rawvideo, 0x76797862),
        new(CodecId.Rawvideo, 0x36314F4E), new(CodecId.Rawvideo, 0x4F4F5644), new(CodecId.Rawvideo, 0x30323452), new(CodecId.Rawvideo, 0x31313452),
        new(CodecId.Rawvideo, 0x76636E75), new(CodecId.R10k, 0x6B303152), new(CodecId.R10k, 0x67303152), new(CodecId.R210, 0x30313272),
        new(CodecId.Avui, 0x49555641), new(CodecId.Avrp, 0x70725641), new(CodecId.Avrp, 0x53445553), new(CodecId.V210, 0x30313276),
        new(CodecId.V210, 0x32797862), new(CodecId.Y41p, 0x50313459), new(CodecId.Yuv4, 0x34767579), new(CodecId.Targa_y216, 0x36313259),
        new(CodecId.Mjpeg, 0x6765706A), new(CodecId.Mjpeg, 0x61706A6D), new(CodecId.Mjpeg, 0x4A445641), new(CodecId.Mjpeg, 0x6E525641),
        new(CodecId.Mjpeg, 0x31626D64), new(CodecId.Mjpegb, 0x62706A6D), new(CodecId.Svq1, 0x31515653), new(CodecId.Svq1, 0x31717673),
        new(CodecId.Svq1, 0x69717673), new(CodecId.Svq3, 0x33515653), new(CodecId.Mpeg4, 0x7634706D), new(CodecId.Mpeg4, 0x58564944),
        new(CodecId.Mpeg4, 0x44495658), new(CodecId.Mpeg4, 0x32564933), new(CodecId.H263, 0x33363268), new(CodecId.H263, 0x33363273),
        new(CodecId.Dvvideo, 0x70637664), new(CodecId.Dvvideo, 0x20637664), new(CodecId.Dvvideo, 0x706C7664), new(CodecId.Dvvideo, 0x206C7664),
        new(CodecId.Dvvideo, 0x70707664), new(CodecId.Dvvideo, 0x70357664), new(CodecId.Dvvideo, 0x6E357664), new(CodecId.Dvvideo, 0x76645641),
        new(CodecId.Dvvideo, 0x31645641), new(CodecId.Dvvideo, 0x71687664), new(CodecId.Dvvideo, 0x70687664), new(CodecId.Dvvideo, 0x31687664),
        new(CodecId.Dvvideo, 0x32687664), new(CodecId.Dvvideo, 0x34687664), new(CodecId.Dvvideo, 0x35687664), new(CodecId.Dvvideo, 0x36687664),
        new(CodecId.Dvvideo, 0x33687664), new(CodecId.Vp3, 0x31335056), new(CodecId.Rpza, 0x617A7072), new(CodecId.Cinepak, 0x64697663),
        new(CodecId._8bps, 0x53504238), new(CodecId.Smc, 0x20636D73), new(CodecId.Qtrle, 0x20656C72), new(CodecId.Sgirle, 0x31656C72),
        new(CodecId.Msrle, 0x454C5257), new(CodecId.Qdraw, 0x77726471), new(CodecId.Cdtoons, 0x6B426B51), new(CodecId.Rawvideo, 0x57415257),
        new(CodecId.Vvc, 0x31637676), new(CodecId.Vvc, 0x31697676), new(CodecId.Hevc, 0x31766568), new(CodecId.Hevc, 0x31637668),
        new(CodecId.Hevc, 0x65687664), new(CodecId.H264, 0x31637661), new(CodecId.H264, 0x32637661), new(CodecId.H264, 0x33637661),
        new(CodecId.H264, 0x34637661), new(CodecId.H264, 0x70356961), new(CodecId.H264, 0x71356961), new(CodecId.H264, 0x32356961),
        new(CodecId.H264, 0x33356961), new(CodecId.H264, 0x35356961), new(CodecId.H264, 0x36356961), new(CodecId.H264, 0x70316961),
        new(CodecId.H264, 0x71316961), new(CodecId.H264, 0x32316961), new(CodecId.H264, 0x33316961), new(CodecId.H264, 0x35316961),
        new(CodecId.H264, 0x36316961), new(CodecId.H264, 0x6E695641), new(CodecId.H264, 0x78766961), new(CodecId.H264, 0x34367672),
        new(CodecId.H264, 0x676C6178), new(CodecId.H264, 0x676C7661), new(CodecId.H264, 0x31617664), new(CodecId.H264, 0x76617664),
        new(CodecId.Evc, 0x31637665), new(CodecId.Vp8, 0x38307076), new(CodecId.Vp9, 0x39307076), new(CodecId.Av1, 0x31307661),
        new(CodecId.Av1, 0x31766164), new(CodecId.Mpeg1video, 0x2076316D), new(CodecId.Mpeg1video, 0x3176316D), new(CodecId.Mpeg1video, 0x6765706D),
        new(CodecId.Mpeg1video, 0x7631706D), new(CodecId.Mpeg2video, 0x3176326D), new(CodecId.Mpeg2video, 0x31766468), new(CodecId.Mpeg2video, 0x32766468),
        new(CodecId.Mpeg2video, 0x33766468), new(CodecId.Mpeg2video, 0x34766468), new(CodecId.Mpeg2video, 0x35766468), new(CodecId.Mpeg2video, 0x36766468),
        new(CodecId.Mpeg2video, 0x37766468), new(CodecId.Mpeg2video, 0x38766468), new(CodecId.Mpeg2video, 0x39766468), new(CodecId.Mpeg2video, 0x61766468),
        new(CodecId.Mpeg2video, 0x6E35786D), new(CodecId.Mpeg2video, 0x7035786D), new(CodecId.Mpeg2video, 0x6E34786D), new(CodecId.Mpeg2video, 0x7034786D),
        new(CodecId.Mpeg2video, 0x6E33786D), new(CodecId.Mpeg2video, 0x7033786D), new(CodecId.Mpeg2video, 0x31356478), new(CodecId.Mpeg2video, 0x34356478),
        new(CodecId.Mpeg2video, 0x35356478), new(CodecId.Mpeg2video, 0x39356478), new(CodecId.Mpeg2video, 0x61356478), new(CodecId.Mpeg2video, 0x62356478),
        new(CodecId.Mpeg2video, 0x63356478), new(CodecId.Mpeg2video, 0x64356478), new(CodecId.Mpeg2video, 0x65356478), new(CodecId.Mpeg2video, 0x66356478),
        new(CodecId.Mpeg2video, 0x31766478), new(CodecId.Mpeg2video, 0x32766478), new(CodecId.Mpeg2video, 0x33766478), new(CodecId.Mpeg2video, 0x34766478),
        new(CodecId.Mpeg2video, 0x35766478), new(CodecId.Mpeg2video, 0x36766478), new(CodecId.Mpeg2video, 0x37766478), new(CodecId.Mpeg2video, 0x38766478),
        new(CodecId.Mpeg2video, 0x39766478), new(CodecId.Mpeg2video, 0x61766478), new(CodecId.Mpeg2video, 0x62766478), new(CodecId.Mpeg2video, 0x63766478),
        new(CodecId.Mpeg2video, 0x64766478), new(CodecId.Mpeg2video, 0x65766478), new(CodecId.Mpeg2video, 0x66766478), new(CodecId.Mpeg2video, 0x64686478),
        new(CodecId.Mpeg2video, 0x32686478), new(CodecId.Mpeg2video, 0x706D5641), new(CodecId.Mpeg2video, 0x7632706D), new(CodecId.Jpeg2000, 0x32706A6D),
        new(CodecId.Targa, 0x20616774), new(CodecId.Tiff, 0x66666974), new(CodecId.Gif, 0x20666967), new(CodecId.Png, 0x20676E70),
        new(CodecId.Png, 0x20474E4D), new(CodecId.Vc1, 0x312D6376), new(CodecId.Cavs, 0x32737661), new(CodecId.Dirac, 0x63617264),
        new(CodecId.Dnxhd, 0x6E645641), new(CodecId.Dnxhd, 0x68645641), new(CodecId.H263, 0x33363248), new(CodecId.Msmpeg4v3, 0x44564933),
        new(CodecId.Rawvideo, 0x78315641), new(CodecId.Rawvideo, 0x70755641), new(CodecId.Sgi, 0x20696773), new(CodecId.Dpx, 0x20787064),
        new(CodecId.Exr, 0x20727865), new(CodecId.Prores, 0x68637061), new(CodecId.Prores, 0x6E637061), new(CodecId.Prores, 0x73637061),
        new(CodecId.Prores, 0x6F637061), new(CodecId.Prores, 0x68347061), new(CodecId.Prores, 0x78347061), new(CodecId.Prores_raw, 0x6E727061),
        new(CodecId.Prores_raw, 0x68727061), new(CodecId.Flic, 0x63696C66), new(CodecId.Aic, 0x646F6369), new(CodecId.Hap, 0x31706148),
        new(CodecId.Hap, 0x35706148), new(CodecId.Hap, 0x59706148), new(CodecId.Hap, 0x41706148), new(CodecId.Hap, 0x4D706148),
        new(CodecId.Dxv, 0x33445844), new(CodecId.Dxv, 0x49445844), new(CodecId.Magicyuv, 0x3052304D), new(CodecId.Magicyuv, 0x4152304D),
        new(CodecId.Magicyuv, 0x4752304D), new(CodecId.Magicyuv, 0x3059304D), new(CodecId.Magicyuv, 0x3259304D), new(CodecId.Magicyuv, 0x3459304D),
        new(CodecId.Magicyuv, 0x4752384D), new(CodecId.Magicyuv, 0x4152384D), new(CodecId.Magicyuv, 0x3047384D), new(CodecId.Magicyuv, 0x3059384D),
        new(CodecId.Magicyuv, 0x3259384D), new(CodecId.Magicyuv, 0x3459384D), new(CodecId.Magicyuv, 0x4159384D), new(CodecId.Magicyuv, 0x4152324D),
        new(CodecId.Magicyuv, 0x4752324D), new(CodecId.Magicyuv, 0x4152344D), new(CodecId.Magicyuv, 0x4752344D), new(CodecId.Sheervideo, 0x30726853),
        new(CodecId.Sheervideo, 0x31726853), new(CodecId.Sheervideo, 0x32726853), new(CodecId.Sheervideo, 0x33726853), new(CodecId.Sheervideo, 0x34726853),
        new(CodecId.Sheervideo, 0x35726853), new(CodecId.Sheervideo, 0x36726853), new(CodecId.Sheervideo, 0x37726853), new(CodecId.Pixlet, 0x746C7870),
        new(CodecId.Notchlc, 0x636C636E), new(CodecId.Rawvideo, 0x52474742), new(CodecId.Media100, 0x4E313036), new(CodecId.Media100, 0x50313036),
        new(CodecId.Media100, 0x746E7464), new(CodecId.Media100, 0x544E7464), new(CodecId.Media100, 0x61707464), new(CodecId.Media100, 0x41507464),
        new(CodecId.Cfhd, 0x44484643), new(CodecId.Lcevc, 0x3163766C), new(CodecId.Avs3, 0x33737661), new(CodecId.Apv, 0x31767061),
    ];

    /// <summary>ff_codec_movaudio_tags.</summary>
    internal static readonly CodecTag[] AudioTags =
    [
        new(CodecId.Aac, 0x6134706D), new(CodecId.Apple_apac, 0x63617061), new(CodecId.Ac3, 0x332D6361), new(CodecId.Ac3, 0x33636173),
        new(CodecId.Ac4, 0x342D6361), new(CodecId.Adpcm_ima_qt, 0x34616D69), new(CodecId.Alac, 0x63616C61), new(CodecId.Amr_nb, 0x726D6173),
        new(CodecId.Amr_wb, 0x62776173), new(CodecId.Dts, 0x63737464), new(CodecId.Dts, 0x68737464), new(CodecId.Dts, 0x6C737464),
        new(CodecId.Dts, 0x65737464), new(CodecId.Dts, 0x20535444), new(CodecId.Eac3, 0x332D6365), new(CodecId.Dvaudio, 0x61766476),
        new(CodecId.Dvaudio, 0x61637664), new(CodecId.Gsm, 0x6D736761), new(CodecId.Ilbc, 0x63626C69), new(CodecId.Mace3, 0x3343414D),
        new(CodecId.Mace6, 0x3643414D), new(CodecId.Mp1, 0x31706D2E), new(CodecId.Mp2, 0x32706D2E), new(CodecId.Mp3, 0x33706D2E),
        new(CodecId.Mp3, 0x2033706D), new(CodecId.Mp3, 0x6D730055), new(CodecId.Nellymoser, 0x736F6D6E), new(CodecId.Nellymoser, 0x4C4C454E),
        new(CodecId.Pcm_alaw, 0x77616C61), new(CodecId.Pcm_f32be, 0x32336C66), new(CodecId.Pcm_f32le, 0x32336C66), new(CodecId.Pcm_f64be, 0x34366C66),
        new(CodecId.Pcm_f64le, 0x34366C66), new(CodecId.Pcm_mulaw, 0x77616C75), new(CodecId.Pcm_s16be, 0x736F7774), new(CodecId.Pcm_s16le, 0x74776F73),
        new(CodecId.Pcm_s16be, 0x6D63706C), new(CodecId.Pcm_s16le, 0x6D63706C), new(CodecId.Pcm_s24be, 0x34326E69), new(CodecId.Pcm_s24le, 0x34326E69),
        new(CodecId.Pcm_s24le, 0x696E3234), new(CodecId.Pcm_s32be, 0x32336E69), new(CodecId.Pcm_s32le, 0x32336E69), new(CodecId.Pcm_s32le, 0x696E3332),
        new(CodecId.Pcm_s8, 0x74776F73), new(CodecId.Pcm_u8, 0x20776172), new(CodecId.Pcm_u8, 0x454E4F4E), new(CodecId.Qcelp, 0x706C6351),
        new(CodecId.Qcelp, 0x716C6351), new(CodecId.Qcelp, 0x70637173), new(CodecId.Qdm2, 0x324D4451), new(CodecId.Qdmc, 0x434D4451),
        new(CodecId.Vorbis, 0x62726F76), new(CodecId.Speex, 0x78657073), new(CodecId.Speex, 0x4E585053), new(CodecId.Evrc, 0x63766573),
        new(CodecId.Smv, 0x766D7373), new(CodecId.Flac, 0x43614C66), new(CodecId.Truehd, 0x61706C6D), new(CodecId.Opus, 0x7375706F),
        new(CodecId.Mpegh_3d_audio, 0x316D686D),
    ];

    /// <summary>mov_mdhd_language_map.</summary>
    internal const string Languages = "eng,fre,ger,ita,dut,swe,spa,dan,por,nor,heb,jpn,ara,fin,gre,ice,mlt,tur,hrv,chi,urd,hin,tha,kor,lit,pol,hun,est,lav,smi,fao,per,rus,chi,dut,gle,alb,rum,cze,slo,slv,yid,srp,mac,bul,ukr,bel,uzb,kaz,aze,aze,arm,geo,rum,kir,tgk,tuk,mon,mon,pus,kur,kas,snd,tib,nep,san,mar,ben,asm,guj,pan,ori,mal,kan,tam,tel,sin,bur,khm,lao,vie,ind,tgl,may,may,amh,tir,orm,som,swa,kin,run,nya,mlg,epo,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,wel,baq,cat,lat,que,grn,aym,tat,uig,dzo,jav,sun,glg,afr,bre,iku,gla,glv,gle,ton,grc,kal,aze,nno";

    /// <summary>ISO 639 codes whose ff_convert_lang_to(AV_LANG_ISO639_2_BIBL) result differs from the code itself, as "from:to".</summary>
    internal const string ToBibl = "bod:tib,ces:cze,cym:wel,deu:ger,ell:gre,eus:baq,fas:per,fra:fre,hye:arm,isl:ice,kat:geo,mkd:mac,mri:mao,msa:may,mya:bur,nld:dut,ron:rum,slk:slo,sqi:alb,zho:chi,aa:aar,ab:abk,ae:ave,af:afr,ak:aka,am:amh,an:arg,ar:ara,as:asm,av:ava,ay:aym,az:aze,ba:bak,be:bel,bg:bul,bh:bih,bi:bis,bm:bam,bn:ben,bo:tib,br:bre,bs:bos,ca:cat,ce:che,ch:cha,co:cos,cr:cre,cs:cze,cu:chu,cv:chv,cy:wel,da:dan,de:ger,dv:div,dz:dzo,ee:ewe,el:gre,en:eng,eo:epo,es:spa,et:est,eu:baq,fa:per,ff:ful,fi:fin,fj:fij,fo:fao,fr:fre,fy:fry,ga:gle,gd:gla,gl:glg,gn:grn,gu:guj,gv:glv,ha:hau,he:heb,hi:hin,ho:hmo,hr:hrv,ht:hat,hu:hun,hy:arm,hz:her,ia:ina,id:ind,ie:ile,ig:ibo,ii:iii,ik:ipk,io:ido,is:ice,it:ita,iu:iku,ja:jpn,jv:jav,ka:geo,kg:kon,ki:kik,kj:kua,kk:kaz,kl:kal,km:khm,kn:kan,ko:kor,kr:kau,ks:kas,ku:kur,kv:kom,kw:cor,ky:kir,la:lat,lb:ltz,lg:lug,li:lim,ln:lin,lo:lao,lt:lit,lu:lub,lv:lav,mg:mlg,mh:mah,mi:mao,mk:mac,ml:mal,mn:mon,mr:mar,ms:may,mt:mlt,my:bur,na:nau,nb:nob,nd:nde,ne:nep,ng:ndo,nl:dut,nn:nno,no:nor,nr:nbl,nv:nav,ny:nya,oc:oci,oj:oji,om:orm,or:ori,os:oss,pa:pan,pi:pli,pl:pol,ps:pus,pt:por,qu:que,rm:roh,rn:run,ro:rum,ru:rus,rw:kin,sa:san,sc:srd,sd:snd,se:sme,sg:sag,si:sin,sk:slo,sl:slv,sm:smo,sn:sna,so:som,sq:alb,sr:srp,ss:ssw,st:sot,su:sun,sv:swe,sw:swa,ta:tam,te:tel,tg:tgk,th:tha,ti:tir,tk:tuk,tl:tgl,tn:tsn,to:ton,tr:tur,ts:tso,tt:tat,tw:twi,ty:tah,ug:uig,uk:ukr,ur:urd,uz:uzb,ve:ven,vi:vie,vo:vol,wa:wln,wo:wol,xh:xho,yi:yid,yo:yor,za:zha,zh:chi,zu:zul,in:ind,iw:heb,ji:yid,jw:jav,mo:rum,sh:None";
    /// <summary>All ISO 639-2/B codes.</summary>
    internal const string Bibl = "aar,abk,ace,ach,ada,ady,afa,afh,afr,ain,aka,akk,alb,ale,alg,alt,amh,ang,anp,apa,ara,arc,arg,arm,arn,arp,art,arw,asm,ast,ath,aus,ava,ave,awa,aym,aze,bad,bai,bak,bal,bam,ban,baq,bas,bat,bej,bel,bem,ben,ber,bho,bih,bik,bin,bis,bla,bnt,bos,bra,bre,btk,bua,bug,bul,bur,byn,cad,cai,car,cat,cau,ceb,cel,cha,chb,che,chg,chi,chk,chm,chn,cho,chp,chr,chu,chv,chy,cmc,cop,cor,cos,cpe,cpf,cpp,cre,crh,crp,csb,cus,cze,dak,dan,dar,day,del,den,dgr,din,div,doi,dra,dsb,dua,dum,dut,dyu,dzo,efi,egy,eka,elx,eng,enm,epo,est,ewe,ewo,fan,fao,fat,fij,fil,fin,fiu,fon,fre,frm,fro,frr,frs,fry,ful,fur,gaa,gay,gba,gem,geo,ger,gez,gil,gla,gle,glg,glv,gmh,goh,gon,gor,got,grb,grc,gre,grn,gsw,guj,gwi,hai,hat,hau,haw,heb,her,hil,him,hin,hit,hmn,hmo,hrv,hsb,hun,hup,iba,ibo,ice,ido,iii,ijo,iku,ile,ilo,ina,inc,ind,ine,inh,ipk,ira,iro,ita,jav,jbo,jpn,jpr,jrb,kaa,kab,kac,kal,kam,kan,kar,kas,kau,kaw,kaz,kbd,kha,khi,khm,kho,kik,kin,kir,kmb,kok,kom,kon,kor,kos,kpe,krc,krl,kro,kru,kua,kum,kur,kut,lad,lah,lam,lao,lat,lav,lez,lim,lin,lit,lol,loz,ltz,lua,lub,lug,lui,lun,luo,lus,mac,mad,mag,mah,mai,mak,mal,man,mao,map,mar,mas,may,mdf,mdr,men,mga,mic,min,mis,mkh,mlg,mlt,mnc,mni,mno,moh,mon,mos,mul,mun,mus,mwl,mwr,myn,myv,nah,nai,nap,nau,nav,nbl,nde,ndo,nds,nep,new,nia,nic,niu,nno,nob,nog,non,nor,nqo,nso,nub,nwc,nya,nym,nyn,nyo,nzi,oci,oji,ori,orm,osa,oss,ota,oto,paa,pag,pal,pam,pan,pap,pau,peo,per,phi,phn,pli,pol,pon,por,pra,pro,pus,que,raj,rap,rar,roa,roh,rom,rum,run,rup,rus,sad,sag,sah,sai,sal,sam,san,sas,sat,scn,sco,sel,sem,sga,sgn,shn,sid,sin,sio,sit,sla,slo,slv,sma,sme,smi,smj,smn,smo,sms,sna,snd,snk,sog,som,son,sot,spa,srd,srn,srp,srr,ssa,ssw,suk,sun,sus,sux,swa,swe,syc,syr,tah,tai,tam,tat,tel,tem,ter,tet,tgk,tgl,tha,tib,tig,tir,tiv,tkl,tlh,tli,tmh,tog,ton,tpi,tsi,tsn,tso,tuk,tum,tup,tur,tut,tvl,twi,tyv,udm,uga,uig,ukr,umb,und,urd,uzb,vai,ven,vie,vol,vot,wak,wal,war,was,wel,wen,wln,wol,xal,xho,yao,yap,yid,yor,ypk,zap,zbl,zen,zha,znd,zul,zun,zxx,zza";

    /// <summary>ff_id3v1_genre_str.</summary>
    internal static readonly string[] Genres =
    [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop",
        "Jazz", "Metal", "New Age", "Oldies", "Other", "Pop", "R&B", "Rap",
        "Reggae", "Rock", "Techno", "Industrial", "Alternative", "Ska", "Death Metal", "Pranks",
        "Soundtrack", "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk", "Fusion", "Trance",
        "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise",
        "AlternRock", "Bass", "Soul", "Punk", "Space", "Meditative", "Instrumental Pop", "Instrumental Rock",
        "Ethnic", "Gothic", "Darkwave", "Techno-Industrial", "Electronic", "Pop-Folk", "Eurodance", "Dream",
        "Southern Rock", "Comedy", "Cult", "Gangsta", "Top 40", "Christian Rap", "Pop/Funk", "Jungle",
        "Native American", "Cabaret", "New Wave", "Psychedelic", "Rave", "Showtunes", "Trailer", "Lo-Fi",
        "Tribal", "Acid Punk", "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock",
        "Folk", "Folk-Rock", "National Folk", "Swing", "Fast Fusion", "Bebop", "Latin", "Revival",
        "Celtic", "Bluegrass", "Avantgarde", "Gothic Rock", "Progressive Rock", "Psychedelic Rock", "Symphonic Rock", "Slow Rock",
        "Big Band", "Chorus", "Easy Listening", "Acoustic", "Humour", "Speech", "Chanson", "Opera",
        "Chamber Music", "Sonata", "Symphony", "Booty Bass", "Primus", "Porn Groove", "Satire", "Slow Jam",
        "Club", "Tango", "Samba", "Folklore", "Ballad", "Power Ballad", "Rhythmic Soul", "Freestyle",
        "Duet", "Punk Rock", "Drum Solo", "A Cappella", "Euro-House", "Dance Hall", "Goa", "Drum & Bass",
        "Club-House", "Hardcore Techno", "Terror", "Indie", "BritPop", "Negerpunk", "Polsk Punk", "Beat",
        "Christian Gangsta Rap", "Heavy Metal", "Black Metal", "Crossover", "Contemporary Christian", "Christian Rock", "Merengue", "Salsa",
        "Thrash Metal", "Anime", "Jpop", "Synthpop", "Abstract", "Art Rock", "Baroque", "Bhangra",
        "Big Beat", "Breakbeat", "Chillout", "Downtempo", "Dub", "EBM", "Eclectic", "Electro",
        "Electroclash", "Emo", "Experimental", "Garage", "Global", "IDM", "Illbient", "Industro-Goth",
        "Jam Band", "Krautrock", "Leftfield", "Lounge", "Math Rock", "New Romantic", "Nu-Breakz", "Post-Punk",
        "Post-Rock", "Psytrance", "Shoegaze", "Space Rock", "Trop Rock", "World Music", "Neoclassical", "Audiobook",
        "Audio Theatre", "Neue Deutsche Welle", "Podcast", "Indie Rock", "G-Funk", "Dubstep", "Garage Rock", "Psybient",
    ];
}
