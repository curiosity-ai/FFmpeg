/* Emits the MPEG audio tables (see generate.sh). The .c files are included to reach their static tables. */
#include "emit.h"
#include "libavcodec/mpegaudiodata.c"
#include "libavcodec/mpegaudiodsp_data.c"
#include "libavcodec/mpegaudiodec_common.c"
#include "libavcodec/mpegaudiotabs.h"
int main(void)
{
    HEADER("SharpFF.Codec.MpegAudio", "MpaTables");
    E(uint16_t, "BitrateTab", ff_mpa_bitrate_tab);
    E(uint16_t, "FreqTab", ff_mpa_freq_tab);
    E(int, "SbLimitTable", ff_mpa_sblimit_table);
    E(int, "QuantSteps", ff_mpa_quant_steps);
    E(int, "QuantBits", ff_mpa_quant_bits);
    E(uint8_t, "AllocTable1", alloc_table_1);
    E(uint8_t, "AllocTable3", alloc_table_3);
    E(uint8_t, "AllocTable4", alloc_table_4);
    E(int, "EnWindow", ff_mpa_enwindow);
    E(uint8_t, "SlenTable", ff_slen_table);
    E(uint8_t, "LsfNsfTable", ff_lsf_nsf_table);
    E(uint8_t, "HuffLens", mpa_hufflens);
    E(uint8_t, "HuffSymbols", mpa_huffsymbols);
    E(uint8_t, "HuffSizesMinusOne", mpa_huff_sizes_minus_one);
    E(uint8_t, "HuffData", ff_mpa_huff_data);
    E(uint8_t, "QuadCodes", mpa_quad_codes);
    E(uint8_t, "QuadBits", mpa_quad_bits);
    E(uint8_t, "BandSizeLong", ff_band_size_long);
    E(uint8_t, "BandSizeShort", ff_band_size_short);
    E(uint8_t, "PreTab", ff_mpa_pretab);
    FOOTER();
    return 0;
}
