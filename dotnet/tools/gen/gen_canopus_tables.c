/* Tables of the Canopus HQ, HQA and HQX codecs. */
#include "libavcodec/hq_hqadata.h"
#include "libavcodec/vlc.h"
#include "libavutil/macros.h"
#undef E
#undef INV
#include "libavcodec/hqxvlc.h"
#undef E
#include "emit.h"

int main(void)
{
    static int profiles[NUM_HQ_PROFILES][6];
    static int nb[NUM_HQX_AC];
    for (int i = 0; i < NUM_HQ_PROFILES; i++) {
        const HQProfile *p = &hq_profile[i];
        int v[6] = { p->tab_offset, p->width, p->height, p->num_slices, p->tab_w, p->tab_h };
        for (int k = 0; k < 6; k++) profiles[i][k] = v[k];
    }
    for (int i = 0; i < NUM_HQX_AC; i++) nb[i] = hqx_ac_nb_elems[i];
    HEADER("SharpFF.Codec.MiscVideo", "CanopusTables");
    E(int, "HqMatrices", qmats);
    E(uint8_t, "HqQuantMap", hq_quant_map);
    E(int16_t, "HqAcSymbols", hq_ac_sym);
    E(uint8_t, "HqAcLengths", hq_ac_lens);
    E(int, "HqProfiles", profiles);
    E(uint8_t, "HqPermutation", hq_perms);
    E(uint16_t, "HqxDc9Codes", dc9_vlc_bits);
    E(uint8_t, "HqxDc9Lengths", dc9_vlc_lens);
    E(uint16_t, "HqxDc10Codes", dc10_vlc_bits);
    E(uint8_t, "HqxDc10Lengths", dc10_vlc_lens);
    E(uint16_t, "HqxDc11Codes", dc11_vlc_bits);
    E(uint8_t, "HqxDc11Lengths", dc11_vlc_lens);
    E(int16_t, "HqxAcSymbols", hqx_ac_run_level);
    E(uint8_t, "HqxAcLengths", hqx_ac_lens);
    E(int, "HqxAcCounts", nb);
    FOOTER();
    return 0;
}
