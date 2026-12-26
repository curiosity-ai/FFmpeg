/* Emits the USAC decoder tables (see generate.sh). */
#include "emit.h"
#include "libavcodec/aactab.c"
#define JAG(name, tab, count) do { printf("    public static readonly ushort[][] %s =\n    [\n", name); \
    for (int r = 0; r < 13; r++) { printf("        ["); for (int i = 0; i <= (count)[r]; i++) printf("%d, ", (tab)[r][i]); printf("],\n"); } printf("    ];\n\n"); } while (0)
int main(void)
{
    HEADER("SharpFF.Codec.Aac", "UsacTables");
    E(uint8_t, "NumSwb768", ff_aac_num_swb_768);
    E(uint8_t, "NumSwb96", ff_aac_num_swb_96);
    E(uint8_t, "TnsMaxBands1024", ff_tns_max_bands_usac_1024);
    E(uint8_t, "TnsMaxBands128", ff_tns_max_bands_usac_128);
    E(int, "SampleRates", ff_aac_usac_samplerate);
    E(float, "MdstFilter", ff_aac_usac_mdst_filt_cur);
    E(uint16_t, "MsbCdfs", ff_aac_ac_msb_cdfs);
    E(uint16_t, "LsbCdfs", ff_aac_ac_lsb_cdfs);
    E(uint8_t, "LookupM", ff_aac_ac_lookup_m);
    E(uint32_t, "HashM", ff_aac_ac_hash_m);
    JAG("SwbOffset768", ff_swb_offset_768, ff_aac_num_swb_768);
    JAG("SwbOffset96", ff_swb_offset_96, ff_aac_num_swb_96);
    FOOTER();
    return 0;
}
