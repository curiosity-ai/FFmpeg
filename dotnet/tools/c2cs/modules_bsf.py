"""Bitstream filters (see modules.py): base class CLibBsf in CPort/CBsf.cs."""
import os, re
MODULES = {}
CBS = "sei h264 h265 h266 av1 vp8 vp9 mpeg2 jpeg apv lcevc".split()
SIMPLE = """ahx_to_mp2 chomp dca_core dv_error_marker eac3_core eia608_to_smpte436m hapqa_extract imx_dump_header media100_to_mjpegb mjpeg2jpeg mjpega_dump_header movsub
mpeg4_unpack_bframes opus_metadata pcm_rechunk pgs_frame_merge prores_metadata remove_extradata smpte436m_to_eia608 trim truehd_core vp9_raw_reorder""".split()
MODULES['BsfBase'] = dict(src=[f'libavcodec/{f}.c' for f in 'hap mlp_parse ac3tab ac3_parser av1_parse smpte_436m jpegtables vp8data mpeg12framerate h2645data h264_levels'.split()], base=None, root='CLibBsf', dir='Bsf', noreg=True, patch={'int mpeg2 = ext_n && ext_d;': 'int mpeg2 = 1;', '(void *log, MLPHeader': '(void *log_ctx, MLPHeader', 'hdr->channel_layout = ff_ac3_channel_layout_tab[hdr->channel_mode];': ''},
    skip=('ff_ac3_find_syncword', 'av_ac3_parse_header', 'avpriv_ac3_parse_header', 'ff_ac3_parser', 'ff_av1_packet_split', 'ff_av1_packet_uninit', 'ff_hap_set_chunk_count'))
def bsf(f, src=(), base='BsfBase', **kw):
    MODULES['Bsf_' + f] = dict(src=[f'libavcodec/bsf/{f}.c', *src], base=base, root='CLibBsf', cls=f'Bsf_{f}', ranges=True, **kw)
for f in SIMPLE: bsf(f)

# ---- Dolby Vision: also in BsfBase, structures instead of offsets into one allocation ----
_META = open(os.path.dirname(os.path.abspath(__file__)) + '/../../../libavutil/dovi_meta.h').read()
_META = _META[_META.index('typedef struct AVDOVIMetadata {'):_META.index('/**', _META.index('av_dovi_get_ext('))]
_FLOAT = {'    union { uint32_t u32; float f32; } fpart;\n': '    uint32_t fpart_u32;\n', 'fpart.u32 = get_bits_long(gb, hdr': 'fpart_u32 = get_bits_long(gb, hdr', '| fpart.u32;': '| fpart_u32;',
    'fpart.u32 = get_bits_long(gb, 32);': 'fpart_u32 = get_bits_long(gb, 32);', 'return fpart.f32 *': 'return av_int2float(fpart_u32) *',
    'fpart.f32 = coef / (float) (1LL << hdr->coef_log2_denom);': 'fpart_u32 = av_float2int(coef / (float) (1LL << hdr->coef_log2_denom));', 'hdr->coef_log2_denom, fpart.u32);': 'hdr->coef_log2_denom, fpart_u32);'}
MODULES['BsfBase']['src'] += [f'libavcodec/{f}.c' for f in ('dovi_rpu', 'dovi_rpudec', 'dovi_rpuenc')]
MODULES['BsfBase']['skip'] += ('ff_dovi_attach_side_data', 'ff_dovi_configure', 'ff_dovi_ctx_replace')
MODULES['BsfBase']['patch'] |= {**_FLOAT, 'av_refstruct_allocz(': 'av_mallocz(', '#include "avcodec.h"\n#include "dovi_rpu.h"': '#include "dovi_rpu.h"',
    '#define COPY(t, a, b, last) memcpy(a, b, offsetof(t, last) + sizeof((b)->last))': '#define COPY(t, a, b, last) *(a) = *(b)',
    'memcpy(av_dovi_get_ext(dovi, dovi->num_ext_blocks++), &ext->dm_static[i], ext_sz);': '*av_dovi_get_ext(dovi, dovi->num_ext_blocks++) = ext->dm_static[i];',
    'memcpy(av_dovi_get_ext(dovi, dovi->num_ext_blocks++), &ext->dm_dynamic[i], ext_sz);': '*av_dovi_get_ext(dovi, dovi->num_ext_blocks++) = ext->dm_dynamic[i];',
    'size_t ext_sz = FFMIN(sizeof(AVDOVIDmData), dovi->ext_block_size);': '', 'size_t ext_sz = FFMIN(sizeof(AVDOVIDmData), metadata->ext_block_size);': '',
    'dovi = av_dovi_metadata_alloc(&dovi_size);': 'dovi_size = 1; dovi = av_mallocz(sizeof(*dovi));',
    'static const struct {\n    uint64_t pps;': 'struct DVLevel {\n    uint64_t pps;', '} dv_levels[] = {': '};\nstatic const struct DVLevel dv_levels[] = {',
    'AVPacketSideData **coded_side_data,\n                                      int *nb_coded_side_data)': 'AVCodecParameters *par)', '&par->coded_side_data, &par->nb_coded_side_data);': 'par);', '&avctx->coded_side_data, &avctx->nb_coded_side_data);': 'NULL);',
    'av_cold int ff_dovi_configure(DOVIContext *s, AVCodecContext *avctx)\n{': '#include "avcodec.h"\nav_cold int ff_dovi_configure(DOVIContext *s, AVCodecContext *avctx)\n{',
    'cfg = av_dovi_alloc(&cfg_size);': 'AVDOVIDecoderConfigurationRecord rec = {0}; cfg = &rec;', 'cfg->dv_md_compression = compression;\n': 'cfg->dv_md_compression = compression;\n    dovi_conf_add(par, cfg);\n',
    """    if (!av_packet_side_data_add(coded_side_data,
                                 nb_coded_side_data,
                                 AV_PKT_DATA_DOVI_CONF, cfg, cfg_size, 0)) {
        av_free(cfg);
        return AVERROR(ENOMEM);
    }
""": '',
    """return memcmp(&dm1->signal_eotf, &dm2->signal_eotf,
                  sizeof(AVDOVIColorMetadata) -offsetof(AVDOVIColorMetadata, signal_eotf));""": 'return ' + ' || '.join(f'dm1->{x} != dm2->{x}' for x in '''signal_eotf signal_eotf_param0 signal_eotf_param1
        signal_eotf_param2 signal_bit_depth signal_color_space signal_chroma_format signal_full_range_flag source_min_pq source_max_pq source_diagonal'''.split()) + ';',
    'memcmp(&ext->dm_static[j], dm, sizeof(*dm))': 'cbs_content_differs(&ext->dm_static[j], dm)', 'memcmp(s->vdr[vdr_rpu_id], mapping, sizeof(*mapping))': 'cbs_content_differs(s->vdr[vdr_rpu_id], mapping)',
    '!!memcmp(color, &ff_dovi_color_default, sizeof(*color))': 'cbs_content_differs(color, &ff_dovi_color_default)',
    'memcpy(s->vdr[vdr_rpu_id], mapping, sizeof(*mapping));': '*s->vdr[vdr_rpu_id] = *mapping;', 'memcpy(s->dm, color, sizeof(*color));': '*s->dm = *color;',
    'memcpy(&ext->dm_dynamic[ext->num_dynamic++], dm, ext_sz);': 'ext->dm_dynamic[ext->num_dynamic++] = *dm;', 'memcpy(&ext->dm_static[ext->num_static++], dm, ext_sz);': 'ext->dm_static[ext->num_static++] = *dm;'}
_DOVI = {'libavutil/dovi_meta.h': {_META: '''typedef struct AVDOVIMetadata {
    AVDOVIRpuDataHeader header;
    AVDOVIDataMapping mapping;
    AVDOVIColorMetadata color;
    AVDOVIDmData ext[32];
    int num_ext_blocks;
} AVDOVIMetadata;
#define av_dovi_get_header(data) (&(data)->header)
#define av_dovi_get_mapping(data) (&(data)->mapping)
#define av_dovi_get_color(data) (&(data)->color)
#define av_dovi_get_ext(data, index) (&(data)->ext[index])
void dovi_conf_get(AVDOVIDecoderConfigurationRecord *cfg, const uint8_t *data);
void dovi_conf_put(uint8_t *data, const AVDOVIDecoderConfigurationRecord *cfg);

'''}, 'libavcodec/dovi_rpu.h': {'#define DOVI_MAX_DM_ID 15': '''int cbs_content_differs(const void *payload, const void *payload_ref);
void dovi_conf_add(AVCodecParameters *par, const AVDOVIDecoderConfigurationRecord *cfg);
#define DOVI_MAX_DM_ID 15''', '#include "avcodec.h"': '#include "codec_par.h"\n#include "libavutil/intfloat.h"\n#include "packet.h"'}}
MODULES['BsfBase']['incpatch'] = _DOVI

# ---- coded bitstreams: one class Cbs with the syntax of all codecs, on top of CPort/Cbs.cs ----
def between(t, a, b): i = t.index(a); return t[i:t.index(b, i)]
_I = open(os.path.dirname(os.path.abspath(__file__)) + '/../../../libavcodec/cbs_internal.h').read()
_TRACE = '''#define CBS_TRACE_READ_START() int trace_start = get_bits_count(gbc)
#define CBS_TRACE_READ_END() do { if (ctx->trace_enable) cbs_trace_read(ctx, gbc, trace_start, name, subscripts, value); } while (0)
#define CBS_TRACE_READ_END_NO_SUBSCRIPTS() do { if (ctx->trace_enable) cbs_trace_read(ctx, gbc, trace_start, name, NULL, value); } while (0)
#define CBS_TRACE_READ_END_VALUE_ONLY() do { if (ctx->trace_enable) cbs_trace_read_value(ctx, gbc, trace_start, name, subscripts, value); } while (0)
#define CBS_TRACE_WRITE_START() int trace_start = put_bits_count(pbc)
#define CBS_TRACE_WRITE_END() do { if (ctx->trace_enable) cbs_trace_write(ctx, pbc, trace_start, name, subscripts, value); } while (0)
#define CBS_TRACE_WRITE_END_NO_SUBSCRIPTS() do { if (ctx->trace_enable) cbs_trace_write(ctx, pbc, trace_start, name, NULL, value); } while (0)
#define CBS_TRACE_WRITE_END_VALUE_ONLY() do { if (ctx->trace_enable) cbs_trace_write_value(ctx, pbc, trace_start, name, subscripts, value); } while (0)
void cbs_trace_read(CodedBitstreamContext *ctx, GetBitContext *gbc, int start, cstr name, const int *subscripts, int64_t value);
void cbs_trace_read_value(CodedBitstreamContext *ctx, GetBitContext *gbc, int start, cstr name, const int *subscripts, int64_t value);
void cbs_trace_write(CodedBitstreamContext *ctx, PutBitContext *pbc, int start, cstr name, const int *subscripts, int64_t value);
void cbs_trace_write_value(CodedBitstreamContext *ctx, PutBitContext *pbc, int start, cstr name, const int *subscripts, int64_t value);
const int *cbs_subs(CodedBitstreamContext *ctx, int n, ...);
int cbs_content_differs(const void *payload, const void *payload_ref);
#define allocate_structs(name, n, size) do { if (!name) name = av_calloc(n, sizeof(*name)); } while (0)
AVBufferRef *cbs_fragment_alloc(size_t size);

'''
_TYPES = '''#define TYPE_LIST(...) { __VA_ARGS__ }
#define CBS_UNIT_TYPES(types, structure) { .nb_unit_types = FF_ARRAY_ELEMS((CodedBitstreamUnitType[])TYPE_LIST types), .unit_list = TYPE_LIST types, .content_size = sizeof(structure) }
#define CBS_UNIT_RANGE_POD(a, b, structure) { .nb_unit_types = CBS_UNIT_TYPE_RANGE, .range_start = a, .range_end = b, .content_size = sizeof(structure) }
#define CBS_UNIT_TYPE_POD(type, structure) CBS_UNIT_TYPES((type), structure)
#define CBS_UNIT_TYPES_INTERNAL_REF(types, structure, ref_field) CBS_UNIT_TYPES(types, structure)
#define CBS_UNIT_TYPE_INTERNAL_REF(type, structure, ref_field) CBS_UNIT_TYPES((type), structure)
#define CBS_UNIT_RANGE_INTERNAL_REF(a, b, structure, ref_field) CBS_UNIT_RANGE_POD(a, b, structure)
#define CBS_UNIT_TYPES_COMPLEX(types, structure, free_func) CBS_UNIT_TYPES(types, structure)
#define CBS_UNIT_TYPE_COMPLEX(type, structure, free_func) CBS_UNIT_TYPES((type), structure)
#define CBS_UNIT_TYPE_END_OF_LIST { .nb_unit_types = 0 }

'''
_DESC = '''typedef const struct CodedBitstreamUnitTypeDescriptor {
    int nb_unit_types;
    CodedBitstreamUnitType unit_list[CBS_MAX_LIST_UNIT_TYPES], range_start, range_end;
    cfac content_size;
} CodedBitstreamUnitTypeDescriptor;

'''
_SUBS = {'    void *ptr;\n    int old_count = list->nb_messages_allocated;': '    SEIRawMessage *ptr;\n    int old_count = list->nb_messages_allocated;', '((int[subs + 1]){ subs, __VA_ARGS__ })': 'cbs_subs(ctx, subs __VA_OPT__(,) __VA_ARGS__)', '((int[subs + 1]){subs, __VA_ARGS__})': 'cbs_subs(ctx, subs __VA_OPT__(,) __VA_ARGS__)', 'const char *name': 'cstr name',
    'err = (unit->type == H264_NAL_END_SEQUENCE ?\n                   cbs_h264_read_end_of_sequence :\n                   cbs_h264_read_end_of_stream)(ctx, &gbc, unit->content);':
        'if (unit->type == H264_NAL_END_SEQUENCE) err = cbs_h264_read_end_of_sequence(ctx, &gbc, unit->content); else err = cbs_h264_read_end_of_stream(ctx, &gbc, unit->content);',
    'memcmp(priv->sps[id], unit->content_ref, sizeof(*priv->sps[id]))': 'cbs_content_differs(priv->sps[id], unit->content_ref)',
    # the type of the content is only right after the check
    'H264RawSEI *sei = unit->content;\n            if (unit->type != H264_NAL_SEI)\n                return AVERROR(EINVAL);\n            *list = &sei->': 'if (unit->type != H264_NAL_SEI)\n                return AVERROR(EINVAL);\n            *list = &((H264RawSEI *)unit->content)->',
    'H265RawSEI *sei = unit->content;\n            if (unit->type != HEVC_NAL_SEI_PREFIX &&\n                unit->type != HEVC_NAL_SEI_SUFFIX)\n                return AVERROR(EINVAL);\n            *list = &sei->': 'if (unit->type != HEVC_NAL_SEI_PREFIX &&\n                unit->type != HEVC_NAL_SEI_SUFFIX)\n                return AVERROR(EINVAL);\n            *list = &((H265RawSEI *)unit->content)->',
    'H266RawSEI *sei = unit->content;\n            if (unit->type != VVC_PREFIX_SEI_NUT &&\n                unit->type != VVC_SUFFIX_SEI_NUT)\n                return AVERROR(EINVAL);\n            *list = &sei->': 'if (unit->type != VVC_PREFIX_SEI_NUT &&\n                unit->type != VVC_SUFFIX_SEI_NUT)\n                return AVERROR(EINVAL);\n            *list = &((H266RawSEI *)unit->content)->',
    '    LCEVCRawNAL *nal = unit->content;\n    if (unit->type != LCEVC_NON_IDR_NUT': '    if (unit->type != LCEVC_NON_IDR_NUT', '*list = &nal->process_block_list;': '*list = &((LCEVCRawNAL *)unit->content)->process_block_list;',
    # the assembled fragment goes to the packet by reference
    'frag->data_ref = av_buffer_alloc(size + AV_INPUT_BUFFER_PADDING_SIZE);': 'frag->data_ref = cbs_fragment_alloc(size + AV_INPUT_BUFFER_PADDING_SIZE);'}
_CBSINC = {'libavcodec/cbs_internal.h': {
        between(_I, '#if CBS_TRACE\n', '#define TYPE_LIST'): _TRACE, between(_I, '#define TYPE_LIST', 'extern const CodedBitstreamType'): _TYPES,
        between(_I, 'typedef const struct CodedBitstreamUnitTypeDescriptor', 'typedef struct CodedBitstreamType {'): _DESC, 'const char *name': 'cstr name'},
    'libavcodec/cbs_h2645.h': {'const char *name': 'cstr name'}, 'libavcodec/cbs_sei.h': {'    size_t  size;': '    cfac  size;'}, 'libavcodec/cbs_lcevc.h': {'    size_t  payload_size;': '    cfac  payload_size;'},
    **{f'libavcodec/{h}.h': {} for h in ('cbs', 'cbs_h264', 'cbs_h265', 'cbs_bsf', 'cbs_av1')}, # copies, so that the patched headers next to them are found
    'libavcodec/cbs_h266.h': {'AVBufferRef             *vps_profile_tier_level_ref': 'void *vps_profile_tier_level_ref'},
    # arrays of structures
    'libavcodec/cbs_h265_syntax_template.c': {'allocate(current->hrd_parameters,': 'allocate_structs(current->hrd_parameters, current->vps_num_hrd_parameters,'},
    'libavcodec/cbs_h266_syntax_template.c': {'allocate(current->vps_profile_tier_level,': 'allocate_structs(current->vps_profile_tier_level, current->vps_num_ptls_minus1 + 1,',
        'H266RawVPS *vps = av_refstruct_allocz(sizeof(*vps));': 'H266RawVPS *vps = av_mallocz(sizeof(*vps));'},
    'libavcodec/cbs_av1_syntax_template.c': {'if (rw_buffer_ref) {': 'if (0) { // the data is only valid until the end of the fragment'},
    'libavcodec/cbs_mpeg2_syntax_template.c': {'const char *element_name, const char *marker_name': 'cstr element_name, cstr marker_name'}}
for _x in CBS: # entries that are written without the macros
    _t = open(os.path.dirname(os.path.abspath(__file__)) + f'/../../../libavcodec/cbs_{_x}.c').read()
    for _m in re.finditer(r'^    \{\n        \.nb_unit_types.*?^    \},\n', _t, re.S | re.M):
        _b = _m[0]; _k = lambda r: re.search(r, _b)[1]
        _r = re.search(r'range(?:\.start)?\s*=\s*\{?\s*(?:\.start\s*=\s*)?(\w+),\s*\S*end\s*=\s*(\w+)', _b); _s = _k(r'sizeof\((\w+)\)')
        _SUBS[_b] = f'    CBS_UNIT_RANGE_POD({_r[1]}, {_r[2]}, {_s}),\n' if _r else f'    CBS_UNIT_TYPE_POD({_k(r"list\S*\s*=\W*(\w+)")}, {_s}),\n'
MODULES['Cbs'] = dict(src=[f'libavcodec/cbs_{x}.c' for x in CBS], base='BsfBase', dir='Bsf', ranges=True, sptr=[('f', 'CodedBitstreamType', 'unit_types')], objfields=['content', 'content_ref', 'payload', 'payload_ref', 'cur', 'ph_ref', 'payload_data'], patch=_SUBS, incpatch=_CBSINC)
MODULES['Bsf_eia608_to_smpte436m']['patch'] = {'    static const struct {\n        AVRational': '    struct KnownRate {\n        AVRational', '    } known_frame_rates[] = {': '    };\n    static const struct KnownRate known_frame_rates[] = {'}

for f in 'h264_metadata h265_metadata h266_metadata av1_metadata vp9_metadata mpeg2_metadata apv_metadata lcevc_metadata filter_units h264_redundant_pps jpegapp av1_frame_split'.split():
    bsf(f, base='Cbs', objfields=MODULES['Cbs']['objfields'], incpatch=_CBSINC)
MODULES['Bsf_h265_metadata']['src'].append('libavcodec/h265_profile_level.c')
for f in ('dovi_rpu', 'dovi_split'): bsf(f, base='Cbs', objfields=MODULES['Cbs']['objfields'], incpatch={**_CBSINC, **_DOVI}, sptr=[('f', 'AVCodecParameters', 'coded_side_data')])
MODULES['Bsf_dovi_rpu']['patch'] = {'av_buffer_default_free': 'NULL', 'cfg = (AVDOVIDecoderConfigurationRecord *) sd->data;': 'AVDOVIDecoderConfigurationRecord rec; cfg = &rec; dovi_conf_get(cfg, sd->data);',
    'cfg->dv_md_compression = s->compression;': 'cfg->dv_md_compression = s->compression; dovi_conf_put(sd->data, cfg);'}
MODULES['Bsf_dovi_split']['patch'] = {'cfg = (AVDOVIDecoderConfigurationRecord *)sd->data;': 'AVDOVIDecoderConfigurationRecord rec; cfg = &rec; dovi_conf_get(cfg, sd->data);',
    'dv_profile = cfg->dv_profile;': 'dovi_conf_put(sd->data, cfg); dv_profile = cfg->dv_profile;'}
