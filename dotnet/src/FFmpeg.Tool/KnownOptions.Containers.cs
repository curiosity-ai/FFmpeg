namespace FFmpeg.Tool;

internal static partial class KnownOptions
{
    /// <summary>The options of the ASF, MXF, NUT, hash, segmenting and small containers.</summary>
    private static readonly HashSet<string> s_containers = [.. (
        "cryptokey d10_channelcount eia608_extract export_xmp format_version hash max_interleave_delta mxf_audio_edit_rate no_resync_search packet_size signal_standard " +
        "store_user_comments syncpoints write_index " +
        "reference_stream segment_format segment_format_options segment_list segment_header_filename segment_list_flags segment_list_size segment_list_type " +
        "segment_atclocktime segment_clocktime_offset segment_clocktime_wrap_duration segment_time segment_time_delta min_seg_duration segment_times " +
        "segment_frames segment_wrap segment_list_entry_prefix segment_start_number segment_wrap_number strftime increment_tc break_non_keyframes " +
        "individual_header_trailer write_header_trailer reset_timestamps initial_offset write_empty_segments use_fifo fifo_options attempt_recovery " +
        "drop_pkts_on_overflow fifo_format format_opts max_recovery_attempts queue_size recovery_wait_streamtime recovery_wait_time recover_any_error " +
        "restart_with_keyframe timeshift chunk_start_index header audio_chunk_duration method safe auto_convert segment_time_metadata chapter_per_file " +
        "live_start_index prefer_x_start allowed_extensions allowed_segment_extensions extension_picky max_reload m3u8_hold_counters seg_format_options seg_max_retry").Split(' ')];
}
