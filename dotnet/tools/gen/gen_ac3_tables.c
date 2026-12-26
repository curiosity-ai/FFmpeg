/* Emits the AC-3 and E-AC-3 tables (see generate.sh). */
#include "emit.h"
#include "libavcodec/ac3tab.c"
#include "libavcodec/ac3.c"
#include "libavcodec/ac3dec_data.c"
#include "libavcodec/eac3_data.c"
int main(void)
{
    ff_ac3_init_static();
    HEADER("SharpFF.Codec.Ac3", "Ac3Tables");
    E(uint16_t, "FrameSize", ff_ac3_frame_size_tab);
    E(uint8_t, "Channels", ff_ac3_channels_tab);
    E(uint8_t, "DecChannelMap", ff_ac3_dec_channel_map);
    E(uint16_t, "BitRate", ff_ac3_bitrate_tab);
    E(uint8_t, "RematrixBand", ff_ac3_rematrix_band_tab);
    E(uint8_t, "DefaultCplBandStruct", ff_eac3_default_cpl_band_struct);
    E(uint8_t, "DefaultSpxBandStruct", ff_eac3_default_spx_band_struct);
    E(uint8_t, "Bap", ff_ac3_bap_tab);
    E(uint8_t, "Hebap", ff_eac3_hebap_tab);
    E(uint8_t, "SlowDecay", ff_ac3_slow_decay_tab);
    E(uint8_t, "FastDecay", ff_ac3_fast_decay_tab);
    E(uint16_t, "SlowGain", ff_ac3_slow_gain_tab);
    E(uint16_t, "DbPerBit", ff_ac3_db_per_bit_tab);
    E(int16_t, "Floor", ff_ac3_floor_tab);
    E(uint16_t, "FastGain", ff_ac3_fast_gain_tab);
    E(float, "GainLevels", ff_ac3_gain_levels);
    E(float, "GainLevelsLfe", ff_eac3_gain_levels_lfe);
    E(uint8_t, "BandStart", ff_ac3_band_start_tab);
    E(uint8_t, "BinToBand", ff_ac3_bin_to_band_tab);
    E(uint8_t, "LogAdd", ac3_log_add_tab);
    E(uint16_t, "HearingThreshold", ac3_hearing_threshold_tab);
    E(uint8_t, "Ungroup3In5", ff_ac3_ungroup_3_in_5_bits_tab);
    E(uint8_t, "Quantization", ff_ac3_quantization_tab);
    E(uint8_t, "DefaultCoeffs", ff_ac3_default_coeffs);
    E(int32_t, "Bap1Mantissas", ff_ac3_bap1_mantissas);
    E(int32_t, "Bap2Mantissas", ff_ac3_bap2_mantissas);
    E(int32_t, "Bap3Mantissas", ff_ac3_bap3_mantissas);
    E(int32_t, "Bap4Mantissas", ff_ac3_bap4_mantissas);
    E(int32_t, "Bap5Mantissas", ff_ac3_bap5_mantissas);
    E(uint8_t, "BitsVsHebap", ff_eac3_bits_vs_hebap);
    E(int16_t, "GaqRemap1", ff_eac3_gaq_remap_1);
    E(int16_t, "GaqRemap24A", ff_eac3_gaq_remap_2_4_a);
    E(int16_t, "GaqRemap24B", ff_eac3_gaq_remap_2_4_b);
    E(uint8_t, "FrmExpStr", ff_eac3_frm_expstr);
    E(float, "SpxAtten", ff_eac3_spx_atten_tab);
    E(int16_t, "Vq1", vq_hebap1);
    E(int16_t, "Vq2", vq_hebap2);
    E(int16_t, "Vq3", vq_hebap3);
    E(int16_t, "Vq4", vq_hebap4);
    E(int16_t, "Vq5", vq_hebap5);
    E(int16_t, "Vq6", vq_hebap6);
    E(int16_t, "Vq7", vq_hebap7);
    printf("    /// <summary>ff_eac3_custom_channel_map_locations: [i][single, mask].</summary>\n    public static ReadOnlySpan<ulong> ChannelMapLocations =>\n    [");
    for (int i = 0; i < 32; i++) printf("%s0x%llx, ", i % 4 ? "" : "\n        ", (unsigned long long)((const uint64_t *)ff_eac3_custom_channel_map_locations)[i]);
    printf("\n    ];\n\n");
    FOOTER();
}
