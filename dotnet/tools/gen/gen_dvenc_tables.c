/* Tables of the DV video encoder. */
#include "libavcodec/dvenc.c"
#include "emit.h"
int main(void)
{
    HEADER("SharpFF.Codec.Dv", "DvEncTables");
    E(int, "Weight88", dv_weight_88);
    E(int, "Weight248", dv_weight_248);
    E(int, "Weight1080", dv_weight_1080);
    E(int, "Weight720", dv_weight_720);
    E(uint8_t, "QLevels", dv100_qlevels);
    E(int, "QStepInv", dv100_qstep_inv);
    E(uint8_t, "QuantOffset", ff_dv_quant_offset);
    FOOTER();
    return 0;
}
