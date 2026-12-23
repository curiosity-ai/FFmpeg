"""Image codecs and the smaller video encoders (see modules.py)."""
MODULES = {}


def hw(name):
    """There is no hardware decoding."""
    return {'    if (avctx->hwaccel) {\n        const FFHWAccel': '#if 0\n    if (avctx->hwaccel) {\n        const FFHWAccel',
            f'av_refstruct_unref(&{name}->hwaccel_picture_private);\n    }} else {{': '#endif\n    {',
            '    .hw_configs     = (const': '#if 0\n    .hw_configs     = (const', '        NULL\n    },\n};': '        NULL\n    },\n#endif\n};'}


def m(cls, files, **kw):
    MODULES[cls] = dict(src=[f if '/' in f else f'libavcodec/{f}.c' for f in files.split()], hook='MoreImages', **kw)


# Helpers that several of them share
MODULES['ImgBase'] = dict(src=[f if '/' in f else f'libavcodec/{f}.c' for f in 'golomb rle mqc mpeg12framerate libavutil/reverse.c lzwenc jpegls jpeg2000 jpeg2000dwt dirac diractab png lossless_videoencdsp libavutil/half2float.c libavutil/float2half.c libavutil/csp.c'.split()], noreg=True,
    sptr=[('f', 'Jpeg2000Cblk', 'passes'), ('f', 'Jpeg2000Cblk', 'layers')],
    patch={'typedef struct Code{': 'typedef struct LzwCode{', '}Code;': '}LzwCode;', '    Code tab[': '    LzwCode tab['})

m('AliasPix', 'aliaspixdec'); m('AliasPixEnc', 'aliaspixenc'); m('BrenderPix', 'brenderpix'); m('Dds', 'dds')
m('Dpx', 'dpx', patch=hw('dpx') | {'static void unpack_frame(AVCodecContext *avctx': 'int unpack_fast(AVCodecContext *avctx, DPXDecContext *dpx, AVFrame *p, const uint8_t *buf, int elements, int endian);\nstatic void unpack_frame(AVCodecContext *avctx', '        unpack_frame(avctx, p, buf,': '        if (!unpack_fast(avctx, dpx, p, buf, dpx->components, dpx->endian)) unpack_frame(avctx, p, buf,'}); m('DpxEnc', 'dpxenc'); m('Exr', 'exr exrdsp', base='ImgBase', patch={
    '    HuffEntry *he;': '    uint8_t *he_len; uint16_t *he_sym; uint32_t *he_code;', 'td->he[j].sym': 'td->he_sym[j]', 'td->he[j].len': 'td->he_len[j]', 'td->he[j].code': 'td->he_code[j]',
    '&td->he[0].len, sizeof(td->he[0]), sizeof(td->he[0].len)': 'td->he_len, 1, 1', '&td->he[0].code, sizeof(td->he[0]), sizeof(td->he[0].code)': 'td->he_code, 4, 4', '&td->he[0].sym, sizeof(td->he[0]), sizeof(td->he[0].sym)': 'td->he_sym, 2, 2',
    'if (!td->he)': 'if (!td->he_len)', 'td->he = av_calloc(HUF_ENCSIZE, sizeof(*td->he));': '{ td->he_len = av_calloc(HUF_ENCSIZE, 1); td->he_sym = av_calloc(HUF_ENCSIZE, 2); td->he_code = av_calloc(HUF_ENCSIZE, 4); }',
    '|| !td->he)': '|| !td->he_len)', 'av_freep(&td->he);': 'av_freep(&td->he_len);'}); m('ExrEnc', 'exrenc', base='ImgBase')
m('Hdr', 'hdrdec'); m('HdrEnc', 'hdrenc'); m('Pcx', 'pcx'); m('PcxEnc', 'pcxenc'); m('Pgx', 'pgxdec'); m('PhotoCd', 'photocd'); m('Pictor', 'pictordec')
m('Jpeg2000', 'mqcdec jpeg2000dsp jpeg2000htdec jpeg2000dec', base='ImgBase', ptrtables=['dec_cxt_vlc_table0', 'dec_cxt_vlc_table1'], patch={'Jpeg2000ResLevel *rlevel = comp->reslevel + reslevelno;\n                        unsigned prcx, prcy;': 'Jpeg2000ResLevel *rlevel = comp->reslevel + FFMIN(reslevelno, codsty->nreslevels - 1);\n                        unsigned prcx, prcy;', '!frame->buf[0]': '!frame->data[0]', '    .p.profiles       = NULL_IF_CONFIG_SMALL(ff_jpeg2000_profiles),\n': ''}); m('J2kEnc', 'mqcenc j2kenc', base='ImgBase')
m('JpegLs', 'jpeglsdec', base='ImgBase', skip=['ff_jpegls_decoder']); m('JpegLsEnc', 'jpeglsenc', base='ImgBase')
RCP = 'AVRawColorParams *rcp = av_raw_color_params_create_side_data(frame);\n    if (!rcp)\n        return AVERROR(ENOMEM);'
m('ProresRaw', 'prores_raw proresdata proresdsp', patch=hw('s') | {RCP: '#if 0', 'pr->color_matrix[r][c] = av_d2q(color_matrix[r][c], INT_MAX);': 'pr->color_matrix[r][c] = av_d2q(color_matrix[r][c], INT_MAX);\n#endif'})
m('Psd', 'psd'); m('Ptx', 'ptx'); m('Rw2', 'rw2dec tiff_common', base='ImgBase', skip=['ff_tadd_doubles_metadata', 'ff_tadd_shorts_metadata', 'ff_tadd_string_metadata', 'auto_sep', 'bprint_to_avdict', 'ff_tdecode_header'], patch={k: v for k, v in hw('s').items() if 'hw_c' not in k and 'NULL' not in k} | {RCP: '#if 0', 'rcp->codec.rw2.wb_blue = av_make_q(h->wb[2], h->wb[1]);\n    }': '}\n#endif'})
m('Sgi', 'sgidec', skip=['expand_rle_row8', 'expand_rle_row16']); m('SgiEnc', 'sgienc', base='ImgBase'); m('SpeedHq', 'speedhq speedhqdec', base='Mpeg12'); m('Sunrast', 'sunrast'); m('SunrastEnc', 'sunrastenc')
m('Wbmp', 'wbmpdec'); m('WbmpEnc', 'wbmpenc'); m('Xbm', 'xbmdec', base='ImgBase', patch={'static int xbm_decode_frame(AVCodecContext *avctx': 'const uint8_t *decode_row(const uint8_t *ptr, const uint8_t *end, uint8_t *dst, int linesize);\nstatic int xbm_decode_frame(AVCodecContext *avctx', '        for (j = 0; j < linesize; j++) {': '        ptr = decode_row(ptr, end, dst, linesize);\n        if (!ptr) return AVERROR_INVALIDDATA;\n        for (j = linesize; j < linesize; j++) {'}); m('XbmEnc', 'xbmenc'); m('Xpm', 'xpmdec', patch={
    'static int color_table_compare(const void *lhs, const void *rhs)\n{\n    return av_strcasecmp(lhs, ((const ColorEntry *)rhs)->name);\n}\n': '',
    'static uint32_t color_string_to_rgba(': 'const ColorEntry *find_color(const char *name, const ColorEntry *table, int n);\nstatic uint32_t color_string_to_rgba(',
    'bsearch(color_name,\n                        color_table,\n                        FF_ARRAY_ELEMS(color_table),\n                        sizeof(ColorEntry),\n                        color_table_compare)': 'find_color(color_name, color_table, FF_ARRAY_ELEMS(color_table))'})
m('Xwd', 'xwddec'); m('XwdEnc', 'xwdenc')
m('TiffEnc', 'tiffenc', base='ImgBase'); m('SimbiosisImx', 'imx'); m('FitsEnc', 'fitsenc')
m('Dirac', 'dirac_arith dirac_vlc dirac_dwt diracdsp mpegvideoencdsp videodsp diracdec', base='ImgBase', patch={'DiracSlice *slices = ((DiracSlice *)arg) +': 'DiracSlice *slices = s->slice_params_buf +'}, skip='''ff_dirac_golomb_read_32bit ff_dirac_golomb_read_16bit decode_subband dequant_subband_int16_t_c dequant_subband_int32_t_c put_signed_rect_clamped_8bit_c put_signed_rect_clamped_10bit_c put_signed_rect_clamped_12bit_c add_rect_clamped_c add_obmc8_c add_obmc16_c add_obmc32_c dirac_hpel_filter vertical_compose53iL0_8bit vertical_compose53iL0_10bit vertical_compose53iL0_12bit vertical_compose_dirac53iH0_8bit vertical_compose_dirac53iH0_10bit vertical_compose_dirac53iH0_12bit vertical_compose_dd97iH0_8bit vertical_compose_dd137iL0_8bit vertical_compose_dd97iH0_10bit vertical_compose_dd137iL0_10bit vertical_compose_dd97iH0_12bit vertical_compose_dd137iL0_12bit vertical_compose_haar_8bit vertical_compose_haar_10bit vertical_compose_haar_12bit horizontal_compose_dd97i_8bit horizontal_compose_dd97i_10bit horizontal_compose_dd97i_12bit horizontal_compose_dirac53i_8bit horizontal_compose_dirac53i_10bit horizontal_compose_dirac53i_12bit horizontal_compose_haar0i_8bit horizontal_compose_haar1i_8bit horizontal_compose_haar0i_10bit horizontal_compose_haar1i_10bit horizontal_compose_haar0i_12bit horizontal_compose_haar1i_12bit add_dc codeblock block_mc'''.split())
m('Vc2Enc', 'vc2enc_dwt vc2enc', base='ImgBase', sptr=[('f', 'SliceArray', 'a')], patch={'    SliceArgs *slice_args[2];': '    struct SliceArray { SliceArgs *a; } slice_args[2];', 's->slice_args[field]': 's->slice_args[field].a', 's->slice_args[field ^ s->interlaced]': 's->slice_args[field ^ s->interlaced].a', 's->slice_args[0]': 's->slice_args[0].a', 's->slice_args[1]': 's->slice_args[1].a', 's->slice_args[i]': 's->slice_args[i].a'})
m('A64Multi', 'a64multienc'); m('AsvEnc', 'asv faandct fdctdsp jfdctfst jfdctint pixblockdsp asvenc', base='Mpeg12', patch={'    ff_fdctdsp_init(&a->fdsp, avctx);': '    ff_fdctdsp_init(&a->fdsp, avctx);\n    a->fdsp.fdct = fdct_sse2;', 'static av_cold int encode_init(': 'void fdct_sse2(int16_t *block);\nstatic av_cold int encode_init('}); m('CfhdEnc', 'cfhdencdsp cfhdenc'); m('MagicYuvEnc', 'magicyuvenc', base='ImgBase', patch={
    'LEFT': 'PRED_LEFT', 'GRADIENT': 'PRED_GRADIENT', 'MEDIAN': 'PRED_MEDIAN',
    'static void magy_huffman_compute_bits(': 'static void sort_probs(PTable *p, int n) { p[n].prob = 0; }\nstatic void magy_huffman_compute_bits(', 'AV_QSORT(prob_table, size, PTable, compare_by_prob);': 'sort_probs(prob_table, size);'}, skip=['sort_probs'])

m('ZmbvEnc', 'zmbvenc'); m('MsrleEnc', 'msrleenc'); m('MsVideo1Enc', 'msvideo1enc'); m('ApngEnc', 'pngenc', base='ImgBase', patch={
    'side_data = av_frame_get_side_data(pict, AV_FRAME_DATA_STEREO3D);': '#if 0', 'side_data = av_frame_get_side_data(pict, AV_FRAME_DATA_ICC_PROFILE);\n    if ((': '#endif\n    side_data = av_frame_get_side_data(pict, AV_FRAME_DATA_ICC_PROFILE);\n    if ((',
    'side_data = av_frame_get_side_data(pict, AV_FRAME_DATA_CONTENT_LIGHT_LEVEL);': '#if 0', '    if (png_get_chrm(': '#endif\n    if (png_get_chrm(', 'entry = av_dict_get(sd->metadata, "name", NULL, 0);': 'entry = NULL;'}, hide=['ff_png_encoder'])
