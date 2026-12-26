// Port of ff_dovi_attach_side_data of libavcodec/dovi_rpudec.c; the parser is translated (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Codec.HdrMetadata;

/// <summary>Dolby Vision RPU units: parses them and writes AVDOVIMetadata with the layout of the C structures.</summary>
internal sealed class DoviRpu
{
    private sealed class Context : BsfBase;

    public const int RpuBuffer = 23, Metadata = 24;
    /// <summary>Offsets of AVDOVIRpuDataHeader, AVDOVIDataMapping, AVDOVIColorMetadata and AVDOVIDmData[32] in AVDOVIMetadataInternal.</summary>
    public const int Header = 48, Mapping = 72, Color = 5216, Blocks = 5412, BlockSize = 76, Size = Blocks + 32 * BlockSize + 4;
    public const int Curves = 8, CurveSize = 1672, Nlq = 5040, NlqSize = 32;

    private readonly Context _c = new();
    private readonly BsfBase.DOVIContext _ctx = new();

    /// <summary>AVDOVIDecoderConfigurationRecord.</summary>
    public void Configure(ReadOnlySpan<byte> d)
    {
        if (d.Length < 9) return;
        var c = _ctx.cfg;
        (c.dv_version_major, c.dv_version_minor, c.dv_profile, c.dv_level, c.rpu_present_flag) = (d[0], d[1], d[2], d[3], d[4]);
        (c.el_present_flag, c.bl_present_flag, c.dv_bl_signal_compatibility_id, c.dv_md_compression) = (d[5], d[6], d[7], d[8]);
    }

    public void Flush() => _c.ff_dovi_ctx_flush(_ctx);

    /// <summary>ff_dovi_rpu_parse; false on invalid data.</summary>
    public bool Parse(ReadOnlySpan<byte> d)
    {
        var data = new byte[d.Length + FFConst.InputPadding];
        d.CopyTo(data);
        try { return _c.ff_dovi_rpu_parse(_ctx, new PU8(data), (ulong)d.Length, 0) >= 0; }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or OverflowException or NullReferenceException) { return false; }
    }

    /// <summary>ff_dovi_get_metadata: the side data for a frame, null without mapping or colour data.</summary>
    public byte[]? CreateMetadata()
    {
        if (_ctx.mapping is not { } map || _ctx.color is not { } color) return null;
        var data = new byte[Size];
        var s = new StructBytes(data);
        s.I32(0, Header); s.I32(8, Mapping); s.I32(16, Color); s.I32(24, Blocks); s.I32(32, BlockSize);
        WriteHeader(s.From(Header), _ctx.header);
        WriteMapping(s.From(Mapping), map);
        WriteColor(s.From(Color), color);
        int n = 0;
        if (_ctx.ext_blocks is { } ext)
        {
            for (int i = 0; i < ext.num_static; i++) WriteBlock(s.From(Blocks + BlockSize * n++), ext.dm_static[i]);
            for (int i = 0; i < ext.num_dynamic; i++) WriteBlock(s.From(Blocks + BlockSize * n++), ext.dm_dynamic[i]);
        }
        s.I32(40, n);
        return data;
    }

    private static void WriteHeader(StructBytes s, BsfBase.AVDOVIRpuDataHeader h)
    {
        s[0] = h.rpu_type;
        s.U16(2, h.rpu_format);
        ReadOnlySpan<byte> v = [h.vdr_rpu_profile, h.vdr_rpu_level, h.chroma_resampling_explicit_filter_flag, h.coef_data_type, h.coef_log2_denom, h.vdr_rpu_normalized_idc,
            h.bl_video_full_range_flag, h.bl_bit_depth, h.el_bit_depth, h.vdr_bit_depth, h.spatial_resampling_filter_flag, h.el_spatial_resampling_filter_flag,
            h.disable_residual_flag, h.ext_mapping_idc_0_4, h.ext_mapping_idc_5_7];
        for (int i = 0; i < v.Length; i++) s[4 + i] = v[i];
    }

    private static void WriteMapping(StructBytes s, BsfBase.AVDOVIDataMapping m)
    {
        (s[0], s[1], s[2]) = (m.vdr_rpu_id, m.mapping_color_space, m.mapping_chroma_format_idc);
        for (int c = 0; c < 3; c++)
        {
            var o = s.From(Curves + c * CurveSize);
            var k = m.curves[c];
            o[0] = k.num_pivots;
            for (int i = 0; i < 9; i++) o.U16(2 + 2 * i, k.pivots[i]);
            for (int i = 0; i < 8; i++)
            {
                o.I32(20 + 4 * i, k.mapping_idc[i]);
                o[52 + i] = k.poly_order[i];
                o[256 + i] = k.mmr_order[i];
                o.I64(264 + 8 * i, k.mmr_constant[i]);
            }
            for (int i = 0; i < 24; i++) o.I64(64 + 8 * i, k.poly_coef[i]);
            for (int i = 0; i < 168; i++) o.I64(328 + 8 * i, k.mmr_coef[i]);
            var q = s.From(Nlq + c * NlqSize);
            q.U16(0, m.nlq[c].nlq_offset);
            q.I64(8, (long)m.nlq[c].vdr_in_max);
            q.I64(16, (long)m.nlq[c].linear_deadzone_slope);
            q.I64(24, (long)m.nlq[c].linear_deadzone_threshold);
        }
        s.I32(5024, m.nlq_method_idc);
        s.I32(5028, (int)m.num_x_partitions);
        s.I32(5032, (int)m.num_y_partitions);
        s.U16(5136, m.nlq_pivots[0]);
        s.U16(5138, m.nlq_pivots[1]);
    }

    private static void WriteColor(StructBytes s, BsfBase.AVDOVIColorMetadata c)
    {
        (s[0], s[1]) = (c.dm_metadata_id, c.scene_refresh_flag);
        for (int i = 0; i < 9; i++)
        {
            s.Q(4 + 8 * i, (uint)c.ycc_to_rgb_matrix[i].num, c.ycc_to_rgb_matrix[i].den);
            s.Q(100 + 8 * i, (uint)c.rgb_to_lms_matrix[i].num, c.rgb_to_lms_matrix[i].den);
        }
        for (int i = 0; i < 3; i++) s.Q(76 + 8 * i, (uint)c.ycc_to_rgb_offset[i].num, c.ycc_to_rgb_offset[i].den);
        s.U16(172, c.signal_eotf);
        s.U16(174, c.signal_eotf_param0);
        s.U16(176, c.signal_eotf_param1);
        s.I32(180, (int)c.signal_eotf_param2);
        (s[184], s[185], s[186], s[187]) = (c.signal_bit_depth, c.signal_color_space, c.signal_chroma_format, c.signal_full_range_flag);
        s.U16(188, c.source_min_pq);
        s.U16(190, c.source_max_pq);
        s.U16(192, c.source_diagonal);
    }

    /// <summary>AVDOVIDmData: the level and the start of a union of structures, which here are separate objects.</summary>
    private static void WriteBlock(StructBytes s, BsfBase.AVDOVIDmData d)
    {
        s[0] = d.level;
        s = s.From(4);
        switch (d.level)
        {
            case 1: Words(s, 0, [d.l1.min_pq, d.l1.max_pq, d.l1.avg_pq]); break;
            case 2: Words(s, 0, [d.l2.target_max_pq, d.l2.trim_slope, d.l2.trim_offset, d.l2.trim_power, d.l2.trim_chroma_weight, d.l2.trim_saturation_gain, (ushort)d.l2.ms_weight]); break;
            case 3: Words(s, 0, [d.l3.min_pq_offset, d.l3.max_pq_offset, d.l3.avg_pq_offset]); break;
            case 4: Words(s, 0, [d.l4.anchor_pq, d.l4.anchor_power]); break;
            case 5: Words(s, 0, [d.l5.left_offset, d.l5.right_offset, d.l5.top_offset, d.l5.bottom_offset]); break;
            case 6: Words(s, 0, [d.l6.max_luminance, d.l6.min_luminance, d.l6.max_cll, d.l6.max_fall]); break;
            case 8:
                s[0] = d.l8.target_display_index;
                Words(s, 2, [d.l8.trim_slope, d.l8.trim_offset, d.l8.trim_power, d.l8.trim_chroma_weight, d.l8.trim_saturation_gain, d.l8.ms_weight, d.l8.target_mid_contrast, d.l8.clip_trim]);
                for (int i = 0; i < 6; i++) (s[18 + i], s[24 + i]) = (d.l8.saturation_vector_field[i], d.l8.hue_vector_field[i]);
                break;
            case 9:
                s[0] = d.l9.source_primary_index;
                Primaries(s.From(4), d.l9.source_display_primaries);
                break;
            case 10:
                (s[0], s[6]) = (d.l10.target_display_index, d.l10.target_primary_index);
                Words(s, 2, [d.l10.target_max_pq, d.l10.target_min_pq]);
                Primaries(s.From(8), d.l10.target_display_primaries);
                break;
            case 11:
                ReadOnlySpan<byte> v = [d.l11.content_type, d.l11.whitepoint, d.l11.reference_mode_flag, d.l11.sharpness, d.l11.noise_reduction, d.l11.mpeg_noise_reduction, d.l11.frame_rate_conversion, d.l11.brightness, d.l11.color];
                for (int i = 0; i < v.Length; i++) s[i] = v[i];
                break;
            case 254: (s[0], s[1]) = (d.l254.dm_mode, d.l254.dm_version_index); break;
            case 255:
                (s[0], s[1]) = (d.l255.dm_run_mode, d.l255.dm_run_version);
                for (int i = 0; i < 4; i++) s[2 + i] = d.l255.dm_debug[i];
                break;
        }
    }

    private static void Words(StructBytes s, int at, ReadOnlySpan<ushort> v)
    {
        for (int i = 0; i < v.Length; i++) s.U16(at + 2 * i, v[i]);
    }

    private static void Primaries(StructBytes s, BsfBase.AVColorPrimariesDesc p)
    {
        ReadOnlySpan<AVRational> v = [p.wp.x, p.wp.y, p.prim.r.x, p.prim.r.y, p.prim.g.x, p.prim.g.y, p.prim.b.x, p.prim.b.y];
        for (int i = 0; i < v.Length; i++) s.Q(8 * i, (uint)v[i].num, v[i].den);
    }
}
