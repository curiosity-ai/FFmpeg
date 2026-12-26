/* Tables of the SVQ1 encoder. The code books of levels 0..3 are concatenated: level n starts at 768 * ((1 << n) - 1). */
#include "libavcodec/svq1.c"
#include "libavcodec/svq1enc_cb.h"
#include "emit.h"
static int8_t inter[768 * 15], intra[768 * 15];
int main(void)
{
    for (int l = 0; l < 4; l++) {
        memcpy(inter + 768 * ((1 << l) - 1), ff_svq1_inter_codebooks[l], 768 << l);
        memcpy(intra + 768 * ((1 << l) - 1), ff_svq1_intra_codebooks[l], 768 << l);
    }
    HEADER("SharpFF.Codec.Svq1", "Svq1EncTables");
    E(int8_t, "InterCodebooks", inter);
    E(int8_t, "IntraCodebooks", intra);
    E(int8_t, "InterCodebookSums", svq1_inter_codebook_sum);
    E(int8_t, "IntraCodebookSums", svq1_intra_codebook_sum);
    E(uint8_t, "IntraMultistageVlc", ff_svq1_intra_multistage_vlc);
    E(uint8_t, "InterMultistageVlc", ff_svq1_inter_multistage_vlc);
    E(uint16_t, "IntraMeanVlc", ff_svq1_intra_mean_vlc);
    E(uint16_t, "InterMeanVlc", ff_svq1_inter_mean_vlc);
    E(uint16_t, "FrameSizes", ff_svq1_frame_size_table);
    FOOTER();
    return 0;
}
