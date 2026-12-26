/* Emits the AAC encoder tables (see generate.sh). aacenc.c is included to reach its static tables. */
#include "emit.h"
#include "libavutil/internal.h"
#include "libavcodec/aacenc.c"
#include "libavcodec/kbdwin.h"
#define JAG(type, cs, name, tab, rows, count) do { printf("    public static readonly " cs "[][] %s =\n    [\n", name); \
    for (int r = 0; r < (rows); r++) { const type *p_ = (const type *)(tab)[r]; int n_ = p_ ? (count) : 0; printf("        ["); \
        for (int i = 0; i < n_; i++) printf("%lld, ", (long long)p_[i]); \
        printf("],\n"); } printf("    ];\n\n"); } while (0)
static void layout(const AVChannelLayout *l)
{
    if (l->order == AV_CHANNEL_ORDER_AMBISONIC) printf("Util.ChannelLayout.Ambisonic(%d)", (int)lrint(sqrt(l->nb_channels)) - 1);
    else printf("Util.ChannelLayout.FromMask(0x%llx)", (unsigned long long)l->u.mask);
}
static void bytes(const uint8_t *p, int n) { printf("["); for (int i = 0; i < n; i++) printf("%d, ", p[i]); printf("]"); }
int main(void)
{
    ff_aac_float_common_init();
    HEADER("SharpFF.Codec.Aac", "AacEncTables");
    JAG(uint8_t, "byte", "SwbSize1024", ff_aac_swb_size_1024, 13, ff_aac_num_swb_1024[r]);
    JAG(uint8_t, "byte", "SwbSize128", ff_aac_swb_size_128, 13, ff_aac_num_swb_128[r]);
    JAG(uint8_t, "byte", "ChanConfigs", aac_chan_configs, 14, 6);
    JAG(uint8_t, "byte", "ChanMaps", aac_chan_maps, 14, 16);
    E(uint8_t, "RunValueBitsLong", run_value_bits_long);
    E(uint8_t, "RunValueBitsShort", run_value_bits_short);
    E(uint8_t, "TnsMinSfbShort", tns_min_sfb_short);
    E(uint8_t, "TnsMinSfbLong", tns_min_sfb_long);
    E(uint8_t, "CbOutMap", aac_cb_out_map);
    E(uint8_t, "CbInMap", aac_cb_in_map);
    E(uint8_t, "CbRange", aac_cb_range);
    E(uint8_t, "CbMaxval", aac_cb_maxval);
    E(uint8_t, "MaxvalCb", aac_maxval_cb);
    E(float, "Pow2Sf", ff_aac_pow2sf_tab);
    E(float, "Pow34Sf", ff_aac_pow34sf_tab);
    E(float, "Kbd1024", ff_aac_kbd_long_1024);
    E(float, "Kbd128", ff_aac_kbd_short_128);
    printf("    /// <summary>aac_normal_chan_layouts.</summary>\n    public static readonly Util.ChannelLayout?[] NormalLayouts =\n    [\n");
    for (int i = 0; i < FF_ARRAY_ELEMS(aac_normal_chan_layouts); i++) { printf("        "); if (aac_normal_chan_layouts[i].nb_channels) layout(&aac_normal_chan_layouts[i]); else printf("null"); printf(",\n"); }
    printf("    ];\n\n    /// <summary>aac_pce_configs.</summary>\n    public static readonly PceInfo[] PceConfigs =\n    [\n");
    for (int i = 0; i < FF_ARRAY_ELEMS(aac_pce_configs); i++) {
        const AACPCEInfo *p = &aac_pce_configs[i];
        printf("        new("); layout(&p->layout); printf(", "); bytes(p->num_ele, 4); printf(", "); bytes(p->pairing[0], 24); printf(", ");
        bytes(p->index[0], 32); printf(", "); bytes(p->height[0], 24); printf(", "); bytes(p->config_map, 16); printf(", "); bytes(p->reorder_map, 16); printf("),\n");
    }
    printf("    ];\n");
    FOOTER();
    return 0;
}
