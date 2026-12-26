/* Emits the VP3/Theora tables (see generate.sh). */
#include "emit.h"
#include "libavcodec/jpegquanttables.h"
#include "libavcodec/vp3data.h"
#include "libavcodec/vp4data.h"
#define N(t) (sizeof(t) / sizeof((t)[0]))
int main(void)
{
    /* values of all tokens in one array: 1 << coeff_get_bits[token] entries at the offset of the token */
    int16_t values[2048]; uint16_t offsets[32] = { 0 }; int n = 0;
    uint8_t runs[7][2];
    for (int t = 7; t < 32; t++) {
        offsets[t] = n;
        for (int i = 0; i < 1 << coeff_get_bits[t]; i++) values[n++] = coeff_tables[t][i];
    }
    int16_t used[n];
    for (int i = 0; i < n; i++) used[i] = values[i];
    for (int i = 0; i < 7; i++) { runs[i][0] = eob_run_table[i].base; runs[i][1] = eob_run_table[i].bits; }
    HEADER("SharpFF.Codec.Vpx", "Vp3Tables");
    E(uint8_t, "IntraYDequant", vp31_intra_y_dequant);
    E(uint8_t, "InterDequant", vp31_inter_dequant);
    printf("    /// <summary>ff_mjpeg_std_chrominance_quant_tbl, 64 entries.</summary>\n    public static ReadOnlySpan<byte> IntraCDequant =>\n    [");
    for (int i = 0; i < 64; i++) printf("%s%d, ", i % 16 ? "" : "\n        ", ff_mjpeg_std_chrominance_quant_tbl[i]);
    printf("\n    ];\n\n");
    E(uint8_t, "DcScaleFactor", vp31_dc_scale_factor);
    E(uint16_t, "AcScaleFactor", vp31_ac_scale_factor);
    E(uint8_t, "FilterLimitValues", vp31_filter_limit_values);
    E(uint8_t, "SuperblockRunLens", superblock_run_length_vlc_lens);
    E(uint8_t, "FragmentRunLens", fragment_run_length_vlc_len);
    E(uint8_t, "ModeCodeLens", mode_code_vlc_len);
    E(uint8_t, "MotionVectorVlc", motion_vector_vlc_table);
    E(int8_t, "FixedMotionVector", fixed_motion_vector_table);
    E(uint8_t, "EobRun", runs);
    E(uint8_t, "ZeroRunBase", zero_run_base);
    E(uint8_t, "ZeroRunBits", zero_run_get_bits);
    E(uint8_t, "CoeffBits", coeff_get_bits);
    E(uint16_t, "CoeffOffsets", offsets);
    E(int16_t, "CoeffValues", used);
    E(uint8_t, "Bias", vp3_bias);
    E(uint8_t, "Vp4Dequant", vp4_generic_dequant);
    E(uint8_t, "Vp4YDcScaleFactor", vp4_y_dc_scale_factor);
    E(uint8_t, "Vp4UvDcScaleFactor", vp4_uv_dc_scale_factor);
    E(uint16_t, "Vp4AcScaleFactor", vp4_ac_scale_factor);
    E(uint8_t, "Vp4FilterLimitValues", vp4_filter_limit_values);
    E(uint8_t, "Vp4PatternTable", vp4_block_pattern_table_selector);
    E(uint8_t, "Vp4PatternVlc", vp4_block_pattern_vlc);
    E(uint8_t, "Vp4MvTable", vp4_mv_table_selector);
    E(uint8_t, "Vp4MvVlc", vp4_mv_vlc);
    E(uint8_t, "Vp4Bias", vp4_bias);
    FOOTER();
    return 0;
}
