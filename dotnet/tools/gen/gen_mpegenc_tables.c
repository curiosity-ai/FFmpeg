/* Tables of the H.261, SpeedHQ and Sorenson Video 1 codecs that only the encoders of the port need. */
#include "libavcodec/avcodec.h"
#include "libavcodec/h261data.c"
#include "libavcodec/speedhq.c"
#include "emit.h"
int main(void)
{
    HEADER("SharpFF.Codec.MpegEncode", "MpegEncTables");
    E(uint8_t, "H261MbaCode", ff_h261_mba_code);
    E(uint8_t, "H261MbaBits", ff_h261_mba_bits);
    E(uint8_t, "H261MTypeCode", ff_h261_mtype_code);
    E(uint8_t, "H261MTypeBits", ff_h261_mtype_bits);
    E(uint8_t, "H261Mv", ff_h261_mv_tab);
    E(uint8_t, "H261Cbp", ff_h261_cbp_tab);
    E(uint16_t, "H261Coeff", ff_h261_tcoeff_vlc);
    E(int8_t, "H261Level", ff_h261_tcoeff_level);
    E(int8_t, "H261Run", ff_h261_tcoeff_run);
    E(uint16_t, "SpeedHqVlc", ff_speedhq_vlc_table);
    E(uint8_t, "SpeedHqLevel", ff_speedhq_level);
    E(uint8_t, "SpeedHqRun", ff_speedhq_run);
    FOOTER();
    return 0;
}
