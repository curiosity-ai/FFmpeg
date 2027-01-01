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
MODULES['ImgBase'] = dict(src=[f if '/' in f else f'libavcodec/{f}.c' for f in 'golomb rle mqc mpeg12framerate libavutil/reverse.c jpegls jpeg2000 jpeg2000dwt dirac diractab png lossless_videoencdsp libavutil/half2float.c libavutil/float2half.c libavutil/csp.c'.split()], noreg=True, skip=['ff_rle_count_pixels'],
    patch={'/ sizeof(*reslevel->band->prec)': '/ 56'}, # sizes of structs are 1 in translated code
    sptr=[('f', 'Jpeg2000Cblk', 'passes'), ('f', 'Jpeg2000Cblk', 'layers')])

m('AliasPix', 'aliaspixdec', patch={
    '''            for (i = 0; i < count; i++) {
                AV_WB24(out_buf, pixel);
                out_buf += 3;
            }
''': '            fill24(out_buf, pixel, count); out_buf += 3 * count; i = count;\n',
    '''            for (i = 0; i < count; i++)
                *out_buf++ = pixel;
''': '            memset(out_buf, pixel, count); out_buf += count; i = count;\n',
    'static int decode_frame(': 'void fill24(uint8_t *dst, unsigned v, int n);\nstatic int decode_frame('}); m('AliasPixEnc', 'aliaspixenc', patch={
    '        while (in_buf < line_end) {\n': '''        if (bytes_pixel == 3) {
            c2cs_row24(&buf, in_buf, width);
            continue;
        }
        while (in_buf < line_end) {
''', 'static int encode_frame(': 'void c2cs_row24(uint8_t **buf, const uint8_t *src, int width);\nstatic int encode_frame('}); m('BrenderPix', 'brenderpix'); m('Dds', 'dds')
m('Dpx', 'dpx', patch=hw('dpx') | {'static void unpack_frame(AVCodecContext *avctx': 'int unpack_fast(AVCodecContext *avctx, DPXDecContext *dpx, AVFrame *p, const uint8_t *buf, int elements, int endian);\nstatic void unpack_frame(AVCodecContext *avctx', '        unpack_frame(avctx, p, buf,': '        if (!unpack_fast(avctx, dpx, p, buf, dpx->components, dpx->endian)) unpack_frame(avctx, p, buf,'}); m('DpxEnc', 'dpxenc'); m('Exr', 'exr exrdsp', base='ImgBase', skip=['rle', 'reorder_pixels_scalar', 'predictor_scalar', 'apply_lut', 'huf_decode', 'wav_decode', 'pxr24_uncompress', 'b44_uncompress'], patch={
    '''                if (s->pixel_type == EXR_FLOAT) {
                    // 32-bit
                    for (int x = 0; x < xsize; x++, ptr_x += step)
                        AV_WN32A(ptr_x, bytestream_get_le32(&src));
                } else if (s->pixel_type == EXR_HALF) {
                    // 16-bit
                    for (int x = 0; x < xsize; x++, ptr_x += step)
                        AV_WN16A(ptr_x, bytestream_get_le16(&src));
                }
''': '                if (s->pixel_type == EXR_FLOAT || s->pixel_type == EXR_HALF) { copy_samples(ptr_x, src, xsize, step, s->pixel_type == EXR_HALF ? 2 : 4); ptr_x += xsize * step; }\n',
    '''            for (x = 0; x < xsize; x++) {
                for (c = 0; c < rgb_channel_count; c++) {
                    *ptr_x++ = bytestream_get_le32(&rgb[c]) >> 16;
                }

                if (channel_buffer[3])
                    *ptr_x++ = bytestream_get_le32(&a) >> 16;
            }
''': '''            x = rgb_channel_count + (channel_buffer[3] ? 1 : 0);
            for (c = 0; c < rgb_channel_count; c++) copy_high(ptr_x + c, rgb[c], xsize, x);
            if (channel_buffer[3]) copy_high(ptr_x + rgb_channel_count, a, xsize, x);
            ptr_x += xsize * x;
''',
    'static int decode_block(AVCodecContext *avctx, void *tdata,': '''void copy_samples(uint8_t *dst, const uint8_t *src, int n, int step, int size);
void copy_high(uint16_t *dst, const uint8_t *src, int n, int step);
static int decode_block(AVCodecContext *avctx, void *tdata,''',

    # Blocks of DWA are done by dwa_blocks
    'static int ac_uncompress(': '#if 0\nstatic int ac_uncompress(',
    'static int dwa_uncompress(': '#endif\nvoid dwa_blocks(const EXRContext *s, EXRThreadData *td, const uint8_t *ac, int ac_size, int dc_w, int dc_h);\nstatic int dwa_uncompress(',
    '    bytestream2_init(&agb, td->ac_data, ac_count * 2);\n': '    dwa_blocks(s, td, td->ac_data, ac_count * 2, dc_w, dc_h);\n#if 0\n',
    '    if (s->nb_channels < 4)\n        return 0;\n': '#endif\n    if (s->nb_channels < 4)\n        return 0;\n',
    'static int huf_uncompress(': 'int huf_uncompress(const EXRContext *s, EXRThreadData *td, GetByteContext *gb, uint16_t *dst, int dst_size);\nstatic int huf_uncompress_any(',
    '    HuffEntry *he;': '    uint8_t *he_len; uint16_t *he_sym; uint32_t *he_code;', 'td->he[j].sym': 'td->he_sym[j]', 'td->he[j].len': 'td->he_len[j]', 'td->he[j].code': 'td->he_code[j]',
    '&td->he[0].len, sizeof(td->he[0]), sizeof(td->he[0].len)': 'td->he_len, 1, 1', '&td->he[0].code, sizeof(td->he[0]), sizeof(td->he[0].code)': 'td->he_code, 4, 4', '&td->he[0].sym, sizeof(td->he[0]), sizeof(td->he[0].sym)': 'td->he_sym, 2, 2',
    'if (!td->he)': 'if (!td->he_len)', 'td->he = av_calloc(HUF_ENCSIZE, sizeof(*td->he));': '{ td->he_len = av_calloc(HUF_ENCSIZE, 1); td->he_sym = av_calloc(HUF_ENCSIZE, 2); td->he_code = av_calloc(HUF_ENCSIZE, 4); }',
    '|| !td->he)': '|| !td->he_len)', 'av_freep(&td->he);': 'av_freep(&td->he_len);'}); m('ExrEnc', 'exrenc', base='ImgBase')
m('Hdr', 'hdrdec'); m('HdrEnc', 'hdrenc', skip=['rle'], patch={
    '            for (int x = 0; x < avctx->width; x++)\n                float2rgbe(s->scanline + 4 * x, red[x], green[x], blue[x]);\n            for (int p = 0; p < 4; p++)\n                rle(&buf, s->scanline + p, avctx->width);\n':
    '            c2cs_rgbe_row(s->scanline, red, green, blue, avctx->width);\n            for (int p = 0; p < 4; p++)\n                c2cs_rle(&buf, s->scanline + p * avctx->width, avctx->width);\n',
    'static int hdr_encode_frame(': 'void c2cs_rgbe_row(uint8_t *dst, const float *red, const float *green, const float *blue, int width);\nvoid c2cs_rle(uint8_t **buffer, const uint8_t *data, int width);\nstatic int hdr_encode_frame('}); m('Pcx', 'pcx', skip=['pcx_rle_decode'], patch={
    '''            for (x = 0; x < w; x++) {
                ptr[3 * x]     = scanline[x];
                ptr[3 * x + 1] = scanline[x + bytes_per_line];
                ptr[3 * x + 2] = scanline[x + (bytes_per_line << 1)];
            }
''': '            join_planes(ptr, scanline, w, bytes_per_line);\n',
    'static int pcx_decode_frame(': 'void join_planes(uint8_t *dst, const uint8_t *src, int w, int stride);\nstatic int pcx_decode_frame('}); m('PcxEnc', 'pcxenc', skip=['pcx_rle_encode']); m('Pgx', 'pgxdec'); m('PhotoCd', 'photocd'); m('Pictor', 'pictordec')
# Tier-1, the wavelets and the output are written by hand: CPort/Jpeg2000Tile.cs and the folder Jpeg2000
m('Jpeg2000Dec', 'jpeg2000htdec jpeg2000dec', base='ImgBase', skip=['jpeg2000_decode_tile', 'tile_codeblocks', 'decode_cblk', 'decode_sigpass', 'decode_refpass', 'decode_clnpass', 'dequantization_float', 'dequantization_int', 'dequantization_int_97', 'mct_decode', 'write_frame_8', 'write_frame_16'], ptrtables=['dec_cxt_vlc_table0', 'dec_cxt_vlc_table1'], patch={'Jpeg2000ResLevel *rlevel = comp->reslevel + reslevelno;\n                        unsigned prcx, prcy;': 'Jpeg2000ResLevel *rlevel = comp->reslevel + FFMIN(reslevelno, codsty->nreslevels - 1);\n                        unsigned prcx, prcy;', '!frame->buf[0]': '!frame->data[0]', '    ff_jpeg2000dsp_init(&s->dsp);\n': '', '    .p.profiles       = NULL_IF_CONFIG_SMALL(ff_jpeg2000_profiles),\n': ''}); # Tier-1 is written by hand: CPort/J2kEncHot.cs
m('J2kEnc', 'mqcenc j2kenc', base='ImgBase', skip=['encode_cblk', 'encode_sigpass', 'encode_refpass', 'encode_clnpass'])
m('JpegLsEnc', 'jpeglsenc', base='ImgBase', patch={
    'static inline void ls_encode_line(': 'void ls_encode_line(JLSState *state, PutBitContext *pb, uint8_t *tmp, const uint8_t *in, int last2, int w, int stride, int comp, int bits);\nstatic void ls_encode_line_c('})
RCP = 'AVRawColorParams *rcp = av_raw_color_params_create_side_data(frame);\n    if (!rcp)\n        return AVERROR(ENOMEM);'
m('ProresRaw', 'prores_raw proresdata proresdsp', patch=hw('s') | {RCP: '#if 0', 'pr->color_matrix[r][c] = av_d2q(color_matrix[r][c], INT_MAX);': 'pr->color_matrix[r][c] = av_d2q(color_matrix[r][c], INT_MAX);\n#endif'})
m('Psd', 'psd'); m('Ptx', 'ptx'); m('Rw2', 'rw2dec tiff_common', base='ImgBase', skip=['ff_tadd_doubles_metadata', 'ff_tadd_shorts_metadata', 'ff_tadd_string_metadata', 'auto_sep', 'bprint_to_avdict', 'ff_tdecode_header'], patch={k: v for k, v in hw('s').items() if 'hw_c' not in k and 'NULL' not in k} | {RCP: '#if 0', 'rcp->codec.rw2.wb_blue = av_make_q(h->wb[2], h->wb[1]);\n    }': '}\n#endif', '    const RW2Coding *c = &s->h.c;\n    int nb = 0;': '    const RW2Coding *c = &s->h.c;\n    int nb = 0;\n    uint8_t lens[RW2_MAX_CODES];\n    uint16_t vals[RW2_MAX_CODES], syms[RW2_MAX_CODES];',
    # the fields of a struct array are not adjacent bytes here, so the codes go into an array per field
    's->codes[nb++] = (RW2Code){ len, code, RW2_SYM_ESC + k };': 'lens[nb] = len; vals[nb] = code; syms[nb++] = RW2_SYM_ESC + k;',
    's->codes[nb++] = (RW2Code){ len + k, code << k | m, RW2_SYM_DELTA + d };': 'lens[nb] = len + k; vals[nb] = code << k | m; syms[nb++] = RW2_SYM_DELTA + d;',
    '&s->codes[0].len,  sizeof(*s->codes), 1,': 'lens, 1, 1,', '&s->codes[0].code, sizeof(*s->codes), 2,': 'vals, 2, 2,', '&s->codes[0].sym,  sizeof(*s->codes), 2,': 'syms, 2, 2,'})
m('Sgi', 'sgidec', skip=['expand_rle_row8', 'expand_rle_row16']); m('SgiEnc', 'sgienc', base='ImgBase', patch={
    '                for (x = 0; x < width * bytes_per_channel; x += bytes_per_channel)\n                    if (bytes_per_channel == 1) {\n                        encode_buf[x]     = in_buf[depth * x];\n                    } else if':
    '''                if (bytes_per_channel == 1)
                    length = c2cs_rle_row(&pbc, in_buf, width, depth);
                else {
                for (x = 0; x < width * bytes_per_channel; x += bytes_per_channel)
                    if''', '                                        bytes_per_channel);\n                if (length': '                                        bytes_per_channel);\n                }\n                if (length',
    'static int encode_frame(': 'int c2cs_rle_row(PutByteContext *pb, const uint8_t *src, int width, int depth);\nstatic int encode_frame('}); m('SpeedHq', 'speedhq speedhqdec', base='Mpeg12'); m('Sunrast', 'sunrast'); m('SunrastEnc', 'sunrastenc', patch={
    '        uint8_t value, value2;\n        int run;\n\n        ptr = pixels;\n': '        c2cs_rle(&s->p, pixels, linesize, len, alen, avctx->height);\n#if 0\n',
    '''                bytestream2_put_be16u(&s->p, (value << 8) | value);
        }
''': '''                bytestream2_put_be16u(&s->p, (value << 8) | value);
        }
#endif
''', 'static void sunrast_image_write_image(': 'void c2cs_rle(PutByteContext *pb, const uint8_t *pixels, int linesize, int length, int padded, int height);\nstatic void sunrast_image_write_image('})
m('Wbmp', 'wbmpdec'); m('WbmpEnc', 'wbmpenc'); m('Xbm', 'xbmdec', base='ImgBase', patch={'static int xbm_decode_frame(AVCodecContext *avctx': 'const uint8_t *decode_row(const uint8_t *ptr, const uint8_t *end, uint8_t *dst, int linesize);\nstatic int xbm_decode_frame(AVCodecContext *avctx', '        for (j = 0; j < linesize; j++) {': '        ptr = decode_row(ptr, end, dst, linesize);\n        if (!ptr) return AVERROR_INVALIDDATA;\n        for (j = linesize; j < linesize; j++) {'}); m('XbmEnc', 'xbmenc'); m('Xpm', 'xpmdec', patch={
    'static int color_table_compare(const void *lhs, const void *rhs)\n{\n    return av_strcasecmp(lhs, ((const ColorEntry *)rhs)->name);\n}\n': '',
    'static uint32_t color_string_to_rgba(': 'const ColorEntry *find_color(const char *name, const ColorEntry *table, int n);\nstatic uint32_t color_string_to_rgba(',
    'bsearch(color_name,\n                        color_table,\n                        FF_ARRAY_ELEMS(color_table),\n                        sizeof(ColorEntry),\n                        color_table_compare)': 'find_color(color_name, color_table, FF_ARRAY_ELEMS(color_table))'})
m('Xwd', 'xwddec'); m('XwdEnc', 'xwdenc')
m('SimbiosisImx', 'imx'); m('FitsEnc', 'fitsenc', patch={
    '''                for (j = 0; j < avctx->width; j++) {
                    // subtracting bzero is equivalent to first bit flip
                    bytestream_put_be16(&bytestream, AV_RB16(ptr) ^ flip);
                    ptr += 2;
                }
''': '                c2cs_row16(bytestream, ptr, avctx->width);\n                bytestream += 2 * avctx->width;\n',
    'static int fits_encode_frame(': 'void c2cs_row16(uint8_t *dst, const uint8_t *src, int width);\nstatic int fits_encode_frame('})
m('Vc2Enc', 'vc2enc_dwt vc2enc', base='ImgBase', sptr=[('f', 'SliceArray', 'a')], skip=['encode_subband', 'get_slice_bounds'], patch={
    # hand-written in FastWaveletEncoders.cs; the translated wavelets stay for tiny bands
    'static void vc2_subband_dwt_97(': 'void vc2_subband_dwt_97(VC2TransformContext *t, dwtcoef *data, ptrdiff_t stride, int width, int height);\nvoid vc2_subband_dwt_53(VC2TransformContext *t, dwtcoef *data, ptrdiff_t stride, int width, int height);\nstatic void vc2_subband_dwt_97_small(',
    'static void vc2_subband_dwt_53(': 'static void vc2_subband_dwt_53_small(',
    'static int count_hq_slice(': 'int count_subband(const VC2EncContext *s, const SubBand *b, SliceBounds bounds, int quant);\nstatic int count_hq_slice(',
    '''                const uint64_t q_m = ((uint64_t)s->qmagic_lut[q_idx][0]) << 2;
                const uint64_t q_a = s->qmagic_lut[q_idx][1];
                const int q_s = qscale_len_tab[q_idx];

                dwtcoef *buf = b->buf + bounds.top * b->stride;

                for (y = bounds.top; y < bounds.bottom; y++) {
                    for (x = bounds.left; x < bounds.right; x++) {
                        uint32_t c_abs = QUANT(FFABS(buf[x]), q_m, q_a, q_s);
                        bits += count_vc2_ue_uint(c_abs);
                        bits += !!c_abs;
                    }
                    buf += b->stride;
                }
''': '                bits += count_subband(s, b, bounds, q_idx);\n','    SliceArgs *slice_args[2];': '    struct SliceArray { SliceArgs *a; } slice_args[2];', 's->slice_args[field]': 's->slice_args[field].a', 's->slice_args[field ^ s->interlaced]': 's->slice_args[field ^ s->interlaced].a', 's->slice_args[0]': 's->slice_args[0].a', 's->slice_args[1]': 's->slice_args[1].a', 's->slice_args[i]': 's->slice_args[i].a'})
m('A64Multi', 'a64multienc'); m('AsvEnc', 'asv faandct fdctdsp jfdctfst jfdctint pixblockdsp asvenc', base='Mpeg12', skip=['get_pixels_8_c', 'asv1_encode_block', 'asv2_encode_block'], patch={'    ff_fdctdsp_init(&a->fdsp, avctx);': '    ff_fdctdsp_init(&a->fdsp, avctx);\n    a->fdsp.fdct = fdct_sse2;', 'static av_cold int encode_init(': 'void fdct_sse2(int16_t *block);\nstatic av_cold int encode_init('}); m('CfhdEnc', 'cfhdencdsp cfhdenc', skip=['horiz_filter', 'vert_filter', 'quantize_band'], patch={
    'static int cfhd_encode_frame(': 'int put_band(CFHDEncContext *s, PutBitContext *pb, const int16_t *data, int width, int stride, int a_width, int height);\nstatic int cfhd_encode_frame(',
    '''                for (int m = 0; m < height; m++) {
                    for (int j = 0; j < stride; j++) {
                        int16_t index = j >= width ? 0 : FFSIGN(data[j]) * lut[FFABS(data[j])];

                        if (index < 0)
                            index += 512;
                        if (index == 0) {
                            count++;
                            continue;
                        } else if (count > 0) {
                            count = put_runcode(pb, count, rb);
                        }
                        put_bits(pb, cb[index].size, cb[index].bits);
                    }

                    data += a_width;
                }
''': '                count = put_band(s, pb, data, width, stride, a_width, height);\n'}); m('MagicYuvEnc', 'magicyuvenc', base='ImgBase', patch={
    'LEFT': 'PRED_LEFT', 'GRADIENT': 'PRED_GRADIENT', 'MEDIAN': 'PRED_MEDIAN',
    'static void magy_huffman_compute_bits(': 'static void sort_probs(PTable *p, int n) { p[n].prob = 0; }\nstatic void magy_huffman_compute_bits(', 'AV_QSORT(prob_table, size, PTable, compare_by_prob);': 'sort_probs(prob_table, size);'}, skip=['sort_probs', 'left_predict', 'gradient_predict', 'median_predict', 'count_usage', 'encode_plane_slice'])

m('ZmbvEnc', 'zmbvenc', skip=['zmbv_me', 'block_cmp'], patch={
    '                        for(i = 0; i < bw2 * c->bypp; i++)\n                            c->work_buf[work_size++] = tsrc[i] ^ tprev[i];\n':
    '                        c2cs_xor(c->work_buf + work_size, tsrc, tprev, bw2 * c->bypp);\n                        work_size += bw2 * c->bypp;\n',
    'static int encode_frame(': 'void c2cs_xor(uint8_t *dst, const uint8_t *a, const uint8_t *b, int n);\nstatic int encode_frame('}); m('MsrleEnc', 'msrleenc'); m('MsVideo1Enc', 'msvideo1enc', skip=['encode_frame']); m('ApngEnc', 'pngenc', base='ImgBase', patch={
    'side_data = av_frame_get_side_data(pict, AV_FRAME_DATA_STEREO3D);': 'if ((ret = c2cs_side_chunk(pict, AV_FRAME_DATA_STEREO3D, s->buf)) > 0)\n        png_write_chunk(&s->bytestream, MKTAG(\'s\', \'T\', \'E\', \'R\'), s->buf, ret);\n#if 0',
    '    if (s->exif_data) {\n        /*': '#endif\n    if (s->exif_data) {\n        /*',
    'side_data = av_frame_get_side_data(pict, AV_FRAME_DATA_CONTENT_LIGHT_LEVEL);': 'if ((ret = c2cs_side_chunk(pict, AV_FRAME_DATA_CONTENT_LIGHT_LEVEL, s->buf)) > 0)\n        png_write_chunk(&s->bytestream, MKTAG(\'c\', \'L\', \'L\', \'I\'), s->buf, ret);\n    if ((ret = c2cs_side_chunk(pict, AV_FRAME_DATA_MASTERING_DISPLAY_METADATA, s->buf)) > 0)\n        png_write_chunk(&s->bytestream, MKTAG(\'m\', \'D\', \'C\', \'V\'), s->buf, ret);\n#if 0',
    '    if (png_get_chrm(': '#endif\n    if (png_get_chrm(', 'entry = av_dict_get(sd->metadata, "name", NULL, 0);': 'entry = c2cs_profile_name(sd);',
    'static int png_write_iccp(': 'int c2cs_side_chunk(const AVFrame *f, int type, uint8_t *buf);\nAVDictionaryEntry *c2cs_profile_name(const AVFrameSideData *sd);\nstatic int png_write_iccp('}, hide=['ff_png_encoder'])
