/* Tables of the Snow codec. */
#include "libavcodec/snowdata.h"
#include "emit.h"
int main(void)
{
    HEADER("SharpFF.Codec.Snow", "SnowTables");
    E(uint8_t, "Obmc32", obmc32);
    E(uint8_t, "Obmc16", obmc16);
    E(uint8_t, "Obmc8", obmc8);
    E(uint8_t, "Obmc4", obmc4);
    E(int8_t, "Quant3bA", ff_quant3bA);
    E(uint8_t, "QExp", ff_qexp);
    FOOTER();
    return 0;
}
