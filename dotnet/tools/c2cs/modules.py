"""Modules: class name -> C files (and options, see c2cs.py).

patch: textual changes to the C file before translation, for constructs without a C# counterpart (goto into a block, arrays carved out of
one allocation, references to packet buffers). They do not change behaviour.
"""
MODULES = {
    # Helpers shared by many codecs; the default base class of the modules below
    'Dsp': dict(src=['libavcodec/' + f + '.c' for f in (
        'blockdsp bswapdsp hpeldsp idctdsp faanidct xvididct simple_idct jrevdct aandcttab mathtables jpegtables jpegquanttables mjpegdec_common lzf '
        'lossless_videodsp binkdsp texturedsp texturedspenc hashtable snappy cga_data huffman elbg msrledec mss12 mss34dsp roqvideo eaidct xface '
        'wma_freqs adpcm_data adx').split()] + ['libavutil/lzo.c', 'libavutil/xga_font_data.c'], base=None, skip=['rgtc1_block_internal', 'rgtc2_block_internal', 'distance_limited', 'nearest_codebook', 'ff_huff_build_tree', 'ff_draw_pc_font', 'ff_simple_idct_put_int16_8bit', 'ff_simple_idct_add_int16_8bit', 'ff_simple_idct_int16_8bit', 'put_signed_pixels_clamped_c', 'dxt1_block_internal', 'dxt3_block_internal', 'dxt5_block_internal', 'ff_apply_vector_2x2'], patch={'uint8_t swapbuf[];': 'uint8_t swapbuf[64];', 
        'int *up;\n    uint16_t *map;': 'int *up = av_malloc_array(stats_size, 2 * sizeof(*up));\n    uint16_t *map = av_malloc_array(stats_size, sizeof(*map));',
        'uint8_t *len;\n    HeapElem *h = av_malloc_array(stats_size,\n                                  sizeof(*h) + 2 * sizeof(up) + 2 * sizeof(len) + sizeof(map));':
            'uint8_t *len = av_malloc_array(stats_size, 2);\n    HeapElem *h = av_malloc_array(stats_size, sizeof(*h));',
        'up  = (int*)(h + stats_size);': '', 'map = (uint16_t*)(up + 2 * stats_size);': '', 'len = (uint8_t*)(map + stats_size);': '',
        'static void do_elbg(': 'int nearest_codebook(ELBGContext *elbg, const int *point, int *best);\nvoid check_range(ELBGContext *elbg, const int *points, int numpoints);\nstatic void do_elbg(',
        'elbg->points = points;\n\n    do {': 'elbg->points = points;\n    check_range(elbg, points, numpoints);\n\n    do {',
        '''int best_dist = distance_limited(elbg->points   + i * elbg->dim,
                                             elbg->codebook + best_idx * elbg->dim,
                                             elbg->dim, INT_MAX);
            for (int k = 0; k < elbg->num_cb; k++) {
                int dist = distance_limited(elbg->points   + i * elbg->dim,
                                            elbg->codebook + k * elbg->dim,
                                            elbg->dim, best_dist);
                if (dist < best_dist) {
                    best_dist = dist;
                    best_idx = k;
                }
            }''': 'int best_dist = nearest_codebook(elbg, elbg->points + i * elbg->dim, &best_idx);',
        'elbgp ? *elbgp : av_mallocz(sizeof(*elbg))': 'elbgp ? *elbgp : (ELBGContext *)av_mallocz(sizeof(*elbg))'}),
    # MPEG-1 blocks for the game codecs
    'Mpeg12': dict(src=['libavcodec/mpeg12.c', 'libavcodec/mpeg12data.c', 'libavcodec/rl.c']),
    # QuickTime and AVI era
    'Cinepak': dict(src=['libavcodec/cinepak.c']),
    'CinepakEnc': dict(src=['libavcodec/cinepakenc.c']),
    'Rpza': dict(src=['libavcodec/rpza.c'], patch={
        'static int rpza_decode_stream(': 'void block4(uint16_t *dst, int stride, const uint16_t *color, GetByteContext *gb);\nvoid block1(uint16_t *dst, int stride, unsigned color);\nint block16(uint16_t *dst, int stride, unsigned first, GetByteContext *gb);\nstatic int rpza_decode_stream(',
        '''for (pixel_y = 0; pixel_y < 4; pixel_y++) {
                    for (pixel_x = 0; pixel_x < 4; pixel_x++){
                        pixels[block_ptr] = colorA;
                        block_ptr++;
                    }
                    block_ptr += row_inc;
                }''': 'block1(pixels + block_ptr, stride, colorA);',
        '''for (pixel_y = 0; pixel_y < 4; pixel_y++) {
                for (pixel_x = 0; pixel_x < 4; pixel_x++){
                    /* We already have color of upper left pixel */
                    if ((pixel_y != 0) || (pixel_x != 0))
                        colorA = bytestream2_get_be16u(&s->gb);
                    pixels[block_ptr] = colorA;
                    block_ptr++;
                }
                block_ptr += row_inc;
            }''': 'colorA = block16(pixels + block_ptr, stride, colorA, &s->gb);',
        '''for (pixel_y = 0; pixel_y < 4; pixel_y++) {
                    uint8_t index = bytestream2_get_byteu(&s->gb);
                    for (pixel_x = 0; pixel_x < 4; pixel_x++){
                        uint8_t idx = (index >> (2 * (3 - pixel_x))) & 0x03;
                        pixels[block_ptr] = color4[idx];
                        block_ptr++;
                    }
                    block_ptr += row_inc;
                }''': 'block4(pixels + block_ptr, stride, color4, &s->gb);'}),
    'RpzaEnc': dict(src=['libavcodec/rpzaenc.c']),
    'Smc': dict(src=['libavcodec/smc.c']),
    'SmcEnc': dict(src=['libavcodec/smcenc.c']),
    'QtrleEnc': dict(src=['libavcodec/qtrleenc.c']),
    'EightBps': dict(src=['libavcodec/8bps.c']),
    'Qdraw': dict(src=['libavcodec/qdrw.c']),
    'Indeo2': dict(src=['libavcodec/indeo2.c']),
    'Indeo3': dict(src=['libavcodec/indeo3.c'], patch={ # one cell per level of the recursion instead of one per call
        'static int parse_bintree(': 'Cell *cell_at(int depth);\nstatic int parse_bintree(', '    Cell    curr_cell;': '    Cell *cell = cell_at(depth);\n#define curr_cell (*cell)', 'static int decode_plane(': '#undef curr_cell\nstatic int decode_plane('}),
    'Indeo45': dict(src=['libavcodec/ivi.c', 'libavcodec/ivi_dsp.c', 'libavcodec/indeo4.c', 'libavcodec/indeo5.c'], skip=['ff_ivi_inverse_slant_8x8']),
    'TrueMotion1': dict(src=['libavcodec/truemotion1.c']),
    'TrueMotion2': dict(src=['libavcodec/truemotion2.c'], skip=['GET_TOK', 'tm2_apply_deltas'], patch={
        'static inline void tm2_hi_res_block(': 'void get_deltas(TM2Context *ctx, int type, int *deltas);\nvoid yuv_row(uint8_t *dst, const int *Y, const int *U, const int *V, int w);\nstatic inline void tm2_hi_res_block(',
        'for (i = 0; i < 16; i++)\n        deltas[i] = GET_TOK(ctx, TM2_L_HI);': 'get_deltas(ctx, TM2_L_HI, deltas);',
        '''for (i = 0; i < w; i++) {
            unsigned y = Y[i], u = U[i >> 1], v = V[i >> 1];
            dst[3*i+0] = av_clip_uint8(y + v);
            dst[3*i+1] = av_clip_uint8(y);
            dst[3*i+2] = av_clip_uint8(y + u);
        }''': 'yuv_row(dst, Y, U, V, w);',
        'static int tm2_read_stream(': 'int read_tokens(TM2Context *ctx, TM2Codes *codes, int *tokens, int toks, int limit);\nstatic int tm2_read_stream(',
        '''for (i = 0; i < toks; i++) {
            if (get_bits_left(&ctx->gb) <= 0) {''': '''i = read_tokens(ctx, &codes, ctx->tokens[stream_id], toks, stream_id <= TM2_MOT ? TM2_DELTAS : INT_MAX);
        for (; i < toks; i++) {
            if (get_bits_left(&ctx->gb) <= 0) {'''}),
    'TrueMotion2Rt': dict(src=['libavcodec/truemotion2rt.c']),
    'FlashSv': dict(src=['libavcodec/flashsv.c'], patch={'av_buffer_replace(&s->keyframedata_buf, avpkt->buf)': '0', 's->keyframedata = avpkt->data;': 's->keyframedata = av_memdup(avpkt->data, avpkt->size + AV_INPUT_BUFFER_PADDING_SIZE);'}),
    'FlashSvEnc': dict(src=['libavcodec/flashsvenc.c'], patch={
        'AVBufferRef    *prev_frame_buf;': 'AVFrame *prev_frame_buf;', 'av_buffer_unref(&s->prev_frame_buf);': 'av_frame_free(&s->prev_frame_buf);',
        'res = av_buffer_replace(&s->prev_frame_buf, pict->buf[0]);': 'if (!s->prev_frame_buf) s->prev_frame_buf = av_frame_alloc();\n    res = av_frame_replace(s->prev_frame_buf, pict);'}),
    'FlashSv2Enc': dict(src=['libavcodec/flashsv2enc.c'], patch={'int *buf_size, z_stream *zstream)': 'unsigned *buf_size, z_stream *zstream)', 's->key_blocks[i].enc += (s->keybuffer - s->encbuffer);': 's->key_blocks[i].enc = s->keybuffer + (s->key_blocks[i].enc - s->encbuffer);'}),
    'Loco': dict(src=['libavcodec/loco.c'], skip=['loco_decode_plane']),
    'Lcl': dict(src=['libavcodec/lcldec.c']),
    'LclEnc': dict(src=['libavcodec/lclenc.c']),
    'Tscc': dict(src=['libavcodec/tscc.c']),
    'CamStudio': dict(src=['libavcodec/cscd.c'], skip=['add_frame_default']),
    'Tscc2': dict(src=['libavcodec/tscc2.c']),
    'Mss1': dict(src=['libavcodec/mss1.c']),
    'Mss2': dict(src=['libavcodec/mss2.c', 'libavcodec/mss2dsp.c'], skip=['wmv9_init', 'decode_wmv9', 'wmv9_end'], patch={
        '    VC1Context     v;\n': '', 'ff_vc1_decode_end(avctx);': 'wmv9_end(avctx);',
        'static av_cold int mss2_decode_end(': 'void wmv9_end(AVCodecContext *avctx);\nstatic av_cold int mss2_decode_end('}),
    'Mss3': dict(src=['libavcodec/mss3.c']),
    'Mss4': dict(src=['libavcodec/mss4.c']),
    'Mscc': dict(src=['libavcodec/mscc.c'], patch={
        'if (ret != Z_OK || zstream->avail_in != 0)\n            goto inflate_error;': 'if (ret != Z_OK || zstream->avail_in != 0)\n            return AVERROR_UNKNOWN;', 'inflate_error:': '',
        'const uint8_t start = avpkt->data[2] ^ avpkt->data[0];': 'uint8_t start[1] = { avpkt->data[2] ^ avpkt->data[0] };', 'zstream->next_in  = &start;': 'zstream->next_in  = start;'}),
    'Fraps': dict(src=['libavcodec/fraps.c'], patch={'static int decode_frame(': 'void row(void *y1, void *y2, void *cr, void *cb, const uint32_t *src, int n);\nstatic int decode_frame(',
        'for (ptrdiff_t x = 0; x < avctx->width; x += 8) {\n                *luma1++ = *buf32++;\n                *luma1++ = *buf32++;\n                *luma2++ = *buf32++;\n                *luma2++ = *buf32++;\n                *cr++    = *buf32++;\n                *cb++    = *buf32++;\n            }': 'row(luma1, luma2, cr, cb, buf32, avctx->width / 8); buf32 += avctx->width / 8 * 6;'}),
    'Vble': dict(src=['libavcodec/vble.c']),
    'Cyuv': dict(src=['libavcodec/cyuv.c']),
    'Aasc': dict(src=['libavcodec/aasc.c']),
    'Ulti': dict(src=['libavcodec/ulti.c']),
    'Vcr1': dict(src=['libavcodec/vcr1.c']),
    'Vmnc': dict(src=['libavcodec/vmnc.c']),
    'Wnv1': dict(src=['libavcodec/wnv1.c']),
    'Xl': dict(src=['libavcodec/xl.c']),
    'ZeroCodec': dict(src=['libavcodec/zerocodec.c']),
    'Kmvc': dict(src=['libavcodec/kmvc.c']),
    'Aura': dict(src=['libavcodec/aura.c'], patch={'static int aura_decode_frame(': 'void row(uint8_t *y, uint8_t *u, uint8_t *v, const uint8_t *src, const int8_t *table, int n);\nstatic int aura_decode_frame(',
        'for (x = 1; x < (avctx->width >> 1); x++) {': 'x = (avctx->width >> 1) - 1;\n row(Y, U, V, buf, delta_table, x);\n if (x > 0) { buf += 2 * x; Y += 2 * x; U += x; V += x; }\n for (x = 1; 0; x++) {'}),
    'Dxtory': dict(src=['libavcodec/dxtory.c'], patch={'static int dxtory_decode_v1_420(': 'void row420(uint8_t *y1, uint8_t *y2, uint8_t *u, uint8_t *v, const uint8_t *src, int width);\nstatic int dxtory_decode_v1_420(',
        'for (w = 0; w < width; w += 2) {\n            AV_COPY16(Y1 + w, src);\n            AV_COPY16(Y2 + w, src + 2);\n            U[w >> 1] = src[4] + 0x80;\n            V[w >> 1] = src[5] + 0x80;\n            src += 6;\n        }': 'row420(Y1, Y2, U, V, src, width); src += width * 3;', 'int *nslices, int *off)': 'int *nslices, uint32_t *off)'}),
    'Fic': dict(src=['libavcodec/fic.c']),
    'Screenpresso': dict(src=['libavcodec/screenpresso.c']),
    'SheerVideo': dict(src=['libavcodec/sheervideo.c']),
    'Lead': dict(src=['libavcodec/leaddec.c']),
    'Mimic': dict(src=['libavcodec/mimic.c']),
    'MobiClip': dict(src=['libavcodec/mobiclip.c']),
    'NotchLc': dict(src=['libavcodec/notchlc.c']),
    'Pixlet': dict(src=['libavcodec/pixlet.c']),
    'ProSumer': dict(src=['libavcodec/prosumer.c']),
    'Rasc': dict(src=['libavcodec/rasc.c']),
    'Tdsc': dict(src=['libavcodec/tdsc.c']),
    'Vqc': dict(src=['libavcodec/vqcdec.c'], skip=['decode_vectors', 'load_coeffs', 'decode_strip', 'transform1', 'transform2']),
    'Wcmv': dict(src=['libavcodec/wcmv.c']),
    'Ylc': dict(src=['libavcodec/ylc.c']),
    'Imm4': dict(src=['libavcodec/imm4.c']),
    'Imm5': dict(src=['libavcodec/imm5.c']),
    'Imm6': dict(src=['libavcodec/imm6.c']),
    'M101': dict(src=['libavcodec/m101.c']),
    'Mvha': dict(src=['libavcodec/mvha.c']),
    'Mwsc': dict(src=['libavcodec/mwsc.c']),
    'Mv30': dict(src=['libavcodec/mv30.c']),
    'MidiVid': dict(src=['libavcodec/midivid.c']),
    'Hap': dict(src=['libavcodec/hapdec.c', 'libavcodec/hap.c']),
    'Dxv': dict(src=['libavcodec/dxv.c'], patch={
        'state = v + 4;\n            goto done;': 'state = v + 4;\n            AV_WL32(dst, AV_RL32(dst - (8 + offset)));\n            AV_WL32(dst + 4, AV_RL32(dst - (4 + offset)));\n            state--;\n            goto end;',
        'done:': '', 'state--;\n    }\n    if (dst - tex_data': 'state--;\n    }\nend:\n    if (dst - tex_data'}),
    'DxvEnc': dict(src=['libavcodec/dxvenc.c']),
    'Dxa': dict(src=['libavcodec/dxa.c']),
    'Escape130': dict(src=['libavcodec/escape130.c'], patch={'static int escape130_decode_frame(': 'void shl2(uint8_t *dst, const uint8_t *src, int n);\nvoid lookup(uint8_t *dst, const uint8_t *src, const uint8_t *table, int n);\nstatic int escape130_decode_frame(',
        'unsigned y[4] = { 0 }, cb': 'uint8_t y[4] = { 0 }; unsigned cb', 'for (i = 0; i < avctx->width; i++)\n            dstY[i] = new_y[i] << 2;': 'shl2(dstY, new_y, avctx->width);',
        'for (i = 0; i < avctx->width / 2; i++) {\n            dstU[i] = chroma_vals[new_cb[i]];\n            dstV[i] = chroma_vals[new_cr[i]];\n        }': 'lookup(dstU, new_cb, chroma_vals, avctx->width / 2); lookup(dstV, new_cr, chroma_vals, avctx->width / 2);'}),
    'Flic': dict(src=['libavcodec/flicvideo.c']),
    'Mvc': dict(src=['libavcodec/mvcdec.c'], skip=['decode_mvc1', 'set_4x4_block', 'mvc2_block'], patch={
        'static int decode_mvc2(': 'void mvc2_block(uint8_t *dst, int linesize, const uint32_t *v, int mask);\nstatic int decode_mvc2(',
        '    MVC2_BLOCK\n ': '    mvc2_block(dst_start + y * linesize + x * 4, linesize, v, mask);\n '}),
    'G2Meet': dict(src=['libavcodec/g2meet.c', 'libavcodec/elsdec.c'], patch={'struct Ladder {': 'struct LadderEntry {', 'ePICPixHashElem *bucket[EPIC_HASH_SIZE];': 'struct { ePICPixHashElem *e; } bucket[EPIC_HASH_SIZE];',
        'hash->bucket[idx]': 'hash->bucket[idx].e', 'hash->bucket[i]': 'hash->bucket[i].e', 'sizeof(**hash->bucket)': 'sizeof(ePICPixHashElem)', '(uint8_t *) ur->rem_rung_list': 'ur->rem_rung_list'}),
    'Scpr': dict(src=['libavcodec/scpr.c']),
    # Raw pixels
    'V210': dict(src=['libavcodec/v210dec.c'], skip=['v210_planar_unpack_c']),
    'V210Enc': dict(src=['libavcodec/v210enc.c'], skip=['v210_planar_pack_8_c', 'v210_planar_pack_10_c']),
    'V210x': dict(src=['libavcodec/v210x.c']),
    'R210': dict(src=['libavcodec/r210dec.c'], patch={
        'static int decode_frame(': 'void unpack_row(uint16_t *hi, uint16_t *mid, uint16_t *lo, const uint32_t *src, int n, int shift, int swap);\nstatic int decode_frame(',
        'for (w = 0; w < avctx->width; w++) {': 'w = avctx->width;\n        unpack_row(r10 && avctx->codec_id != AV_CODEC_ID_R210 ? dstb : dstr, dstg, r10 && avctx->codec_id != AV_CODEC_ID_R210 ? dstr : dstb, src, w, avctx->codec_id == AV_CODEC_ID_R210 || r10 ? 0 : 2, !(avctx->codec_id == AV_CODEC_ID_AVRP || r10 || le));\n        src += w;\n        for (; w < avctx->width; w++) {'}),
    'R210Enc': dict(src=['libavcodec/r210enc.c']),
    'Y41p': dict(src=['libavcodec/y41pdec.c']),
    'Y41pEnc': dict(src=['libavcodec/y41penc.c']),
    'Yuv4': dict(src=['libavcodec/yuv4dec.c'], patch={
        'static int yuv4_decode_frame(': 'void unpack_rows(uint8_t *y1, uint8_t *y2, uint8_t *u, uint8_t *v, const uint8_t *src, int n);\nstatic int yuv4_decode_frame(',
        'for (j = 0; j < (avctx->width + 1) >> 1; j++) {': 'j = (avctx->width + 1) >> 1;\n        unpack_rows(y, y + pic->linesize[0], u, v, src, j);\n        src += 6 * j;\n        for (; j < (avctx->width + 1) >> 1; j++) {'}),
    'Yuv4Enc': dict(src=['libavcodec/yuv4enc.c']),
    'C012v': dict(src=['libavcodec/012v.c'], patch={'static int zero12v_decode_frame(': 'void groups(uint16_t *y, uint16_t *u, uint16_t *v, const uint8_t *src, int n);\nstatic int zero12v_decode_frame(',
        'for (x = 0; x < width; x += 6) {': 'x = FFMAX(FFMIN(width / 6, (line_end - src) / 16), 0);\n groups(y, u, v, src, x); src += x * 16; y += x * 6; u += x * 3; v += x * 3;\n for (x *= 6; x < width; x += 6) {'}),
    'Avrn': dict(src=['libavcodec/avrndec.c']),
    'Avui': dict(src=['libavcodec/avuidec.c']),
    'AvuiEnc': dict(src=['libavcodec/avuienc.c']),
    'BitPacked': dict(src=['libavcodec/bitpacked_dec.c'], patch={
        '#include "codec_internal.h"': '#include "codec_internal.h"\n#include "decode.h"', 'int ret;\n\n    ret = av_image_fill_arrays(frame->data, frame->linesize, avpkt->data,': 'int ret;\n    uint8_t *data[4];\n    int linesize[4];\n\n    ret = av_image_fill_arrays(data, linesize, avpkt->data,',
        'frame->buf[0] = av_buffer_ref(avpkt->buf);\n    if (!frame->buf[0]) {\n        return AVERROR(ENOMEM);\n    }':
            'if ((ret = ff_get_buffer(avctx, frame, 0)) < 0) return ret;\n    av_image_copy(frame->data, frame->linesize, data, linesize, avctx->pix_fmt, avctx->width, avctx->height);'}),
    'BitPackedEnc': dict(src=['libavcodec/bitpacked_enc.c']),
    'CljrEnc': dict(src=['libavcodec/cljrenc.c']),
    'Frwu': dict(src=['libavcodec/frwu.c']),
    'TargaY216': dict(src=['libavcodec/targa_y216dec.c']),
    'XFace': dict(src=['libavcodec/xfacedec.c']),
    'XFaceEnc': dict(src=['libavcodec/xfaceenc.c']),
    # Games: video
    'InterplayVideo': dict(src=['libavcodec/interplayvideo.c'], hook='GameVideo'),
    'Bink': dict(src=['libavcodec/bink.c'], hook='GameVideo'),
    'Smacker': dict(src=['libavcodec/smacker.c'], hook='GameVideo', patch={
        '&h.entries[0].length, sizeof(*h.entries),\n                                           &h.entries[0].value,  sizeof(*h.entries), 1,': 'lens, 1, syms, 1, 1,',
        'err = ff_vlc_init_from_lengths(': 'uint8_t lens[256], syms[256];\n            for (int k = 0; k < h.current; k++) { lens[k] = h.entries[k].length; syms[k] = h.entries[k].value; }\n            err = ff_vlc_init_from_lengths(', 'ret = ff_vlc_init_from_lengths(': 'uint8_t lens[256], syms[256];\n            for (int k = 0; k < h.current; k++) { lens[k] = h.entries[k].length; syms[k] = h.entries[k].value; }\n            ret = ff_vlc_init_from_lengths('}),
    'EaCmv': dict(src=['libavcodec/eacmv.c'], hook='GameVideo'),
    'EaTgv': dict(src=['libavcodec/eatgv.c'], hook='GameVideo'),
    'Idcin': dict(src=['libavcodec/idcinvideo.c'], skip=['idcin_decode_vlcs'], hook='GameVideo'),
    'VmdVideo': dict(src=['libavcodec/vmdvideo.c'], hook='GameVideo'),
    'Vqa': dict(src=['libavcodec/vqavideo.c'], hook='GameVideo'),
    'Xan': dict(src=['libavcodec/xan.c'], hook='GameVideo'),
    'Xxan': dict(src=['libavcodec/xxan.c'], hook='GameVideo'),
    'FourXm': dict(src=['libavcodec/4xm.c'], hook='GameVideo'),
    'Bethsoft': dict(src=['libavcodec/bethsoftvideo.c'], hook='GameVideo'),
    'Bfi': dict(src=['libavcodec/bfi.c'], hook='GameVideo'),
    'BmvVideo': dict(src=['libavcodec/bmvvideo.c'], hook='GameVideo'),
    'C93': dict(src=['libavcodec/c93.c'], hook='GameVideo'),
    'Cdg': dict(src=['libavcodec/cdgraphics.c'], hook='GameVideo'),
    'Cdxl': dict(src=['libavcodec/cdxl.c'], hook='GameVideo'),
    'DsicinVideo': dict(src=['libavcodec/dsicinvideo.c'], hook='GameVideo'),
    'Dfa': dict(src=['libavcodec/dfa.c'], hook='GameVideo'),
    'Gdv': dict(src=['libavcodec/gdv.c'], hook='GameVideo'),
    'Hnm4': dict(src=['libavcodec/hnm4video.c'], hook='GameVideo'),
    'Jv': dict(src=['libavcodec/jvdec.c'], hook='GameVideo'),
    'Mm': dict(src=['libavcodec/mmvideo.c'], hook='GameVideo'),
    'MotionPixels': dict(src=['libavcodec/motionpixels.c'], hook='GameVideo', patch={
        '&mp->codes[mp->codes_count - 1].size,  -(int)sizeof(HuffCode),\n                                       &mp->codes[mp->codes_count - 1].delta, -(int)sizeof(HuffCode), 1,': 'lens, 1, syms, 1, 1,',
        'ret = ff_vlc_init_from_lengths(': 'uint8_t lens[MAX_HUFF_CODES], syms[MAX_HUFF_CODES];\n        for (int k = 0; k < mp->codes_count; k++) { lens[k] = mp->codes[mp->codes_count - 1 - k].size; syms[k] = mp->codes[mp->codes_count - 1 - k].delta; }\n        ret = ff_vlc_init_from_lengths('}),
    'Rl2': dict(src=['libavcodec/rl2.c'], hook='GameVideo'),
    'TiertexSeq': dict(src=['libavcodec/tiertexseqv.c'], hook='GameVideo'),
    'Tmv': dict(src=['libavcodec/tmv.c'], hook='GameVideo'),
    'Txd': dict(src=['libavcodec/txd.c'], hook='GameVideo'),
    'Vb': dict(src=['libavcodec/vb.c'], hook='GameVideo'),
    'Yop': dict(src=['libavcodec/yop.c'], hook='GameVideo'),
    'Argo': dict(src=['libavcodec/argo.c'], hook='GameVideo'),
    'Anm': dict(src=['libavcodec/anm.c'], hook='GameVideo'),
    'Avs': dict(src=['libavcodec/avs.c'], hook='GameVideo'),
    'PafVideo': dict(src=['libavcodec/pafvideo.c'], hook='GameVideo'),
    'Sanm': dict(src=['libavcodec/sanm.c'], hook='GameVideo'),
    'Sga': dict(src=['libavcodec/sga.c'], hook='GameVideo'),
    'CdToons': dict(src=['libavcodec/cdtoons.c'], hook='GameVideo'),
    'EaMad': dict(src=['libavcodec/eamad.c'], hook='GameVideo', base='Mpeg12'),
    'EaTgq': dict(src=['libavcodec/eatgq.c'], hook='GameVideo'),
    'EaTqi': dict(src=['libavcodec/eatqi.c'], hook='GameVideo', base='Mpeg12'),
    'RoqEnc': dict(src=['libavcodec/roqvideoenc.c'], skip=['eval_sse', 'squared_diff_macroblock'], hook='GameVideo'),
    'Nuv': dict(src=['libavcodec/nuv.c', 'libavcodec/rtjpeg.c'], hook='GameVideo'),
    'Mdec': dict(src=['libavcodec/mdec.c'], hook='GameVideo', base='Mpeg12'),
    # Games: audio
    'InterplayAcm': dict(src=['libavcodec/interplayacm.c'], hook='GameAudio'),
    'Dpcm': dict(src=['libavcodec/dpcm.c'], hook='GameAudio'),
    'RoqAudioEnc': dict(src=['libavcodec/roqaudioenc.c'], hook='GameAudio'),
    'BinkAudio': dict(src=['libavcodec/binkaudio.c'], hook='GameAudio'),
    'VmdAudio': dict(src=['libavcodec/vmdaudio.c'], hook='GameAudio'),
    'BmvAudio': dict(src=['libavcodec/bmvaudio.c'], hook='GameAudio'),
    'DsicinAudio': dict(src=['libavcodec/dsicinaudio.c'], hook='GameAudio'),
    'Adpcm': dict(src=['libavcodec/adpcm.c'], hook='GameAudio', skip=['ff_adpcm_ima_qt_expand_nibble'],
        hide=['ff_adpcm_%s_decoder' % n for n in  # hand-written: Pcm/AdpcmDecoder.cs
              'ima_wav ima_qt ima_xbox ima_dk3 ima_dk4 ima_oki ms swf yamaha aica ct'
              ' ima_apc ima_ssi ima_escape ima_apm ima_alp ima_ws ima_cunning sbpro_2 sbpro_3 sbpro_4 afc dtk'.split()], patch={
        'static int adpcm_decode_frame(': 'void expand_block(ADPCMChannelStatus *c, int16_t *dst, int n, int factor1, int factor2, int scale, GetByteContext *gb);\nstatic int adpcm_decode_frame(',
        '''for (int n = 0; n < 14 && (i * 14 + n < nb_samples); n++) {
                    int32_t sampledat;

                    if (n & 1) {
                        sampledat = sign_extend(byte, 4);
                    } else {
                        byte = bytestream2_get_byteu(&gb);
                        sampledat = sign_extend(byte >> 4, 4);
                    }

                    sampledat = ((c->status[ch].sample1 * factor1
                                + c->status[ch].sample2 * factor2) >> 11) + sampledat * (1 << exp);
                    *samples = av_clip_int16(sampledat);
                    c->status[ch].sample2 = c->status[ch].sample1;
                    c->status[ch].sample1 = *samples++;
                }''': 'byte = FFMIN(14, nb_samples - i * 14);\n                expand_block(&c->status[ch], samples, byte, factor1, factor2, 1 << exp, &gb);\n                samples += byte;',
        '''for (int n = 0; n < 16; n++) {
                        int32_t sampledat;

                        if (n & 1) {
                            sampledat = sign_extend(byte, 4);
                        } else {
                            byte = bytestream2_get_byteu(&gb);
                            sampledat = sign_extend(byte >> 4, 4);
                        }

                        sampledat = ((prev1 * factor1 + prev2 * factor2) >> 11) +
                                    sampledat * scale;
                        *samples = av_clip_int16(sampledat);
                        prev2 = prev1;
                        prev1 = *samples++;
                    }''': 'c->status[channel].sample1 = prev1;\n                    c->status[channel].sample2 = prev2;\n                    expand_block(&c->status[channel], samples, 16, factor1, factor2, scale, &gb);\n                    samples += 16;\n                    prev1 = c->status[channel].sample1;\n                    prev2 = c->status[channel].sample2;',
        'if (cs->step_index == step_index) {\n                int diff = predictor - cs->predictor;\n                if (diff < 0)\n                    diff = - diff;\n                if (diff > 0x7f)\n                    goto update;\n            } else {\n            update:':
            'if (cs->step_index != step_index || FFABS(predictor - cs->predictor) > 0x7f) {'}),
    'PafAudio': dict(src=['libavcodec/pafaudio.c'], hook='GameAudio'),
    'WsSnd1': dict(src=['libavcodec/ws-snd1.c'], hook='GameAudio'),
    'EightSvx': dict(src=['libavcodec/8svx.c'], hook='GameAudio'),
    'Vima': dict(src=['libavcodec/vima.c'], hook='GameAudio', base='Adpcm'),
    'Adx': dict(src=['libavcodec/adxdec.c'], hook='GameAudio'),
    'AdxEnc': dict(src=['libavcodec/adxenc.c'], hook='GameAudio'),
    # Other small codecs
    'Agm': dict(src=['libavcodec/agm.c']),
    'Ansi': dict(src=['libavcodec/ansi.c']),
    'Arbc': dict(src=['libavcodec/arbc.c']),
    'BinText': dict(src=['libavcodec/bintext.c']),
    'ClearVideo': dict(src=['libavcodec/clearvideo.c']),
    'Cpia': dict(src=['libavcodec/cpia.c']),
    'Fmvc': dict(src=['libavcodec/fmvc.c']),
    'Kgv1': dict(src=['libavcodec/kgv1dec.c']),
    'Qpeg': dict(src=['libavcodec/qpeg.c']),
    'Rtv1': dict(src=['libavcodec/rtv1.c']),
    'Vmix': dict(src=['libavcodec/vmixdec.c'], patch={'#define CACHED_BITSTREAM_READER !ARCH_X86_32': '',
        # C looks the factor up with the permuted index, and its SIMD IDCT transposes the block: do the same to get the picture of a normal build
        '(unsigned)ac_v * factors[i]': '(unsigned)ac_v * factors[(i & 7) << 3 | i >> 3]'}),
    'Pdv': dict(src=['libavcodec/pdvdec.c']),
    'PdvEnc': dict(src=['libavcodec/pdvenc.c']),
    'Gem': dict(src=['libavcodec/gemdec.c'], patch={'av_reallocp_array(&avctx->priv_data, planes, row_width)': 'av_reallocp_array(&row, planes, row_width)', 'row = avctx->priv_data;': '', 'av_freep(&avctx->priv_data);': ''}),
    'Vbn': dict(src=['libavcodec/vbndec.c']),
    'VbnEnc': dict(src=['libavcodec/vbnenc.c']),
    'Aic': dict(src=['libavcodec/aic.c'], skip=['unquant_block', 'recombine_block']),
    'Msp2': dict(src=['libavcodec/msp2dec.c']),
    'Iff': dict(src=['libavcodec/iff.c']),
    'SgiRle': dict(src=['libavcodec/sgirledec.c']),
    'Cri': dict(src=['libavcodec/cri.c']),
    'Hcom': dict(src=['libavcodec/hcom.c'], hook='GameAudio'),
    'FastAudio': dict(src=['libavcodec/fastaudio.c'], hook='GameAudio'),
    'Misc4': dict(src=['libavcodec/misc4.c'], hook='GameAudio'),
    'AdpcmEnc': dict(src=['libavcodec/adpcmenc.c'], hook='GameAudio', base='Adpcm', hide=['ff_adpcm_ima_qt_encoder', 'ff_adpcm_ima_wav_encoder', 'ff_adpcm_ms_encoder', 'ff_adpcm_swf_encoder', 'ff_adpcm_yamaha_encoder']),
}

# Formats. The shared base has the PCM helpers, the RIFF tag tables and the VOC blocks.
MODULES['FmtBase'] = dict(src=['libavformat/pcm.c', 'libavformat/riff.c', 'libavformat/voc.c', 'libavformat/voc_packet.c', 'libavformat/vocdec.c', 'libavformat/ast.c', 'libavformat/rso.c', 'libavformat/smjpeg.c'], base=None, root='CLibFormat')
FORMATS = """4xm aadec adp ads adxdec aeadec aeaenc afc aixdec alp anm apc apm argo_asf,argo_brp argo_cvg astdec astenc avs bethsoftvid bfi binka bink bmv boadec brstm c93
cdg cdxl cinedec dcstr derf dfa dhav dsicin dxa electronicarts eacdata epafdec filmstripdec filmstripenc flic fsb gdv genh hca hcom hnm hxvs idcin idroqdec idroqenc
ifv imx ipmovie iss jvdec kvag lafdec luodatdec lvfdec mca mgsts mm mmf mods moflex msf mtaf mtv musx mvdec mvi mxg nistspheredec ncdec nspdec nuv paf pmpdec pp_bnk
psxstr pvfdec qcp r3d redspark rl2 rpl rsd rsodec rsoenc scd sdns sdr2 sdsdec sdxdec segafilm segafilmenc serdec sga sierravmd siff smacker smjpegdec smjpegenc smush sol svag svs
thp tiertexseq tmv txd ty usmdec vag vividas vivo vocenc vpk vqf wady wc3movie westwood_aud westwood_audenc westwood_vqa wsddec wvedec xa xmd xmv xvag xwma yop act
3dostr aaxdec acm bintext,tty fwse iff ingenientdec ircam,ircamdec,ircamenc mspdec pdvdec pdvenc soxdec soxenc  frmdec""".split()
for f in FORMATS:
    MODULES['Fmt_' + f.split(',')[0]] = dict(src=[f'libavformat/{x}.c' for x in f.split(',')], base='FmtBase', cls='Fmt_' + f.split(',')[0])
MODULES['Fmt_bintext']['src'].insert(0, 'libavformat/sauce.c')
TTY = '"ans,art,asc,diz,ice,nfo,txt,vt"'
MODULES['Fmt_bintext']['patch'] = {'static const char tty_extensions[31] = ' + TTY + ';': '#define tty_extensions ' + TTY,
    # a compound literal hides the options
    '#define CLASS(name) \\\n(const AVClass[1]){{ \\\n    .class_name     = name, \\\n    .item_name      = av_default_item_name, \\\n    .option         = options, \\\n    .version        = LIBAVUTIL_VERSION_INT, \\\n}}':
        '#define CLASS(name) &bintext_class\nstatic const AVClass bintext_class = { .class_name = "bintext", .item_name = av_default_item_name, .option = options, .version = LIBAVUTIL_VERSION_INT };'}
ID3 = 'ff_id3v2_read(s, ID3v2_DEFAULT_MAGIC, &id3v2_extra_meta, size);'
MODULES['Fmt_iff']['patch'] = {ID3: '#if 0', 'if (size < avio_tell(pb) - orig_pos) {\n                av_log(s, AV_LOG_ERROR, "id3': '#endif\n if (size < avio_tell(pb) - orig_pos) {\n                av_log(s, AV_LOG_ERROR, "id3'}
MODULES['Fmt_ircam']['patch'] = {'ff_codec_get_id(tags, tag)': 'le ? ff_codec_get_id(ff_codec_ircam_le_tags, tag) : ff_codec_get_id(ff_codec_ircam_be_tags, tag)', 'tags        = ff_codec_ircam_le_tags;': '', 'tags        = ff_codec_ircam_be_tags;': ''}
MODULES['Fmt_aadec']['src'].insert(0, 'libavutil/tea.c')
MODULES['Fmt_hxvs']['patch'] = {'ff_add_index_entry(&sti->index_entries,\n                                     &sti->nb_index_entries,\n                                     &sti->index_entries_allocated_size,': 'av_add_index_entry(st,'}
MODULES['Fmt_moflex']['patch'] = {'av_packet_free((AVPacket **)&s->streams[i]->priv_data);': 's->streams[i]->priv_data = NULL;'}
MODULES['Fmt_psxstr']['patch'] = {'pkt->buf = NULL;': ''}
from modules_audio import MODULES as _AUDIO
MODULES.update(_AUDIO)
from modules_formats import MODULES as _FORMATS
MODULES.update(_FORMATS)
from modules_bsf import MODULES as _BSFS
MODULES.update(_BSFS)
from modules_images import MODULES as _IMAGES
MODULES.update(_IMAGES)

MODULES['AdpcmEnc']['patch'] = {"""        PutBitContext pb;
        init_put_bits(&pb, dst, pkt_size);

        av_assert0(avctx->trellis == 0);

        for (int i = 0; i < frame->nb_samples; i++) {
            for (int ch = 0; ch < channels; ch++) {
                put_bits(&pb, 4, adpcm_ima_qt_compress_sample(c->status + ch, *samples++));
            }
        }

        flush_put_bits(&pb);
""": "        c2cs_ima_encode(&c->status[0], &c->status[channels - 1], samples, dst, frame->nb_samples * channels, channels, 0);\n", """        PutBitContext pb;
        init_put_bits(&pb, dst, pkt_size);

        av_assert0(avctx->trellis == 0);

        for (int n = frame->nb_samples / 2; n > 0; n--) {
            for (int ch = 0; ch < channels; ch++) {
                put_bits(&pb, 4, adpcm_ima_qt_compress_sample(c->status + ch, *samples++));
                put_bits(&pb, 4, adpcm_ima_qt_compress_sample(c->status + ch, samples[st]));
            }
            samples += channels;
        }

        flush_put_bits(&pb);
""": "        c2cs_ima_encode(&c->status[0], &c->status[channels - 1], samples, dst, frame->nb_samples / 2 * 2 * channels, channels, 1);\n",
    'static int adpcm_encode_frame(': 'void c2cs_ima_encode(ADPCMChannelStatus *left, ADPCMChannelStatus *right, const int16_t *samples, uint8_t *dst, int count, int channels, int paired);\nstatic int adpcm_encode_frame('}
