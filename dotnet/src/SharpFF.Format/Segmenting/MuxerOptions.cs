// The option names of libavformat/options_table.h and of the muxers of libavformat (LGPL-2.1-or-later).
namespace SharpFF.Format.Segmenting;

/// <summary>What a muxer inside a muxer accepts as option names: a name that is not here is an error, as in C.</summary>
internal static class MuxerOptions
{
    /// <summary>The options of AVFormatContext, which every format has.</summary>
    private static readonly HashSet<string> s_common = [.. ("avioflags probesize formatprobesize packetsize fflags seek2any seek_flags analyzeduration cryptokey indexmem rtbufsize fdebug max_delay " +
        "start_time_realtime fpsprobesize audio_preload chunk_duration chunk_size f_err_detect err_detect use_wallclock_as_timestamps " +
        "skip_initial_bytes correct_ts_overflow flush_packets metadata_header_padding output_ts_offset max_interleave_delta f_strict strict " +
        "max_ts_probe avoid_negative_ts dump_separator codec_whitelist format_whitelist protocol_whitelist protocol_blacklist max_streams " +
        "skip_estimate_duration_from_pts max_probe_packets duration_probesize recursion_limit").Split(' ')];

    private static readonly Dictionary<string, string[]> s_private = Create(
        ("3g2,3gp,f4v,ipod,ismv,mov,mp4,psp", "brand empty_hdlr_name encryption_iv encryption_key encryption_kid encryption_scheme frag_duration frag_interleave frag_size fragment_index " +
            "iods_audio_profile iods_video_profile ism_lookahead min_frag_duration moov_size mov_gamma movflags movie_timescale rtpflags skip_iods " +
            "use_editlist use_stream_ids_as_track_ids video_track_timescale write_btrt write_prft write_tmcd"),
        ("ac4", "write_crc"),
        ("adts", "write_apetag write_id3v2 write_mpeg2"),
        ("aiff", "id3v2_version write_id3v2"),
        ("alp", "type"),
        ("apng", "final_delay plays"),
        ("argo_asf", "name version_major version_minor"),
        ("argo_cvg", "loop reverb skip_rate_check"),
        ("asf,asf_stream", "packet_size"),
        ("ass", "ignore_readorder"),
        ("ast", "loopend loopstart"),
        ("avi", "flipped_raw_rgb reserve_index_space write_channel_mask"),
        ("avif", "loop movie_timescale"),
        ("dash", "adaptation_sets availability_start_time_ms dash_segment_type extra_window_size format_options frag_duration frag_type global_sidx " +
            "hls_master_name hls_playlist http_opts http_persistent http_user_agent ignore_io_errors index_correction init_seg_name ldash lhls " +
            "master_m3u8_publish_rate max_playback_rate media_seg_name method min_playback_rate mpd_profile remove_at_exit seg_duration single_file " +
            "single_file_name streaming suggested_presentation_delay target_latency timeout update_period use_template use_timeline utc_timing_url " +
            "window_size write_prft"),
        ("dvd,mpeg,svcd,vcd,vob", "muxrate preload"),
        ("fbdev", "xoffset yoffset"),
        ("fifo", "attempt_recovery drop_pkts_on_overflow fifo_format format_opts max_recovery_attempts queue_size recover_any_error recovery_wait_streamtime " +
            "recovery_wait_time restart_with_keyframe timeshift"),
        ("flac", "write_header"),
        ("flv", "flvflags"),
        ("framehash,framemd5,streamhash", "format_version hash"),
        ("gif", "final_delay loop"),
        ("hash,md5", "hash"),
        ("hds", "extra_window_size min_frag_duration remove_at_exit window_size"),
        ("hls", "cc_stream_map headers hls_allow_cache hls_base_url hls_delete_threshold hls_enc hls_enc_iv hls_enc_key hls_enc_key_url hls_flags " +
            "hls_fmp4_init_filename hls_fmp4_init_resend hls_init_time hls_key_info_file hls_list_size hls_playlist_type hls_segment_filename " +
            "hls_segment_options hls_segment_size hls_segment_type hls_start_number_source hls_subtitle_path hls_time hls_vtt_options http_persistent " +
            "http_user_agent ignore_io_errors master_pl_name master_pl_publish_rate method start_number strftime strftime_mkdir timeout var_stream_map"),
        ("image2", "atomic_writing frame_pts protocol_opts start_number strftime update update_filemtime"),
        ("iterm2", "display_height display_width keep_aspect tmux"),
        ("ktx", "srgb"),
        ("latm", "smc-interval"),
        ("lrc", "precision"),
        ("matroska,webm", "allow_raw_vfw cluster_size_limit cluster_time_limit cues_to_front dash dash_track_number default_mode flipped_raw_rgb live " +
            "reserve_index_space timestamp_scale write_crc32"),
        ("mcc", "creation_program creation_time mcc_version override_time_code_rate use_u_alias"),
        ("mp3", "id3v2_version write_id3v1 write_xing"),
        ("mpegts", "mpegts_copyts mpegts_flags mpegts_m2ts_mode mpegts_original_network_id mpegts_pcr_pid mpegts_pmt_start_pid mpegts_service_id " +
            "mpegts_service_type mpegts_start_pid mpegts_transport_stream_id muxrate nit_period omit_video_pes_length pat_period pcr_period " +
            "pes_payload_size sdt_period tables_version"),
        ("mpjpeg", "boundary_tag"),
        ("mxf", "signal_standard store_user_comments"),
        ("mxf_d10", "d10_channelcount signal_standard store_user_comments"),
        ("mxf_opatom", "mxf_audio_edit_rate signal_standard store_user_comments"),
        ("nut", "syncpoints write_index"),
        ("oga,ogg,ogv,opus,spx", "page_duration serial_offset start_preroll"),
        ("pdv", "max_frames"),
        ("rtp", "cname payload_type rtpflags seq ssrc"),
        ("rtp_mpegts", "mpegts_muxer_options rtp_muxer_options"),
        ("rtsp", "buffer_size ca_file cafile cert cert_file key key_file max_port min_port pkt_size rtpflags rtsp_transport tls_verify verify verifyhost"),
        ("segment,stream_segment,ssegment", "break_non_keyframes increment_tc individual_header_trailer initial_offset min_seg_duration reference_stream reset_timestamps " +
            "segment_atclocktime segment_clocktime_offset segment_clocktime_wrap_duration segment_format segment_format_options segment_frames " +
            "segment_header_filename segment_list segment_list_entry_prefix segment_list_flags segment_list_size segment_list_type segment_start_number " +
            "segment_time segment_time_delta segment_times segment_wrap segment_wrap_number strftime write_empty_segments write_header_trailer"),
        ("smoothstreaming", "extra_window_size lookahead_count min_frag_duration remove_at_exit window_size"),
        ("spdif", "dtshd_fallback_time dtshd_rate spdif_flags"),
        ("tee", "fifo_options use_fifo"),
        ("wav", "peak_block_size peak_format peak_ppv rf64 write_bext write_peak"),
        ("webm_chunk", "audio_chunk_duration chunk_start_index header method"),
        ("webm_dash_manifest", "adaptation_sets chunk_duration_ms chunk_start_index live minimum_update_period time_shift_buffer_depth utc_timing_url"),
        ("webp", "loop"));

    private static Dictionary<string, string[]> Create(params ReadOnlySpan<(string Muxers, string Options)> table)
    {
        var d = new Dictionary<string, string[]>();
        foreach (var (muxers, options) in table)
        {
            var o = options.Split(' ');
            foreach (string m in muxers.Split(',')) d[m] = o;
        }
        return d;
    }

    /// <summary>The first option that neither the muxer nor the common part of all formats has.</summary>
    public static string? Unknown(string muxer, IEnumerable<string> options)
    {
        var own = s_private.GetValueOrDefault(muxer, []);
        foreach (string o in options) if (!s_common.Contains(o) && !own.Contains(o)) return o;
        return null;
    }
}
