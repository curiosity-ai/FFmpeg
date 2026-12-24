"""Modules of the speech and miscellaneous audio codecs; format of modules.py."""
def c(*f): return ['libavcodec/' + x + '.c' for x in f]
MODULES = {
    # CELP helpers shared by the speech codecs
    'CelpBase': dict(src=c('celp_filters', 'acelp_filters', 'acelp_vectors', 'celp_math', 'lsp', 'acelp_pitch_delay')),
    'Nellymoser': dict(src=c('nellymoser', 'nellymoserdec', 'nellymoserenc')),
    'Ra144': dict(src=c('ra144', 'ra144dec', 'ra144enc'), base='CelpBase'),
    'AmrNb': dict(src=c('amrnbdec'), base='CelpBase'),
    'AmrWb': dict(src=c('amrwbdec'), base='CelpBase'),
    'G7231': dict(src=c('g723_1', 'g723_1dec', 'g723_1enc'), base='CelpBase'),
    'G729': dict(src=c('g729postfilter', 'g729dec'), base='CelpBase'),
    'Ilbc': dict(src=c('ilbcdec')),
    'Qcelp': dict(src=c('qcelpdec'), base='CelpBase'),
    'Evrc': dict(src=c('evrcdec'), base='CelpBase'),
    'Sipr': dict(src=c('sipr16k', 'sipr'), base='CelpBase'),
    'Speex': dict(src=c('speexdec')),
}
for m in MODULES.values(): m.setdefault('hook', 'SpeechC')
_MISC = {
    'Cook': dict(src=c('cook')),
    'Ralf': dict(src=c('ralf')),
    'Mpc': dict(src=c('mpc', 'mpc7', 'mpc8'), skip=['mpc_synth'], patch={'ff_mpa_synth_init_fixed();': '', 'ff_mpadsp_init(&c->mpadsp);': ''}),
    'Tak': dict(src=c('tak', 'takdsp', 'takdec')),
    'Shorten': dict(src=c('shorten')),
    'Als': dict(src=c('bgmc', 'mlz', 'mpeg4audio', 'mpeg4audio_sample_rates', 'alsdec')),
    'Rka': dict(src=c('rka')),
    'TwinVq': dict(src=c('twinvq', 'twinvqdec', 'metasound'), base='CelpBase'),
    'Qdm2': dict(src=c('qdm2'), skip=['qdm2_synthesis_filter'], patch={'ff_mpa_synth_init_float();': '', 'ff_mpadsp_init(&s->mpadsp);': ''}),
    'Qdmc': dict(src=c('qdmc')),
    'Imc': dict(src=c('imc')),
    'Aptx': dict(src=c('aptx', 'aptxdec', 'aptxenc')),
    'Sbc': dict(src=c('sbc', 'sbcdec', 'sbcdsp', 'sbcenc')),
    'Dsd': dict(src=c('dsd', 'dsddec', 'dsdenc', 'dstdec')),
    'DolbyE': dict(src=c('dolby_e_parse', 'dolby_e'), base='KbdBase'),
    'Hca': dict(src=c('hcadec')),
    'On2Avc': dict(src=c('on2avcdata', 'on2avc')),
    'S302m': dict(src=c('s302m')),
    'S302mEnc': dict(src=c('s302menc')),
    'Siren': dict(src=c('siren')),
    'Qoa': dict(src=c('qoadec')),
    'Osq': dict(src=c('osq')),
    'Mace': dict(src=c('mace')),
    'Dfpwm': dict(src=c('dfpwmdec')),
    'DfpwmEnc': dict(src=c('dfpwmenc')),
    'Bonk': dict(src=c('bonk')),
    'WavArc': dict(src=c('wavarc')),
    'WaveSynth': dict(src=c('ffwavesynth')),
}
for m in _MISC.values(): m.setdefault('hook', 'MiscAudioC')
MODULES.update(_MISC)


def patch(name, d): MODULES[name].setdefault('patch', {}).update(d)


# Structures that C fills through a pointer to their first byte become assignments by index.
_AMR = """
static void c2cs_reorder(%(F)s *f, const uint8_t *data, const uint8_t *ord)
{
    int field_size;
    memset(f, 0, sizeof(*f));
    while ((field_size = *ord++)) {
        int field = 0, at = *ord++ >> 1;
        while (field_size--) {
            int bit = *ord++;
            field = field << 1 | (data[bit >> 3] >> (bit & 7) & 1);
        }
        c2cs_set(f, at, field);
    }
}
"""
patch('AmrNb', {
    '} AMRContext;': '''} AMRContext;
static void c2cs_set(AMRNBFrame *f, int i, int v)
{
    AMRNBSubframe *s;
    if (i < 5) { f->lsf[i] = v; return; }
    i -= 5; s = &f->subframe[i / 13]; i %%= 13;
    if (i == 0) s->p_lag = v; else if (i == 1) s->p_gain = v; else if (i == 2) s->fixed_gain = v; else s->pulses[i - 3] = v;
}
'''.replace('%%', '%') + _AMR % {'F': 'AMRNBFrame'},
    'ff_amr_bit_reorder((uint16_t *) &p->frame, sizeof(AMRNBFrame), buf + 1,': 'c2cs_reorder(&p->frame, buf + 1,',
    """((uint16_t *)&p->frame)[field >> 1] =
            *win++ & ((1 << field_size) - 1);""": 'c2cs_set(&p->frame, field >> 1, *win++ & ((1 << field_size) - 1));'})
patch('AmrWb', {
    '} AMRWBContext;': '''} AMRWBContext;
static void c2cs_set(AMRWBFrame *f, int i, int v)
{
    AMRWBSubFrame *s;
    if (i == 0) { f->vad = v; return; }
    if (i < 8) { f->isp_id[i - 1] = v; return; }
    i -= 8; s = &f->subframe[i / 12]; i = i % 12;
    if (i == 0) s->adap = v; else if (i == 1) s->ltp = v; else if (i == 2) s->vq_gain = v; else if (i == 3) s->hb_gain = v;
    else if (i < 8) s->pul_ih[i - 4] = v; else s->pul_il[i - 8] = v;
}
''' + (_AMR % {'F': 'AMRWBFrame'}).replace('const uint8_t *ord', 'const uint16_t *ord'),
    'ff_amr_bit_reorder((uint16_t *) &ctx->frame, sizeof(AMRWBFrame),': 'c2cs_reorder(&ctx->frame,'})
patch('Qcelp', {
    'static int qcelp_decode_frame(AVCodecContext *avctx, AVFrame *frame,': '''static void c2cs_or(QCELPFrame *f, int i, int v)
{
    if (i < 16) f->cbsign[i] |= v; else if (i < 32) f->cbgain[i - 16] |= v; else if (i < 48) f->cindex[i - 32] |= v;
    else if (i < 52) f->plag[i - 48] |= v; else if (i < 56) f->pfrac[i - 52] |= v; else if (i < 60) f->pgain[i - 56] |= v;
    else if (i < 70) f->lspv[i - 60] |= v; else f->reserved |= v;
}
static int qcelp_decode_frame(AVCodecContext *avctx, AVFrame *frame,''',
    'uint8_t *unpacked_data         = (uint8_t *)&q->frame;': '',
    'unpacked_data[bitmaps->index] |= get_bits(&q->gb, bitmaps->bitlen) << bitmaps->bitpos;':
    'c2cs_or(&q->frame, bitmaps->index, get_bits(&q->gb, bitmaps->bitlen) << bitmaps->bitpos);',
    """    if (q->bitrate == I_F_Q) {
erasure:
""": """    if (q->bitrate != I_F_Q) { q->erasure_count = 0; goto decoded; }
erasure:
""",
    """        apply_pitch_filters(q, outbuffer);
    } else
        q->erasure_count = 0;
""": """        apply_pitch_filters(q, outbuffer);
decoded:
"""})
patch('Evrc', {
    """        uint8_t *p = (uint8_t *) &e->frame;
        for (i = 0; i < sizeof(EVRCAFrame); i++) {
            if (p[i])
                break;
        }
        if (i == sizeof(EVRCAFrame))
""": """        EVRCAFrame *f = &e->frame;
        int any = f->lpc_flag | f->pitch_delay | f->delay_diff | f->energy_gain | f->tty;
        for (i = 0; i < 4; i++) any |= f->lsp[i];
        for (i = 0; i < 3; i++) any |= f->acb_gain[i] | f->fcb_gain[i] | f->fcb_shape[i][0] | f->fcb_shape[i][1] | f->fcb_shape[i][2] | f->fcb_shape[i][3];
        if (!any)
""",
    """    if (error_flag) {
erasure:
""": """    goto decoded;
erasure:
""",
    """        frame_erasure(e, samples);
    }
""": """        frame_erasure(e, samples);
decoded:
"""})
MODULES['G7231']['ptrtables'] = ['dc_lsp']
patch('G7231', {'            goto update;': '{ index = i; max_exp = exp; max_ccr = ccr; max_eng = eng; continue; }', 'update:\n': ''})
MODULES['Ilbc']['ptrtables'] = ['lsf_weight_30ms']
patch('G729', {'s->adsp.scalarproduct_int16 = scalarproduct_int16_c;': ''})
patch('Bonk', {
    """    if (n > buf_size) {
fail:
""": """    goto check;
fail:
""",
    """        return AVERROR_INVALIDDATA;
    }

    *got_frame_ptr = 1;
""": """        return AVERROR_INVALIDDATA;
check:
    if (n > buf_size) goto fail;

    *got_frame_ptr = 1;
"""})
patch('Als', {'if (ctx->chan_data[c] < ctx->chan_data_buffer) {': 'if (0) {', 'ALSChannelData *ch = cd[c];': 'ALSChannelData *ch = ctx->chan_data_buffer + c * ctx->avctx->ch_layout.nb_channels;', 'read_channel_data(ctx, ctx->chan_data[c], c)': 'read_channel_data(ctx, ctx->chan_data_buffer + c * channels, c)', 'ff_mlz_init_dict(avctx, ': 'ff_mlz_init_dict(NULL, '})
patch('DolbyE', {'s->dectx.avctx = s->avctx = avctx;': 's->avctx = avctx;', '(s->avctx, AV_LOG': '(NULL, AV_LOG',
    'c->groups[i] = frm_ofs_tab[seg_id][c->gr_code][i];': 'const DBEGroup *gt = frm_ofs_tab[seg_id][c->gr_code]; c->groups[i] = gt[i];'})
MODULES['DolbyE']['patch'] = {k: v.replace('frm_ofs_tab[seg_id][c->gr_code]', 'c2cs_groups(seg_id * 4 + c->gr_code)') for k, v in MODULES['DolbyE']['patch'].items()}
patch('DolbyE', {'static int parse_channel(': '''static const DBEGroup *c2cs_groups(int i)
{
    switch (i) {
    case 0: return grp_tab_0; case 1: return grp_tab_1; case 2: return grp_tab_2; case 3: return grp_tab_3;
    case 4: return grp_tab_4; case 5: return grp_tab_5; case 6: return grp_tab_6; default: return grp_tab_7;
    }
}
static int parse_channel('''})
patch('Qcelp', {'static int qcelp_decode_frame(AVCodecContext *avctx, AVFrame *frame,': '''static const QCELPBitmap *c2cs_bitmaps(int rate)
{
    switch (rate) {
    case RATE_OCTAVE: return qcelp_rate_octave_bitmap; case RATE_QUARTER: return qcelp_rate_quarter_bitmap;
    case RATE_HALF: return qcelp_rate_half_bitmap; default: return qcelp_rate_full_bitmap;
    }
}
''' + MODULES['Qcelp']['patch']['static int qcelp_decode_frame(AVCodecContext *avctx, AVFrame *frame,'],
    'qcelp_unpacking_bitmaps_per_rate[q->bitrate]': 'c2cs_bitmaps(q->bitrate)'})
_TX = 'void c2cs_tx(AVTXContext *c, av_tx_fn fn, AVComplexFloat *d, AVComplexFloat *x);\n'
patch('Qdm2', {'typedef struct FFTTone {': _TX + 'typedef struct FFTTone {', 'q->rdft_fn(q->rdft_ctx, q->fft.temp[channel], q->fft.complex[channel],\n               sizeof(AVComplexFloat));':
    'c2cs_tx(q->rdft_ctx, q->rdft_fn, q->fft.temp[channel], q->fft.complex[channel]);',
    'memcpy(&q->fft_tones[q->fft_tone_end], tone, sizeof(FFTTone));': 'q->fft_tones[q->fft_tone_end] = *tone;'})
patch('Qdmc', {'typedef struct QDMCContext {': _TX + 'typedef struct QDMCContext {', 's->itx_fn(s->fft_ctx, s->cmplx_out[ch], s->cmplx_in[ch], sizeof(float));': 'c2cs_tx(s->fft_ctx, s->itx_fn, s->cmplx_out[ch], s->cmplx_in[ch]);'})
patch('Rka', {'dst[0]': '(*dst)'})
patch('Speex', {'void *LtpParam;': 'struct LtpParams *LtpParam;', 'const void *innovation_params;': 'const SplitCodebookParams *innovation_params;', 'const void *par,': 'const PARAMS *par,',
    'typedef void (*ltp_unquant_func)(float *, float *, int, int,\n    float, const void *': 'typedef void (*ltp_unquant_func)(float *, float *, int, int,\n    float, const struct LtpParams *',
    'typedef void (*innovation_unquant_func)(float *, const void *': 'typedef void (*innovation_unquant_func)(float *, const SplitCodebookParams *',
    'float pitch_coef, const PARAMS': 'float pitch_coef, const struct LtpParams', 'float pitch_coef,\n                   const PARAMS': 'float pitch_coef,\n                   const struct LtpParams', 'const PARAMS': 'const SplitCodebookParams'})
patch('S302m', {'av_buffer_unref(&s->packet->opaque_ref);': ''})
patch('Sbc', {'.p.profiles            = NULL_IF_CONFIG_SMALL(ff_sbc_profiles),': ''})
MODULES['Sbc']['incpatch'] = {'libavcodec/sbc.h': {'    union {\n        /* raw': '    struct {\n        /* raw'}}
patch('Dsd', {'&frame->data[0], frame->nb_samples': 'frame->data, frame->nb_samples'})
patch('Speex', {'void *state,': 'struct DecoderState *state,', 'speex_std_stereo(GetBitContext *gb, struct DecoderState *state, void *data)': 'speex_std_stereo(GetBitContext *gb, struct DecoderState *state, StereoState *stereo)', 'StereoState *stereo = data;': '', 'typedef struct LtpParams {': 'struct DecoderState;\ntypedef struct LtpParams {', 'int nb_decode(AVCodecContext *, void *,': 'int nb_decode(AVCodecContext *, struct DecoderState *,', 'int sb_decode(AVCodecContext *, void *,': 'int sb_decode(AVCodecContext *, struct DecoderState *,', '(*decode)(AVCodecContext *avctx, void *dec,': '(*decode)(AVCodecContext *avctx, struct DecoderState *dec,', 'void *ptr_st,': 'DecoderState *st,', 'DecoderState *st = ptr_st;': ''})
patch('Tak', {'#define CACHED_BITSTREAM_READER !ARCH_X86_32': '',"""        ret = av_samples_fill_arrays((uint8_t **)s->decoded, NULL,
                                     s->decode_buffer, avctx->ch_layout.nb_channels,
                                     s->nb_samples, AV_SAMPLE_FMT_S32P, 0);
        if (ret < 0)
            return ret;
""": """        for (chan = 0; chan < avctx->ch_layout.nb_channels; chan++)
            s->decoded[chan] = (int32_t *)(s->decode_buffer + chan * (int64_t)(buf_size / avctx->ch_layout.nb_channels));
"""})
patch('WavArc', {"""    if (n > buf_size) {
fail:
""": """    goto check;
fail:
""", """        return AVERROR_INVALIDDATA;
    }

    frame->nb_samples = s->nb_samples;
""": """        return AVERROR_INVALIDDATA;
check:
    if (n > buf_size) goto fail;

    frame->nb_samples = s->nb_samples;
"""})


# offsetof in table initialisers: numbers.
def offsets(module, header, macro, at):
    import os, re
    text = open(os.path.join(os.path.dirname(__file__), '../../..', header), encoding='latin1').read()
    uses = {m.group(0): m for m in re.finditer(macro, text)}
    MODULES[module]['incpatch'] = {header: {k: at(m) for k, m in sorted(uses.items(), key=lambda x: -len(x[0]))}}
_NB = {'p_lag': 0, 'p_gain': 1, 'fixed_gain': 2, 'pulses': 3}
_WB = {'adap': 0, 'ltp': 1, 'vq_gain': 2, 'hb_gain': 3, 'pul_ih': 4, 'pul_il': 8}
_QC = {'cbsign': 0, 'cbgain': 16, 'cindex': 32, 'plag': 48, 'pfrac': 52, 'pgain': 56, 'lspv': 60, 'reserved': 70}
_USE = r'AMR_(?:BIT\((?P<b>lsf|isp_id|vad)|OF\(\s*(?P<s>\d)\s*,\s*(?P<f>\w+))\s*(?:\[\s*(?P<i>\d+)\s*\])?\s*\)'
offsets('AmrNb', 'libavcodec/amrnbdata.h', _USE, lambda m: str(2 * (int(m['i'] or 0) + (0 if m['b'] else 5 + 13 * int(m['s']) + _NB[m['f']]))))
offsets('AmrWb', 'libavcodec/amrwbdata.h', _USE, lambda m: str(2 * (int(m['i'] or 0) + (m['b'] == 'isp_id' if m['b'] else 8 + 12 * int(m['s']) + _WB[m['f']]))))
offsets('Qcelp', 'libavcodec/qcelpdata.h', r'QCELP_OF\((\w+)\s*(?:\[\s*(\d+)\s*\])?, *(\d), *(\d)\)', lambda m: '{%d, %s, %s}' % (_QC[m[1]] + int(m[2] or 0), m[3], m[4]))

# Raw and simple containers
def f(*n): return ['libavformat/' + x + '.c' for x in n]
for m in ('amr', 'aptxdec', 'sbcdec', 'mpc', 'mpc8', 'takdec', 'shortendec', 'dsf/demuxer dsf/muxer', 'qoadec', 'osq', 'wavarc', 'rka', 'bonk', 's337m',
          'g723_1', 'g729dec', 'ilbc'):
    n = 'Fmt_' + m.split()[0].replace('/demuxer', '')
    MODULES[n] = dict(src=f(*m.split()), base='FmtBase', cls=n)
MODULES['Fmt_takdec']['src'].insert(0, 'libavcodec/tak.c')
patch('Fmt_takdec', {'#define CACHED_BITSTREAM_READER !ARCH_X86_32': ''})
patch('Fmt_dsf', {'    .query_codec      = dsf_query_codec,': ''})
patch('Fmt_s337m', {'s337m_get_offset_and_codec(s, ': 's337m_get_offset_and_codec(NULL, '})
# These write little-endian bitstreams (BITSTREAM_WRITER_LE).
for m in ('G7231', 'Nellymoser'):
    MODULES[m].setdefault('incpatch', {})['libavcodec/put_bits.h'] = {'    int bit_left;': '    int bit_left, le;'}
    patch(m, {'    init_put_bits(&pb, ': '    pb.le = 1;\n    init_put_bits(&pb, '})
patch('Aptx', {'for (c = &channels[NB_CHANNELS-1]; c >= channels; c--)\n            for (i = 0; i < NB_SUBBANDS; i++)':
    'for (int n = 0; n < NB_CHANNELS * NB_SUBBANDS; n++) {\n            c = &channels[NB_CHANNELS - 1 - n / NB_SUBBANDS];\n            i = n % NB_SUBBANDS;',
    'min = &c->quantize[map[i]];\n': 'min = &c->quantize[map[i]];\n        }\n'})
# The generator clears the whole structure for a memset of its first part.
patch('Hca', {'    memset(c, 0, offsetof(HCAContext, tx_fn));': '    av_tx_fn fn = c->tx_fn; AVTXContext *tx = c->tx_ctx; AVFloatDSPContext *f = c->fdsp;\n    memset(c, 0, sizeof(*c));\n    c->tx_fn = fn; c->tx_ctx = tx; c->fdsp = f;'})
MODULES['KbdBase'] = dict(src=c('kbdwin', 'mpeg4audio', 'mpeg4audio_sample_rates'))
MODULES['Als'].update(src=c('bgmc', 'mlz', 'alsdec'), base='KbdBase')
MODULES['Ac3Base'] = dict(src=['libavutil/fixed_dsp.c'] + c('ac3', 'ac3dsp', 'ac3tab', 'eac3_data', 'ac3_channel_layout_tab'), base='KbdBase', skip=['ff_ac3dsp_downmix', 'vector_fmul_c', 'vector_fmul_add_c', 'vector_fmul_reverse_c', 'ac3_exponent_min_c',
    'ac3_extract_exponents_c', 'ac3_bit_alloc_calc_bap_c'])
MODULES['Ac3Fixed'] = dict(src=c('ac3_parser', 'ac3dec_data', 'ac3dec_fixed'), base='Ac3Base', hook='MiscAudioC', hide=['ff_ac3_parser'], skip=['ac3_parse_init'],
    patch={'const FFCodecParser ff_ac3_parser': '#if 0\nconst FFCodecParser ff_ac3_parser', '    .close          = ff_parse_close,\n};': '    .close          = ff_parse_close,\n};\n#endif'},
    incpatch={'libavcodec/ac3dec.c': {'    memset(&s->frame_type, 0, sizeof(*s) - offsetof(AC3DecodeContext, frame_type));': '    c2cs_flush(s);', 'static av_cold void ac3_decode_flush': 'void c2cs_flush(AC3DecodeContext *s);\nstatic av_cold void ac3_decode_flush'}})
MODULES['Ac3EncFixed'] = dict(src=c('eac3enc', 'ac3enc', 'ac3enc_fixed'), base='Ac3Base', hook='MiscAudioC', hide=['ff_eac3_encoder'], skip=['ff_eac3_encode_init'],
    incpatch={'libavcodec/ac3enc.h': {'#include "me_cmp.h"': '', '    MECmpContext mecc;\n': ''}},
    patch={'#define AC3ENC_FLOAT 1': '#define AC3ENC_FLOAT 0', 'ff_ac3_float_encode_init(avctx)': '0', '#define OFFSET(param) offsetof(AC3EncodeContext, options.param)\n': '', ' OFFSET(': ' offsetof(AC3EncodeContext, options.', '#include "me_cmp.h"': 'int c2cs_sad16(const uint8_t *a, const uint8_t *b);', 's->mecc.sad[0](NULL, exp, exp - AC3_MAX_COEFS, 16, 16)': 'c2cs_sad16(exp, exp - AC3_MAX_COEFS)', 'ff_me_cmp_init(&s->mecc, avctx);': ''})

# get_sbr() casts a pointer to the first member back to its struct: keep the struct in a field.
MODULES['AacFixed'] = dict(src=['libavcodec/aac/aacdec.c', 'libavcodec/aac/aacdec_fixed.c', 'libavcodec/aac/aacdec_tab.c'] + c('aacsbr_fixed', 'aacsbr_common', 'aacps_common', 'aacps_fixed', 'sbrdsp_fixed',
    'aacpsdsp_fixed', 'aactab', 'adts_header'), base='Ac3Base', hook='MiscAudioC', nullptrs=True, defs=['-Ilibavcodec/aac', '-Ilibavcodec'],
    patch={'    MDCT_INIT(ac->mdct96,   ac->mdct96_fn,     96, 1.0/96);\n': '', '    MDCT_INIT(ac->mdct768,  ac->mdct768_fn,   768, 1.0/768);\n': '', # USAC only
           'held->buf[0]': 'held->data[0]', '    .p.profiles      = NULL_IF_CONFIG_SMALL(ff_aac_profiles),': '', 'av_refstruct_replace(&dst_e->ext.pl_buf, src_e->ext.pl_buf);': '', 'av_refstruct_unref(&dst->usac.elems[i].ext.pl_buf);': '', 'av_refstruct_unref(&ec->ext.pl_buf);': '',
           'decode_audio_specific_config_gb(': 'decode_audio_specific_config_bits(', 'preserve_sbr ? &sbr_state : NULL': 'preserve_sbr ? ac : NULL', '    av_free(sbr_state);\n': '', '    void *sbr_state = NULL;\n': ''},
    incpatch={'config_components.h': {'#define CONFIG_AAC_DECODER 1': '#define CONFIG_AAC_DECODER 0', '#define CONFIG_AAC_LATM_DECODER 1': '#define CONFIG_AAC_LATM_DECODER 0'}, 'libavcodec/aacsbr.h': {'void **scratch': 'AACDecContext *scratch'},
              'libavcodec/cbrt_data.h': {'extern union CBRT': 'extern uint32_t ff_cbrt_tab_fixed[LUT_SIZE];\nextern union CBRT', '#define ff_cbrt_tab_fixed ff_cbrt_tab_internal_fixed.cbrt_tab': ''},
              'libavcodec/aac/aacdec.h': {'typedef struct ChannelElement {\n': 'typedef struct ChannelElement {\n    void *opaque;\n', 'void **scratch': 'AACDecContext *scratch',
                  '    union {\n        struct PredictorStateFixed *RENAME_FIXED(predictor_state);\n        struct PredictorState      *predictor_state;\n    };': '    struct PredictorStateFixed *RENAME_FIXED(predictor_state);'},
              'libavcodec/aac/aacdec_fixed_dequant.h': {'void *log_context': 'AVCodecContext *log_context'},
              'libavcodec/aac/aacdec_dsp_template.c': {'    for (int j = 0; j < samples; j++){\n        che->ch[0]': '    int *c2cs_o0 = che->ch[0].output_fixed, *c2cs_o1 = che->ch[1].output_fixed;\n    for (int j = 0; j < samples; j++){\n        che->ch[0]', 'che->ch[0].output_fixed[j]': 'c2cs_o0[j]', 'che->ch[1].output_fixed[j]': 'c2cs_o1[j]'},
              'libavcodec/aac/aacdec_proc_template.c': {'    union { unsigned u; int s; } v = { previous_val * 1664525u + 1013904223 };\n    return v.s;': '    return (int)(previous_val * 1664525u + 1013904223);'},
              'libavcodec/aacsbr_template.c': {'void **scratch': 'AACDecContext *scratch', """    if (scratch) {
        if (!*scratch)
            *scratch = av_malloc(sizeof(*sbr));
        if (!*scratch)
            return AVERROR(ENOMEM);
        sbr = memcpy(*scratch, sbr, sizeof(*sbr));
    }
""": '    if (scratch) sbr = c2cs_copy_sbr(sbr);\n', 'memcmp(&old_spectrum_params, &sbr->spectrum_params, sizeof(SpectrumParameters))': 'c2cs_params_differ(&old_spectrum_params, &sbr->spectrum_params)', '&((ExtChannelElement*)ch)->sbr': '&((ExtChannelElement*)ch->opaque)->sbr', '    *che = &ext->ch;\n': '    *che = &ext->ch;\n    ext->ch.opaque = ext;\n',
                                               '    memset(sbr, 0, offsetof(SpectralBandReplication, mdct_ana));': '    c2cs_reset_sbr(sbr);',
                                               'static inline SpectralBandReplication *get_sbr': 'int c2cs_params_differ(SpectrumParameters *a, SpectrumParameters *b);\nvoid c2cs_reset_sbr(SpectralBandReplication *sbr);\nSpectralBandReplication *c2cs_copy_sbr(SpectralBandReplication *sbr);\nstatic inline SpectralBandReplication *get_sbr'}})

# Hand-written inner loops (MiscHot.cs)
MODULES['Bonk']['skip'] = ['predictor_calc_error']
MODULES['Aptx']['skip'] = ['aptx_qmf_convolution', 'aptx_prediction_filtering']
MODULES['Dsd']['skip'] = ['build_filter']
patch('Als', {"""    for (; raw_samples < raw_samples_end; raw_samples++) {
        y = 1 << 19;

        for (sb = -opt_order; sb < 0; sb++)
            y += (uint64_t)MUL64(lpc_cof[sb], raw_samples[sb]);

        *raw_samples -= y >> 20;
    }
""": '    c2cs_als_lpc(raw_samples, raw_samples_end, lpc_cof, opt_order);\n', 'static int decode_var_block_data(': 'void c2cs_als_lpc(int32_t *p, int32_t *end, int32_t *c, int order);\nstatic int decode_var_block_data('})
patch('Rka', {"""            for (int i = 0; i < filt.size && i < 15; i++)
                sum += filt.coeffs[i] * (unsigned)src[-i];
            sum = sum * 2U;
            for (int i = 15; i < filt.size; i++)
                sum += filt.coeffs[i] * (unsigned)src[-i];
            sum = sum >> 6;
""": '            sum = c2cs_rka_predict(filt.coeffs, src, filt.size);\n', 'static int decode_filter(': 'int c2cs_rka_predict(int *c, int *src, unsigned size);\nstatic int decode_filter('})
patch('Dsd', {"""    for (i = 0; i < samples_per_frame; i++) {
        for (ch = 0; ch < channels; ch++) {
            const unsigned felem = map_ch_to_felem[ch];
            int16_t (*filter)[256] = s->filter[felem];
            uint8_t *status = s->status[ch];
            int prob, residual, v;

#define F(x) filter[(x)][status[(x)]]
            const int16_t predict = F( 0) + F( 1) + F( 2) + F( 3) +
                                    F( 4) + F( 5) + F( 6) + F( 7) +
                                    F( 8) + F( 9) + F(10) + F(11) +
                                    F(12) + F(13) + F(14) + F(15);
#undef F

            if (!half_prob[ch] || i >= s->fsets.length[felem]) {
                unsigned pelem = map_ch_to_pelem[ch];
                unsigned index = FFABS(predict) >> 3;
                prob = s->probs.coeff[pelem][FFMIN(index, s->probs.length[pelem] - 1)];
            } else {
                prob = 128;
            }

            ac_get(ac, gb, prob, &residual);
            v = ((predict >> 15) ^ residual) & 1;
            dsd[(i >> 3) * channels + ch] |= v << (7 - (i & 0x7 ));

            AV_WL64A(status + 8, (AV_RL64A(status + 8) << 1) | ((AV_RL64A(status) >> 63) & 1));
            AV_WL64A(status, (AV_RL64A(status) << 1) | v);
        }
    }

""": '    c2cs_dst_decode(s, gb, ac, dsd, samples_per_frame, channels, map_ch_to_felem, map_ch_to_pelem, half_prob);\n\n',
    'static int decode_frame(AVCodecContext *avctx, AVFrame *frame,\n                        int *got_frame_ptr, AVPacket *avpkt)\n{\n    unsigned samples': 'void c2cs_dst_decode(DSTContext *s, GetBitContext *gb, ArithCoder *ac, uint8_t *dsd, unsigned samples, int channels, unsigned *felems, unsigned *pelems, unsigned *half);\nstatic int decode_frame(AVCodecContext *avctx, AVFrame *frame,\n                        int *got_frame_ptr, AVPacket *avpkt)\n{\n    unsigned samples'})
patch('Qoa', {"""            for (int si = slice_start; si < slice_end; si += nb_channels) {
                int predicted = qoa_lms_predict(lms);
                int quantized = (slice >> 57) & 0x7;
                int dequantized = qoa_dequant_tab[scalefactor][quantized];
                int reconstructed = av_clip_int16(predicted + dequantized);

                samples[si] = reconstructed;
                slice <<= 3;

                qoa_lms_update(lms, reconstructed, dequantized);
            }
""": '            c2cs_qoa_slice(lms, samples, slice_start, slice_end, nb_channels, slice, scalefactor);\n',
    'static int qoa_decode_frame(': 'void c2cs_qoa_slice(QOAChannel *lms, int16_t *samples, int start, int end, int step, uint64_t slice, int scalefactor);\nstatic int qoa_decode_frame('})
patch('S302m', {'    if (s->bits == 24) {\n        uint8_t  *p': '    if (!s->non_pcm_dec) {\n        c2cs_s302m(frame->data[0], buf, buf_size, s->bits, s->non_pcm_bits);\n    } else if (s->bits == 24) {\n        uint8_t  *p',
    'static int s302m_decode_frame(': 'void c2cs_s302m(uint8_t *dst, const uint8_t *src, int size, int bits, int pcm_bits);\nstatic int s302m_decode_frame('})
MODULES['Als']['skip'] = ['av_normalize_sf_ieee754', 'input_code']
MODULES['AacFixed'].setdefault('skip', []).extend(['sbr_sum64x5_c', 'sbr_qmf_deint_bfly_c', 'sbr_hf_gen_c', 'autocorrelate'])
MODULES['Sbc']['skip'] = ['sbc_analyze_simd', 'sbc_calc_scalefactors']
patch('S302mEnc', {'    if (avctx->bits_per_raw_sample == 24) {\n        const uint32_t *samples': '    if (1) {\n        s->framing_index = c2cs_s302m_pack(o, frame->data[0], frame->nb_samples, nb_channels, avctx->bits_per_raw_sample, s->framing_index);\n    } else if (avctx->bits_per_raw_sample == 24) {\n        const uint32_t *samples',
    'static int s302m_encode2_frame(': 'int c2cs_s302m_pack(uint8_t *dst, const uint8_t *src, int samples, int channels, int bits, int framing);\nstatic int s302m_encode2_frame('})
MODULES['Ra144']['skip'] = ['orthogonalize', 'get_match_score', 'find_best_vect', 'adaptive_cb_search']
MODULES['CelpBase'].setdefault('skip', []).append('ff_celp_lp_synthesis_filterf')

# Delays above 120 make bl_intrp read in front of pitch[]: the fields before it, which are all floats. They are copied to a margin.
patch('Evrc', {
    '    float            pitch[ACB_SIZE + FILTER_ORDER + SUBFRAME_SIZE];': '    float            pitch_mem[32 + ACB_SIZE + FILTER_ORDER + SUBFRAME_SIZE];\n    float           *pitch;',
    '    for (i = 0; i < ACB_SIZE; i++)': '    e->pitch = e->pitch_mem + 32;\n    for (i = 0; i < ACB_SIZE; i++)',
    '    invl = 1.0 / ((float) length);\n    dpr = length;\n\n    /* first': """    e->pitch[-1] = e->avg_fcb_gain;
    e->pitch[-2] = e->avg_acb_gain;
    e->pitch[-3] = e->prev_pitch_delay;
    e->pitch[-4] = e->pitch_delay;
    memcpy(e->pitch - 32, e->postfilter_residual + ACB_SIZE + SUBFRAME_SIZE - 28, 28 * sizeof(float));
    invl = 1.0 / ((float) length);
    dpr = length;

    /* first"""})
MODULES['DolbyE'].setdefault('skip', []).extend(['parse_mantissas', 'transform', 'bit_allocate', 'calc_lowcomp', 'log_add'])
MODULES['TwinVq'].setdefault('skip', []).extend(['eval_lpc_spectrum', 'eval_lpcenv', 'eval_lpcenv_or_interp', 'interpolate', 'twinvq_memset_float', 'dequant'])

# ---- encoders ----
for _n, _s in {'Mp2Enc': ['mpegaudiodata', 'mpegaudiodsp_data', 'mpegaudiotabs', 'mpegaudio', 'mpegaudioenc'], 'WavPackEnc': ['wavpackdata', 'wavpackenc'], 'VorbisEnc': ['vorbis_data', 'vorbis', 'vorbisenc']}.items():
    MODULES[_n] = dict(src=c(*_s), hook='MiscAudioC')
patch('VorbisEnc', {k: '' for k in ['                    assert(!(psize % book->ndimensions));\n', '                    assert(rc->type == 0 || rc->type == 2);\n', '                assert(l != csub);\n', '        assert(cb->lookup);\n', '        assert(cb->ndimensions >= 2);\n', '    assert(book->dimensions);\n']})
patch('VorbisEnc', {'static const int a[] = {0, 1, 2, 2, 3, 3, 4, 4};\n        fc->partition_to_class[i] = a[i]': 'static const int classes[] = {0, 1, 2, 2, 3, 3, 4, 4};\n        fc->partition_to_class[i] = classes[i]',
    'static const int a[] = {\n             93': 'static const int xlist[] = {\n             93', 'fc->list[i].x = a[i - 2]': 'fc->list[i].x = xlist[i - 2]'})
patch('VorbisEnc', {'ff_bufqueue_add(avctx, ': 'ff_bufqueue_add(NULL, '})
patch('Mp2Enc', {"""    union {
        float scale_factor_inv_table[64];
        struct {
            int8_t scale_factor_shift[64];
            unsigned short scale_factor_mult[64];
        };
    };
""": """    float scale_factor_inv_table[64];
    int8_t scale_factor_shift[64];
    unsigned short scale_factor_mult[64];
"""})
patch('WavPackEnc', {'s->decorr_specs = decorr_filters[s->decorr_filter];': """switch (s->decorr_filter) {
    case 0: s->decorr_specs = fast_specs; break;
    case 1: s->decorr_specs = default_specs; break;
    case 2: s->decorr_specs = high_specs; break;
    default: s->decorr_specs = very_high_specs; break;
    }"""})
patch('VorbisEnc', {'vorbis_enc_codebook * book = &venc->codebooks[nbook];\n                    float *buf = coeffs + samples*j + rc->begin + p*psize;\n                    if (nbook == -1)\n                        continue;\n':
    'if (nbook == -1)\n                        continue;\n                    vorbis_enc_codebook * book = &venc->codebooks[nbook];\n                    float *buf = coeffs + samples*j + rc->begin + p*psize;\n'})
MODULES['OpusEnc'] = dict(src=c('opus/tab', 'opus/frame_duration_tab', 'opus/rc', 'opus/pvq', 'opus/celt', 'opus/enc_psy', 'opus/enc'), hook='MiscAudioC')
patch('OpusEnc', {'void *tmp[FF_BUFQUEUE_SIZE];': 'OpusPsyStep *tmp[FF_BUFQUEUE_SIZE];', 'ff_bufqueue_add(avctx, ': 'ff_bufqueue_add(NULL, '})
for m in ('WavPackEnc', 'VorbisEnc'):
    MODULES[m].setdefault('incpatch', {})['libavcodec/put_bits.h'] = {'    int bit_left;': '    int bit_left, le;'}
patch('WavPackEnc', {'    init_put_bits(&s->pb, ': '    s->pb.le = 1;\n    init_put_bits(&s->pb, '})
patch('VorbisEnc', {'    init_put_bits(&pb, ': '    pb.le = 1;\n    init_put_bits(&pb, '})
# The window product reads 8 floats after the samples (times zero).
MODULES['OpusEnc']['incpatch'] = {'libavcodec/opus/celt.h': {'samples)[FFALIGN(CELT_MAX_FRAME_SIZE, 16)]': 'samples)[FFALIGN(CELT_MAX_FRAME_SIZE, 16) + 16]',
    '#include "dsp.h"': '#include "libavcodec/opus/dsp.h"', '#include "rc.h"': '#include "libavcodec/opus/rc.h"'}}
patch('OpusEnc', {'#include "pvq.h"': '#include "libavcodec/opus/celt.h"\n#include "pvq.h"'})

# ---- the remaining decoders and containers ----
for _n, _s in {'Apac': 'apac', 'DssSp': 'dss_sp', 'Ds2': 'ds2', 'DssMixed': 'dss_mixed', 'DvAudio': 'dvaudiodec', 'PcmBluray': 'pcm-bluray', 'PcmDvd': 'pcm-dvd', 'PcmDvda': 'pcm-dvda',
               'PcmBlurayEnc': 'pcm-blurayenc', 'PcmDvdEnc': 'pcm-dvdenc'}.items():
    MODULES[_n] = dict(src=c(_s), hook='MiscAudioC')
for m in ('acedec', 'apac', 'codec2', 'dradec', 'lc3', 'sacddec', 'dss dss_metadata ds2crypto', 'ds2'):
    n = 'Fmt_' + m.split()[0]
    MODULES[n] = dict(src=f(*reversed(m.split())), base='FmtBase', cls=n)
MODULES['Fmt_ds2']['base'] = 'Fmt_dss'
_fpp = '    { "frames_per_packet", "Number of frames to read at a time.", offsetof(Codec2Context, frames_per_packet), AV_OPT_TYPE_INT, {.i64 = 1}, 1, INT_MAX, AV_OPT_FLAG_DECODING_PARAM},\n'
patch('Fmt_codec2', {'static const AVOption codec2_options[] = {\n    FRAMES_PER_PACKET,\n': 'static const AVOption codec2_options[] = {\n' + _fpp,
    '    CODEC2_AVOPTIONS("codec2 mode [mandatory]", Codec2Context, -1, -1, AV_OPT_FLAG_DECODING_PARAM),\n    FRAMES_PER_PACKET,\n':
    '    { "mode", "codec2 mode [mandatory]", offsetof(Codec2Context, mode), AV_OPT_TYPE_INT, {.i64 = -1}, -1, CODEC2_MODE_MAX, .flags = AV_OPT_FLAG_DECODING_PARAM, .unit = "codec2_mode"},\n' +
    ''.join('    { "%s", "%s", 0, AV_OPT_TYPE_CONST, {.i64 = %d}, .flags = AV_OPT_FLAG_DECODING_PARAM, .unit = "codec2_mode"},\n' % (n, n, i) for i, n in enumerate(('3200', '2400', '1600', '1400', '1300', '1200', '700', '700B', '700C'))) + _fpp})
MODULES['Fmt_dss']['src'] = ['libavutil/aes.c', 'libavutil/sha.c', 'libavutil/sha512.c'] + MODULES['Fmt_dss']['src']
MODULES['Fmt_ds2']['skip'] = ['ds2_open_dss']
patch('Fmt_sacddec', {'    static const struct {\n        int offset;\n        const char *key;\n    } texts[]': '    static const struct c2cs_text {\n        int offset;\n        const char *key;\n    } texts[]'})
MODULES['Fmt_sacddec'].update(base='SmallBase', skip=['put_iso8859'])
MODULES['Ftr'] = dict(src=c('ftr'), base='AacFixed', hook='MiscAudioC')
patch('PcmDvda', {'const PCMDVDAHeader *header = (const PCMDVDAHeader *)avpkt->data;': 'PCMDVDAHeader hd, *header = &hd;',
    '    header_size = offsetof(PCMDVDAHeader, first_access_unit_pointer) +': '    hd.private_header_length = avpkt->data[2]; hd.quantization = avpkt->data[6]; hd.sampling_frequency = avpkt->data[7]; hd.channel_assignment = avpkt->data[9];\n    header_size = 3 +'})
patch('DssMixed', {'av_opt_set(sub, "codec_whitelist", avctx->codec_whitelist, 0)': 'av_opt_set(sub, "codec_whitelist", NULL, 0)'})
patch('Fmt_dss', {'memcpy(a->round_key[0].u8, key, KC * 4);': 'for (i = 0; i < KC * 4; i++) a->round_key[i >> 4].u8[i & 15] = key[i];',
    'memcpy((unsigned char*)a->round_key + t, tk, KC * 4);': 'for (i = 0; i < KC * 4 && t + i < 240; i++) a->round_key[(t + i) >> 4].u8[(t + i) & 15] = tk[i >> 2][i & 3];'})
patch('Fmt_lc3', {'check_frame_length(s, ': 'check_frame_length(NULL, '})
patch('Fmt_dss', {'*s1_src = s1_dst + sizeof(*s0);': '*s1_src = (unsigned char*)s0[1].u8 + 3 - s;', '*s3_src = s3_dst + sizeof(*s0);': '*s3_src = (unsigned char*)s0[1].u8 + s + 1;'})

# ---- hand-written inner loops of the encoders: EncoderHot.cs ----
MODULES['OpusEnc']['skip'] = ['ppp_pvq_search_c', 'celt_exp_rotation_impl', 'celt_haar1', 'celt_stereo_ms_decouple', 'celt_stereo_is_decouple', 'celt_calc_theta', 'celt_renormalize_vector',
    'celt_normalize_residual', 'celt_stereo_merge', 'celt_icwrsi']
patch('OpusEnc', {'float *lowband_scratch,\n                                                     int fill, int quant)': 'float *lowband_scratch,\n                                                     int fill, int unused_quant)', 'static av_always_inline uint32_t quant_band_template(CeltPVQ': '#define quant 1\nstatic av_always_inline uint32_t quant_band_template(CeltPVQ'})
MODULES['Mp2Enc']['skip'] = ['filter', 'compute_bit_allocation']
patch('Mp2Enc', {"""            p = &sb_samples[i][0][j];
            vmax = abs(*p);
            for(k=1;k<12;k++) {
                p += SBLIMIT;
                v = abs(*p);
                if (v > vmax)
                    vmax = v;
            }
""": """            vmax = c2cs_peak(&sb_samples[0][0][0], i, j);
""", 'static void compute_scale_factors(': 'int c2cs_peak(const int *samples, int i, int j);\nstatic void compute_scale_factors('})
MODULES['VorbisEnc']['skip'] = ['put_vector']
MODULES['WavPackEnc']['skip'] = ['wavpack_encode_sample', 'decorr_stereo_pass_id2']

patch('OpusEnc', {"""                    for (i = 0; i < N; i++)
                        X[i] = (((int32_t)celt_rng(f)) >> 20);
""": """                    f->seed = c2cs_noise(X, NULL, N, f->seed);
""", """                    for (i = 0; i < N; i++) {
                        /* About 48 dB below the "normal" folding level */
                        X[i] = lowband[i] + (((celt_rng(f)) & 0x8000) ? 1.0f / 256 : -1.0f / 256);
                    }
""": """                    f->seed = c2cs_noise(X, lowband, N, f->seed);
""", """            for (i = 0; i < N; i++)
                lowband_scratch[i] = lowband[i];
""": """            memcpy(lowband_scratch, lowband, N * sizeof(float));
""", """            for (i = 0; i < N0; i++)
                lowband_out[i] = n * X[i];
""": """            c2cs_scale(lowband_out, X, N0, n);
""", 'static av_always_inline uint32_t quant_band_template(CeltPVQ': '#define quant 1\nuint32_t c2cs_noise(float *x, const float *low, int n, uint32_t seed);\nvoid c2cs_scale(float *d, const float *x, int n, float g);\nstatic av_always_inline uint32_t quant_band_template(CeltPVQ',
"""    for (i = 0; i < band_size; i++) {
        err_x += (X[i] - X_orig[i])*(X[i] - X_orig[i]);
        if (Y)
            err_y += (Y[i] - Y_orig[i])*(Y[i] - Y_orig[i]);
    }
""": """    err_x = c2cs_distance(X, X_orig, band_size);
    if (Y)
        err_y = c2cs_distance(Y, Y_orig, band_size);
""", 'static float pvq_band_cost(': 'float c2cs_distance(const float *a, const float *b, int n);\nstatic float pvq_band_cost('})
