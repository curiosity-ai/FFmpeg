/* Emits the SBR and parametric stereo tables (see generate.sh). The .c files are included to reach their static tables. */
#include "emit.h"
#define USE_FIXED 0
#include "libavcodec/aac_defines.h"
#include "libavcodec/aacsbr_common.c"
#include "libavcodec/aacsbrdata.h"
#include "libavcodec/aacpsdata.c"
#include "libavcodec/aacps_tablegen.h"
extern const float ff_sbr_noise_table[][2];
int main(void)
{
    static float noise[2][512 + 64], q[2][2][3][50], phi[2][2][50];
    ps_tableinit();
    for (int i = 0; i < 512 + 64; i++) for (int c = 0; c < 2; c++) noise[c][i] = ff_sbr_noise_table[i & 511][c];
    for (int s = 0; s < 2; s++) for (int c = 0; c < 2; c++) for (int k = 0; k < 50; k++) {
        phi[s][c][k] = phi_fract[s][k][c];
        for (int m = 0; m < 3; m++) q[s][c][m][k] = Q_fract_allpass[s][k][m][c];
    }
    HEADER("SharpFF.Codec.Aac", "SbrTables");
    E(int8_t, "FreqOffset", sbr_offset);
    E(float, "WindowDs", sbr_qmf_window_ds);
    E(float, "WindowUs", sbr_qmf_window_us);
    E(uint8_t, "Huffman", sbr_huffman_tab);
    E(uint8_t, "HuffmanSizes", sbr_huffman_nb_codes);
    E(int8_t, "HuffmanOffsets", sbr_vlc_offsets);
    printf("    // Noise table as [re, im][512 + 64], the start repeated at the end.\n");
    E(float, "Noise", noise);
    E(uint8_t, "PsHuffman", aacps_huff_tabs);
    E(uint8_t, "PsHuffmanSizes", huff_sizes);
    E(int8_t, "PsHuffmanOffsets", huff_offset);
    E(int8_t, "KToI20", ff_k_to_i_20);
    E(int8_t, "KToI34", ff_k_to_i_34);
    E(float, "PdReSmooth", pd_re_smooth);
    E(float, "PdImSmooth", pd_im_smooth);
    E(float, "HA", HA);
    E(float, "HB", HB);
    E(float, "Filter20_0", f20_0_8);
    E(float, "Filter34_0", f34_0_12);
    E(float, "Filter34_1", f34_1_8);
    E(float, "Filter34_2", f34_2_4);
    printf("    // Fractional delays as [is34][re, im][link][band] and [is34][re, im][band].\n");
    E(float, "QFract", q);
    E(float, "PhiFract", phi);
    FOOTER();
    return 0;
}
