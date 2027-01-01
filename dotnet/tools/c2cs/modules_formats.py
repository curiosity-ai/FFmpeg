"""Small containers that are not tied to games or audio codecs (see modules.py)."""
MODULES = {'SmallBase': dict(src=['libavutil/timecode.c', 'libavcodec/smpte_436m.c', 'libavformat/subtitles.c'], base='FmtBase', noreg=True,
    skip=('ff_text_init_avio', 'ff_subtitles_queue_insert', 'ff_subtitles_queue_finalize', 'cmp_pkt_sub_ts_pos', 'cmp_pkt_sub_pos_ts', 'ff_smil_get_attr_ptr', 'ff_smil_extract_next_text_chunk'))}
FORMATS = """ac4dec ac4enc astcdec astcenc avr bit dauddec daudenc icodec icoenc ktxdec ktxenc fitsdec fitsenc
a64 amvenc iterm2enc s337m msnwc_tcp
mccdec mccenc mlvdec mpjpeg mpjpegdec mvrdec sbgdec tedcaptionsdec  wvenc,wv webpenc apngenc dvenc""".split()
for f in FORMATS:
    MODULES['Fmt_' + f.split(',')[0]] = dict(src=[f'libavformat/{x}.c' for x in f.split(',')], base='SmallBase', cls='Fmt_' + f.split(',')[0], hook='SmallFormats')
MODULES['Fmt_fitsdec']['src'].insert(0, 'libavcodec/fits.c')
MODULES['Fmt_dvenc']['src'].insert(0, 'libavcodec/dv_profile.c')

def patch(f, skip=(), **kw):
    MODULES['Fmt_' + f]['skip'] = skip
    MODULES['Fmt_' + f]['patch'] = {k: v for k, v in kw.get('p', {}).items()}


patch('sbgdec', skip=('alloc_array_elem', 'av_x_if_null'), p={
    'void *log,': 'void *log_ctx,', 'return i - inter->inter;': 'return inter->nb_inter - 1;', '(log, ': '(log_ctx, ', '(log &&': '(log_ctx &&', '.log     = log,': '.log_ctx = log_ctx,', 'void *log;': 'void *log_ctx;', 'p->log,': 'p->log_ctx,',
    '        .err_msg = "",\n': '',
    '    struct ws_interval *i, *ri;': '    struct ws_interval *i; struct ws_interval *ri;',
    'sti->probe_packets = 0;': '',
})
patch('ktxdec', p={
    '#include "avformat.h"': '#include "avformat.h"\nvoid ktx_set_matrix(AVStream *st, int hflip, int vflip);',
    'sd = av_packet_side_data_new(&st->codecpar->coded_side_data,\n                                     &st->codecpar->nb_coded_side_data,\n                                     AV_PKT_DATA_DISPLAYMATRIX,\n                                     9 * sizeof(*matrix), 0);\n        if (!sd)\n            return AVERROR(ENOMEM);\n        matrix = (int32_t *)sd->data;\n        av_display_rotation_set(matrix, 0);\n        av_display_matrix_flip(matrix, hflip, vflip);': 'ktx_set_matrix(st, hflip, vflip);',
})
patch('ktxenc', p={
    '#include "avformat.h"': '#include "avformat.h"\nAVPacketSideData *ktx_get_matrix(const AVStream *st);',
    'av_packet_side_data_get(st->codecpar->coded_side_data,\n                                 st->codecpar->nb_coded_side_data,\n                                 AV_PKT_DATA_DISPLAYMATRIX)': 'ktx_get_matrix(st)',
})
patch('mlvdec', p={
    '#include "avformat.h"': '#include "avformat.h"\nint mlv_open(AVFormatContext *s, AVIOContext **pb, const char *name);',
    'avctx->io_open(avctx, &mlv->pb[i], filename, AVIO_FLAG_READ, NULL)': 'mlv_open(avctx, &mlv->pb[i], filename)',
    'ff_add_index_entry(&vsti->index_entries, &vsti->nb_index_entries,\n                               &vsti->index_entries_allocated_size,\n                               ': 'av_add_index_entry(vst, ',
    'ff_add_index_entry(&asti->index_entries, &asti->nb_index_entries,\n                               &asti->index_entries_allocated_size,\n                               ': 'av_add_index_entry(ast, ',
})
patch('icoenc', p={'av_calloc(ico->nb_images, sizeof(*ico->images))': 'av_mallocz(ico->nb_images * sizeof(*ico->images))'})
patch('tedcaptionsdec', p={'sti->probe_packets = 0;': '', 't = strstr(p->buf, tags[i])': 't = strstr((char*)p->buf, tags[i])'})
patch('mccenc', p={'    .query_codec      = mcc_query_codec,\n': ''})
patch('icoenc', p={
    'av_calloc(ico->nb_images, sizeof(*ico->images))': 'av_mallocz(ico->nb_images * sizeof(*ico->images))',
    'p->format == AV_PIX_FMT_PAL8 && AV_PIX_FMT_RGB32 != AV_PIX_FMT_BGRA': '0',
})
patch('fitsenc', p={'void *value, int *lines_written': 'double value, int *lines_written', 'fmt, *(int *)value': '"%d", (int)value', 'fmt, *(float *)value': '"%g", value',
                    **{f'"{n}", &': f'"{n}", ' for n in 'BITPIX NAXIS NAXIS1 NAXIS2 NAXIS3 PCOUNT GCOUNT DATAMIN DATAMAX BZERO'.split()}})
patch('webpenc', p={'w->last_pkt = ffformatcontext(s)->pkt;': 'w->last_pkt = av_packet_alloc();'})
patch('fitsdec', p={'avcl': 'log_ctx'})
MODULES['Fits'] = dict(src=['libavcodec/fits.c', 'libavcodec/fitsdec.c'], patch={'avcl': 'log_ctx', 'ptr8, &metadata)': 'ptr8, NULL)', 'p->metadata = NULL;': '', 'fits_read_header(avctx, &ptr8, &header, end, &p->metadata)': 'fits_read_header(avctx, &ptr8, &header, end, NULL)'})
for f in 'dirac avs2 avs3 jpeg2000 xbm xwd hdr cri jpegxs misc4 rw2 dnxuc prores_raw'.split():
    MODULES['Parse_' + f] = dict(src=[f'libavcodec/{f}_parser.c'], base=None, root='CLibParser', cls=f'{f}_parser', hook='SmallFormats')
MODULES['Parse_avs2']['src'].insert(0, 'libavcodec/avs2.c')
patch_ = {'av_fast_realloc(pc->buffer, &pc->buffer_size,': 'dirac_grow(pc->buffer, ', '#include "parser_internal.h"': '#include "parser_internal.h"\nvoid *dirac_grow(const uint8_t *p, int size);'}
MODULES['Parse_dirac']['patch'] = patch_
patch('s337m', p={'void *avc': 'void *log_ctx', '(avc)': '(log_ctx)', '(avc,': '(log_ctx,'})
patch('amvenc', p={'ffformatcontext(s)->pkt': 'av_packet_alloc()'})
# do not allocate gigabytes for a damaged size
patch('icodec', p={'if ((ret = av_new_packet(pkt, 14 + image->size)) < 0)': 'if (avio_size(pb) >= 0 && image->size > avio_size(pb) - avio_tell(pb))\n            return AVERROR_INVALIDDATA;\n        if ((ret = av_new_packet(pkt, 14 + image->size)) < 0)'})
MODULES['Parse_jpegxl'] = dict(src=['libavcodec/jpegxl_parse.c', 'libavcodec/jpegxl_parser.c'], base=None, root='CLibParser', cls='jpegxl_parser', hook='SmallFormats',
    patch={'av_calloc(bundle->num_clusters, sizeof(JXLSymbolDistribution))': 'av_mallocz(bundle->num_clusters * sizeof(JXLSymbolDistribution))',
           'void *avctx': 'AVCodecContext *avctx'})
