"""Image codecs and the smaller video encoders (see modules.py)."""
MODULES = {}


def m(cls, files, **kw):
    MODULES[cls] = dict(src=[f if '/' in f else f'libavcodec/{f}.c' for f in files.split()], hook='MoreImages', **kw)


# Helpers that several of them share
MODULES['ImgBase'] = dict(src=[f if '/' in f else f'libavcodec/{f}.c' for f in 'golomb rle mqc mpeg12framerate libavutil/reverse.c lzwenc jpegls jpeg2000 jpeg2000dwt dirac diractab png lossless_videoencdsp libavutil/half2float.c libavutil/float2half.c libavutil/csp.c'.split()], noreg=True,
    patch={'typedef struct Code{': 'typedef struct LzwCode{', '}Code;': '}LzwCode;', '    Code tab[': '    LzwCode tab['})

m('AliasPix', 'aliaspixdec'); m('AliasPixEnc', 'aliaspixenc'); m('BrenderPix', 'brenderpix'); m('Dds', 'dds')
m('Dpx', 'dpx'); m('DpxEnc', 'dpxenc'); m('Exr', 'exr exrdsp', base='ImgBase'); m('ExrEnc', 'exrenc', base='ImgBase')
m('Hdr', 'hdrdec'); m('HdrEnc', 'hdrenc'); m('Pcx', 'pcx'); m('PcxEnc', 'pcxenc'); m('Pgx', 'pgxdec'); m('PhotoCd', 'photocd'); m('Pictor', 'pictordec')
m('Jpeg2000', 'mqcdec jpeg2000dsp jpeg2000htdec jpeg2000dec', base='ImgBase', patch={'    .p.profiles       = NULL_IF_CONFIG_SMALL(ff_jpeg2000_profiles),\n': ''}); m('J2kEnc', 'mqcenc j2kenc', base='ImgBase')
m('JpegLs', 'jpeglsdec', base='ImgBase'); m('JpegLsEnc', 'jpeglsenc', base='ImgBase')
RCP = 'AVRawColorParams *rcp = av_raw_color_params_create_side_data(frame);\n    if (!rcp)\n        return AVERROR(ENOMEM);'
m('ProresRaw', 'prores_raw proresdata proresdsp', patch={RCP: '#if 0', 'pr->color_matrix[r][c] = av_d2q(color_matrix[r][c], INT_MAX);': 'pr->color_matrix[r][c] = av_d2q(color_matrix[r][c], INT_MAX);\n#endif'})
m('Psd', 'psd'); m('Ptx', 'ptx'); m('Rw2', 'rw2dec tiff_common', base='ImgBase', patch={RCP: '#if 0', 'rcp->codec.rw2.wb_blue = av_make_q(h->wb[2], h->wb[1]);\n    }': '}\n#endif'})
m('Sgi', 'sgidec'); m('SgiEnc', 'sgienc', base='ImgBase'); m('SpeedHq', 'speedhq speedhqdec', base='Mpeg12'); m('Sunrast', 'sunrast'); m('SunrastEnc', 'sunrastenc')
m('Wbmp', 'wbmpdec'); m('WbmpEnc', 'wbmpenc'); m('Xbm', 'xbmdec', base='ImgBase'); m('XbmEnc', 'xbmenc'); m('Xpm', 'xpmdec', patch={
    'static int color_table_compare(const void *lhs, const void *rhs)\n{\n    return av_strcasecmp(lhs, ((const ColorEntry *)rhs)->name);\n}\n': '',
    'static uint32_t color_string_to_rgba(': 'const ColorEntry *find_color(const char *name, const ColorEntry *table, int n);\nstatic uint32_t color_string_to_rgba(',
    'bsearch(color_name,\n                        color_table,\n                        FF_ARRAY_ELEMS(color_table),\n                        sizeof(ColorEntry),\n                        color_table_compare)': 'find_color(color_name, color_table, FF_ARRAY_ELEMS(color_table))'})
m('Xwd', 'xwddec'); m('XwdEnc', 'xwdenc')
m('TiffEnc', 'tiffenc', base='ImgBase'); m('SimbiosisImx', 'imx'); m('FitsEnc', 'fitsenc')
m('Dirac', 'dirac_arith dirac_vlc dirac_dwt diracdsp mpegvideoencdsp diracdec', base='ImgBase'); m('Vc2Enc', 'vc2enc_dwt vc2enc', base='ImgBase')
m('A64Multi', 'a64multienc'); m('AsvEnc', 'asv faandct fdctdsp jfdctfst jfdctint pixblockdsp asvenc', base='Mpeg12'); m('CfhdEnc', 'cfhdencdsp cfhdenc'); m('MagicYuvEnc', 'magicyuvenc', base='ImgBase')
m('ZmbvEnc', 'zmbvenc'); m('MsrleEnc', 'msrleenc'); m('MsVideo1Enc', 'msvideo1enc'); m('ApngEnc', 'pngenc', base='ImgBase', hide=['ff_png_encoder'])
