// Port of the dynamic metadata functions of fftools/ffprobe.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec.HdrMetadata;
using SharpFF.Transcode;
using SharpFF.Util;

namespace SharpFF.Tool;

internal sealed partial class Probe
{
    private void ShowDynamicMetadata(SideData sd)
    {
        byte[] d = sd.Data;
        switch (sd.Type)
        {
            case S12mTimecode.FrameSideDataType when d.Length == 16:
                _t.Begin(SectionId.FrameSideDataTimecodeList);
                for (int j = 1; j <= Math.Min(I32(d, 0), 3); j++)
                {
                    _t.Begin(SectionId.FrameSideDataTimecode);
                    _t.Str("value", S12mTimecode.ToText((uint)I32(d, 4 * j), _rate));
                    _t.End();
                }
                _t.End();
                break;
            case 17 when d.Length >= HdrPlus.Size: ShowHdrPlus(d); break;
            case 24 when d.Length >= 5412: ShowDovi(new(d)); break;
            case 25 when d.Length >= HdrVivid.Size: ShowVivid(new(d)); break;
            case 32 when d.Length >= HdrApp5.Size: ShowApp5(new(d)); break;
        }
    }

    /// <summary>The frame rate of the stream whose frame is shown.</summary>
    private Rational _rate;

    private void Ratio(string key, StructBytes s, int at) => _t.Ratio(key, s.Q(at), '/');

    /// <summary>print_dynamic_hdr10_plus.</summary>
    private void ShowHdrPlus(ReadOnlySpan<byte> data)
    {
        var s = new StructBytes(data.ToArray());
        int windows = s[HdrPlus.Windows];
        _t.Int("application version", s[HdrPlus.Version]);
        _t.Int("num_windows", windows);
        for (int n = 1; n < windows; n++)
        {
            var p = s.From(HdrPlus.Params + n * HdrPlus.WindowSize);
            Ratio("window_upper_left_corner_x", p, 0);
            Ratio("window_upper_left_corner_y", p, 8);
            Ratio("window_lower_right_corner_x", p, 16);
            Ratio("window_lower_right_corner_y", p, 24);
            _t.Int("center_of_ellipse_x", p.U16(HdrPlus.EllipseX));
            _t.Int("center_of_ellipse_y", p.U16(HdrPlus.EllipseY));
            _t.Int("rotation_angle", p[HdrPlus.Rotation]);
            _t.Int("semimajor_axis_internal_ellipse", p.U16(HdrPlus.SemiMajorInternal));
            _t.Int("semimajor_axis_external_ellipse", p.U16(HdrPlus.SemiMajorExternal));
            _t.Int("semiminor_axis_external_ellipse", p.U16(HdrPlus.SemiMinorExternal));
            _t.Int("overlap_process_option", p.I32(HdrPlus.Overlap));
        }
        Ratio("targeted_system_display_maximum_luminance", s, HdrPlus.TargetLuminance);
        ShowPeaks("targeted_system_display_actual_peak_luminance", s, HdrPlus.TargetFlag, HdrPlus.TargetPeak);
        for (int n = 0; n < windows; n++)
        {
            var p = s.From(HdrPlus.Params + n * HdrPlus.WindowSize);
            for (int i = 0; i < 3; i++) Ratio("maxscl", p, HdrPlus.MaxScl + 8 * i);
            Ratio("average_maxrgb", p, HdrPlus.AverageMaxRgb);
            int count = p[HdrPlus.PercentileCount];
            _t.Int("num_distribution_maxrgb_percentiles", count);
            for (int i = 0; i < count; i++)
            {
                _t.Int("distribution_maxrgb_percentage", p[HdrPlus.Percentiles + 12 * i]);
                Ratio("distribution_maxrgb_percentile", p, HdrPlus.Percentiles + 12 * i + 4);
            }
            Ratio("fraction_bright_pixels", p, HdrPlus.BrightPixels);
        }
        ShowPeaks("mastering_display_actual_peak_luminance", s, HdrPlus.MasterFlag, HdrPlus.MasterPeak);
        for (int n = 0; n < windows; n++)
        {
            var p = s.From(HdrPlus.Params + n * HdrPlus.WindowSize);
            if (p[HdrPlus.ToneMapping] != 0)
            {
                Ratio("knee_point_x", p, HdrPlus.KneeX);
                Ratio("knee_point_y", p, HdrPlus.KneeY);
                _t.Int("num_bezier_curve_anchors", p[HdrPlus.AnchorCount]);
                for (int i = 0; i < p[HdrPlus.AnchorCount]; i++) Ratio("bezier_curve_anchors", p, HdrPlus.Anchors + 8 * i);
            }
            if (p[HdrPlus.SaturationFlag] != 0) Ratio("color_saturation_weight", p, HdrPlus.SaturationWeight);
        }
    }

    private void ShowPeaks(string name, StructBytes s, int flag, int table)
    {
        if (s[flag] == 0) return;
        _t.Int("num_rows_" + name, s[flag + 1]);
        _t.Int("num_cols_" + name, s[flag + 2]);
        for (int i = 0; i < s[flag + 1]; i++)
            for (int j = 0; j < s[flag + 2]; j++) Ratio(name, s, table + 8 * (25 * i + j));
    }

    /// <summary>print_dynamic_hdr_smpte2094_app5.</summary>
    private void ShowApp5(StructBytes s)
    {
        _t.Int("application_version", s[HdrApp5.Version]);
        _t.Int("minimum_application_version", s[HdrApp5.MinVersion]);
        _t.Int("has_custom_hdr_reference_white_flag", s[HdrApp5.CustomWhite]);
        _t.Int("has_adaptive_tone_map_flag", s[HdrApp5.Adaptive]);
        if (s[HdrApp5.CustomWhite] != 0) _t.Int("hdr_reference_white", s.U16(HdrApp5.White));
        if (s[HdrApp5.Adaptive] == 0) return;
        _t.Int("baseline_hdr_headroom", s.U16(HdrApp5.Headroom));
        _t.Int("use_reference_white_tone_mapping_flag", s[HdrApp5.UseWhite]);
        if (s[HdrApp5.UseWhite] != 0) return;
        _t.Int("num_alternate_images", s[HdrApp5.Images]);
        _t.Int("gain_application_space_chromaticities_flag", s[HdrApp5.SpaceFlag]);
        _t.Int("has_common_component_mix_params_flag", s[HdrApp5.CommonMix]);
        _t.Int("has_common_curve_params_flag", s[HdrApp5.CommonCurve]);
        if (s[HdrApp5.SpaceFlag] == 3)
            for (int i = 0; i < 8; i++) _t.Int("gain_application_space_chromaticities", s.U16(HdrApp5.Chromaticities + 2 * i));
        for (int a = 0; a < s[HdrApp5.Images]; a++)
        {
            _t.Int("alternate_hdr_headroom", s.U16(HdrApp5.Headrooms + 2 * a));
            _t.Int("component_mixing_type", s[HdrApp5.MixType + a]);
            for (int k = 0; k < 6 && s[HdrApp5.MixType + a] == 3; k++)
            {
                _t.Int("has_component_mixing_coefficient_flag", s[HdrApp5.HasCoefficient + 6 * a + k]);
                if (s[HdrApp5.HasCoefficient + 6 * a + k] != 0) _t.Int("component_mixing_coefficient", s.U16(HdrApp5.Coefficients + 12 * a + 2 * k));
            }
            int points = s[HdrApp5.PointCount + a];
            _t.Int("gain_curve_num_control_points_minus_1", points);
            _t.Int("gain_curve_use_pchip_slope_flag", s[HdrApp5.Pchip + a]);
            for (int c = 0; c <= points; c++) _t.Int("gain_curve_control_point_x", s.U16(HdrApp5.X + 64 * a + 2 * c));
            for (int c = 0; c <= points; c++) _t.Int("gain_curve_control_point_y", s.U16(HdrApp5.Y + 64 * a + 2 * c));
            for (int c = 0; c <= points && s[HdrApp5.Pchip + a] == 0; c++) _t.Int("gain_curve_control_point_theta", s.U16(HdrApp5.Theta + 64 * a + 2 * c));
        }
    }

    /// <summary>print_dynamic_hdr_vivid.</summary>
    private void ShowVivid(StructBytes s)
    {
        _t.Int("system_start_code", s[HdrVivid.StartCode]);
        _t.Int("num_windows", s[HdrVivid.Windows]);
        for (int n = 0; n < s[HdrVivid.Windows]; n++)
        {
            var p = s.From(HdrVivid.Params + n * HdrVivid.WindowSize);
            Ratio("minimum_maxrgb", p, 0);
            Ratio("average_maxrgb", p, 8);
            Ratio("variance_maxrgb", p, 16);
            Ratio("maximum_maxrgb", p, 24);
        }
        for (int n = 0; n < s[HdrVivid.Windows]; n++)
        {
            var p = s.From(HdrVivid.Params + n * HdrVivid.WindowSize);
            _t.Int("tone_mapping_mode_flag", p.I32(HdrVivid.ToneMapping));
            if (p.I32(HdrVivid.ToneMapping) != 0)
            {
                _t.Int("tone_mapping_param_num", p.I32(HdrVivid.CurveCount));
                for (int i = 0; i < p.I32(HdrVivid.CurveCount); i++) ShowVividCurve(p.From(HdrVivid.Curves + i * HdrVivid.CurveSize));
            }
            _t.Int("color_saturation_mapping_flag", p.I32(HdrVivid.SaturationFlag));
            if (p.I32(HdrVivid.SaturationFlag) == 0) continue;
            _t.Int("color_saturation_num", p.I32(HdrVivid.SaturationCount));
            for (int i = 0; i < p.I32(HdrVivid.SaturationCount); i++) Ratio("color_saturation_gain", p, HdrVivid.SaturationGain + 8 * i);
        }
    }

    private void ShowVividCurve(StructBytes t)
    {
        Ratio("targeted_system_display_maximum_luminance", t, HdrVivid.TargetLuminance);
        _t.Int("base_enable_flag", t.I32(HdrVivid.BaseFlag));
        if (t.I32(HdrVivid.BaseFlag) != 0)
        {
            ReadOnlySpan<string> names = ["base_param_m_p", "base_param_m_m", "base_param_m_a", "base_param_m_b", "base_param_m_n"];
            for (int i = 0; i < names.Length; i++) Ratio(names[i], t, HdrVivid.BaseParams + 8 * i);
            _t.Int("base_param_k1", t.I32(HdrVivid.K1));
            _t.Int("base_param_k2", t.I32(HdrVivid.K1 + 4));
            _t.Int("base_param_k3", t.I32(HdrVivid.K1 + 8));
            _t.Int("base_param_Delta_enable_mode", t.I32(HdrVivid.DeltaMode));
            Ratio("base_param_Delta", t, HdrVivid.Delta);
        }
        _t.Int("3Spline_enable_flag", t.I32(HdrVivid.SplineFlag));
        if (t.I32(HdrVivid.SplineFlag) == 0) return;
        _t.Int("3Spline_num", t.I32(HdrVivid.SplineCount));
        for (int j = 0; j < t.I32(HdrVivid.SplineCount); j++)
        {
            var q = t.From(HdrVivid.Splines + j * HdrVivid.SplineSize);
            _t.Int("3Spline_TH_mode", q.I32(0));
            if (q.I32(0) is 0 or 2) Ratio("3Spline_TH_enable_MB", q, 4);
            Ratio("3Spline_TH_enable", q, 12);
            Ratio("3Spline_TH_Delta1", q, 20);
            Ratio("3Spline_TH_Delta2", q, 28);
            Ratio("3Spline_enable_Strength", q, 36);
        }
    }

    /// <summary>print_dovi_metadata; the offsets are those of the structures of libavutil/dovi_meta.h.</summary>
    private void ShowDovi(StructBytes s)
    {
        StructBytes h = s.From(s.I32(0)), m = s.From(s.I32(8)), c = s.From(s.I32(16));
        _t.Int("rpu_type", h[0]);
        _t.Int("rpu_format", h.U16(2));
        ReadOnlySpan<string> names = ["vdr_rpu_profile", "vdr_rpu_level", "chroma_resampling_explicit_filter_flag", "coef_data_type", "coef_log2_denom", "vdr_rpu_normalized_idc", "bl_video_full_range_flag",
            "bl_bit_depth", "el_bit_depth", "vdr_bit_depth", "spatial_resampling_filter_flag", "el_spatial_resampling_filter_flag", "disable_residual_flag"];
        for (int i = 0; i < names.Length; i++) _t.Int(names[i], h[4 + i]);

        int nlq = m.I32(5024);
        _t.Int("vdr_rpu_id", m[0]);
        _t.Int("mapping_color_space", m[1]);
        _t.Int("mapping_chroma_format_idc", m[2]);
        _t.Int("nlq_method_idc", nlq);
        _t.Str("nlq_method_idc_name", nlq switch { -1 => "none", 0 => "linear_dz", _ => "unknown" });
        _t.Int("num_x_partitions", (uint)m.I32(5028));
        _t.Int("num_y_partitions", (uint)m.I32(5032));
        _t.Begin(SectionId.FrameSideDataComponentList);
        for (int i = 0; i < 3; i++)
        {
            _t.Begin(SectionId.FrameSideDataComponent, "Reshaping curve");
            ShowCurve(m.From(8 + i * 1672));
            if (nlq != -1)
            {
                var q = m.From(5040 + 32 * i);
                _t.Int("nlq_offset", q.U16(0));
                _t.Int("vdr_in_max", q.I64(8));
                if (nlq == 0)
                {
                    _t.Int("linear_deadzone_slope", q.I64(16));
                    _t.Int("linear_deadzone_threshold", q.I64(24));
                }
            }
            _t.End();
        }
        _t.End();

        _t.Int("dm_metadata_id", c[0]);
        _t.Int("scene_refresh_flag", c[1]);
        Ratios("ycc_to_rgb_matrix", c, 4, 9);
        Ratios("ycc_to_rgb_offset", c, 76, 3);
        Ratios("rgb_to_lms_matrix", c, 100, 9);
        _t.Int("signal_eotf", c.U16(172));
        _t.Int("signal_eotf_param0", c.U16(174));
        _t.Int("signal_eotf_param1", c.U16(176));
        _t.Int("signal_eotf_param2", (uint)c.I32(180));
        _t.Int("signal_bit_depth", c[184]);
        _t.Int("signal_color_space", c[185]);
        _t.Int("signal_chroma_format", c[186]);
        _t.Int("signal_full_range_flag", c[187]);
        _t.Int("source_min_pq", c.U16(188));
        _t.Int("source_max_pq", c.U16(190));
        _t.Int("source_diagonal", c.U16(192));
    }

    private void Ratios(string key, StructBytes s, int at, int count)
    {
        var b = new StringBuilder();
        for (int i = 0; i < count; i++) b.Append(i > 0 ? " " : "").Append(s.I32(at + 8 * i)).Append('/').Append(s.I32(at + 8 * i + 4));
        _t.Str(key, b.ToString());
    }

    /// <summary>AVDOVIReshapingCurve.</summary>
    private void ShowCurve(StructBytes s)
    {
        var b = new StringBuilder();
        for (int i = 0; i < s[0]; i++) b.Append(i > 0 ? " " : "").Append(s.U16(2 + 2 * i));
        _t.Str("pivots", b.ToString());
        _t.Begin(SectionId.FrameSideDataPieceList);
        for (int i = 0; i < s[0] - 1; i++)
        {
            int method = s.I32(20 + 4 * i);
            _t.Begin(SectionId.FrameSideDataPiece, method switch { 0 => "Polynomial mapping", 1 => "MMR mapping", _ => "Unknown mapping" });
            _t.Int("mapping_idc", method);
            _t.Str("mapping_idc_name", method switch { 0 => "polynomial", 1 => "mmr", _ => "unknown" });
            b.Clear();
            if (method == 0)
            {
                _t.Int("poly_order", s[52 + i]);
                for (int k = 0; k <= s[52 + i]; k++) b.Append(k > 0 ? " " : "").Append(s.I64(64 + 8 * (3 * i + k)));
                _t.Str("poly_coef", b.ToString());
            }
            else if (method == 1)
            {
                _t.Int("mmr_order", s[256 + i]);
                _t.Int("mmr_constant", s.I64(264 + 8 * i));
                for (int k = 0; k < 7 * s[256 + i]; k++) b.Append(k > 0 ? " " : "").Append(s.I64(328 + 8 * (21 * i + k)));
                _t.Str("mmr_coef", b.ToString());
            }
            _t.End();
        }
        _t.End();
    }
}
