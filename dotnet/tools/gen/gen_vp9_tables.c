/* Emits the VP9 tables (see generate.sh). The .c files are included to reach their static tables. */
#include <stddef.h>
#include "emit.h"
#include "libavcodec/vp9data.c"
#include "libavcodec/vp9mvs.c"
extern const int16_t ff_vp9_subpel_filters[3][16][8];
#define OFF(name, field) printf("    public const int %s = %d;\n", name, (int)offsetof(ProbContext, field))
#define COFF(name, field) printf("    public const int C%s = %d;\n", name, (int)(offsetof(VP9TileData, counts.field) - offsetof(VP9TileData, counts)) / 4)
/* arrays of pointers: [tx][type] concatenated */
int main(void)
{
    static const int size[5] = { 16, 64, 256, 1024, 16 };
    HEADER("SharpFF.Codec.Vpx", "Vp9Tables");
    E(uint8_t, "BwhTab", ff_vp9_bwh_tab);
    E(int8_t, "PartitionTree", ff_vp9_partition_tree);
    E(uint8_t, "DefaultKfPartitionProbs", ff_vp9_default_kf_partition_probs);
    E(int8_t, "SegmentationTree", ff_vp9_segmentation_tree);
    E(int8_t, "IntraModeTree", ff_vp9_intramode_tree);
    E(uint8_t, "DefaultKfYmodeProbs", ff_vp9_default_kf_ymode_probs);
    E(uint8_t, "DefaultKfUvmodeProbs", ff_vp9_default_kf_uvmode_probs);
    E(int8_t, "InterModeTree", ff_vp9_inter_mode_tree);
    E(int8_t, "FilterTree", ff_vp9_filter_tree);
    E(int, "FilterLut", ff_vp9_filter_lut);
    E(int16_t, "DcQlookup", ff_vp9_dc_qlookup);
    E(int16_t, "AcQlookup", ff_vp9_ac_qlookup);
    E(int, "IntraTxfmType", ff_vp9_intra_txfm_type);
    printf("    /// <summary>ff_vp9_scans[tx][type]; tx 4 is lossless.</summary>\n    public static readonly short[][] Scans =\n    [\n");
    for (int i = 0; i < 5; i++) for (int j = 0; j < 4; j++) { printf("        ["); for (int k = 0; k < size[i]; k++) printf("%d, ", ff_vp9_scans[i][j][k]); printf("],\n"); }
    printf("    ];\n\n    /// <summary>ff_vp9_scans_nb[tx][type], pairs.</summary>\n    public static readonly short[][] ScansNb =\n    [\n");
    for (int i = 0; i < 5; i++) for (int j = 0; j < 4; j++) { printf("        ["); for (int k = 0; k < size[i]; k++) printf("%d, %d, ", ff_vp9_scans_nb[i][j][k][0], ff_vp9_scans_nb[i][j][k][1]); printf("],\n"); }
    printf("    ];\n\n");
    E(uint8_t, "ModelPareto8", ff_vp9_model_pareto8);
    { const uint8_t *defprobs_ = (const uint8_t *)&ff_vp9_default_probs; uint8_t default_probs[sizeof(ProbContext)]; memcpy(default_probs, defprobs_, sizeof(default_probs)); E(uint8_t, "DefaultProbs", default_probs); }
    E(uint8_t, "DefaultCoefProbs", ff_vp9_default_coef_probs);
    E(int8_t, "MvJointTree", ff_vp9_mv_joint_tree);
    E(int8_t, "MvClassTree", ff_vp9_mv_class_tree);
    E(int8_t, "MvFpTree", ff_vp9_mv_fp_tree);
    E(int16_t, "SubpelFilters", ff_vp9_subpel_filters);
    OFF("YMode", y_mode); OFF("UvMode", uv_mode); OFF("Filter", filter); OFF("MvMode", mv_mode); OFF("Intra", intra); OFF("Comp", comp);
    OFF("SingleRef", single_ref); OFF("CompRef", comp_ref); OFF("Tx32p", tx32p); OFF("Tx16p", tx16p); OFF("Tx8p", tx8p); OFF("Skip", skip);
    OFF("MvJoint", mv_joint); OFF("MvComp", mv_comp); OFF("Partition", partition);
    printf("    public const int MvCompSize = %d, ProbSize = %d;\n", (int)sizeof(ff_vp9_default_probs.mv_comp[0]), (int)sizeof(ProbContext));
    OFF("MvSign", mv_comp[0].sign); OFF("MvClasses", mv_comp[0].classes); OFF("MvClass0", mv_comp[0].class0); OFF("MvBits", mv_comp[0].bits);
    OFF("MvClass0Fp", mv_comp[0].class0_fp); OFF("MvFp", mv_comp[0].fp); OFF("MvClass0Hp", mv_comp[0].class0_hp); OFF("MvHp", mv_comp[0].hp);
    COFF("YMode", y_mode); COFF("UvMode", uv_mode); COFF("Filter", filter); COFF("MvMode", mv_mode); COFF("Intra", intra); COFF("Comp", comp);
    COFF("SingleRef", single_ref); COFF("CompRef", comp_ref); COFF("Tx32p", tx32p); COFF("Tx16p", tx16p); COFF("Tx8p", tx8p); COFF("Skip", skip);
    COFF("MvJoint", mv_joint); COFF("Partition", partition); COFF("Coef", coef); COFF("Eob", eob);
    COFF("MvSign", mv_comp[0].sign); COFF("MvClasses", mv_comp[0].classes); COFF("MvClass0", mv_comp[0].class0); COFF("MvBits", mv_comp[0].bits);
    COFF("MvClass0Fp", mv_comp[0].class0_fp); COFF("MvFp", mv_comp[0].fp); COFF("MvClass0Hp", mv_comp[0].class0_hp); COFF("MvHp", mv_comp[0].hp);
    printf("    public const int CMvCompSize = %d, CountSize = %d;\n", (int)sizeof(((VP9TileData *)0)->counts.mv_comp[0]) / 4, (int)sizeof(((VP9TileData *)0)->counts) / 4);
    FOOTER();
    return 0;
}
