/* Tables of the MPEG-4 part 2 / H.263 / MSMPEG4 family. */
#include "libavcodec/avcodec.h"
#include "libavcodec/h263data.c"
#include "libavcodec/mpeg4data.h"
#include "libavcodec/mpegvideodata.c"
#include "libavcodec/msmpeg4data.c"
#undef FFMAX3
#include "libavcodec/msmpeg4_vc1_data.c"
#include "libavcodec/intrax8huf.h"
#include "libavcodec/wmv2data.c"
#include "emit.h"
int main(void)
{
    HEADER("SharpFF.Codec.Mpeg4", "Mpeg4Tables");
    E(uint8_t, "DcTabLum", ff_mpeg4_DCtab_lum);
    E(uint8_t, "DcTabChrom", ff_mpeg4_DCtab_chrom);
    E(uint16_t, "Mpeg4IntraVlc", ff_mpeg4_intra_vlc);
    E(int8_t, "Mpeg4IntraLevel", ff_mpeg4_intra_level);
    E(int8_t, "Mpeg4IntraRun", ff_mpeg4_intra_run);
    E(uint16_t, "InterRvlc", inter_rvlc);
    E(int8_t, "InterRvlcRun", inter_rvlc_run);
    E(int8_t, "InterRvlcLevel", inter_rvlc_level);
    E(uint16_t, "IntraRvlc", intra_rvlc);
    E(int8_t, "IntraRvlcRun", intra_rvlc_run);
    E(int8_t, "IntraRvlcLevel", intra_rvlc_level);
    E(uint8_t, "SpriteTrajectoryLens", ff_sprite_trajectory_lens);
    E(uint8_t, "MbTypeBTab", ff_mb_type_b_tab);
    E(int16_t, "DefaultIntraMatrix", ff_mpeg4_default_intra_matrix);
    E(int16_t, "DefaultNonIntraMatrix", ff_mpeg4_default_non_intra_matrix);
    E(uint8_t, "YDcScale", ff_mpeg4_y_dc_scale_table);
    E(uint8_t, "CDcScale", ff_mpeg4_c_dc_scale_table);
    E(uint8_t, "DcThreshold", ff_mpeg4_dc_threshold);
    E(uint8_t, "IntraMcbpcCode", ff_h263_intra_MCBPC_code);
    E(uint8_t, "IntraMcbpcBits", ff_h263_intra_MCBPC_bits);
    E(uint8_t, "InterMcbpcCode", ff_h263_inter_MCBPC_code);
    E(uint8_t, "InterMcbpcBits", ff_h263_inter_MCBPC_bits);
    E(uint8_t, "H263MbTypeBTab", ff_h263_mbtype_b_tab);
    E(uint8_t, "CbpcBTab", ff_cbpc_b_tab);
    E(uint8_t, "CbpyTab", ff_h263_cbpy_tab);
    E(uint8_t, "MvTab", ff_mvtab);
    E(uint16_t, "InterVlc", ff_inter_vlc);
    E(int8_t, "InterLevel", ff_inter_level);
    E(int8_t, "InterRun", ff_inter_run);
    E(uint16_t, "AicVlc", intra_vlc_aic);
    E(int8_t, "AicRun", intra_run_aic);
    E(int8_t, "AicLevel", intra_level_aic);
    E(uint16_t, "H263Format", ff_h263_format);
    E(uint8_t, "AicDcScale", ff_aic_dc_scale_table);
    E(uint8_t, "ModifiedQuant", ff_modified_quant_tab);
    E(uint8_t, "H263ChromaQscale", ff_h263_chroma_qscale_table);
    E(uint16_t, "MbaMax", ff_mba_max);
    E(uint8_t, "MbaLength", ff_mba_length);
    E(int, "PixelAspect", ff_h263_pixel_aspect);
    E(uint8_t, "ConstDcScale", ff_mpeg12_dc_scale_table);
    E(uint8_t, "AltHorizontalScan", ff_alternate_horizontal_scan);
    E(uint8_t, "AltVerticalScan", ff_alternate_vertical_scan);
    E(uint32_t, "MbNonIntra", ff_table_mb_non_intra);
    E(uint32_t, "MbNonIntra2", table_mb_non_intra2);
    E(uint32_t, "MbNonIntra3", table_mb_non_intra3);
    E(uint32_t, "MbNonIntra4", table_mb_non_intra4);
    E(uint16_t, "Ms0Vlc", table0_vlc); E(int8_t, "Ms0Level", table0_level); E(int8_t, "Ms0Run", table0_run);
    E(uint16_t, "Ms1Vlc", table1_vlc); E(int8_t, "Ms1Level", table1_level); E(int8_t, "Ms1Run", table1_run);
    E(uint16_t, "Ms2Vlc", table2_vlc); E(int8_t, "Ms2Level", table2_level); E(int8_t, "Ms2Run", table2_run);
    E(uint16_t, "Ms4Vlc", table4_vlc); E(int8_t, "Ms4Level", table4_level); E(int8_t, "Ms4Run", table4_run);
    E(uint16_t, "MsMv0", ff_msmp4_mv_table0); E(uint8_t, "MsMv0Lens", ff_msmp4_mv_table0_lens);
    E(uint16_t, "MsMv1", ff_msmp4_mv_table1); E(uint8_t, "MsMv1Lens", ff_msmp4_mv_table1_lens);
    E(uint8_t, "V2MbType", ff_v2_mb_type);
    E(uint8_t, "V2IntraCbpc", ff_v2_intra_cbpc);
    E(uint8_t, "Wmv1YDcScale", ff_wmv1_y_dc_scale_table);
    E(uint8_t, "Wmv1CDcScale", ff_wmv1_c_dc_scale_table);
    E(uint8_t, "OldFfYDcScale", ff_old_ff_y_dc_scale_table);
    E(uint8_t, "InterIntra", ff_table_inter_intra);
    E(uint16_t, "MsMbI", ff_msmp4_mb_i_table);
    E(uint32_t, "MsDc", ff_msmp4_dc_tables);
    E(uint8_t, "Wmv1Scan", ff_wmv1_scantable);
    E(uint8_t, "X8OrientLow", x8_orient_lowquant_table);
    E(uint8_t, "X8OrientHigh", x8_orient_highquant_table);
    E(uint8_t, "X8Dc", x8_dc_quant_table);
    E(uint8_t, "X8Ac", x8_ac_quant_table);
    E(uint8_t, "Wmv2ScanA", ff_wmv2_scantableA);
    E(uint8_t, "Wmv2ScanB", ff_wmv2_scantableB);
    FOOTER();
    return 0;
}
