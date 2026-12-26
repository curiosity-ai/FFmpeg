/* Emits the AAC tables (see generate.sh). The .c files are included to reach their static tables. */
#include "emit.h"
#include "libavcodec/aactab.c"
#include "libavcodec/aac/aacdec_tab.h"
/* arrays of arrays */
#define JAG(type, cs, name, tab, rows, count) do { printf("    public static readonly " cs "[][] %s =\n    [\n", name); \
    for (int r = 0; r < (rows); r++) { const type *p_ = (const type *)(tab)[r]; int n_ = p_ ? (count) : 0; printf("        ["); \
        for (int i = 0; i < n_; i++) if (ISFLT(*p_)) printf("%.9gf, ", (double)p_[i]); else printf("%lld, ", (long long)p_[i]); \
        printf("],\n"); } printf("    ];\n\n"); } while (0)
int main(void)
{
    static const int tns[4] = { 8, 16, 4, 8 };
    static const int vals[11] = { 3, 3, 3, 3, 9, 9, 8, 8, 13, 13, 16 };
    HEADER("SharpFF.Codec.Aac", "AacTables");
    E(uint8_t, "NumSwb1024", ff_aac_num_swb_1024);
    E(uint8_t, "NumSwb960", ff_aac_num_swb_960);
    E(uint8_t, "NumSwb512", ff_aac_num_swb_512);
    E(uint8_t, "NumSwb480", ff_aac_num_swb_480);
    E(uint8_t, "NumSwb128", ff_aac_num_swb_128);
    E(uint8_t, "PredSfbMax", ff_aac_pred_sfb_max);
    E(uint8_t, "TnsMaxBands1024", ff_tns_max_bands_1024);
    E(uint8_t, "TnsMaxBands512", ff_tns_max_bands_512);
    E(uint8_t, "TnsMaxBands480", ff_tns_max_bands_480);
    E(uint8_t, "TnsMaxBands128", ff_tns_max_bands_128);
    E(uint32_t, "ScalefactorCode", ff_aac_scalefactor_code);
    E(uint8_t, "ScalefactorBits", ff_aac_scalefactor_bits);
    E(float, "LtpCoef", ff_ltp_coef);
    E(float, "EldWindow512", ff_aac_eld_window_512);
    E(float, "EldWindow480", ff_aac_eld_window_480);
    E(int8_t, "TagsPerConfig", ff_tags_per_config);
    printf("    /// <summary>ff_aac_channel_layout_map: [config - 1][16][type, id, position].</summary>\n");
    printf("    public static ReadOnlySpan<byte> ChannelLayoutMap =>\n    ["); for (int i = 0; i < 16 * 16 * 3; i++) printf("%s%d, ", i % 48 ? "" : "\n        ", ((const uint8_t *)ff_aac_channel_layout_map)[i]); printf("\n    ];\n\n");
    printf("    /// <summary>ff_aac_channel_map: [layer][position - 1][6].</summary>\n");
    printf("    public static ReadOnlySpan<short> ChannelMap =>\n    ["); for (int i = 0; i < 3 * 4 * 6; i++) printf("%s%d, ", i % 6 ? "" : "\n        ", ((const int16_t *)ff_aac_channel_map)[i]); printf("\n    ];\n\n");
    JAG(uint16_t, "ushort", "SpectralCodes", ff_aac_spectral_codes, 11, ff_aac_spectral_sizes[r]);
    JAG(uint8_t, "byte", "SpectralBits", ff_aac_spectral_bits, 11, ff_aac_spectral_sizes[r]);
    JAG(uint16_t, "ushort", "CodebookIdx", ff_aac_codebook_vector_idx, 11, ff_aac_spectral_sizes[r]);
    JAG(float, "float", "CodebookVals", ff_aac_codebook_vector_vals, 11, vals[r]);
    JAG(uint16_t, "ushort", "SwbOffset1024", ff_swb_offset_1024, 13, ff_aac_num_swb_1024[r] + 1);
    JAG(uint16_t, "ushort", "SwbOffset960", ff_swb_offset_960, 13, ff_aac_num_swb_960[r] + 1);
    JAG(uint16_t, "ushort", "SwbOffset512", ff_swb_offset_512, 13, ff_aac_num_swb_512[r] + 1);
    JAG(uint16_t, "ushort", "SwbOffset480", ff_swb_offset_480, 13, ff_aac_num_swb_480[r] + 1);
    JAG(uint16_t, "ushort", "SwbOffset128", ff_swb_offset_128, 13, ff_aac_num_swb_128[r] + 1);
    JAG(uint16_t, "ushort", "SwbOffset120", ff_swb_offset_120, 13, ff_aac_num_swb_128[r] + 1);
    JAG(float, "float", "TnsMap", ff_tns_tmp2_map, 4, tns[r]);
    FOOTER();
    return 0;
}
