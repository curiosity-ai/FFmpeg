namespace SharpFF.Transcode;

/// <summary>The options that the codecs, containers and the scaler of the port read. Any other name is an error, so that nothing is ignored silently.</summary>
internal static partial class KnownOptions
{
    private static readonly HashSet<string> s_names = [.. (
        "aac_allow_71wide advanced_editlist export_all export_xmp aac_coder aac_is aac_ms aac_nmr_speed aac_pce aac_pns aac_rc aac_tns ab ad_conv_type allow_raw_vfw alpha_bits alpha_mode " +
        "analyzeduration apply_phase_inv aq audio_service_type avoid_negative_ts output_ts_offset b best_fit_ts bits_per_codeword bits_per_mb block_size brand bt bug " +
        "cc_format chroma_sample_location color_primaries color_range color_trc colorspace center_mixlev ch_layout ch_mode channel_coupling channel_layout channel_order channels cluster_size_limit cluster_time_limit " +
        "code_size coder compression_algo compression_level cons_noisegen copyright context cryptokey cpl_start_band cues_to_front cutoff dash " +
        "dash_track_number default_delay default_fps default_mode dheadphone_mode dialnorm dmix_mode downmix dpi dpm drc_scale dsur_mode dsurex_mode " +
        "dual_mono_mode ec empty_hdlr_name encryption_scheme err_detect exact_rice_parameters export_side_data extra_bits_bug fflags final_delay fix_teletext_pts flags flags2 " +
        "flipped_raw_rgb flv_full_metadata flv_ignore_prevtag flv_metadata flvflags fpsprobesize frag_duration frag_interleave frag_size fragment_index " +
        "frame_size framerate g gifflags gifimage global_palette global_quality graph graph_file dumpgraph heavy_compr huffman idct ignore_chapters ignore_editlist " +
        "ignore_length ignore_loop interleaved_read iods_audio_profile iods_video_profile ism_lookahead level live loop loro_cmixlev " +
        "loro_surmixlev lpc_coeff_precision lpc_type ltrt_cmixlev ltrt_surmixlev max_delay max_fps max_packet_size max_partition_order " +
        "max_prediction_order max_size max_streams max_stts_delta max_ts_probe max_webp_delay mbs_per_slice merge_pmt_versions metadata_header_padding " +
        "min_delay min_frag_duration min_partition_order min_prediction_order mixing_level moov_size mov_gamma movflags movie_timescale mpegts_copyts " +
        "mpegts_flags mpegts_m2ts_mode mpegts_original_network_id mpegts_pcr_pid mpegts_pmt_start_pid mpegts_service_id mpegts_service_type " +
        "mpegts_start_pid mpegts_transport_stream_id multi_dim_quant muxrate omit_video_pes_length original nit_period non_deterministic operating_point page page_duration pat_period packetsize password preload " +
        "pattern_type pcr_period peak_block_size peak_format peak_ppv pes_payload_size pixel_format pred prediction_order_method probesize profile q " +
        "qmax qmin qscale qtable quant_mat raw_packet_size remap_mode remap_optimizer request_sample_fmt reserve_index_space resync_size rf64 " +
        "rice_history_bug rle room_type sample_rate scan_all_pmts scte20 sdt_period seek2any side_data_prefer_packet seek_flags seek_streams_individually serial_offset " +
        "skip_alpha skip_iods skip_unknown_pmt slicecrc slices smc-interval start_number start_number_range start_preroll " +
        "compute_clut compute_edt data_channel data_field dvb_substream even_rows_fix forced_subs_only height ifo_palette ignore_readorder keep_ass_markup kind " +
        "channel_order highpass max_order msbc non_pcm_mode non_pcm_options postfilter sbc_delay max_samples min_bpp palette precision real_time real_time_latency_msec sub_charenc sub_charenc_mode sub_name subfps timestamp_map width " +
        "stereo stereo_rematrixing strict subimage surround_mixlev tables_version target_level threads thumbnail " +
        "timestamp_scale trans_color trellis use_buggy_lpc use_editlist use_mfra_for use_odml use_stream_ids_as_track_ids use_tfdt " +
        "usebgcolor vendor video_codec video_size video_track_timescale write_apetag write_bext write_btrt write_channel_mask write_crc32 write_header " +
        "aa_fixed_key bit_rate blank_value field_order skip_frame skip_idct skip_loop_filter skip_top skip_bottom change_field_order chars_per_frame codebook_search continue_one_color_thresh core_only custom_stride " +
        "dca_adpcm discard_damaged_percentage dither_type frame_rate hca_highkey hca_lowkey hca_subkey loopend loopstart max_extra_cb_iterations max_frames max_interval max_strips " +
        "merge_alpha min_strips prediction_order quake3_compat rematrix_precision reverb sixteen_color_thresh skip_cursor skip_empty_cb skip_frame_thresh " +
        "per_frame_metadata skip_rate_check start_one_color_thresh start_time stride strip_number_adaptivity version_major version_minor vstrict " +
        "thread_type top extern_huff name format type " +
        // mpegvideo encoders
        "a53cc aiv alternate_scan b_qfactor b_qoffset b_sensitivity b_strategy bf bidir_refine border_mask brd_scale bufsize chroma_elim_threshold " +
        "cmp dark_mask data_partitioning dc dct dia_size drop_frame_timecode error_rate force_duplicated_matrix xmp_gain_map gop_timecode ibias quant_deadzone nitris_compat i_qfactor i_qoffset ildctcmp intra_dc_precision " +
        "intra_penalty intra_vlc keyint_min last_pred lmax lmin luma_elim_threshold lumi_mask maxrate mb_info mbcmp mbd mblmax mblmin me_range mepc " +
        "mepre minrate motion_est mpeg_quant mpv_flags mv0_threshold noise_reduction non_linear_quant nssew obmc p_mask pre_dia_size precmp ps qblur " +
        "qcomp qdiff qsquish quantizer_noise_shaping rc_buf_aggressivity rc_eq rc_init_cplx rc_init_occupancy rc_max_vbv_use rc_min_vbv_use " +
        "rc_qmod_amp rc_qmod_freq sc_threshold scan_offset scplx_mask seq_disp_ext seq_end skip_cmp skip_exp skip_factor skip_threshold " +
        "structured_slices subcmp subq tcplx_mask timecode_frame_start umv video_format " +
        "iterative_dia_size memc_only motion-est no_bitstream refs " +
        // libvpx
        "cpu-used speed lag-in-frames rc_lookahead arnr-maxframes arnr-strength arnr-type arnr_max_frames arnr_strength arnr_type tune deadline quality error-resilient " +
        "max-intra-rate crf static-thresh drop-threshold noise-sensitivity undershoot-pct overshoot-pct ts-parameters vp8flags sharpness auto-alt-ref lossless " +
        "tile-columns tile-rows frame-parallel aq-mode row-mt tune-content corpus-complexity enable-tpl min-gf-interval screen-content-mode " +
        "loopfilter max_nal_size allow_skip_frames rc_mode " + // libopenh264
        "kvazaar-params " + // libkvazaar
        "abr reservoir " +
        "area extract frames_per_packet joint_stereo lpc_passes mode optimize_mono opus_delay " +
        "write_id3v2 write_mpeg2 write_peak write_prft write_tmcd view_ids x264_build skip_gray noref_gray apply_defdispwin strict-displaywin " +
        // protocols
        "key iv decryption_iv start end read_ahead_limit truncate blocksize follow seekable pkt_size fd protocol_whitelist protocol_blacklist protocol_opts").Split(' ')];

    /// <summary>The options of libswscale that no codec or container has too; they go to every scale filter of a simple graph and to the one of -s.</summary>
    public static readonly string[] Scaler = ["sws_flags", "sws_dither", "scaler", "scaler_sub", "param0", "param1", "alphablend", "intent", "sws_backends",
        "srcw", "srch", "dstw", "dsth", "src_format", "dst_format", "src_range", "dst_range", "src_v_chr_pos", "src_h_chr_pos", "dst_v_chr_pos", "dst_h_chr_pos"];

    public static bool Contains(string name) => s_names.Contains(name) || s_containers.Contains(name) || Scaler.Contains(name) || SharpFF.Codec.CodecOptions.IsDecoderOption(name);
}
