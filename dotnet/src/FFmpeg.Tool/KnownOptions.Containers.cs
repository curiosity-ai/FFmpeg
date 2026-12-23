namespace FFmpeg.Tool;

internal static partial class KnownOptions
{
    /// <summary>The options of the ASF, MXF, NUT, hash, segmenting and small containers.</summary>
    private static readonly HashSet<string> s_containers = [.. (
        "cryptokey d10_channelcount eia608_extract export_xmp format_version hash max_interleave_delta mxf_audio_edit_rate no_resync_search packet_size signal_standard " +
        "store_user_comments syncpoints write_index").Split(' ')];
}
