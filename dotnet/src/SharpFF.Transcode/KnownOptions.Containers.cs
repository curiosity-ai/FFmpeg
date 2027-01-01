namespace SharpFF.Transcode;

internal static partial class KnownOptions
{
    /// <summary>The options of the ASF, MXF, NUT, hash, segmenting and small containers.</summary>
    private static readonly HashSet<string> s_containers = [.. (
        "update flush_packets update_filemtime ts_from_file export_path_metadata usetoc frame_pts atomic_writing compute_pcr cryptokey d10_channelcount eia608_extract export_xmp format_version hash max_interleave_delta mxf_audio_edit_rate no_resync_search packet_size signal_standard " +
        "store_user_comments syncpoints write_index " +
        "reference_stream segment_format segment_format_options segment_list segment_header_filename segment_list_flags segment_list_size segment_list_type " +
        "segment_atclocktime segment_clocktime_offset segment_clocktime_wrap_duration segment_time segment_time_delta min_seg_duration segment_times " +
        "segment_frames segment_wrap segment_list_entry_prefix segment_start_number segment_wrap_number strftime increment_tc break_non_keyframes " +
        "individual_header_trailer write_header_trailer reset_timestamps initial_offset write_empty_segments use_fifo fifo_options attempt_recovery " +
        "drop_pkts_on_overflow fifo_format format_opts max_recovery_attempts queue_size recovery_wait_streamtime recovery_wait_time recover_any_error " +
        "restart_with_keyframe timeshift chunk_start_index header audio_chunk_duration method safe auto_convert segment_time_metadata chapter_per_file " +
        "hls_time hls_init_time hls_list_size hls_delete_threshold hls_vtt_options hls_allow_cache hls_base_url hls_segment_filename hls_segment_options hls_segment_size hls_key_info_file " +
        "hls_enc hls_enc_key hls_enc_key_url hls_enc_iv hls_subtitle_path hls_segment_type hls_fmp4_init_filename hls_fmp4_init_resend hls_flags strftime_mkdir hls_playlist_type hls_start_number_source " +
        "var_stream_map cc_stream_map master_pl_name master_pl_publish_rate http_persistent ignore_io_errors " +
        "adaptation_sets dash_segment_type extra_window_size format_options frag_duration frag_type global_sidx hls_master_name hls_playlist index_correction init_seg_name ldash lhls master_m3u8_publish_rate " +
        "max_playback_rate media_seg_name min_playback_rate mpd_profile remove_at_exit seg_duration single_file single_file_name availability_start_time_ms streaming suggested_presentation_delay target_latency " +
        "decryption_key decryption_keys encryption_scheme encryption_key encryption_kid encryption_iv id3v2_version write_id3v1 write_xing bandwidth update_period use_template use_timeline utc_timing_url window_size write_prft lookahead_count min_frag_duration live chunk_start_index chunk_duration_ms time_shift_buffer_depth minimum_update_period " +
        "boundary_tag strict_mime_boundary creation_program creation_time default_fps final_delay ignore_loop linear max_file_size mcc_version override_time_code_rate plays srgb use_u_alias write_crc min_delay max_gif_delay default_delay framerate " +
        // options of the containers in Format/CPort
        "aa_fixed_key chars_per_frame linespeed display_height display_width frame_rate hca_highkey hca_lowkey hca_subkey keep_aspect loopend loopstart max_frames merge_alpha name reverb skip_rate_check start_time tmux type version_major version_minor " +
        "usetoc spdif_flags dtshd_rate dtshd_fallback_time " +
        "live_start_index prefer_x_start allowed_extensions allowed_segment_extensions extension_picky max_reload m3u8_hold_counters seg_format_options seg_max_retry").Split(' ')];
}
