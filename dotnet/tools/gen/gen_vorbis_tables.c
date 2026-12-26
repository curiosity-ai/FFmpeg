/* Emits the Vorbis tables (see generate.sh); the windows are computed at run time. */
#include "emit.h"
#include "libavcodec/vorbis_data.c"
int main(void)
{
    HEADER("SharpFF.Codec.Vorbis", "VorbisTables");
    E(uint8_t, "ChannelOffsets", ff_vorbis_channel_layout_offsets);
    E(float, "Floor1InverseDb", ff_vorbis_floor1_inverse_db_table);
    FOOTER();
}
