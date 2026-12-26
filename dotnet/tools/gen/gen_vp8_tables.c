/* Emits the VP7/VP8 tables (see generate.sh). */
#include "emit.h"
#include "libavcodec/h264pred.h"
#include "libavcodec/vp8.h"
#include "libavcodec/vp8data.h"
int main(void)
{
    /* zero terminated category probabilities, 16 entries per category 3-6 */
    uint8_t cat[4][16] = { { 0 } };
    for (int i = 0; i < 4; i++) for (int j = 0; ff_vp8_dct_cat_prob[i][j]; j++) cat[i][j] = ff_vp8_dct_cat_prob[i][j];
    HEADER("SharpFF.Codec.Vpx", "Vp8Tables");
    E(uint8_t, "Vp7Pred4x4Mode", vp7_pred4x4_mode);
    E(uint8_t, "Vp8Pred4x4Mode", vp8_pred4x4_mode);
    E(int8_t, "Pred16x16TreeIntra", vp8_pred16x16_tree_intra);
    E(int8_t, "Pred16x16TreeInter", vp8_pred16x16_tree_inter);
    E(int8_t, "Vp7MvPred", vp7_mv_pred);
    E(int, "Vp7ModeContexts", vp7_mode_contexts);
    E(int, "Vp8ModeContexts", vp8_mode_contexts);
    E(uint8_t, "MbSplits", vp8_mbsplits);
    E(uint8_t, "MbFirstIdx", vp8_mbfirstidx);
    E(uint8_t, "MbSplitCount", vp8_mbsplit_count);
    E(uint8_t, "MbSplitProb", vp8_mbsplit_prob);
    E(uint8_t, "Vp7SubMvProb", vp7_submv_prob);
    E(uint8_t, "Vp8SubMvProb", vp8_submv_prob);
    E(uint8_t, "Pred16x16ProbIntra", vp8_pred16x16_prob_intra);
    E(uint8_t, "Pred16x16ProbInter", vp8_pred16x16_prob_inter);
    E(int8_t, "Pred4x4Tree", vp8_pred4x4_tree);
    E(int8_t, "Pred8x8cTree", vp8_pred8x8c_tree);
    E(uint8_t, "Pred8x8cProbIntra", vp8_pred8x8c_prob_intra);
    E(uint8_t, "Pred8x8cProbInter", vp8_pred8x8c_prob_inter);
    E(uint8_t, "Pred4x4ProbInter", vp8_pred4x4_prob_inter);
    E(uint8_t, "Pred4x4ProbIntra", vp8_pred4x4_prob_intra);
    E(uint8_t, "CoeffBand", vp8_coeff_band);
    E(int8_t, "CoeffBandIndexes", vp8_coeff_band_indexes);
    E(uint8_t, "DctCatProb", cat);
    E(uint8_t, "TokenDefaultProbs", vp8_token_default_probs);
    E(uint8_t, "TokenUpdateProbs", ff_vp8_token_update_probs);
    E(uint8_t, "Vp8DcQlookup", vp8_dc_qlookup);
    E(uint16_t, "Vp8AcQlookup", vp8_ac_qlookup);
    E(uint8_t, "MvUpdateProb", vp8_mv_update_prob);
    E(uint8_t, "Vp7MvDefaultProb", vp7_mv_default_prob);
    E(uint8_t, "Vp8MvDefaultProb", vp8_mv_default_prob);
    E(uint8_t, "Vp7FeatureValueSize", vp7_feature_value_size);
    E(int8_t, "Vp7FeatureIndexTree", vp7_feature_index_tree);
    E(uint16_t, "Vp7YdcQlookup", vp7_ydc_qlookup);
    E(uint16_t, "Vp7YacQlookup", vp7_yac_qlookup);
    E(uint16_t, "Vp7Y2dcQlookup", vp7_y2dc_qlookup);
    E(uint16_t, "Vp7Y2acQlookup", vp7_y2ac_qlookup);
    FOOTER();
    return 0;
}
