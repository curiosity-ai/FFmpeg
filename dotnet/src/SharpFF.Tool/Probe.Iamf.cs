// Port of the printing of IAMF parameters of fftools/ffprobe.c (LGPL-2.1-or-later).
using SharpFF.Format;
using SharpFF.Format.Iamf;
using SharpFF.Transcode;
using SharpFF.Util;

namespace SharpFF.Tool;

internal sealed partial class Probe
{
    /// <summary>print_iamf_param_definition. As side data it has no section of its own.</summary>
    private void ShowParam(string? name, IamfParam p, SectionId section)
    {
        bool side = section == SectionId.FrameSideData;
        var sub = side ? SectionId.FrameSideDataComponentList : ProbeSection.All[(int)section].Children[0];
        var item = ProbeSection.All[(int)sub].Children[0];
        if (!side) _t.Begin(section, "IAMF Param Definition");
        if (name is not null) _t.Str("name", name);
        _t.Int("nb_subblocks", p.Subblocks.Length);
        _t.Int("type", (int)p.Type);
        _t.Int("parameter_id", p.Id);
        _t.Int("parameter_rate", p.Rate);
        _t.Int("duration", p.Duration);
        _t.Int("constant_subblock_duration", p.ConstantDuration);
        if (p.Subblocks.Length > 0) _t.Begin(sub);
        foreach (var s in p.Subblocks)
        {
            _t.Begin(item, p.Type switch { IamfParamType.MixGain => "IAMF Mix Gain Parameters", IamfParamType.Demixing => "IAMF Demixing Info", _ => "IAMF Recon Gain" });
            _t.Int("subblock_duration", s.Duration);
            if (p.Type == IamfParamType.MixGain)
            {
                _t.Int("animation_type", s.Animation);
                _t.Ratio("start_point_value", s.Start, '/');
                _t.Ratio("end_point_value", s.End, '/');
                _t.Ratio("control_point_value", s.Control, '/');
                _t.Ratio("control_point_relative_time", s.ControlTime, '/');
            }
            else if (p.Type == IamfParamType.Demixing) _t.Int("dmixp_mode", s.Mode);
            _t.End();
        }
        if (p.Subblocks.Length > 0) _t.End();
        if (!side) _t.End();
    }

    private void ShowAnnotations(Dictionary<string, string> d, SectionId section)
    {
        if (d.Count == 0) return;
        _t.Begin(section, "IAMF Annotations");
        foreach (var (k, v) in d) _t.Str(k, v);
        _t.End();
    }

    private void ShowAudioElement(IamfAudioElement e)
    {
        _t.Begin(SectionId.StreamGroupComponent, GroupName(StreamGroupType.IamfAudioElement));
        _t.Int("nb_layers", e.Layers.Count);
        _t.Int("audio_element_type", e.Type);
        _t.Int("default_w", e.DefaultW);
        _t.Begin(SectionId.StreamGroupSubcomponents);
        foreach (var l in e.Layers)
        {
            _t.Begin(SectionId.StreamGroupSubcomponent, "IAMF Audio Layer");
            _t.Str("channel_layout", l.Layout.Describe());
            if (e.Type == 0)
            {
                _t.Int("output_gain_flags", l.OutputGainFlags);
                _t.Ratio("output_gain", l.OutputGain, '/');
            }
            else
            {
                _t.Int("ambisonics_mode", l.AmbisonicsMode);
                if (l.AmbisonicsMode == 1) _t.Str("demixing_matrix", string.Join(' ', l.DemixingMatrix.Select(static q => $"{q.Num}/{q.Den}")));
            }
            _t.End();
        }
        if (e.Demixing is { } d) ShowParam("demixing_info", d, SectionId.StreamGroupSubcomponent);
        if (e.ReconGain is { } r) ShowParam("recon_gain_info", r, SectionId.StreamGroupSubcomponent);
        _t.End();
        _t.End();
    }

    private void ShowMix(IamfMixPresentation m)
    {
        _t.Begin(SectionId.StreamGroupComponent, GroupName(StreamGroupType.IamfMixPresentation));
        _t.Int("nb_submixes", m.Submixes.Count);
        _t.Begin(SectionId.StreamGroupSubcomponents);
        ShowAnnotations(m.Annotations, SectionId.StreamGroupSubcomponent);
        foreach (var s in m.Submixes) ShowSubmix(s);
        _t.End();
        _t.End();
    }

    private void ShowSubmix(IamfSubmix s)
    {
        _t.Begin(SectionId.StreamGroupSubcomponent, "IAMF Submix");
        _t.Int("nb_elements", s.Elements.Count);
        _t.Int("nb_layouts", s.Layouts.Count);
        _t.Ratio("default_mix_gain", s.DefaultMixGain, '/');
        _t.Begin(SectionId.StreamGroupPieces);
        foreach (var e in s.Elements)
        {
            _t.Begin(SectionId.StreamGroupPiece, "IAMF Submix Element");
            _t.Int("stream_id", e.AudioElementId);
            _t.Ratio("default_mix_gain", e.DefaultMixGain, '/');
            _t.Int("headphones_rendering_mode", e.HeadphonesMode);
            _t.Begin(SectionId.StreamGroupSubpieces);
            ShowAnnotations(e.Annotations, SectionId.StreamGroupSubpiece);
            if (e.Config is { } c) ShowParam("element_mix_config", c, SectionId.StreamGroupSubpiece);
            _t.End();
            _t.End();
        }
        if (s.Output is { } o) ShowParam("output_mix_config", o, SectionId.StreamGroupPiece);
        foreach (var l in s.Layouts)
        {
            _t.Begin(SectionId.StreamGroupPiece, "IAMF Submix Layout");
            _t.Str("sound_system", l.SoundSystem.Describe());
            _t.Ratio("integrated_loudness", l.IntegratedLoudness, '/');
            _t.Ratio("digital_peak", l.DigitalPeak, '/');
            _t.Ratio("true_peak", l.TruePeak, '/');
            _t.Ratio("dialogue_anchored_loudness", l.DialogueLoudness, '/');
            _t.Ratio("album_anchored_loudness", l.AlbumLoudness, '/');
            _t.End();
        }
        _t.End();
        _t.End();
    }
}
